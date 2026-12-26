using System.Collections.Concurrent;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void RunPanelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            var tabs = BuildSidePanelTabs();
            var choices = new List<FuiChoice>();
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"l:{tab.Id}", $"[左栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _sidePanelId && _sidePanelOpen ? "左侧当前打开" : "打开并聚焦左侧栏 (/panel l)"));
            }
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"r:{tab.Id}", $"[右栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _rightPanelId && _rightPanelOpen ? "右侧当前打开" : "打开并聚焦右侧栏 (/panel r)"));
            }
            choices.Add(new("l:timeline", $"[左栏] 会话刻度：{(_sidePanelTimeline ? "已展开" : "已收起")}", "切换左侧栏内会话刻度"));
            choices.Add(new("r:timeline", $"[右栏] 会话刻度：{(_rightPanelTimeline ? "已展开" : "已收起")}", "切换右侧栏内会话刻度"));
            choices.Add(new("tabs", "☰ 管理侧栏可见页签（勾选显示/隐藏）", "按需勾选已启用的侧栏扩展"));
            choices.Add(new("layout", $"{FuiGlyphs.Settings} 界面与双侧栏交互调优（滑条 / 开关 / 实时预览）", "打开 GUI 调优弹窗 (/panel layout)"));
            OpenPicker("panel", "左右侧栏面板 (panel l / r)", choices, options: new(PreserveOrder: true));
            return;
        }

        if (arg.Equals("layout", StringComparison.OrdinalIgnoreCase))
        {
            OpenLayoutStudioDialog();
            return;
        }

        var parts = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var side = FuiSidePanelSide.Left;
        var verbIndex = 0;
        if (parts[0].Equals("l", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("left", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Left;
            verbIndex = 1;
        }
        else if (parts[0].Equals("r", StringComparison.OrdinalIgnoreCase) ||
                 parts[0].Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Right;
            verbIndex = 1;
        }

        var lower = verbIndex < parts.Length ? parts[verbIndex].ToLowerInvariant() : "toggle";
        ExecuteSidePanelAction(side, lower);
    }

    private void ApplyPanelPickerChoice(string value)
    {
        if (value == "layout")
            OpenLayoutStudioDialog();
        else if (value == "tabs")
            OpenSidePanelTabs();
        else if (value.StartsWith("r:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Right, value[2..]);
        else if (value.StartsWith("l:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Left, value[2..]);
        else
            OpenSidePanel(value, focus: true, FuiSidePanelSide.Left);
    }

    private void ExecuteSidePanelAction(FuiSidePanelSide side, string lower)
    {
        var label = side == FuiSidePanelSide.Left ? "左侧栏" : "右侧栏";
        if (lower == "toggle")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (_sidePanelOpen)
                {
                    _sidePanelOpen = false;
                    _sidePanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭左侧栏";
                }
                else OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
            }
            else
            {
                if (_rightPanelOpen)
                {
                    _rightPanelOpen = false;
                    _rightPanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭右侧栏";
                }
                else OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
            }
            Dirty = true;
            return;
        }
        if (lower == "focus")
        {
            OpenSidePanel(side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId, focus: true, side);
            return;
        }
        if (lower == "zoom")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (!_sidePanelOpen) OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
                _sidePanelZoomed = !_sidePanelZoomed;
                _status = _sidePanelZoomed ? "左侧栏已放大" : "左侧栏已恢复默认宽度";
            }
            else
            {
                if (!_rightPanelOpen) OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
                _rightPanelZoomed = !_rightPanelZoomed;
                _status = _rightPanelZoomed ? "右侧栏已放大" : "右侧栏已恢复默认宽度";
            }
            Dirty = true;
            return;
        }
        if (lower is "timeline" or "ticks" or "刻度")
        {
            TogglePanelTimeline(side);
            return;
        }
        if (SidebarRegistry.Find(lower) is { } target)
        {
            OpenSidePanel(target.Id, focus: true, side);
            return;
        }
        var availableIds = string.Join("、", SidebarRegistry.All.Select(d => d.Id));
        Error($"未知{label}操作：{lower}。可选：{availableIds}、toggle、focus、zoom、timeline。");
    }

    internal void TogglePanelTimeline(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimeline = !_sidePanelTimeline;
            if (!_sidePanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = _sidePanelTimeline ? "左侧栏：已展开会话刻度" : "左侧栏：已收起会话刻度";
        }
        else
        {
            _rightPanelTimeline = !_rightPanelTimeline;
            if (!_rightPanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = _rightPanelTimeline ? "右侧栏：已展开会话刻度" : "右侧栏：已收起会话刻度";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void ExitTimelinePreview(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimelinePreview = false;
            _sidePanelPreviewTurn = -1;
            _sidePanelPreviewScroll = 0;
            _sidePanelTimelinePage = -1;
        }
        else
        {
            _rightPanelTimelinePreview = false;
            _rightPanelPreviewTurn = -1;
            _rightPanelPreviewScroll = 0;
            _rightPanelTimelinePage = -1;
        }
    }

    private void HandleTimelineClick(FuiSidePanelSide side, int turnIndex, int scrollOffset, int maxScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? 0) : (regions?.RightTimelinePage ?? 0);
        var targets = isLeft ? regions?.LeftTimelineTicks : regions?.RightTimelineTicks;
        string? snippet = null;
        if (turnIndex >= 0 && targets is not null)
        {
            foreach (var target in targets.Values)
            {
                if (target.TurnIndex == turnIndex)
                {
                    snippet = target.Preview;
                    if (scrollOffset < 0) scrollOffset = target.ScrollOffset;
                    break;
                }
            }
        }
        var shortSnippet = string.IsNullOrWhiteSpace(snippet)
            ? ""
            : "：" + TerminalText.Clip(snippet, 28);

        ref var previewOpen = ref (isLeft ? ref _sidePanelTimelinePreview : ref _rightPanelTimelinePreview);
        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        ref var previewScroll = ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll);
        ref var timelinePage = ref (isLeft ? ref _sidePanelTimelinePage : ref _rightPanelTimelinePage);

        if (!previewOpen)
        {
            previewOpen = true;
            timelinePage = currentPage;
            var offsetInPage = turnIndex >= 0 ? Math.Max(0, turnIndex - currentPage * FuiSidePanelCatalog.MaxTicksPerPage) : 0;
            previewScroll = Math.Max(0, offsetInPage - 2);
            previewTurn = turnIndex;
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            _status = turnIndex >= 0
                ? $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转"
                : "会话预览 · 点击条目预览，再次点击跳转";
            Dirty = true;
            return;
        }

        if (turnIndex < 0)
        {
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            Dirty = true;
            return;
        }

        if (turnIndex == previewTurn)
        {
            if (scrollOffset >= 0)
            {
                _scroll = Math.Clamp(scrollOffset, 0, Math.Max(0, maxScroll));
                if (_scroll == 0) _unseenLines = 0;
                MarkUserScrollChanged();
            }
            ExitTimelinePreview(side);
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            _status = $"已跳转至 #{turnIndex + 1}{shortSnippet}";
            Dirty = true;
            return;
        }

        previewTurn = turnIndex;
        _sidePanelFocused = isLeft;
        _rightPanelFocused = !isLeft;
        _status = $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转";
        Dirty = true;
    }

    private void ToggleActivePanelTimelinePreview()
    {
        if (_sidePanelOpen && _sidePanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = "已退出左侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        if (_rightPanelOpen && _rightPanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = "已退出右侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        var targetSide = _rightPanelOpen && (!_sidePanelOpen || _rightPanelFocused)
            ? FuiSidePanelSide.Right
            : FuiSidePanelSide.Left;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelOpen)
            HandleAltL();
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen)
            HandleAltR();
        if ((targetSide == FuiSidePanelSide.Left && !_sidePanelOpen) ||
            (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen))
            return;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Left);
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Right);
        HandleTimelineClick(targetSide, -1, -1, 0);
    }

    private void ChangeTimelinePage(FuiSidePanelSide side, int delta)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? Math.Max(0, _sidePanelTimelinePage))
            : (regions?.RightTimelinePage ?? Math.Max(0, _rightPanelTimelinePage));
        var pageCount = Math.Max(1, isLeft ? (regions?.LeftTimelinePageCount ?? 1) : (regions?.RightTimelinePageCount ?? 1));
        var nextPage = Math.Clamp(currentPage + delta, 0, pageCount - 1);
        if (isLeft)
        {
            _sidePanelTimelinePage = nextPage;
            _sidePanelPreviewScroll = 0;
            _sidePanelPreviewTurn = -1;
            if (_sidePanelTimelinePreview) { _sidePanelFocused = true; _rightPanelFocused = false; }
        }
        else
        {
            _rightPanelTimelinePage = nextPage;
            _rightPanelPreviewScroll = 0;
            _rightPanelPreviewTurn = -1;
            if (_rightPanelTimelinePreview) { _rightPanelFocused = true; _sidePanelFocused = false; }
        }
        _status = $"会话刻度：第 {nextPage + 1}/{pageCount} 页";
        Dirty = true;
    }
}
