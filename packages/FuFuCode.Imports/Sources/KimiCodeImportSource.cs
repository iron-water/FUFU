using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using Fumo.Kernel;

namespace FuFuCode.Imports.Sources;

/// <summary>
/// Kimi Code CLI（<c>~/.kimi-code/sessions/&lt;wd&gt;/&lt;sessionId&gt;/agents/main/wire.jsonl</c> 及经典 <c>~/.kimi/sessions/.../context.jsonl</c>、导出 <c>.zip</c>）只读适配器。
/// 支持 <c>session_index.jsonl</c> 与 <c>state.json</c> 元数据联查，精准过滤 <c>origin.kind == "injection"</c> 内部提示注入，
/// 优先提取 <c>agent.message.appended</c> 结构化对话流并自动回退至 <c>turn.prompt</c> / <c>context.append_message</c> / <c>context.append_loop_event</c>。
/// </summary>
public sealed class KimiCodeImportSource : ISessionImportSource
{
    private const long MaxZipEntryBytes = 128L * 1024 * 1024;

    public string SourceId => "kimicode";
    public string DisplayName => "Kimi Code";
    public string Badge => "Kimi";
    public string Description => "Kimi Code CLI 会话日志（~/.kimi-code / ~/.kimi，支持 wire.jsonl、context.jsonl 与导出 .zip）";
    public IReadOnlyList<string> Aliases => ["kimi", "kimi-code", "kimi-cli"];

