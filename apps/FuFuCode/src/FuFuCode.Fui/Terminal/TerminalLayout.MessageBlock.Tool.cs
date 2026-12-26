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
        private void BuildTool(TuiLine line, int columns, bool collapsed, bool detailed,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage, ToolGroupContext group,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            var tool = line.Tool is { } snapshot
                ? ToolCallProjection.Project(snapshot, includeSections: !collapsed)
                : ToolCallProjection.ProjectLegacy(line.Text, includeSections: !collapsed);
            var safeCols = Math.Max(1, columns - 1);
            var borderInk = tool.IsError ? Ink.ToolError
                : tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending ? Ink.ToolRunning
                : Ink.ToolBorder;

            if (collapsed)
            {
                if (group.InRun && group.IsFirst && group.RunCount >= 2)
                    _rows.Add(BuildToolGroupHeaderRow(group, safeCols));
                _rows.Add(BuildToolHeadRow(tool, collapsed: true, detailed: false, safeCols, group));
                return;
            }

            _rows.Add(BuildToolHeadRow(tool, collapsed: false, detailed, safeCols, group));
            var innerWidth = Math.Max(1, safeCols - 3);
            if (detailed)
            {
                AddToolSections(tool, safeCols, borderInk, cell, resolveImage, markdownOptions, mathOptions, projectRoot);
                AddToolAttachments(line.Images, innerWidth, cell, markdownOptions, mathOptions, projectRoot);
                if (safeCols >= 8)
                    _rows.Add(BuildRailFooterRow("点击折叠", safeCols, borderInk));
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
                    _rows.Add(BuildRailFooterRow(footerText, safeCols, borderInk));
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

        private static ScreenRow BuildRailFooterRow(string hint, int columns, Ink borderInk)
        {
            var shown = TerminalText.Clip(hint, Math.Max(0, columns - 4));
            var spans = new List<StyledSpan>(2) { new("╰── ", borderInk) };
            if (shown.Length > 0) spans.Add(new(shown, Ink.ToolPath));
            var list = StyledSpanList.From(spans);
            return new(TerminalText.Clip(list.Text, columns), borderInk, Spans: list);
        }

        private static ScreenRow BuildToolHeadRow(ToolCardView tool, bool collapsed, bool detailed, int columns,
            ToolGroupContext group)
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

            var summary = BuildToolSummarySpans(tool, collapsed, detailed, remaining, group, inTree);
            spans.AddRange(summary);
            var spanList = StyledSpanList.From(spans);
            return new(TerminalText.Clip(spanList.Text, columns), tool.IsError ? Ink.Error : Ink.Tool,
                Spans: spanList);
        }

        private static List<StyledSpan> BuildToolSummarySpans(ToolCardView tool, bool collapsed, bool detailed,
            int budget, ToolGroupContext group, bool inTree)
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
            // and grouped running/failed (`╰ ⠴ 命令` / `╰ ✕ 命令`) all align their text strictly at column 4.
            if (tool.IsError)
            {
                Push("✕ ", Ink.ToolError);
            }
            else if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending)
            {
                Push(Spinner() + " ", Ink.ToolRunning);
            }
            else if (tool.Status == ToolCallStatus.Cancelled)
            {
                Push("○ ", Ink.ToolPath);
            }
            else
            {
                Push("✓ ", Ink.ToolSuccess);
            }

            Push(tool.Verb, tool.IsError ? Ink.ToolError : Ink.ToolTitle, clip: true);

            if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending or ToolCallStatus.Failed or ToolCallStatus.Cancelled)
                Push(" " + tool.StatusLabel, tool.IsError ? Ink.ToolError
                    : tool.Status == ToolCallStatus.Cancelled ? Ink.ToolPath : Ink.ToolRunning);

            // 将右侧元信息拆为“指标区 + 固定宽度右对齐耗时列”，使连续工具行的 `·` 分隔线和耗时右边界垂直成线。
            const int fixedDurationColWidth = 6; // 容纳 999ms / 59.9s / 1m12s / 59m59s
            const int sepWidth = 3;              // " · "
            var (metricParts, durationText) = SplitCompactToolStats(tool.Stats);
            var metricsJoined = metricParts.Count > 0 ? string.Join(" · ", metricParts) : "";
            var metricsWidth = metricsJoined.Length > 0 ? TerminalText.Width(metricsJoined) : 0;
            var durationWidth = durationText is { Length: > 0 } ? TerminalText.Width(durationText) : 0;
            var reserveDurationCol = durationWidth > 0 || (group.InRun && group.RunHasDuration && metricsWidth > 0);
            var durationSlotWidth = reserveDurationCol ? Math.Max(fixedDurationColWidth, durationWidth) : 0;
            var rightBlockWidth = metricsWidth > 0 && reserveDurationCol
                ? metricsWidth + sepWidth + durationSlotWidth
                : metricsWidth > 0
                    ? metricsWidth
                    : durationSlotWidth;
            var metaReserveWidth = rightBlockWidth > 0 ? rightBlockWidth + 2 : 0;
            // 宽屏下统一预留右栏基准线，让相邻被截断的长命令（…）落在同一垂直列，不再参差不齐。
            var uniformRailReserve = metaReserveWidth > 0 && budget >= 76
                ? Math.Min(Math.Max(metaReserveWidth, 28), Math.Max(metaReserveWidth, budget * 2 / 5))
                : metaReserveWidth;

            if (tool.Target is { Length: > 0 } rawTarget && remaining >= 4)
            {
                var target = TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(rawTarget), group.ProjectPrefix);
                Push("  ", Ink.Plain);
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

                var effectiveReserve = uniformRailReserve > 0 && remaining > uniformRailReserve + 16
                    ? uniformRailReserve
                    : metaReserveWidth;

                var sep = target.LastIndexOfAny(['/', '\\']);
                if (sep > 0 && sep + 1 < target.Length && !target.Contains(' ') &&
                    tool.Kind is not (ToolCardKind.Command or ToolCardKind.BackgroundCommand or ToolCardKind.MemberReport))
                {
                    var dir = target[..(sep + 1)];
                    var name = target[(sep + 1)..];
                    var nameW = TerminalText.Width(name);
                    var targetBudget = effectiveReserve > 0 && remaining > effectiveReserve + 14 ? remaining - effectiveReserve : remaining;
                    if (inTree)
                    {
                        Push(name, Ink.ToolTarget, clip: true);
                        var dirRoom = Math.Min(remaining, targetBudget - nameW - 2);
                        if (dirRoom >= 6)
                        {
                            Push("  ", Ink.Plain);
                            Push(TerminalText.Clip(dir.TrimEnd('/', '\\'), dirRoom, tail: true), Ink.ToolPath, clip: true);
                        }
                    }
                    else
                    {
                        var dirBudget = targetBudget - nameW;
                        if (dirBudget >= 4)
                        {
                            Push(TerminalText.Clip(dir, dirBudget, tail: true), Ink.ToolPath, clip: true);
                            Push(name, Ink.ToolTarget, clip: true);
                        }
                        else
                        {
                            Push(name, Ink.ToolTarget, clip: true);
                        }
                    }
                }
                else
                {
                    var targetBudget = effectiveReserve > 0 && remaining > effectiveReserve + 12
                        ? remaining - effectiveReserve
                        : remaining;
                    Push(TerminalText.Clip(target, Math.Max(8, targetBudget)), Ink.ToolTarget, clip: true);
                }
            }

            if (rightBlockWidth > 0 && remaining >= rightBlockWidth + 2)
            {
                var gap = Math.Max(2, remaining - rightBlockWidth);
                Push(new string(' ', gap), Ink.Plain);
                if (metricsWidth > 0)
                {
                    for (var i = 0; i < metricParts.Count && remaining > 0; i++)
                    {
                        if (i > 0) Push(" · ", Ink.ToolBorder);
                        var part = metricParts[i];
                        Push(part, StatPartInk(part), clip: true);
                    }
                    if (durationText is { Length: > 0 })
                    {
                        Push(" · ", Ink.ToolBorder);
                        var pad = Math.Max(0, durationSlotWidth - durationWidth);
                        if (pad > 0) Push(new string(' ', pad), Ink.Plain);
                        Push(durationText, StatPartInk(durationText), clip: true);
                    }
                    else if (reserveDurationCol)
                    {
                        Push(new string(' ', sepWidth + durationSlotWidth), Ink.Plain);
                    }
                }
                else if (durationText is { Length: > 0 })
                {
                    var pad = Math.Max(0, durationSlotWidth - durationWidth);
                    if (pad > 0) Push(new string(' ', pad), Ink.Plain);
                    Push(durationText, StatPartInk(durationText), clip: true);
                }
            }
            else if (rightBlockWidth > 0 && remaining >= 4)
            {
                var fallback = metricsWidth > 0 && durationText is { Length: > 0 }
                    ? $"{metricsJoined} · {durationText}"
                    : metricsWidth > 0 ? metricsJoined : durationText ?? "";
                if (fallback.Length > 0)
                    Push("  " + fallback, Ink.ToolPath, clip: true);
            }

            return spans;
        }

        private static Ink StatPartInk(string part)
        {
            if (part == "退出码 0")
                return Ink.ToolSuccess;
            if (part.StartsWith("退出码 ", StringComparison.Ordinal) ||
                part.StartsWith("退出 ", StringComparison.Ordinal) ||
                part == "超时")
                return Ink.ToolError;
            if (part.StartsWith("stderr ", StringComparison.Ordinal))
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

        private static (List<string> Metrics, string? Duration) SplitCompactToolStats(IReadOnlyList<string> stats)
        {
            var metrics = new List<string>(stats.Count);
            string? duration = null;
            foreach (var raw in stats)
            {
                var item = raw.Trim();
                if (item.Length == 0) continue;
                if (item.StartsWith("耗时 ", StringComparison.Ordinal))
                {
                    duration = FormatCompactDuration(item[3..].Trim());
                    continue;
                }
                if (item.StartsWith("内容 ", StringComparison.Ordinal)) item = item[3..];
                item = item.Replace(" · 文件 0", "", StringComparison.Ordinal)
                    .Replace("目录 0 · ", "", StringComparison.Ordinal);
                if (item.Length > 0)
                {
                    foreach (var sub in item.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        metrics.Add(sub);
                }
            }
            return (metrics, duration);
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
