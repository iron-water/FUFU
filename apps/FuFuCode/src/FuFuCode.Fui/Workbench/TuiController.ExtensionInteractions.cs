using Fumo.Extensions;
using System.Collections.Concurrent;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private interface IPendingInteractionDialog
    {
        string Id { get; }
        FuiDialog CreateDialog();
        void FailClosed();
        void Cancel(CancellationToken ct);
    }

    private sealed class PendingInteractionDialog<T>(
        string id,
        Func<Action<T>, Action, FuiDialog> buildDialog,
        TaskCompletionSource<T> tcs,
        Action<string> onFinished) : IPendingInteractionDialog
    {
        private CancellationTokenRegistration _registration;
        public string Id => id;

        public void RegisterCancellation(CancellationToken ct, Action<string> onCancelRequested)
        {
            if (!ct.CanBeCanceled) return;
            _registration = ct.Register(() =>
            {
                onCancelRequested(id);
                Cancel(ct);
            });
        }

        public FuiDialog CreateDialog() =>
            buildDialog(CompleteWithValue, FailClosed);

        private void CompleteWithValue(T value)
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetResult(value);
        }

        public void FailClosed()
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetResult(default!);
        }

        public void Cancel(CancellationToken ct)
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetCanceled(ct);
        }
    }

    private sealed class ExtensionInteractionSink(TuiController controller) : FuiExtensionInteraction.ISink
    {
        public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct) =>
            controller.EnqueueInteractionSelectAsync(title, options, ct);

        public Task<bool> ConfirmAsync(string title, string message, CancellationToken ct) =>
            controller.EnqueueInteractionConfirmAsync(title, message, ct);

        public Task<string?> InputAsync(string title, string? placeholder, string? initialValue, CancellationToken ct) =>
            controller.EnqueueInteractionTextDialogAsync(title, placeholder, initialValue, multiline: false, ct);

        public Task<string?> EditAsync(string title, string? prefill, CancellationToken ct) =>
            controller.EnqueueInteractionTextDialogAsync(title, null, prefill, multiline: true, ct);

        public void Notify(string message, NoticeLevel level) =>
            controller.EnqueueInteractionNotice(message, level);

        public void SetStatus(string key, string? text) =>
            controller.EnqueueInteractionStatus(key, text);
    }

    private abstract record InteractionUiPendingEvent
    {
        public sealed record Sidebar(ITuiSession Owner, string ActionId) : InteractionUiPendingEvent;
        public sealed record SessionHostCommand(ITuiSession Owner, string ActionId, string? Argument) : InteractionUiPendingEvent;
        public sealed record Dialog(IPendingInteractionDialog Request) : InteractionUiPendingEvent;
        public sealed record DismissDialog(string Id) : InteractionUiPendingEvent;
        public sealed record Notice(string Message, NoticeLevel Level) : InteractionUiPendingEvent;
        public sealed record Status(string Key, string? Text) : InteractionUiPendingEvent;
    }

    private void ResetExtensionNavigation()
    {
        _extensionsFromSettings = false;
        _extensionDetailFromList = false;
        _extMcpFromSettings = false;
        _extMcpFromSessionMcp = false;
        _extMcpDetailFromProject = false;
        _extSkillDetailFromProject = false;
        _extScriptDetailFromProject = false;
    }

    private string? CurrentProjectPath() =>
        string.IsNullOrWhiteSpace(_active?.Project) ? null : _active.Project;

    private void AttachExtensionInteraction(ITuiSession session)
    {
        if (session is not IFuiExtensionSession extSession)
        {
            NormalizeActiveSidebarIds();
            return;
        }
        _extensionInteractionSink ??= new ExtensionInteractionSink(this);
        extSession.AttachExtensionInteraction(_extensionInteractionSink);

        _sidebarStateLease?.Dispose();
        _sidebarStateLease = extSession.AttachSidebarStateProvider(new TuiSidebarStateProvider(this));
        _sessionHostLease?.Dispose();
        _sessionHostLease = extSession.AttachSessionHostService(new TuiSessionHostService(this));

        var registry = extSession.Extensions.SidebarPanels;
        if (!ReferenceEquals(_subscribedSidebarRegistry, registry))
        {
            if (_subscribedSidebarRegistry is not null)
                _subscribedSidebarRegistry.Changed -= OnSidebarRegistryChanged;
            _subscribedSidebarRegistry = registry;
            _subscribedSidebarRegistry.Changed += OnSidebarRegistryChanged;
        }
        NormalizeActiveSidebarIds();
    }

    private void DetachExtensionInteraction(ITuiSession session)
    {
        if (_extensionInteractionSink is { } sink && session is IFuiExtensionSession extSession)
            extSession.DetachExtensionInteraction(sink);
        _sidebarStateLease?.Dispose();
        _sidebarStateLease = null;
        _sessionHostLease?.Dispose();
        _sessionHostLease = null;
        if (_subscribedSidebarRegistry is not null)
        {
            _subscribedSidebarRegistry.Changed -= OnSidebarRegistryChanged;
            _subscribedSidebarRegistry = null;
        }
    }

    private void OnSidebarRegistryChanged()
    {
        NormalizeActiveSidebarIds();
        Dirty = true;
        _wake?.Invoke();
    }

    private Task<string?> EnqueueInteractionSelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct)
    {
        var opts = (options ?? []).Where(o => o is not null).Select(o => new FuiDialogOption(o, o)).ToArray();
        if (opts.Length == 0) return Task.FromResult<string?>(null);

        return EnqueueInteractionDialogAsync<string?>((dialogId, complete, cancel) => new FuiDialog(
            dialogId,
            string.IsNullOrWhiteSpace(title) ? "选择" : title,
            [FuiDialogField.Radio("choice", "", opts, 0)],
            [new("ok", "确定", Primary: true), new("cancel", "取消")],
            footerHint: "↑↓ 选择 · Enter 确定 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "ok")
                    complete(dlg.FindField("choice")?.SelectedOptionValue);
                else
                    cancel();
            },
            onCancel: _ => cancel()), ct);
    }

    private Task<bool> EnqueueInteractionConfirmAsync(string title, string message, CancellationToken ct) =>
        EnqueueInteractionDialogAsync<bool>((dialogId, complete, cancel) =>
        {
            var fields = string.IsNullOrWhiteSpace(message)
                ? Array.Empty<FuiDialogField>()
                : [FuiDialogField.Note("msg", message)];
            return new FuiDialog(
                dialogId,
                string.IsNullOrWhiteSpace(title) ? "确认" : title,
                fields,
                [new("confirm", "确认", Primary: true), new("cancel", "取消")],
                footerHint: "Tab 切换 · Enter 确认 · Esc 取消",
                onSubmit: (btn, _) => complete(btn == "confirm"),
                onCancel: _ => cancel());
        }, ct);

    private Task<string?> EnqueueInteractionTextDialogAsync(
        string title,
        string? placeholder,
        string? initialValue,
        bool multiline,
        CancellationToken ct) =>
        EnqueueInteractionDialogAsync<string?>((dialogId, complete, cancel) =>
        {
            var effectiveTitle = string.IsNullOrWhiteSpace(title) ? (multiline ? "编辑" : "输入") : title;
            return new FuiDialog(
                dialogId,
                effectiveTitle,
                [FuiDialogField.TextInput("value", effectiveTitle, initialValue ?? "", placeholder ?? "", multiline: multiline)],
                [new("ok", "确定", Primary: true), new("cancel", "取消")],
                footerHint: multiline ? "Enter 换行 · Ctrl+Enter 确定 · Esc 取消" : "Enter 确定 · Esc 取消",
                onSubmit: (btn, dlg) =>
                {
                    if (btn == "ok")
                        complete(dlg.FindField("value")?.TextValue ?? "");
                    else
                        cancel();
                },
                onCancel: _ => cancel());
        }, ct);

    private Task<T> EnqueueInteractionDialogAsync<T>(
        Func<string, Action<T>, Action, FuiDialog> buildDialog,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogId = ExtensionInteractionDialogPrefix + Guid.NewGuid().ToString("N");
        PendingInteractionDialog<T> pending;

        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed)
                return Task.FromResult(default(T)!);

            pending = new PendingInteractionDialog<T>(
                dialogId,
                (complete, cancel) => buildDialog(dialogId, complete, cancel),
                tcs,
                id =>
                {
                    lock (_interactionDialogGate) _liveInteractionDialogs.Remove(id);
                });

            _liveInteractionDialogs[dialogId] = pending;
        }

        pending.RegisterCancellation(ct, id =>
        {
            _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.DismissDialog(id));
            _wake?.Invoke();
        });

        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Dialog(pending));
        _wake?.Invoke();
        return tcs.Task;
    }

    private void EnqueueInteractionNotice(string message, NoticeLevel level)
    {
        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed) return;
        }
        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Notice(message, level));
        _wake?.Invoke();
    }

    private void EnqueueInteractionStatus(string key, string? text)
    {
        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed) return;
        }
        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Status(key, text));
        _wake?.Invoke();
    }

    private void DrainExtensionUiEvents()
    {
        while (_pendingInteractionUi.TryDequeue(out var ev))
        {
            Dirty = true;
            switch (ev)
            {
                case InteractionUiPendingEvent.Sidebar sidebar:
                    if (ReferenceEquals(_active, sidebar.Owner) && _approvals.Count == 0 && _dialog is null && _inlineEdit is null)
                        ActivateSidebarBodyAction(sidebar.ActionId);
                    break;
                case InteractionUiPendingEvent.SessionHostCommand sessionCmd:
                    if (ReferenceEquals(_active, sessionCmd.Owner) && _approvals.Count == 0 && _dialog is null && _inlineEdit is null &&
                        FuiCommands.Get(sessionCmd.ActionId) is { } cmd && CanRun(cmd, sessionCmd.Argument ?? ""))
                    {
                        _sidePanelFocused = false;
                        _rightPanelFocused = false;
                        Run(cmd, sessionCmd.Argument ?? "");
                    }
                    break;
                case InteractionUiPendingEvent.Notice notice:
                    var noticeKind = notice.Level == NoticeLevel.Error ? "error" : "info";
                    var noticeText = notice.Level == NoticeLevel.Warning ? "[警告] " + notice.Message : notice.Message;
                    AppendLine(noticeKind, noticeText);
                    if (!ShouldPreserveTranscriptViewport)
                    {
                        _scroll = 0;
                        MarkUserScrollChanged();
                    }
                    break;

                case InteractionUiPendingEvent.Status status:
                    var clean = string.IsNullOrWhiteSpace(status.Text) ? null : TerminalText.SingleLine(status.Text).Trim();
                    if (string.IsNullOrEmpty(clean))
                        _extensionStatuses.Remove(status.Key);
                    else
                        _extensionStatuses[status.Key] = clean;
                    break;

                case InteractionUiPendingEvent.Dialog dlg:
                    _pendingInteractionDialogs.Enqueue(dlg.Request);
                    TryPumpPendingInteractionDialog();
                    break;

                case InteractionUiPendingEvent.DismissDialog dismiss:
                    DismissPendingInteractionDialog(dismiss.Id);
                    break;
            }
        }
    }

    private void TryPumpPendingInteractionDialog()
    {
        if (_dialog is not null || _approvals.Count != 0) return;
        while (_pendingInteractionDialogs.Count > 0)
        {
            var next = _pendingInteractionDialogs.Dequeue();
            bool stillLive;
            lock (_interactionDialogGate) stillLive = _liveInteractionDialogs.ContainsKey(next.Id);
            if (!stillLive) continue;
            OpenDialog(next.CreateDialog());
            return;
        }
    }

    private void DismissPendingInteractionDialog(string id)
    {
        if (_dialog is { } current && string.Equals(current.Id, id, StringComparison.Ordinal))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            TryPumpPendingExtensionDialog();
            Dirty = true;
            return;
        }
        if (_pendingInteractionDialogs.Count == 0) return;
        var kept = _pendingInteractionDialogs.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToArray();
        _pendingInteractionDialogs.Clear();
        foreach (var item in kept) _pendingInteractionDialogs.Enqueue(item);
    }

    private void FailClosedPendingInteractionDialogs(bool markDisposed = false)
    {
        IPendingInteractionDialog[] toFail;
        lock (_interactionDialogGate)
        {
            if (markDisposed) _extensionInteractionDisposed = true;
            toFail = _liveInteractionDialogs.Values.ToArray();
            _liveInteractionDialogs.Clear();
        }
        _pendingInteractionDialogs.Clear();
        while (_pendingInteractionUi.TryDequeue(out var ev))
        {
            if (ev is InteractionUiPendingEvent.Dialog d)
                d.Request.FailClosed();
        }
        foreach (var item in toFail)
            item.FailClosed();
        if (_dialog is { } current && current.Id.StartsWith(ExtensionInteractionDialogPrefix, StringComparison.Ordinal))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
        }
    }
}