    public IReadOnlyList<string> DefaultRoots(AppDataLayout targetLayout)
    {
        var roots = new List<string>();
        foreach (var envName in new[] { "KIMI_CODE_HOME", "KIMI_SHARE_DIR" })
        {
            var env = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(env)) roots.Add(env.Trim());
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            roots.Add(Path.Combine(home, ".kimi-code"));
            roots.Add(Path.Combine(home, ".kimi"));
        }
        return roots.Distinct(PlatformFs.PathComparer).ToArray();
    }

    public bool CanSniffPath(string path)
    {
        if (File.Exists(path))
        {
            var name = Path.GetFileName(path);
            if (name.Equals("wire.jsonl", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("context.jsonl", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return LooksLikeKimiZip(path);
            return path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && LooksLikeKimiJsonl(path);
        }
        if (!Directory.Exists(path)) return false;

        if (File.Exists(Path.Combine(path, "session_index.jsonl")) ||
            File.Exists(Path.Combine(path, "state.json")) ||
            File.Exists(Path.Combine(path, "agents", "main", "wire.jsonl")) ||
            File.Exists(Path.Combine(path, "context.jsonl")))
            return true;

        var sessionsDir = Path.Combine(path, "sessions");
        if (Directory.Exists(sessionsDir))
        {
            try
            {
                return Directory.EnumerateFiles(sessionsDir, "wire.jsonl", SearchOption.AllDirectories).Any() ||
                       Directory.EnumerateFiles(sessionsDir, "context.jsonl", SearchOption.AllDirectories).Any();
            }
            catch { }
        }
        try
        {
            return Directory.EnumerateFiles(path, "wire.jsonl", SearchOption.AllDirectories).Any() ||
                   Directory.EnumerateFiles(path, "context.jsonl", SearchOption.AllDirectories).Any();
        }
        catch { return false; }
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
                if (!seen.Add(full)) continue;
                if (full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && LooksLikeKimiZip(full))
                {
                    if (TryBuildZipCandidate(full) is { } zipCand) yield return zipCand;
                }
                else if (full.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                         (Path.GetFileName(full).Equals("wire.jsonl", StringComparison.OrdinalIgnoreCase) ||
                          Path.GetFileName(full).Equals("context.jsonl", StringComparison.OrdinalIgnoreCase) ||
                          LooksLikeKimiJsonl(full)))
                {
                    var isSub = IsSubagentWirePath(full);
                    if (!isSub || context.IncludeSubagents)
                    {
                        var stateFile = FindSiblingStateJson(full);
                        if (TryBuildFileCandidate(full, stateFile, indexMap: null, isSub) is { } fileCand)
                            yield return fileCand;
                    }
                }
                continue;
            }

            if (!Directory.Exists(root)) continue;
            var indexMap = LoadSessionIndex(root);
            var searchRoot = Directory.Exists(Path.Combine(root, "sessions")) ? Path.Combine(root, "sessions") : root;

            List<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(searchRoot, "wire.jsonl", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(searchRoot, "context.jsonl", SearchOption.AllDirectories))
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(file);
                if (!seen.Add(full)) continue;
                var isSub = IsSubagentWirePath(full);
                if (isSub && !context.IncludeSubagents) continue;

                // 同一会话目录同时存在 agents/main/wire.jsonl 和 context.jsonl 时，优先以 wire.jsonl 为准避免重复。
                if (Path.GetFileName(full).Equals("context.jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    var siblingWire = Path.Combine(Path.GetDirectoryName(full)!, "agents", "main", "wire.jsonl");
                    if (File.Exists(siblingWire)) continue;
                }

                var stateFile = FindSiblingStateJson(full);
                if (TryBuildFileCandidate(full, stateFile, indexMap, isSub) is { } item)
                    yield return item;
            }
        }
    }

    public ImportedSessionDocument Parse(ImportedSessionCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return ParseZip(candidate, cancellationToken);

        using var stream = ImportHelpers.OpenReadStream(candidate.SourcePath, out _);
        return ParseStream(stream, candidate, cancellationToken);
    }

    internal ImportedSessionDocument ParseStream(Stream stream, ImportedSessionCandidate candidate, CancellationToken cancellationToken = default)
    {
        var state = ReadStateMetadata(candidate.AuxiliaryPath);
        var fileName = Path.GetFileName(candidate.SourcePath);
        var isContextFormat = fileName.Equals("context.jsonl", StringComparison.OrdinalIgnoreCase);

        var warnings = new List<string>();
        var appendedTurns = new List<ImportedTurnItem>();
        var appendedTools = new Dictionary<string, MutableKimiTool>(StringComparer.Ordinal);
        var appendedToolOwners = new List<(int TurnIndex, List<MutableKimiTool> Tools)>();

        var loopTurns = new List<ImportedTurnItem>();
        var loopText = new StringBuilder();
        var loopThinking = new StringBuilder();
        var loopTools = new List<MutableKimiTool>();
        var loopToolsById = new Dictionary<string, MutableKimiTool>(StringComparer.Ordinal);
        PureUsage? loopUsage = null;
        DateTimeOffset? loopTs = null;

        var openAiTurns = new List<ImportedTurnItem>();
        var openAiTools = new Dictionary<string, MutableKimiTool>(StringComparer.Ordinal);
        var openAiToolOwners = new List<(int TurnIndex, List<MutableKimiTool> Tools)>();

        string? cwd = state?.Cwd ?? candidate.OriginalWorkspace;
        string? title = state?.Title ?? candidate.Title;
        string? model = candidate.SourceModel;
        DateTimeOffset? started = state?.CreatedAt ?? candidate.StartedUtc;
        DateTimeOffset? updated = state?.UpdatedAt ?? candidate.UpdatedUtc;
        var corruptedLines = 0;
        var sawWireEvent = false;

        void FlushLoopAssistant()
        {
            var text = loopText.ToString().Trim();
            var think = loopThinking.ToString().Trim();
            var calls = loopTools.Count > 0 ? loopTools.Select(t => t.ToImmutable()).ToArray() : null;
            if (text.Length == 0 && think.Length == 0 && calls is null) return;
            loopTurns.Add(new ImportedTurnItem(
                PureAgentRole.Assistant, text, think.Length > 0 ? think : null, calls, null, loopUsage, loopTs));
            loopText.Clear();
            loopThinking.Clear();
            loopTools.Clear();
            loopToolsById.Clear();
            loopUsage = null;
            loopTs = null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 64 * 1024, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length < 6) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { corruptedLines++; continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var ts = ImportHelpers.ParseTimestamp(root, "time") ?? ImportHelpers.ParseTimestamp(root, "timestamp");
                ImportHelpers.TrackTime(ts, ref started, ref updated);

                var type = ImportHelpers.GetString(root, "type");
                var role = ImportHelpers.GetString(root, "role");

                if (type is not null)
                {
                    sawWireEvent = true;
                    switch (type)
                    {
                        case "llm.request":
                        case "usage.record":
                            model ??= ImportHelpers.GetString(root, "model") ?? ImportHelpers.GetString(root, "modelAlias");
                            if (type == "usage.record" && root.TryGetProperty("usage", out var uRec) && TryParseKimiUsage(uRec) is { } uParsed)
                                loopUsage = uParsed;
                            break;

                        case "config.update":
                        case "profile.bind":
                            model ??= ImportHelpers.GetString(root, "modelAlias");
                            break;

                        case "agent.message.appended":
                            ParseAgentMessageAppended(root, ts, appendedTurns, appendedTools, appendedToolOwners, ref model);
                            break;

                        case "turn.prompt":
                            if (!IsInjectionOrigin(root))
                            {
                                FlushLoopAssistant();
                                var (promptText, promptImages) = ExtractKimiContent(root, "input");
                                if (!string.IsNullOrWhiteSpace(promptText) || promptImages.Count > 0)
                                    loopTurns.Add(new ImportedTurnItem(PureAgentRole.User, promptText.Trim(),
                                        Images: promptImages.Count > 0 ? promptImages.ToArray() : null, Timestamp: ts));
                            }
                            break;

                        case "context.append_message":
                            if (root.TryGetProperty("message", out var cMsg) && cMsg.ValueKind == JsonValueKind.Object)
                            {
                                if (IsInjectionOrigin(cMsg)) break;
                                var cRole = ImportHelpers.GetString(cMsg, "role");
                                if (cRole == "tool")
                                {
                                    var callId = ImportHelpers.GetString(cMsg, "toolCallId") ?? ImportHelpers.GetString(cMsg, "tool_call_id") ?? "";
                                    var (outText, _) = ExtractKimiContent(cMsg, "content");
                                    if (!string.IsNullOrEmpty(callId) && loopToolsById.TryGetValue(callId, out var t))
                                        t.ResultText = outText;
                                }
                                else if (cRole == "user")
                                {
                                    // 若 turn.prompt 已记录同一文本则跳过重复。
                                    var (uText, uImages) = ExtractKimiContent(cMsg, "content");
                                    var trimmed = uText.Trim();
                                    if (trimmed.Length == 0 && uImages.Count == 0) break;
                                    if (loopTurns.Count > 0 && loopTurns[^1].Role == PureAgentRole.User &&
                                        string.Equals(loopTurns[^1].Content, trimmed, StringComparison.Ordinal))
                                        break;
                                    FlushLoopAssistant();
                                    loopTurns.Add(new ImportedTurnItem(PureAgentRole.User, trimmed,
                                        Images: uImages.Count > 0 ? uImages.ToArray() : null, Timestamp: ts));
                                }
                                else if (cRole == "assistant")
                                {
                                    var (aText, aThink, aImages, aCalls) = ExtractKimiAssistantParts(cMsg);
                                    if (!string.IsNullOrWhiteSpace(aThink))
                                    {
                                        if (loopThinking.Length > 0) loopThinking.Append("\n\n");
                                        loopThinking.Append(aThink);
                                    }
                                    if (!string.IsNullOrWhiteSpace(aText))
                                    {
                                        if (loopText.Length > 0) loopText.Append("\n\n");
                                        loopText.Append(aText);
                                    }
                                    foreach (var c in aCalls)
                                    {
                                        var mt = new MutableKimiTool(c.CallId, c.RawName, c.ArgumentsJson);
                                        loopTools.Add(mt);
                                        if (!string.IsNullOrEmpty(c.CallId)) loopToolsById[c.CallId] = mt;
                                    }
                                    loopTs ??= ts;
                                }
                            }
                            break;

                        case "context.append_loop_event":
                            if (root.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.Object)
                            {
                                var evType = ImportHelpers.GetString(ev, "type");
                                if (evType == "content.part" && ev.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object)
                                {
                                    var pType = ImportHelpers.GetString(part, "type");
                                    if (pType is "think" or "thinking")
                                    {
                                        var th = ImportHelpers.GetString(part, "think") ?? ImportHelpers.GetString(part, "text");
                                        if (!string.IsNullOrWhiteSpace(th))
                                        {
                                            if (loopThinking.Length > 0) loopThinking.Append('\n');
                                            loopThinking.Append(th);
                                            loopTs ??= ts;
                                        }
                                    }
                                    else if (pType == "text")
                                    {
                                        var tx = ImportHelpers.GetString(part, "text");
                                        if (!string.IsNullOrWhiteSpace(tx))
                                        {
                                            loopText.Append(tx);
                                            loopTs ??= ts;
                                        }
                                    }
                                }
                                else if (evType is "tool.call" or "tool_call" &&
                                         (ev.TryGetProperty("toolCall", out var tc) || ev.TryGetProperty("tool_call", out tc)) &&
                                         tc.ValueKind == JsonValueKind.Object)
                                {
                                    var parsedCall = ParseKimiToolCallObject(tc);
                                    if (parsedCall is not null)
                                    {
                                        var mt = new MutableKimiTool(parsedCall.CallId, parsedCall.RawName, parsedCall.ArgumentsJson);
                                        loopTools.Add(mt);
                                        if (!string.IsNullOrEmpty(parsedCall.CallId)) loopToolsById[parsedCall.CallId] = mt;
                                        loopTs ??= ts;
                                    }
                                }
                                else if (evType is "tool.result" or "tool_result")
                                {
                                    var trObj = ev.TryGetProperty("toolResult", out var tr1) ? tr1
                                        : ev.TryGetProperty("tool_result", out var tr2) ? tr2 : ev;
                                    var cid = ImportHelpers.GetString(trObj, "toolCallId") ?? ImportHelpers.GetString(trObj, "tool_call_id") ?? ImportHelpers.GetString(trObj, "id") ?? "";
                                    var (outText, _) = ExtractKimiContent(trObj, "output");
                                    if (string.IsNullOrEmpty(outText)) (outText, _) = ExtractKimiContent(trObj, "content");
                                    var isErr = ImportHelpers.GetBool(trObj, "isError") == true || ImportHelpers.GetBool(trObj, "is_error") == true;
                                    if (!string.IsNullOrEmpty(cid) && loopToolsById.TryGetValue(cid, out var mt))
                                    {
                                        mt.ResultText = outText;
                                        mt.IsError = isErr;
                                    }
                                }
                                else if (evType == "step.end" && ev.TryGetProperty("usage", out var stepU) && TryParseKimiUsage(stepU) is { } su)
                                {
                                    loopUsage = su;
                                }
                            }
                            break;
                    }
                }
                else if (role is not null)
                {
                    // 经典 kimi-cli context.jsonl（OpenAI 兼容格式）
                    if (role is "system" or "_checkpoint") continue;
                    if (role == "_usage")
                    {
                        if (openAiTurns.Count > 0 && openAiTurns[^1].Role == PureAgentRole.Assistant &&
                            TryParseKimiUsage(root) is { } u)
                            openAiTurns[^1] = openAiTurns[^1] with { Usage = u };
                        continue;
                    }
                    ParseOpenAiStyleMessage(root, role, ts, openAiTurns, openAiTools, openAiToolOwners);
                }
            }
        }

        FlushLoopAssistant();
        MaterializeTools(appendedTurns, appendedToolOwners);
        MaterializeTools(openAiTurns, openAiToolOwners);

        if (corruptedLines > 0)
            warnings.Add($"解析过程中跳过 {corruptedLines} 行损坏的 JSONL 记录。");

        List<ImportedTurnItem> chosen;
        if (isContextFormat && !sawWireEvent)
            chosen = openAiTurns;
        else if (appendedTurns.Count > 0)
            chosen = appendedTurns;
        else if (loopTurns.Count > 0)
            chosen = loopTurns;
        else
            chosen = openAiTurns;

        var firstUser = chosen.FirstOrDefault(t => t.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(t.Content))?.Content;
        var origin = new ImportedSessionOrigin(
            SourceId: SourceId,
            SourceDisplayName: DisplayName,
            SourceBadge: Badge,
            ExternalId: ImportHelpers.NormalizeExternalId(state?.Id ?? candidate.ExternalId, candidate.SourcePath),
            BranchId: candidate.BranchId,
            SourcePath: candidate.SourcePath,
            SourceFingerprint: candidate.SourceFingerprint,
            OriginalWorkspace: cwd,
            SourceModel: model,
            Title: ImportHelpers.SanitizeName(title ?? firstUser, "Kimi Code 会话"),
            StartedUtc: started,
            UpdatedUtc: updated ?? File.GetLastWriteTimeUtc(candidate.SourcePath),
            SizeBytes: candidate.SizeBytes,
            IsSubagent: candidate.IsSubagent);

        return new ImportedSessionDocument(origin, chosen, warnings);
    }

    private ImportedSessionDocument ParseZip(ImportedSessionCandidate candidate, CancellationToken cancellationToken)
    {
        using var fs = new FileStream(candidate.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        StateMetadata? state = null;
        var stateEntry = zip.Entries.FirstOrDefault(e => e.Name.Equals("state.json", StringComparison.OrdinalIgnoreCase));
        if (stateEntry is not null && stateEntry.Length <= 4 * 1024 * 1024)
        {
            using var s = stateEntry.Open();
            using var sr = new StreamReader(s, Encoding.UTF8);
            state = ParseStateJsonText(sr.ReadToEnd());
        }

        var logEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("agents/main/wire.jsonl", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e => e.Name.Equals("wire.jsonl", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e => e.Name.Equals("context.jsonl", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Kimi 导出压缩包中未找到 wire.jsonl 或 context.jsonl。");

        if (logEntry.Length > MaxZipEntryBytes)
            throw new InvalidDataException("Kimi 导出压缩包内的会话日志超过安全上限（128 MiB）。");

        using var entryStream = logEntry.Open();
        using var mem = new MemoryStream();
        entryStream.CopyTo(mem);
        mem.Position = 0;

        var effectiveCandidate = candidate with
        {
            ExternalId = state?.Id ?? candidate.ExternalId,
            OriginalWorkspace = state?.Cwd ?? candidate.OriginalWorkspace,
            Title = state?.Title ?? candidate.Title,
            StartedUtc = state?.CreatedAt ?? candidate.StartedUtc,
            UpdatedUtc = state?.UpdatedAt ?? candidate.UpdatedUtc,
            AuxiliaryPath = null,
        };
        return ParseStream(mem, effectiveCandidate, cancellationToken);
    }

    private static void ParseAgentMessageAppended(
        JsonElement root,
        DateTimeOffset? ts,
        List<ImportedTurnItem> turns,
        Dictionary<string, MutableKimiTool> toolsById,
        List<(int TurnIndex, List<MutableKimiTool> Tools)> owners,
        ref string? model)
    {
        if (!root.TryGetProperty("message", out var outer) || outer.ValueKind != JsonValueKind.Object) return;
        outer.TryGetProperty("meta", out var meta);
        if (meta.ValueKind == JsonValueKind.Object)
        {
            if (IsInjectionOrigin(meta)) return;
            if (meta.TryGetProperty("model", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
                model ??= ImportHelpers.GetString(mObj, "model");
            ts = ImportHelpers.ParseTimestamp(meta, "createdAt") ?? ts;
        }

        var inner = outer.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : outer;
        if (IsInjectionOrigin(inner)) return;
        var role = ImportHelpers.GetString(inner, "role");
        if (role is null or "system") return;

        PureUsage? usage = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("usage", out var uEl)
            ? TryParseKimiUsage(uEl)
            : null;

        if (role == "tool")
        {
            var cid = ImportHelpers.GetString(inner, "toolCallId") ?? ImportHelpers.GetString(inner, "tool_call_id") ?? "";
            var (outText, outImgs) = ExtractKimiContent(inner, "content");
            var isErr = ImportHelpers.GetBool(inner, "isError") == true || ImportHelpers.GetBool(inner, "is_error") == true;
            if (!string.IsNullOrEmpty(cid) && toolsById.TryGetValue(cid, out var mt))
            {
                mt.ResultText = outText;
                mt.IsError = isErr;
                if (outImgs.Count > 0) mt.ResultImages.AddRange(outImgs);
            }
            return;
        }

        if (role == "user")
        {
            var (text, imgs) = ExtractKimiContent(inner, "content");
            if (string.IsNullOrWhiteSpace(text) && imgs.Count == 0) return;
            turns.Add(new ImportedTurnItem(PureAgentRole.User, text.Trim(),
                Images: imgs.Count > 0 ? imgs.ToArray() : null, Timestamp: ts));
        }
        else if (role == "assistant")
        {
            var (text, thinking, imgs, calls) = ExtractKimiAssistantParts(inner);
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(thinking) && calls.Count == 0 && imgs.Count == 0)
                return;
            var turnIdx = turns.Count;
            turns.Add(new ImportedTurnItem(
                PureAgentRole.Assistant,
                text.Trim(),
                string.IsNullOrWhiteSpace(thinking) ? null : thinking.Trim(),
                ToolCalls: null,
                Images: imgs.Count > 0 ? imgs.ToArray() : null,
                Usage: usage,
                Timestamp: ts));
            if (calls.Count > 0)
            {
                var list = new List<MutableKimiTool>(calls.Count);
                foreach (var c in calls)
                {
                    var mt = new MutableKimiTool(c.CallId, c.RawName, c.ArgumentsJson);
                    list.Add(mt);
                    if (!string.IsNullOrEmpty(c.CallId)) toolsById[c.CallId] = mt;
                }
                owners.Add((turnIdx, list));
            }
        }
    }

    private static void ParseOpenAiStyleMessage(
        JsonElement root,
        string role,
        DateTimeOffset? ts,
        List<ImportedTurnItem> turns,
        Dictionary<string, MutableKimiTool> toolsById,
        List<(int TurnIndex, List<MutableKimiTool> Tools)> owners)
    {
        if (role == "tool")
        {
            var cid = ImportHelpers.GetString(root, "tool_call_id") ?? ImportHelpers.GetString(root, "toolCallId") ?? "";
            var (outText, outImgs) = ExtractKimiContent(root, "content");
            var isErr = ImportHelpers.GetBool(root, "is_error") == true || ImportHelpers.GetBool(root, "isError") == true;
            if (!string.IsNullOrEmpty(cid) && toolsById.TryGetValue(cid, out var mt))
            {
                mt.ResultText = outText;
                mt.IsError = isErr;
                if (outImgs.Count > 0) mt.ResultImages.AddRange(outImgs);
            }
            return;
        }
        if (role == "user")
        {
            var (text, imgs) = ExtractKimiContent(root, "content");
            if (string.IsNullOrWhiteSpace(text) && imgs.Count == 0) return;
            turns.Add(new ImportedTurnItem(PureAgentRole.User, text.Trim(),
                Images: imgs.Count > 0 ? imgs.ToArray() : null, Timestamp: ts));
        }
        else if (role == "assistant")
        {
            var (text, thinking, imgs, calls) = ExtractKimiAssistantParts(root);
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(thinking) && calls.Count == 0 && imgs.Count == 0)
                return;
            var turnIdx = turns.Count;
            turns.Add(new ImportedTurnItem(
                PureAgentRole.Assistant,
                text.Trim(),
                string.IsNullOrWhiteSpace(thinking) ? null : thinking.Trim(),
                ToolCalls: null,
                Images: imgs.Count > 0 ? imgs.ToArray() : null,
                Timestamp: ts));
            if (calls.Count > 0)
            {
                var list = new List<MutableKimiTool>(calls.Count);
                foreach (var c in calls)
                {
                    var mt = new MutableKimiTool(c.CallId, c.RawName, c.ArgumentsJson);
                    list.Add(mt);
                    if (!string.IsNullOrEmpty(c.CallId)) toolsById[c.CallId] = mt;
                }
                owners.Add((turnIdx, list));
            }
        }
    }

    private static void MaterializeTools(List<ImportedTurnItem> turns, List<(int TurnIndex, List<MutableKimiTool> Tools)> owners)
    {
        foreach (var (idx, list) in owners)
        {
            if (idx >= 0 && idx < turns.Count)
                turns[idx] = turns[idx] with { ToolCalls = list.Select(t => t.ToImmutable()).ToArray() };
        }
    }

    private static (string Text, List<ImportedImage> Images) ExtractKimiContent(JsonElement container, string propertyName)
    {
        var sb = new StringBuilder();
        var imgs = new List<ImportedImage>();
        if (!container.TryGetProperty(propertyName, out var el)) return ("", imgs);
        if (el.ValueKind == JsonValueKind.String) return (el.GetString() ?? "", imgs);
        if (el.ValueKind != JsonValueKind.Array) return ("", imgs);

        foreach (var part in el.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String)
            {
                var s = part.GetString();
                if (!string.IsNullOrWhiteSpace(s)) { if (sb.Length > 0) sb.Append('\n'); sb.Append(s); }
                continue;
            }
            if (part.ValueKind != JsonValueKind.Object) continue;
            var ptype = ImportHelpers.GetString(part, "type");
            if (ptype is "text" or "input_text" or "output_text" or null)
            {
                var t = ImportHelpers.GetString(part, "text");
                if (!string.IsNullOrWhiteSpace(t)) { if (sb.Length > 0) sb.Append("\n\n"); sb.Append(t); }
            }
            else if (ptype is "image_url" or "image")
            {
                var url = ImportHelpers.GetString(part, "url")
                    ?? ImportHelpers.GetString(part, "image_url")
                    ?? (part.TryGetProperty("image_url", out var uObj) && uObj.ValueKind == JsonValueKind.Object
                        ? ImportHelpers.GetString(uObj, "url") : null);
                if (ImportHelpers.TryParseDataUrlImage(url) is { } parsed) imgs.Add(parsed);
            }
        }
        return (sb.ToString(), imgs);
    }

    private static (string Text, string Thinking, List<ImportedImage> Images, List<ImportedToolCall> Calls) ExtractKimiAssistantParts(JsonElement msg)
    {
        var text = new StringBuilder();
        var think = new StringBuilder();
        var imgs = new List<ImportedImage>();
        var calls = new List<ImportedToolCall>();

        if (ImportHelpers.GetString(msg, "reasoning_content") is { Length: > 0 } rc)
            think.Append(rc);

        if (msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
                text.Append(content.GetString());
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object) continue;
                    var ptype = ImportHelpers.GetString(part, "type");
                    if (ptype is "think" or "thinking")
                    {
                        var th = ImportHelpers.GetString(part, "think") ?? ImportHelpers.GetString(part, "thinking") ?? ImportHelpers.GetString(part, "text");
                        if (!string.IsNullOrWhiteSpace(th)) { if (think.Length > 0) think.Append("\n\n"); think.Append(th); }
                    }
                    else if (ptype is "text" or "output_text" or null)
                    {
                        var tx = ImportHelpers.GetString(part, "text");
                        if (!string.IsNullOrWhiteSpace(tx)) { if (text.Length > 0) text.Append("\n\n"); text.Append(tx); }
                    }
                    else if (ptype is "image_url" or "image")
                    {
                        var url = ImportHelpers.GetString(part, "url")
                            ?? (part.TryGetProperty("image_url", out var uObj) && uObj.ValueKind == JsonValueKind.Object
                                ? ImportHelpers.GetString(uObj, "url") : null);
                        if (ImportHelpers.TryParseDataUrlImage(url) is { } parsed) imgs.Add(parsed);
                    }
                }
            }
        }

        if ((msg.TryGetProperty("toolCalls", out var tcArr) || msg.TryGetProperty("tool_calls", out tcArr)) &&
            tcArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcArr.EnumerateArray())
            {
                if (ParseKimiToolCallObject(tc) is { } parsed) calls.Add(parsed);
            }
        }

        return (text.ToString(), think.ToString(), imgs, calls);
    }

    private static ImportedToolCall? ParseKimiToolCallObject(JsonElement tc)
    {
        if (tc.ValueKind != JsonValueKind.Object) return null;
        var id = ImportHelpers.GetString(tc, "id") ?? ImportHelpers.GetString(tc, "call_id") ?? "";
        string? name = ImportHelpers.GetString(tc, "name");
        string argsJson = "{}";

        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
        {
            name ??= ImportHelpers.GetString(fn, "name");
            if (fn.TryGetProperty("arguments", out var fnArgs))
                argsJson = fnArgs.ValueKind == JsonValueKind.String ? (fnArgs.GetString() ?? "{}") : fnArgs.GetRawText();
        }
        else if (tc.TryGetProperty("arguments", out var directArgs))
        {
            argsJson = directArgs.ValueKind == JsonValueKind.String ? (directArgs.GetString() ?? "{}") : directArgs.GetRawText();
        }
        else if (tc.TryGetProperty("input", out var inputArgs))
        {
            argsJson = inputArgs.ValueKind == JsonValueKind.String ? (inputArgs.GetString() ?? "{}") : inputArgs.GetRawText();
        }

        return string.IsNullOrWhiteSpace(name) ? null : new ImportedToolCall(id, name, argsJson);
    }

    private static PureUsage? TryParseKimiUsage(JsonElement u)
    {
        if (u.ValueKind != JsonValueKind.Object) return null;
        var inputOther = ImportHelpers.GetInt64(u, "inputOther") ?? ImportHelpers.GetInt64(u, "input_other") ?? ImportHelpers.GetInt64(u, "prompt_tokens");
        var cacheRead = ImportHelpers.GetInt64(u, "inputCacheRead") ?? ImportHelpers.GetInt64(u, "input_cache_read");
        var cacheCreate = ImportHelpers.GetInt64(u, "inputCacheCreation") ?? ImportHelpers.GetInt64(u, "input_cache_creation");
        var output = ImportHelpers.GetInt64(u, "output") ?? ImportHelpers.GetInt64(u, "completion_tokens");
        if (inputOther is null && cacheRead is null && cacheCreate is null && output is null) return null;
        var totalIn = (inputOther ?? 0) + (cacheRead ?? 0) + (cacheCreate ?? 0);
        return new PureUsage(totalIn, output, totalIn + (output ?? 0), cacheRead, cacheCreate);
    }

    private static bool IsInjectionOrigin(JsonElement obj)
    {
        if (!obj.TryGetProperty("origin", out var origin) || origin.ValueKind != JsonValueKind.Object)
            return false;
        var kind = ImportHelpers.GetString(origin, "kind");
        return string.Equals(kind, "injection", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(kind, "system", StringComparison.OrdinalIgnoreCase);
    }

    private ImportedSessionCandidate? TryBuildFileCandidate(
        string filePath,
        string? stateJsonPath,
        Dictionary<string, SessionIndexEntry>? indexMap,
        bool isSubagent)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0) return null;

            var state = ReadStateMetadata(stateJsonPath);
            var sessionId = state?.Id ?? InferSessionIdFromPath(filePath);
            SessionIndexEntry? idxEntry = null;
            if (indexMap is not null && sessionId is not null)
                indexMap.TryGetValue(sessionId, out idxEntry);

            var cwd = state?.Cwd ?? idxEntry?.WorkDir;
            var title = state?.Title;
            string? model = null;
            string? firstUser = null;
            DateTimeOffset? started = state?.CreatedAt;
            DateTimeOffset? updated = state?.UpdatedAt;
            var msgEstimate = 0;

            var (head, tail, bytes) = ImportHelpers.ReadHeadTailLines(filePath, maxHeadBytes: 64 * 1024, maxTailBytes: 32 * 1024, maxLinesPerEnd: 60);
            void Scan(string line)
            {
                if (line.Length < 6) return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (r.ValueKind != JsonValueKind.Object) return;
                    ImportHelpers.TrackTime(ImportHelpers.ParseTimestamp(r, "time") ?? ImportHelpers.ParseTimestamp(r, "timestamp"), ref started, ref updated);
                    var type = ImportHelpers.GetString(r, "type");
                    if (type == "turn.prompt" && !IsInjectionOrigin(r))
                    {
                        msgEstimate++;
                        if (firstUser is null)
                        {
                            var (t, _) = ExtractKimiContent(r, "input");
                            if (!string.IsNullOrWhiteSpace(t)) firstUser = t.Trim();
                        }
                    }
                    else if (type == "agent.message.appended" && r.TryGetProperty("message", out var outer) && outer.ValueKind == JsonValueKind.Object)
                    {
                        msgEstimate++;
                        if (firstUser is null && outer.TryGetProperty("message", out var inner) &&
                            ImportHelpers.GetString(inner, "role") == "user" && !IsInjectionOrigin(inner))
                        {
                            var (t, _) = ExtractKimiContent(inner, "content");
                            if (!string.IsNullOrWhiteSpace(t)) firstUser = t.Trim();
                        }
                    }
                    else if (type is "llm.request" or "config.update" or "profile.bind")
                    {
                        model ??= ImportHelpers.GetString(r, "model") ?? ImportHelpers.GetString(r, "modelAlias");
                    }
                    else if (type is null && ImportHelpers.GetString(r, "role") is "user" or "assistant")
                    {
                        msgEstimate++;
                        if (firstUser is null && ImportHelpers.GetString(r, "role") == "user")
                        {
                            var (t, _) = ExtractKimiContent(r, "content");
                            if (!string.IsNullOrWhiteSpace(t)) firstUser = t.Trim();
                        }
                    }
                }
                catch (JsonException) { }
            }

            foreach (var l in head) Scan(l);
            foreach (var l in tail) Scan(l);

            var extId = ImportHelpers.NormalizeExternalId(sessionId, filePath);
            var branchId = isSubagent ? Path.GetFileName(Path.GetDirectoryName(filePath)!) ?? "subagent" : "";
            return new ImportedSessionCandidate(
                SourceId: SourceId,
                SourceDisplayName: DisplayName,
                SourceBadge: Badge,
                ExternalId: extId,
                BranchId: branchId,
                SourcePath: filePath,
                SourceFingerprint: ImportHelpers.ComputeFileFingerprint(filePath),
                Title: ImportHelpers.SanitizeName(title ?? firstUser, "Kimi Code 会话"),
                OriginalWorkspace: cwd,
                SourceModel: model,
                StartedUtc: started,
                UpdatedUtc: updated ?? info.LastWriteTimeUtc,
                MessageCountEstimate: msgEstimate,
                SizeBytes: bytes,
                IsSubagent: isSubagent,
                AuxiliaryPath: stateJsonPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ImportedSessionCandidate? TryBuildZipCandidate(string zipPath)
    {
        try
        {
            var info = new FileInfo(zipPath);
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            StateMetadata? state = null;
            var stateEntry = zip.Entries.FirstOrDefault(e => e.Name.Equals("state.json", StringComparison.OrdinalIgnoreCase));
            if (stateEntry is not null && stateEntry.Length <= 4 * 1024 * 1024)
            {
                using var s = stateEntry.Open();
                using var sr = new StreamReader(s, Encoding.UTF8);
                state = ParseStateJsonText(sr.ReadToEnd());
            }
            var extId = ImportHelpers.NormalizeExternalId(state?.Id ?? Path.GetFileNameWithoutExtension(zipPath), zipPath);
            return new ImportedSessionCandidate(
                SourceId: SourceId,
                SourceDisplayName: DisplayName,
                SourceBadge: Badge,
                ExternalId: extId,
                BranchId: "",
                SourcePath: zipPath,
                SourceFingerprint: ImportHelpers.ComputeFileFingerprint(zipPath),
                Title: ImportHelpers.SanitizeName(state?.Title, Path.GetFileNameWithoutExtension(zipPath)),
                OriginalWorkspace: state?.Cwd,
                SourceModel: null,
                StartedUtc: state?.CreatedAt,
                UpdatedUtc: state?.UpdatedAt ?? info.LastWriteTimeUtc,
                MessageCountEstimate: 1,
                SizeBytes: info.Length,
                IsSubagent: false);
        }
        catch { return null; }
    }

    private static Dictionary<string, SessionIndexEntry> LoadSessionIndex(string root)
    {
        var map = new Dictionary<string, SessionIndexEntry>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(root, "session_index.jsonl");
        if (!File.Exists(path)) return map;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    var sid = ImportHelpers.GetString(r, "sessionId");
                    var wd = ImportHelpers.GetString(r, "workDir") ?? ImportHelpers.GetString(r, "projectRoot");
                    var dir = ImportHelpers.GetString(r, "sessionDir");
                    if (!string.IsNullOrWhiteSpace(sid))
                        map[sid] = new SessionIndexEntry(sid, wd, dir);
                }
                catch (JsonException) { }
            }
        }
        catch { }
        return map;
    }

    private static string? FindSiblingStateJson(string logFilePath)
    {
        var dir = Path.GetDirectoryName(logFilePath);
        for (var i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            var candidate = Path.Combine(dir, "state.json");
            if (File.Exists(candidate)) return candidate;
            var legacy = Path.Combine(dir, "kimi.json");
            if (File.Exists(legacy)) return legacy;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static StateMetadata? ReadStateMetadata(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return ParseStateJsonText(sr.ReadToEnd());
        }
        catch { return null; }
    }

    private static StateMetadata? ParseStateJsonText(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            return new StateMetadata(
                Id: ImportHelpers.GetString(r, "id") ?? ImportHelpers.GetString(r, "sessionId"),
                Title: ImportHelpers.GetString(r, "title"),
                Cwd: ImportHelpers.GetString(r, "cwd") ?? ImportHelpers.GetString(r, "workDir"),
                CreatedAt: ImportHelpers.ParseTimestamp(r, "createdAt"),
                UpdatedAt: ImportHelpers.ParseTimestamp(r, "updatedAt"));
        }
        catch (JsonException) { return null; }
    }

    private static bool IsSubagentWirePath(string path)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        var grand = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path) ?? "") ?? "");
        return string.Equals(grand, "agents", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(parent, "main", StringComparison.OrdinalIgnoreCase);
    }

    private static string? InferSessionIdFromPath(string path)
    {
        var dir = Path.GetDirectoryName(path);
        for (var i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            var leaf = Path.GetFileName(dir);
            if (!string.IsNullOrWhiteSpace(leaf) &&
                !leaf.Equals("agents", StringComparison.OrdinalIgnoreCase) &&
                !leaf.Equals("main", StringComparison.OrdinalIgnoreCase) &&
                !leaf.Equals("sessions", StringComparison.OrdinalIgnoreCase))
                return leaf;
            dir = Path.GetDirectoryName(dir);
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    private static bool LooksLikeKimiJsonl(string path)
    {
        try
        {
            var (head, _, _) = ImportHelpers.ReadHeadTailLines(path, maxHeadBytes: 32 * 1024, maxTailBytes: 0, maxLinesPerEnd: 15);
            foreach (var line in head)
            {
                if (line.Contains("\"protocol_version\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"turn.prompt\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"agent.message.appended\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"context.append_message\"", StringComparison.Ordinal) ||
                    line.Contains("\"type\":\"context.append_loop_event\"", StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool LooksLikeKimiZip(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            return zip.Entries.Any(e =>
                e.Name.Equals("wire.jsonl", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Equals("context.jsonl", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Equals("state.json", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private sealed record SessionIndexEntry(string SessionId, string? WorkDir, string? SessionDir);
    private sealed record StateMetadata(string? Id, string? Title, string? Cwd, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt);

    private sealed class MutableKimiTool(string callId, string rawName, string argumentsJson)
    {
        public string CallId { get; } = callId;
        public string RawName { get; } = rawName;
        public string ArgumentsJson { get; } = argumentsJson;
        public string? ResultText { get; set; }
        public bool IsError { get; set; }
        public List<ImportedImage> ResultImages { get; } = [];

        public ImportedToolCall ToImmutable() => new(CallId, RawName, ArgumentsJson, ResultText, IsError, false, null,
            ResultImages.Count > 0 ? ResultImages.ToArray() : null);
    }
}
