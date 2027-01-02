using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo.Kernel;

namespace FuFuCode.Imports.Sources;

/// <summary>
/// FuFuCode 老会话与跨机迁移统一只读适配器。
/// 完整覆盖 FuFuCode 历代持久化格式：
/// <list type="number">
///   <item>旧版 FUMO v1/v2 <c>.json</c> 快照（<c>sessions/&lt;pid&gt;/fumo/&lt;sid&gt;.json</c> + 旁侧 <c>.json.assets/</c>）；</item>
///   <item>旧版 Pi/OMP 后端树状 <c>.jsonl</c>（<c>sessions/&lt;pid&gt;/&lt;sid&gt;.jsonl</c>，含 <c>type:"session"</c>/<c>id</c>/<c>parentId</c>/<c>compaction</c>）；</item>
///   <item>其他数据根/跨机迁移的现行 FUMO <c>.jsonl</c> 事件日志（含旁侧 <c>.jsonl.assets/</c>）；</item>
///   <item>CLI <c>sessions export --format json</c> 导出的 <c>.json</c> 文件（<c>schemaVersion: 1</c>）。</item>
/// </list>
/// </summary>
public sealed class FuFuCodeLegacyImportSource : ISessionImportSource
{
    public string SourceId => "fufucode";
    public string DisplayName => "FuFuCode 老会话";
    public string Badge => "FuFu";
    public string Description => "FuFuCode 旧版 FUMO .json 快照、旧 Pi/OMP 树状 .jsonl、跨机 FUMO .jsonl 与导出 .json";
    public IReadOnlyList<string> Aliases => ["fufu", "fufucode-legacy", "fumo-legacy", "legacy"];

    public IReadOnlyList<string> DefaultRoots(AppDataLayout targetLayout)
    {
        ArgumentNullException.ThrowIfNull(targetLayout);
        return Directory.Exists(targetLayout.SessionsDirectory)
            ? [targetLayout.SessionsDirectory]
            : [];
    }

