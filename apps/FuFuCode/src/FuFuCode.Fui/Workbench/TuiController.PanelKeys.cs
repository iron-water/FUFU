using System.Collections.Concurrent;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void OpenHelpModal()
    {
        _helpScroll = 0;
        OpenPicker("help", FuiHelpOverlay.ModalTitle, [],
            options: new(PreserveOrder: true, Kind: FuiOverlayKind.Help,
                Footer: "输入 / 查看全部斜杠命令与详尽说明 · Esc / ? 关闭 · 任意打字退出"));
    }

    private bool HandleHelpModalKey(ConsoleKeyInfo key, int pageSize)
    {
        if (_picker is null || _pickerAction != "help") return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.F1 || key.Key == ConsoleKey.Enter ||
            (ctrl && key.Key == ConsoleKey.C) ||
            (!ctrl && !alt && key.KeyChar is '?' or '？'))
        {
            ClosePicker();
            return true;
        }
        var maxScroll = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 40);
        if (key.Key == ConsoleKey.UpArrow)
        {
            _helpScroll = Math.Max(0, _helpScroll - 1);
            return true;
        }
        if (key.Key == ConsoleKey.DownArrow)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + 1);
            return true;
        }
        if (key.Key == ConsoleKey.PageUp)
        {
            _helpScroll = Math.Max(0, _helpScroll - Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.PageDown)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.Home)
        {
            _helpScroll = 0;
            return true;
        }
        if (key.Key == ConsoleKey.End)
        {
            _helpScroll = maxScroll;
            return true;
        }
        // Any printable character (including '/') closes Help and flows straight into the composer.
        if (!ctrl && !alt && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            ClosePicker();
            return false;
        }
        return true;
    }

    private void HandleCtrlL()
    {
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < FuiSidePanelCatalog.MinTotalColumns)
        {
            _status = $"窗口宽度不足（需 ≥ {FuiSidePanelCatalog.MinTotalColumns} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        if (!_sidePanelOpen)
        {
            _sidePanelOpen = true;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            _sidePanelScroll = 0;
            PersistSidePanelSettings();
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else if (!_sidePanelFocused)
        {
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else
        {
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            PersistSidePanelSettings();
            _status = "已关闭左侧栏";
        }
        Dirty = true;
    }

    private void HandleAltL()
    {
        if (_sidePanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Left);
            return;
        }
        var minCols = _rightPanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（需 ≥ {minCols} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        _sidePanelOpen = true;
        _sidePanelFocused = true;
        _rightPanelFocused = false;
        _sidePanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"左侧栏 · {SidebarRegistry.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        Dirty = true;
    }

    private void HandleAltR()
    {
        if (_rightPanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Right);
            return;
        }
        var minCols = _sidePanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（双侧栏需 ≥ {minCols} 列）";
            Dirty = true;
            return;
        }
        _rightPanelOpen = true;
        _rightPanelFocused = true;
        _sidePanelFocused = false;
        _rightPanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"右侧栏 · {SidebarRegistry.Find(_rightPanelId)?.Title ?? _rightPanelId}";
        Dirty = true;
    }

    private bool HandleSidePanelKey(ConsoleKeyInfo key, int viewportRows)
    {
        var activeSide = _sidePanelOpen && _sidePanelFocused ? FuiSidePanelSide.Left
            : _rightPanelOpen && _rightPanelFocused ? FuiSidePanelSide.Right
            : (FuiSidePanelSide?)null;
        if (activeSide is null || _picker is not null || _approvals.Count != 0)
            return false;

        var side = activeSide.Value;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (ctrl && key.Key == ConsoleKey.L)
        {
            HandleCtrlL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.L)
        {
            HandleAltL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.R)
        {
            HandleAltR();
            return true;
        }
        if (ctrl || alt) return false;

        var isLeft = side == FuiSidePanelSide.Left;
        var inPreview = isLeft ? _sidePanelTimelinePreview : _rightPanelTimelinePreview;
        var activeTabId = isLeft ? _sidePanelId : _rightPanelId;
        if (!inPreview && HandleInboxSidebarKey(key, side))
            return true;
        if (!inPreview && HandleSessionsSidebarKey(key, side))
            return true;
        var maxPanelScroll = isLeft ? _lastSidebarMaxScroll : _lastRightSidebarMaxScroll;
        ref var panelScroll = ref (inPreview
            ? ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll)
            : ref (isLeft ? ref _sidePanelScroll : ref _rightPanelScroll));

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (inPreview)
                {
                    ExitTimelinePreview(side);
                    _status = "已退出会话预览，恢复原面板";
                    Dirty = true;
                    return true;
                }
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                _status = VisibleLabmem is not null ? "焦点已返回拓扑" : "焦点已返回聊天";
                Dirty = true;
                return true;
            case ConsoleKey.LeftArrow:
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ConsoleKey.RightArrow:
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case ConsoleKey.UpArrow:
                if (inPreview && StepTimelinePreviewSelection(side, -1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Max(0, panelScroll - 1);
                Dirty = true;
                return true;
            case ConsoleKey.DownArrow:
                if (inPreview && StepTimelinePreviewSelection(side, 1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                Dirty = true;
                return true;
            case ConsoleKey.PageUp:
                panelScroll = Math.Max(0, panelScroll - Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.PageDown:
                panelScroll = Math.Min(maxPanelScroll, panelScroll + Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.Home:
                panelScroll = 0;
                if (inPreview) StepTimelinePreviewSelection(side, int.MinValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.End:
                panelScroll = maxPanelScroll;
                if (inPreview) StepTimelinePreviewSelection(side, int.MaxValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.Enter:
                if (inPreview)
                {
                    var selectedTurn = isLeft ? _sidePanelPreviewTurn : _rightPanelPreviewTurn;
                    var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
                    if (selectedTurn >= 0 && tickMap is not null)
                    {
                        foreach (var target in tickMap.Values)
                        {
                            if (target.TurnIndex == selectedTurn)
                            {
                                HandleTimelineClick(side, target.TurnIndex, target.ScrollOffset,
                                    _lastFrame?.MaxScroll ?? 0);
                                return true;
                            }
                        }
                    }
                    if (selectedTurn >= 0)
                        HandleTimelineClick(side, selectedTurn, -1, _lastFrame?.MaxScroll ?? 0);
                    return true;
                }
                var activeId = isLeft ? _sidePanelId : _rightPanelId;
                if (SidebarRegistry.Find(activeId) is { FullscreenCommand.Length: > 0 } current)
                {
                    _sidePanelFocused = false;
                    _rightPanelFocused = false;
                    TriggerUiAction(current.FullscreenCommand);
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case '[':
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ']':
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case '+' or '=':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case '-' or '_':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case 'z' or 'Z':
                ExecuteSidePanelAction(side, "zoom");
                return true;
            case 't' or 'T':
                TogglePanelTimeline(side);
                return true;
            case 'x' or 'X' or 'q' or 'Q':
                CloseSidePanel(side);
                return true;
            case 'r' or 'R':
                var refreshTabId = isLeft ? _sidePanelId : _rightPanelId;
                RefreshActiveSidePanel(refreshTabId);
                Dirty = true;
                return true;
            case >= '1' and <= '9':
                var visibleTabs = FuiSidePanelCatalog.ResolveVisible(SidebarRegistry, _settings.HiddenSidePanelTabs, activeTabId);
                var idx = key.KeyChar - '1';
                if (idx < visibleTabs.Count)
                    SelectSidePanelTab(visibleTabs[idx].Id, side);
                return true;
        }
        return true;
    }

    private bool StepTimelinePreviewSelection(FuiSidePanelSide side, int delta, ref int panelScroll, int maxPanelScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
        if (tickMap is null || tickMap.Count == 0) return false;
        var ordered = tickMap.Values
            .GroupBy(t => t.TurnIndex)
            .Select(g => g.First())
            .OrderBy(t => t.TurnIndex)
            .ToArray();
        if (ordered.Length == 0) return false;

        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        int nextIdx;
        if (delta == int.MinValue)
        {
            nextIdx = 0;
        }
        else if (delta == int.MaxValue)
        {
            nextIdx = ordered.Length - 1;
        }
        else
        {
            var currentTurn = previewTurn;
            var curIdx = Array.FindIndex(ordered, t => t.TurnIndex == currentTurn);
            if (curIdx < 0)
            {
                nextIdx = delta > 0 ? 0 : ordered.Length - 1;
            }
            else if (curIdx + delta < 0)
            {
                if (panelScroll > 0)
                {
                    panelScroll = Math.Max(0, panelScroll - 1);
                    Dirty = true;
                }
                return true;
            }
            else if (curIdx + delta >= ordered.Length)
            {
                if (panelScroll < maxPanelScroll)
                {
                    panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                    Dirty = true;
                }
                return true;
            }
            else
            {
                nextIdx = curIdx + delta;
            }
        }

        var chosen = ordered[nextIdx];
        previewTurn = chosen.TurnIndex;
        var snippet = string.IsNullOrWhiteSpace(chosen.Preview) ? "" : " · " + TerminalText.Clip(chosen.Preview, 36);
        _status = $"预览 #{chosen.TurnIndex + 1}{snippet} · Enter 跳转";
        Dirty = true;
        return true;
    }

    private void CycleSidePanel(int delta, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var currentId = side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId;
        var visible = FuiSidePanelCatalog.ResolveVisible(SidebarRegistry, _settings.HiddenSidePanelTabs, currentId);
        if (visible.Count == 0) return;
        var current = 0;
        for (var i = 0; i < visible.Count; i++)
        {
            if (visible[i].Id.Equals(currentId, StringComparison.OrdinalIgnoreCase))
            {
                current = i;
                break;
            }
        }
        var next = (current + delta + visible.Count) % visible.Count;
        SelectSidePanelTab(visible[next].Id, side);
    }

    private void SelectSidePanelTab(string id, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = SidebarRegistry.Find(id);
        if (desc is null) return;
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelId = desc.Id;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelId = desc.Id;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }
}
