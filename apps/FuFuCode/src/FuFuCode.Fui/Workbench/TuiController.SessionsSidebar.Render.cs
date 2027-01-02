using FuFuCode.Extensions.Sdk;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions, IReadOnlyList<MouseZone[]?> Zones)
        BuildSessionsSidebarLines(int innerWidth)
    {
        innerWidth = Math.Max(8, innerWidth);
        var snap = ReadSidebarSessionsSnapshot();
        _lastSessionsSidebarSnapshot = snap;

        var lines = new List<ScreenRow>(snap.Sessions.Count + 10);
        var actions = new List<string?>(snap.Sessions.Count + 10);
        var zones = new List<MouseZone[]?>(snap.Sessions.Count + 10);

        void AddRow(ScreenRow row, string? action = null, MouseZone[]? rowZones = null)
        {
            lines.Add(row);
            actions.Add(action);
            zones.Add(rowZones);
        }

        var projectPath = !string.IsNullOrWhiteSpace(snap.ProjectPath) ? snap.ProjectPath : _active.Project;
        var projectLabel = TerminalText.ProjectLabel(projectPath ?? "");
        if (string.IsNullOrWhiteSpace(projectLabel)) projectLabel = "-";
        var countText = $" ({snap.Sessions.Count})";
        var headerPrefix = "当前项目 · ";
        var projBudget = Math.Max(1, innerWidth - TerminalText.Width(headerPrefix) - TerminalText.Width(countText));
        AddRow(new(headerPrefix + TerminalText.Clip(TerminalText.SingleLine(projectLabel), projBudget) + countText, Ink.Header));

        var hasFilter = !string.IsNullOrWhiteSpace(_sidebarSessionsFilter);
        var toolbar = new (string Label, string Action, Ink Ink)[]
        {
            ("+新建", SessionsActionPrefix + "new", Ink.Header),
            ("导入", SessionsActionPrefix + "import", Ink.Info),
            (hasFilter ? "筛选*" : "筛选", SessionsActionPrefix + "filter", hasFilter ? Ink.ToolWarn : Ink.Info),
            ("↻", SessionsActionPrefix + "refresh", Ink.Quiet)
        };
        AppendSessionChipRows(lines, actions, zones, toolbar, innerWidth, leftBorder: null, rightBorder: null, fallbackAction: null);

        if (hasFilter)
        {
            const string filterPrefix = "筛选：";
            const string clearToken = "[×清除]";
            var prefixW = TerminalText.Width(filterPrefix);
            var clearW = TerminalText.Width(clearToken);
            var queryBudget = Math.Max(1, innerWidth - prefixW - clearW - 1);
            var clippedQuery = TerminalText.Clip(TerminalText.SingleLine(_sidebarSessionsFilter.Trim()), queryBudget);
            var leftText = filterPrefix + clippedQuery;
            var leftW = TerminalText.Width(leftText);
            var filterSpans = StyledSpanList.From([
                new(leftText, Ink.ToolWarn),
                new(" ", Ink.Plain),
                new(clearToken, Ink.Quiet)
            ]);
            AddRow(
                new(filterSpans.Text, Ink.ToolWarn, Spans: filterSpans),
                null,
                [
                    new MouseZone(0, leftW, SessionsActionPrefix + "filter"),
                    new MouseZone(leftW + 1, Math.Min(innerWidth, leftW + 1 + clearW), SessionsActionPrefix + "clear-filter")
                ]);
        }

        if (!string.IsNullOrWhiteSpace(_sessionsSidebarError))
            AddRow(new("⚠ " + TerminalText.SingleLine(_sessionsSidebarError), Ink.Error), SessionsActionPrefix + "clear-error");

        AddRow(new(""));

        _sessionsSidebarHeaderRows = lines.Count;
        _renderedSidebarSessionOrder.Clear();

        var filtered = new List<SessionListEntry>(snap.Sessions.Count);
        foreach (var entry in snap.Sessions)
        {
            if (MatchesSidebarSessionFilter(entry))
                filtered.Add(entry);
        }

        if (snap.Sessions.Count == 0)
        {
            AddRow(new("当前项目暂无可恢复会话。", Ink.Quiet));
            AddRow(new("发送首条消息或点击 [+新建]。", Ink.Quiet));
            return (lines, actions, zones);
        }

        if (filtered.Count == 0)
        {
            AddRow(new("没有匹配当前筛选的会话。", Ink.Quiet));
            AppendSessionChipRows(lines, actions, zones,
                [("×清除筛选", SessionsActionPrefix + "clear-filter", Ink.Info)],
                innerWidth, leftBorder: null, rightBorder: null, fallbackAction: null);
            return (lines, actions, zones);
        }

        for (var i = 0; i < filtered.Count; i++)
        {
            var entry = filtered[i];
            _renderedSidebarSessionOrder.Add(entry.Id);
            var isCurrent = IsSidebarSessionCurrent(entry);
            var isRunning = IsSidebarSessionRunning(entry, isCurrent);
            var isSelected = string.Equals(entry.Id, _selectedSidebarSessionId, StringComparison.Ordinal);
            if (isSelected)
                AppendExpandedSessionCard(lines, actions, zones, entry, isCurrent, isRunning, innerWidth);
            else
                AppendCollapsedSessionRow(lines, actions, zones, entry, isCurrent, isRunning, innerWidth);
        }

        AddRow(new(""));
        AddRow(new(TerminalText.Clip("点击会话展开操作 · r 刷新", innerWidth), Ink.Quiet));
        return (lines, actions, zones);
    }

    private void AppendCollapsedSessionRow(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        SessionListEntry entry,
        bool isCurrent,
        bool isRunning,
        int innerWidth)
    {
        var mark = isRunning ? "◉ " : (isCurrent ? "● " : "○ ");
        var markInk = isRunning ? Ink.ToolWarn : (isCurrent ? Ink.Assistant : Ink.Quiet);
        var forkPrefix = string.IsNullOrWhiteSpace(entry.ParentSessionId) ? "" : "⑂";
        var sourceTag = FuiImportWorkbench.FormatSourceBadge(entry.SourceAgent) is { Length: > 0 } badge ? $"[{badge}] " : "";
        var age = FormatSessionRelativeTime(entry.LastOpened);
        var markW = TerminalText.Width(mark);
        var forkW = TerminalText.Width(forkPrefix);
        var sourceW = TerminalText.Width(sourceTag);
        var ageW = TerminalText.Width(age);
        var showSource = sourceW > 0 && innerWidth >= markW + forkW + sourceW + 6;
        if (!showSource) { sourceTag = ""; sourceW = 0; }
        var showAge = innerWidth >= markW + forkW + sourceW + 6 + ageW + 1;
        var titleBudget = Math.Max(1, innerWidth - markW - forkW - sourceW - (showAge ? ageW + 1 : 0));
        var title = TerminalText.Clip(SessionDisplayTitle(entry), titleBudget);
        var titleW = TerminalText.Width(title);

        var spans = new List<StyledSpan>(6)
        {
            new(mark, markInk)
        };
        if (forkW > 0) spans.Add(new(forkPrefix, Ink.Quiet));
        if (sourceW > 0) spans.Add(new(sourceTag, Ink.Info));
        spans.Add(new(title, isCurrent ? Ink.Header : Ink.Plain));
        if (showAge)
        {
            var pad = Math.Max(1, innerWidth - markW - forkW - sourceW - titleW - ageW);
            spans.Add(new(new string(' ', pad), Ink.Plain));
            spans.Add(new(age, Ink.Quiet));
        }

        var spanList = StyledSpanList.From(spans);
        lines.Add(new(spanList.Text, isCurrent ? Ink.Header : Ink.Plain, Spans: spanList));
        actions.Add(SessionsActionPrefix + "select:" + entry.Id);
        zones.Add(null);
    }

    private void AppendExpandedSessionCard(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        SessionListEntry entry,
        bool isCurrent,
        bool isRunning,
        int innerWidth)
    {
        var cardW = Math.Max(8, innerWidth);
        var rule = new string('─', Math.Max(0, cardW - 2));
        var contentBudget = Math.Max(4, cardW - 4);
        var openAction = SessionsActionPrefix + "open:" + entry.Id;
        var keepAction = SessionsActionPrefix + "keep";

        // Top border (click collapses card)
        lines.Add(new($"╭{rule}╮", Ink.BorderActive));
        actions.Add(SessionsActionPrefix + "deselect");
        zones.Add(null);

        // Title row (click switches/opens; collapses when already current)
        var mark = isRunning ? "◉ " : (isCurrent ? "● " : "▸ ");
        var markInk = isRunning ? Ink.ToolWarn : (isCurrent ? Ink.Assistant : Ink.Header);
        var forkPrefix = string.IsNullOrWhiteSpace(entry.ParentSessionId) ? "" : "⑂";
        var age = FormatSessionRelativeTime(entry.LastOpened);
        var markW = TerminalText.Width(mark);
        var forkW = TerminalText.Width(forkPrefix);
        var ageW = TerminalText.Width(age);
        var showAge = contentBudget >= markW + forkW + 5 + ageW + 1;
        var titleBudget = Math.Max(1, contentBudget - markW - forkW - (showAge ? ageW + 1 : 0));
        var title = TerminalText.Clip(SessionDisplayTitle(entry), titleBudget);
        var titleW = TerminalText.Width(title);

        var titleSpans = new List<StyledSpan>(7)
        {
            new("│ ", Ink.BorderActive),
            new(mark, markInk)
        };
        if (forkW > 0) titleSpans.Add(new(forkPrefix, Ink.Info));
        titleSpans.Add(new(title, Ink.Header));
        var used = markW + forkW + titleW;
        if (showAge)
        {
            var gap = Math.Max(1, contentBudget - used - ageW);
            titleSpans.Add(new(new string(' ', gap), Ink.Plain));
            titleSpans.Add(new(age, Ink.Quiet));
            used += gap + ageW;
        }
        else if (used < contentBudget)
        {
            titleSpans.Add(new(new string(' ', contentBudget - used), Ink.Plain));
        }
        titleSpans.Add(new(" │", Ink.BorderActive));
        var titleSpanList = StyledSpanList.From(titleSpans);
        lines.Add(new(titleSpanList.Text, Ink.Header, Spans: titleSpanList));
        actions.Add(openAction);
        zones.Add(null);

        // Metadata row: #shortId · source · message count · status badge
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var metaParts = new List<string>(4);
        if (shortId.Length > 0) metaParts.Add("#" + shortId);
        if (FuiImportWorkbench.FormatSourceBadge(entry.SourceAgent) is { Length: > 0 } metaBadge)
            metaParts.Add("导入:" + metaBadge);
        if (entry.MessageCount > 0) metaParts.Add($"{entry.MessageCount}条");
        if (isRunning) metaParts.Add("运行中");
        else if (isCurrent) metaParts.Add("当前");
        else if (FindTabIndexBySessionId(entry.Id) >= 0) metaParts.Add("已开标签");
        if (metaParts.Count > 0)
            AppendCardTextRow(lines, actions, zones, string.Join(" · ", metaParts), Ink.Quiet, contentBudget, openAction);

        // Optional 1-line preview
        if (!string.IsNullOrWhiteSpace(entry.Preview))
        {
            var previewClean = TerminalText.SingleLine(entry.Preview).Trim();
            if (previewClean.Length > 0 && !string.Equals(previewClean, SessionDisplayTitle(entry), StringComparison.Ordinal))
                AppendCardTextRow(lines, actions, zones, previewClean, Ink.Quiet, contentBudget, openAction);
        }

        // Action chips inside card (wrapped cleanly across compact rows)
        var cardChips = new List<(string Label, string Action, Ink Ink)>(9);
        if (isCurrent)
        {
            cardChips.Add(("↗新标签", SessionsActionPrefix + "open-wt:" + entry.Id, Ink.Header));
            cardChips.Add(("⊞克隆标签", SessionsActionPrefix + "open-tab:" + entry.Id, Ink.Info));
            cardChips.Add(("✎改名", SessionsActionPrefix + "rename:" + entry.Id, Ink.Plain));
            cardChips.Add(("⑂分叉", SessionsActionPrefix + "fork:" + entry.Id, Ink.Plain));
            cardChips.Add(("⇩导出", SessionsActionPrefix + "export:" + entry.Id, Ink.Plain));
            if (_active is IFuiSessionTitleSession)
                cardChips.Add(("✦AI改名", SessionsActionPrefix + "rename-ai:" + entry.Id, Ink.Info));
            cardChips.Add(("⎘命令", SessionsActionPrefix + "copy-cmd:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘ID", SessionsActionPrefix + "copy-id:" + entry.Id, Ink.Quiet));
        }
        else
        {
            cardChips.Add(("↗新标签", SessionsActionPrefix + "open-wt:" + entry.Id, Ink.Header));
            cardChips.Add(("⊞内标签", SessionsActionPrefix + "open-tab:" + entry.Id, Ink.Info));
            cardChips.Add(("⇄切换", SessionsActionPrefix + "switch:" + entry.Id, Ink.Info));
            cardChips.Add(("✎改名", SessionsActionPrefix + "rename:" + entry.Id, Ink.Plain));
            cardChips.Add(("⑂分叉", SessionsActionPrefix + "fork:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘命令", SessionsActionPrefix + "copy-cmd:" + entry.Id, Ink.Plain));
            cardChips.Add(("⎘ID", SessionsActionPrefix + "copy-id:" + entry.Id, Ink.Quiet));
            cardChips.Add(("×删除", SessionsActionPrefix + "delete:" + entry.Id, Ink.Error));
        }

        AppendSessionChipRows(lines, actions, zones, cardChips, cardW, leftBorder: "│ ", rightBorder: " │", fallbackAction: keepAction);

        // Bottom border (click collapses card)
        lines.Add(new($"╰{rule}╯", Ink.BorderActive));
        actions.Add(SessionsActionPrefix + "deselect");
        zones.Add(null);
    }

    private static void AppendCardTextRow(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        string text,
        Ink ink,
        int contentBudget,
        string? action)
    {
        var clipped = TerminalText.Clip(text, contentBudget);
        var pad = Math.Max(0, contentBudget - TerminalText.Width(clipped));
        var spans = StyledSpanList.From(pad > 0
            ? [new("│ ", Ink.BorderActive), new(clipped, ink), new(new string(' ', pad), Ink.Plain), new(" │", Ink.BorderActive)]
            : [new("│ ", Ink.BorderActive), new(clipped, ink), new(" │", Ink.BorderActive)]);
        lines.Add(new(spans.Text, ink, Spans: spans));
        actions.Add(action);
        zones.Add(null);
    }

    private static void AppendSessionChipRows(
        List<ScreenRow> lines,
        List<string?> actions,
        List<MouseZone[]?> zones,
        IReadOnlyList<(string Label, string Action, Ink Ink)> chips,
        int width,
        string? leftBorder,
        string? rightBorder,
        string? fallbackAction)
    {
        var leftW = leftBorder is null ? 0 : TerminalText.Width(leftBorder);
        var rightW = rightBorder is null ? 0 : TerminalText.Width(rightBorder);
        var contentBudget = Math.Max(4, width - leftW - rightW);

        var rowSpans = new List<StyledSpan>(12);
        var rowZones = new List<MouseZone>(6);
        var col = 0;

        void BeginRow()
        {
            rowSpans.Clear();
            rowZones.Clear();
            col = 0;
            if (leftBorder is not null)
            {
                rowSpans.Add(new(leftBorder, Ink.BorderActive));
                col += leftW;
            }
        }

        void FlushRow()
        {
            if (rowZones.Count == 0 && leftBorder is null) return;
            if (rightBorder is not null)
            {
                var pad = Math.Max(0, width - col - rightW);
                if (pad > 0) rowSpans.Add(new(new string(' ', pad), Ink.Plain));
                rowSpans.Add(new(rightBorder, Ink.BorderActive));
            }
            var spanList = StyledSpanList.From(rowSpans);
            lines.Add(new(spanList.Text, Ink.Plain, Spans: spanList));
            actions.Add(fallbackAction);
            zones.Add(rowZones.ToArray());
        }

        BeginRow();
        var usedInContent = 0;
        for (var i = 0; i < chips.Count; i++)
        {
            var chip = chips[i];
            var token = "[" + chip.Label + "]";
            var tokenW = TerminalText.Width(token);
            if (tokenW > contentBudget)
            {
                token = TerminalText.Clip(token, contentBudget);
                tokenW = TerminalText.Width(token);
                if (tokenW == 0) continue;
            }
            var gap = usedInContent == 0 ? 0 : 1;
            if (usedInContent > 0 && usedInContent + gap + tokenW > contentBudget)
            {
                FlushRow();
                BeginRow();
                usedInContent = 0;
                gap = 0;
            }
            if (gap > 0)
            {
                rowSpans.Add(new(" ", Ink.Plain));
                col += 1;
                usedInContent += 1;
            }
            var start = col;
            rowSpans.Add(new(token, chip.Ink));
            col += tokenW;
            usedInContent += tokenW;
            rowZones.Add(new MouseZone(start, col, chip.Action));
        }
        FlushRow();
    }

    private static string FormatSessionRelativeTime(DateTimeOffset timestamp)
    {
        if (timestamp == default) return "";
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}m";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}h";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays}d";
        return timestamp.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }
}
