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
    private sealed partial class MessageBlock
    {
        internal void RefreshRunningSpinner(int spinnerFrame)
        {
            if (_hidden || _kind != "tool" || _line?.Tool?.Status != ToolCallStatus.Running)
                return;
            var frame = spinnerFrame & 7;
            if (_spinnerFrame == frame || (uint)_toolHeadRowIndex >= (uint)_rows.Count)
                return;
            var tool = _collapsed
                ? GetOrProjectCompactCard(_line)
                : ToolCallProjection.Project(_line.Tool, includeSections: true);
            var safeCols = Math.Max(1, _columns - 1);
            _spinnerFrame = frame;
            _rows[_toolHeadRowIndex] = BuildToolHeadRow(tool, _collapsed, _detailed, safeCols, _toolGroup, frame);
        }

        private void BuildTool(TuiLine line, int columns, bool collapsed, bool detailed,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage, ToolGroupContext group,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null,
            int spinnerFrame = -1)
        {
            var tool = collapsed
                ? GetOrProjectCompactCard(line)
                : (line.Tool is { } snapshot
                    ? ToolCallProjection.Project(snapshot, includeSections: true)
                    : ToolCallProjection.ProjectLegacy(line.Text, includeSections: true));
            var safeCols = Math.Max(1, columns - 1);
            var borderInk = tool.IsError ? Ink.ToolError
                : tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending ? Ink.ToolRunning
                : Ink.ToolBorder;

            if (collapsed)
            {
                if (group.InRun && group.IsFirst && group.RunCount >= 2)
                    _rows.Add(BuildToolGroupHeaderRow(group, safeCols));
                _toolHeadRowIndex = _rows.Count;
                _rows.Add(BuildToolHeadRow(tool, collapsed: true, detailed: false, safeCols, group, spinnerFrame));
                return;
            }

            _toolHeadRowIndex = _rows.Count;
            _rows.Add(BuildToolHeadRow(tool, collapsed: false, detailed, safeCols, group, spinnerFrame));
            var innerWidth = Math.Max(1, safeCols - 3);
            var hasTruncatedSection = tool.Sections.Any(s => s.Truncated);
            var inspectLabel = tool.Kind == ToolCardKind.Edit
                ? "[审阅完整Diff]"
                : hasTruncatedSection ? "[审阅全文]" : "[审阅]";
            if (detailed)
            {
                AddToolSections(tool, safeCols, borderInk, cell, resolveImage, markdownOptions, mathOptions, projectRoot);
                AddToolAttachments(line.Images, innerWidth, cell, markdownOptions, mathOptions, projectRoot);
                if (safeCols >= 8)
                {
                    _toolFooterRowIndex = _rows.Count;
                    _rows.Add(BuildRailFooterRow("点击折叠", safeCols, borderInk, inspectLabel, out _toolInspectStart, out _toolInspectEnd));
                }
            }
            else
            {
                var omitted = AddCompactToolPreview(tool, safeCols, borderInk);
                AddToolAttachments(line.Images, innerWidth, cell, markdownOptions, mathOptions, projectRoot);
                if (safeCols >= 10)
                {
                    var footerText = omitted > 0
                        ? $"还有 {omitted} 段 · 再点查看详情"
                        : "再点查看详情";
                    _toolFooterRowIndex = _rows.Count;
                    _rows.Add(BuildRailFooterRow(footerText, safeCols, borderInk, inspectLabel, out _toolInspectStart, out _toolInspectEnd));
                }
            }
        }

        private static ScreenRow BuildToolGroupHeaderRow(ToolGroupContext group, int columns)
        {
            var spans = new List<StyledSpan>(8);
            var remaining = Math.Max(0, columns);
            void Push(string text, Ink ink, bool clip = false)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = clip ? TerminalText.Clip(text, remaining) : text;
                var w = TerminalText.Width(shown);
                if (w == 0 || w > remaining) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }
            var dotInk = group.RunHasRunning ? Ink.ToolRunning : group.RunHasError ? Ink.ToolError : Ink.Tool;
            Push("╭ ", Ink.ToolBorder);
            Push("● ", dotInk);
            Push("工具调用 ", Ink.ToolTitle, clip: true);
            Push($"({group.RunCount})", Ink.ToolWarn, clip: true);
            if (!string.IsNullOrWhiteSpace(group.RunSummary) && remaining >= 6)
            {
                Push("  ", Ink.Plain);
                var parts = group.RunSummary.Split(" · ");
                for (var i = 0; i < parts.Length && remaining > 0; i++)
                {
                    if (i > 0) Push(" · ", Ink.ToolBorder);
                    var part = parts[i];
                    var ink = part.EndsWith("失败", StringComparison.Ordinal) ? Ink.ToolError : Ink.ToolPath;
                    Push(part, ink, clip: true);
                }
            }
            var list = StyledSpanList.From(spans);
            return new(TerminalText.Clip(list.Text, columns), Ink.ToolBorder, Spans: list);
        }

        private static ScreenRow BuildRailFooterRow(string hint, int columns, Ink borderInk,
            string? inspectChip, out int chipStart, out int chipEnd)
        {
            chipStart = -1;
            chipEnd = -1;
            const string prefix = "╰── ";
            var prefixW = TerminalText.Width(prefix);
            var chipW = string.IsNullOrEmpty(inspectChip) ? 0 : TerminalText.Width(inspectChip);
            var canShowChip = chipW > 0 && columns >= prefixW + chipW + 6;
            var hintBudget = Math.Max(0, columns - prefixW - (canShowChip ? chipW + 2 : 0));
            var shown = TerminalText.Clip(hint, hintBudget);
            var spans = new List<StyledSpan>(4) { new(prefix, borderInk) };
            var col = prefixW;
            if (shown.Length > 0)
            {
                spans.Add(new(shown, Ink.ToolPath));
                col += TerminalText.Width(shown);
            }
            if (canShowChip)
            {
                spans.Add(new("  ", Ink.Plain));
                col += 2;
                chipStart = col;
                spans.Add(new(inspectChip!, Ink.Link));
                chipEnd = col + chipW;
            }
            var list = StyledSpanList.From(spans);
            return new(TerminalText.Clip(list.Text, columns), borderInk, Spans: list);
        }

        private static ScreenRow BuildToolHeadRow(ToolCardView tool, bool collapsed, bool detailed, int columns,
            ToolGroupContext group, int spinnerFrame = -1)
        {
            var inTree = collapsed && group.InRun;
            var spans = new List<StyledSpan>(14);
            var remaining = Math.Max(0, columns);

            void Push(string text, Ink ink)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = TerminalText.Clip(text, remaining);
                var w = TerminalText.Width(shown);
                if (w == 0) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }

            if (inTree)
            {
                Push(group.IsLast ? "╰ " : "├ ", Ink.ToolBorder);
            }
            else if (!collapsed)
            {
                var railInk = tool.IsError ? Ink.ToolError
                    : tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending ? Ink.ToolRunning
                    : Ink.ToolBorder;
                Push("╭── ", railInk);
            }

            var summary = BuildToolSummarySpans(tool, collapsed, detailed, remaining, group, inTree, spinnerFrame);
            spans.AddRange(summary);
            var spanList = StyledSpanList.From(spans);
            return new(TerminalText.Clip(spanList.Text, columns), tool.IsError ? Ink.Error : Ink.Tool,
                Spans: spanList);
        }

        private static List<StyledSpan> BuildToolSummarySpans(ToolCardView tool, bool collapsed, bool detailed,
            int budget, ToolGroupContext group, bool inTree, int spinnerFrame = -1)
        {
            var spans = new List<StyledSpan>(12);
            var remaining = Math.Max(0, budget);

            void Push(string text, Ink ink, bool clip = false)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = clip ? TerminalText.Clip(text, remaining) : text;
                var w = TerminalText.Width(shown);
                if (w == 0 || w > remaining) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }

            // Disclosure chevron on standalone or expanded cards; omitted inside grouped trees to avoid noise.
            if (!inTree)
            {
                var chevron = collapsed ? "▸ " : detailed ? "≡ " : "▾ ";
                Push(chevron, collapsed ? Ink.ToolBorder : Ink.Tool);
            }

            // Status glyph: keep a uniform 2-column status slot on both standalone and grouped collapsed
            // rows so single (`▸ ✓ 编辑`), grouped header (`╭ ● 工具调用`), grouped succeeded (`├ ✓ 编辑`),
            // and grouped running/pending/failed (`╰ ⠴ 命令` / `╰ · 命令` / `╰ ✕ 命令`) all align their text strictly at column 4.
            if (tool.IsError)
            {
                Push("✕ ", Ink.ToolError);
            }
            else if (tool.Status == ToolCallStatus.Running)
            {
                Push((spinnerFrame >= 0 ? Spinner(spinnerFrame) : Spinner()) + " ", Ink.ToolRunning);
            }
            else if (tool.Status == ToolCallStatus.Pending)
            {
                Push("· ", Ink.ToolRunning);
            }
            else if (tool.Status == ToolCallStatus.Cancelled)
            {
                Push("○ ", Ink.ToolPath);
            }
            else
            {
                Push("✓ ", Ink.ToolSuccess);
            }

            var verbInk = tool.IsError ? Ink.ToolError
                : tool.Status == ToolCallStatus.Cancelled ? Ink.ToolPath
                : Ink.ToolTitle;
            var verbWidth = 0;
            if (remaining > 0 && tool.Verb.Length > 0)
            {
                var verbShown = TerminalText.Clip(tool.Verb, remaining);
                var w = TerminalText.Width(verbShown);
                if (w > 0 && w <= remaining)
                {
                    spans.Add(new(verbShown, verbInk));
                    remaining -= w;
                    verbWidth = w;
                }
            }

            // 按需三列严格表格（告警独立列 + 主指标左对齐 + 耗时右对齐），同组动态算列宽并统一目标截断护栏，
            // 缺失列仅保留空白对齐，不画额外符号。
            const int colGap = 2;
            var rightCols = SplitCompactRightColumns(tool.Stats);
            var alertColW = group.InRun ? group.RunAlertWidth : Math.Min(TerminalLayout.ToolRunMaxAlignedAlertWidth, rightCols.AlertWidth);
            var metricColW = group.InRun ? group.RunMetricWidth : Math.Min(TerminalLayout.ToolRunMaxAlignedMetricWidth, rightCols.MetricWidth);
            var durColW = group.InRun
                ? group.RunDurationWidth
                : (rightCols.DurationWidth > 0 ? Math.Max(TerminalLayout.ToolRunMinDurationWidth, rightCols.DurationWidth) : 0);

            static int MeasureRightTable(int aW, int mW, int dW)
            {
                var w = 0;
                if (aW > 0) w += aW;
                if (mW > 0) w += (w > 0 ? colGap : 0) + mW;
                if (dW > 0) w += (w > 0 ? colGap : 0) + dW;
                return w;
            }

            var verbSlotWidth = budget >= 40 ? Math.Max(TerminalLayout.ToolRunMinVerbWidth, group.RunVerbWidth) : 0;
            var verbPad = verbSlotWidth > verbWidth ? verbSlotWidth - verbWidth : 0;
            var promptWidth = tool.Kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand ? 2 : 0;
            var minTargetRoom = 14 + promptWidth + verbPad + 2;
            var rightTableW = MeasureRightTable(alertColW, metricColW, durColW);
            var useAlignedTable = rightTableW > 0 && remaining >= rightTableW + colGap + minTargetRoom;
            if (!useAlignedTable && rightTableW > 0)
            {
                // 窄屏自动退回本行最小宽度，保证目标文本不被挤压为零。
                alertColW = rightCols.AlertWidth;
                metricColW = rightCols.MetricWidth;
                durColW = rightCols.DurationWidth;
                rightTableW = MeasureRightTable(alertColW, metricColW, durColW);
                useAlignedTable = rightTableW > 0 && remaining >= rightTableW + colGap + 10;
            }
            var targetReserve = useAlignedTable ? rightTableW + colGap : 0;

            if (tool.Target is { Length: > 0 } rawTarget && remaining >= 4)
            {
                var target = TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(rawTarget), group.ProjectPrefix);
                Push(new string(' ', remaining > 2 + verbPad + 4 ? 2 + verbPad : 2), Ink.Plain);
                if (tool.Kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand)
                {
                    var argsSection = tool.Sections.FirstOrDefault(s => s.Title == "参数");
                    var modeLine = argsSection?.Lines.FirstOrDefault(l => l.Text.StartsWith("模式  ", StringComparison.Ordinal))?.Text;
                    var isLocalShell = modeLine is { Length: > 4 } && modeLine[4] == '!';
                    var prompt = isLocalShell
                        ? (modeLine![4..].StartsWith("!!", StringComparison.Ordinal) ? "!!$ " : "!$ ")
                        : "$ ";
                    var promptInk = tool.IsError || isLocalShell ? Ink.ToolWarn : Ink.Tool;
                    Push(prompt, promptInk);
                }

                var targetBudget = targetReserve > 0 && remaining > targetReserve + 8
                    ? remaining - targetReserve
                    : remaining;

                var sep = target.LastIndexOfAny(['/', '\\']);
                if (sep > 0 && sep + 1 < target.Length && !target.Contains(' ') &&
                    tool.Kind is not (ToolCardKind.Command or ToolCardKind.BackgroundCommand or ToolCardKind.MemberReport))
                {
                    var dir = target[..(sep + 1)];
                    var name = target[(sep + 1)..];
                    if (inTree)
                    {
                        var clippedName = TerminalText.Clip(name, Math.Max(8, targetBudget));
                        var nameW = TerminalText.Width(clippedName);
                        Push(clippedName, Ink.ToolTarget, clip: true);
                        var dirRoom = Math.Min(remaining, targetBudget - nameW - 2);
                        if (dirRoom >= 6)
                        {
                            Push("  ", Ink.Plain);
                            Push(TerminalText.Clip(dir.TrimEnd('/', '\\'), dirRoom, tail: true), Ink.ToolPath, clip: true);
                        }
                    }
                    else
                    {
                        var nameW = TerminalText.Width(name);
                        var dirBudget = targetBudget - nameW;
                        if (dirBudget >= 4)
                        {
                            Push(TerminalText.Clip(dir, dirBudget, tail: true), Ink.ToolPath, clip: true);
                            Push(TerminalText.Clip(name, Math.Max(4, targetBudget - Math.Min(dirBudget, TerminalText.Width(dir)))), Ink.ToolTarget, clip: true);
                        }
                        else
                        {
                            Push(TerminalText.Clip(name, Math.Max(8, targetBudget)), Ink.ToolTarget, clip: true);
                        }
                    }
                }
                else
                {
                    Push(TerminalText.Clip(target, Math.Max(8, targetBudget)), Ink.ToolTarget, clip: true);
                }
            }

            if (rightCols.HasAny)
            {
                if (useAlignedTable && remaining >= rightTableW + colGap)
                {
                    var rightStart = budget - rightTableW;
                    var colAlert = alertColW > 0 ? rightStart : -1;
                    var colMetric = metricColW > 0
                        ? rightStart + (alertColW > 0 ? alertColW + colGap : 0)
                        : -1;
                    var colDur = durColW > 0 ? budget - durColW : -1;

                    void AdvanceTo(int targetCol)
                    {
                        var curCol = budget - remaining;
                        var gap = targetCol - curCol;
                        if (gap > 0) Push(new string(' ', gap), Ink.Plain);
                    }

                    void PaintStatCell(IReadOnlyList<CompactStatSegment> segs, int maxCellWidth)
                    {
                        var cellRem = Math.Min(maxCellWidth, remaining);
                        for (var i = 0; i < segs.Count && cellRem > 0; i++)
                        {
                            var seg = segs[i];
                            var clipped = TerminalText.Clip(seg.Text, cellRem);
                            var w = TerminalText.Width(clipped);
                            if (w <= 0 || w > remaining) break;
                            spans.Add(new(clipped, seg.Ink));
                            remaining -= w;
                            cellRem -= w;
                        }
                    }

                    if (rightCols.Alerts.Count > 0 && colAlert >= 0)
                    {
                        AdvanceTo(colAlert);
                        PaintStatCell(rightCols.Alerts, alertColW);
                    }
                    if (rightCols.Metrics.Count > 0 && colMetric >= 0)
                    {
                        AdvanceTo(colMetric);
                        PaintStatCell(rightCols.Metrics, metricColW);
                    }
                    if (rightCols.Duration is { Length: > 0 } dur && colDur >= 0)
                    {
                        var clippedDur = TerminalText.Clip(dur, durColW);
                        var clippedDurW = TerminalText.Width(clippedDur);
                        var durStart = budget - clippedDurW;
                        AdvanceTo(Math.Max(colDur, durStart));
                        Push(clippedDur, StatPartInk(clippedDur), clip: true);
                    }
                }
                else if (remaining >= 4)
                {
                    var fallbackParts = new List<string>(3);
                    if (rightCols.Alerts.Count > 0) fallbackParts.Add(string.Concat(rightCols.Alerts.Select(s => s.Text)));
                    if (rightCols.Metrics.Count > 0) fallbackParts.Add(string.Concat(rightCols.Metrics.Select(s => s.Text)));
                    if (rightCols.Duration is { Length: > 0 } dur) fallbackParts.Add(dur);
                    if (fallbackParts.Count > 0)
                        Push("  " + string.Join(" · ", fallbackParts), Ink.ToolPath, clip: true);
                }
            }

            return spans;
        }

        private readonly record struct CompactStatSegment(string Text, Ink Ink);

        private readonly record struct CompactRightColumns(
            IReadOnlyList<CompactStatSegment> Alerts,
            int AlertWidth,
            IReadOnlyList<CompactStatSegment> Metrics,
            int MetricWidth,
            string? Duration,
            int DurationWidth)
        {
            internal bool HasAny => Alerts.Count > 0 || Metrics.Count > 0 || DurationWidth > 0;
        }

        private static CompactRightColumns SplitCompactRightColumns(IReadOnlyList<string> stats)
        {
            if (stats.Count == 0)
                return new([], 0, [], 0, null, 0);

            var alerts = new List<CompactStatSegment>(2);
            var metrics = new List<CompactStatSegment>(3);
            string? duration = null;
            string? stderrCompact = null;
            var metricRaw = new List<string>(stats.Count);

            static void AppendSegment(List<CompactStatSegment> target, string text, Ink ink, string sep = " · ")
            {
                if (string.IsNullOrEmpty(text)) return;
                if (target.Count > 0) target.Add(new(sep, Ink.ToolBorder));
                target.Add(new(text, ink));
            }

            foreach (var raw in stats)
            {
                var item = raw.Trim();
                if (item.Length == 0) continue;

                if (item.StartsWith("耗时 ", StringComparison.Ordinal))
                {
                    duration = FormatCompactDuration(item[3..].Trim());
                    continue;
                }
                if (item == "退出码 0") continue;
                if (item.StartsWith("退出码 ", StringComparison.Ordinal))
                {
                    AppendSegment(alerts, "退出 " + item[4..].Trim(), Ink.ToolError);
                    continue;
                }
                if (item.StartsWith("退出 ", StringComparison.Ordinal))
                {
                    AppendSegment(alerts, item, Ink.ToolError);
                    continue;
                }
                if (item == "超时")
                {
                    AppendSegment(alerts, "超时", Ink.ToolError);
                    continue;
                }
                if (item == "含截断标记")
                {
                    AppendSegment(alerts, "截断", Ink.ToolWarn);
                    continue;
                }
                if (item == "提问")
                {
                    AppendSegment(alerts, "提问", Ink.ToolWarn);
                    continue;
                }
                if (item == "已取消")
                {
                    AppendSegment(alerts, "已取消", Ink.ToolPath);
                    continue;
                }
                if (item.StartsWith("stderr ", StringComparison.Ordinal))
                {
                    stderrCompact = "err " + item[7..].Trim();
                    continue;
                }
                metricRaw.Add(item);
            }

            // 归一化各类主指标为简洁统一格式（去冗余前缀、统一单位、合并组合项）。
            string? batchCountItem = null;
            string? linesItem = null;
            string? diffItem = null;
            string? opsItem = null;
            string? membersItem = null;
            string? listSummaryItem = null;
            var extraMetrics = new List<string>(2);

            foreach (var item in metricRaw)
            {
                if (item.StartsWith("stdout ", StringComparison.Ordinal))
                {
                    linesItem = item[7..].Trim();
                    continue;
                }
                if (item.StartsWith("内容 ", StringComparison.Ordinal))
                {
                    linesItem = item[3..].Trim();
                    continue;
                }
                if (item.StartsWith("输出 ", StringComparison.Ordinal))
                {
                    linesItem = item[3..].Trim();
                    continue;
                }
                if (item.StartsWith("计划 ", StringComparison.Ordinal))
                {
                    extraMetrics.Add(item[3..].Trim());
                    continue;
                }
                if (item.StartsWith("目录 ", StringComparison.Ordinal) && item.Contains(" · 文件 ", StringComparison.Ordinal))
                {
                    listSummaryItem = FormatCompactListCounts(item);
                    continue;
                }
                if (item.Contains(" 处 · ", StringComparison.Ordinal) && item.EndsWith(" 文件", StringComparison.Ordinal))
                {
                    extraMetrics.Add(item.Replace(" · ", "/", StringComparison.Ordinal));
                    continue;
                }
                if (item.EndsWith(" 个文件", StringComparison.Ordinal))
                {
                    extraMetrics.Add(item[..^3] + "文件");
                    continue;
                }
                if (item.StartsWith('+') && item.Contains(" / -", StringComparison.Ordinal))
                {
                    diffItem = item.Replace(" / ", "/", StringComparison.Ordinal);
                    continue;
                }
                if (item.EndsWith(" 文件", StringComparison.Ordinal) || item.EndsWith(" 目录", StringComparison.Ordinal))
                {
                    batchCountItem = item;
                    continue;
                }
                if (item.EndsWith(" 处", StringComparison.Ordinal))
                {
                    opsItem = item;
                    continue;
                }
                if (item.EndsWith(" 成员", StringComparison.Ordinal))
                {
                    membersItem = item;
                    continue;
                }
                if (item.EndsWith(" 行", StringComparison.Ordinal))
                {
                    linesItem = item;
                    continue;
                }
                extraMetrics.Add(item);
            }

            if (listSummaryItem is not null)
            {
                AppendSegment(metrics, listSummaryItem, Ink.ToolPath);
            }
            else if (diffItem is not null)
            {
                var prefix = opsItem ?? batchCountItem;
                var combined = prefix is not null ? $"{prefix} {diffItem}" : diffItem;
                AppendSegment(metrics, combined, Ink.ToolPath);
            }
            else if (membersItem is not null)
            {
                var combined = linesItem is { Length: > 0 } && linesItem != "1 行"
                    ? $"{membersItem}/{linesItem}"
                    : membersItem;
                AppendSegment(metrics, combined, Ink.ToolPath);
            }
            else if (batchCountItem is not null && linesItem is not null)
            {
                AppendSegment(metrics, $"{batchCountItem}/{linesItem}", Ink.ToolPath);
            }
            else
            {
                if (batchCountItem is not null) AppendSegment(metrics, batchCountItem, Ink.ToolPath);
                foreach (var ex in extraMetrics) AppendSegment(metrics, ex, Ink.ToolPath);
                if (linesItem is not null) AppendSegment(metrics, linesItem, Ink.ToolPath);
            }

            if (stderrCompact is not null)
            {
                if (alerts.Count == 0)
                    AppendSegment(alerts, stderrCompact, Ink.ToolWarn);
                else if (metrics.Count == 0)
                    AppendSegment(metrics, stderrCompact, Ink.ToolWarn);
                else
                    AppendSegment(metrics, stderrCompact.EndsWith(" 行", StringComparison.Ordinal) ? stderrCompact[..^2] : stderrCompact, Ink.ToolWarn);
            }

            var alertW = MeasureSegments(alerts);
            var metricW = MeasureSegments(metrics);
            var durW = duration is { Length: > 0 } ? TerminalText.Width(duration) : 0;
            return new(alerts, alertW, metrics, metricW, duration, durW);
        }

        private static string FormatCompactListCounts(string raw)
        {
            var sep = raw.IndexOf(" · 文件 ", StringComparison.Ordinal);
            if (sep < 3) return raw;
            var dirs = raw[3..sep].Trim();
            var files = raw[(sep + 6)..].Trim();
            if (dirs == "0" && files == "0") return "空目录";
            if (dirs == "0") return $"{files} 文件";
            if (files == "0") return $"{dirs} 目录";
            return $"{dirs} 目录/{files} 文件";
        }

        private static int MeasureSegments(IReadOnlyList<CompactStatSegment> segs)
        {
            var total = 0;
            for (var i = 0; i < segs.Count; i++)
                total += TerminalText.Width(segs[i].Text);
            return total;
        }

        private static Ink StatPartInk(string part)
        {
            if (part == "退出码 0")
                return Ink.ToolSuccess;
            if (part.StartsWith("退出码 ", StringComparison.Ordinal) ||
                part.StartsWith("退出 ", StringComparison.Ordinal) ||
                part == "超时")
                return Ink.ToolError;
            if (part.StartsWith("stderr ", StringComparison.Ordinal) ||
                part.StartsWith("err ", StringComparison.Ordinal) ||
                part == "截断" || part == "提问")
                return Ink.ToolWarn;
            if (IsSlowCompactDuration(part))
                return Ink.ToolWarn;
            return Ink.ToolPath;
        }

        private static bool IsSlowCompactDuration(string part)
        {
            if (part.Length < 2 || part[^1] != 's' || part.EndsWith("ms", StringComparison.Ordinal))
                return false;
            var mIdx = part.IndexOf('m');
            if (mIdx > 0 && int.TryParse(part[..mIdx], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var mins) && mins >= 1)
                return true;
            return double.TryParse(part[..^1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var secs) && secs >= 3.0;
        }

        private static string FormatCompactDuration(string raw)
        {
            var minIdx = raw.IndexOf(" min ", StringComparison.Ordinal);
            if (minIdx > 0)
            {
                var minPart = raw[..minIdx].Trim();
                var secPart = raw[(minIdx + 5)..].Replace(" s", "", StringComparison.Ordinal).Replace("s", "", StringComparison.Ordinal).Trim();
                if (int.TryParse(minPart, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var mins) &&
                    int.TryParse(secPart, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var secs))
                    return $"{mins.ToString(System.Globalization.CultureInfo.InvariantCulture)}m{secs:D2}s";
            }
            return raw.Replace(" ms", "ms", StringComparison.Ordinal).Replace(" s", "s", StringComparison.Ordinal);
        }

        private int AddCompactToolPreview(ToolCardView tool, int columns, Ink tone)
        {
            var emitted = 0;
            var shownSections = 0;
            const string rail = "│  ";
            var contentW = Math.Max(1, columns - TerminalText.Width(rail));
            foreach (var section in tool.Sections)
            {
                if (emitted >= 3) break;
                var first = section.Lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line.Text));
                if (first is null) continue;
                var firstClean = TerminalText.SingleLine(first.Text);
                if (tool.Kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand &&
                    section.Title == "命令" && section.Lines.Count == 1 &&
                    !string.IsNullOrWhiteSpace(tool.Target) &&
                    string.Equals(firstClean, TerminalText.SingleLine(tool.Target), StringComparison.Ordinal))
                {
                    shownSections++;
                    continue;
                }
                shownSections++;
                var remaining = Math.Max(0, section.Lines.Count - 1);
                var title = TerminalText.SingleLine(section.Title);
                var titleInk = SectionTitleInk(title, tool.IsError);
                var bodyInk = first.Ink is Ink.Plain or Ink.Tool ? Ink.ToolTarget : first.Ink;
                var tail = remaining == 0 ? "" : $"  +{remaining} 行";
                var spans = new List<StyledSpan>
                {
                    new(rail, tone),
                    new(title + "  ", titleInk),
                    new(firstClean, bodyInk)
                };
                if (tail.Length > 0) spans.Add(new(tail, Ink.ToolPath));
                var fitted = FitSpans(spans, columns);
                _rows.Add(new(fitted?.Text ?? TerminalText.Clip(rail + title + "  " + firstClean + tail, columns), Ink.Assistant, Spans: fitted));
                emitted++;
            }
            if (emitted == 0 && !string.IsNullOrWhiteSpace(tool.StatusText))
            {
                var text = TerminalText.Clip(TerminalText.SingleLine(tool.StatusText), contentW);
                _rows.Add(new(rail + text, Ink.ToolPath, Spans: StyledSpanList.From([new(rail, tone), new(text, Ink.ToolPath)])));
                emitted++;
            }
            return Math.Max(0, tool.Sections.Count - shownSections);
        }

        private static Ink SectionTitleInk(string title, bool isError) => title switch
        {
            "STDERR" or "警告" => Ink.ToolWarn,
            "错误" or "失败" => Ink.ToolError,
            "ExitCode" => isError ? Ink.ToolError : Ink.ToolPath,
            _ => Ink.ToolTitle
        };

        private void AddToolSections(ToolCardView tool, int columns, Ink tone,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            const int maxRows = 320;
            const string rail = "│  ";
            var width = Math.Max(1, columns - TerminalText.Width(rail));
            foreach (var section in tool.Sections)
            {
                if (_rows.Count >= maxRows)
                {
                    AddToolDisplayLimit(columns, tone);
                    return;
                }
                var title = TerminalText.Clip(section.Title, Math.Max(1, columns - 4));
                var titleInk = SectionTitleInk(section.Title, tool.IsError);
                _rows.Add(new("├── " + title, titleInk,
                    Spans: StyledSpanList.From([new("├── ", tone), new(title, titleInk)])));

                foreach (var row in ToolBodyRows(section, width, cell, resolveImage, markdownOptions, mathOptions, projectRoot))
                {
                    if (_rows.Count >= maxRows)
                    {
                        AddToolDisplayLimit(columns, tone);
                        return;
                    }
                    var bodyInk = row.Ink is Ink.Plain or Ink.Tool ? Ink.ToolTarget : row.Ink;
                    _rows.Add(ToolIndented(row with { Ink = bodyInk }, rail, tone));
                }
            }
        }

        private void AddToolAttachments(IReadOnlyList<TuiImage>? images, int width, ImageCells? cell,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            if (images is not { Count: > 0 }) return;
            _rich ??= new();
            _rich.Project("", width, cell, allowMarkdown: false, allowMath: false, resolveImage: null,
                images, Ink.ToolTarget, markdownOptions, mathOptions, projectRoot);
            const string rail = "│  ";
            foreach (var row in _rich.Rows)
            {
                var ink = row.Ink == Ink.Plain ? Ink.ToolTarget : row.Ink;
                _rows.Add(ToolIndented(row with { Ink = ink }, rail, Ink.ToolBorder));
            }
        }

        private void AddToolDisplayLimit(int columns, Ink tone)
        {
            var marker = new ScreenRow("… [显示内容已截断]", Ink.ToolWarn);
            _rows.Add(ToolIndented(marker, "│  ", tone));
        }
    }
}
