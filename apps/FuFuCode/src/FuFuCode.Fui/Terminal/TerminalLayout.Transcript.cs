using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private int UpdateTranscript(IReadOnlyList<TuiLine> lines, int columns, bool expandTools, bool detailedTools, bool showThinking,
        bool busy, string? approval, string project, ImageCells? cell, bool cards,
        Func<string, ResolvedImage?>? resolveImage, long imageGeneration = 0,
        IReadOnlyDictionary<int, string>? toolOverrides = null,
        MarkdownRenderOptions? markdownOptions = null,
        FormulaRenderOptions? mathOptions = null,
        IReadOnlyList<string>? additionalRoots = null,
        long transcriptGeneration = -1,
        IReadOnlySet<string>? richTextModeKeys = null,
        long richModeVersion = 0)
    {
        var mdOpts = markdownOptions ?? MarkdownRenderOptions.Default;
        var fmOpts = mathOptions ?? FormulaRenderOptions.Default;
        if (columns != _columns || cell != _cell || cards != _cards ||
            !string.Equals(project, _project, StringComparison.Ordinal) ||
            !MarkdownLines.SameRoots(_additionalRoots, additionalRoots) ||
            mdOpts != _markdownOptions || fmOpts != _mathOptions)
        {
            _blocks.Clear();
            _runningToolBlocks.Clear();
            _cachedTranscriptGeneration = -1;
            _cachedSpinnerFrame = -1;
            _columns = columns;
            _cell = cell;
            _cards = cards;
            _project = project;
            _additionalRoots = MarkdownLines.CopyRoots(additionalRoots);
            _markdownOptions = mdOpts;
            _mathOptions = fmOpts;
        }
        var approvalText = approval is null ? "" : TerminalText.Clean(approval).Trim();
        var hotTailCount = Math.Max(1, HotBlockCountOverrideForTesting ?? AdaptiveResourceProfile.FuiHotMessageBlockCount());
        var diagramGen = FuiDiagramHost.Default.Generation;
        var spinnerFrame = CurrentSpinnerFrame();
        if (transcriptGeneration >= 0 &&
            transcriptGeneration == _cachedTranscriptGeneration &&
            ReferenceEquals(lines, _cachedLinesRef) &&
            lines.Count == _cachedLineCount &&
            _blocks.Count == lines.Count &&
            expandTools == _cachedExpandTools &&
            detailedTools == _cachedDetailedTools &&
            showThinking == _cachedShowThinking &&
            busy == _cachedBusy &&
            imageGeneration == _cachedImageGeneration &&
            diagramGen == _cachedDiagramGeneration &&
            richModeVersion == _cachedRichModeVersion &&
            hotTailCount == _cachedHotBlockCount &&
            string.Equals(approvalText, _cachedApprovalText, StringComparison.Ordinal))
        {
            if (_runningToolBlocks.Count > 0 && spinnerFrame != _cachedSpinnerFrame)
            {
                for (var r = 0; r < _runningToolBlocks.Count; r++)
                {
                    var idx = _runningToolBlocks[r];
                    if ((uint)idx < (uint)_blocks.Count)
                        _blocks[idx].RefreshRunningSpinner(spinnerFrame);
                }
                _cachedSpinnerFrame = spinnerFrame;
            }
            return _cachedTranscriptTotal;
        }
        FuiDiagramHost.Default.BeginLayout();
        TranscriptFullPassCountForTesting++;
        _runningToolBlocks.Clear();
        if (_blocks.Count > lines.Count) _blocks.RemoveRange(lines.Count, _blocks.Count - lines.Count);
        while (_blocks.Count < lines.Count) _blocks.Add(new());
        var row = 0;
        string? previousVisibleKind = null;
        var assistantHeaderShownInTurn = false;
        var projectPrefix = string.IsNullOrWhiteSpace(project) ? "" : project.Trim().TrimEnd('/', '\\');
        // Intermediate ("中途") assistant replies followed by more turn activity (tool, visible thinking,
        // or another assistant reply before the next user message) keep the left vertical rail;
        // the final assistant reply of each turn renders full-width without a left rail.
        _assistantRails.Clear();
        if (_assistantRails.Capacity < lines.Count) _assistantRails.Capacity = lines.Count;
        for (var i = 0; i < lines.Count; i++) _assistantRails.Add(false);
        var seenTurnActivity = false;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var candidate = lines[i];
            if (candidate.Kind == "user")
            {
                seenTurnActivity = false;
                continue;
            }
            if (candidate.Kind == "assistant")
            {
                _assistantRails[i] = seenTurnActivity;
                var hasContent = (busy && i == lines.Count - 1) ||
                    !string.IsNullOrWhiteSpace(candidate.Text) ||
                    candidate.Images is { Count: > 0 };
                if (hasContent) seenTurnActivity = true;
            }
            else if (candidate.Kind == "tool" || (candidate.Kind == "thinking" && showThinking))
            {
                seenTurnActivity = true;
            }
        }
        bool IsSkippableBetweenTools(int index)
        {
            if (index < 0 || index >= lines.Count) return false;
            var candidate = lines[index];
            if (candidate.Kind == "thinking" && !showThinking) return true;
            if (approvalText.Length != 0 && candidate.Kind is "approval" or "info" &&
                string.Equals(TerminalText.Clean(candidate.Text).Trim(), approvalText, StringComparison.Ordinal))
                return true;
            return false;
        }
        bool IsCollapsedToolAt(int index)
        {
            if (index < 0 || index >= lines.Count) return false;
            var candidate = lines[index];
            if (candidate.Kind != "tool") return false;
            var exp = expandTools;
            if (toolOverrides is not null && toolOverrides.TryGetValue(index, out var ov))
                exp = ov != "collapsed";
            return !exp;
        }
        var coldCutoff = Math.Max(0, lines.Count - hotTailCount);
        var activeRunLastTool = -1;
        var activeRunVerbWidth = 0;
        var activeRunAlertWidth = 0;
        var activeRunMetricWidth = 0;
        var activeRunDurationWidth = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var block = _blocks[i];
            var line = lines[i];
            var suppressed = approvalText.Length != 0 && line.Kind is "approval" or "info" &&
                string.Equals(TerminalText.Clean(line.Text).Trim(), approvalText, StringComparison.Ordinal);
            var visible = !suppressed && (line.Kind != "thinking" || showThinking);
            var spaced = visible && previousVisibleKind is not null &&
                !(CompactKind(previousVisibleKind) && CompactKind(line.Kind));
            var live = busy && i == lines.Count - 1 && line.Kind == "assistant";
            var showRoleHeader = true;
            if (visible && line.Kind == "user")
            {
                assistantHeaderShownInTurn = false;
            }
            else if (visible && line.Kind == "assistant")
            {
                var hasBody = live || !string.IsNullOrWhiteSpace(line.Text) || line.Images is { Count: > 0 };
                showRoleHeader = hasBody && !assistantHeaderShownInTurn;
                if (hasBody) assistantHeaderShownInTurn = true;
            }
            var blockExpand = expandTools;
            var blockDetailed = detailedTools;
            if (line.Kind == "tool" && toolOverrides is not null && toolOverrides.TryGetValue(i, out var overrideState))
            {
                blockExpand = overrideState != "collapsed";
                blockDetailed = overrideState == "detailed";
            }

            var toolGroup = default(ToolGroupContext);
            if (line.Kind == "tool" && !blockExpand)
            {
                if (i <= activeRunLastTool)
                {
                    block.ClearToolRunSummaryCache();
                    toolGroup = new(InRun: true, IsFirst: false, IsLast: i == activeRunLastTool,
                        RunCount: 0, RunSummary: null, RunHasError: false,
                        RunHasRunning: false, ProjectPrefix: projectPrefix,
                        RunVerbWidth: activeRunVerbWidth,
                        RunAlertWidth: activeRunAlertWidth,
                        RunMetricWidth: activeRunMetricWidth,
                        RunDurationWidth: activeRunDurationWidth);
                }
                else
                {
                    _toolRunScratch.Clear();
                    var endIdx = i;
                    while (endIdx < lines.Count)
                    {
                        if (IsCollapsedToolAt(endIdx)) _toolRunScratch.Add(endIdx);
                        else if (!IsSkippableBetweenTools(endIdx)) break;
                        endIdx++;
                    }
                    if (_toolRunScratch.Count > 1)
                    {
                        activeRunLastTool = _toolRunScratch[^1];
                        var runSummary = block.GetOrComputeToolRunSummary(lines, _toolRunScratch, _blocks,
                            out var runHasError, out var runHasRunning, out activeRunVerbWidth,
                            out activeRunAlertWidth, out activeRunMetricWidth, out activeRunDurationWidth);
                        toolGroup = new(InRun: true, IsFirst: true, IsLast: false,
                            RunCount: _toolRunScratch.Count, RunSummary: runSummary, RunHasError: runHasError,
                            RunHasRunning: runHasRunning, ProjectPrefix: projectPrefix,
                            RunVerbWidth: activeRunVerbWidth,
                            RunAlertWidth: activeRunAlertWidth,
                            RunMetricWidth: activeRunMetricWidth,
                            RunDurationWidth: activeRunDurationWidth);
                    }
                    else
                    {
                        block.ClearToolRunSummaryCache();
                        activeRunVerbWidth = 0;
                        activeRunAlertWidth = 0;
                        activeRunMetricWidth = 0;
                        activeRunDurationWidth = 0;
                        toolGroup = new(InRun: false, IsFirst: false, IsLast: false,
                            RunCount: 1, RunSummary: null, RunHasError: false,
                            RunHasRunning: false, ProjectPrefix: projectPrefix);
                    }
                }
            }
            else if (line.Kind == "tool")
            {
                block.ClearToolRunSummaryCache();
                toolGroup = new(InRun: false, IsFirst: false, IsLast: false,
                    RunCount: 1, RunSummary: null, RunHasError: false,
                    RunHasRunning: false, ProjectPrefix: projectPrefix);
            }
            else
            {
                block.ClearToolRunSummaryCache();
            }

            var showAssistantRail = line.Kind == "assistant" && _assistantRails[i];
            if (line.Kind == "tool" && !suppressed && line.Tool?.Status == ToolCallStatus.Running)
                _runningToolBlocks.Add(i);
            block.Update(line, columns, blockExpand, blockDetailed, showThinking, cards, suppressed, spaced, live,
                cell, resolveImage, imageGeneration, toolGroup, showRoleHeader, mdOpts, fmOpts, project,
                showAssistantRail, _blockScratchRows, _additionalRoots, spinnerFrame, richTextModeKeys, richModeVersion);
            if (i < coldCutoff) block.TrimColdCaches();
            block.First = row;
            row += block.RowCount;
            if (visible) previousVisibleKind = line.Kind;
        }
        _blockScratchRows.Clear();
        if (_blockScratchRows.Capacity > 512) _blockScratchRows.TrimExcess();
        _cachedTranscriptGeneration = transcriptGeneration;
        _cachedLinesRef = lines;
        _cachedLineCount = lines.Count;
        _cachedExpandTools = expandTools;
        _cachedDetailedTools = detailedTools;
        _cachedShowThinking = showThinking;
        _cachedBusy = busy;
        _cachedApprovalText = approvalText;
        _cachedImageGeneration = imageGeneration;
        _cachedDiagramGeneration = diagramGen;
        _cachedRichModeVersion = richModeVersion;
        _cachedHotBlockCount = hotTailCount;
        _cachedSpinnerFrame = spinnerFrame;
        _cachedTranscriptTotal = row;
        return row;
    }

    internal const int ToolRunMinVerbWidth = 4; // 2 个中文字符宽
    internal const int ToolRunMaxAlignedVerbWidth = 12; // 覆盖常见英文工具名，超长自定义名不拖垮整组对齐
    internal const int ToolRunMaxAlignedAlertWidth = 16; // 容纳 退出 -532462766 / 退出 1 / 截断 / 提问 / err 99 行
    internal const int ToolRunMaxAlignedMetricWidth = 18; // 容纳 14 目录/25 文件 / 15 处/6 文件 / 2 文件/146 行
    internal const int ToolRunMinDurationWidth = 6; // 容纳 999ms / 59.9s / 1m12s / 59m59s

    internal static string SummarizeToolRun(IReadOnlyList<TuiLine> lines, IReadOnlyList<int> indices,
        out bool hasError, out bool hasRunning, TuiLine[]? snapshotMembers = null) =>
        SummarizeToolRun(lines, indices, out hasError, out hasRunning, out _, snapshotMembers);

    internal static string SummarizeToolRun(IReadOnlyList<TuiLine> lines, IReadOnlyList<int> indices,
        out bool hasError, out bool hasRunning, out int verbWidth, TuiLine[]? snapshotMembers = null)
    {
        hasError = false;
        hasRunning = false;
        verbWidth = ToolRunMinVerbWidth;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>(6);
        var failed = 0;
        for (var k = 0; k < indices.Count; k++)
        {
            var line = lines[indices[k]];
            if (snapshotMembers is not null) snapshotMembers[k] = line;
            var tool = line.Tool is { } snap
                ? ToolCallProjection.SummarizeForRun(snap)
                : ToolCallProjection.SummarizeLegacyForRun(line.Text);
            if (tool.IsError) { hasError = true; failed++; }
            if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending) hasRunning = true;
            var w = TerminalText.Width(tool.Verb);
            if (w > verbWidth && w <= ToolRunMaxAlignedVerbWidth) verbWidth = w;
            var label = tool.Kind switch
            {
                ToolCardKind.Read => "读取",
                ToolCardKind.Grep or ToolCardKind.Glob => "搜索",
                ToolCardKind.List => "目录",
                ToolCardKind.Command => "命令",
                ToolCardKind.Edit => "编辑",
                ToolCardKind.Write => "写入",
                ToolCardKind.Team => "团队",
                ToolCardKind.BackgroundCommand => "后台",
                ToolCardKind.Sound => "音效",
                ToolCardKind.WebSearch or ToolCardKind.Fetch => "网络",
                _ => tool.Verb
            };
            if (!counts.TryGetValue(label, out var n))
                order.Add(label);
            counts[label] = n + 1;
        }
        var parts = new List<string>(order.Count + 1);
        foreach (var key in order)
            parts.Add($"{counts[key]} {key}");
        if (failed > 0) parts.Add($"{failed} 失败");
        return string.Join(" · ", parts);
    }

    private readonly record struct ToolGroupContext(
        bool InRun,
        bool IsFirst,
        bool IsLast,
        int RunCount,
        string? RunSummary,
        bool RunHasError,
        bool RunHasRunning,
        string? ProjectPrefix,
        int RunVerbWidth = 0,
        int RunAlertWidth = 0,
        int RunMetricWidth = 0,
        int RunDurationWidth = 0);

    private static bool CompactKind(string kind) => kind is "thinking" or "tool";

    internal static string ShortenPathsInText(string text, string? projectPrefix)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrWhiteSpace(projectPrefix))
        {
            var proj = projectPrefix.Trim().TrimEnd('/', '\\');
            if (proj.Length > 0)
            {
                text = StripPrefixTokens(text, proj, "", comparison);
                var label = TerminalText.ProjectLabel(proj);
                if (label.Length > 0 && text.Length > label.Length + 1 &&
                    text.StartsWith(label, comparison) && text[label.Length] is '/' or '\\')
                {
                    text = text[(label.Length + 1)..];
                }
            }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\');
        if (home.Length > 0)
        {
            text = text.Replace(home + "\\", "~\\", comparison)
                       .Replace(home + "/", "~/", comparison);
            if (string.Equals(text, home, comparison)) text = "~";
        }
        return text;

        static string StripPrefixTokens(string value, string root, string replacement, StringComparison cmp)
        {
            value = value.Replace(root + "\\", replacement, cmp)
                         .Replace(root + "/", replacement, cmp);
            return value;
        }
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }

    private static string CardTop(string title, int columns)
    {
        if (columns <= 0) return "";
        if (columns == 1) return "╭";
        var shown = TerminalText.Clip(title, Math.Max(0, columns - 4));
        var line = "╭─ " + shown + " ";
        var fill = Math.Max(0, columns - TerminalText.Width(line) - 1);
        return TerminalText.Clip(line + new string('─', fill) + "╮", columns);
    }

    private static string CardBottom(int columns)
    {
        if (columns <= 0) return "";
        if (columns == 1) return "╰";
        return TerminalText.Clip("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", columns);
    }
}
