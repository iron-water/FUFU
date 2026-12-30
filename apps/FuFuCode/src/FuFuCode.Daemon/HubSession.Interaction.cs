using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主窗口沿用原有回合归属。授权手机通过快照同步待答交互，与本机共享首次应答。
/// 没有可答窗口时，原生工具等待交给 K1，其他非工具交互保留至应答或显式取消。
/// </summary>
internal sealed partial class HubSession
{
    internal const string BrowserExtensionClient = "browser-extension";

    private sealed record PendingDialog(
        ExtensionUiRequest? Request,
        HostDialog Dialog,
        TaskCompletionSource<PiExtensionUiResponse>? Completion = null);

    private sealed record Origin(string Client, string Text, HostDelivery Delivery);

    private readonly Dictionary<string, HostApproval> _approvals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _relayApprovals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingDialog> _dialogs = new(StringComparer.Ordinal);
    private readonly List<Origin> _origins = [];
    private SharedApprovalGate? _approvalGate;
    private IExtensionUiSession? _ui;
    private string? _turnOwner;
    private int _externalSubscribers;
    private int _mobileSubscribers;
    private int _mobileApprovers;

    public event Action? MobileUiChanged;

    // 手机发起的回合仍让宿主窗口协作。旧扩展不因没有匹配的宿主窗口而接管手机审批。
    private bool MobileTurnLocked => _turnOwner?.StartsWith(IBrowserSessionCommands.MobileClientPrefix, StringComparison.Ordinal) == true;
    bool IBrowserSessionCommands.IsMobileTurn { get { lock (_gate) return MobileTurnLocked; } }

