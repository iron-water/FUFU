using Fumo.Kernel;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal sealed record LabmemResponse(ITuiSession Owner, TeamCommand Command, TeamResult Result, bool OpenView = true);

    private LabmemView? _labmem;
    private TeamCommand? _labmemEdit;
    private bool _labmemEditFromInbox;
    private bool _draggingLabmemCanvas;
    private bool _labmemCanvasDragged;
    private int _labmemDragLastCol;
    private int _labmemDragLastRow;
    private FuiLabmemFeed? _labmemFeed;
    private HashSet<(string Team, string Id)>? _labmemNotices;
    private TeamSnapshot[] _labmemTeams = [];

    private LabmemView? VisibleLabmem =>
        _approvals.Count == 0 && _dialog is null && (_inlineEdit is null || _inlineEdit.Kind == "labmem")
            ? _labmem
            : null;

    private LabmemView CreateLabmemView(TeamSnapshot[] teams, string? focus = null)
    {
        var bar = LabmemCommandBarSettings.Parse(_settings.LabmemCommandBar);
        return new LabmemView([]).WithCommandBar(bar).Refresh(teams, focus);
    }

    private void ToggleLabmem()
    {
        if (_labmem is not null)
        {
            CloseLabmem();
            return;
        }
        OpenLabmem("");
    }

    private void CloseLabmem()
    {
        if (_job is { Id: "team", Cancellable: true } pending) pending.Lifetime.Cancel();
        if (_job is { Id: "team", Cancellable: false }) return;
        _labmem = null;
        _status = "已返回对话";
        Dirty = true;
    }

    private void OpenLabmem(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            RequestLabmem(new("list"), openView: true);
            return;
        }
        if (trimmed.StartsWith("summon ", StringComparison.OrdinalIgnoreCase) && trimmed[7..].Trim().Length > 0)
        {
            RequestLabmem(new("summon", MemberId: _active.Id, Goal: trimmed[7..].Trim()), openView: true);
            return;
        }
        if (trimmed.Equals("detach", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("detach ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmed.Length > 6 ? trimmed[6..].Trim() : "";
            var parts = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                RequestLabmem(new("detach", parts[0], parts[1]), openView: _labmem is not null);
                return;
            }
            var targetMemberId = parts.Length == 1 ? parts[0] : _active.Id;
            var ownerTeam = LabmemView.FindTeamForConversation(_labmemTeams, targetMemberId)
                ?? (_labmem?.Team is { } open && open.Members.Any(m => m.Id == targetMemberId) ? open : null);
            if (ownerTeam is null)
            {
                Error("未在已知团队中找到该成员；请先打开 /team 拓扑按 U 脱离，或执行 /team detach <团队ID> <成员ID>。");
                return;
            }
            RequestLabmem(new("detach", ownerTeam.Id, targetMemberId), openView: _labmem is not null);
            return;
        }
        Error("用法：/team、/team summon <目标> 或 /team detach [团队ID] [成员ID]");
    }

    private void RequestLabmem(TeamCommand command, bool openView = true)
    {
        if (_job != null) return;
        if (_active is not IFuiExtensionSession { TeamClient: { } client })
        {
            Error("当前会话没有连接 FumoHost。");
            return;
        }
        var owner = _active;
        Begin(openView ? "team" : "team-bg",
            async ct => new(Labmem: new(owner, command, await client.TeamAsync(command, ct), openView)),
            cancellable: command.Action is "list" or "status" or "bill");
    }

    internal void ApplyLabmem(LabmemResponse response)
    {
        if (response.Owner != _active) return;
        var command = response.Command;
        var result = response.Result;
        _labmemTeams = LabmemView.AfterCommand(_labmemTeams, command, result);
        var message = result.Message ?? (command.Action == "attach" ? "当前会话已接入团队。" : null);
        if (!response.OpenView && _labmem is null)
        {
            if (!string.IsNullOrWhiteSpace(message)) _status = TerminalText.SingleLine(message);
            Dirty = true;
            return;
        }
        var opening = _labmem is null;
        var conversationId = LabmemConversationId;
        var projectPath = _active.Project;
        var focus = command.Action == "summon"
            ? (result.Teams.SingleOrDefault()?.Id ?? LabmemView.FindTeamForConversation(result.Teams, command.MemberId ?? conversationId)?.Id)
            : _labmem?.Team?.Id;
        var baseView = _labmem ?? CreateLabmemView([]);
        var next = baseView.Refresh(_labmemTeams, focus, conversationId, projectPath);
        if (opening && conversationId is not null)
        {
            if (next.Team is { } openTeam && openTeam.Members.Any(m => m.Id == conversationId))
            {
                next = next.FocusMember(openTeam.Id, conversationId, openInspector: false);
            }
            else if (string.IsNullOrWhiteSpace(message))
            {
                var (_, match) = TeamPresentation.SelectInitialTeam(next.Teams, focus, conversationId, projectPath);
                var hint = match == TeamFocusMatch.None ? "（按 N 调集成员）" : "（N 调集 · A 接入）";
                message = TeamPresentation.UnattachedSessionNotice(match, hint);
            }
        }
        _labmem = next.ClearConfirmation() with { Message = message };
        if (!string.IsNullOrWhiteSpace(message)) _status = TerminalText.SingleLine(message);
        Dirty = true;
    }

    // The live tab owns the only hook. A topology, inbox, bill or modal has neither an ID nor a lifetime of its own.
    internal string? LabmemConversationId => string.IsNullOrWhiteSpace(_active.Id) ? null : _active.Id;

    // 只在前台标签恢复后执行，后台标签排空事件的临时切换不改变窗口挂钩。
    private void ObserveLabmem()
    {
        ObserveInboxApproval();
        var client = (_active as IFuiExtensionSession)?.TeamClient;
        if (_labmemFeed?.Client != client)
        {
            if (_labmemFeed is { } old) _closingTabs.Add(old.DisposeAsync().AsTask());
            _labmemNotices = null;
            _labmemTeams = [];
            _labmem = null;
            _labmemFeed = client is null ? null : new(client, _wake, token);
        }
        if (_labmemFeed is not { } feed) return;
        feed.SetConversation(LabmemConversationId);
        // 仅当 /team 拓扑或收件箱侧栏打开时升级为 Full 订阅，空闲对话窗口保持零活动抖动的 Alerts 模式。
        var needsFullWatch = _labmem is not null ||
            (_rightPanelOpen && string.Equals(_rightPanelId, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase));
        feed.SetFullWatch(needsFullWatch);
        if (feed.TakeError() is { } error)
        {
            _status = "Labmem · " + TerminalText.SingleLine(error);
            Dirty = true;
        }
        if (feed.TakeSnapshot() is not { } snapshot) return;
        if (!snapshot.IsActivityOnly)
        {
            var previousNotices = _labmemNotices;
            if (LabmemView.UpdateNotices(snapshot.Teams, ref _labmemNotices))
            {
                var fp = BuildLabmemNoticeFingerprint(snapshot.Teams, previousNotices);
                NotifyEvent(FuiNotificationEventKind.Attention, "Labmem 收件箱有新消息 · /panel r inbox", fingerprint: fp);
            }
        }
        _labmemTeams = snapshot.Teams;
        if (_labmem is null)
        {
            if (needsFullWatch && !snapshot.IsActivityOnly) Dirty = true;
            return; // 后台推送绝不自行弹出拓扑或打断编辑。
        }
        _labmem = _labmem.Refresh(snapshot.Teams, _labmem.Team?.Id, LabmemConversationId, _active.Project);
        Dirty = true;
    }

    private async Task StopLabmemFeedAsync()
    {
        if (_labmemFeed is { } feed) await feed.DisposeAsync();
        _labmemFeed = null;
    }

    private static string BuildLabmemNoticeFingerprint(TeamSnapshot[] teams, HashSet<(string Team, string Id)>? previous)
    {
        var keys = LabmemView.NoticeKeys(teams);
        IEnumerable<(string Team, string Id)> relevant = previous is null
            ? keys
            : keys.Where(k => !previous.Contains(k));
        var ordered = relevant
            .Select(k => $"{k.Team}/{k.Id}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        return ordered.Length == 0 ? "labmem:inbox" : "labmem:" + string.Join(',', ordered);
    }

    private void EditLabmem(TeamCommand command, string hint, bool isInboxReply = false)
    {
        _labmemEdit = command;
        _labmemEditFromInbox = isInboxReply;
        _inlineEdit = new("labmem", hint, hint + " · Enter 发送 · Esc 取消", null, null, _composer.ExportDraft());
        _composer.Clear();
        _status = hint;
        Dirty = true;
    }

    private void SubmitLabmemInlineEdit(InlineEditSession edit, string raw, TeamCommand command)
    {
        if (_job is not null) return;
        var fromInbox = _labmemEditFromInbox;
        _inlineEdit = null;
        _labmemEdit = null;
        _labmemEditFromInbox = false;
        _composer.ImportDraft(edit.SavedDraft);
        if (raw.Length == 0)
        {
            _status = "已取消输入";
            Dirty = true;
            return;
        }
        if (command.Action == "reply" && !IsInboxReplyValid(command))
        {
            _inboxStatusError = "该提问已失效或已被回复，未发送。";
            _status = _inboxStatusError;
            if (_labmem is not null) _labmem = _labmem with { Message = _inboxStatusError };
            Dirty = true;
            return;
        }
        var payload = command.Action == "summon"
            ? command with { Goal = raw }
            : command with { Body = raw };
        RequestLabmem(payload, openView: !fromInbox || _labmem is not null);
    }

    private void PersistLabmemCommandBar(LabmemView view)
    {
        var serialized = view.CommandBarSettings.Serialize();
        _settings = _settings with { LabmemCommandBar = serialized };
        _ = _settingsStore.Update(s => s with { LabmemCommandBar = serialized });
    }

    private (int Cols, int Rows, int TopRow, int OffsetX) CurrentLabmemViewport()
    {
        var mouse = _lastFrame?.Mouse;
        var cols = mouse?.ChatWidth > 0 ? mouse.ChatWidth : Math.Max(1, (_lastFrame?.Width ?? 80) - 1);
        var topRow = mouse?.TranscriptTopRow >= 0 ? mouse.TranscriptTopRow : 0;
        var rows = mouse is { TranscriptTopRow: >= 0, TranscriptBottomRow: >= 0 } && mouse.TranscriptBottomRow >= mouse.TranscriptTopRow
            ? mouse.TranscriptBottomRow - mouse.TranscriptTopRow + 1
            : Math.Max(1, _lastFrame?.Rows.Length ?? 24);
        var offsetX = mouse?.ChatOffsetX ?? 0;
        return (cols, rows, topRow, offsetX);
    }

    private (int GraphCols, int GraphRows) CurrentLabmemGraphSize(LabmemView view, int cols, int rows)
    {
        var (_, _, canvasTop, canvasRows, _) = view.ComputeBands(rows);
        var insp = view.ComputeInspectorRect(cols, rows);
        var wideInspector = insp.Width > 0 && insp.Left > cols / 3;
        var graphCols = wideInspector ? Math.Clamp(insp.Left - 1, 0, cols) : cols;
        var graphRows = !wideInspector && insp.Height > 0
            ? Math.Clamp(insp.Top - canvasTop, 0, canvasRows)
            : canvasRows;
        return (Math.Max(1, graphCols), Math.Max(1, graphRows));
    }

    private void LabmemMouse(MouseEvent mouse, MouseHit hit)
    {
        if (_labmem is not { } view) return;
        var (cols, rows, topRow, offsetX) = CurrentLabmemViewport();
        var (graphCols, graphRows) = CurrentLabmemGraphSize(view, cols, rows);

        var horiz = mouse.HorizontalWheel != 0
            ? mouse.HorizontalWheel
            : (mouse.Wheel != MouseWheel.None && (mouse.Shift || mouse.Alt)
                ? (mouse.Wheel == MouseWheel.Up ? -1 : 1)
                : 0);
        if (horiz != 0)
        {
            if (view.Pending != null || view.LifetimeIndex != null || view.BillOpen) return;
            var movedX = view.MoveSpatial(horiz, 0, expandOnRight: false);
            _labmem = movedX.Member?.Id == view.Member?.Id
                ? view.Pan(horiz * 6, 0, graphCols, graphRows)
                : movedX;
            return;
        }

        if (mouse.Wheel != MouseWheel.None)
        {
            var localRow = mouse.Row - topRow;
            var localCol = mouse.Column - offsetX;
            if (view.BillOpen || view.IsPointInScrollableCard(localRow, localCol, cols, rows))
            {
                _labmem = view.Scroll(mouse.Wheel == MouseWheel.Up ? -2 : 2, cols, rows);
                return;
            }
            if (view.Pending != null || view.LifetimeIndex != null)
            {
                LabmemKey(new('\0', mouse.Wheel == MouseWheel.Up ? ConsoleKey.UpArrow : ConsoleKey.DownArrow, false, false, false));
                return;
            }
            var dirY = mouse.Wheel == MouseWheel.Up ? -1 : 1;
            var movedY = view.MoveSpatial(0, dirY);
            _labmem = movedY.Member?.Id == view.Member?.Id
                ? view.Pan(0, dirY * 2, graphCols, graphRows)
                : movedY;
            return;
        }

        if (mouse.LeftClick && !mouse.Release && !mouse.Motion)
        {
            if (hit.Kind == MouseHitKind.ChatArea)
            {
                if (view.Pending is null && view.LifetimeIndex is null)
                {
                    _draggingLabmemCanvas = true;
                    _labmemCanvasDragged = false;
                    _labmemDragLastCol = mouse.Column;
                    _labmemDragLastRow = mouse.Row;
                }
                return;
            }
            if (hit.Action is { Length: > 0 } action)
            {
                ExecuteLabmemAction(action);
                return;
            }
        }

        if (mouse.IsLeftDrag && _draggingLabmemCanvas)
        {
            var dx = _labmemDragLastCol - mouse.Column;
            var dy = _labmemDragLastRow - mouse.Row;
            if (dx != 0 || dy != 0)
            {
                _labmemCanvasDragged = true;
                _labmemDragLastCol = mouse.Column;
                _labmemDragLastRow = mouse.Row;
                _labmem = view.Pan(dx, dy, graphCols, graphRows);
            }
            return;
        }

        if (mouse.IsLeftRelease && _draggingLabmemCanvas)
        {
            var dragged = _labmemCanvasDragged;
            _draggingLabmemCanvas = false;
            _labmemCanvasDragged = false;
            if (!dragged && view.Pending is null && view.LifetimeIndex is null)
                _labmem = view.Click("canvas-blank");
            return;
        }

        // DEC 1002 reports motion while dragging. A preview never changes the target of an action or the hook.
        if (view.Pending != null || view.LifetimeIndex != null || view.BillOpen || view.OpenMenu != null) return;
        if (mouse.IsLeftRelease) _labmem = view with { PreviewId = null };
        else if (mouse.Motion || mouse.IsRightClick)
        {
            var over = _lastFrame?.Mouse?.LabmemHits?.FirstOrDefault(h => h.Row == mouse.Row &&
                mouse.Column >= h.Start && mouse.Column < h.End).Action;
            var id = over != null && (over.StartsWith("member:", StringComparison.Ordinal) ||
                over.StartsWith("map:", StringComparison.Ordinal)) ? over[(over.IndexOf(':') + 1)..] : null;
            _labmem = view with { PreviewId = id };
        }
    }

    private void ExecuteLabmemAction(string action)
    {
        if (_labmem is not { } v) return;
        var (cols, rows, _, _) = CurrentLabmemViewport();

        switch (action)
        {
            case "bar:top":
                _labmem = v.WithCommandBar(new(LabmemCommandBarPlacement.Top, false));
                PersistLabmemCommandBar(_labmem);
                _status = "拓扑命令栏：位于顶部";
                return;
            case "bar:bottom":
                _labmem = v.WithCommandBar(new(LabmemCommandBarPlacement.Bottom, false));
                PersistLabmemCommandBar(_labmem);
                _status = "拓扑命令栏：位于底部";
                return;
            case "bar:hide":
                _labmem = v.WithCommandBar(new(v.BarPlacement, true));
                PersistLabmemCommandBar(_labmem);
                _status = "拓扑命令栏已隐藏（按 Ctrl+F1 恢复）";
                return;
            case "bar:show":
                _labmem = v.WithCommandBar(new(v.BarPlacement, false));
                PersistLabmemCommandBar(_labmem);
                _status = "拓扑命令栏已恢复";
                return;
            case "cmd:summon":
                LabmemKey(new('\0', ConsoleKey.N, false, false, false));
                return;
            case "cmd:lifetime":
                LabmemKey(new('\0', ConsoleKey.L, false, false, false));
                return;
            case "cmd:attach":
                LabmemKey(new('\0', ConsoleKey.A, false, false, false));
                return;
            case "cmd:delete":
                LabmemKey(new('\0', ConsoleKey.D, false, false, false));
                return;
            case "cmd:inbox":
                _labmem = v with { OpenMenu = null };
                OpenLabmemInboxSidebar();
                return;
            case "cmd:back":
                CloseLabmem();
                return;
            case "cmd:new-chat":
                LabmemKey(new('\0', ConsoleKey.F2, false, false, false));
                return;
            case "cmd:zoom-out":
                _labmem = v.ZoomBy(-1);
                return;
            case "cmd:zoom-in":
                _labmem = v.ZoomBy(1);
                return;
            case "cmd:zoom-fit":
                var (_, _, _, canvasRows, _) = v.ComputeBands(rows);
                _labmem = v.FitZoom(cols, canvasRows);
                return;
            case "cmd:refresh":
                LabmemKey(new('\0', ConsoleKey.R, false, false, false));
                return;
            case "cmd:bill":
                if (v.BillOpen) _labmem = v with { BillOpen = false, BillOffset = 0, OpenMenu = null };
                else LabmemKey(new('\0', ConsoleKey.B, false, false, false));
                return;
            case "cmd:bill-refresh":
                if (_job is null && v.Team is { } billTeam) RequestLabmem(new("bill", billTeam.Id));
                return;
            case "cmd:expand-all":
                _labmem = v.ExpandAllSubteams();
                return;
            case "cmd:collapse-all":
                _labmem = v.CollapseAllSubteams();
                return;
            case "cmd:follow":
                LabmemKey(new('\0', ConsoleKey.F, false, false, false));
                return;
            case "cmd:send":
                LabmemKey(new('\0', ConsoleKey.S, false, false, false));
                return;
            case "cmd:steer":
                LabmemKey(new('\0', ConsoleKey.T, false, false, false));
                return;
            case "cmd:propose":
                LabmemKey(new('\0', ConsoleKey.P, false, false, false));
                return;
            case "cmd:override-toggle":
                LabmemKey(new('\0', ConsoleKey.G, false, false, false));
                return;
            case "cmd:detach":
                LabmemKey(new('\0', ConsoleKey.U, false, false, false));
                return;
            case "cmd:retire":
                LabmemKey(new('\0', ConsoleKey.K, false, false, false));
                return;
            case "cmd:stop":
                LabmemKey(new('\0', ConsoleKey.X, false, false, false));
                return;
        }

        if (Enum.TryParse<ConsoleKey>(action, out var key))
            LabmemKey(new('\0', key, false, false, false));
        else
            _labmem = v.Click(action);
    }

    private void LabmemKey(ConsoleKeyInfo keyInfo)
    {
        if (_labmem is not { } v) return;
        var ctrl = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var shift = keyInfo.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var key = ResolveCommandKey(keyInfo);

        // Ctrl+F1 toggles command bar visibility (matches App Ctrl+F1).
        if (ctrl && !alt && key == ConsoleKey.F1)
        {
            ExecuteLabmemAction(v.BarHidden ? "bar:show" : "bar:hide");
            return;
        }
        // Alt+Left/Right switches teams cleanly (matching '[' / ']').
        if (alt && !ctrl && key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
        {
            _labmem = v.ClearConfirmation().Move(key == ConsoleKey.LeftArrow ? -1 : 1, teams: true);
            return;
        }
        if (ctrl || alt) return;

        var (cols, rows, _, _) = CurrentLabmemViewport();
        var (graphCols, graphRows) = CurrentLabmemGraphSize(v, cols, rows);
        var team = v.Team;
        var member = v.Member;
        var clear = v.ClearConfirmation();

        // F6 immediately toggles back to Chat.
        if (key == ConsoleKey.F6)
        {
            CloseLabmem();
            return;
        }

        // A deliberate refresh or team switch cancels the policy review before handling the key.
        if (v.EditingLifetime && (key == ConsoleKey.R || keyInfo.KeyChar is '[' or ']')) v = clear;
        if (v.LifetimeIndex != null)
        {
            _labmem = v.PickLifetime(key);
            return;
        }
        if (v.Pending != null)
        {
            if (key == ConsoleKey.Escape) _labmem = clear;
            // Reject queued keystrokes, clipped confirmations and clicks left over from another target.
            if (key == ConsoleKey.Y && _job == null && _lastFrame?.Mouse?.LabmemHits?.Any(h =>
                    ReferenceEquals(h.Confirmation, v.Pending)) == true)
            {
                _labmem = clear;
                if (v.ConfirmedAction(LabmemConversationId) is not { } command)
                    _labmem = clear with { Message = "确认目标已变更，未执行。" };
                else if (command.Action == "attach" && (_busy || _send != null))
                    _labmem = clear with { Message = "请等待当前会话空闲后再接入。" };
                else RequestLabmem(command);
            }
            return;
        }
        if (v.BillOpen)
        {
            var rect = v.ComputeBillRect(cols, rows);
            var page = Math.Max(1, rect.Height - 3);
            _labmem = key switch
            {
                ConsoleKey.B or ConsoleKey.Escape => clear with { BillOpen = false, BillOffset = 0 },
                ConsoleKey.UpArrow => clear.Scroll(-1, cols, rows),
                ConsoleKey.DownArrow => clear.Scroll(1, cols, rows),
                ConsoleKey.PageUp => clear.Scroll(-page, cols, rows),
                ConsoleKey.PageDown => clear.Scroll(page, cols, rows),
                ConsoleKey.Home => clear with { BillOffset = 0 },
                _ => clear
            };
            if (key == ConsoleKey.R && team != null && _job == null) RequestLabmem(new("bill", team.Id));
            return;
        }
        if (key == ConsoleKey.Escape)
        {
            var next = v.DismissTopOverlay(out var closed);
            if (closed)
            {
                _labmem = next;
                return;
            }
            CloseLabmem();
            return;
        }

        _labmem = clear;
        if (keyInfo.KeyChar == '[') { _labmem = clear.Move(-1, true); return; }
        if (keyInfo.KeyChar == ']') { _labmem = clear.Move(1, true); return; }
        if (keyInfo.KeyChar is '-' or '_') { _labmem = clear.ZoomBy(-1); return; }
        if (keyInfo.KeyChar is '+' or '=') { _labmem = clear.ZoomBy(1); return; }
        if (keyInfo.KeyChar == '0')
        {
            var (_, _, _, canvasRows, _) = clear.ComputeBands(rows);
            _labmem = clear.FitZoom(cols, canvasRows);
            return;
        }

        if (shift && key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
        {
            var dx = key == ConsoleKey.LeftArrow ? -6 : key == ConsoleKey.RightArrow ? 6 : 0;
            var dy = key == ConsoleKey.UpArrow ? -2 : key == ConsoleKey.DownArrow ? 2 : 0;
            _labmem = clear.Pan(dx, dy, graphCols, graphRows);
            return;
        }

        switch (key)
        {
            case ConsoleKey.UpArrow: _labmem = clear.MoveSpatial(0, -1); return;
            case ConsoleKey.DownArrow: _labmem = clear.MoveSpatial(0, 1); return;
            case ConsoleKey.LeftArrow: _labmem = clear.MoveSpatial(-1, 0); return;
            case ConsoleKey.RightArrow: _labmem = clear.MoveSpatial(1, 0, expandOnRight: true); return;
            case ConsoleKey.PageUp: _labmem = clear.Scroll(-4, cols, rows); return;
            case ConsoleKey.PageDown: _labmem = clear.Scroll(4, cols, rows); return;
            case ConsoleKey.Home when clear.InspectorOpen: _labmem = clear with { InspectorScroll = 0 }; return;
            case ConsoleKey.Tab or ConsoleKey.I:
                OpenLabmemInboxSidebar();
                return;
            case ConsoleKey.Spacebar when member != null:
                _labmem = clear.Click("fold:" + member.Id);
                return;
            case ConsoleKey.E:
                _labmem = clear.ExpandAllSubteams();
                return;
            case ConsoleKey.C:
                _labmem = clear.CollapseAllSubteams();
                return;
            case ConsoleKey.OemMinus or ConsoleKey.Subtract:
                _labmem = clear.ZoomBy(-1);
                return;
            case ConsoleKey.OemPlus or ConsoleKey.Add:
                _labmem = clear.ZoomBy(1);
                return;
            case ConsoleKey.D0 or ConsoleKey.NumPad0:
                var (_, _, _, fitRows, _) = clear.ComputeBands(rows);
                _labmem = clear.FitZoom(cols, fitRows);
                return;
            case ConsoleKey.B when team != null:
                _labmem = clear with { BillOpen = true, BillOffset = 0, InspectorOpen = false, OpenMenu = null };
                if (_active is IFuiExtensionSession { TeamClient: not null } && _job == null)
                    RequestLabmem(new("bill", team.Id));
                return;
            case ConsoleKey.Enter when member != null && !v.InspectorOpen:
                _labmem = clear.OpenInspector();
                return;
        }

        if (_job != null) return;
        switch (key)
        {
            case ConsoleKey.R: RequestLabmem(new("list")); break;
            case ConsoleKey.L when team != null:
            case ConsoleKey.A or ConsoleKey.D when team != null:
                _labmem = key == ConsoleKey.A && (_busy || _send != null)
                    ? clear with { Message = "请等待当前会话空闲后再接入。" }
                    : clear.PrepareAction(key, LabmemConversationId);
                break;
            case ConsoleKey.N:
                EditLabmem(new("summon", MemberId: _active.Id), "调集目标");
                break;
            case ConsoleKey.F2:
                FollowLabmem("");
                break;
            case ConsoleKey.F or ConsoleKey.Enter when member != null:
                FollowLabmem(member.Id);
                break;
            case ConsoleKey.S or ConsoleKey.T when team != null && member != null:
                EditLabmem(new(key == ConsoleKey.S ? "send" : "steer", team.Id, member.Id),
                    (key == ConsoleKey.S ? "发送给 " : "插话给 ") + TerminalText.SingleLine(member.Name));
                break;
            case ConsoleKey.P when team != null && member is { Workspace: "rw", State: not "ended", OperatorId: not null }:
                RequestLabmem(new("propose", team.Id, member.Id));
                break;
            case ConsoleKey.G when team != null && member is { State: not "ended" }:
                RequestLabmem(BuildHumanOverrideToggle(team.Id, member));
                break;
            case ConsoleKey.U when team != null && LabmemView.CanDetachMember(member):
                RequestLabmem(new("detach", team.Id, member!.Id));
                break;
            case ConsoleKey.K when team != null && member is { OperatorId: not null, State: not "ended" }:
                RequestLabmem(new("retire", team.Id, member.Id));
                break;
            case ConsoleKey.X when team != null && member != null:
                if (v.ConfirmStop) RequestLabmem(new("stop", team.Id, member.Id));
                else _labmem = clear with { ConfirmStop = true };
                break;
        }
    }

    private static TeamCommand BuildHumanOverrideToggle(string teamId, TeamMember member)
    {
        var widened = member.Policy?.Approval == Fumo.Kernel.ApprovalLevel.Full &&
            member.Workspace == "rw";
        var patch = widened
            ? new TeamPolicy(
                Approval: Fumo.Kernel.ApprovalLevel.Human,
                Effects: Fumo.Kernel.ToolEffect.Read | Fumo.Kernel.ToolEffect.Session)
            {
                Override = true,
                Workspace = "ro",
            }
            : new TeamPolicy(
                Approval: Fumo.Kernel.ApprovalLevel.Full,
                Effects: Fumo.Kernel.ToolEffect.All,
                Grants: Fumo.Kernel.AgentGrants.All,
                Edges: Fumo.Kernel.AgentEdges.All,
                Workspaces: Fumo.Kernel.MemberWorkspaceFlags.All,
                Enabled: true,
                AllowAttach: true,
                AllowMcp: true,
                AllowSkills: true,
                AllowScripts: true,
                AllowExtensions: true,
                ModelGrants: Fumo.Kernel.ModelGrant.All,
                AllowModelOverride: true)
            {
                Override = true,
                Workspace = "rw",
            };
        return new("policy", teamId, member.Id, Policy: patch);
    }

    private void FollowLabmem(string id)
    {
        if (id.Length != 0)
        {
            var index = _tabs.FindIndex(tab => tab.Session.Id == id);
            if (index >= 0)
            {
                _labmem = null;
                SwitchToTab(index);
                return;
            }
            // 操作者可能仍在等成员完成。另开标签跟随，不能要求它先空闲才能处理成员的审批。
            if (_active is IFuiTabSession)
            {
                _labmem = null;
                StartOpenTab(id);
                return;
            }
        }
        if (FuiCommands.Get(id.Length == 0 ? "new" : "resume") is not { } cmd || !CanRun(cmd, id)) return;
        _labmem = null;
        Run(cmd, id);
    }
}
