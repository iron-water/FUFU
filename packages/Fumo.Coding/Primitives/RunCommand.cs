using Fumo.Kernel;
using System.Text.Json;

namespace Fumo.Coding;

/// <summary>The managed sandbox callback always receives a cwd under the virtual /workspace mount.</summary>
public sealed record CodingCommand(string Id, string Command, string Cwd, int TimeoutSeconds, string? Shell);

public abstract partial class CodingToolSet
{
    internal static readonly FumoSettings DefaultCommandSettings = new();
    private const int RunCommandMaxResultChars = 48 * 1024;

    private static readonly string[] DefaultShellEnum = ["pwsh", "powershell", "cmd", "git-bash", "sh", "bash"];
    internal static readonly PureToolDefinition RunCommandDefinitionWithTimeout = BuildRunCommandDefinition(allowTimeoutOverride: true);
    internal static readonly PureToolDefinition RunCommandDefinitionWithoutTimeout = BuildRunCommandDefinition(allowTimeoutOverride: false);

    internal static PureToolDefinition BuildRunCommandDefinition(
        bool allowTimeoutOverride,
        int? defaultTimeoutSeconds = null,
        IReadOnlyList<string>? shellIds = null)
    {
        var effectiveDefault = Math.Clamp(defaultTimeoutSeconds ?? DefaultCommandSettings.CommandTimeoutSeconds, 1, FumoSettings.MaxCommandTimeoutSeconds);
        var hasCustomShellEnum = shellIds is { Count: > 0 } && !shellIds.SequenceEqual(DefaultShellEnum, StringComparer.OrdinalIgnoreCase);
        if (!hasCustomShellEnum)
        {
            if (!allowTimeoutOverride && defaultTimeoutSeconds is not null)
                return RunCommandDefinitionWithoutTimeout;
            if (allowTimeoutOverride && defaultTimeoutSeconds is not null && effectiveDefault == DefaultCommandSettings.CommandTimeoutSeconds)
                return RunCommandDefinitionWithTimeout;
        }

        var effectiveShells = hasCustomShellEnum ? shellIds! : DefaultShellEnum;
        var shellEnumJson = JsonSerializer.Serialize(effectiveShells);
        var timeoutProperty = allowTimeoutOverride
            ? $",\n                    \"timeout_seconds\": {{ \"type\": \"integer\", \"minimum\": 1, \"maximum\": {FumoSettings.MaxCommandTimeoutSeconds}, \"default\": {effectiveDefault}, \"description\": \"单次超时秒数（1–{FumoSettings.MaxCommandTimeoutSeconds}，默认已为 {effectiveDefault} 秒）；普通命令请直接省略，勿为构建/测试设置 10–30 秒短超时\" }}"
            : "";
        return new PureToolDefinition("run_command",
            "在工作区根执行命令并返回退出码与输出，支持 cwd、shell、escalate 与简短 description。",
            $$"""
            {
                "type": "object",
                "properties": {
                    "command": { "type": "string", "description": "要执行的命令" },
                    "description": { "type": "string", "description": "简短意图说明" },
                    "cwd": { "type": "string", "description": "起始目录（工作区外须授权）" },
                    "shell": { "type": "string", "enum": {{shellEnumJson}}, "description": "解释器；省略用默认" },
                    "escalate": { "type": "boolean", "description": "写入隔离阻断时请求放开" },
                    "justification": { "type": "string", "description": "[escalate] 原因" },
                    "prefix_rule": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "[escalate] 会话复用命令前缀（如 [\"git\",\"pull\"]）"
                    }{{timeoutProperty}}
                },
                "required": ["command"]
            }
            """);
    }

    private static readonly CodingPrimitive RunCommand = new(new(RunCommandDefinitionWithTimeout, ToolEffect.Execute)
        {
            SuspendOnSteer = new("后台命令", Blocking: false),
            MaxResultChars = RunCommandMaxResultChars,
            DefaultTimeout = static call => CommandTimeout(call, DefaultCommandSettings),
            Prompt = new CapabilityPromptMetadata(
                Group: "shell",
                GroupTitle: "命令执行",
                Snippet: "运行 Shell 命令",
                GuideKey: "shell",
                GuideTitle: "命令执行与 Shell 语法（run_command）",
                BuildGuide: static ctx =>
                    $"run_command 默认在工作区根运行（当前默认解释器：{ctx.DefaultShell ?? "默认 Shell"}），无需先 cd；附简短 description 便于审批展示。写入隔离阻断时可传 escalate=true 与 justification 请求放开；文件读写检索优先用专用文件工具。"),
        },
        static (d, c, t) => d.ExecuteRunCommandAsync(c, t));

