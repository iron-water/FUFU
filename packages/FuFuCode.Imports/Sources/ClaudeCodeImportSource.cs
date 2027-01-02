using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using Fumo.Kernel;

namespace FuFuCode.Imports.Sources;

/// <summary>
/// Claude Code（<c>~/.claude/projects/&lt;encoded&gt;/&lt;session&gt;.jsonl</c>）只读适配器。
/// 支持 <c>uuid</c>/<c>parentUuid</c> 活跃分支回溯、思考块、<c>tool_use</c>/<c>tool_result</c> 精确配对、
/// base64 图片提取、Token 用量换算与 <c>&lt;system-reminder&gt;</c>/UI 伪轮次清洗。
/// </summary>
public sealed class ClaudeCodeImportSource : ISessionImportSource
{
    private static readonly string[] IgnoredUserPrefixes =
    [
        "<command-name>",
        "<local-command-stdout>",
        "<local-command-caveat>",
        "<user-prompt-submit-hook>",
        "<task-notification>",
        "<tool-use-id>",
        "[Request interrupted by user]",
        "Caveat: The messages below were generated",
    ];

    public string SourceId => "claude";
    public string DisplayName => "Claude Code";
    public string Badge => "CC";
    public string Description => "Claude Code 本地项目会话日志（~/.claude/projects/*.jsonl）";
    public IReadOnlyList<string> Aliases => ["claude-code", "cc"];

    public IReadOnlyList<string> DefaultRoots(AppDataLayout targetLayout)
    {
        var roots = new List<string>();
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            roots.Add(Path.Combine(env.Trim(), "projects"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
            roots.Add(Path.Combine(home, ".claude", "projects"));
        return roots.Distinct(PlatformFs.PathComparer).ToArray();
    }

    public bool CanSniffPath(string path)
    {
        if (File.Exists(path))
            return path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && LooksLikeClaudeJsonl(path);
        if (!Directory.Exists(path)) return false;

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*.jsonl", SearchOption.AllDirectories).Take(25))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("wire.jsonl", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("context.jsonl", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("session_index.jsonl", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (LooksLikeClaudeJsonl(file)) return true;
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
                var fullFile = Path.GetFullPath(root);
                if (fullFile.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && seen.Add(fullFile) && LooksLikeClaudeJsonl(fullFile))
                {
                    if (TryBuildCandidate(fullFile, isSubagent: fullFile.Contains("subagents", StringComparison.OrdinalIgnoreCase)) is { } item)
                        yield return item;
                }
                continue;
            }

            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, file);
                var depth = relative.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);
                var isSubagentPath = relative.Contains("subagents", StringComparison.OrdinalIgnoreCase);
                if (depth > 1 && !(context.IncludeSubagents && isSubagentPath))
                    continue;
                var full = Path.GetFullPath(file);
                if (!seen.Add(full)) continue;
                if (!LooksLikeClaudeJsonl(full)) continue;

