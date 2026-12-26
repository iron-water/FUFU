using FuFuCode.Extensions.Sdk;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal const string SessionsSidebarPanelId = "sessions";
    private const string SessionsActionPrefix = "sess:";

    private string? _selectedSidebarSessionId;
    private string _sidebarSessionsFilter = "";
    private string? _sessionsSidebarError;
    private string? _pendingDeletedSidebarSessionId;
    private readonly List<string> _renderedSidebarSessionOrder = [];
    private int _sessionsSidebarHeaderRows;
    private SessionHostSnapshot? _lastSessionsSidebarSnapshot;

    private bool IsSessionsSidebarEnabled() =>
        _active is IFuiExtensionSession && SidebarRegistry.Find(SessionsSidebarPanelId) is not null;

    private ISessionHostService? TryGetSessionHostService() =>
        (_active as IFuiExtensionSession)?.Extensions.Services.Get<ISessionHostService>();

    private SessionHostSnapshot ReadSidebarSessionsSnapshot()
    {
        if (_active is not IFuiExtensionSession extSession)
            return SessionHostSnapshot.Empty;
        try
        {
            if (TryGetSessionHostService() is { } hostService)
                return hostService.ReadSnapshot();
            return extSession.ReadOwnProjectSessions();
        }
        catch
        {
            return _lastSessionsSidebarSnapshot ?? SessionHostSnapshot.Empty;
        }
    }

    private SessionListEntry? FindSidebarSessionEntry(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var snap = _lastSessionsSidebarSnapshot ?? ReadSidebarSessionsSnapshot();
        var match = FindInSnapshot(snap, sessionId);
        if (match is not null) return match;
        var fresh = ReadSidebarSessionsSnapshot();
        _lastSessionsSidebarSnapshot = fresh;
        return FindInSnapshot(fresh, sessionId);

        static SessionListEntry? FindInSnapshot(SessionHostSnapshot s, string id)
        {
            foreach (var entry in s.Sessions)
                if (string.Equals(entry.Id, id, StringComparison.Ordinal))
                    return entry;
            return null;
        }
    }

    private bool IsSidebarSessionCurrent(SessionListEntry entry) =>
        entry.IsCurrent || string.Equals(entry.Id, _active.Id, StringComparison.Ordinal);

    private bool IsSidebarSessionRunning(SessionListEntry entry, bool isCurrent)
    {
        if (entry.IsRunning) return true;
        if (isCurrent && _busy) return true;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i == _activeTabIndex) continue;
            var tab = _tabs[i];
            if (string.Equals(tab.Session.Id, entry.Id, StringComparison.Ordinal) && tab.IsRunning)
                return true;
        }
        return false;
    }

    private int FindTabIndexBySessionId(string sessionId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var id = i == _activeTabIndex ? _active.Id : _tabs[i].Session.Id;
            if (string.Equals(id, sessionId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static string SessionDisplayTitle(SessionListEntry entry)
    {
        var clean = TerminalText.SingleLine(entry.Title ?? "").Trim();
        if (clean.Length > 0) return clean;
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        return shortId.Length > 0 ? $"会话 #{shortId}" : "未命名会话";
    }

    private bool MatchesSidebarSessionFilter(SessionListEntry entry)
    {
        if (string.IsNullOrWhiteSpace(_sidebarSessionsFilter)) return true;
        var query = _sidebarSessionsFilter.Trim();
        if (entry.Title is { Length: > 0 } title && title.Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        if (entry.Preview is { Length: > 0 } preview && preview.Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        return entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private SessionListEntry? ResolveSelectedOrCurrentSidebarSession()
    {
        if (_selectedSidebarSessionId is not null && FindSidebarSessionEntry(_selectedSidebarSessionId) is { } sel)
            return sel;
        if (FindSidebarSessionEntry(_active.Id) is { } cur)
            return cur;
        return new SessionListEntry(_active.Id, CurrentSessionTitle ?? "", _active.Project, DateTimeOffset.UtcNow, true, true);
    }

    private void ResetSessionsSidebarScroll()
    {
        if (string.Equals(_sidePanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            _sidePanelScroll = 0;
        if (string.Equals(_rightPanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase))
            _rightPanelScroll = 0;
    }

    private void OpenSidebarSession(SessionListEntry entry, string? modeOverride)
    {
        _sessionsSidebarError = null;
        var isCurrent = IsSidebarSessionCurrent(entry);
        var title = SessionDisplayTitle(entry);

        if (modeOverride == "terminal-tab")
        {
            var workDir = !string.IsNullOrWhiteSpace(entry.ProjectPath) ? entry.ProjectPath : _active.Project;
            var launched = FuiTerminalSpawner.Launch(new FuiTerminalLaunchRequest(
                workDir, entry.Id, title, _dataRoot, _checkpointsMode));
            if (launched.Launched)
            {
                _status = "已打开 " + (launched.Message ?? title);
                Dirty = true;
                return;
            }
            if (!launched.Supported)
            {
                if (_active is IFuiTabSession)
                {
                    OpenSidebarSessionInInternalTab(entry, isCurrent);
                    _status = "当前终端不支持原生新标签，已改为 FUI 内标签打开";
                }
                else
                {
                    _status = launched.Message ?? "当前终端不支持原生新开标签页";
                }
                Dirty = true;
                return;
            }
            _sessionsSidebarError = launched.Message ?? "新开终端标签页失败";
            Error(_sessionsSidebarError);
            return;
        }

        if (modeOverride == "internal-tab")
        {
            OpenSidebarSessionInInternalTab(entry, isCurrent);
            return;
        }

        // Default / "switch"
        if (isCurrent)
        {
            _selectedSidebarSessionId = null;
            _status = "已收起当前会话操作卡";
            Dirty = true;
            return;
        }

        var existingTab = FindTabIndexBySessionId(entry.Id);
        if (existingTab >= 0)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            SwitchToTab(existingTab);
            _status = $"已切换到标签页「{title}」";
            Dirty = true;
            return;
        }

        if (FuiCommands.Get("resume") is not { } resumeCmd) return;
        if (!CanRun(resumeCmd, entry.Id))
        {
            if (_busy)
                _sessionsSidebarError = "当前会话运行中，可点 [⊞内标签] 或 [↗新标签] 打开。";
            Dirty = true;
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        Run(resumeCmd, entry.Id);
    }

    private void OpenSidebarSessionInInternalTab(SessionListEntry entry, bool isCurrent)
    {
        if (isCurrent)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            StartCloneTab();
            return;
        }
        var existingTab = FindTabIndexBySessionId(entry.Id);
        if (existingTab >= 0)
        {
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            SwitchToTab(existingTab);
            _status = $"已切换到标签页「{SessionDisplayTitle(entry)}」";
            Dirty = true;
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        StartOpenTab(entry.Id);
    }

    private void OpenSessionFilterDialog()
    {
        var queryField = FuiDialogField.TextInput(
            "query",
            "筛选关键词",
            initialValue: _sidebarSessionsFilter,
            placeholder: "匹配标题、预览或会话 ID（留空显示全部）");
        OpenDialog(new FuiDialog(
            "sess-filter",
            "筛选当前项目会话",
            [queryField],
            [new("apply", "应用", Primary: true), new("clear", "清除"), new("cancel", "取消")],
            footerHint: "Enter 应用 · Tab 切换按钮 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "clear")
                {
                    _sidebarSessionsFilter = "";
                    ResetSessionsSidebarScroll();
                    _status = "已清除会话筛选";
                    Dirty = true;
                    return;
                }
                if (btn != "apply") return;
                _sidebarSessionsFilter = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                ResetSessionsSidebarScroll();
                _status = _sidebarSessionsFilter.Length == 0
                    ? "已清除会话筛选"
                    : $"会话筛选：{_sidebarSessionsFilter}";
                Dirty = true;
            }));
    }

    private void OpenSessionRenameDialog(SessionListEntry entry)
    {
        var isCurrent = IsSidebarSessionCurrent(entry);
        var currentTitle = isCurrent && !string.IsNullOrWhiteSpace(CurrentSessionTitle)
            ? CurrentSessionTitle!
            : entry.Title ?? "";
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var titleField = FuiDialogField.TextInput(
            "title",
            "会话名称",
            initialValue: TerminalText.SingleLine(currentTitle).Trim(),
            placeholder: "输入新的会话名称…");
        OpenDialog(new FuiDialog(
            "sess-rename",
            isCurrent ? "重命名当前会话" : "重命名会话",
            [titleField],
            [new("save", "保存", Primary: true), new("cancel", "取消")],
            subtitle: shortId.Length > 0 ? $"#{shortId}" : null,
            footerHint: "Enter 保存 · Esc 取消",
            onBeforeSubmit: (btn, dlg) =>
            {
                if (btn != "save") return true;
                var candidate = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                if (candidate.Length == 0)
                {
                    _status = "会话名称不能为空";
                    Error("会话名称不能为空。");
                    return false;
                }
                return true;
            },
            onSubmit: (btn, dlg) =>
            {
                if (btn != "save") return;
                var trimmed = TerminalText.SingleLine(dlg.Fields[0].TextValue).Trim();
                if (trimmed.Length == 0) return;
                CommitSidebarSessionRename(entry, trimmed);
            }));
    }

    private void CommitSidebarSessionRename(SessionListEntry entry, string newTitle)
    {
        _sessionsSidebarError = null;
        if (IsSidebarSessionCurrent(entry))
        {
            if (FuiCommands.Get("rename") is { } cmd && CanRun(cmd, newTitle))
                Run(cmd, newTitle);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var host = (_active as IFuiExtensionSession)?.HostClient;
        var hostService = TryGetSessionHostService();
        if (host is null && hostService is null)
        {
            _sessionsSidebarError = "当前会话不支持重命名其他历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        var targetId = entry.Id;
        Begin("sess-rename", async ct =>
        {
            if (host is not null)
                await FuiHostCalls.Run(() => host.RenameSessionAsync(targetId, newTitle, userSet: true, ct)).ConfigureAwait(false);
            else
                await hostService!.RenameSessionAsync(targetId, newTitle, ct).ConfigureAwait(false);
            return new Result(Action: new FuiActionResult($"已将会话重命名为「{newTitle}」。"));
        });
    }

    private void OpenSessionDeleteConfirmDialog(SessionListEntry entry)
    {
        var title = SessionDisplayTitle(entry);
        var shortId = TerminalLayout.SessionLabel(entry.Id);
        var tag = shortId.Length > 0 ? $" (#{shortId})" : "";
        OpenDialog(new FuiDialog(
            "sess-delete-confirm",
            "确认删除会话",
            [FuiDialogField.Note("warn", $"确定要永久删除会话「{title}」{tag} 吗？\n\n此操作会移除该会话的元数据与本地记录，且无法撤销。")],
            [new("cancel", "取消", Primary: true), new("delete", "永久删除", Destructive: true)],
            footerHint: "Tab / ←→ 切换按钮 · Enter 确认 · Esc 取消",
            onSubmit: (btn, _) =>
            {
                if (btn == "delete")
                    CommitSidebarSessionDelete(entry);
            }));
    }

    private void CommitSidebarSessionDelete(SessionListEntry entry)
    {
        if (IsSidebarSessionCurrent(entry))
        {
            _sessionsSidebarError = "不能删除当前正在打开的会话。";
            Error(_sessionsSidebarError);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var hostService = TryGetSessionHostService();
        var extSession = _active as IFuiExtensionSession;
        if (hostService is null && extSession is null)
        {
            _sessionsSidebarError = "当前会话不支持删除历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        _sessionsSidebarError = null;
        _pendingDeletedSidebarSessionId = entry.Id;
        var targetId = entry.Id;
        var title = SessionDisplayTitle(entry);
        Begin("sess-delete", async ct =>
        {
            if (hostService is not null)
                await hostService.DeleteSessionAsync(targetId, ct).ConfigureAwait(false);
            else
                extSession!.DeleteOwnProjectSession(targetId);
            return new Result(Action: new FuiActionResult($"已删除会话「{title}」。"));
        });
    }

    private void StartSidebarSessionFork(SessionListEntry entry)
    {
        _sessionsSidebarError = null;
        if (IsSidebarSessionCurrent(entry))
        {
            if (FuiCommands.Get("fork") is { } forkCmd && CanRun(forkCmd, ""))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(forkCmd, "");
            }
            return;
        }
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            _sessionsSidebarError = "当前会话不支持分叉其他历史会话。";
            Error(_sessionsSidebarError);
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var sourceId = entry.Id;
        var title = SessionDisplayTitle(entry);
        Begin("sess-fork", async ct =>
        {
            var points = await FuiHostCalls.Run(() => host.ForkPointsAsync(sourceId, ct)).ConfigureAwait(false);
            if (points.Count == 0)
                return new Result(Action: new FuiActionResult($"会话「{title}」暂无可分叉的消息节点。"));
            var choices = points
                .Select(p => new FuiChoice($"{sourceId}|{p.EntryId}", p.Text, p.EntryId))
                .ToArray();
            return new Result(
                Choices: choices,
                Title: $"选择分叉点 · {TerminalText.Clip(title, 24)}",
                Footer: "↑↓ 选择分叉起点 · Enter 创建分叉并打开 · Esc 取消");
        }, cancellable: true);
    }

    private void ApplySessionsSidebarForkChoice(string value)
    {
        var sep = value.IndexOf('|');
        if (sep <= 0 || sep + 1 >= value.Length) return;
        var sourceSessionId = value[..sep];
        var entryId = value[(sep + 1)..];
        if (_active is not IFuiExtensionSession { HostClient: { } host })
        {
            Error("当前会话不支持分叉其他历史会话。");
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var label = FindSidebarSessionEntry(sourceSessionId) is { } target
            ? SessionDisplayTitle(target)
            : TerminalLayout.SessionLabel(sourceSessionId);
        var workbench = _active as IFuiWorkbenchSession;
        var tabSession = _active as IFuiTabSession;
        var canSwitch = workbench is not null && !_busy && _send is null && _stop is null && _approvals.Count == 0;
        var tabId = tabSession is not null ? NextControllerTabId() : null;
        _sessionsSidebarError = null;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        Begin("sess-fork-exec", async ct =>
        {
            var forked = await FuiHostCalls.Run(() => host.ForkSessionAsync(sourceSessionId, entryId, ct)).ConfigureAwait(false);
            var newId = forked.Session.Id;
            if (!canSwitch && tabSession is not null)
            {
                var opened = await tabSession.OpenTabAsync(tabId!, newId, ct).ConfigureAwait(false);
                return new Result(NewTab: opened, NewTabId: tabId);
            }
            if (canSwitch && workbench is not null)
            {
                var resumed = await workbench.ExecuteAsync("resume", newId, ct).ConfigureAwait(false);
                return new Result(Action: resumed with { Notice = $"已从「{label}」分叉并打开新会话。" });
            }
            if (tabSession is not null)
            {
                var opened = await tabSession.OpenTabAsync(tabId!, newId, ct).ConfigureAwait(false);
                return new Result(NewTab: opened, NewTabId: tabId);
            }
            return new Result(Action: new FuiActionResult($"已从「{label}」创建分叉会话 #{TerminalLayout.SessionLabel(newId)}，可用 /resume 打开。"));
        });
    }

    private void CopySidebarSessionReference(SessionListEntry entry, bool copyCommand)
    {
        if (string.IsNullOrWhiteSpace(entry.Id)) return;
        var appData = FuiTerminalSpawner.ShouldPassAppData(_dataRoot) ? _dataRoot : null;
        var workDir = !string.IsNullOrWhiteSpace(entry.ProjectPath) ? entry.ProjectPath : _active.Project;
        var title = string.IsNullOrWhiteSpace(entry.Title) ? null : entry.Title;
        var text = copyCommand
            ? (TuiOptions.FormatResumeCommand(entry.Id, title, workDir, appData) ?? entry.Id)
            : entry.Id;
        var result = _clipboard.CopyText(text);
        _osc52Copy?.Invoke(text);
        var label = copyCommand ? "恢复命令" : "会话 ID";
        var msg = result.Success || _osc52Copy is not null
            ? $"已复制{label}：{TerminalText.Clip(text, 48)}"
            : $"复制{label}失败：" + (result.Error ?? "未知原因");
        _status = msg;
        if (_labmem is not null) _labmem = _labmem with { Message = msg };
        Dirty = true;
    }

    private void OnSessionsSidebarJobCompleted(string jobId)
    {
        _sessionsSidebarError = null;
        _lastSessionsSidebarSnapshot = null;
        if (jobId == "sess-delete")
        {
            if (_pendingDeletedSidebarSessionId is not null &&
                string.Equals(_selectedSidebarSessionId, _pendingDeletedSidebarSessionId, StringComparison.Ordinal))
            {
                _selectedSidebarSessionId = null;
            }
            _pendingDeletedSidebarSessionId = null;
        }
        else if (jobId == "sess-fork-exec")
        {
            _selectedSidebarSessionId = null;
        }
    }

    private void OnSessionsSidebarJobFailed(string jobId, string message)
    {
        _sessionsSidebarError = message;
        if (jobId == "sess-delete")
            _pendingDeletedSidebarSessionId = null;
    }
}