    internal static TimeSpan? CommandTimeout(PureToolCall call, FumoSettings effective)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return TryResolveTimeoutSeconds(doc.RootElement, effective, out var seconds, out _)
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryResolveTimeoutSeconds(JsonElement root, FumoSettings fumo, out int timeoutSeconds, out string? error)
    {
        // 构建/测试命令经常超过 2 分钟；默认值来自 设置 → 高级（默认 300 秒）。
        timeoutSeconds = Math.Clamp(fumo.CommandTimeoutSeconds, 1, FumoSettings.MaxCommandTimeoutSeconds);
        error = null;
        if (root.TryGetProperty("timeout_seconds", out var timeoutElem) && timeoutElem.ValueKind != JsonValueKind.Null)
        {
            if (!fumo.AllowCommandTimeoutOverride)
            {
                error = "当前 FUMO 设置未开放 run_command.timeout_seconds 参数，请省略以使用设置默认值。";
                return false;
            }
            if (timeoutElem.ValueKind != JsonValueKind.Number ||
                !timeoutElem.TryGetInt32(out var requestedTimeout) ||
                requestedTimeout < 1 ||
                requestedTimeout > FumoSettings.MaxCommandTimeoutSeconds)
            {
                error = $"参数 'timeout_seconds' 必须是 1–{FumoSettings.MaxCommandTimeoutSeconds} 的整数。";
                return false;
            }
            timeoutSeconds = requestedTimeout;
        }
        return true;
    }

    internal abstract FumoSettings CommandSettings { get; }
    internal abstract PureToolResult? ResolveCommandDirectory(PureToolCall call, string? relativeCwd, out string workingDirectory);
    internal abstract Task<PureToolResult> RunValidatedCommandAsync(PureToolCall call, CodingCommand request,
        string? relativeCwd, FumoSettings settings, JsonElement arguments, CancellationToken ct);

    private async Task<PureToolResult> ExecuteRunCommandAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!TryFindFirstNonNullProperty(doc.RootElement, ["command", "Command", "cmd"], out var cmdElem) ||
            cmdElem.ValueKind != JsonValueKind.String ||
            cmdElem.GetString() is not { } cmd ||
            string.IsNullOrWhiteSpace(cmd))
            return new PureToolResult(call.Id, false, "缺少必需参数 'command'。");

        if (!ToolJsonArgs.TryGetOptionalString(doc.RootElement, "cwd", out var relativeCwd, out var cwdParseErr, trim: true))
            return new PureToolResult(call.Id, false, cwdParseErr!);
        if (ResolveCommandDirectory(call, relativeCwd, out var workingDirectory) is { } error) return error;
        var fumo = CommandSettings;
        if (!TryResolveTimeoutSeconds(doc.RootElement, fumo, out var timeoutSeconds, out var timeoutError))
            return new PureToolResult(call.Id, false, timeoutError!);
        InvocationDeadline.Active?.SetDefault(TimeSpan.FromSeconds(timeoutSeconds));

        if (!ToolJsonArgs.TryGetOptionalString(doc.RootElement, "shell", out var requestedShell, out var shellParseErr, trim: true))
            return new PureToolResult(call.Id, false, shellParseErr!);
        ct.ThrowIfCancellationRequested();
        var request = new CodingCommand(call.Id, cmd, workingDirectory, timeoutSeconds, requestedShell);
        var result = await RunValidatedCommandAsync(call, request, relativeCwd, fumo, doc.RootElement, ct).ConfigureAwait(false);
        return result.Observed is [{ Kind: ObservationKind.WholeTree, Tier: ObservationTier.Exploratory }]
            ? result : result with { Observed = [Observation.WholeTree("")] };
    }
}
