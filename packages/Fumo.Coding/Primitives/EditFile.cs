using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Fumo.Coding;

public abstract partial class CodingToolSet
{
    private const int EditFileMaxResultChars = 100 * 1024;
    private const int MaxDiffPreviewChars = 48 * 1024;
    private const int MaxPreviewLineChars = 2000;
    private const int MaxPreviewChangedLines = 80;
    private const int PreviewContextLines = 2;
    private const int MaxBatchAggregatedErrors = 5;
    private const int SmartScopeDriftWindow = 15;
    private static readonly string[] EditPathKeys = ["path", "file_path", "filePath"];
    private static readonly string[] EditOldKeys = ["old_string", "old_text", "oldString", "oldText", "search", "find"];
    private static readonly string[] EditNewKeys = ["new_string", "new_text", "newString", "newText", "replace", "replacement"];
    private static readonly string[] EditReplaceAllKeys = ["replace_all", "replaceAll"];
    private static readonly Regex ReadLinePrefixRegex = new(@"^[ ]*\d+\t", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly CodingPrimitive EditFile = new(new(new("edit_file",
            "精准或原子批量修改文件并返回 diff（支持 old_string/edits[]/files[]）；勿复制 '行号\\t' 前缀。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "[单文件] 目标路径（支持 file_path/filePath 别名）" },
                    "old_string": { "type": "string", "description": "待替换文本（含唯一上下文）；省略或留空且提供行范围时按行替换（支持 old_text/oldString/oldText）" },
                    "new_string": { "type": "string", "description": "新文本，可为 \"\" 删除（支持 new_text/newString/newText）" },
                    "replace_all": { "type": "boolean", "description": "true 替换全部匹配，默认 false（要求唯一）" },
                    "regex": { "type": "boolean", "description": "true 按正则匹配并支持 $1/$2；默认 false（普通文本请勿开启）" },
                    "start_line": { "type": "integer", "description": "可选起始行（1 起，含，须 <= 文件总行数；仅按行范围替换或消歧时填写，文件末尾追加请改用 write_file(append: true)）" },
                    "end_line": { "type": "integer", "description": "可选结束行绝对行号（1 起，含，须 >= start_line）" },
                    "edits": {
                        "type": "array",
                        "description": "[同文件批改] 按序原子对当前 path 执行多条编辑（每项须含 old_string 或 start_line/end_line；文件末尾追加请改用 write_file(append: true)）",
                        "items": {
                            "type": "object",
                            "properties": {
                                "old_string": { "type": "string", "description": "待替换文本或正则（可省以按行范围）" },
                                "new_string": { "type": "string", "description": "新文本" },
                                "replace_all": { "type": "boolean", "description": "true 替换全部" },
                                "regex": { "type": "boolean", "description": "true 正则" },
                                "start_line": { "type": "integer", "description": "可选起始行（1 起）" },
                                "end_line": { "type": "integer", "description": "可选结束行（1 起）" }
                            },
                            "required": ["new_string"]
                        }
                    },
                    "files": {
                        "type": "array",
                        "description": "[跨文件原子批改] 与顶层 path 二选一；任一条失败整体不落盘",
                        "items": {
                            "type": "object",
                            "properties": {
                                "path": { "type": "string", "description": "目标路径" },
                                "old_string": { "type": "string", "description": "待替换文本" },
                                "new_string": { "type": "string", "description": "新文本" },
                                "replace_all": { "type": "boolean", "description": "true 替换全部" },
                                "regex": { "type": "boolean", "description": "true 正则" },
                                "start_line": { "type": "integer", "description": "可选起始行" },
                                "end_line": { "type": "integer", "description": "可选结束行" },
                                "edits": {
                                    "type": "array",
                                    "description": "文件内按序多条编辑",
                                    "items": {
                                        "type": "object",
                                        "properties": {
                                            "old_string": { "type": "string", "description": "待替换文本或正则" },
                                            "new_string": { "type": "string", "description": "新文本" },
                                            "replace_all": { "type": "boolean", "description": "true 替换全部" },
                                            "regex": { "type": "boolean", "description": "true 正则" },
                                            "start_line": { "type": "integer", "description": "可选起始行" },
                                            "end_line": { "type": "integer", "description": "可选结束行" }
                                        },
                                        "required": ["new_string"]
                                    }
                                }
                            },
                            "required": ["path"]
                        }
                    }
                }
            }
            """), ToolEffect.Write, PathArgument: "path")
    {
        MaxResultChars = EditFileMaxResultChars,
        CustomClaims = BuildEditFileClaims,
        Prompt = new CapabilityPromptMetadata(
            Group: "files",
            GroupTitle: "文件与检索",
            GuideKey: "file_edit",
            GuideTitle: "文件编辑与写入（edit_file / write_file）",
            BuildGuide: static _ =>
                "edit_file：已有文件局部修改优先用它；支持 old_string/new_string、同文件按序原子 edits[]、跨文件原子 files[]、start_line/end_line 行范围替换（可省 old_string）与 regex（$1/$2）。严禁把 read_file 输出的 '行号\\t' 前缀复制进 old_string/new_string。\n" +
                "write_file：用于新建、整文件覆盖或 append=true 追加，自动建父目录；多文件可批量传 files[]。"),
    },
        static (d, c, t) => d.ExecuteEditFileAsync(c, t));

    private static IReadOnlyList<ResourceClaim> BuildEditFileClaims(PureToolCall call, string root)
        => BuildMultiOrSingleWriteClaims(call, root, allowFilesArray: true);

    internal sealed record EditOpSpec(
        int Index,
        string? OldString,
        string NewString,
        bool ReplaceAll,
        bool Regex,
        EditLineScope Scope,
        string Prefix,
        bool IsFromBatch);

    internal sealed record FileEditRequest(
        string RelPath,
        string Target,
        string WriteTarget,
        IReadOnlyList<EditOpSpec> Operations,
        bool IsBatchArray,
        string Prefix);

    internal sealed class StagedEditableBuffer(string relPath, string target, string writeTarget, string rawContent, Encoding encoding, string digest)
    {
        public string RelPath { get; } = relPath;
        public string Target { get; } = target;
        public string WriteTarget { get; } = writeTarget;
        public string RawContent { get; set; } = rawContent;
        public Encoding OriginalEncoding { get; } = encoding;
        public string Digest { get; } = digest;
        public string? UniformEol { get; set; } = DetectUniformLineEnding(rawContent);
        public LineSpan[] Lines { get; set; } = BuildLineIndex(rawContent);
        public string? NormalizedRawCache;
        public bool Dirty { get; set; }

        public void RefreshDerived()
        {
            UniformEol = DetectUniformLineEnding(RawContent);
            Lines = BuildLineIndex(RawContent);
            NormalizedRawCache = null;
        }
    }

    private async Task<PureToolResult> ExecuteEditFileAsync(PureToolCall call, CancellationToken ct)
    {
        var requests = new List<FileEditRequest>();
        if (ParseEditRequests(call, requests) is { } error) return error;
        return await ExecuteEditRequestsAsync(call.Id, requests, ct).ConfigureAwait(false);
    }

    internal PureToolResult? ParseEditRequests(PureToolCall call, List<FileEditRequest> requests)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

        var hasFilesProp = root.TryGetProperty("files", out var filesElem) && filesElem.ValueKind != JsonValueKind.Null;
        var hasEmptyFilesArray = hasFilesProp && filesElem.ValueKind == JsonValueKind.Array && filesElem.GetArrayLength() == 0;
        var hasFiles = hasFilesProp && !hasEmptyFilesArray;

        if (hasFiles)
        {
            // 兼容模型误将单文件批改数组命名为 files[]（顶层给出了 path 且 files[] 元素均不含 path、含编辑字段）。
            if (filesElem.ValueKind == JsonValueKind.Array &&
                ToolJsonArgs.HasAnyMeaningfulString(root, EditPathKeys) &&
                !ToolJsonArgs.HasNonEmptyArray(root, "edits") &&
                !ToolJsonArgs.HasAnyMeaningfulString(root, EditOldKeys) &&
                !ToolJsonArgs.HasAnyMeaningfulString(root, EditNewKeys) &&
                AllFilesItemsLookLikeEditsWithoutPath(filesElem))
            {
                if (!TryParseFileEditRequest(call.Id, root, string.Empty, out var singleFromFiles, out var parseErr, editsOverride: filesElem))
                    return parseErr!;
                requests.Add(singleFromFiles!);
                return null;
            }

            if (HasActiveSingleEditProperty(root))
                return new PureToolResult(call.Id, false, "files 与 path/old_string/new_string/edits 不能同时提供，请二选一。");
            if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");

            var fIndex = 0;
            foreach (var fileElem in filesElem.EnumerateArray())
            {
                if (fileElem.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"files[{fIndex}] 必须是对象。");
                if (!TryParseFileEditRequest(call.Id, fileElem, $"files[{fIndex}].", out var req, out var parseErr))
                    return parseErr!;
                requests.Add(req!);
                fIndex++;
            }
        }
        else
        {
            if (hasEmptyFilesArray && !HasActiveSingleEditProperty(root) &&
                !TryFindFirstNonNullProperty(root, EditPathKeys, out _))
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            if (!TryParseFileEditRequest(call.Id, root, string.Empty, out var singleReq, out var parseErr))
                return parseErr!;
            requests.Add(singleReq!);
        }

        return null;
    }

    private static bool AllFilesItemsLookLikeEditsWithoutPath(JsonElement filesElem)
    {
        var hasAnyEditField = false;
        foreach (var item in filesElem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            if (ToolJsonArgs.HasAnyMeaningfulString(item, EditPathKeys)) return false;
            if (TryFindFirstNonNullProperty(item, EditOldKeys, out _) ||
                TryFindFirstNonNullProperty(item, EditNewKeys, out _) ||
                TryFindFirstNonNullProperty(item, ["start_line", "startLine", "end_line", "endLine"], out _))
                hasAnyEditField = true;
        }
        return hasAnyEditField;
    }

    private static bool HasActiveSingleEditProperty(JsonElement obj)
    {
        if (ToolJsonArgs.HasAnyMeaningfulString(obj, EditPathKeys)) return true;
        if (ToolJsonArgs.HasNonEmptyArray(obj, "edits")) return true;
        if (ToolJsonArgs.HasAnyMeaningfulString(obj, EditOldKeys)) return true;
        if (ToolJsonArgs.HasAnyMeaningfulString(obj, EditNewKeys)) return true;
        return false;
    }

    private bool TryParseFileEditRequest(
        string callId, JsonElement obj, string prefix,
        out FileEditRequest? request, out PureToolResult? error,
        JsonElement? editsOverride = null)
    {
        request = null;
        error = null;

        if (!ToolJsonArgs.TryGetOptionalString(obj, out var relPath, out var pathParseErr, trim: true, EditPathKeys))
        {
            error = new PureToolResult(callId, false, $"{prefix}{pathParseErr}");
            return false;
        }
        if (string.IsNullOrEmpty(relPath))
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'path'。");
            return false;
        }

        JsonElement editsElem;
        bool hasEditsProp;
        if (editsOverride is { } ov)
        {
            editsElem = ov;
            hasEditsProp = true;
        }
        else
        {
            hasEditsProp = obj.TryGetProperty("edits", out editsElem) && editsElem.ValueKind != JsonValueKind.Null;
        }
        var hasEmptyEditsArray = hasEditsProp && editsElem.ValueKind == JsonValueKind.Array && editsElem.GetArrayLength() == 0;
        var hasEdits = hasEditsProp && !hasEmptyEditsArray;
        var hasOldNonEmpty = ToolJsonArgs.HasAnyMeaningfulString(obj, EditOldKeys);
        var hasNewNonEmpty = ToolJsonArgs.HasAnyMeaningfulString(obj, EditNewKeys);
        var hasTopRegexTrue = obj.TryGetProperty("regex", out var topRegexElem) && topRegexElem.ValueKind == JsonValueKind.True;

        if (hasEdits && (hasOldNonEmpty || hasNewNonEmpty || hasTopRegexTrue))
        {
            // 严格 Schema 模型常把 edits[0] 原样回显在顶层 old_string/new_string；仅在确有冲突时拒绝。
            if (!IsTopLevelEchoOfFirstEdit(obj, editsElem, hasOldNonEmpty, hasNewNonEmpty, hasTopRegexTrue))
            {
                error = new PureToolResult(callId, false, $"{prefix}old_string/new_string 与 edits 不能同时提供，请二选一。");
                return false;
            }
        }

        if (!TryParseLineScope(obj, default, prefix, out var defaultScope, out var scopeErr))
        {
            error = new PureToolResult(callId, false, scopeErr!);
            return false;
        }

        var ops = new List<EditOpSpec>();
        if (hasEdits)
        {
            if (editsElem.ValueKind != JsonValueKind.Array || editsElem.GetArrayLength() == 0)
            {
                error = new PureToolResult(callId, false, $"{prefix}edits 必须是非空数组。");
                return false;
            }
            var index = 0;
            foreach (var edit in editsElem.EnumerateArray())
            {
                var itemPrefix = $"{prefix}edits[{index}] ";
                if (edit.ValueKind != JsonValueKind.Object)
                {
                    error = new PureToolResult(callId, false, $"{prefix}edits[{index}] 必须是对象。");
                    return false;
                }
                if (!TryParseSingleOp(callId, edit, defaultScope, itemPrefix, index, isFromBatch: true, out var op, out error))
                    return false;
                ops.Add(op!);
                index++;
            }
        }
        else
        {
            var hasOldRaw = TryFindFirstNonNullProperty(obj, EditOldKeys, out _);
            var hasNewRaw = TryFindFirstNonNullProperty(obj, EditNewKeys, out _);
            if (hasEmptyEditsArray && !hasOldRaw && !hasNewRaw && !defaultScope.HasBounds)
            {
                error = new PureToolResult(callId, false, $"{prefix}edits 必须是非空数组。");
                return false;
            }
            if (!TryParseSingleOp(callId, obj, defaultScope, prefix, 0, isFromBatch: false, out var singleOp, out error))
                return false;
            ops.Add(singleOp!);
        }

        var target = ResolveWritablePath(relPath, out var pathErr);
        if (target is null)
        {
            error = new PureToolResult(callId, false, string.IsNullOrEmpty(prefix) ? pathErr : $"{prefix}{pathErr}");
            return false;
        }

        request = new FileEditRequest(relPath, target, ResolveWriteTarget(target), ops, hasEdits, prefix);
        return true;
    }

    private static bool IsTopLevelEchoOfFirstEdit(
        JsonElement obj, JsonElement editsElem, bool hasOldNonEmpty, bool hasNewNonEmpty, bool hasTopRegexTrue)
    {
        if (editsElem.ValueKind != JsonValueKind.Array || editsElem.GetArrayLength() == 0) return false;
        var first = editsElem[0];
        if (first.ValueKind != JsonValueKind.Object) return false;

        if (hasOldNonEmpty)
        {
            if (!TryFindFirstNonNullProperty(obj, EditOldKeys, out var topOld) || topOld.ValueKind != JsonValueKind.String)
                return false;
            if (!TryFindFirstNonNullProperty(first, EditOldKeys, out var firstOld) || firstOld.ValueKind != JsonValueKind.String)
                return false;
            if (!string.Equals(topOld.GetString(), firstOld.GetString(), StringComparison.Ordinal))
                return false;
        }
        if (hasNewNonEmpty)
        {
            if (!TryFindFirstNonNullProperty(obj, EditNewKeys, out var topNew) || topNew.ValueKind != JsonValueKind.String)
                return false;
            if (!TryFindFirstNonNullProperty(first, EditNewKeys, out var firstNew) || firstNew.ValueKind != JsonValueKind.String)
                return false;
            if (!string.Equals(topNew.GetString(), firstNew.GetString(), StringComparison.Ordinal))
                return false;
        }
        if (hasTopRegexTrue)
        {
            if (!first.TryGetProperty("regex", out var firstRegex) || firstRegex.ValueKind != JsonValueKind.True)
                return false;
        }
        return true;
    }

    internal static bool TryFindFirstNonNullProperty(JsonElement obj, ReadOnlySpan<string> names, out JsonElement elem)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out elem) && elem.ValueKind != JsonValueKind.Null)
                return true;
        }
        elem = default;
        return false;
    }

    private static bool TryParseSingleOp(
        string callId, JsonElement obj, EditLineScope fallbackScope, string prefix, int index, bool isFromBatch,
        out EditOpSpec? op, out PureToolResult? error)
    {
        op = null;
        error = null;

        string? oldStr = null;
        if (TryFindFirstNonNullProperty(obj, EditOldKeys, out var oldElem))
        {
            if (oldElem.ValueKind != JsonValueKind.String || oldElem.GetString() is not { } os)
            {
                error = new PureToolResult(callId, false, $"{prefix}参数 'old_string' 必须是字符串。");
                return false;
            }
            oldStr = os;
        }

        if (!TryParseLineScope(obj, fallbackScope, prefix, out var scope, out var scopeErr))
        {
            error = new PureToolResult(callId, false, scopeErr!);
            return false;
        }

        var replaceAll = TryFindFirstNonNullProperty(obj, EditReplaceAllKeys, out var repElem) && repElem.ValueKind == JsonValueKind.True;
        var regex = obj.TryGetProperty("regex", out var regElem) && regElem.ValueKind == JsonValueKind.True;

        // 给定行范围且未启用正则时，old_string: "" 视为省略（纯按行范围替换），避免严格 Schema 空串占位误报。
        if (oldStr is { Length: 0 } && scope.HasBounds && !regex)
            oldStr = null;

        if (oldStr is null && !scope.HasBounds)
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'old_string'（或指定 start_line/end_line 按行范围替换）。");
            return false;
        }

        if (!TryFindFirstNonNullProperty(obj, EditNewKeys, out var newElem) ||
            newElem.ValueKind != JsonValueKind.String ||
            newElem.GetString() is not { } newStr)
        {
            error = new PureToolResult(callId, false, $"{prefix}缺少必需参数 'new_string'。");
            return false;
        }

        if (regex && oldStr is null)
        {
            error = new PureToolResult(callId, false, $"{prefix}启用 regex 时必须提供 old_string 匹配模式。");
            return false;
        }

        op = new EditOpSpec(index, oldStr, newStr, replaceAll, regex, scope, prefix, isFromBatch);
        return true;
    }

    private async Task<PureToolResult> ExecuteEditRequestsAsync(
        string callId, IReadOnlyList<FileEditRequest> requests, CancellationToken ct)
    {
        using var pathLease = await AcquirePathsAsync(requests.Select(r => r.Target), ct).ConfigureAwait(false);

        // 先全量预检，再并发读取互不重复的目标文件，确保任一文件失败时不写任何文件。
        var buffers = new Dictionary<string, StagedEditableBuffer>(PathComparer);
        var uniqueToLoad = new List<FileEditRequest>();
        var seenTargets = new HashSet<string>(PathComparer);
        foreach (var req in requests)
        {
            if (CheckTargetWritableKind(req.WriteTarget, req.RelPath, "编辑") is { } kindErr)
                return new PureToolResult(callId, false, $"{req.Prefix}{kindErr}");
            if (!File.Exists(req.WriteTarget))
                return new PureToolResult(callId, false, $"{req.Prefix}文件不存在：'{req.RelPath}'。");
            if (DeniesWrite(req.Target, req.WriteTarget))
                return new PureToolResult(callId, false, $"{req.Prefix}访问被拒绝：安全策略禁止编辑 '{req.RelPath}'。");

            if (seenTargets.Add(req.WriteTarget))
                uniqueToLoad.Add(req);
        }

        if (uniqueToLoad.Count <= 1)
        {
            foreach (var req in uniqueToLoad)
            {
                var loaded = await LoadEditableFileAsync(callId, req.Target, req.WriteTarget, req.RelPath, ct).ConfigureAwait(false);
                if (loaded.Error is { } loadErr) return loadErr;
                buffers[req.WriteTarget] = new StagedEditableBuffer(req.RelPath, req.Target, req.WriteTarget, loaded.Content!, loaded.Encoding!, loaded.Digest);
            }
        }
        else
        {
            var loadedResults = new (string? Content, Encoding? Encoding, PureToolResult? Error, string Digest)[uniqueToLoad.Count];
            using var loadGate = new SemaphoreSlim(Math.Min(uniqueToLoad.Count, BatchReadMaxConcurrency));
            var loadTasks = new Task[uniqueToLoad.Count];
            for (var i = 0; i < uniqueToLoad.Count; i++)
            {
                var idx = i;
                var req = uniqueToLoad[idx];
                loadTasks[idx] = Task.Run(async () =>
                {
                    await loadGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        loadedResults[idx] = await LoadEditableFileAsync(callId, req.Target, req.WriteTarget, req.RelPath, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        loadGate.Release();
                    }
                }, ct);
            }
            await Task.WhenAll(loadTasks).ConfigureAwait(false);
            for (var i = 0; i < uniqueToLoad.Count; i++)
            {
                if (loadedResults[i].Error is { } loadErr) return loadErr;
                var req = uniqueToLoad[i];
                buffers[req.WriteTarget] = new StagedEditableBuffer(req.RelPath, req.Target, req.WriteTarget, loadedResults[i].Content!, loadedResults[i].Encoding!, loadedResults[i].Digest);
            }
        }

        return await ApplyEditsAsync(callId, requests, buffers, ct).ConfigureAwait(false);
    }

    private readonly record struct AppliedEditStep(
        int OpIndex,
        int WorkStartLine,
        int WorkEndLine,
        int LineDelta,
        int WorkStartChar,
        int WorkEndChar,
        int CharDelta,
        bool Changed = true);

    private sealed record FileEditSummary(
        string RelPath,
        int ReplacedCount,
        int SkippedNoOps,
        List<string> Previews,
        int OmittedPreviews,
        bool FilledEmpty,
        List<string> Notes);

    // Both physical and logical workspaces use the very same matching, sequential atomic edits,
    // smart scope resolution, preview and reporting rules. Only opening and committing depend on storage.
    internal async Task<PureToolResult> ApplyEditsAsync(string callId, IReadOnlyList<FileEditRequest> requests,
        Dictionary<string, StagedEditableBuffer> buffers, CancellationToken ct,
        Func<List<string>, PureToolResult?>? commitSnapshot = null)
    {
        var observed = new List<Observation>();
        var history = new Dictionary<string, List<AppliedEditStep>>(PathComparer);
        var allErrors = new List<string>();
        var totalSuppressedErrors = 0;
        var fileSummaries = new List<FileEditSummary>(requests.Count);

        void AddError(string message)
        {
            if (allErrors.Count < MaxBatchAggregatedErrors) allErrors.Add(message);
            else totalSuppressedErrors++;
        }

        foreach (var req in requests)
        {
            ct.ThrowIfCancellationRequested();
            var buf = buffers[req.WriteTarget];
            var initialRaw = buf.RawContent;
            if (!history.TryGetValue(req.WriteTarget, out var previous)) history[req.WriteTarget] = previous = [];
            void RecordChanges(List<AppliedEditStep> changes)
            {
                if (!IsWithinWorkspace(req.WriteTarget)) return;
                ObserveEdits(observed, Relative(req.WriteTarget), buf.Digest, previous, changes);
                previous.AddRange(changes);
            }

            if (initialRaw.Length == 0)
            {
                if (req.Operations.Count == 1 && req.Operations[0] is { OldString: "", Regex: false } fillOp)
                {
                    if (fillOp.NewString.Length == 0)
                    {
                        AddError($"{req.Prefix}old_string 与 new_string 完全相同，无需替换。");
                        continue;
                    }
                    RecordChanges([new(0, 1, 1, 0, 0, 0, fillOp.NewString.Length)]);
                    buf.RawContent = fillOp.NewString;
                    buf.RefreshDerived();
                    buf.Dirty = true;
                    fileSummaries.Add(new FileEditSummary(req.RelPath, 1, 0, [], 0, true, []));
                }
                else
                {
                    AddError($"{req.Prefix}文件 '{req.RelPath}' 为空，无法匹配 old_string（可用 old_string: \"\" 或 write_file 写入内容）。");
                }
                continue;
            }

            var initialLines = buf.Lines;
            var initialUniformEol = buf.UniformEol;
            string? initialNormCache = buf.NormalizedRawCache;

            var workingRaw = initialRaw;
            var workingLines = initialLines;
            var workingUniformEol = initialUniformEol;
            string? workingNormCache = initialNormCache;

            var appliedSteps = new List<AppliedEditStep>();
            var previews = new List<string>(req.Operations.Count);
            var notes = new List<string>();
            var omittedPreviews = 0;
            var previewBudgetLeft = MaxDiffPreviewChars / Math.Max(1, requests.Count);
            var failedThisReq = false;
            var replacedCount = 0;
            var skippedNoOps = 0;

            void RecordPreview(string beforeRaw, ResolvedEditMatch primary, List<int>? multiLines)
            {
                if (previewBudgetLeft <= 0)
                {
                    omittedPreviews++;
                    return;
                }
                var item = BuildEditPreview(beforeRaw, primary.Start, primary.Length, primary.Replacement, multiLines);
                if (item.Length > 0)
                {
                    previews.Add(item);
                    previewBudgetLeft -= item.Length;
                }
            }

            foreach (var op in req.Operations)
            {
                var isPureLineRange = op.OldString is null;
                var adjustedScope = ProjectLineScopeToWorking(op.Scope, appliedSteps, isPureLineRange, out var lineRangeOverlapOp);

                if (isPureLineRange)
                {
                    if (lineRangeOverlapOp is { } ov)
                    {
                        var leftPrefix = req.IsBatchArray ? $"{req.Prefix}edits[{ov}]" : req.Prefix + "前一条编辑";
                        var rightPrefix = req.IsBatchArray ? $"edits[{op.Index}]" : "后一条编辑";
                        AddError($"{leftPrefix} 与 {rightPrefix} 的替换行范围重叠，请拆成互不重叠的编辑。");
                        failedThisReq = true;
                        continue;
                    }

                    var (rangeMatch, rangeErr) = ResolveLineRangeMatch(
                        workingRaw, workingLines, workingUniformEol, op.NewString, adjustedScope, op.Prefix, req.RelPath);
                    if (rangeErr is not null || rangeMatch is not { } rm)
                    {
                        AddError(rangeErr ?? $"{op.Prefix}无法按行范围替换。");
                        failedThisReq = true;
                        continue;
                    }
                    if (string.Equals(workingRaw.Substring(rm.Start, rm.Length), rm.Replacement, StringComparison.Ordinal))
                    {
                        skippedNoOps++;
                        continue;
                    }

                    RecordPreview(workingRaw, rm, null);
                    var (nextRaw, newSteps, lenErr) = ApplyOrderedMatchesToWorking(workingRaw, workingLines, [rm], op.Index, req.Prefix, req.RelPath);
                    if (lenErr is not null)
                    {
                        AddError(lenErr);
                        failedThisReq = true;
                        continue;
                    }
                    workingRaw = nextRaw;
                    workingLines = BuildLineIndex(workingRaw);
                    workingUniformEol = DetectUniformLineEnding(workingRaw);
                    workingNormCache = null;
                    RecordChanges(newSteps);
                    appliedSteps.AddRange(newSteps);
                    replacedCount++;
                    continue;
                }

                if (op.OldString!.Length == 0)
                {
                    AddError(op.IsFromBatch ? $"{op.Prefix}缺少非空 old_string。" : $"{op.Prefix}old_string 不能为空。");
                    failedThisReq = true;
                    continue;
                }

                List<ResolvedEditMatch> matches;
                if (op.Regex)
                {
                    var (regexMatches, regexErr) = ResolveRegexMatches(
                        workingRaw, workingLines, workingUniformEol, op.OldString, op.NewString, adjustedScope, op.Prefix);
                    if (regexErr is not null)
                    {
                        AddError(regexErr);
                        failedThisReq = true;
                        continue;
                    }
                    matches = regexMatches;
                    if (matches.Count == 0 && op.Scope.HasBounds && adjustedScope != op.Scope)
                    {
                        var (rawScopedMatches, _) = ResolveRegexMatches(
                            workingRaw, workingLines, workingUniformEol, op.OldString, op.NewString, op.Scope, op.Prefix);
                        matches = rawScopedMatches;
                    }
                }
                else
                {
                    matches = ResolveMatches(
                        workingRaw, workingLines, workingUniformEol, op.OldString, op.NewString, adjustedScope, ref workingNormCache);
                    if (matches.Count == 0 && op.Scope.HasBounds && adjustedScope != op.Scope)
                    {
                        matches = ResolveMatches(
                            workingRaw, workingLines, workingUniformEol, op.OldString, op.NewString, op.Scope, ref workingNormCache);
                    }
                }

                // 行范围智能定位：单处替换在指定行范围内未命中时，安全回退到全文件唯一匹配或跨结束行/小漂移唯一候选。
                if (matches.Count == 0 && op.Scope.HasBounds && !op.ReplaceAll)
                {
                    var (smartMatches, scopeNote) = TryResolveSmartScopeFallback(
                        workingRaw, workingLines, workingUniformEol, op, adjustedScope, ref workingNormCache);
                    if (smartMatches.Count > 0)
                    {
                        matches = smartMatches;
                        if (scopeNote is not null) notes.Add(scopeNote);
                    }
                }

                if (matches.Count == 0)
                {
                    if (appliedSteps.Count > 0 && req.Operations.Count > 1 &&
                        TryFindConsumedOverlap(initialRaw, initialLines, initialUniformEol, ref initialNormCache, op, appliedSteps,
                            out var overlapOpIndex, out var origLineNo))
                    {
                        var leftPrefix = req.IsBatchArray ? $"{req.Prefix}edits[{overlapOpIndex}]" : req.Prefix + "前一条编辑";
                        var rightPrefix = req.IsBatchArray ? $"edits[{op.Index}]" : "后一条编辑";
                        AddError($"{leftPrefix} 与 {rightPrefix} 的替换范围重叠（原第 {origLineNo} 行匹配内容已被前序编辑改写），请合并或拆成互不重叠的编辑。");
                    }
                    else
                    {
                        AddError(BuildNoMatchMessage(workingRaw, workingLines, workingUniformEol, req.RelPath, op.OldString, adjustedScope, op.Regex, op.Prefix));
                    }
                    failedThisReq = true;
                    continue;
                }

                if (matches.Count > 1 && !op.ReplaceAll)
                {
                    var distinctLines = matches.Select(m => m.LineNumber).Distinct().Take(5).ToArray();
                    var lineHint = distinctLines.Length > 0 ? $"（在第 {string.Join("、", distinctLines)} 行）" : string.Empty;
                    var linePreviews = FormatMatchLinePreviews(workingRaw, workingLines, matches);
                    var previewBlock = linePreviews.Length > 0 ? $"\n各处匹配行原文：\n{linePreviews}" : string.Empty;
                    AddError($"{op.Prefix}在 '{req.RelPath}' 中找到 {matches.Count} 处匹配{lineHint}。请提供更多上下文行、使用 start_line/end_line 限定范围，或设置 replace_all: true。{previewBlock}");
                    failedThisReq = true;
                    continue;
                }

                var hasAnyChange = false;
                foreach (var m in matches)
                {
                    if (!string.Equals(workingRaw.Substring(m.Start, m.Length), m.Replacement, StringComparison.Ordinal))
                    {
                        hasAnyChange = true;
                        break;
                    }
                }
                if (!hasAnyChange)
                {
                    skippedNoOps++;
                    continue;
                }

                RecordPreview(
                    workingRaw,
                    matches[0],
                    op.ReplaceAll && matches.Count > 1 ? matches.Select(m => m.LineNumber).ToList() : null);

                var (updatedRaw, opSteps, applyErr) = ApplyOrderedMatchesToWorking(workingRaw, workingLines, matches, op.Index, req.Prefix, req.RelPath);
                if (applyErr is not null)
                {
                    AddError(applyErr);
                    failedThisReq = true;
                    continue;
                }

                workingRaw = updatedRaw;
                workingLines = BuildLineIndex(workingRaw);
                workingUniformEol = DetectUniformLineEnding(workingRaw);
                workingNormCache = null;
                RecordChanges(opSteps);
                appliedSteps.AddRange(opSteps);
                replacedCount += matches.Count;
            }

            if (failedThisReq) continue;
            if (replacedCount == 0)
            {
                fileSummaries.Add(new FileEditSummary(req.RelPath, 0, skippedNoOps, [], 0, false, notes));
                continue;
            }

            buf.RawContent = workingRaw;
            buf.Lines = workingLines;
            buf.UniformEol = workingUniformEol;
            buf.NormalizedRawCache = null;
            buf.Dirty = true;
            fileSummaries.Add(new FileEditSummary(req.RelPath, replacedCount, skippedNoOps, previews, omittedPreviews, false, notes));
        }

        if (allErrors.Count > 0)
        {
            if (totalSuppressedErrors > 0)
                allErrors.Add($"... 另有 {totalSuppressedErrors} 条编辑未通过，已整体取消写盘。");
            return new PureToolResult(callId, false, string.Join("\n", allErrors));
        }

        var encodingNotes = new List<string>();
        if (commitSnapshot != null)
        {
            if (commitSnapshot(encodingNotes) is { } failure) return failure;
        }
        else
        {
            var dirtyBuffers = buffers.Values.Where(b => b.Dirty).ToArray();
            if (dirtyBuffers.Length <= 1)
            {
                foreach (var buf in dirtyBuffers)
                {
                    var commit = await WriteTextAtomicWithTargetAsync(
                        buf.Target, buf.RawContent, buf.OriginalEncoding, existedHint: true, ct).ConfigureAwait(false);
                    if (commit.UpgradedToUtf8)
                        encodingNotes.Add($"{buf.RelPath}: 原 {DescribeEncodingName(buf.OriginalEncoding)} 无法无损容纳新增字符，已转为无 BOM UTF-8");
                }
            }
            else
            {
                var commits = new WriteCommitOutcome[dirtyBuffers.Length];
                using var writeGate = new SemaphoreSlim(Math.Min(dirtyBuffers.Length, BatchReadMaxConcurrency));
                var writeTasks = new Task[dirtyBuffers.Length];
                for (var i = 0; i < dirtyBuffers.Length; i++)
                {
                    var idx = i;
                    var buf = dirtyBuffers[idx];
                    writeTasks[idx] = Task.Run(async () =>
                    {
                        await writeGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            commits[idx] = await WriteTextAtomicWithTargetAsync(
                                buf.Target, buf.RawContent, buf.OriginalEncoding, existedHint: true, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            writeGate.Release();
                        }
                    }, ct);
                }
                await Task.WhenAll(writeTasks).ConfigureAwait(false);
                for (var i = 0; i < dirtyBuffers.Length; i++)
                {
                    if (commits[i].UpgradedToUtf8)
                        encodingNotes.Add($"{dirtyBuffers[i].RelPath}: 原 {DescribeEncodingName(dirtyBuffers[i].OriginalEncoding)} 无法无损容纳新增字符，已转为无 BOM UTF-8");
                }
            }
        }

        PureToolResult Success(string content) => new(callId, true, content) { Observed = observed.AsReadOnly() };
        if (requests.Count == 1)
        {
            var req = requests[0];
            var fs = fileSummaries[0];
            string header;
            if (fs.FilledEmpty)
                header = $"已成功写入空文件 '{fs.RelPath}'（{CountTextLines(buffers[req.WriteTarget].RawContent)} 行）。";
            else if (fs.ReplacedCount == 0 && fs.SkippedNoOps > 0)
                header = $"'{fs.RelPath}' 中匹配内容已与目标文本一致，无需修改（跳过了 {fs.SkippedNoOps} 条无变更项）。";
            else if (req.IsBatchArray)
                header = $"已成功更新 '{fs.RelPath}'（{req.Operations.Count} 条编辑，共替换 {fs.ReplacedCount} 处{(fs.SkippedNoOps > 0 ? $"，跳过 {fs.SkippedNoOps} 条无变更项" : "")}）。";
            else
                header = $"已成功更新 '{fs.RelPath}'（替换了 {fs.ReplacedCount} 处）。";

            var allNotes = new List<string>(encodingNotes.Count + fs.Notes.Count);
            allNotes.AddRange(encodingNotes);
            allNotes.AddRange(fs.Notes);
            foreach (var note in allNotes)
                header += "\n注：" + note;

            if (fs.Previews.Count == 0 && fs.OmittedPreviews == 0)
                return Success(header);

            var body = new StringBuilder(header);
            foreach (var p in fs.Previews)
                body.AppendLine().Append(p);
            if (fs.OmittedPreviews > 0)
                body.AppendLine().Append($"... (其余 {fs.OmittedPreviews} 条预览超出展示预算，已全部落盘)");
            return Success(body.ToString());
        }

        var totalReplaced = fileSummaries.Sum(s => s.ReplacedCount);
        var totalSkipped = fileSummaries.Sum(s => s.SkippedNoOps);
        var multiOut = new StringBuilder($"已成功编辑 {requests.Count} 项请求（共 {buffers.Values.Count(b => b.Dirty)} 个文件，替换 {totalReplaced} 处{(totalSkipped > 0 ? $"，跳过 {totalSkipped} 条无变更项" : "")}）：");
        if (encodingNotes.Count > 0)
        {
            foreach (var note in encodingNotes)
                multiOut.AppendLine().Append($"注：{note}");
        }
        foreach (var fs in fileSummaries)
        {
            var desc = fs.FilledEmpty
                ? "写入空文件"
                : fs.ReplacedCount == 0 && fs.SkippedNoOps > 0
                    ? $"无变更（跳过 {fs.SkippedNoOps} 条相同项）"
                    : $"替换 {fs.ReplacedCount} 处{(fs.SkippedNoOps > 0 ? $"（跳过 {fs.SkippedNoOps} 条无变更项）" : "")}";
            multiOut.AppendLine().Append($"- {fs.RelPath}: {desc}");
            foreach (var note in fs.Notes)
                multiOut.AppendLine().Append($"  注：{note}");
            foreach (var p in fs.Previews)
                multiOut.AppendLine().Append(p);
            if (fs.OmittedPreviews > 0)
                multiOut.AppendLine().Append($"... (该文件其余 {fs.OmittedPreviews} 条预览超出展示预算)");
        }
        return Success(multiOut.ToString());
    }

    private static EditLineScope ProjectLineScopeToWorking(
        EditLineScope origScope, List<AppliedEditStep> steps, bool isPureLineRange, out int? overlapOpIndex)
    {
        overlapOpIndex = null;
        if (!origScope.HasBounds || steps.Count == 0) return origScope;

        if (isPureLineRange)
        {
            var curStart = origScope.StartLine ?? 1;
            var curEnd = origScope.EndLine ?? curStart;
            foreach (var step in steps)
            {
                if (curStart <= step.WorkEndLine && curEnd >= step.WorkStartLine)
                {
                    overlapOpIndex = step.OpIndex;
                    return origScope;
                }
                if (curStart > step.WorkEndLine)
                {
                    curStart = Math.Max(1, curStart + step.LineDelta);
                    curEnd = Math.Max(curStart, curEnd + step.LineDelta);
                }
            }
            return new EditLineScope(curStart, curEnd);
        }

        int? s = origScope.StartLine;
        int? e = origScope.EndLine;
        foreach (var step in steps)
        {
            if (s is { } sv)
            {
                if (sv > step.WorkEndLine)
                    s = Math.Max(1, sv + step.LineDelta);
                else if (sv >= step.WorkStartLine)
                    s = Math.Min(sv, step.WorkStartLine);
            }
            if (e is { } ev)
            {
                if (ev >= step.WorkEndLine)
                    e = Math.Max(s ?? 1, ev + step.LineDelta);
                else if (ev >= step.WorkStartLine)
                    e = Math.Max(s ?? 1, step.WorkEndLine + step.LineDelta);
            }
        }
        return new EditLineScope(s, e);
    }

    private static (List<ResolvedEditMatch> Matches, string? Note) TryResolveSmartScopeFallback(
        string workingRaw, LineSpan[] workingLines, string? workingUniformEol,
        EditOpSpec op, EditLineScope effectiveScope, ref string? workingNormCache)
    {
        List<ResolvedEditMatch> wholeMatches;
        if (op.Regex)
        {
            var (rm, err) = ResolveRegexMatches(
                workingRaw, workingLines, workingUniformEol, op.OldString!, op.NewString, default, op.Prefix);
            if (err is not null) return ([], null);
            wholeMatches = rm;
        }
        else
        {
            wholeMatches = ResolveMatches(
                workingRaw, workingLines, workingUniformEol, op.OldString!, op.NewString, default, ref workingNormCache);
        }

        if (wholeMatches.Count == 0) return ([], null);

        if (wholeMatches.Count == 1)
        {
            return (wholeMatches,
                $"{op.Prefix}指定 {op.Scope.FormatRange()} 内未命中，已自动定位到全文件唯一匹配（第 {wholeMatches[0].LineNumber} 行）");
        }

        var scopeStart = effectiveScope.StartLine ?? 1;
        var scopeEnd = effectiveScope.EndLine ?? workingLines.Length;

        var startedInside = new List<ResolvedEditMatch>();
        foreach (var m in wholeMatches)
        {
            if (m.LineNumber >= scopeStart && m.LineNumber <= scopeEnd)
                startedInside.Add(m);
        }
        if (startedInside.Count == 1)
        {
            return (startedInside,
                $"{op.Prefix}目标块始于指定范围第 {startedInside[0].LineNumber} 行并跨越了结束行，已自动完成匹配");
        }

        int DistToScope(int lineNo) =>
            lineNo < scopeStart ? scopeStart - lineNo : lineNo > scopeEnd ? lineNo - scopeEnd : 0;

        var ordered = wholeMatches.OrderBy(m => DistToScope(m.LineNumber)).ToArray();
        var bestDist = DistToScope(ordered[0].LineNumber);
        var secondDist = DistToScope(ordered[1].LineNumber);
        if (bestDist <= SmartScopeDriftWindow && secondDist > SmartScopeDriftWindow && secondDist - bestDist >= 10)
        {
            return ([ordered[0]],
                $"{op.Prefix}指定 {op.Scope.FormatRange()} 内未命中，已自动定位到附近唯一候选匹配（第 {ordered[0].LineNumber} 行，偏移 {bestDist} 行）");
        }

        return ([], null);
    }

    private static bool TryFindConsumedOverlap(
        string initialRaw, LineSpan[] initialLines, string? initialUniformEol, ref string? initialNormCache,
        EditOpSpec op, List<AppliedEditStep> steps, out int overlapOpIndex, out int origLineNo)
    {
        overlapOpIndex = -1;
        origLineNo = 0;
        if (op.OldString is not { Length: > 0 }) return false;

        List<ResolvedEditMatch> origMatches;
        if (op.Regex)
        {
            var (rm, err) = ResolveRegexMatches(
                initialRaw, initialLines, initialUniformEol, op.OldString, string.Empty, op.Scope, string.Empty);
            if (err is not null) return false;
            origMatches = rm;
        }
        else
        {
            origMatches = ResolveMatches(
                initialRaw, initialLines, initialUniformEol, op.OldString, string.Empty, op.Scope, ref initialNormCache);
            if (origMatches.Count == 0 && op.Scope.HasBounds && !op.ReplaceAll)
            {
                origMatches = ResolveMatches(
                    initialRaw, initialLines, initialUniformEol, op.OldString, string.Empty, default, ref initialNormCache);
            }
        }

        foreach (var om in origMatches)
        {
            var curStart = om.Start;
            var curEnd = om.Start + om.Length;
            foreach (var step in steps)
            {
                var intersects = step.WorkStartChar == step.WorkEndChar
                    ? curStart < step.WorkStartChar && curEnd > step.WorkStartChar
                    : curStart < step.WorkEndChar && curEnd > step.WorkStartChar;
                if (intersects)
                {
                    overlapOpIndex = step.OpIndex;
                    origLineNo = om.LineNumber;
                    return true;
                }
                if (curStart >= step.WorkEndChar)
                {
                    curStart += step.CharDelta;
                    curEnd += step.CharDelta;
                }
            }
        }
        return false;
    }

    private static (string NextRaw, List<AppliedEditStep> Steps, string? Error) ApplyOrderedMatchesToWorking(
        string workingRaw, LineSpan[] workingLines, IReadOnlyList<ResolvedEditMatch> matches,
        int opIndex, string reqPrefix, string relPath)
    {
        var ordered = matches.Count <= 1
            ? matches
            : matches.OrderBy(m => m.Start).ThenBy(m => m.Length).ToArray();

        long replacedLength = workingRaw.Length;
        foreach (var m in ordered)
            replacedLength += (long)m.Replacement.Length - m.Length;
        if (replacedLength > int.MaxValue)
        {
            return (workingRaw, [],
                $"{reqPrefix}编辑结果超过 {int.MaxValue} 个字符，无法在单次字符串中表示 '{relPath}'。");
        }

        var sb = new StringBuilder((int)replacedLength);
        var steps = new List<AppliedEditStep>(ordered.Count);
        var copiedThrough = 0;
        var cumulativeLineDelta = 0;
        var cumulativeCharDelta = 0;

        foreach (var m in ordered)
        {
            sb.Append(workingRaw, copiedThrough, m.Start - copiedThrough);
            sb.Append(m.Replacement);
            copiedThrough = m.Start + m.Length;

            var oldSpan = workingRaw.AsSpan(m.Start, m.Length);
            var lineDelta = CountChar(m.Replacement.AsSpan(), '\n') - CountChar(oldSpan, '\n');
            var charDelta = m.Replacement.Length - m.Length;
            var startLine = FindLineNumberAtOffset(workingLines, m.Start);
            var endOffset = m.Length > 0 ? m.Start + m.Length - 1 : m.Start;
            var endLine = FindLineNumberAtOffset(workingLines, endOffset);

            steps.Add(new AppliedEditStep(
                opIndex,
                startLine + cumulativeLineDelta,
                endLine + cumulativeLineDelta,
                lineDelta,
                m.Start + cumulativeCharDelta,
                m.Start + m.Length + cumulativeCharDelta,
                charDelta,
                !oldSpan.SequenceEqual(m.Replacement)));

            cumulativeLineDelta += lineDelta;
            cumulativeCharDelta += charDelta;
        }
        sb.Append(workingRaw, copiedThrough, workingRaw.Length - copiedThrough);
        return (sb.ToString(), steps, null);
    }

    private static int CountChar(ReadOnlySpan<char> span, char ch)
    {
        var count = 0;
        for (var i = 0; i < span.Length; i++)
            if (span[i] == ch) count++;
        return count;
    }

    private static async Task<(string? Content, Encoding? Encoding, PureToolResult? Error, string Digest)> LoadEditableFileAsync(
        string callId, string target, string writeTarget, string relPath, CancellationToken ct)
    {
        var (bytes, tooLarge) = await ReadFileBytesBoundedAsync(writeTarget, MaxEditableFileBytes, ct).ConfigureAwait(false);
        if (tooLarge || bytes is null)
            return (null, null, new PureToolResult(callId, false,
                $"文件 '{relPath}' 超过单次内存数组上限（约 2 GiB），请改用 run_command 处理。"), "");

        var decoded = TextFileEncoding.TryDecode(bytes);
        if (decoded is null)
        {
            var reason = !TextFileEncoding.HasWideBom(bytes) && bytes.AsSpan().Contains((byte)0)
                ? $"'{relPath}' 包含 NUL 字节，疑似二进制文件，已拒绝编辑。"
                : $"'{relPath}' 无法作为 UTF-8/UTF-16/UTF-32 或兼容文本编码（如 GB18030/GBK/Windows-1252）无损解码，已拒绝编辑。";
            return (null, null, new PureToolResult(callId, false, reason), "");
        }

        return (decoded.Value.Text, decoded.Value.Encoding, null, Digest(bytes));
    }

    private static string? DetectUniformLineEnding(string text)
    {
        var hasCrlf = false;
        var hasBareLf = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') hasCrlf = true;
            else hasBareLf = true;
            if (hasCrlf && hasBareLf) return null;
        }
        return hasCrlf ? "\r\n" : hasBareLf ? "\n" : null;
    }

    private static string BuildNoMatchMessage(
        string rawContent, LineSpan[] lines, string? uniformEol, string relPath,
        string oldStr, EditLineScope scope, bool isRegex, string? prefix = null)
    {
        var head = prefix ?? string.Empty;
        if (!isRegex &&
            TryStripReadLinePrefixes(oldStr, out var stripped, out var hadFooter))
        {
            string? dummyCache = null;
            if (ResolveMatches(rawContent, lines, uniformEol, stripped, string.Empty, scope, ref dummyCache).Count > 0 ||
                (scope.HasBounds && ResolveMatches(rawContent, lines, uniformEol, stripped, string.Empty, default, ref dummyCache).Count > 0))
            {
                var extra = hadFooter ? "及续读提示行" : string.Empty;
                return $"{head}在 '{relPath}' 中未找到匹配的 old_string。检测到 old_string 包含类似 read_file 分页输出的 '行号\\t' 前缀{extra}（去掉后可命中原文），请剥离后重试。";
            }
        }

        if (isRegex)
        {
            string? litCache = null;
            var litMatches = ResolveMatches(rawContent, lines, uniformEol, oldStr, string.Empty, scope, ref litCache);
            if (litMatches.Count == 0 && scope.HasBounds)
                litMatches = ResolveMatches(rawContent, lines, uniformEol, oldStr, string.Empty, default, ref litCache);
            if (litMatches.Count > 0)
            {
                var litLines = string.Join("、", litMatches.Select(m => m.LineNumber).Distinct().Take(5));
                var snippet = FormatRawSnippet(rawContent, lines, litMatches[0].LineNumber, litMatches[0].LineNumber + 4);
                var snippetBlock = snippet.Length > 0 ? "\n" + snippet : string.Empty;
                return $"{head}在 '{relPath}' 中未找到匹配的 regex 模式（注意：当前启用了 regex: true，但原文第 {litLines} 行存在字面量匹配；若非正则替换请关闭 regex 或转义正则元字符）。{snippetBlock}";
            }
        }

        if (!isRegex && FindTrimmedLineMatch(rawContent, lines, oldStr, scope) is { } nearLine)
        {
            var needleLineCount = Math.Max(1, oldStr.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Length);
            var snippet = FormatRawSnippet(rawContent, lines, nearLine, nearLine + needleLineCount - 1);
            var snippetBlock = snippet.Length > 0 ? "\n" + snippet : string.Empty;
            return $"{head}在 '{relPath}' 中未找到匹配的 old_string（第 {nearLine} 行附近存在缩进或行尾空白不同的相似内容）。{snippetBlock}";
        }

        if (scope.HasBounds)
        {
            if (lines.Length > 0 && (scope.StartLine ?? 1) > lines.Length)
                return $"{head}在 '{relPath}' 指定的 {scope.FormatRange()}（超出总行数 {lines.Length}）中未找到匹配。";

            string? fullCache = null;
            var wholeMatches = isRegex
                ? ResolveRegexMatches(rawContent, lines, uniformEol, oldStr, string.Empty, default, string.Empty).Matches
                : ResolveMatches(rawContent, lines, uniformEol, oldStr, string.Empty, default, ref fullCache);
            if (wholeMatches.Count > 0)
            {
                var elsewhere = string.Join("、", wholeMatches.Select(m => m.LineNumber).Distinct().Take(5));
                var previews = FormatMatchLinePreviews(rawContent, lines, wholeMatches);
                var previewBlock = previews.Length > 0 ? $"\n全文件匹配位置：\n{previews}" : string.Empty;
                return $"{head}在 '{relPath}' 的指定 {scope.FormatRange()} 内未找到匹配（但在第 {elsewhere} 行存在匹配，不在指定范围内）。{previewBlock}";
            }

            var scopeSnippet = FormatRawSnippet(rawContent, lines, scope.StartLine ?? 1, scope.EndLine ?? Math.Min(lines.Length, (scope.StartLine ?? 1) + 11));
            var sb = new StringBuilder($"{head}在 '{relPath}' 的指定 {scope.FormatRange()} 内未找到匹配。");
            if (scopeSnippet.Length > 0)
                sb.AppendLine().Append(scopeSnippet);
            if (!isRegex && FindBestCandidateWindow(rawContent, lines, oldStr, default) is { } cand &&
                (cand.EndLine < (scope.StartLine ?? 1) || cand.StartLine > (scope.EndLine ?? lines.Length)))
            {
                var candSnippet = FormatRawSnippet(rawContent, lines, cand.StartLine - 1, cand.EndLine + 1, maxLines: 8, maxChars: 600);
                sb.AppendLine().Append($"文件其他位置（第 {cand.StartLine}-{cand.EndLine} 行附近）存在最相似内容：");
                if (candSnippet.Length > 0)
                    sb.AppendLine().Append(candSnippet);
            }
            return sb.ToString();
        }

        if (!isRegex && FindBestCandidateWindow(rawContent, lines, oldStr, default) is { } best)
        {
            var snippet = FormatRawSnippet(rawContent, lines, best.StartLine - 1, best.EndLine + 1);
            var rangeLabel = best.StartLine == best.EndLine ? $"第 {best.StartLine} 行" : $"第 {best.StartLine}-{best.EndLine} 行";
            var snippetBlock = snippet.Length > 0 ? "\n" + snippet : string.Empty;
            return $"{head}在 '{relPath}' 中未找到匹配的 old_string。最相似内容位于{rangeLabel}附近（请核对具体差异后重试）：{snippetBlock}";
        }

        return $"{head}在 '{relPath}' 中未找到匹配的 {(isRegex ? "regex 模式" : "old_string")}。请使用 read_file 确认最新内容。";
    }

    private static bool IsReadFileFooterLine(string line) =>
        line.StartsWith("[已读取至第 ", StringComparison.Ordinal) ||
        line.StartsWith("[本页已达输出上限", StringComparison.Ordinal) ||
        line.StartsWith("[选区输出已达上限", StringComparison.Ordinal) ||
        line.StartsWith("[文件共 ", StringComparison.Ordinal) ||
        line.StartsWith("[文件较长，已按行截断", StringComparison.Ordinal);

    private static bool TryStripReadLinePrefixes(string text, out string stripped, out bool hadFooter)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        hadFooter = false;
        while (lines.Count > 0)
        {
            var last = lines[^1];
            if (IsReadFileFooterLine(last))
            {
                lines.RemoveAt(lines.Count - 1);
                hadFooter = true;
                while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
                continue;
            }
            break;
        }
        var strippedCount = 0;
        var nonEmptyCount = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) continue;
            nonEmptyCount++;
            var match = ReadLinePrefixRegex.Match(lines[i]);
            if (match.Success)
            {
                lines[i] = lines[i][match.Length..];
                strippedCount++;
            }
        }
        if (strippedCount == 0 || nonEmptyCount == 0)
        {
            stripped = string.Empty;
            return false;
        }
        stripped = string.Join('\n', lines);
        return stripped.Length > 0;
    }

    private static int? FindTrimmedLineMatch(string rawContent, LineSpan[] haySpans, string oldStr, EditLineScope scope)
    {
        var needleLines = oldStr.Replace("\r\n", "\n").Split('\n');
        if (needleLines.Length is 0 or > 200 || haySpans.Length < needleLines.Length) return null;
        var trimmedNeedle = new string[needleLines.Length];
        var hasContent = false;
        for (var i = 0; i < needleLines.Length; i++)
        {
            trimmedNeedle[i] = needleLines[i].Trim();
            if (trimmedNeedle[i].Length > 0) hasContent = true;
        }
        if (!hasContent) return null;

        var first = Math.Max(0, (scope.StartLine ?? 1) - 1);
        var last = Math.Min(haySpans.Length - 1, (scope.EndLine ?? haySpans.Length) - 1);
        var limit = last - trimmedNeedle.Length + 1;
        for (var i = first; i <= limit; i++)
        {
            var firstLineSpan = haySpans[i];
            if (!rawContent.AsSpan(firstLineSpan.ContentStart, firstLineSpan.ContentEnd - firstLineSpan.ContentStart)
                    .Trim().Equals(trimmedNeedle[0], StringComparison.Ordinal))
                continue;

            var allMatch = true;
            for (var j = 1; j < trimmedNeedle.Length; j++)
            {
                var lineSpan = haySpans[i + j];
                if (!rawContent.AsSpan(lineSpan.ContentStart, lineSpan.ContentEnd - lineSpan.ContentStart)
                        .Trim().Equals(trimmedNeedle[j], StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch) return i + 1;
        }
        return null;
    }

    private static string BuildEditPreview(
        string original, int matchStart, int matchLength, string newStr, IReadOnlyList<int>? allLines = null)
    {
        if (matchStart < 0 || matchStart + matchLength > original.Length)
            return string.Empty;

        var oldStr = original.Substring(matchStart, matchLength);
        var baseLineNo = 1;
        for (var i = 0; i < matchStart; i++) if (original[i] == '\n') baseLineNo++;

        var oldLines = oldStr.Replace("\r\n", "\n").Split('\n');
        var newLines = newStr.Replace("\r\n", "\n").Split('\n');

        // 剥离首尾完全相同的上下文行，避免长锚点把真正的变更挤到省略号后面。
        var commonPrefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (commonPrefix < minLen && string.Equals(oldLines[commonPrefix], newLines[commonPrefix], StringComparison.Ordinal))
            commonPrefix++;

        var commonSuffix = 0;
        while (commonSuffix < minLen - commonPrefix &&
               string.Equals(oldLines[oldLines.Length - 1 - commonSuffix], newLines[newLines.Length - 1 - commonSuffix], StringComparison.Ordinal))
            commonSuffix++;

        var contextStart = Math.Max(0, commonPrefix - PreviewContextLines);
        var oldChangedCount = oldLines.Length - commonPrefix - commonSuffix;
        var newChangedCount = newLines.Length - commonPrefix - commonSuffix;
        var trailingContext = Math.Min(commonSuffix, PreviewContextLines);
        var headerLine = baseLineNo + commonPrefix;

        var multiNote = string.Empty;
        if (allLines is { Count: > 1 })
        {
            var distinct = allLines.Distinct().ToArray();
            multiNote = $"（共 {allLines.Count} 处，位于第 {string.Join("、", distinct.Take(5))}{(distinct.Length > 5 ? "…" : "")} 行）";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"@@ 第 {headerLine} 行附近变更{multiNote} @@");
        for (var i = contextStart; i < commonPrefix; i++)
            sb.AppendLine($"  {ClipPreviewLine(oldLines[i])}");
        for (var i = 0; i < Math.Min(oldChangedCount, MaxPreviewChangedLines); i++)
            sb.AppendLine($"- {ClipPreviewLine(oldLines[commonPrefix + i])}");
        if (oldChangedCount > MaxPreviewChangedLines)
            sb.AppendLine($"- ... (其余 {oldChangedCount - MaxPreviewChangedLines} 行)");
        for (var i = 0; i < Math.Min(newChangedCount, MaxPreviewChangedLines); i++)
            sb.AppendLine($"+ {ClipPreviewLine(newLines[commonPrefix + i])}");
        if (newChangedCount > MaxPreviewChangedLines)
            sb.AppendLine($"+ ... (其余 {newChangedCount - MaxPreviewChangedLines} 行)");
        for (var i = 0; i < trailingContext; i++)
            sb.AppendLine($"  {ClipPreviewLine(oldLines[oldLines.Length - commonSuffix + i])}");
        return sb.ToString().TrimEnd();
    }

    private static string ClipPreviewLine(string line) =>
        line.Length <= MaxPreviewLineChars
            ? line
            : line[..SafeSliceLength(line, MaxPreviewLineChars)] + $" …[共 {line.Length} 字符]";
}