                var candidate = TryBuildCandidate(full, isSubagentPath);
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
        var nodes = new List<RawNode>();
        var byUuid = new Dictionary<string, RawNode>(StringComparer.Ordinal);
        string? cwd = candidate.OriginalWorkspace;
        string? title = null;
        string? customTitle = null;
        string? agentName = null;
        string? summaryTitle = null;
        string? lastPromptLeaf = null;
        string? model = candidate.SourceModel;
        string? externalId = candidate.ExternalId;
        DateTimeOffset? started = null, updated = null;
        var isSidechainAny = false;
        var sawNonSidechain = false;
        var corruptedLines = 0;

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 64 * 1024, leaveOpen: true);
        var order = 0;
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length < 8 || !CarriesRelevantRecord(line)) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { corruptedLines++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                if (cwd is null && ImportHelpers.GetString(root, "cwd") is { Length: > 0 } foundCwd)
                    cwd = foundCwd;
                if (string.IsNullOrWhiteSpace(externalId) && ImportHelpers.GetString(root, "sessionId") is { Length: > 0 } sid)
                    externalId = sid;

                var ts = ImportHelpers.ParseTimestamp(root, "timestamp");
                ImportHelpers.TrackTime(ts, ref started, ref updated);

                var type = ImportHelpers.GetString(root, "type");
                switch (type)
                {
                    case "summary":
                        summaryTitle ??= ImportHelpers.GetString(root, "summary");
                        break;
                    case "custom-title":
                        customTitle = ImportHelpers.GetString(root, "customTitle") ?? customTitle;
                        break;
                    case "agent-name":
                        agentName = ImportHelpers.GetString(root, "agentName") ?? agentName;
                        break;
                    case "last-prompt":
                        lastPromptLeaf = ImportHelpers.GetString(root, "leafUuid") ?? lastPromptLeaf;
                        break;
                    case "user":
                    case "assistant":
                    {
                        var isMeta = ImportHelpers.GetBool(root, "isMeta") == true;
                        var isSidechain = ImportHelpers.GetBool(root, "isSidechain") == true;
                        if (isSidechain) isSidechainAny = true; else sawNonSidechain = true;
                        var uuid = ImportHelpers.GetString(root, "uuid");
                        var parentUuid = ImportHelpers.GetString(root, "parentUuid");
                        var parsed = type == "user"
                            ? ParseUserNode(root, uuid, parentUuid, isMeta, isSidechain, ts, order++)
                            : ParseAssistantNode(root, uuid, parentUuid, isSidechain, ts, order++, ref model);
                        if (parsed is not null)
                        {
                            nodes.Add(parsed);
                            if (!string.IsNullOrEmpty(parsed.Uuid))
                                byUuid[parsed.Uuid] = parsed;
                        }
                        break;
                    }
                }
            }
        }

        if (corruptedLines > 0)
            warnings.Add($"解析过程中跳过 {corruptedLines} 行损坏的 JSONL 记录。");

        // 决定活跃分支路径：当记录具备 uuid/parentUuid 树结构时，从最新活跃叶节点回溯，排除废弃的重试分支。
        var activeNodes = ResolveActiveBranch(nodes, byUuid, lastPromptLeaf, candidate.IsSubagent);
        var turns = BuildTurns(activeNodes);

        title = customTitle ?? agentName ?? summaryTitle ?? candidate.Title;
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
            Title: title,
            StartedUtc: started ?? candidate.StartedUtc,
            UpdatedUtc: updated ?? candidate.UpdatedUtc,
            SizeBytes: candidate.SizeBytes,
            IsSubagent: candidate.IsSubagent || (isSidechainAny && !sawNonSidechain));

        return new ImportedSessionDocument(origin, turns, warnings);
    }

    private static List<RawNode> ResolveActiveBranch(
        List<RawNode> nodes,
        Dictionary<string, RawNode> byUuid,
        string? lastPromptLeaf,
        bool allowSidechainLeaf)
    {
        if (nodes.Count == 0 || byUuid.Count < 2)
            return nodes;

        // 仅在确实存在 parentUuid 引用到已知节点时启用树回溯（否则按文件原序输出）。
        var hasLinkedParent = nodes.Any(n => !string.IsNullOrEmpty(n.ParentUuid) && byUuid.ContainsKey(n.ParentUuid));
        if (!hasLinkedParent)
            return nodes;

        RawNode? leaf = null;
        // 找最后一个非 sidechain 的真实消息节点（若 lastPromptLeaf 存在且比末尾非 sidechain 更靠后或指向主分支也可参考；
        // 但 last-prompt 往往指向用户提问而非后续助手回答，因此以最后一条非 sidechain 节点为主叶节点最准确）。
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            if (allowSidechainLeaf || !nodes[i].IsSidechain)
            {
                leaf = nodes[i];
                break;
            }
        }
        if (leaf is null && !string.IsNullOrEmpty(lastPromptLeaf) && byUuid.TryGetValue(lastPromptLeaf, out var fallbackLeaf))
            leaf = fallbackLeaf;
        if (leaf is null)
            return nodes;

        // 收集所有无 uuid 的零散节点 + 从 leaf 回溯到根的完整祖先链。
        var chain = new List<RawNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var cursor = leaf;
        while (cursor is not null)
        {
            chain.Add(cursor);
            if (!string.IsNullOrEmpty(cursor.Uuid)) visited.Add(cursor.Uuid);
            if (string.IsNullOrEmpty(cursor.ParentUuid) || visited.Contains(cursor.ParentUuid))
                break;
            if (!byUuid.TryGetValue(cursor.ParentUuid, out cursor))
                break;
        }
        chain.Reverse();

        // 若因中间存在已跳过类型（如 attachment/system）导致 parentUuid 断链，补回断链前的早期非 sidechain 节点，不丢前半段历史。
        if (chain.Count > 0 && chain[0].ParentUuid is { Length: > 0 } danglingParent && !byUuid.ContainsKey(danglingParent))
        {
            var firstOrder = chain[0].Order;
            var prefix = nodes.Where(n => n.Order < firstOrder && (allowSidechainLeaf || !n.IsSidechain)).ToList();
            prefix.AddRange(chain);
            return prefix;
        }

        return chain;
    }

    private static List<ImportedTurnItem> BuildTurns(List<RawNode> activeNodes)
    {
        var turns = new List<ImportedTurnItem>();
        // 工具调用按 call_id 建立引用，便于紧随其后的 user(tool_result) 精确回填输出与错误状态。
        var pendingToolsById = new Dictionary<string, MutableToolCall>(StringComparer.Ordinal);
        var assistantBuffers = new List<MutableAssistantTurn>();

        void FlushAssistants()
        {
            foreach (var buf in assistantBuffers)
            {
                var calls = buf.Tools.Count > 0
                    ? buf.Tools.Select(t => t.ToImmutable()).ToArray()
                    : null;
                var text = buf.Text.ToString().Trim();
                var thinking = buf.Thinking.ToString().Trim();
                if (text.Length == 0 && thinking.Length == 0 && calls is null && buf.Images.Count == 0)
                    continue;
                turns.Add(new ImportedTurnItem(
                    Role: PureAgentRole.Assistant,
                    Content: text,
                    ReasoningContent: thinking.Length > 0 ? thinking : null,
                    ToolCalls: calls,
                    Images: buf.Images.Count > 0 ? buf.Images.ToArray() : null,
                    Usage: buf.Usage,
                    Timestamp: buf.Timestamp));
            }
            assistantBuffers.Clear();
            pendingToolsById.Clear();
        }

        foreach (var node in activeNodes)
        {
            if (node.IsUser)
            {
                // 1) 回填 tool_result 到前序助手调用（不作为单独用户消息输出）。
                if (node.ToolResults.Count > 0)
                {
                    foreach (var tr in node.ToolResults)
                    {
                        if (!string.IsNullOrEmpty(tr.ToolUseId) && pendingToolsById.TryGetValue(tr.ToolUseId, out var target))
                        {
                            target.ResultText = tr.Content;
                            target.IsError = tr.IsError;
                            if (tr.Images.Count > 0) target.ResultImages.AddRange(tr.Images);
                        }
                    }
                }

                // 2) 若同时存在真实用户文本或图片，结束前序助手轮次并追加用户轮次。
                if (node.IsMeta) continue;
                var cleanText = NormalizeUserText(node.Text);
                if (cleanText is null && node.Images.Count == 0) continue;

                FlushAssistants();
                turns.Add(new ImportedTurnItem(
                    Role: PureAgentRole.User,
                    Content: cleanText ?? "",
                    Images: node.Images.Count > 0 ? node.Images.ToArray() : null,
                    Timestamp: node.Timestamp));
            }
            else
            {
                // 连续助手分片：同一 message.id 或前一条尚无工具结果回填时尽量合并。
                MutableAssistantTurn target;
                if (assistantBuffers.Count > 0 &&
                    ((!string.IsNullOrEmpty(node.MessageId) && string.Equals(assistantBuffers[^1].MessageId, node.MessageId, StringComparison.Ordinal)) ||
                     (assistantBuffers[^1].Tools.Count == 0 && node.ToolCalls.Count == 0)))
                {
                    target = assistantBuffers[^1];
                }
                else
                {
                    target = new MutableAssistantTurn(node.MessageId, node.Timestamp);
                    assistantBuffers.Add(target);
                }

                if (!string.IsNullOrWhiteSpace(node.Thinking))
                {
                    if (target.Thinking.Length > 0) target.Thinking.Append("\n\n");
                    target.Thinking.Append(node.Thinking.Trim());
                }
                if (!string.IsNullOrWhiteSpace(node.Text))
                {
                    if (target.Text.Length > 0) target.Text.Append("\n\n");
                    target.Text.Append(node.Text.Trim());
                }
                if (node.Images.Count > 0) target.Images.AddRange(node.Images);
                if (node.Usage is { IsEmpty: false } u) target.Usage = MergeUsage(target.Usage, u);
                if (node.Timestamp is { } ts) target.Timestamp ??= ts;

                foreach (var call in node.ToolCalls)
                {
                    var mutable = new MutableToolCall(call.CallId, call.RawName, call.ArgumentsJson);
                    target.Tools.Add(mutable);
                    if (!string.IsNullOrEmpty(call.CallId))
                        pendingToolsById[call.CallId] = mutable;
                }
            }
        }

        FlushAssistants();
        return turns;
    }

    private static RawNode? ParseUserNode(
        JsonElement root, string? uuid, string? parentUuid, bool isMeta, bool isSidechain, DateTimeOffset? ts, int order)
    {
        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return null;
        if (!msg.TryGetProperty("content", out var content))
            return null;

        var text = new StringBuilder();
        var images = new List<ImportedImage>();
        var toolResults = new List<RawToolResult>();

        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                AppendBlockText(text, content.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) continue;
                    switch (ImportHelpers.GetString(block, "type"))
                    {
                        case "text":
                            AppendBlockText(text, ImportHelpers.GetString(block, "text"));
                            break;
                        case "image":
                            if (TryExtractClaudeImage(block) is { } img) images.Add(img);
                            else AppendBlockText(text, "[图片]");
                            break;
                        case "tool_result":
                            toolResults.Add(ParseToolResultBlock(block));
                            break;
                    }
                }
                break;
        }

        return new RawNode(
            IsUser: true,
            Uuid: uuid,
            ParentUuid: parentUuid,
            MessageId: null,
            IsMeta: isMeta,
            IsSidechain: isSidechain,
            Timestamp: ts,
            Order: order,
            Text: text.ToString(),
            Thinking: "",
            Images: images,
            ToolCalls: [],
            ToolResults: toolResults,
            Usage: null);
    }

    private static RawNode? ParseAssistantNode(
        JsonElement root, string? uuid, string? parentUuid, bool isSidechain, DateTimeOffset? ts, int order, ref string? model)
    {
        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return null;

        model ??= ImportHelpers.GetString(msg, "model") ?? ImportHelpers.GetString(root, "requestedModel");
        var messageId = ImportHelpers.GetString(msg, "id");
        var usage = ParseClaudeUsage(msg);

        var text = new StringBuilder();
        var thinking = new StringBuilder();
        var images = new List<ImportedImage>();
        var calls = new List<ImportedToolCall>();

        if (msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                AppendBlockText(text, content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) continue;
                    switch (ImportHelpers.GetString(block, "type"))
                    {
                        case "text":
                            AppendBlockText(text, ImportHelpers.GetString(block, "text"));
                            break;
                        case "thinking":
                            AppendBlockText(thinking, ImportHelpers.GetString(block, "thinking"));
                            break;
                        case "image":
                            if (TryExtractClaudeImage(block) is { } img) images.Add(img);
                            break;
                        case "tool_use":
                        case "server_tool_use":
                        {
                            var id = ImportHelpers.GetString(block, "id") ?? "";
                            var name = ImportHelpers.GetString(block, "name") ?? "tool";
                            var argsJson = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}";
                            calls.Add(new ImportedToolCall(id, name, argsJson));
                            break;
                        }
                    }
                }
            }
        }

        if (text.Length == 0 && thinking.Length == 0 && calls.Count == 0 && images.Count == 0)
            return null;

        return new RawNode(
            IsUser: false,
            Uuid: uuid,
            ParentUuid: parentUuid,
            MessageId: messageId,
            IsMeta: false,
            IsSidechain: isSidechain,
            Timestamp: ts,
            Order: order,
            Text: text.ToString(),
            Thinking: thinking.ToString(),
            Images: images,
            ToolCalls: calls,
            ToolResults: [],
            Usage: usage);
    }

    private static RawToolResult ParseToolResultBlock(JsonElement block)
    {
        var toolUseId = ImportHelpers.GetString(block, "tool_use_id") ?? "";
        var isError = ImportHelpers.GetBool(block, "is_error") == true;
        var sb = new StringBuilder();
        var images = new List<ImportedImage>();

        if (block.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                sb.Append(content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    var ptype = ImportHelpers.GetString(part, "type");
                    if (ptype == "text") AppendBlockText(sb, ImportHelpers.GetString(part, "text"));
                    else if (ptype == "image" && TryExtractClaudeImage(part) is { } img) images.Add(img);
                }
            }
        }

        return new RawToolResult(toolUseId, sb.ToString(), isError, images);
    }

    private static ImportedImage? TryExtractClaudeImage(JsonElement block)
    {
        if (!block.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
            return null;
        if (string.Equals(ImportHelpers.GetString(source, "type"), "base64", StringComparison.OrdinalIgnoreCase))
        {
            var data = ImportHelpers.GetString(source, "data");
            var mime = ImportHelpers.GetString(source, "media_type") ?? "image/png";
            if (!string.IsNullOrWhiteSpace(data))
                return new ImportedImage(null, data, mime);
        }
        return null;
    }

    private static PureUsage? ParseClaudeUsage(JsonElement msg)
    {
        if (!msg.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
        var uncachedIn = ImportHelpers.GetInt64(u, "input_tokens");
        var output = ImportHelpers.GetInt64(u, "output_tokens");
        var cacheRead = ImportHelpers.GetInt64(u, "cache_read_input_tokens");
        var cacheCreate = ImportHelpers.GetInt64(u, "cache_creation_input_tokens");
        if (uncachedIn is null && output is null && cacheRead is null && cacheCreate is null) return null;
        // FUMO 约定 PureUsage.InputTokens 为含缓存总输入，与 NativeEntries.UncachedInput 保持一致。
        var totalInput = (uncachedIn ?? 0) + (cacheRead ?? 0) + (cacheCreate ?? 0);
        var total = totalInput + (output ?? 0);
        return new PureUsage(totalInput, output, total, cacheRead, cacheCreate);
    }

    private static PureUsage MergeUsage(PureUsage? a, PureUsage b)
    {
        if (a is null || a.IsEmpty) return b;
        return new PureUsage(
            InputTokens: (a.InputTokens ?? 0) + (b.InputTokens ?? 0),
            OutputTokens: (a.OutputTokens ?? 0) + (b.OutputTokens ?? 0),
            TotalTokens: (a.TotalTokens ?? 0) + (b.TotalTokens ?? 0),
            CacheReadTokens: a.CacheReadTokens is null && b.CacheReadTokens is null ? null : (a.CacheReadTokens ?? 0) + (b.CacheReadTokens ?? 0),
            CacheWriteTokens: a.CacheWriteTokens is null && b.CacheWriteTokens is null ? null : (a.CacheWriteTokens ?? 0) + (b.CacheWriteTokens ?? 0));
    }

    private ImportedSessionCandidate? TryBuildCandidate(string path, bool isSubagent)
    {
        try
        {
            var (head, tail, bytes) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 64 * 1024, maxTailBytes: 64 * 1024, maxLinesPerEnd: 60);
            if (bytes == 0) return null;

            string? cwd = null;
            string? sessionId = null;
            string? title = null;
            string? firstUser = null;
            string? model = null;
            DateTimeOffset? started = null, updated = null;
            var msgEstimate = 0;

            void ScanLine(string line, bool preferTitle)
            {
                if (line.Length < 8 || !CarriesRelevantRecord(line)) return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;
                    cwd ??= ImportHelpers.GetString(root, "cwd");
                    sessionId ??= ImportHelpers.GetString(root, "sessionId");
                    ImportHelpers.TrackTime(ImportHelpers.ParseTimestamp(root, "timestamp"), ref started, ref updated);
                    var type = ImportHelpers.GetString(root, "type");
                    switch (type)
                    {
                        case "custom-title":
                            title = ImportHelpers.GetString(root, "customTitle") ?? title;
                            break;
                        case "agent-name":
                            if (preferTitle || title is null) title = ImportHelpers.GetString(root, "agentName") ?? title;
                            break;
                        case "summary":
                            title ??= ImportHelpers.GetString(root, "summary");
                            break;
                        case "user":
                            msgEstimate++;
                            if (firstUser is null && ImportHelpers.GetBool(root, "isMeta") != true)
                            {
                                var node = ParseUserNode(root, null, null, false, false, null, 0);
                                if (node is not null && NormalizeUserText(node.Text) is { Length: > 0 } clean)
                                    firstUser = clean;
                            }
                            break;
                        case "assistant":
                            msgEstimate++;
                            if (model is null && root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object)
                                model = ImportHelpers.GetString(m, "model") ?? ImportHelpers.GetString(root, "requestedModel");
                            break;
                    }
                }
                catch (JsonException) { }
            }

            foreach (var l in head) ScanLine(l, preferTitle: false);
            foreach (var l in tail) ScanLine(l, preferTitle: true);

            var extId = ImportHelpers.NormalizeExternalId(sessionId ?? Path.GetFileNameWithoutExtension(path), path);
            var fp = ImportHelpers.ComputeFileFingerprint(path);
            return new ImportedSessionCandidate(
                SourceId: SourceId,
                SourceDisplayName: DisplayName,
                SourceBadge: Badge,
                ExternalId: extId,
                BranchId: "",
                SourcePath: path,
                SourceFingerprint: fp,
                Title: ImportHelpers.SanitizeName(title ?? firstUser, "Claude Code 会话"),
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

    private static bool LooksLikeClaudeJsonl(string path)
    {
        try
        {
            var (head, _, _) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 32 * 1024, maxTailBytes: 0, maxLinesPerEnd: 25);
            foreach (var line in head)
            {
                if (line.Length < 10) continue;
                // 排除 FUMO / Codex / Kimi / Pi 格式。
                if (line.Contains("\"Kind\":", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"session\"", StringComparison.Ordinal) ||
                    line.Contains("\"protocol_version\"", StringComparison.Ordinal))
                    return false;
                if (line.Contains("\"type\":\"user\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"file-history-snapshot\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"custom-title\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"summary\"", StringComparison.Ordinal))
                {
                    if (line.Contains("\"message\"", StringComparison.Ordinal) ||
                        line.Contains("\"sessionId\"", StringComparison.Ordinal) ||
                        line.Contains("\"snapshot\"", StringComparison.Ordinal) ||
                        line.Contains("\"summary\"", StringComparison.Ordinal) ||
                        line.Contains("\"customTitle\"", StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool CarriesRelevantRecord(string line) =>
        line.Contains("\"type\":\"user\"", StringComparison.Ordinal) ||
        line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal) ||
        line.Contains("\"type\":\"summary\"", StringComparison.Ordinal) ||
        line.Contains("\"type\":\"custom-title\"", StringComparison.Ordinal) ||
        line.Contains("\"type\":\"agent-name\"", StringComparison.Ordinal) ||
        line.Contains("\"type\":\"last-prompt\"", StringComparison.Ordinal) ||
        line.Contains("\"type\": \"user\"", StringComparison.Ordinal) ||
        line.Contains("\"type\": \"assistant\"", StringComparison.Ordinal) ||
        line.Contains("\"type\": \"summary\"", StringComparison.Ordinal) ||
        line.Contains("\"type\": \"custom-title\"", StringComparison.Ordinal) ||
        line.Contains("\"type\": \"agent-name\"", StringComparison.Ordinal);

    private static void AppendBlockText(StringBuilder sink, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (sink.Length > 0) sink.Append("\n\n");
        sink.Append(text);
    }

    internal static string? NormalizeUserText(string text)
    {
        var cleaned = StripSystemReminders(text).Trim();
        if (cleaned.Length == 0) return null;
        foreach (var prefix in IgnoredUserPrefixes)
        {
            if (cleaned.StartsWith(prefix, StringComparison.Ordinal))
                return null;
        }
        return cleaned;
    }

    private static string StripSystemReminders(string text)
    {
        const string open = "<system-reminder>";
        const string close = "</system-reminder>";
        var index = text.IndexOf(open, StringComparison.Ordinal);
        if (index < 0) return text;
        var sink = new StringBuilder(text.Length);
        var cursor = 0;
        while (index >= 0)
        {
            sink.Append(text, cursor, index - cursor);
            var end = text.IndexOf(close, index, StringComparison.Ordinal);
            if (end < 0) { cursor = text.Length; break; }
            cursor = end + close.Length;
            index = text.IndexOf(open, cursor, StringComparison.Ordinal);
        }
        if (cursor < text.Length) sink.Append(text, cursor, text.Length - cursor);
        return sink.ToString();
    }

    private sealed record RawToolResult(string ToolUseId, string Content, bool IsError, List<ImportedImage> Images);

    private sealed record RawNode(
        bool IsUser,
        string? Uuid,
        string? ParentUuid,
        string? MessageId,
        bool IsMeta,
        bool IsSidechain,
        DateTimeOffset? Timestamp,
        int Order,
        string Text,
        string Thinking,
        List<ImportedImage> Images,
        List<ImportedToolCall> ToolCalls,
        List<RawToolResult> ToolResults,
        PureUsage? Usage);

    private sealed class MutableToolCall(string callId, string rawName, string argumentsJson)
    {
        public string CallId { get; } = callId;
        public string RawName { get; } = rawName;
        public string ArgumentsJson { get; } = argumentsJson;
        public string? ResultText { get; set; }
        public bool IsError { get; set; }
        public List<ImportedImage> ResultImages { get; } = [];

        public ImportedToolCall ToImmutable() => new(
            CallId, RawName, ArgumentsJson, ResultText, IsError, Cancelled: false, ExitCode: null,
            ResultImages: ResultImages.Count > 0 ? ResultImages.ToArray() : null);
    }

    private sealed class MutableAssistantTurn(string? messageId, DateTimeOffset? timestamp)
    {
        public string? MessageId { get; } = messageId;
        public DateTimeOffset? Timestamp { get; set; } = timestamp;
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public List<ImportedImage> Images { get; } = [];
        public List<MutableToolCall> Tools { get; } = [];
        public PureUsage? Usage { get; set; }
    }
}
