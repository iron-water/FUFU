using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.Core;
using Fumo.Kernel;

namespace FuFuCode.Imports.Sources;

/// <summary>
/// OpenAI Codex CLI（<c>~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl[.zst]</c> 与 <c>archived_sessions/</c>）只读适配器。
/// 原生支持 .NET 11 <c>ZstandardStream</c> 透明解压 <c>.jsonl.zst</c>，解析 <c>session_meta</c>、<c>turn_context</c>、
/// <c>response_item</c>（<c>message</c>/<c>reasoning</c>/<c>magpie_reasoning</c>/<c>function_call</c>/<c>custom_tool_call</c>/输出配对）、
/// <c>compacted</c> 与 <c>token_usage_record</c>，并过滤开发/环境注入前缀。
/// </summary>
public sealed partial class CodexImportSource : ISessionImportSource
{
    private static readonly string[] CodexInjectedUserPrefixes =
    [
        "<environment_context>",
        "<INSTRUCTIONS>",
        "<permissions instructions>",
        "<collaboration_mode>",
        "# AGENTS.md instructions",
        "<user_instructions>",
    ];

    public string SourceId => "codex";
    public string DisplayName => "Codex CLI";
    public string Badge => "Codex";
    public string Description => "OpenAI Codex CLI 会话日志（~/.codex/sessions 与 archived_sessions，支持 .jsonl.zst）";
    public IReadOnlyList<string> Aliases => ["codex-cli", "openai-codex"];

