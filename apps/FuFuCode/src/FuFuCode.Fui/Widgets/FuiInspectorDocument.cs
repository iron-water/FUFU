using System.Globalization;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Fui;

/// <summary>A single tab inside the unified FUI text/code/diff/tool/file inspector.</summary>
internal sealed record FuiInspectorTab(
    string Id,
    string Label,
    string Content,
    string Language = "",
    bool DefaultWrap = false,
    int? FocusStartLine = null,
    int? FocusEndLine = null,
    string? ExternalFilePath = null,
    string? Badge = null,
    bool ShowLineNumbers = true);

/// <summary>Multi-tab untruncated review document attached to a <see cref="FuiRichBlock"/>.</summary>
internal sealed record FuiInspectorDocument(
    IReadOnlyList<FuiInspectorTab> Tabs,
    string? DefaultExternalTarget = null,
    string? TempFileExtension = null,
    string? Subtitle = null);

/// <summary>
/// Builds complete, untruncated review documents for tool calls (including full LCS unified diffs for
/// edits/patches and multi-tab stdout/stderr/command views for shell tools), local file links (with
/// #Lstart-Lend focus highlighting), and Markdown code blocks.
/// </summary>
internal static class FuiInspectorDocumentBuilder
{
    private const long MaxFullTextFileBytes = 4 * 1024 * 1024;
    private const int PreviewChunkBytes = 2 * 1024 * 1024;
    private const int MaxDirectoryEntries = 2000;
    private const int MaxLcsMatrixCells = 2_000_000;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".apng", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".dib", ".ico", ".cur",
        ".svg", ".svgz", ".qoi", ".tga", ".ppm", ".pgm", ".pbm", ".pam", ".hdr",
        ".tif", ".tiff", ".avif", ".heic", ".heif", ".jxl"
    };

    internal static FuiRichBlock BuildForCodeBlock(string title, string language, string source)
    {
        var clean = TerminalText.Clean(source ?? "");
        var normLang = SyntaxHighlighter.NormalizeLanguage(language);
        var ext = ExtensionForLanguage(normLang);
        var lines = SplitNormalizedLines(clean);
        var natW = lines.Length == 0 ? 0 : lines.Max(l => TerminalText.Width(l));
        var tab = new FuiInspectorTab(
            Id: "code",
            Label: string.IsNullOrWhiteSpace(language) ? "代码" : language,
            Content: clean,
            Language: normLang,
            DefaultWrap: normLang is "" or "markdown" or "text",
            Badge: $"{lines.Length}行");
        var doc = new FuiInspectorDocument([tab], TempFileExtension: ext);
        return new FuiRichBlock(
            FuiRichBlock.ComputeKey(FuiRichBlockKind.Code, normLang.Length > 0 ? normLang : "text", clean),
            FuiRichBlockKind.Code,
            string.IsNullOrWhiteSpace(title) ? "代码" : title,
            normLang.Length > 0 ? normLang : "text",
            clean,
            SupportsImageMode: false,
            SupportsTextMode: true,
            UnclippedTextLines: lines,
            NaturalTextWidth: natW,
            AllowInlinePan: false,
            IsCurrentlyImage: false,
            Inspector: doc);
    }

    internal static FuiRichBlock BuildForFile(string fileUriOrPath, string? projectRoot,
        IReadOnlyList<string>? additionalRoots = null)
    {
        string localPath;
        int? startLine = null;
        int? endLine = null;
        int? column = null;
        string canonicalUri;

        if (FuiFileLinks.TryParseLocalFileUriRange(fileUriOrPath, out localPath, out startLine, out endLine, out column))
        {
            canonicalUri = FuiFileLinks.BuildFileUri(localPath, startLine, column, endLine);
        }
        else if (FuiFileLinks.TryResolveExisting(fileUriOrPath, projectRoot, out var resolvedUri, additionalRoots) &&
                 FuiFileLinks.TryParseLocalFileUriRange(resolvedUri, out localPath, out startLine, out endLine, out column))
        {
            canonicalUri = resolvedUri;
        }
        else
        {
            var errTab = new FuiInspectorTab("error", "文件", $"无法定位本地文件：{fileUriOrPath}", DefaultWrap: true, ShowLineNumbers: false);
            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.File, "file", fileUriOrPath),
                FuiRichBlockKind.File,
                Path.GetFileName(fileUriOrPath) is { Length: > 0 } n ? n : fileUriOrPath,
                "text",
                "",
                SupportsImageMode: false,
                SupportsTextMode: true,
                Inspector: new FuiInspectorDocument([errTab], DefaultExternalTarget: fileUriOrPath));
        }

        var fileName = Path.GetFileName(localPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = localPath;
        var title = startLine is > 0
            ? (endLine is > 0 && endLine.Value > startLine.Value
                ? $"{fileName}:{startLine.Value}-{endLine.Value}"
                : $"{fileName}:{startLine.Value}")
            : fileName;

        // Directory inspection
        if (Directory.Exists(localPath))
        {
            var listing = BuildDirectoryListing(localPath, out var summary);
            var dirTab = new FuiInspectorTab("dir", "目录", listing, Language: "", DefaultWrap: false,
                ExternalFilePath: localPath, Badge: summary, ShowLineNumbers: true);
            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.File, "dir", localPath),
                FuiRichBlockKind.File,
                fileName + "/",
                "dir",
                listing,
                SupportsImageMode: false,
                SupportsTextMode: true,
                LocalFilePath: localPath,
                Inspector: new FuiInspectorDocument([dirTab], DefaultExternalTarget: canonicalUri, Subtitle: localPath));
        }

        if (!File.Exists(localPath))
        {
            var missingTab = new FuiInspectorTab("missing", "文件", $"文件不存在或已被移除：\n{localPath}",
                DefaultWrap: true, ShowLineNumbers: false);
            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.File, "missing", localPath),
                FuiRichBlockKind.File,
                title,
                "text",
                "",
                SupportsImageMode: false,
                SupportsTextMode: true,
                LocalFilePath: localPath,
                Inspector: new FuiInspectorDocument([missingTab], DefaultExternalTarget: canonicalUri, Subtitle: localPath));
        }

        var ext = Path.GetExtension(localPath);
        if (ImageExtensions.Contains(ext))
        {
            var mime = MimeForImageExtension(ext);
            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.Image, mime, localPath),
                FuiRichBlockKind.Image,
                fileName,
                mime,
                "",
                SupportsImageMode: true,
                SupportsTextMode: false,
                IsCurrentlyImage: true,
                ImageMime: mime,
                LocalFilePath: localPath);
        }

        try
        {
            var info = new FileInfo(localPath);
            if (IsLikelyBinaryFile(localPath, info.Length))
            {
                var binText =
                    $"文件：{localPath}\n" +
                    $"大小：{FormatBytes(info.Length)}\n" +
                    $"类型：{(ext.Length > 0 ? ext : "未知二进制")}\n\n" +
                    "此文件为二进制格式，暂不支持文本审阅。\n" +
                    "按 O 或点击顶栏 [外开] 使用系统默认程序或在资源管理器中定位。";
                var binTab = new FuiInspectorTab("binary", "二进制信息", binText, DefaultWrap: true,
                    ExternalFilePath: localPath, Badge: FormatBytes(info.Length), ShowLineNumbers: false);
                return new FuiRichBlock(
                    FuiRichBlock.ComputeKey(FuiRichBlockKind.File, "binary", localPath),
                    FuiRichBlockKind.File,
                    title,
                    "binary",
                    localPath,
                    SupportsImageMode: false,
                    SupportsTextMode: true,
                    LocalFilePath: localPath,
                    Inspector: new FuiInspectorDocument([binTab], DefaultExternalTarget: canonicalUri, Subtitle: localPath));
            }

            string rawText;
            var truncatedNotice = false;
            if (info.Length <= MaxFullTextFileBytes)
            {
                rawText = File.ReadAllText(localPath, Encoding.UTF8);
            }
            else
            {
                using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var buf = new byte[PreviewChunkBytes];
                var read = fs.Read(buf, 0, buf.Length);
                rawText = Encoding.UTF8.GetString(buf, 0, read);
                truncatedNotice = true;
            }

            var clean = TerminalText.Clean(rawText);
            if (truncatedNotice)
                clean += $"\n\n─── [文件体积 {FormatBytes(info.Length)} 超过 4 MiB，仅载入前 2 MiB；按 O 用外部编辑器打开完整文件] ───";

            var lang = LanguageForPath(localPath);
            var lineCount = CountLines(clean);
            var badge = truncatedNotice
                ? $"{lineCount}+行 · {FormatBytes(info.Length)}"
                : $"{lineCount}行";
            var tab = new FuiInspectorTab(
                Id: "file",
                Label: "文件",
                Content: clean,
                Language: lang,
                DefaultWrap: ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".log", StringComparison.OrdinalIgnoreCase),
                FocusStartLine: startLine,
                FocusEndLine: endLine ?? startLine,
                ExternalFilePath: localPath,
                Badge: badge,
                ShowLineNumbers: true);

            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.File, lang.Length > 0 ? lang : "text", canonicalUri),
                FuiRichBlockKind.File,
                title,
                lang.Length > 0 ? lang : "text",
                clean,
                SupportsImageMode: false,
                SupportsTextMode: true,
                LocalFilePath: localPath,
                Inspector: new FuiInspectorDocument([tab], DefaultExternalTarget: canonicalUri,
                    TempFileExtension: ext.Length > 0 ? ext : ".txt", Subtitle: localPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var errTab = new FuiInspectorTab("io-error", "读取失败", $"无法读取文件：\n{localPath}\n\n原因：{ex.Message}",
                DefaultWrap: true, ShowLineNumbers: false);
            return new FuiRichBlock(
                FuiRichBlock.ComputeKey(FuiRichBlockKind.File, "error", localPath),
                FuiRichBlockKind.File,
                title,
                "text",
                localPath,
                SupportsImageMode: false,
                SupportsTextMode: true,
                LocalFilePath: localPath,
                Inspector: new FuiInspectorDocument([errTab], DefaultExternalTarget: canonicalUri, Subtitle: localPath));
        }
    }

    internal static FuiRichBlock BuildForTool(TuiLine line, int blockIndex, string? projectRoot)
    {
        var snapshot = line.Tool ?? ParseLegacyToolLine(line.Text);
        var kind = ToolCardRegistry.Classify(snapshot.Name);
        var argsRaw = TerminalText.Clean(snapshot.ArgumentsJson ?? "");
        var outputRaw = snapshot.Output is null ? "" : TerminalText.Clean(snapshot.Output);
        var card = ToolCallProjection.Project(snapshot, includeSections: false);
        var targetLabel = string.IsNullOrWhiteSpace(card.Target) ? snapshot.Name : card.Target!;
        var title = $"{card.Verb} · {TerminalText.Clip(TerminalText.SingleLine(targetLabel), 48)}";

        using var jsonDoc = TryParseJsonObject(argsRaw);
        JsonElement? root = jsonDoc?.RootElement.ValueKind == JsonValueKind.Object ? jsonDoc.RootElement : null;

        var resolvedFile = ResolveToolLocalFile(kind, root, projectRoot);
        var tabs = new List<FuiInspectorTab>(4);
        var tempExt = ".txt";

        switch (kind)
        {
            case ToolCardKind.Command:
            case ToolCardKind.BackgroundCommand:
            {
                var cmd = ParseCommandStreams(outputRaw);
                var cmdScript = root is { } r ? StringArg(r, "command", "cmd", "script") : null;
                var shellName = root is { } rs ? StringArg(rs, "shell") : null;
                var shellLang = LanguageForShell(shellName);
                tempExt = ".log";

                if (cmd.Structured)
                {
                    if (!string.IsNullOrEmpty(cmd.Stdout))
                    {
                        var outLang = LooksLikeDiff(cmd.Stdout) ? "diff" : LooksLikeJson(cmd.Stdout) ? "json" : "";
                        tabs.Add(new("stdout", "STDOUT", cmd.Stdout, outLang, DefaultWrap: outLang != "diff",
                            Badge: $"{CountLines(cmd.Stdout)}行"));
                    }
                    if (!string.IsNullOrEmpty(cmd.Stderr))
                    {
                        tabs.Add(new("stderr", "STDERR", cmd.Stderr, "", DefaultWrap: true,
                            Badge: $"{CountLines(cmd.Stderr)}行"));
                    }
                    if (tabs.Count == 0)
                    {
                        var emptyBody = $"ExitCode: {cmd.ExitLabel}\n" +
                            (string.IsNullOrWhiteSpace(cmd.Prefix) ? "(标准输出与标准错误均为空)" : cmd.Prefix);
                        tabs.Add(new("stdout", "输出", emptyBody, "", DefaultWrap: true));
                    }
                }
                else if (!string.IsNullOrEmpty(outputRaw))
                {
                    var outLang = LooksLikeDiff(outputRaw) ? "diff" : LooksLikeJson(outputRaw) ? "json" : "";
                    tabs.Add(new("output", "完整输出", outputRaw, outLang, DefaultWrap: outLang != "diff",
                        Badge: $"{CountLines(outputRaw)}行"));
                }

                var cmdMeta = BuildCommandParamSection(snapshot, root, cmdScript, cmd);
                if (!string.IsNullOrWhiteSpace(cmdMeta))
                {
                    tabs.Add(new("command", "命令与参数", cmdMeta, shellLang, DefaultWrap: true));
                }
                break;
            }
            case ToolCardKind.Edit:
            {
                tempExt = ".diff";
                var computedDiff = BuildFullEditDiff(root, out var added, out var removed, out var editFileCount);
                var outputIsDiff = LooksLikeDiff(outputRaw);
                if (outputIsDiff)
                {
                    var (oAdd, oRem) = CountDiffChanges(outputRaw);
                    var badge = oAdd + oRem > 0 ? $"+{oAdd}/-{oRem}" : $"{CountLines(outputRaw)}行";
                    tabs.Add(new("diff", "完整 Diff", outputRaw, "diff", DefaultWrap: false,
                        ExternalFilePath: resolvedFile, Badge: badge));
                    if (!string.IsNullOrWhiteSpace(computedDiff) && computedDiff.Length > outputRaw.Length * 1.15)
                    {
                        var cBadge = added + removed > 0 ? $"+{added}/-{removed}" : null;
                        tabs.Add(new("arg-diff", "参数 Diff", computedDiff, "diff", DefaultWrap: false,
                            ExternalFilePath: resolvedFile, Badge: cBadge));
                    }
                }
                else if (!string.IsNullOrWhiteSpace(computedDiff))
                {
                    var badge = added + removed > 0
                        ? (editFileCount > 1 ? $"{editFileCount}文件 +{added}/-{removed}" : $"+{added}/-{removed}")
                        : $"{CountLines(computedDiff)}行";
                    tabs.Add(new("diff", "完整 Diff", computedDiff, "diff", DefaultWrap: false,
                        ExternalFilePath: resolvedFile, Badge: badge));
                }

                if (!string.IsNullOrEmpty(outputRaw) && !outputIsDiff)
                    tabs.Add(new("result", "工具结果", outputRaw, "", DefaultWrap: true, Badge: $"{CountLines(outputRaw)}行"));
                if (!string.IsNullOrWhiteSpace(argsRaw))
                    tabs.Add(new("args", "原始参数", PrettyPrintJson(argsRaw), "json", DefaultWrap: false));
                break;
            }
            case ToolCardKind.Write:
            {
                var written = BuildFullWriteContent(root, out var writeLang, out var writeExt);
                tempExt = writeExt;
                if (!string.IsNullOrEmpty(written))
                {
                    tabs.Add(new("write", "写入内容", written, writeLang, DefaultWrap: false,
                        ExternalFilePath: resolvedFile, Badge: $"{CountLines(written)}行"));
                }
                if (!string.IsNullOrEmpty(outputRaw))
                    tabs.Add(new("result", "工具结果", outputRaw, "", DefaultWrap: true, Badge: $"{CountLines(outputRaw)}行"));
                if (!string.IsNullOrWhiteSpace(argsRaw))
                    tabs.Add(new("args", "原始参数", PrettyPrintJson(argsRaw), "json", DefaultWrap: false));
                break;
            }
            case ToolCardKind.Read:
            {
                var readLang = resolvedFile is not null ? LanguageForPath(resolvedFile) : "";
                tempExt = resolvedFile is not null && Path.GetExtension(resolvedFile) is { Length: > 0 } e ? e : ".txt";
                if (!string.IsNullOrEmpty(outputRaw))
                {
                    tabs.Add(new("content", "读取内容", outputRaw, readLang, DefaultWrap: false,
                        ExternalFilePath: resolvedFile, Badge: $"{CountLines(outputRaw)}行"));
                }
                if (!string.IsNullOrWhiteSpace(argsRaw))
                    tabs.Add(new("args", "参数", PrettyPrintJson(argsRaw), "json", DefaultWrap: false));
                break;
            }
            default:
            {
                var outLang = LooksLikeDiff(outputRaw) ? "diff" : LooksLikeJson(outputRaw) ? "json" : "";
                tempExt = outLang == "diff" ? ".diff" : outLang == "json" ? ".json" : ".txt";
                if (!string.IsNullOrEmpty(outputRaw))
                {
                    var outLabel = kind switch
                    {
                        ToolCardKind.Grep => "搜索结果",
                        ToolCardKind.Glob => "匹配文件",
                        ToolCardKind.List => "目录清单",
                        ToolCardKind.WebSearch => "搜索结果",
                        ToolCardKind.Fetch => "抓取内容",
                        _ => "完整输出"
                    };
                    tabs.Add(new("output", outLabel, outputRaw, outLang, DefaultWrap: outLang is not ("diff" or "json"),
                        ExternalFilePath: resolvedFile, Badge: $"{CountLines(outputRaw)}行"));
                }
                if (!string.IsNullOrWhiteSpace(argsRaw))
                    tabs.Add(new("args", "调用参数", PrettyPrintJson(argsRaw), "json", DefaultWrap: false));
                break;
            }
        }

        if (tabs.Count == 0)
        {
            var fallback = !string.IsNullOrWhiteSpace(snapshot.StatusText)
                ? snapshot.StatusText!
                : "(该工具调用暂无参数或输出内容)";
            tabs.Add(new("empty", "详情", fallback, "", DefaultWrap: true, ShowLineNumbers: false));
        }

        var externalTarget = resolvedFile is not null && File.Exists(resolvedFile)
            ? FuiFileLinks.BuildFileUri(resolvedFile)
            : null;
        var primarySource = tabs[0].Content;
        var doc = new FuiInspectorDocument(
            Tabs: tabs,
            DefaultExternalTarget: externalTarget,
            TempFileExtension: tempExt,
            Subtitle: card.Stats.Count > 0 ? string.Join(" · ", card.Stats) : null);

        return new FuiRichBlock(
            FuiRichBlock.ComputeKey(FuiRichBlockKind.Tool, snapshot.Name, $"{blockIndex}|{argsRaw.Length}|{outputRaw.Length}"),
            FuiRichBlockKind.Tool,
            title,
            tabs[0].Language,
            primarySource,
            SupportsImageMode: false,
            SupportsTextMode: true,
            LocalFilePath: resolvedFile,
            Inspector: doc);
    }

    // ─── Full LCS Unified Diff Engine ────────────────────────────────────────

    /// <summary>
    /// Computes a full, untruncated unified diff with 3-line context hunks between two text snapshots.
    /// Uses common prefix/suffix trimming + exact LCS DP on the changed core window.
    /// </summary>
    internal static string BuildUnifiedDiff(string oldText, string newText, string fileLabel,
        out int addedCount, out int removedCount, int contextLines = 3)
    {
        addedCount = 0;
        removedCount = 0;
        var a = SplitNormalizedLines(oldText);
        var b = SplitNormalizedLines(newText);

        var prefix = 0;
        var minLen = Math.Min(a.Length, b.Length);
        while (prefix < minLen && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < (a.Length - prefix) && suffix < (b.Length - prefix) &&
               string.Equals(a[a.Length - 1 - suffix], b[b.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var midALen = a.Length - prefix - suffix;
        var midBLen = b.Length - prefix - suffix;

        if (midALen == 0 && midBLen == 0)
            return $"--- a/{fileLabel}\n+++ b/{fileLabel}\n(无文本差异)";

        // Build op list: (' ' = equal, '-' = remove from a, '+' = insert from b)
        var ops = new List<(char Kind, int OldLine, int NewLine, string Text)>(a.Length + b.Length);
        for (var i = 0; i < prefix; i++)
            ops.Add((' ', i + 1, i + 1, a[i]));

        if (midALen == 0)
        {
            for (var j = 0; j < midBLen; j++)
            {
                ops.Add(('+', 0, prefix + j + 1, b[prefix + j]));
                addedCount++;
            }
        }
        else if (midBLen == 0)
        {
            for (var i = 0; i < midALen; i++)
            {
                ops.Add(('-', prefix + i + 1, 0, a[prefix + i]));
                removedCount++;
            }
        }
        else if ((long)midALen * midBLen <= MaxLcsMatrixCells)
        {
            var dp = new int[(midALen + 1) * (midBLen + 1)];
            var stride = midBLen + 1;
            for (var i = midALen - 1; i >= 0; i--)
            {
                var rowOff = i * stride;
                var nextOff = (i + 1) * stride;
                for (var j = midBLen - 1; j >= 0; j--)
                {
                    if (string.Equals(a[prefix + i], b[prefix + j], StringComparison.Ordinal))
                        dp[rowOff + j] = dp[nextOff + j + 1] + 1;
                    else
                        dp[rowOff + j] = Math.Max(dp[nextOff + j], dp[rowOff + j + 1]);
                }
            }

            int ai = 0, bi = 0;
            while (ai < midALen || bi < midBLen)
            {
                if (ai < midALen && bi < midBLen && string.Equals(a[prefix + ai], b[prefix + bi], StringComparison.Ordinal))
                {
                    ops.Add((' ', prefix + ai + 1, prefix + bi + 1, a[prefix + ai]));
                    ai++;
                    bi++;
                }
                else if (bi < midBLen && (ai == midALen || dp[ai * stride + bi + 1] >= dp[(ai + 1) * stride + bi]))
                {
                    ops.Add(('+', 0, prefix + bi + 1, b[prefix + bi]));
                    addedCount++;
                    bi++;
                }
                else
                {
                    ops.Add(('-', prefix + ai + 1, 0, a[prefix + ai]));
                    removedCount++;
                    ai++;
                }
            }
        }
        else
        {
            // Huge block fallback: clean delete-then-insert without blowing memory.
            for (var i = 0; i < midALen; i++)
            {
                ops.Add(('-', prefix + i + 1, 0, a[prefix + i]));
                removedCount++;
            }
            for (var j = 0; j < midBLen; j++)
            {
                ops.Add(('+', 0, prefix + j + 1, b[prefix + j]));
                addedCount++;
            }
        }

        for (var k = 0; k < suffix; k++)
        {
            var oa = a.Length - suffix + k;
            var ob = b.Length - suffix + k;
            ops.Add((' ', oa + 1, ob + 1, a[oa]));
        }

        // Format into unified diff hunks with context.
        var sb = new StringBuilder();
        sb.Append("--- a/").AppendLine(fileLabel);
        sb.Append("+++ b/").AppendLine(fileLabel);

        var idx = 0;
        while (idx < ops.Count)
        {
            while (idx < ops.Count && ops[idx].Kind == ' ') idx++;
            if (idx >= ops.Count) break;

            var hunkStart = Math.Max(0, idx - contextLines);
            var hunkEnd = idx;
            var trailingContext = 0;
            for (var probe = idx; probe < ops.Count; probe++)
            {
                if (ops[probe].Kind != ' ')
                {
                    hunkEnd = probe;
                    trailingContext = 0;
                }
                else
                {
                    trailingContext++;
                    if (trailingContext > contextLines * 2)
                        break;
                }
            }
            hunkEnd = Math.Min(ops.Count - 1, hunkEnd + contextLines);

            int oldStart = 0, oldCount = 0, newStart = 0, newCount = 0;
            for (var k = hunkStart; k <= hunkEnd; k++)
            {
                var op = ops[k];
                if (op.Kind is ' ' or '-')
                {
                    if (oldStart == 0) oldStart = op.OldLine;
                    oldCount++;
                }
                if (op.Kind is ' ' or '+')
                {
                    if (newStart == 0) newStart = op.NewLine;
                    newCount++;
                }
            }
            if (oldStart == 0) oldStart = 1;
            if (newStart == 0) newStart = 1;

            sb.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@").AppendLine();
            for (var k = hunkStart; k <= hunkEnd; k++)
            {
                var op = ops[k];
                sb.Append(op.Kind).AppendLine(op.Text);
            }

            idx = hunkEnd + 1;
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static string BuildFullEditDiff(JsonElement? root, out int totalAdded, out int totalRemoved, out int fileCount)
    {
        totalAdded = 0;
        totalRemoved = 0;
        fileCount = 0;
        if (root is not { ValueKind: JsonValueKind.Object } r) return "";

        var sb = new StringBuilder();
        var addedSum = 0;
        var removedSum = 0;

        void AppendEditPair(string label, string? oldText, string? newText)
        {
            if (oldText is null && newText is null) return;
            var diff = BuildUnifiedDiff(oldText ?? "", newText ?? "", label, out var add, out var rem);
            addedSum += add;
            removedSum += rem;
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.Append(diff);
        }

        // Case 1: raw unified patch string (apply_patch)
        if (StringArg(r, "patch", "diff", "unified_diff") is { Length: > 0 } rawPatch)
        {
            var (add, rem) = CountDiffChanges(rawPatch);
            totalAdded = add;
            totalRemoved = rem;
            fileCount = 1;
            return TerminalText.Clean(rawPatch);
        }

        // Case 2: multi-file batch edits: files: [{ path, edits: [...] | old_string/new_string }]
        if (r.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object) continue;
                fileCount++;
                var path = PathArg(file) ?? $"file#{fileCount}";
                if (file.TryGetProperty("edits", out var fileEdits) && fileEdits.ValueKind == JsonValueKind.Array)
                {
                    var editIdx = 0;
                    foreach (var edit in fileEdits.EnumerateArray())
                    {
                        editIdx++;
                        if (edit.ValueKind != JsonValueKind.Object) continue;
                        var label = fileEdits.GetArrayLength() > 1 ? $"{path} (#{editIdx})" : path;
                        AppendEditPair(label, ExtractOldText(edit), ExtractNewText(edit));
                    }
                }
                else
                {
                    AppendEditPair(path, ExtractOldText(file), ExtractNewText(file));
                }
            }
            totalAdded = addedSum;
            totalRemoved = removedSum;
            return sb.ToString();
        }

        var singlePath = PathArg(r) ?? "file";
        fileCount = 1;

        // Case 3: single file with edits: [...]
        if (r.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var edit in edits.EnumerateArray())
            {
                idx++;
                if (edit.ValueKind != JsonValueKind.Object) continue;
                var label = edits.GetArrayLength() > 1 ? $"{singlePath} (#{idx})" : singlePath;
                AppendEditPair(label, ExtractOldText(edit), ExtractNewText(edit));
            }
            totalAdded = addedSum;
            totalRemoved = removedSum;
            return sb.ToString();
        }

        // Case 4: single old_string/new_string
        AppendEditPair(singlePath, ExtractOldText(r), ExtractNewText(r));
        totalAdded = addedSum;
        totalRemoved = removedSum;
        return sb.ToString();
    }

    private static string? ExtractOldText(JsonElement obj) =>
        StringArg(obj, "old_string", "old_text", "oldString", "target", "Target", "old");

    private static string? ExtractNewText(JsonElement obj) =>
        StringArg(obj, "new_string", "new_text", "newString", "replacement", "Replacement", "new");

    private static string BuildFullWriteContent(JsonElement? root, out string language, out string tempExt)
    {
        language = "";
        tempExt = ".txt";
        if (root is not { ValueKind: JsonValueKind.Object } r) return "";

        if (r.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            var list = new List<(string Path, string Content)>();
            foreach (var f in files.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var path = PathArg(f) ?? "file";
                var content = StringArg(f, "content", "text", "Content") ?? "";
                list.Add((path, content));
            }
            if (list.Count == 1)
            {
                language = LanguageForPath(list[0].Path);
                tempExt = Path.GetExtension(list[0].Path) is { Length: > 0 } e ? e : ".txt";
                return TerminalText.Clean(list[0].Content);
            }
            if (list.Count > 1)
            {
                var sb = new StringBuilder();
                foreach (var (p, c) in list)
                {
                    if (sb.Length > 0) sb.AppendLine().AppendLine();
                    sb.Append("═══ ").Append(p).Append($" ({CountLines(c)} 行) ═══").AppendLine();
                    sb.Append(TerminalText.Clean(c));
                }
                return sb.ToString();
            }
        }

        var singlePath = PathArg(r);
        if (!string.IsNullOrEmpty(singlePath))
        {
            language = LanguageForPath(singlePath);
            tempExt = Path.GetExtension(singlePath) is { Length: > 0 } e ? e : ".txt";
        }
        return TerminalText.Clean(StringArg(r, "content", "text", "Content") ?? "");
    }

    private static string BuildCommandParamSection(ToolCallSnapshot snapshot, JsonElement? root,
        string? cmdScript, ParsedCommandStreams cmd)
    {
        var sb = new StringBuilder();
        if (root is { ValueKind: JsonValueKind.Object } r)
        {
            if (StringArg(r, "cwd", "working_directory", "workdir") is { Length: > 0 } cwd)
                sb.Append("# cwd: ").AppendLine(cwd);
            if (StringArg(r, "shell") is { Length: > 0 } sh)
                sb.Append("# shell: ").AppendLine(sh);
            if (StringArg(r, "mode") is { Length: > 0 } mode)
                sb.Append("# mode: ").AppendLine(mode);
            if (r.TryGetProperty("timeout_seconds", out var to) && to.ValueKind == JsonValueKind.Number)
                sb.Append("# timeout: ").Append(to.GetRawText()).AppendLine("s");
        }
        if (cmd.Structured && cmd.ExitLabel is not null)
            sb.Append("# exitCode: ").AppendLine(cmd.ExitLabel);
        if (snapshot.DurationMs is { } dur)
            sb.Append("# duration: ").Append(dur.ToString(CultureInfo.InvariantCulture)).AppendLine("ms");
        if (!string.IsNullOrWhiteSpace(cmd.Prefix))
            sb.Append("# note: ").AppendLine(cmd.Prefix);
        if (!string.IsNullOrWhiteSpace(cmdScript))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(cmdScript);
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.ArgumentsJson))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(PrettyPrintJson(snapshot.ArgumentsJson));
        }
        return sb.ToString().TrimEnd();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private readonly record struct ParsedCommandStreams(
        bool Structured,
        int? ExitCode,
        string? ExitLabel,
        string Stdout,
        string Stderr,
        string Prefix);

    private static ParsedCommandStreams ParseCommandStreams(string output)
    {
        if (string.IsNullOrEmpty(output)) return default;
        var marker = output.IndexOf("ExitCode:", StringComparison.Ordinal);
        if (marker < 0 || (marker > 0 && output[marker - 1] != '\n')) return default;
        var codeStart = marker + "ExitCode:".Length;
        var codeEnd = output.IndexOf('\n', codeStart);
        if (codeEnd < 0) return default;
        var codeText = output[codeStart..codeEnd].Trim();
        const string stdoutHeader = "\nSTDOUT:\n";
        if (!output.AsSpan(codeEnd).StartsWith(stdoutHeader, StringComparison.Ordinal)) return default;
        var stdoutStart = codeEnd + stdoutHeader.Length;
        var stderrHead = output.IndexOf("\nSTDERR:", stdoutStart, StringComparison.Ordinal);
        if (stderrHead < 0 && output.AsSpan(codeEnd + stdoutHeader.Length - 1).StartsWith("\nSTDERR:", StringComparison.Ordinal))
        {
            stdoutStart = codeEnd + stdoutHeader.Length - 1;
            stderrHead = stdoutStart;
        }
        if (stderrHead < 0) return default;
        var afterStderr = stderrHead + "\nSTDERR:".Length;
        string stderr;
        if (afterStderr == output.Length) stderr = "";
        else if (output[afterStderr] == '\n') stderr = output[(afterStderr + 1)..];
        else return default;
        var stdout = output[stdoutStart..stderrHead];
        var space = codeText.IndexOf(' ');
        var numSpan = space > 0 ? codeText.AsSpan(0, space) : codeText.AsSpan();
        int? exit = int.TryParse(numSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null;
        var label = space > 0 || exit is null ? codeText : exit.Value.ToString(CultureInfo.InvariantCulture);
        return new(true, exit, label.Length == 0 ? "未知" : label, stdout, stderr, output[..marker].Trim());
    }

    private static ToolCallSnapshot ParseLegacyToolLine(string text)
    {
        var clean = TerminalText.Clean(text ?? "");
        var nl = clean.IndexOf('\n');
        var first = (nl < 0 ? clean : clean[..nl]).Trim();
        var body = nl < 0 ? "" : clean[(nl + 1)..];
        if (first.Length == 0) return new("工具", "", Output: body);
        var sp = first.IndexOf(' ');
        var name = sp < 0 ? first : first[..sp];
        var rest = sp < 0 ? "" : first[(sp + 1)..].Trim();
        ToolCallStatus? status = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close > 1)
            {
                status = rest[1..close].Trim() switch
                {
                    "执行中" => ToolCallStatus.Running,
                    "完成" => ToolCallStatus.Completed,
                    "失败" => ToolCallStatus.Failed,
                    "已取消" => ToolCallStatus.Cancelled,
                    "待执行" => ToolCallStatus.Pending,
                    _ => null
                };
                rest = rest[(close + 1)..].Trim();
            }
        }
        return new(name, rest, status, Output: body, IsErrorOutput: status == ToolCallStatus.Failed);
    }

    private static string? ResolveToolLocalFile(ToolCardKind kind, JsonElement? root, string? projectRoot)
    {
        if (root is not { ValueKind: JsonValueKind.Object } r) return null;
        if (kind is not (ToolCardKind.Read or ToolCardKind.Edit or ToolCardKind.Write)) return null;
        var rawPath = PathArg(r);
        if (string.IsNullOrWhiteSpace(rawPath) && r.TryGetProperty("files", out var files) &&
            files.ValueKind == JsonValueKind.Array && files.GetArrayLength() == 1)
        {
            var item = files[0];
            rawPath = item.ValueKind == JsonValueKind.String ? item.GetString() : PathArg(item);
        }
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        if (FuiFileLinks.TryResolveExisting(rawPath, projectRoot, out var uri) &&
            FuiFileLinks.TryParseLocalFileUri(uri, out var full, out _, out _))
            return full;
        try
        {
            if (Path.IsPathRooted(rawPath)) return Path.GetFullPath(rawPath);
            if (!string.IsNullOrWhiteSpace(projectRoot))
                return Path.GetFullPath(Path.Combine(projectRoot, rawPath));
        }
        catch { }
        return null;
    }

    private static string BuildDirectoryListing(string dirPath, out string summary)
    {
        var dirs = new List<string>();
        var files = new List<(string Name, long Size)>();
        var truncated = false;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
            {
                if (dirs.Count + files.Count >= MaxDirectoryEntries) { truncated = true; break; }
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                    dirs.Add(name);
                else
                {
                    long len = 0;
                    try { len = new FileInfo(entry).Length; } catch { }
                    files.Add((name, len));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            summary = "读取失败";
            return $"无法列出目录：{dirPath}\n原因：{ex.Message}";
        }

        dirs.Sort(StringComparer.OrdinalIgnoreCase);
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        summary = $"{dirs.Count}目录/{files.Count}文件";
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(dirPath);
        sb.AppendLine();
        foreach (var d in dirs)
            sb.Append("[DIR]  ").Append(d).AppendLine("/");
        foreach (var (name, size) in files)
            sb.Append("[FILE] ").Append(name).Append("  (").Append(FormatBytes(size)).AppendLine(")");
        if (truncated)
            sb.AppendLine().Append($"… 仅列出前 {MaxDirectoryEntries} 项，按 O 在资源管理器中查看完整目录");
        return sb.ToString().TrimEnd();
    }

    private static bool IsLikelyBinaryFile(string path, long fileSize)
    {
        if (fileSize <= 0) return false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[(int)Math.Min(8192, fileSize)];
        var read = fs.Read(buf, 0, buf.Length);
        for (var i = 0; i < read; i++)
            if (buf[i] == 0) return true;
        return false;
    }

    private static string PrettyPrintJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
        }
        catch
        {
            return raw;
        }
    }

    private static JsonDocument? TryParseJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonDocument.Parse(raw); }
        catch { return null; }
    }

    private static string? PathArg(JsonElement obj) =>
        StringArg(obj, "path", "file_path", "filePath", "file", "Path", "target_file");

    private static string? StringArg(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        return null;
    }

    private static bool LooksLikeDiff(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("\n@@ ", StringComparison.Ordinal) ||
               text.StartsWith("@@ ", StringComparison.Ordinal) ||
               text.StartsWith("diff --git ", StringComparison.Ordinal) ||
               (text.Contains("--- ", StringComparison.Ordinal) && text.Contains("+++ ", StringComparison.Ordinal));
    }

    private static bool LooksLikeJson(string text)
    {
        var t = text.AsSpan().TrimStart();
        return t.Length >= 2 && ((t[0] == '{' && t[^1] == '}') || (t[0] == '[' && t[^1] == ']'));
    }

    private static (int Added, int Removed) CountDiffChanges(string diff)
    {
        int added = 0, removed = 0;
        foreach (var line in SplitNormalizedLines(diff))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
                continue;
            if (line.StartsWith('+')) added++;
            else if (line.StartsWith('-')) removed++;
        }
        return (added, removed);
    }

    internal static string LanguageForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" or ".csx" => "csharp",
            ".ts" or ".tsx" or ".mts" or ".cts" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".json" or ".jsonc" or ".slnf" => "json",
            ".py" or ".pyi" => "python",
            ".ps1" or ".psm1" or ".psd1" => "powershell",
            ".sh" or ".bash" or ".zsh" => "bash",
            ".rs" => "rust",
            ".go" => "go",
            ".sql" => "sql",
            ".diff" or ".patch" => "diff",
            _ => ""
        };
    }

    private static string LanguageForShell(string? shell)
    {
        if (string.IsNullOrWhiteSpace(shell)) return OperatingSystem.IsWindows() ? "powershell" : "bash";
        var s = shell.ToLowerInvariant();
        if (s.Contains("pwsh") || s.Contains("powershell")) return "powershell";
        return "bash";
    }

    private static string ExtensionForLanguage(string normLang) => normLang switch
    {
        "csharp" => ".cs",
        "typescript" => ".ts",
        "javascript" => ".js",
        "json" => ".json",
        "python" => ".py",
        "powershell" => ".ps1",
        "bash" => ".sh",
        "rust" => ".rs",
        "go" => ".go",
        "sql" => ".sql",
        "diff" => ".diff",
        "markdown" => ".md",
        _ => ".txt"
    };

    private static string MimeForImageExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" or ".apng" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" or ".dib" => "image/bmp",
        ".ico" => "image/x-icon",
        ".svg" or ".svgz" => "image/svg+xml",
        _ => "image/png"
    };

    private static string[] SplitNormalizedLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 1;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') count++;
        return count;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KiB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MiB"
    };
}
