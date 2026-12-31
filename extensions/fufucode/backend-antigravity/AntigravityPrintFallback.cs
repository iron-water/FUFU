using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fumo.Acp;

namespace FuFuCode.Extensions.Antigravity;

/// <summary>
/// `agy -p --input-format stream-json --output-format stream-json` 单轮无头兜底适配。
/// 经 stdin NDJSON 传递超长提示词（避开 Windows 32KB 命令行上限），并识别退出码为 0 的 soft-deny。
/// 绝不读取凭据或自动切换账号。
/// </summary>
public static class AntigravityPrintFallback
{
    public static IReadOnlyList<string> BuildArguments(ExternalAgentTurnRequest request)
    {
        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
        };
        if (!string.IsNullOrWhiteSpace(request.ExternalSessionId))
            args.AddRange(["--conversation", request.ExternalSessionId]);
        if (!string.IsNullOrWhiteSpace(request.Model))
            args.AddRange(["--model", request.Model]);
        if (!string.IsNullOrWhiteSpace(request.Effort))
            args.AddRange(["--effort", request.Effort]);
        if (!string.IsNullOrWhiteSpace(request.Mode))
            args.AddRange(["--mode", request.Mode]);
        if (request.Sandbox)
            args.Add("--sandbox");
        if (request.AdditionalDirs is { Count: > 0 })
        {
            foreach (var dir in request.AdditionalDirs)
                if (!string.IsNullOrWhiteSpace(dir)) args.AddRange(["--add-dir", dir]);
        }
        if (!string.IsNullOrWhiteSpace(request.JsonSchema))
            args.AddRange(["--json-schema", request.JsonSchema]);
        if (request.Timeout is { } limit && limit > TimeSpan.Zero)
            args.AddRange(["--print-timeout", $"{Math.Max(1, (int)Math.Ceiling(limit.TotalSeconds))}s"]);
        return args;
    }

    public static string BuildStdinPromptLine(string prompt) =>
        new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }),
            },
        }.ToJsonString();

    public static ExternalAgentTurnResult ParseOutput(
        int exitCode,
        string stdout,
        string stderr,
        string? fallbackSessionId = null)
    {
        string? sessionId = fallbackSessionId;
        var text = new StringBuilder();
        string? finalResponse = null;
        string? statusRaw = null;
        string? errorRaw = null;
        ExternalAgentUsage? usage = null;

        foreach (var rawLine in (stdout ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{')) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                sessionId = OptionalString(root, "conversation_id") ?? OptionalString(root, "conversationId") ?? sessionId;
                var parsedUsage = AcpJsonRpcClient.ParseUsage(root);
                if (parsedUsage is not null) usage = parsedUsage;

                var type = OptionalString(root, "type");
                if (type is "text" or "agent_message_chunk" or "delta")
                {
                    var chunk = OptionalString(root, "text") ?? OptionalString(root, "delta");
                    if (!string.IsNullOrEmpty(chunk)) text.Append(chunk);
                }
                else if (root.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
                {
                    statusRaw = statusProp.GetString();
                    finalResponse = OptionalString(root, "response") ?? finalResponse;
                    errorRaw = OptionalString(root, "error") ?? errorRaw;
                }
                else if (type == "error")
                {
                    errorRaw = OptionalString(root, "error") ?? OptionalString(root, "message") ?? errorRaw;
                }
            }
        }

        var body = finalResponse ?? text.ToString();
        var softDenied = ExternalAgentErrorClassifier.ExtractSoftDeniedTools(stderr);
        if (softDenied.Count > 0 || ExternalAgentErrorClassifier.ClassifyFailure(stderr) == ExternalAgentTurnStatus.SoftDenied)
        {
            var detail = softDenied.Count > 0 ? $"被软拒绝工具：{string.Join(", ", softDenied)}" : stderr.Trim();
            return new ExternalAgentTurnResult(
                ExternalAgentTurnStatus.SoftDenied,
                sessionId,
                body,
                ExternalAgentErrorClassifier.BuildUserMessage(ExternalAgentTurnStatus.SoftDenied, detail),
                StopReason: statusRaw,
                Usage: usage,
                SoftDeniedTools: softDenied);
        }

        var combinedError = string.Join("\n", new[] { errorRaw, stderr?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var isExplicitError = string.Equals(statusRaw, "ERROR", StringComparison.OrdinalIgnoreCase) || exitCode != 0;
        if (isExplicitError)
        {
            var classified = ExternalAgentErrorClassifier.ClassifyFailure(combinedError);
            var message = ExternalAgentErrorClassifier.BuildUserMessage(classified, combinedError, "agy acp --login");
            return new ExternalAgentTurnResult(classified, sessionId, body, message, statusRaw, usage);
        }

        return new ExternalAgentTurnResult(ExternalAgentTurnStatus.Completed, sessionId, body, StopReason: statusRaw, Usage: usage);
    }

    public static async Task<ExternalAgentTurnResult> RunAsync(
        string executablePath,
        ExternalAgentTurnRequest request,
        Action<ExternalAgentEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        var args = BuildArguments(request);
        var start = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        if (request.SlotEnvironment != null)
            foreach (var key in new[] { "FUMO_PORT_START", "FUMO_PORT_END" })
                if (request.SlotEnvironment.TryGetValue(key, out var value)) start.Environment[key] = value;

        using var process = ExternalAgentProcess.Start(start, request.SlotEnvironment != null);
        await process.StandardInput.WriteLineAsync(BuildStdinPromptLine(request.Prompt)).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.KillTree();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return new ExternalAgentTurnResult(
                ExternalAgentTurnStatus.Cancelled,
                request.ExternalSessionId,
                "",
                "已取消 agy 无头回合。");
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var result = ParseOutput(process.ExitCode, stdout, stderr, request.ExternalSessionId);
        onEvent?.Invoke(new ExternalAgentEvent.Completed(result));
        return result;
    }

    private static string? OptionalString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
