using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private bool HandleSessionsSidebarKey(ConsoleKeyInfo key, FuiSidePanelSide side)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var activeTabId = isLeft ? _sidePanelId : _rightPanelId;
        if (!string.Equals(activeTabId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) ||
            !IsSessionsSidebarEnabled())
            return false;

        ref var panelScroll = ref (isLeft ? ref _sidePanelScroll : ref _rightPanelScroll);

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (_selectedSidebarSessionId is not null)
                {
                    _selectedSidebarSessionId = null;
                    _status = "已收起会话操作卡";
                    Dirty = true;
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(_sidebarSessionsFilter))
                {
                    _sidebarSessionsFilter = "";
                    panelScroll = 0;
                    _status = "已清除会话筛选";
                    Dirty = true;
                    return true;
                }
                return false;

            case ConsoleKey.UpArrow:
            case ConsoleKey.DownArrow:
                if (_renderedSidebarSessionOrder.Count == 0) return false;
                var currentIdx = _selectedSidebarSessionId is null
                    ? -1
                    : _renderedSidebarSessionOrder.IndexOf(_selectedSidebarSessionId);
                var nextIdx = key.Key == ConsoleKey.DownArrow
                    ? (currentIdx < 0 ? 0 : Math.Min(_renderedSidebarSessionOrder.Count - 1, currentIdx + 1))
                    : (currentIdx <= 0 ? 0 : currentIdx - 1);
                var nextId = _renderedSidebarSessionOrder[nextIdx];
                _selectedSidebarSessionId = nextId;
                var targetTop = _sessionsSidebarHeaderRows + nextIdx;
                var targetBottom = targetTop + 7;
                var bodyRows = Math.Max(4, (_lastFrame?.Rows.Length ?? 24) - 4);
                if (targetTop < panelScroll) panelScroll = targetTop;
                else if (targetBottom >= panelScroll + bodyRows) panelScroll = Math.Max(0, targetBottom - bodyRows + 1);
                if (FindSidebarSessionEntry(nextId) is { } moved)
                    _status = $"已展开「{SessionDisplayTitle(moved)}」";
                Dirty = true;
                return true;

            case ConsoleKey.Enter:
                if (_selectedSidebarSessionId is null)
                {
                    if (_renderedSidebarSessionOrder.Count == 0) return false;
                    _selectedSidebarSessionId = _renderedSidebarSessionOrder[0];
                    if (FindSidebarSessionEntry(_selectedSidebarSessionId) is { } first)
                        _status = $"已展开「{SessionDisplayTitle(first)}」· 再按 Enter 打开";
                    Dirty = true;
                    return true;
                }
                if (FindSidebarSessionEntry(_selectedSidebarSessionId) is { } activeEntry)
                {
                    OpenSidebarSession(activeEntry, modeOverride: null);
                    return true;
                }
                return true;

            case ConsoleKey.F2:
                if (ResolveSelectedOrCurrentSidebarSession() is { } renameEntry)
                    OpenSessionRenameDialog(renameEntry);
                return true;

            case ConsoleKey.Delete:
                if (_selectedSidebarSessionId is not null &&
                    FindSidebarSessionEntry(_selectedSidebarSessionId) is { } delEntry &&
                    !IsSidebarSessionCurrent(delEntry))
                {
                    OpenSessionDeleteConfirmDialog(delEntry);
                }
                else
                {
                    _status = "仅可删除非当前的历史会话";
                    Dirty = true;
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case 'n' or 'N':
                HandleSessionsSidebarAction(SessionsActionPrefix + "new");
                return true;
            case '/':
                OpenSessionFilterDialog();
                return true;
            case 'f' or 'F':
                if (ResolveSelectedOrCurrentSidebarSession() is { } forkEntry)
                    HandleSessionsSidebarAction(SessionsActionPrefix + "fork:" + forkEntry.Id);
                return true;
            case 'e' or 'E':
                if (ResolveSelectedOrCurrentSidebarSession() is { } editEntry)
                    OpenSessionRenameDialog(editEntry);
                return true;
            case 'c' or 'C':
                if (ResolveSelectedOrCurrentSidebarSession() is { } copyEntry)
                    CopySidebarSessionReference(copyEntry, copyCommand: true);
                return true;
            case 'o' or 'O':
                if (ResolveSelectedOrCurrentSidebarSession() is { } openEntry)
                    OpenSidebarSession(openEntry, modeOverride: "terminal-tab");
                return true;
            case 'r' or 'R':
                HandleSessionsSidebarAction(SessionsActionPrefix + "refresh");
                return true;
        }

        return false;
    }

    private bool HandleSessionsSidebarAction(string action)
    {
        if (!action.StartsWith(SessionsActionPrefix, StringComparison.Ordinal))
            return false;

        var rest = action[SessionsActionPrefix.Length..];
        if (rest == "keep") return true;
        if (rest == "clear-error")
        {
            _sessionsSidebarError = null;
            Dirty = true;
            return true;
        }
        if (rest == "deselect")
        {
            _selectedSidebarSessionId = null;
            _status = "已收起会话操作卡";
            Dirty = true;
            return true;
        }
        if (rest == "refresh")
        {
            _sessionsSidebarError = null;
            _lastSessionsSidebarSnapshot = null;
            _status = "已刷新会话列表";
            Dirty = true;
            return true;
        }
        if (rest == "filter")
        {
            OpenSessionFilterDialog();
            return true;
        }
        if (rest == "clear-filter")
        {
            _sidebarSessionsFilter = "";
            _sessionsSidebarError = null;
            ResetSessionsSidebarScroll();
            _status = "已清除会话筛选";
            Dirty = true;
            return true;
        }
        if (rest == "import")
        {
            _sessionsSidebarError = null;
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            RunImportCommand("");
            return true;
        }
        if (rest == "new")
        {
            _sessionsSidebarError = null;
            if (FuiCommands.Get("new") is not { } newCmd) return true;
            if (!_busy && _send is null && _stop is null && _job is null && _approvals.Count == 0 && CanRun(newCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(newCmd, "");
                return true;
            }
            if (_busy && _active is IFuiTabSession && _job is null)
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                StartOpenTab(null);
                _status = "当前会话运行中，已在新内标签创建会话";
                return true;
            }
            if (CanRun(newCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(newCmd, "");
            }
            return true;
        }

        if (rest.StartsWith("select:", StringComparison.Ordinal))
        {
            var id = rest["select:".Length..];
            _selectedSidebarSessionId = id;
            _sessionsSidebarError = null;
            if (FindSidebarSessionEntry(id) is { } selected)
            {
                var hint = IsSidebarSessionCurrent(selected) ? "再点标题收起" : "再点标题打开";
                _status = $"已展开「{SessionDisplayTitle(selected)}」· {hint}，或选择卡片内操作";
            }
            Dirty = true;
            return true;
        }

        if (TrySplitSessionAction(rest, "open:", out var openId))
        {
            if (FindSidebarSessionEntry(openId) is { } entry)
                OpenSidebarSession(entry, modeOverride: null);
            return true;
        }
        if (TrySplitSessionAction(rest, "open-wt:", out var openWtId))
        {
            if (FindSidebarSessionEntry(openWtId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "terminal-tab");
            return true;
        }
        if (TrySplitSessionAction(rest, "open-tab:", out var openTabId))
        {
            if (FindSidebarSessionEntry(openTabId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "internal-tab");
            return true;
        }
        if (TrySplitSessionAction(rest, "switch:", out var switchId))
        {
            if (FindSidebarSessionEntry(switchId) is { } entry)
                OpenSidebarSession(entry, modeOverride: "switch");
            return true;
        }
        if (TrySplitSessionAction(rest, "rename:", out var renameId))
        {
            if (FindSidebarSessionEntry(renameId) is { } entry)
                OpenSessionRenameDialog(entry);
            return true;
        }
        if (TrySplitSessionAction(rest, "rename-ai:", out _))
        {
            _sessionsSidebarError = null;
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            TriggerManualAiRename();
            return true;
        }
        if (TrySplitSessionAction(rest, "fork:", out var forkId))
        {
            if (FindSidebarSessionEntry(forkId) is { } entry)
                StartSidebarSessionFork(entry);
            return true;
        }
        if (TrySplitSessionAction(rest, "export:", out _))
        {
            _sessionsSidebarError = null;
            if (FuiCommands.Get("export") is { } exportCmd && CanRun(exportCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(exportCmd, "");
            }
            return true;
        }
        if (TrySplitSessionAction(rest, "copy-cmd:", out var copyCmdId))
        {
            if (FindSidebarSessionEntry(copyCmdId) is { } entry)
                CopySidebarSessionReference(entry, copyCommand: true);
            return true;
        }
        if (TrySplitSessionAction(rest, "copy-id:", out var copyId))
        {
            if (FindSidebarSessionEntry(copyId) is { } entry)
                CopySidebarSessionReference(entry, copyCommand: false);
            return true;
        }
        if (TrySplitSessionAction(rest, "delete:", out var deleteId))
        {
            if (FindSidebarSessionEntry(deleteId) is { } entry)
            {
                if (IsSidebarSessionCurrent(entry))
                {
                    _sessionsSidebarError = "不能删除当前正在打开的会话。";
                    Dirty = true;
                }
                else
                {
                    OpenSessionDeleteConfirmDialog(entry);
                }
            }
            return true;
        }

        return false;
    }

    private static bool TrySplitSessionAction(string rest, string prefix, out string id)
    {
        if (rest.StartsWith(prefix, StringComparison.Ordinal))
        {
            id = rest[prefix.Length..];
            return id.Length > 0;
        }
        id = "";
        return false;
    }
}