    public bool CanSniffPath(string path)
    {
        if (File.Exists(path))
            return DetectFileKind(path) != LegacyFormatKind.Unknown;
        if (!Directory.Exists(path)) return false;

        if (File.Exists(Path.Combine(path, SessionAdoption.MarkerFileName)) ||
            Directory.Exists(Path.Combine(path, "fumo")) ||
            Directory.Exists(Path.Combine(path, "sessions")))
            return true;

        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories)
                         .Concat(Directory.EnumerateFiles(path, "*.jsonl", SearchOption.AllDirectories))
                         .Take(30))
            {
                if (IsIgnoredAuxiliaryFile(f)) continue;
                if (DetectFileKind(f) != LegacyFormatKind.Unknown) return true;
            }
        }
        catch { }
        return false;
    }

    public IEnumerable<ImportedSessionCandidate> Discover(ImportDiscoveryContext context, CancellationToken cancellationToken = default)
    {
        var explicitRoots = context.ExplicitRoots is { Count: > 0 };
        var roots = explicitRoots ? context.ExplicitRoots! : DefaultRoots(context.TargetLayout);
        var activeSessionsRoot = Path.GetFullPath(context.TargetLayout.SessionsDirectory);

        var seen = new HashSet<string>(PlatformFs.PathComparer);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root)) continue;

            if (File.Exists(root))
            {
                var full = Path.GetFullPath(root);
                if (!seen.Add(full) || IsIgnoredAuxiliaryFile(full)) continue;
                var kind = DetectFileKind(full);
                if (kind == LegacyFormatKind.Unknown) continue;
                if (!explicitRoots && IsActiveLiveFumoJournal(full, kind, activeSessionsRoot)) continue;
                if (TryBuildCandidate(full, kind) is { } cand) yield return cand;
                continue;
            }

            if (!Directory.Exists(root)) continue;
            var searchRoot = Directory.Exists(Path.Combine(root, "sessions")) ? Path.Combine(root, "sessions") : root;
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(searchRoot, "*.json", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(searchRoot, "*.jsonl", SearchOption.AllDirectories))
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(file);
                if (!seen.Add(full) || IsIgnoredAuxiliaryFile(full)) continue;
                var kind = DetectFileKind(full);
                if (kind == LegacyFormatKind.Unknown) continue;
                // 默认扫描当前数据根时，绝不把正在使用的现行 fumo/*.jsonl 活会话自己导给自己；
                // 但老版 fumo/*.json 快照、老版非 fumo/ 的 Pi .jsonl，以及 --from 显式指向外部数据根的 .jsonl 均可导入。
                if (IsActiveLiveFumoJournal(full, kind, activeSessionsRoot)) continue;

                if (TryBuildCandidate(full, kind) is { } cand) yield return cand;
            }
        }
    }

    public ImportedSessionDocument Parse(ImportedSessionCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var kind = DetectFileKind(candidate.SourcePath);
        return kind switch
        {
            LegacyFormatKind.FumoJsonSnapshot => ParseLegacyFumoJson(candidate, cancellationToken),
            LegacyFormatKind.PiTreeJsonl => ParsePiTreeJsonl(candidate, cancellationToken),
            LegacyFormatKind.FumoEventLogJsonl => ParseFumoEventLog(candidate, cancellationToken),
            LegacyFormatKind.CliExportJson => ParseCliExportJson(candidate, cancellationToken),
            _ => throw new InvalidDataException($"无法识别 FuFuCode 会话文件格式：{candidate.SourcePath}"),
        };
    }

    private ImportedSessionDocument ParseLegacyFumoJson(ImportedSessionCandidate candidate, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        using var fs = new FileStream(candidate.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = JsonDocument.Parse(fs);
        var root = doc.RootElement;

        var model = ImportHelpers.GetString(root, "modelId");
        var updated = ImportHelpers.ParseTimestamp(root, "updatedAtUtc") ?? candidate.UpdatedUtc;
        var sessionId = ImportHelpers.GetString(root, "sessionId") ?? candidate.ExternalId;
        var assetsDir = candidate.SourcePath + ".assets";

        var pureMessages = new List<PureAgentMessage>();
        if (root.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var msg = JsonSerializer.Deserialize<PureAgentMessage>(item.GetRawText(), CaseInsensitiveJson);
                    if (msg is not null) pureMessages.Add(msg);
                }
                catch (JsonException) { warnings.Add("跳过 1 条无法反序列化的旧 FUMO 消息。"); }
            }
        }

        var turns = ConvertPureMessagesToTurns(pureMessages, assetsDir, warnings);
        var firstUser = turns.FirstOrDefault(t => t.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(sessionId, candidate.SourcePath),
            BranchId: "",
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: candidate.OriginalWorkspace ?? ReadProjectMarkerPath(candidate.SourcePath),
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(candidate.Title ?? firstUser, "FuFuCode 旧会话"),
            StartedUtc: candidate.StartedUtc ?? File.GetCreationTimeUtc(candidate.SourcePath),
            UpdatedUtc: updated ?? File.GetLastWriteTimeUtc(candidate.SourcePath),
            SizeBytes: candidate.SizeBytes,
            IsSubagent: false);

        return new ImportedSessionDocument(origin, turns, warnings);
    }

    private ImportedSessionDocument ParsePiTreeJsonl(ImportedSessionCandidate candidate, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        string? cwd = candidate.OriginalWorkspace ?? ReadProjectMarkerPath(candidate.SourcePath);
        string? sessionId = null;
        string? model = null;
        DateTimeOffset? started = null, updated = null;
        var corrupted = 0;

        var entries = new List<PiRawEntry>();
        var byId = new Dictionary<string, PiRawEntry>(StringComparer.Ordinal);
        string? lastLeafId = null;

        using var fs = ImportHelpers.OpenReadStream(candidate.SourcePath, out _);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 64 * 1024);
        while (sr.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { corrupted++; continue; }

            using (doc)
            {
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                var type = ImportHelpers.GetString(r, "type");
                var ts = ImportHelpers.ParseTimestamp(r, "timestamp");
                ImportHelpers.TrackTime(ts, ref started, ref updated);

                if (type == "session")
                {
                    sessionId ??= ImportHelpers.GetString(r, "id");
                    cwd ??= ImportHelpers.GetString(r, "cwd");
                    continue;
                }
                if (type == "model_change")
                {
                    model = ImportHelpers.GetString(r, "modelId") ?? ImportHelpers.GetString(r, "model") ?? model;
                }

                var id = ImportHelpers.GetString(r, "id");
                var parentId = ImportHelpers.GetString(r, "parentId");
                if (string.IsNullOrEmpty(id)) continue;
                var entry = new PiRawEntry(id, parentId, type ?? "", r.Clone(), ts);
                entries.Add(entry);
                byId[id] = entry;
                lastLeafId = id;
            }
        }

        if (corrupted > 0) warnings.Add($"跳过 {corrupted} 行损坏的 Pi 树 JSONL 记录。");

        // 沿最新叶节点回溯活跃分支。
        var active = new List<PiRawEntry>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var cur = lastLeafId;
        while (!string.IsNullOrEmpty(cur) && visited.Add(cur) && byId.TryGetValue(cur, out var node))
        {
            active.Add(node);
            cur = node.ParentId;
        }
        active.Reverse();

        var turns = new List<ImportedTurnItem>();
        var toolsById = new Dictionary<string, MutableLegacyTool>(StringComparer.Ordinal);
        var owners = new List<(int TurnIndex, List<MutableLegacyTool> Tools)>();

        foreach (var entry in active)
        {
            var r = entry.Raw;
            if (entry.Type is "compaction" or "branch_summary")
            {
                var summary = ImportHelpers.GetString(r, "summary");
                if (!string.IsNullOrWhiteSpace(summary))
                    turns.Add(new ImportedTurnItem(PureAgentRole.User, summary.Trim(), Timestamp: entry.Timestamp, IsCompactionSummary: true));
                continue;
            }
            if (entry.Type != "message" || !r.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
                continue;

            var role = ImportHelpers.GetString(msg, "role");
            if (role == "toolResult")
            {
                var cid = ImportHelpers.GetString(msg, "toolCallId") ?? "";
                var (outText, outImgs) = ExtractPiBlocks(msg, out _, out _);
                var isErr = ImportHelpers.GetBool(msg, "isError") == true;
                if (!string.IsNullOrEmpty(cid) && toolsById.TryGetValue(cid, out var mt))
                {
                    mt.ResultText = outText;
                    mt.IsError = isErr;
                    if (outImgs.Count > 0) mt.ResultImages.AddRange(outImgs);
                }
            }
            else if (role == "user")
            {
                var (text, imgs) = ExtractPiBlocks(msg, out _, out _);
                if (string.IsNullOrWhiteSpace(text) && imgs.Count == 0) continue;
                turns.Add(new ImportedTurnItem(PureAgentRole.User, text.Trim(),
                    Images: imgs.Count > 0 ? imgs.ToArray() : null, Timestamp: entry.Timestamp));
            }
            else if (role == "assistant")
            {
                var (text, imgs) = ExtractPiBlocks(msg, out var thinking, out var calls);
                var usage = ParsePiUsage(msg);
                if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(thinking) && calls.Count == 0 && imgs.Count == 0)
                    continue;
                var idx = turns.Count;
                turns.Add(new ImportedTurnItem(PureAgentRole.Assistant, text.Trim(),
                    string.IsNullOrWhiteSpace(thinking) ? null : thinking.Trim(),
                    ToolCalls: null,
                    Images: imgs.Count > 0 ? imgs.ToArray() : null,
                    Usage: usage,
                    Timestamp: entry.Timestamp));
                if (calls.Count > 0)
                {
                    var list = new List<MutableLegacyTool>(calls.Count);
                    foreach (var c in calls)
                    {
                        var mt = new MutableLegacyTool(c.CallId, c.RawName, c.ArgumentsJson);
                        list.Add(mt);
                        if (!string.IsNullOrEmpty(c.CallId)) toolsById[c.CallId] = mt;
                    }
                    owners.Add((idx, list));
                }
            }
        }

        foreach (var (idx, list) in owners)
            turns[idx] = turns[idx] with { ToolCalls = list.Select(t => t.ToImmutable()).ToArray() };

        var firstUser = turns.FirstOrDefault(t => t.Role == PureAgentRole.User && !t.IsCompactionSummary && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(sessionId ?? candidate.ExternalId, candidate.SourcePath),
            BranchId: "",
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: cwd,
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(candidate.Title ?? firstUser, "FuFuCode Pi 旧会话"),
            StartedUtc: started ?? candidate.StartedUtc,
            UpdatedUtc: updated ?? File.GetLastWriteTimeUtc(candidate.SourcePath),
            SizeBytes: candidate.SizeBytes,
            IsSubagent: false);

        return new ImportedSessionDocument(origin, turns, warnings);
    }

    private ImportedSessionDocument ParseFumoEventLog(ImportedSessionCandidate candidate, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        using var fs = new FileStream(candidate.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var events = KernelEventLog.Parse(fs);
        cancellationToken.ThrowIfCancellationRequested();

        var transcript = ContextRenderer.Transcript(events);
        var model = events.LastOrDefault(e => e.Frame?.Model is { Length: > 0 })?.Frame?.Model
            ?? events.LastOrDefault(e => e.Selection?.Model is { Length: > 0 })?.Selection?.Model;
        var started = events.FirstOrDefault(e => e.Timestamp is not null)?.Timestamp;
        var updated = events.LastOrDefault(e => e.Timestamp is not null)?.Timestamp;
        var assetsDir = candidate.SourcePath + ".assets";

        var turns = ConvertPureMessagesToTurns(transcript, assetsDir, warnings);
        var firstUser = turns.FirstOrDefault(t => t.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(candidate.ExternalId, candidate.SourcePath),
            BranchId: "",
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: candidate.OriginalWorkspace ?? ReadProjectMarkerPath(candidate.SourcePath),
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(candidate.Title ?? firstUser, "FuFuCode 迁移会话"),
            StartedUtc: started ?? candidate.StartedUtc,
            UpdatedUtc: updated ?? File.GetLastWriteTimeUtc(candidate.SourcePath),
            SizeBytes: candidate.SizeBytes,
            IsSubagent: false);

        return new ImportedSessionDocument(origin, turns, warnings);
    }

    private ImportedSessionDocument ParseCliExportJson(ImportedSessionCandidate candidate, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        using var fs = new FileStream(candidate.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = JsonDocument.Parse(fs);
        var root = doc.RootElement;

        string? sessionId = null, name = null, project = null, model = null;
        DateTimeOffset? exportedAt = ImportHelpers.ParseTimestamp(root, "exportedAtUtc");
        if (root.TryGetProperty("session", out var sess) && sess.ValueKind == JsonValueKind.Object)
        {
            sessionId = ImportHelpers.GetString(sess, "id");
            name = ImportHelpers.GetString(sess, "name");
            project = ImportHelpers.GetString(sess, "project");
            model = ImportHelpers.GetString(sess, "modelId");
        }

        var turns = new List<ImportedTurnItem>();
        var toolsById = new Dictionary<string, MutableLegacyTool>(StringComparer.Ordinal);
        var owners = new List<(int TurnIndex, List<MutableLegacyTool> Tools)>();

        if (root.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in msgs.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (m.ValueKind != JsonValueKind.Object) continue;
                var role = ImportHelpers.GetString(m, "role");
                var text = ImportHelpers.GetString(m, "text") ?? "";
                if (role == "user")
                {
                    if (!string.IsNullOrWhiteSpace(text))
                        turns.Add(new ImportedTurnItem(PureAgentRole.User, text.Trim()));
                }
                else if (role == "assistant")
                {
                    var calls = new List<MutableLegacyTool>();
                    if (m.TryGetProperty("toolCalls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in tcArr.EnumerateArray())
                        {
                            var cid = ImportHelpers.GetString(tc, "id") ?? "";
                            var tname = ImportHelpers.GetString(tc, "name") ?? "tool";
                            var targs = ImportHelpers.GetString(tc, "arguments") ?? "{}";
                            var mt = new MutableLegacyTool(cid, tname, targs);
                            calls.Add(mt);
                            if (!string.IsNullOrEmpty(cid)) toolsById[cid] = mt;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(text) && calls.Count == 0) continue;
                    var idx = turns.Count;
                    turns.Add(new ImportedTurnItem(PureAgentRole.Assistant, text.Trim()));
                    if (calls.Count > 0) owners.Add((idx, calls));
                }
                else if (role == "toolResult" && ImportHelpers.GetString(m, "toolCallId") is { Length: > 0 } cid &&
                         toolsById.TryGetValue(cid, out var target))
                {
                    target.ResultText = text;
                }
            }
        }

        foreach (var (idx, list) in owners)
            turns[idx] = turns[idx] with { ToolCalls = list.Select(t => t.ToImmutable()).ToArray() };

        var firstUser = turns.FirstOrDefault(t => t.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(sessionId ?? candidate.ExternalId, candidate.SourcePath),
            BranchId: "",
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: project ?? candidate.OriginalWorkspace,
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(name ?? firstUser, "FuFuCode 导出会话"),
            StartedUtc: exportedAt,
            UpdatedUtc: exportedAt ?? File.GetLastWriteTimeUtc(candidate.SourcePath),
            SizeBytes: candidate.SizeBytes,
            IsSubagent: false);

        return new ImportedSessionDocument(origin, turns, warnings);
    }

    private static List<ImportedTurnItem> ConvertPureMessagesToTurns(
        IReadOnlyList<PureAgentMessage> messages,
        string assetsDir,
        List<string> warnings)
    {
        var turns = new List<ImportedTurnItem>();
        var toolsById = new Dictionary<string, MutableLegacyTool>(StringComparer.Ordinal);
        var owners = new List<(int TurnIndex, List<MutableLegacyTool> Tools)>();

        foreach (var msg in messages)
        {
            if (msg.Role == PureAgentRole.System) continue;
            if (PromptSectionEngine.IsKernelNote(msg) || NativeCSharpChatSession.IsBackgroundNotificationNote(msg)) continue;
            if (msg.Role == PureAgentRole.User && msg.Content.StartsWith("[预算提示]", StringComparison.Ordinal)) continue;

            var imgs = MapPureImages(msg.Images, assetsDir, warnings);
            if (msg.Role == PureAgentRole.Tool)
            {
                if (!string.IsNullOrEmpty(msg.ToolCallId) && toolsById.TryGetValue(msg.ToolCallId, out var mt))
                {
                    mt.ResultText = msg.Content;
                    mt.IsError = msg.ToolIsError == true;
                    mt.Cancelled = msg.ToolCancelled == true;
                    mt.ExitCode = msg.ToolExitCode;
                    if (imgs is { Count: > 0 }) mt.ResultImages.AddRange(imgs);
                }
                continue;
            }

            if (msg.Role == PureAgentRole.User)
            {
                if (string.IsNullOrWhiteSpace(msg.Content) && imgs is not { Count: > 0 }) continue;
                turns.Add(new ImportedTurnItem(PureAgentRole.User, msg.Content.Trim(), Images: imgs));
            }
            else if (msg.Role == PureAgentRole.Assistant)
            {
                var hasCalls = msg.ToolCalls is { Count: > 0 };
                if (string.IsNullOrWhiteSpace(msg.Content) && string.IsNullOrWhiteSpace(msg.ReasoningContent) && !hasCalls && imgs is not { Count: > 0 })
                    continue;
                var idx = turns.Count;
                turns.Add(new ImportedTurnItem(
                    PureAgentRole.Assistant,
                    msg.Content.Trim(),
                    string.IsNullOrWhiteSpace(msg.ReasoningContent) ? null : msg.ReasoningContent.Trim(),
                    ToolCalls: null,
                    Images: imgs,
                    Usage: msg.Usage));
                if (hasCalls)
                {
                    var list = new List<MutableLegacyTool>(msg.ToolCalls!.Count);
                    foreach (var c in msg.ToolCalls!)
                    {
                        var mt = new MutableLegacyTool(c.Id, c.Name, c.ArgumentsJson);
                        list.Add(mt);
                        if (!string.IsNullOrEmpty(c.Id)) toolsById[c.Id] = mt;
                    }
                    owners.Add((idx, list));
                }
            }
        }

        foreach (var (idx, list) in owners)
            turns[idx] = turns[idx] with { ToolCalls = list.Select(t => t.ToImmutable()).ToArray() };

        return turns;
    }

    private static IReadOnlyList<ImportedImage>? MapPureImages(
        IReadOnlyList<PureImageAttachment>? attachments,
        string assetsDir,
        List<string> warnings)
    {
        if (attachments is not { Count: > 0 }) return null;
        var list = new List<ImportedImage>(attachments.Count);
        foreach (var a in attachments)
        {
            if (!string.IsNullOrWhiteSpace(a.Base64Data))
            {
                list.Add(new ImportedImage(null, a.Base64Data, a.MimeType));
            }
            else if (!string.IsNullOrWhiteSpace(a.FilePath))
            {
                var resolved = Path.IsPathRooted(a.FilePath)
                    ? a.FilePath
                    : Path.Combine(assetsDir, Path.GetFileName(a.FilePath));
                if (!File.Exists(resolved))
                {
                    var fallback = Path.Combine(assetsDir, Path.GetFileName(a.FilePath));
                    if (File.Exists(fallback)) resolved = fallback;
                }
                if (File.Exists(resolved))
                    list.Add(new ImportedImage(null, null, a.MimeType, SourceFilePath: resolved));
                else
                    warnings.Add($"旧 FuFuCode 会话引用的图片缺失：{Path.GetFileName(a.FilePath)}");
            }
        }
        return list.Count > 0 ? list : null;
    }

    private static (string Text, List<ImportedImage> Images) ExtractPiBlocks(
        JsonElement msg,
        out string thinking,
        out List<ImportedToolCall> calls)
    {
        var text = new StringBuilder();
        var think = new StringBuilder();
        var imgs = new List<ImportedImage>();
        calls = [];

        if (msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
                text.Append(content.GetString());
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in content.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object) continue;
                    switch (ImportHelpers.GetString(b, "type"))
                    {
                        case "text":
                            var t = ImportHelpers.GetString(b, "text");
                            if (!string.IsNullOrWhiteSpace(t)) { if (text.Length > 0) text.Append("\n\n"); text.Append(t); }
                            break;
                        case "thinking":
                            var th = ImportHelpers.GetString(b, "thinking");
                            if (!string.IsNullOrWhiteSpace(th)) { if (think.Length > 0) think.Append("\n\n"); think.Append(th); }
                            break;
                        case "toolCall":
                        {
                            var cid = ImportHelpers.GetString(b, "id") ?? "";
                            var name = ImportHelpers.GetString(b, "name") ?? "tool";
                            var args = b.TryGetProperty("arguments", out var a) && a.ValueKind != JsonValueKind.Null ? a.GetRawText() : "{}";
                            calls.Add(new ImportedToolCall(cid, name, args));
                            break;
                        }
                        case "image":
                        {
                            var data = ImportHelpers.GetString(b, "data");
                            var mime = ImportHelpers.GetString(b, "mimeType") ?? "image/png";
                            if (!string.IsNullOrWhiteSpace(data)) imgs.Add(new ImportedImage(null, data, mime));
                            break;
                        }
                    }
                }
            }
        }
        thinking = think.ToString();
        return (text.ToString(), imgs);
    }

    private static PureUsage? ParsePiUsage(JsonElement msg)
    {
        if (!msg.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
        var inputUncached = ImportHelpers.GetInt64(u, "input");
        var output = ImportHelpers.GetInt64(u, "output");
        var cacheRead = ImportHelpers.GetInt64(u, "cacheRead");
        var cacheWrite = ImportHelpers.GetInt64(u, "cacheWrite");
        var total = ImportHelpers.GetInt64(u, "totalTokens");
        if (inputUncached is null && output is null && total is null) return null;
        var totalIn = (inputUncached ?? 0) + (cacheRead ?? 0) + (cacheWrite ?? 0);
        return new PureUsage(totalIn, output, total ?? (totalIn + (output ?? 0)), cacheRead, cacheWrite);
    }

    private ImportedSessionCandidate? TryBuildCandidate(string path, LegacyFormatKind kind)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return null;

            string? cwd = ReadProjectMarkerPath(path);
            string? title = null;
            string? model = null;
            string? extId = Path.GetFileNameWithoutExtension(path);
            DateTimeOffset? started = null, updated = info.LastWriteTimeUtc;
            var msgEstimate = 0;

            if (kind == LegacyFormatKind.FumoJsonSnapshot)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var r = doc.RootElement;
                model = ImportHelpers.GetString(r, "modelId");
                updated = ImportHelpers.ParseTimestamp(r, "updatedAtUtc") ?? updated;
                extId = ImportHelpers.GetString(r, "sessionId") ?? extId;
                if (r.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    msgEstimate = arr.GetArrayLength();
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object) continue;
                        var roleProp = m.TryGetProperty("Role", out var rp) ? rp : (m.TryGetProperty("role", out var rp2) ? rp2 : default);
                        var isUser = (roleProp.ValueKind == JsonValueKind.Number && roleProp.TryGetInt32(out var rn) && rn == (int)PureAgentRole.User) ||
                                     (roleProp.ValueKind == JsonValueKind.String && string.Equals(roleProp.GetString(), "user", StringComparison.OrdinalIgnoreCase));
                        if (!isUser) continue;
                        var content = ImportHelpers.GetString(m, "Content") ?? ImportHelpers.GetString(m, "content");
                        if (!string.IsNullOrWhiteSpace(content) && !PromptSectionEngine.IsKernelNoteContent(content))
                        {
                            title = content;
                            break;
                        }
                    }
                }
            }
            else if (kind == LegacyFormatKind.CliExportJson)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var r = doc.RootElement;
                if (r.TryGetProperty("session", out var sess) && sess.ValueKind == JsonValueKind.Object)
                {
                    extId = ImportHelpers.GetString(sess, "id") ?? extId;
                    title = ImportHelpers.GetString(sess, "name");
                    cwd = ImportHelpers.GetString(sess, "project") ?? cwd;
                    model = ImportHelpers.GetString(sess, "modelId");
                }
                updated = ImportHelpers.ParseTimestamp(r, "exportedAtUtc") ?? updated;
                if (r.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    msgEstimate = arr.GetArrayLength();
            }
            else if (kind is LegacyFormatKind.PiTreeJsonl or LegacyFormatKind.FumoEventLogJsonl)
            {
                var (head, tail, _) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 48 * 1024, maxTailBytes: 24 * 1024, maxLinesPerEnd: 40);
                foreach (var l in head.Concat(tail))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(l);
                        var r = doc.RootElement;
                        if (r.ValueKind != JsonValueKind.Object) continue;
                        if (kind == LegacyFormatKind.PiTreeJsonl)
                        {
                            if (ImportHelpers.GetString(r, "type") == "session")
                            {
                                extId = ImportHelpers.GetString(r, "id") ?? extId;
                                cwd ??= ImportHelpers.GetString(r, "cwd");
                            }
                            if (ImportHelpers.GetString(r, "type") == "message") msgEstimate++;
                            ImportHelpers.TrackTime(ImportHelpers.ParseTimestamp(r, "timestamp"), ref started, ref updated);
                        }
                        else
                        {
                            if (ImportHelpers.GetString(r, "Kind") == "message")
                            {
                                msgEstimate++;
                                if (title is null && r.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.Object)
                                {
                                    var rp = m.TryGetProperty("Role", out var rv) ? rv : default;
                                    if (rp.ValueKind == JsonValueKind.Number && rp.TryGetInt32(out var rn) && rn == (int)PureAgentRole.User)
                                    {
                                        var txt = ImportHelpers.GetString(m, "Content");
                                        if (!string.IsNullOrWhiteSpace(txt) && !PromptSectionEngine.IsKernelNoteContent(txt))
                                            title = txt;
                                    }
                                }
                            }
                            ImportHelpers.TrackTime(ImportHelpers.ParseTimestamp(r, "Timestamp"), ref started, ref updated);
                        }
                    }
                    catch (JsonException) { }
                }
            }

            var kindTag = kind switch
            {
                LegacyFormatKind.FumoJsonSnapshot => "legacy-json",
                LegacyFormatKind.PiTreeJsonl => "legacy-pi",
                LegacyFormatKind.CliExportJson => "export-json",
                _ => "fumo-jsonl",
            };
            return new ImportedSessionCandidate(
                SourceId: SourceId,
                SourceDisplayName: DisplayName,
                SourceBadge: Badge,
                ExternalId: ImportHelpers.NormalizeExternalId($"{kindTag}:{extId}", path),
                BranchId: "",
                SourcePath: path,
                SourceFingerprint: ImportHelpers.ComputeFileFingerprint(path),
                Title: ImportHelpers.SanitizeName(title, "FuFuCode 旧会话"),
                OriginalWorkspace: cwd,
                SourceModel: model,
                StartedUtc: started,
                UpdatedUtc: updated,
                MessageCountEstimate: msgEstimate,
                SizeBytes: info.Length,
                IsSubagent: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsActiveLiveFumoJournal(string fullPath, LegacyFormatKind kind, string activeSessionsRoot)
    {
        if (kind != LegacyFormatKind.FumoEventLogJsonl) return false;
        if (!ImportHelpers.IsUnder(fullPath, activeSessionsRoot)) return false;
        var parentName = Path.GetFileName(Path.GetDirectoryName(fullPath) ?? "");
        return string.Equals(parentName, "fumo", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredAuxiliaryFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals(SessionAdoption.MarkerFileName, StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".subagents.json", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".", StringComparison.Ordinal);
    }

    private static string? ReadProjectMarkerPath(string sessionFilePath)
    {
        var dir = Path.GetDirectoryName(sessionFilePath);
        for (var i = 0; i < 3 && !string.IsNullOrEmpty(dir); i++)
        {
            var marker = Path.Combine(dir, SessionAdoption.MarkerFileName);
            if (File.Exists(marker))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(marker));
                    if (ImportHelpers.GetString(doc.RootElement, "path") is { Length: > 0 } p)
                        return p;
                }
                catch { }
            }
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static LegacyFormatKind DetectFileKind(string path)
    {
        try
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var (head, _, bytes) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 8192, maxTailBytes: 0, maxLinesPerEnd: 40);
                if (bytes == 0 || bytes > 256L * 1024 * 1024) return LegacyFormatKind.Unknown;
                var snippet = string.Join('\n', head);
                if (snippet.Contains("\"schemaVersion\"", StringComparison.Ordinal) && snippet.Contains("\"session\"", StringComparison.Ordinal) && snippet.Contains("\"messages\"", StringComparison.Ordinal))
                    return LegacyFormatKind.CliExportJson;
                if (snippet.Contains("\"version\"", StringComparison.Ordinal) && snippet.Contains("\"messages\"", StringComparison.Ordinal))
                    return LegacyFormatKind.FumoJsonSnapshot;
                return LegacyFormatKind.Unknown;
            }
            if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                var (head, _, bytes) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 16 * 1024, maxTailBytes: 0, maxLinesPerEnd: 10);
                if (bytes == 0) return LegacyFormatKind.Unknown;
                foreach (var line in head)
                {
                    if (line.Contains("\"Kind\":", StringComparison.Ordinal) && line.Contains("\"Sequence\":", StringComparison.Ordinal))
                        return LegacyFormatKind.FumoEventLogJsonl;
                    if (line.Contains("\"type\":\"session\"", StringComparison.Ordinal) ||
                        (line.Contains("\"type\":\"message\"", StringComparison.Ordinal) && line.Contains("\"parentId\":", StringComparison.Ordinal)))
                        return LegacyFormatKind.PiTreeJsonl;
                }
            }
        }
        catch { }
        return LegacyFormatKind.Unknown;
    }

    private enum LegacyFormatKind
    {
        Unknown,
        FumoJsonSnapshot,
        PiTreeJsonl,
        FumoEventLogJsonl,
        CliExportJson,
    }

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private sealed record PiRawEntry(string Id, string? ParentId, string Type, JsonElement Raw, DateTimeOffset? Timestamp);

    private sealed class MutableLegacyTool(string callId, string rawName, string argumentsJson)
    {
        public string CallId { get; } = callId;
        public string RawName { get; } = rawName;
        public string ArgumentsJson { get; } = argumentsJson;
        public string? ResultText { get; set; }
        public bool IsError { get; set; }
        public bool Cancelled { get; set; }
        public int? ExitCode { get; set; }
        public List<ImportedImage> ResultImages { get; } = [];

        public ImportedToolCall ToImmutable() => new(CallId, RawName, ArgumentsJson, ResultText, IsError, Cancelled, ExitCode,
            ResultImages.Count > 0 ? ResultImages.ToArray() : null);
    }
}