    public IReadOnlyList<string> DefaultRoots(AppDataLayout targetLayout)
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                codexHome = Path.Combine(home, ".codex");
        }
        if (string.IsNullOrWhiteSpace(codexHome)) return [];

        return new[]
        {
            Path.Combine(codexHome, "sessions"),
            Path.Combine(codexHome, "archived_sessions"),
        }.Distinct(PlatformFs.PathComparer).ToArray();
    }

    public bool CanSniffPath(string path)
    {
        if (File.Exists(path))
            return IsCodexFileName(path) || LooksLikeCodexFile(path);
        if (!Directory.Exists(path)) return false;

        try
        {
            foreach (var file in EnumerateCodexFiles(path).Take(20))
            {
                if (IsCodexFileName(file) || LooksLikeCodexFile(file))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public IEnumerable<ImportedSessionCandidate> Discover(ImportDiscoveryContext context, CancellationToken cancellationToken = default)
    {
        var roots = context.ExplicitRoots is { Count: > 0 } given
            ? given
            : DefaultRoots(context.TargetLayout);

        var seen = new HashSet<string>(PlatformFs.PathComparer);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root)) continue;

            if (File.Exists(root))
            {
                var full = Path.GetFullPath(root);
                if (seen.Add(full) && (IsCodexFileName(full) || LooksLikeCodexFile(full)))
                {
                    if (TryBuildCandidate(full) is { } item && (!item.IsSubagent || context.IncludeSubagents))
                        yield return item;
                }
                continue;
            }

            if (!Directory.Exists(root)) continue;
            foreach (var file in EnumerateCodexFiles(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(file);
                if (!seen.Add(full)) continue;
                if (!IsCodexFileName(full) && !LooksLikeCodexFile(full)) continue;

                var candidate = TryBuildCandidate(full);
                if (candidate is null) continue;
                if (candidate.IsSubagent && !context.IncludeSubagents) continue;
                yield return candidate;
            }
        }
    }

    public ImportedSessionDocument Parse(ImportedSessionCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        using var stream = ImportHelpers.OpenReadStream(candidate.SourcePath, out _);
        return ParseStream(stream, candidate, cancellationToken);
    }

    internal ImportedSessionDocument ParseStream(Stream stream, ImportedSessionCandidate candidate, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        string? cwd = candidate.OriginalWorkspace;
        string? externalId = candidate.ExternalId;
        string? model = candidate.SourceModel;
        var isSubagent = candidate.IsSubagent;
        DateTimeOffset? started = null, updated = null;
        var corruptedLines = 0;

        var responseTurns = new List<ImportedTurnItem>();
        var eventFallbackTurns = new List<ImportedTurnItem>();
        var pendingReasoning = new StringBuilder();
        var pendingTools = new List<MutableCodexTool>();
        var toolsById = new Dictionary<string, MutableCodexTool>(StringComparer.Ordinal);
        PureUsage? pendingUsage = null;
        DateTimeOffset? pendingAssistantTs = null;
        var sawResponseMessage = false;

        void FlushAssistantSegment(string? text, List<ImportedImage>? images, DateTimeOffset? ts)
        {
            var reasoning = pendingReasoning.ToString().Trim();
            var body = (text ?? "").Trim();
            var calls = pendingTools.Count > 0 ? pendingTools.Select(t => t.ToImmutable()).ToArray() : null;
            if (body.Length == 0 && reasoning.Length == 0 && calls is null && (images is null || images.Count == 0))
                return;

            responseTurns.Add(new ImportedTurnItem(
                Role: PureAgentRole.Assistant,
                Content: body,
                ReasoningContent: reasoning.Length > 0 ? reasoning : null,
                ToolCalls: calls,
                Images: images is { Count: > 0 } ? images.ToArray() : null,
                Usage: pendingUsage,
                Timestamp: ts ?? pendingAssistantTs));

            pendingReasoning.Clear();
            pendingTools.Clear();
            toolsById.Clear();
            pendingUsage = null;
            pendingAssistantTs = null;
        }

        void FlushPendingToolsOnly()
        {
            if (pendingTools.Count == 0 && pendingReasoning.Length == 0) return;
            FlushAssistantSegment(null, null, pendingAssistantTs);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 64 * 1024, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length < 8) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { corruptedLines++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var ts = ImportHelpers.ParseTimestamp(root, "timestamp");
                ImportHelpers.TrackTime(ts, ref started, ref updated);
                var type = ImportHelpers.GetString(root, "type");
                root.TryGetProperty("payload", out var payload);

                switch (type)
                {
                    case "session_meta":
                        if (payload.ValueKind == JsonValueKind.Object)
                        {
                            cwd ??= ImportHelpers.GetString(payload, "cwd");
                            externalId = ImportHelpers.GetString(payload, "session_id")
                                ?? ImportHelpers.GetString(payload, "id")
                                ?? externalId;
                            if (IsSubagentMeta(payload)) isSubagent = true;
                        }
                        break;

                    case "turn_context":
                        if (payload.ValueKind == JsonValueKind.Object)
                        {
                            cwd ??= ImportHelpers.GetString(payload, "cwd");
                            model = ImportHelpers.GetString(payload, "model") ?? model;
                        }
                        break;

                    case "compacted":
                    {
                        var summary = payload.ValueKind == JsonValueKind.Object
                            ? ImportHelpers.GetString(payload, "message") ?? ImportHelpers.GetString(payload, "summary")
                            : null;
                        if (!string.IsNullOrWhiteSpace(summary))
                        {
                            FlushPendingToolsOnly();
                            responseTurns.Add(new ImportedTurnItem(PureAgentRole.User, summary.Trim(), Timestamp: ts, IsCompactionSummary: true));
                        }
                        break;
                    }

                    case "token_usage_record":
                        if (payload.ValueKind == JsonValueKind.Object && TryExtractCodexUsage(payload) is { } recUsage)
                            AttachUsage(responseTurns, ref pendingUsage, recUsage);
                        break;

                    case "event_msg":
                        if (payload.ValueKind == JsonValueKind.Object)
                        {
                            var evType = ImportHelpers.GetString(payload, "type");
                            switch (evType)
                            {
                                case "token_count":
                                    if (TryExtractCodexUsage(payload) is { } evUsage)
                                        AttachUsage(responseTurns, ref pendingUsage, evUsage);
                                    break;
                                case "user_message":
                                {
                                    var msgText = ImportHelpers.GetString(payload, "message") ?? ImportHelpers.GetString(payload, "text");
                                    if (CleanCodexUserText(msgText) is { } clean)
                                        eventFallbackTurns.Add(new ImportedTurnItem(PureAgentRole.User, clean, Timestamp: ts));
                                    break;
                                }
                                case "agent_message":
                                {
                                    var msgText = ImportHelpers.GetString(payload, "message") ?? ImportHelpers.GetString(payload, "text");
                                    if (!string.IsNullOrWhiteSpace(msgText))
                                        eventFallbackTurns.Add(new ImportedTurnItem(PureAgentRole.Assistant, msgText.Trim(), Timestamp: ts));
                                    break;
                                }
                            }
                        }
                        break;

                    case "response_item":
                        if (payload.ValueKind != JsonValueKind.Object) break;
                        var itemType = ImportHelpers.GetString(payload, "type");
                        switch (itemType)
                        {
                            case "message":
                            {
                                var role = ImportHelpers.GetString(payload, "role");
                                if (role is "system" or "developer") break;
                                var (msgText, msgImages) = ExtractCodexMessageContent(payload);
                                if (role == "user")
                                {
                                    var clean = CleanCodexUserText(msgText);
                                    if (clean is null && msgImages.Count == 0) break;
                                    sawResponseMessage = true;
                                    FlushPendingToolsOnly();
                                    responseTurns.Add(new ImportedTurnItem(
                                        PureAgentRole.User,
                                        clean ?? "",
                                        Images: msgImages.Count > 0 ? msgImages.ToArray() : null,
                                        Timestamp: ts));
                                }
                                else if (role == "assistant")
                                {
                                    if (string.IsNullOrWhiteSpace(msgText) && msgImages.Count == 0) break;
                                    sawResponseMessage = true;
                                    // 若前面已经有挂起工具调用，先让工具批次独立落条，再输出本条回复文本，保持顺序清晰。
                                    if (pendingTools.Count > 0)
                                        FlushPendingToolsOnly();
                                    FlushAssistantSegment(msgText, msgImages, ts);
                                }
                                break;
                            }

                            case "reasoning":
                            case "magpie_reasoning":
                            {
                                var thought = ExtractCodexReasoning(payload);
                                if (!string.IsNullOrWhiteSpace(thought))
                                {
                                    if (pendingReasoning.Length > 0) pendingReasoning.Append("\n\n");
                                    pendingReasoning.Append(thought);
                                    pendingAssistantTs ??= ts;
                                }
                                break;
                            }

                            case "function_call":
                            case "custom_tool_call":
                            {
                                var callId = ImportHelpers.GetString(payload, "call_id")
                                    ?? ImportHelpers.GetString(payload, "id") ?? "";
                                var name = ImportHelpers.GetString(payload, "name") ?? itemType;
                                var argsJson = ExtractCodexToolArguments(payload);
                                var tool = new MutableCodexTool(callId, name, argsJson);
                                pendingTools.Add(tool);
                                if (!string.IsNullOrEmpty(callId)) toolsById[callId] = tool;
                                pendingAssistantTs ??= ts;
                                break;
                            }

                            case "function_call_output":
                            case "custom_tool_call_output":
                            {
                                var callId = ImportHelpers.GetString(payload, "call_id") ?? "";
                                var (outText, exitCode, isError) = ParseCodexToolOutput(payload);
                                if (!string.IsNullOrEmpty(callId) && toolsById.TryGetValue(callId, out var target))
                                {
                                    target.ResultText = outText;
                                    target.ExitCode = exitCode;
                                    target.IsError = isError;
                                }
                                break;
                            }
                        }
                        break;
                }
            }
        }

        FlushPendingToolsOnly();
        if (corruptedLines > 0)
            warnings.Add($"解析过程中跳过 {corruptedLines} 行损坏的 JSONL 记录。");

        var finalTurns = sawResponseMessage || responseTurns.Count > 0 ? responseTurns : eventFallbackTurns;
        var firstUser = finalTurns.FirstOrDefault(t => t.Role == PureAgentRole.User && !t.IsCompactionSummary && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(externalId, candidate.SourcePath),
            BranchId: candidate.BranchId,
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: cwd,
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(candidate.Title ?? firstUser, "Codex 会话"),
            StartedUtc: started ?? candidate.StartedUtc,
            UpdatedUtc: updated ?? candidate.UpdatedUtc,
            SizeBytes: candidate.SizeBytes,
            IsSubagent: isSubagent);

        return new ImportedSessionDocument(origin, finalTurns, warnings);
    }

    private ImportedSessionCandidate? TryBuildCandidate(string path)
    {
        try
        {
            var (head, tail, bytes) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 64 * 1024, maxTailBytes: 32 * 1024, maxLinesPerEnd: 60);
            if (bytes == 0) return null;

            string? cwd = null;
            string? sessionId = null;
            string? firstUser = null;
            string? model = null;
            var isSubagent = false;
            DateTimeOffset? started = null, updated = null;
            var msgEstimate = 0;

            void Scan(string line)
            {
                if (line.Length < 8) return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;
                    ImportHelpers.TrackTime(ImportHelpers.ParseTimestamp(root, "timestamp"), ref started, ref updated);
                    var type = ImportHelpers.GetString(root, "type");
                    root.TryGetProperty("payload", out var payload);
                    if (type == "session_meta" && payload.ValueKind == JsonValueKind.Object)
                    {
                        cwd ??= ImportHelpers.GetString(payload, "cwd");
                        sessionId ??= ImportHelpers.GetString(payload, "session_id") ?? ImportHelpers.GetString(payload, "id");
                        if (IsSubagentMeta(payload)) isSubagent = true;
                    }
                    else if (type == "turn_context" && payload.ValueKind == JsonValueKind.Object)
                    {
                        cwd ??= ImportHelpers.GetString(payload, "cwd");
                        model ??= ImportHelpers.GetString(payload, "model");
                    }
                    else if (type == "response_item" && payload.ValueKind == JsonValueKind.Object &&
                             ImportHelpers.GetString(payload, "type") == "message")
                    {
                        var role = ImportHelpers.GetString(payload, "role");
                        if (role is "user" or "assistant") msgEstimate++;
                        if (role == "user" && firstUser is null)
                        {
                            var (txt, _) = ExtractCodexMessageContent(payload);
                            firstUser = CleanCodexUserText(txt);
                        }
                    }
                    else if (type == "event_msg" && payload.ValueKind == JsonValueKind.Object &&
                             ImportHelpers.GetString(payload, "type") == "user_message" && firstUser is null)
                    {
                        msgEstimate++;
                        firstUser = CleanCodexUserText(ImportHelpers.GetString(payload, "message") ?? ImportHelpers.GetString(payload, "text"));
                    }
                }
                catch (JsonException) { }
            }

            foreach (var l in head) Scan(l);
            foreach (var l in tail) Scan(l);

            var fallbackId = ExtractIdFromRolloutFileName(path);
            var extId = ImportHelpers.NormalizeExternalId(sessionId ?? fallbackId, path);
            return new ImportedSessionCandidate(
                SourceId: SourceId,
                SourceDisplayName: DisplayName,
                SourceBadge: Badge,
                ExternalId: extId,
                BranchId: "",
                SourcePath: path,
                SourceFingerprint: ImportHelpers.ComputeFileFingerprint(path),
                Title: firstUser is null ? null : ImportHelpers.SanitizeName(firstUser, "Codex 会话"),
                OriginalWorkspace: cwd,
                SourceModel: model,
                StartedUtc: started,
                UpdatedUtc: updated ?? File.GetLastWriteTimeUtc(path),
                MessageCountEstimate: msgEstimate,
                SizeBytes: bytes,
                IsSubagent: isSubagent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateCodexFiles(string root)
    {
        List<string> all;
        try
        {
            all = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(root, "*.jsonl.zst", SearchOption.AllDirectories))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (var file in all)
        {
            var name = Path.GetFileName(file);
            if (name.Equals("history.jsonl", StringComparison.OrdinalIgnoreCase)) continue;
            yield return file;
        }
    }

    private static bool IsCodexFileName(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
               (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeCodexFile(string path)
    {
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var (head, _, _) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 32 * 1024, maxTailBytes: 0, maxLinesPerEnd: 15);
            foreach (var line in head)
            {
                if (line.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"response_item\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"turn_context\"", StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsSubagentMeta(JsonElement payload)
    {
        if (payload.TryGetProperty("source", out var src))
        {
            if (src.ValueKind == JsonValueKind.String &&
                src.GetString()?.Contains("subagent", StringComparison.OrdinalIgnoreCase) == true)
                return true;
            if (src.ValueKind == JsonValueKind.Object && src.TryGetProperty("subagent", out _))
                return true;
        }
        return false;
    }

    private static (string Text, List<ImportedImage> Images) ExtractCodexMessageContent(JsonElement payload)
    {
        var sb = new StringBuilder();
        var images = new List<ImportedImage>();
        if (!payload.TryGetProperty("content", out var content)) return ("", images);

        if (content.ValueKind == JsonValueKind.String)
            return (content.GetString() ?? "", images);

        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object) continue;
                var ptype = ImportHelpers.GetString(part, "type");
                switch (ptype)
                {
                    case "input_text":
                    case "output_text":
                    case "text":
                        var t = ImportHelpers.GetString(part, "text");
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            if (sb.Length > 0) sb.Append("\n\n");
                            sb.Append(t);
                        }
                        break;
                    case "input_image":
                    case "image_url":
                    {
                        var url = ImportHelpers.GetString(part, "image_url")
                            ?? (part.TryGetProperty("image_url", out var urlObj) && urlObj.ValueKind == JsonValueKind.Object
                                ? ImportHelpers.GetString(urlObj, "url")
                                : null);
                        if (ImportHelpers.TryParseDataUrlImage(url) is { } parsedImg)
                            images.Add(parsedImg);
                        else if (!string.IsNullOrWhiteSpace(url) && File.Exists(url))
                            images.Add(new ImportedImage(null, null, "image/png", SourceFilePath: url));
                        break;
                    }
                }
            }
        }
        return (sb.ToString(), images);
    }

    private static string ExtractCodexReasoning(JsonElement payload)
    {
        var sb = new StringBuilder();
        if (payload.TryGetProperty("summary", out var summary))
        {
            AppendReasoningElement(summary, sb);
        }
        if (payload.TryGetProperty("content", out var content))
        {
            AppendReasoningElement(content, sb);
        }
        return sb.ToString().Trim();
    }

    private static void AppendReasoningElement(JsonElement el, StringBuilder sb)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s)) { if (sb.Length > 0) sb.Append('\n'); sb.Append(s.Trim()); }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { if (sb.Length > 0) sb.Append('\n'); sb.Append(s.Trim()); }
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var t = ImportHelpers.GetString(item, "text") ?? ImportHelpers.GetString(item, "summary_text");
                    if (!string.IsNullOrWhiteSpace(t)) { if (sb.Length > 0) sb.Append('\n'); sb.Append(t.Trim()); }
                }
            }
        }
    }

    private static string ExtractCodexToolArguments(JsonElement payload)
    {
        if (payload.TryGetProperty("arguments", out var args))
        {
            if (args.ValueKind == JsonValueKind.String) return args.GetString() ?? "{}";
            return args.GetRawText();
        }
        if (payload.TryGetProperty("input", out var input))
        {
            if (input.ValueKind == JsonValueKind.String)
                return JsonSerializer.Serialize(new { input = input.GetString() });
            return input.GetRawText();
        }
        return "{}";
    }

    private static (string Output, int? ExitCode, bool IsError) ParseCodexToolOutput(JsonElement payload)
    {
        var raw = "";
        if (payload.TryGetProperty("output", out var output))
            raw = output.ValueKind == JsonValueKind.String ? (output.GetString() ?? "") : output.GetRawText();

        int? exitCode = null;
        var isError = false;
        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var r = doc.RootElement;
                if (r.TryGetProperty("output", out var innerOut) && innerOut.ValueKind == JsonValueKind.String)
                    raw = innerOut.GetString() ?? raw;
                if (r.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                    ImportHelpers.GetInt64(meta, "exit_code") is { } ec)
                {
                    exitCode = (int)ec;
                    isError = exitCode != 0;
                }
            }
            catch (JsonException) { }
        }
        else
        {
            var match = ExitCodeRegex().Match(raw);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ec))
            {
                exitCode = ec;
                isError = ec != 0;
            }
        }
        return (raw, exitCode, isError);
    }

    private static PureUsage? TryExtractCodexUsage(JsonElement payload)
    {
        JsonElement u = default;
        if (payload.TryGetProperty("usage", out var direct) && direct.ValueKind == JsonValueKind.Object)
            u = direct;
        else if (payload.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object &&
                 info.TryGetProperty("last_token_usage", out var last) && last.ValueKind == JsonValueKind.Object)
            u = last;
        else if (payload.TryGetProperty("turn_token_usage", out var turnU) && turnU.ValueKind == JsonValueKind.Object)
            u = turnU;
        if (u.ValueKind != JsonValueKind.Object) return null;

        var input = ImportHelpers.GetInt64(u, "input_tokens");
        var cached = ImportHelpers.GetInt64(u, "cached_input_tokens");
        var output = ImportHelpers.GetInt64(u, "output_tokens");
        var total = ImportHelpers.GetInt64(u, "total_tokens");
        if (input is null && output is null && total is null) return null;
        return new PureUsage(input, output, total ?? ((input ?? 0) + (output ?? 0)), cached, null);
    }

    private static void AttachUsage(List<ImportedTurnItem> turns, ref PureUsage? pendingUsage, PureUsage usage)
    {
        if (turns.Count > 0 && turns[^1].Role == PureAgentRole.Assistant && turns[^1].Usage is null)
            turns[^1] = turns[^1] with { Usage = usage };
        else
            pendingUsage = usage;
    }

    private static string? CleanCodexUserText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        foreach (var prefix in CodexInjectedUserPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                return null;
        }
        return trimmed;
    }

    private static string ExtractIdFromRolloutFileName(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        // rollout-YYYY-MM-DDTHH-MM-SS-<uuid>
        var m = RolloutUuidRegex().Match(name);
        return m.Success ? m.Value : name;
    }

    [GeneratedRegex(@"Exit code:\s*(-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ExitCodeRegex();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex RolloutUuidRegex();

    private sealed class MutableCodexTool(string callId, string rawName, string argumentsJson)
    {
        public string CallId { get; } = callId;
        public string RawName { get; } = rawName;
        public string ArgumentsJson { get; } = argumentsJson;
        public string? ResultText { get; set; }
        public int? ExitCode { get; set; }
        public bool IsError { get; set; }

        public ImportedToolCall ToImmutable() => new(CallId, RawName, ArgumentsJson, ResultText, IsError, false, ExitCode, null);
    }
}