    // 手机保活、可参与审批和浏览器扩展在线是三个独立条件。
    IDisposable IBrowserSessionCommands.SubscribeMobile(bool canApprove)
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            _mobileSubscribers++;
            if (canApprove) _mobileApprovers++;
        }
        return new Release(() =>
        {
            lock (_gate)
            {
                _mobileSubscribers--;
                if (canApprove)
                {
                    _mobileApprovers--;
                    if (_mobileApprovers == 0 && !_closed) RetargetLocked();
                }
            }
            _maybeIdle(this);
        });
    }

    IReadOnlyList<ExtensionUiRequest> IBrowserSessionCommands.ReadPendingMobileUi()
    {
        // 先在宿主锁外读聊天会话。仅投影宿主仍接受的交互，排除正在转交的旧代次和仅指向操作者的等待。
        var live = _ui?.PendingExtensionUiRequests ?? [];
        lock (_gate)
        {
            if (_closed) return [];
            var requests = live.Where(r => r.Method == "confirm" && _approvals.ContainsKey(DialogId(r))).ToList();
            requests.AddRange(_humanWaits.Values.Where(w => w.Approval && _approvals.ContainsKey(w.Id)).Select(w => w.Ticket.Request));
            requests.AddRange(_dialogs.Values.Where(d => d.Request is not null).Select(d => d.Request!));
            return requests.OrderBy(r => r.ReceivedAt).ToArray();
        }
    }

    private void AttachInteraction()
    {
        if (Session.Chat is not IExtensionUiSession ui) return;
        _ui = ui;
        _approvalGate = SharedApprovalRegistry.For(ui);
        _approvalGate.Requested += OnApprovalRequested;
        _approvalGate.Decided += OnApprovalDecided;
        ui.ExtensionUiRequestReceived += OnUiRequested;
        ui.ExtensionUiRequestClosed += OnUiClosed;
        lock (_gate)
        {
            foreach (var pending in _approvalGate.Pending) _approvals[pending.ApprovalId] = Map(pending, null);
            foreach (var request in ui.PendingExtensionUiRequests.Where(r => r.Method != "confirm"))
                _dialogs[DialogId(request)] = new(request, Map(request, null));
        }
        AttachHumanWaits();
    }

    private void DetachInteraction()
    {
        DetachHumanWaits();
        if (_approvalGate is not null)
        {
            _approvalGate.Requested -= OnApprovalRequested;
            _approvalGate.Decided -= OnApprovalDecided;
        }
        if (_ui is not null)
        {
            _ui.ExtensionUiRequestReceived -= OnUiRequested;
            _ui.ExtensionUiRequestClosed -= OnUiClosed;
        }
        TaskCompletionSource<bool>[] pendingRelays;
        TaskCompletionSource<PiExtensionUiResponse>[] pendingExtDialogs;
        lock (_gate)
        {
            pendingRelays = [.. _relayApprovals.Values];
            _relayApprovals.Clear();
            pendingExtDialogs = _dialogs.Values.Where(d => d.Completion is not null).Select(d => d.Completion!).ToArray();
            foreach (var id in _dialogs.Where(kv => kv.Value.Completion is not null).Select(kv => kv.Key).ToArray())
                _dialogs.Remove(id);
        }
        foreach (var tcs in pendingRelays)
            tcs.TrySetResult(false);
        foreach (var tcs in pendingExtDialogs)
            tcs.TrySetResult(PiExtensionUiResponse.Cancel());
    }

    public string? TurnOwner { get { lock (_gate) return _turnOwner; } }

    public string? OnlineTurnOwner { get { lock (_gate) return TargetLocked(); } }

    public Task<bool> RequestRelayConfirmAsync(string title, string message, CancellationToken cancellationToken) =>
        RequestConfirmCoreAsync("relay:", "external_browser_action", title, message, cancellationToken);

    public Task<bool> RequestExtensionConfirmAsync(string title, string message, CancellationToken cancellationToken) =>
        RequestConfirmCoreAsync("ext:", "extension", title, message, cancellationToken);

    private async Task<bool> RequestConfirmCoreAsync(string idPrefix, string toolName, string title, string message,
        CancellationToken cancellationToken)
    {
        var id = idPrefix + Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var argsJson = JsonSerializer.Serialize(new
        {
            title,
            message,
            toolName,
            allowSession = false,
        });
        lock (_gate)
        {
            if (_closed || _activity == SessionActivity.Cancelling || cancellationToken.IsCancellationRequested)
                return false;
            var approval = new HostApproval(id, id, toolName, argsJson, title, AllowSession: false, TargetLocked());
            _approvals[id] = approval;
            _relayApprovals[id] = tcs;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            using var reg = linked.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _relayApprovals.Remove(id);
                if (_approvals.Remove(id))
                    Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(new HostApprovalClosed(id, false, false, "cancelled", "审批已取消。")));
            }
            _maybeIdle(this);
        }
    }

    public async Task<PiExtensionUiResponse> RequestExtensionDialogAsync(string method, JsonElement payload,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (method is not ("select" or "input" or "editor"))
            return PiExtensionUiResponse.Cancel();
        var id = "ext:" + Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PiExtensionUiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closed || cancellationToken.IsCancellationRequested)
                return PiExtensionUiResponse.Cancel();
            var dialog = new HostDialog(id, method, payload.Clone(), DateTimeOffset.UtcNow, timeout, TargetLocked());
            _dialogs[id] = new PendingDialog(null, dialog, tcs);
            Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(dialog));
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
                linked.CancelAfter(timeout);
            using var reg = linked.Token.Register(() => tcs.TrySetResult(PiExtensionUiResponse.Cancel()));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_dialogs.Remove(id))
                    Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(id)));
            }
            _maybeIdle(this);
        }
    }

    private bool IsOwnerOnlineLocked(string owner) =>
        (string.Equals(owner, BrowserExtensionClient, StringComparison.Ordinal) && _externalSubscribers > 0) ||
        _subscribers.Any(s => s.Client == owner);

    /// <summary>持锁调用：记下一条被接受的发送，等它作为用户消息出现时确定回合归属。</summary>
    private void RecordOriginLocked(string client, string text, HostDelivery delivery) =>
        _origins.Add(new(client, text.Trim(), delivery));

    /// <summary>持锁调用：用户消息落定时按文本对上最早的那条发送；插话不改变回合归属。</summary>
    private void TrackTurnOwnerLocked(ChatMessage message)
    {
        var text = string.Concat(message.Blocks.OfType<TextBlock>().Select(b => b.Text)).Trim();
        var index = _origins.FindIndex(o => o.Text == text);
        if (index < 0) return;
        var origin = _origins[index];
        _origins.RemoveRange(0, index + 1);
        if (origin.Delivery != HostDelivery.Steer) _turnOwner = origin.Client;
    }

    /// <summary>持锁调用：发起回合的客户端在线就指向它，否则不指定。</summary>
    private string? TargetLocked() =>
        _turnOwner is { } owner && IsOwnerOnlineLocked(owner) ? owner : null;

    /// <summary>持锁调用：订阅者变化后，指向已离线客户端的待批项与交互改为发给全部订阅者。</summary>
    private void RetargetLocked()
    {
        foreach (var approval in _approvals.Values.ToArray())
        {
            if (TryTransferLocked(approval.ToolCallId))
            {
                // 原等待已由转交方接管。快照与断线补发都不能再把旧代审批交给同名窗口。
                _approvals.Remove(approval.ApprovalId);
                Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(
                    new HostApprovalClosed(approval.ApprovalId, false, false, "session", "审批已转交。")));
                continue;
            }
            if (approval.Target is not { } target || IsOwnerOnlineLocked(target)) continue;
            var open = approval with { Target = null };
            _approvals[open.ApprovalId] = open;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(open));
        }
        foreach (var (id, pending) in _dialogs.ToArray())
        {
            if (pending.Request is { } req && TryTransferLocked(req.Id, question: req.Method == "ask_user")) continue;
            if (pending.Dialog.Target is not { } target || IsOwnerOnlineLocked(target)) continue;
            var open = pending with { Dialog = pending.Dialog with { Target = null } };
            _dialogs[id] = open;
            Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(open.Dialog));
        }
    }

    private void OnApprovalRequested(SharedApprovalRequest request)
    {
        lock (_gate)
        {
            if (_closed || _activity == SessionActivity.Cancelling || TryTransferLocked(request.ToolCallId)) return;
            var approval = Map(request, TargetLocked());
            _approvals[approval.ApprovalId] = approval;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
        }
    }

    private void OnApprovalDecided(SharedApprovalResolution resolution)
    {
        lock (_gate)
        {
            if (_closed || !_approvals.Remove(resolution.ApprovalId)) return;
            Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(Map(resolution)));
        }
        _maybeIdle(this);
    }

    private void OnUiRequested(ExtensionUiRequest request)
    {
        // confirm 走审批通道；其余未知方法如实取消，不替用户编造答案。
        if (request.Method == "confirm") return;
        if (request.Method is not ("ask_user" or "select" or "input" or "editor"))
        {
            _ = DeclineAsync(request);
            return;
        }
        lock (_gate)
        {
            if (_closed || TryTransferLocked(request.Id, question: request.Method == "ask_user")) return;
            var pending = new PendingDialog(request, Map(request, TargetLocked()));
            _dialogs[pending.Dialog.DialogId] = pending;
            Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(pending.Dialog));
        }
    }

    private void OnUiClosed(ExtensionUiRequest request)
    {
        lock (_gate)
        {
            if (_closed || !_dialogs.Remove(DialogId(request))) return;
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(DialogId(request))));
        }
        _maybeIdle(this);
    }

    private async Task DeclineAsync(ExtensionUiRequest request)
    {
        string message;
        try
        {
            await _ui!.RespondToExtensionUiAsync(request, PiExtensionUiResponse.Cancel()).ConfigureAwait(false);
            message = $"不支持的交互请求已取消：{request.Method}";
        }
        catch (Exception error) { message = $"无法应答交互请求 {request.Method}：{error.Message}"; }
        Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice("error", message)));
    }

    internal (IReadOnlyList<HostApproval> Approvals, IReadOnlyList<HostDialog> Dialogs) PendingInteractionSnapshot()
    {
        lock (_gate)
            return (_approvals.Values.ToArray(), _dialogs.Values.Select(d => d.Dialog).ToArray());
    }

    public async Task<HostApprovalClosed> ApproveAsync(string client, string approvalId, string decision,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FindHumanWait(approvalId, approval: true) is { } wait)
            return await DecideHumanApprovalAsync(wait, client, decision, cancellationToken).ConfigureAwait(false);

        TaskCompletionSource<bool>? relayTcs = null;
        lock (_gate)
        {
            if (_relayApprovals.TryGetValue(approvalId, out var pendingRelay))
            {
                if (decision is not ("approve" or "deny")) throw new ArgumentException("只能批准本次操作或拒绝。");
                if (!pendingRelay.TrySetResult(decision == "approve")) throw new InvalidOperationException("审批已失效。");
                relayTcs = pendingRelay;
                _relayApprovals.Remove(approvalId);
                _approvals.Remove(approvalId);
            }
        }
        if (relayTcs is not null)
        {
            var approved = decision == "approve";
            var closed = new HostApprovalClosed(approvalId, approved, Accepted: true, Source: client, Message: null);
            lock (_gate)
            {
                if (!_closed) Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(closed));
            }
            _maybeIdle(this);
            return closed;
        }

        var gate = _approvalGate ?? throw new InvalidOperationException("该会话没有审批入口。");
        lock (_gate)
            if (!_approvals.ContainsKey(approvalId)) throw new InvalidOperationException("审批不存在或已失效。");
        var resolution = decision switch
        {
            "approve" => await gate.DecideAsync(approvalId, true, client, cancellationToken).ConfigureAwait(false),
            "deny" => await gate.DecideAsync(approvalId, false, client, cancellationToken).ConfigureAwait(false),
            "approve-session" => await gate.DecideForSessionAsync(approvalId, client, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException("决定必须是 approve / approve-session / deny。"),
        };
        if (!resolution.Accepted) throw new InvalidOperationException(resolution.Message ?? "审批已失效。");
        return Map(resolution);
    }

    public async Task RespondDialogAsync(HostDialogArgs args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FindHumanWait(args.DialogId, approval: false) is { } wait)
        {
            await RespondHumanDialogAsync(wait, args, cancellationToken).ConfigureAwait(false);
            return;
        }
        ExtensionUiRequest? request;
        TaskCompletionSource<PiExtensionUiResponse>? completion;
        lock (_gate)
        {
            if (!_dialogs.Remove(args.DialogId, out var pending)) throw new InvalidOperationException("交互请求不存在或已失效。");
            request = pending.Request;
            completion = pending.Completion;
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(
                args.DialogId, Answered: true, Cancelled: args.Kind == PiExtensionUiResponseKind.Cancelled)));
        }
        if (completion is not null)
        {
            completion.TrySetResult(args.ToResponse());
            _maybeIdle(this);
            return;
        }
        // The winner already consumed the dialog under the lock. A socket closing now must not orphan the waiter.
        await _ui!.RespondToExtensionUiAsync(request!, args.ToResponse(), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>持锁调用：停止或回合落定时，剩下的待答交互一律失效（审批由审批通道自己关闭）。</summary>
    private void CloseDialogsLocked()
    {
        foreach (var (id, pending) in _dialogs.ToArray())
        {
            if (_humanWaits.ContainsKey(id) || pending.Completion is not null) continue;
            _dialogs.Remove(id);
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(id)));
        }
        RestoreHumanWaitsLocked();
    }

    private static string DialogId(ExtensionUiRequest request) => $"{request.Generation:N}:{request.Id}";

    private static HostDialog Map(ExtensionUiRequest request, string? target) =>
        new(DialogId(request), request.Method, request.Payload.Clone(), request.ReceivedAt, request.Timeout, target);

    private static HostApproval Map(SharedApprovalRequest request, string? target) =>
        new(request.ApprovalId, request.ToolCallId, request.ToolName, request.ArgsJson, request.Summary, request.AllowSession,
            target);

    private static HostApprovalClosed Map(SharedApprovalResolution resolution) =>
        new(resolution.ApprovalId, resolution.Approved, resolution.Accepted, resolution.Source, resolution.Message);
}
