using System.Collections.Concurrent;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string ExtensionInteractionDialogPrefix = "extension-ui:";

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

    private readonly ConcurrentQueue<InteractionUiPendingEvent> _pendingInteractionUi = new();
    private readonly Queue<IPendingInteractionDialog> _pendingInteractionDialogs = new();
    private readonly Dictionary<string, IPendingInteractionDialog> _liveInteractionDialogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extensionStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _interactionDialogGate = new();
    private ExtensionInteractionSink? _extensionInteractionSink;
    private IDisposable? _sidebarStateLease;
    private IDisposable? _sessionHostLease;
    private ISidebarPanelRegistry? _subscribedSidebarRegistry;
    private bool _extensionInteractionDisposed;

    private string? _selectedExtensionId;
    private string? _selectedExtensionPanelId;
    private ExtensionSettingField? _pendingExtensionSettingField;
    private string? _pendingExtensionSettingKey;
    private bool _extensionsFromSettings;
    private bool _extensionDetailFromList;
    private bool _extMcpFromSettings;
    private bool _extMcpFromSessionMcp;
    private bool _extMcpDetailFromProject;
    private bool _extSkillDetailFromProject;
    private bool _extScriptDetailFromProject;
    private string? _selectedMcpScope;
    private string? _selectedMcpName;
    private FuFuCode.Core.Backend.StaticSkillEntry? _selectedSkillEntry;
    private FuFuCode.Core.Backend.StaticScriptEntry? _selectedScriptEntry;
    private FuFuCode.Core.Backend.StaticLockEntry? _selectedLockEntry;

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

    private void Extensions(string argument)
    {
        var trimmed = argument.Trim();
        if (_active is not IFuiExtensionSession extSession)
        {
            if (trimmed.Length == 0 || !IsExtensionCommandVerb(trimmed))
            {
                _extensionsFromSettings = false;
                OpenEmptyPanel("extensions", FuiExtensionsWorkbench.Title, FuiExtensionsWorkbench.EmptyUnavailable,
                    FuiOverlayKind.Extensions, FuiExtensionsWorkbench.ListFooter);
            }
            else
                Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        if (trimmed.Length == 0)
        {
            OpenExtensionsPicker(extSession, fromSettings: false);
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";

        switch (verb)
        {
            case "rescan":
                Begin("extensions", async ct =>
                {
                    var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                        extSession, verb, "", ct).ConfigureAwait(false);
                    var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                    return new Result(Action: new(notice), Runtime: catalog);
                });
                return;

            case "enable" or "disable" or "lock" or "unlock" or "reset" or "retry" or "info":
                if (rest.Length == 0)
                {
                    Error($"用法：/extensions {verb} <扩展 ID>");
                    return;
                }
                if (verb == "info")
                {
                    OpenExtensionDetailById(extSession, rest, fromList: false);
                    return;
                }
                Begin("extensions", async ct =>
                {
                    var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                        extSession, verb, rest, ct).ConfigureAwait(false);
                    var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                    return new Result(Action: new(notice), Runtime: catalog);
                });
                return;

            case "list":
                OpenExtensionsPicker(extSession, query: rest, fromSettings: false);
                return;

            default:
                OpenExtensionsPicker(extSession, query: trimmed, fromSettings: false);
                return;
        }
    }

    private static bool IsExtensionCommandVerb(string trimmed)
    {
        var sep = trimmed.IndexOfAny([' ', '\t']);
        var verb = (sep < 0 ? trimmed : trimmed[..sep]).ToLowerInvariant();
        return verb is "enable" or "disable" or "lock" or "unlock" or "reset" or "retry" or "rescan" or "info";
    }

    private void OpenExtensionsPicker(
        IFuiExtensionSession extSession,
        string query = "",
        string? selectedValue = null,
        bool fromSettings = false)
    {
        _extensionsFromSettings = fromSettings;
        var title = fromSettings
            ? FuiStaticCapabilitiesWorkbench.InstalledSettingsTitle
            : FuiExtensionsWorkbench.Title;
        var footer = fromSettings
            ? FuiExtensionsWorkbench.ListFooter
            : FuiExtensionsWorkbench.ListFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
        Begin("extensions", _ =>
        {
            var choices = FuiExtensionsWorkbench.BuildListChoices(extSession);
            return Task.FromResult(new Result(
                Choices: choices,
                Title: title,
                Query: query,
                SelectedValue: selectedValue,
                Message: FuiExtensionsWorkbench.EmptyExtensions,
                Footer: footer,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenExtensionsFromSettings()
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            _extensionsFromSettings = true;
            OpenEmptyPanel("extensions", FuiStaticCapabilitiesWorkbench.InstalledSettingsTitle,
                FuiExtensionsWorkbench.EmptyUnavailable, FuiOverlayKind.Extensions, "Esc 返回");
            return;
        }
        OpenExtensionsPicker(extSession, fromSettings: true);
    }

    private void ToggleExtensionEnabledInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null || _active is not IFuiExtensionSession extSession) return;
        if (choice.Value.StartsWith("scan-error:", StringComparison.Ordinal)) return;
        var entry = FuiExtensionsWorkbench.InspectOne(extSession, choice.Value);
        if (entry is null) return;
        ExecuteExtensionListVerbAsync(extSession, entry.IsEnabled ? "disable" : "enable", entry.Id,
            _picker?.View.Query ?? "");
    }

    private void ToggleExtensionLockInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null || _active is not IFuiExtensionSession extSession) return;
        if (choice.Value.StartsWith("scan-error:", StringComparison.Ordinal)) return;
        var entry = FuiExtensionsWorkbench.InspectOne(extSession, choice.Value);
        if (entry is null) return;
        ExecuteExtensionListVerbAsync(extSession, entry.IsLocked ? "unlock" : "lock", entry.Id,
            _picker?.View.Query ?? "");
    }

    private void RescanExtensionsFromPicker()
    {
        if (_job is not null || _active is not IFuiExtensionSession extSession) return;
        var selected = _picker?.Current?.Value;
        var query = _picker?.View.Query ?? "";
        var fromSettings = _extensionsFromSettings;
        var title = fromSettings
            ? FuiStaticCapabilitiesWorkbench.InstalledSettingsTitle
            : FuiExtensionsWorkbench.Title;
        var footer = fromSettings
            ? FuiExtensionsWorkbench.ListFooter
            : FuiExtensionsWorkbench.ListFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
        Begin("extensions", async ct =>
        {
            var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession, "rescan", "", ct)
                .ConfigureAwait(false);
            var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
            return new Result(
                Action: new(notice),
                Choices: FuiExtensionsWorkbench.BuildListChoices(extSession),
                Title: title,
                Query: query,
                SelectedValue: selected,
                Message: FuiExtensionsWorkbench.EmptyExtensions,
                Footer: footer,
                PanelKind: FuiOverlayKind.Extensions,
                Runtime: catalog);
        }, cancellable: true);
    }

    private void ExecuteExtensionListVerbAsync(
        IFuiExtensionSession extSession,
        string verb,
        string extensionId,
        string query)
    {
        var fromSettings = _extensionsFromSettings;
        var title = fromSettings
            ? FuiStaticCapabilitiesWorkbench.InstalledSettingsTitle
            : FuiExtensionsWorkbench.Title;
        var footer = fromSettings
            ? FuiExtensionsWorkbench.ListFooter
            : FuiExtensionsWorkbench.ListFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
        Begin("extensions", async ct =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                    extSession, verb, extensionId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.GetBaseException().Message;
            }
            var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
            return new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiExtensionsWorkbench.BuildListChoices(extSession),
                Title: title,
                Query: query,
                SelectedValue: extensionId,
                Message: FuiExtensionsWorkbench.EmptyExtensions,
                Footer: footer,
                PanelKind: FuiOverlayKind.Extensions,
                Runtime: catalog,
                Error: error);
        });
    }

    private void OpenExtensionDetailById(
        IFuiExtensionSession extSession,
        string rawId,
        string? selectedValue = null,
        bool? fromList = null)
    {
        if (fromList is { } flag) _extensionDetailFromList = flag;
        Begin("extension-detail", _ =>
        {
            var id = FuiExtensionsWorkbench.ResolveExtensionId(extSession.Extensions, rawId);
            var entry = FuiExtensionsWorkbench.InspectOne(extSession, id)!;
            _selectedExtensionId = entry.Id;
            return Task.FromResult(new Result(
                Choices: FuiExtensionsWorkbench.BuildDetailChoices(entry),
                Title: $"{entry.Manifest.Name} · {entry.Id}",
                SelectedValue: selectedValue,
                Footer: FuiExtensionsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenExtensionPanel(
        IFuiExtensionSession extSession,
        string extensionId,
        string panelId,
        string? selectedValue = null)
    {
        Begin("extension-panel", _ =>
        {
            var entry = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)
                ?? throw new ArgumentException($"未知扩展 '{extensionId}'。");
            var panel = entry.Panels.FirstOrDefault(p =>
                    string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"扩展 '{extensionId}' 未注册数据面板 '{panelId}'。");
            _selectedExtensionId = entry.Id;
            _selectedExtensionPanelId = panel.PanelId;
            var choices = FuiExtensionsWorkbench.BuildPanelChoices(entry, panel, out var snapshot);
            var title = string.IsNullOrWhiteSpace(snapshot.Title) ? panel.Title : snapshot.Title;
            return Task.FromResult(new Result(
                Choices: choices,
                Title: $"{entry.Manifest.Name} · {title}",
                SelectedValue: selectedValue,
                Footer: FuiExtensionsWorkbench.PanelFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptExtensionListChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }
        if (choice.Value.StartsWith("scan-error:", StringComparison.Ordinal))
        {
            Error(choice.Detail ?? choice.Label);
            return;
        }
        OpenExtensionDetailById(extSession, choice.Value, fromList: true);
    }

    private void AcceptExtensionDetailChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession || string.IsNullOrWhiteSpace(_selectedExtensionId))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }
        var extensionId = _selectedExtensionId;

        if (choice.Value == "back")
        {
            OpenExtensionsPicker(extSession, selectedValue: extensionId, fromSettings: _extensionsFromSettings);
            return;
        }

        if (choice.Value is "info" or "error")
        {
            Info(choice.Detail ?? choice.Label);
            OpenExtensionDetailById(extSession, extensionId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var verb = choice.Value["action:".Length..];
            Begin("extension-detail", async ct =>
            {
                var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                    extSession, verb, extensionId, ct).ConfigureAwait(false);
                var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                var updated = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)!;
                return new Result(
                    Action: new(notice),
                    Choices: FuiExtensionsWorkbench.BuildDetailChoices(updated),
                    Title: $"{updated.Manifest.Name} · {updated.Id}",
                    Footer: FuiExtensionsWorkbench.DetailFooter,
                    PanelKind: FuiOverlayKind.Extensions,
                    Runtime: catalog);
            });
            return;
        }

        if (choice.Value.StartsWith("panel:", StringComparison.Ordinal))
        {
            var panelId = choice.Value["panel:".Length..];
            OpenExtensionPanel(extSession, extensionId, panelId);
            return;
        }

        if (choice.Value.StartsWith("setting:", StringComparison.Ordinal))
        {
            var entry = FuiExtensionsWorkbench.InspectOne(extSession, extensionId);
            if (entry is null || !FuiExtensionsWorkbench.TryFindSetting(entry, choice.Value, out var section, out var field))
            {
                Error("设置项已失效。");
                OpenExtensionDetailById(extSession, extensionId);
                return;
            }
            ActivateExtensionSettingField(extSession, entry, section, field, choice.Value);
        }
    }

    private void ActivateExtensionSettingField(
        IFuiExtensionSession extSession,
        FuiExtensionsWorkbench.ExtensionEntry entry,
        ExtensionSettingsSection section,
        ExtensionSettingField field,
        string settingChoiceKey)
    {
        var extensionId = entry.Id;
        var current = FuiExtensionsWorkbench.ReadSettingRaw(field, out _);

        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
                var next = FuiExtensionsWorkbench.IsTruthy(current) ? "false" : "true";
                WriteExtensionSettingAsync(extSession, extensionId, settingChoiceKey, field, next);
                return;

            case ExtensionSettingKind.Choice:
                if (field.Choices is null || field.Choices.Count == 0)
                {
                    Error($"设置项 '{field.Label}' 未声明可选项。");
                    OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey);
                    return;
                }
                _pendingExtensionSettingField = field;
                _pendingExtensionSettingKey = settingChoiceKey;
                var choices = field.Choices.Select(opt =>
                {
                    var isCurrent = string.Equals(opt, current, StringComparison.OrdinalIgnoreCase);
                    return new FuiChoice(
                        opt,
                        (isCurrent ? "● " : "○ ") + opt,
                        isCurrent ? "当前" : null);
                }).ToArray();
                OpenPicker(
                    "extension-setting-choice",
                    $"{entry.Manifest.Name} · {field.Label}",
                    choices,
                    options: new(PreserveOrder: true, Footer: FuiExtensionsWorkbench.ChoiceFooter, Kind: FuiOverlayKind.Extensions),
                    selectedValue: field.Choices.FirstOrDefault(o => string.Equals(o, current, StringComparison.OrdinalIgnoreCase)));
                return;

            case ExtensionSettingKind.Number:
            case ExtensionSettingKind.Text:
                OpenExtensionSettingInputDialog(extSession, entry, section, field, settingChoiceKey, current);
                return;
        }
    }

    private void OpenExtensionSettingInputDialog(
        IFuiExtensionSession extSession,
        FuiExtensionsWorkbench.ExtensionEntry entry,
        ExtensionSettingsSection section,
        ExtensionSettingField field,
        string settingChoiceKey,
        string currentValue)
    {
        var extensionId = entry.Id;
        var fields = new List<FuiDialogField>(2);
        var range = field.Kind == ExtensionSettingKind.Number ? FuiExtensionsWorkbench.FormatRange(field) : "";
        if (range.Length > 0)
            fields.Add(FuiDialogField.Note("meta", $"{section.Namespace}.{field.Key} · {range}"));
        fields.Add(FuiDialogField.TextInput(
            "value",
            field.Label,
            currentValue,
            placeholder: range,
            multiline: false));

        OpenDialog(new FuiDialog(
            "dialog:extension-setting",
            $"{entry.Manifest.Name} · {field.Label}",
            fields,
            [new("ok", "保存", Primary: true), new("cancel", "取消")],
            footerHint: "Enter 保存 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn != "ok")
                {
                    OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey);
                    return;
                }
                var raw = dlg.FindField("value")?.TextValue ?? "";
                WriteExtensionSettingAsync(extSession, extensionId, settingChoiceKey, field, raw);
            },
            onCancel: _ => OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey)));
    }

    private void AcceptExtensionSettingChoice(FuiChoice choice)
    {
        var field = _pendingExtensionSettingField;
        var settingKey = _pendingExtensionSettingKey;
        var extensionId = _selectedExtensionId;
        _pendingExtensionSettingField = null;
        _pendingExtensionSettingKey = null;

        if (_active is not IFuiExtensionSession extSession || field is null ||
            string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(settingKey))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, choice.Value);
    }

    private bool AdjustExtensionSettingInline(string settingKey, int direction)
    {
        if (_job is not null || _active is not IFuiExtensionSession extSession || string.IsNullOrWhiteSpace(_selectedExtensionId))
            return false;
        var extensionId = _selectedExtensionId;
        var entry = FuiExtensionsWorkbench.InspectOne(extSession, extensionId);
        if (entry is null || !FuiExtensionsWorkbench.TryFindSetting(entry, settingKey, out _, out var field))
            return false;

        var current = FuiExtensionsWorkbench.ReadSettingRaw(field, out _);
        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
                var curBool = FuiExtensionsWorkbench.IsTruthy(current);
                var targetBool = direction == 0 ? !curBool : direction > 0;
                if (targetBool == curBool && direction != 0) return true;
                ClosePicker();
                WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, targetBool ? "true" : "false");
                return true;

            case ExtensionSettingKind.Choice when field.Choices is { Count: > 0 } choices:
                var idx = -1;
                for (var i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i], current, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx < 0) idx = 0;
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + choices.Count) % choices.Count;
                ClosePicker();
                WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, choices[nextIdx]);
                return true;

            default:
                return false;
        }
    }

    private void WriteExtensionSettingAsync(
        IFuiExtensionSession extSession,
        string extensionId,
        string settingChoiceKey,
        ExtensionSettingField field,
        string rawValue)
    {
        Begin("extension-detail", async ct =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var validated = FuiExtensionsWorkbench.ValidateSettingValue(field, rawValue);
                await field.WriteValueAsync(validated, ct).ConfigureAwait(false);
                notice = $"{field.Label}：{FuiExtensionsWorkbench.ReadSettingDisplay(field)}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.GetBaseException().Message;
            }
            var updated = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)!;
            return new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiExtensionsWorkbench.BuildDetailChoices(updated),
                Title: $"{updated.Manifest.Name} · {updated.Id}",
                SelectedValue: settingChoiceKey,
                Footer: FuiExtensionsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions,
                Error: error);
        });
    }

    private void AcceptExtensionPanelChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession ||
            string.IsNullOrWhiteSpace(_selectedExtensionId) ||
            string.IsNullOrWhiteSpace(_selectedExtensionPanelId))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        var extensionId = _selectedExtensionId;
        var panelId = _selectedExtensionPanelId;

        if (choice.Value == "back")
        {
            OpenExtensionDetailById(extSession, extensionId, selectedValue: "panel:" + panelId);
            return;
        }

        if (choice.Value == "refresh")
        {
            OpenExtensionPanel(extSession, extensionId, panelId, selectedValue: "refresh");
            return;
        }

        if (choice.Value.StartsWith("metric:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("row:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenExtensionPanel(extSession, extensionId, panelId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var actionId = choice.Value["action:".Length..];
            Begin("extension-panel", async ct =>
            {
                var entry = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)
                    ?? throw new ArgumentException($"未知扩展 '{extensionId}'。");
                var panel = entry.Panels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"扩展 '{extensionId}' 未注册数据面板 '{panelId}'。");
                var snapshot = panel.BuildSnapshot();
                var action = snapshot.Actions.FirstOrDefault(a =>
                        string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"面板动作 '{actionId}' 已不存在。");

                string? notice = null;
                string? error = null;
                try
                {
                    var output = await action.ExecuteAsync(ct).ConfigureAwait(false);
                    notice = string.IsNullOrWhiteSpace(output)
                        ? $"{action.Label} · 已执行"
                        : $"{action.Label}\n{output}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex.GetBaseException().Message;
                }

                var refreshedEntry = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)!;
                var refreshedPanel = refreshedEntry.Panels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase)) ?? panel;
                var nextChoices = FuiExtensionsWorkbench.BuildPanelChoices(refreshedEntry, refreshedPanel, out var nextSnapshot);
                var title = string.IsNullOrWhiteSpace(nextSnapshot.Title) ? refreshedPanel.Title : nextSnapshot.Title;
                return new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: nextChoices,
                    Title: $"{refreshedEntry.Manifest.Name} · {title}",
                    SelectedValue: choice.Value,
                    Footer: FuiExtensionsWorkbench.PanelFooter,
                    PanelKind: FuiOverlayKind.Extensions,
                    Error: error);
            });
        }
    }

    private async Task<FuiRuntimeCatalog?> ReadCurrentRuntimeCatalogAsync(CancellationToken ct)
    {
        if (_active is not IFuiRuntimeCatalogSource source)
            return null;
        return await source.ReadRuntimeCatalogAsync(ct).ConfigureAwait(false);
    }

    // --- 静态扩展能力（MCP / 技能 / 脚本 / 当前项目配置）---

    private void OpenStaticMcpPicker(
        bool fromSettings = true,
        bool returnToSessionMcp = false,
        string? selectedValue = null,
        string query = "")
    {
        _extMcpFromSettings = fromSettings;
        _extMcpFromSessionMcp = returnToSessionMcp;
        var footer = fromSettings || returnToSessionMcp
            ? FuiStaticCapabilitiesWorkbench.McpFooter
            : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
        Begin("ext-mcp", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: footer,
                PanelKind: FuiOverlayKind.Mcp));
        }, cancellable: true);
    }

    private void ToggleStaticMcpInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null) return;
        var query = _picker?.View.Query ?? "";
        if (choice.Value == "toggle:trust-project-config")
        {
            ToggleMcpTrustProjectConfig(query);
            return;
        }
        if (choice.Value.StartsWith("mcp:global:", StringComparison.Ordinal))
        {
            var name = choice.Value["mcp:global:".Length..];
            ToggleMcpServerAndRefresh("global", name, fromProject: false, returnToDetail: false, query);
        }
    }

    private void AcceptStaticMcpChoice(FuiChoice choice)
    {
        var query = "";
        if (choice.Value == "toggle:trust-project-config")
        {
            ToggleMcpTrustProjectConfig(query);
            return;
        }
        if (choice.Value == "action:edit-global-mcp")
        {
            OpenConfigFileSafely("global");
            OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, choice.Value);
            return;
        }
        if (choice.Value.StartsWith("error:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            if (choice.Value.StartsWith("error:", StringComparison.Ordinal))
                Error(choice.Detail ?? choice.Label);
            else
                Info(choice.Detail ?? choice.Label);
            OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, choice.Value);
            return;
        }
        if (choice.Value.StartsWith("mcp:global:", StringComparison.Ordinal))
        {
            OpenStaticMcpDetail("global", choice.Value["mcp:global:".Length..], fromProject: false);
        }
    }

    private void ToggleMcpTrustProjectConfig(string query)
    {
        var fromSettings = _extMcpFromSettings;
        var fromSessionMcp = _extMcpFromSessionMcp;
        Begin("ext-mcp", _ =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var before = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
                var next = !before.TrustProjectConfig;
                FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetMcpTrustProjectConfig(next);
                notice = $"信任项目级 MCP 配置：{(next ? "开" : "关")}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                error = ex.GetBaseException().Message;
            }
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            var footer = fromSettings || fromSessionMcp
                ? FuiStaticCapabilitiesWorkbench.McpFooter
                : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
            return Task.FromResult(new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: "toggle:trust-project-config",
                Footer: footer,
                PanelKind: FuiOverlayKind.Mcp,
                Error: error));
        });
    }

    private void OpenStaticMcpDetail(string scope, string name, bool fromProject, string? selectedValue = null)
    {
        _selectedMcpScope = scope;
        _selectedMcpName = name;
        _extMcpDetailFromProject = fromProject;
        var projectPath = fromProject ? CurrentProjectPath() : null;
        var dataRoot = EffectiveDataRoot();
        var backLabel = fromProject ? "当前项目配置" : "MCP 服务器";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.McpTitle;
        Begin("ext-mcp-detail", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
            var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                ? snap.ProjectServers
                : snap.GlobalServers;
            var server = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"未找到 MCP 服务器：{name}");
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildMcpDetailChoices(server, snap, backLabel),
                Title: $"{parentTitle} › {server.Name}",
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Mcp));
        }, cancellable: true);
    }

    private void AcceptStaticMcpDetailChoice(FuiChoice choice)
    {
        var scope = _selectedMcpScope ?? "global";
        var name = _selectedMcpName;
        var fromProject = _extMcpDetailFromProject;
        if (string.IsNullOrWhiteSpace(name))
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp);
            return;
        }
        if (choice.Value == "back")
        {
            var key = $"mcp:{scope}:{name}";
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, selectedValue: key);
            return;
        }
        if (choice.Value == "action:toggle")
        {
            ToggleMcpServerAndRefresh(scope, name, fromProject, returnToDetail: true, query: "");
            return;
        }
        if (choice.Value == "action:edit-file")
        {
            OpenConfigFileSafely(scope);
            OpenStaticMcpDetail(scope, name, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticMcpDetail(scope, name, fromProject, selectedValue: choice.Value);
        }
    }

    private void ToggleMcpServerAndRefresh(string scope, string name, bool fromProject, bool returnToDetail, string query)
    {
        var projectPath = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) ? CurrentProjectPath() : null;
        var dataRoot = EffectiveDataRoot();
        var jobId = returnToDetail ? "ext-mcp-detail" : fromProject ? "ext-project" : "ext-mcp";
        var backLabel = fromProject ? "当前项目配置" : "MCP 服务器";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.McpTitle;
        Begin(jobId, _ =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var before = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
                var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                    ? before.ProjectServers
                    : before.GlobalServers;
                var current = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                if (current is null)
                    error = $"未找到 MCP 服务器：{name}";
                else
                {
                    var nextEnabled = !current.Enabled;
                    var ok = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetMcpServerEnabled(
                        scope, name, nextEnabled, projectPath);
                    if (ok) notice = $"MCP 服务器 {name}：{(nextEnabled ? "已启用" : "已停用")}";
                    else error = $"未能更新 MCP 服务器 {name}（请检查配置文件 servers 对象）。";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                error = ex.GetBaseException().Message;
            }

            if (returnToDetail)
            {
                var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
                var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                    ? snap.ProjectServers
                    : snap.GlobalServers;
                var updated = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"未找到 MCP 服务器：{name}");
                return Task.FromResult(new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: FuiStaticCapabilitiesWorkbench.BuildMcpDetailChoices(updated, snap, backLabel),
                    Title: $"{parentTitle} › {updated.Name}",
                    SelectedValue: "action:toggle",
                    Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                    PanelKind: FuiOverlayKind.Mcp,
                    Error: error));
            }
            if (fromProject && projectPath is not null && !string.IsNullOrWhiteSpace(dataRoot))
            {
                var projSnap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
                return Task.FromResult(new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(projSnap),
                    Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                    Query: query,
                    SelectedValue: $"mcp:{scope}:{name}",
                    Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                    PanelKind: FuiOverlayKind.Extensions,
                    Error: error));
            }
            var globalFooter = _extMcpFromSettings || _extMcpFromSessionMcp
                ? FuiStaticCapabilitiesWorkbench.McpFooter
                : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
            var globalSnap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            return Task.FromResult(new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(globalSnap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: $"mcp:{scope}:{name}",
                Footer: globalFooter,
                PanelKind: FuiOverlayKind.Mcp,
                Error: error));
        });
    }

    private void OpenStaticSkillsPicker(string? selectedValue = null, string query = "")
    {
        Begin("ext-skills", _ =>
        {
            var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildSkillsChoices(skills),
                Title: FuiStaticCapabilitiesWorkbench.SkillsTitle,
                Query: query,
                SelectedValue: selectedValue,
                Message: "未发现全局、兼容目录或内置技能。",
                Footer: FuiStaticCapabilitiesWorkbench.SkillsFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptStaticSkillsChoice(FuiChoice choice)
    {
        Begin("ext-skill-detail", _ =>
        {
            var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
            var skill = skills.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.SkillChoiceKey(s), choice.Value, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("技能条目已变化，请按 F5 刷新。");
            _selectedSkillEntry = skill;
            _extSkillDetailFromProject = false;
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildSkillDetailChoices(skill, "技能"),
                Title: $"{FuiStaticCapabilitiesWorkbench.SkillsTitle} › {skill.Name}",
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenStaticSkillDetail(FuFuCode.Core.Backend.StaticSkillEntry skill, bool fromProject, string? selectedValue = null)
    {
        _selectedSkillEntry = skill;
        _extSkillDetailFromProject = fromProject;
        var backLabel = fromProject ? "当前项目配置" : "技能";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.SkillsTitle;
        OpenPicker("ext-skill-detail", $"{parentTitle} › {skill.Name}",
            FuiStaticCapabilitiesWorkbench.BuildSkillDetailChoices(skill, backLabel),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptStaticSkillDetailChoice(FuiChoice choice)
    {
        var skill = _selectedSkillEntry;
        var fromProject = _extSkillDetailFromProject;
        if (skill is null)
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticSkillsPicker();
            return;
        }
        if (choice.Value == "back")
        {
            var key = FuiStaticCapabilitiesWorkbench.SkillChoiceKey(skill);
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticSkillsPicker(selectedValue: key);
            return;
        }
        if (choice.Value == "action:open-file" && !string.IsNullOrWhiteSpace(skill.SkillFilePath))
        {
            OpenTargetAndReport(skill.SkillFilePath, isDirectory: false);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value == "action:open-dir")
        {
            OpenTargetAndReport(skill.Directory, isDirectory: true);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("info:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("preview:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
        }
    }

    private void OpenStaticScriptsPicker(string? selectedValue = null, string query = "")
    {
        var dataRoot = EffectiveDataRoot();
        Begin("ext-scripts", _ =>
        {
            if (string.IsNullOrWhiteSpace(dataRoot))
            {
                return Task.FromResult(new Result(
                    Choices: FuiStaticCapabilitiesWorkbench.BuildScriptsChoices([], null),
                    Title: FuiStaticCapabilitiesWorkbench.ScriptsTitle,
                    Query: query,
                    SelectedValue: selectedValue,
                    Footer: FuiStaticCapabilitiesWorkbench.ScriptsFooter,
                    PanelKind: FuiOverlayKind.Extensions));
            }
            var scriptsDir = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalScriptsDirectory(dataRoot);
            var scripts = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadScripts(projectPath: null, dataRoot);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildScriptsChoices(scripts, scriptsDir),
                Title: FuiStaticCapabilitiesWorkbench.ScriptsTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.ScriptsFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptStaticScriptsChoice(FuiChoice choice)
    {
        if (choice.Value == "action:open-dir")
        {
            var dataRoot = EffectiveDataRoot();
            if (string.IsNullOrWhiteSpace(dataRoot))
                Error("未连接数据根，无法定位全局脚本目录。");
            else
                OpenTargetAndReport(FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalScriptsDirectory(dataRoot), isDirectory: true);
            OpenStaticScriptsPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticScriptsPicker(selectedValue: choice.Value);
            return;
        }
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            Error("未连接数据根，无法读取脚本详情。");
            OpenStaticScriptsPicker();
            return;
        }
        Begin("ext-script-detail", _ =>
        {
            var scripts = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadScripts(projectPath: null, root);
            var script = scripts.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(s), choice.Value, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("脚本条目已变化，请按 F5 刷新。");
            _selectedScriptEntry = script;
            _extScriptDetailFromProject = false;
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildScriptDetailChoices(script, "脚本与工具"),
                Title: $"{FuiStaticCapabilitiesWorkbench.ScriptsTitle} › {script.Name}",
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenStaticScriptDetail(FuFuCode.Core.Backend.StaticScriptEntry script, bool fromProject, string? selectedValue = null)
    {
        _selectedScriptEntry = script;
        _extScriptDetailFromProject = fromProject;
        var backLabel = fromProject ? "当前项目配置" : "脚本与工具";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.ScriptsTitle;
        OpenPicker("ext-script-detail", $"{parentTitle} › {script.Name}",
            FuiStaticCapabilitiesWorkbench.BuildScriptDetailChoices(script, backLabel),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptStaticScriptDetailChoice(FuiChoice choice)
    {
        var script = _selectedScriptEntry;
        var fromProject = _extScriptDetailFromProject;
        if (script is null)
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticScriptsPicker();
            return;
        }
        if (choice.Value == "back")
        {
            var key = FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(script);
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticScriptsPicker(selectedValue: key);
            return;
        }
        if (choice.Value == "action:open-manifest")
        {
            OpenTargetAndReport(script.ManifestPath, isDirectory: false);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value == "action:open-dir")
        {
            OpenTargetAndReport(script.Directory, isDirectory: true);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
        }
    }

    private void OpenProjectCapabilitiesPicker(string? selectedValue = null, string query = "")
    {
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            OpenEmptyPanel("ext-project", FuiStaticCapabilitiesWorkbench.ProjectTitle,
                "当前没有打开项目。", FuiOverlayKind.Extensions, "Esc 返回");
            return;
        }
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            OpenEmptyPanel("ext-project", FuiStaticCapabilitiesWorkbench.ProjectTitle,
                "未连接数据根，无法读取项目信任与权限锁。", FuiOverlayKind.Extensions, "Esc 返回");
            return;
        }
        Begin("ext-project", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void ToggleProjectItemInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null) return;
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot)) return;
        var query = _picker?.View.Query ?? "";
        if (choice.Value.StartsWith("trust:", StringComparison.Ordinal) &&
            Enum.TryParse<FuFuCode.Core.ProjectTrustDecision>(choice.Value["trust:".Length..], ignoreCase: true, out var decision))
        {
            var trust = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProjectTrust(projectPath, dataRoot);
            ClosePicker(preserveNavigation: true);
            ConfirmStaticProjectTrust(trust, decision, query);
            return;
        }
        if (choice.Value.StartsWith("mcp:project:", StringComparison.Ordinal))
        {
            ToggleMcpServerAndRefresh("project", choice.Value["mcp:project:".Length..], fromProject: true, returnToDetail: false, query);
        }
    }

    private void AcceptProjectCapabilitiesChoice(FuiChoice choice)
    {
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot))
        {
            OpenProjectCapabilitiesPicker();
            return;
        }
        if (choice.Value.StartsWith("trust:", StringComparison.Ordinal) &&
            Enum.TryParse<FuFuCode.Core.ProjectTrustDecision>(choice.Value["trust:".Length..], ignoreCase: true, out var decision))
        {
            var trust = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProjectTrust(projectPath, dataRoot);
            ConfirmStaticProjectTrust(trust, decision, query: "");
            return;
        }
        if (choice.Value == "action:edit-project-mcp")
        {
            OpenConfigFileSafely("project");
            OpenProjectCapabilitiesPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("error:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            if (choice.Value.StartsWith("error:", StringComparison.Ordinal))
                Error(choice.Detail ?? choice.Label);
            else
                Info(choice.Detail ?? choice.Label);
            OpenProjectCapabilitiesPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("mcp:project:", StringComparison.Ordinal))
        {
            OpenStaticMcpDetail("project", choice.Value["mcp:project:".Length..], fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("skill:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var skill = snap.Skills.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.SkillChoiceKey(s), choice.Value, StringComparison.Ordinal));
            if (skill is null) { Error("技能条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenStaticSkillDetail(skill, fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("script:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var script = snap.Scripts.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(s), choice.Value, StringComparison.Ordinal));
            if (script is null) { Error("脚本条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenStaticScriptDetail(script, fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("lock:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var lockEntry = snap.ProjectLocks.FirstOrDefault(l => string.Equals(FuiStaticCapabilitiesWorkbench.LockChoiceKey(l), choice.Value, StringComparison.Ordinal));
            if (lockEntry is null) { Error("权限锁条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenProjectLockDetail(lockEntry);
        }
    }

    private void ConfirmStaticProjectTrust(
        FuFuCode.Core.ProjectTrustStatus trust,
        FuFuCode.Core.ProjectTrustDecision decision,
        string query)
    {
        var projectPath = trust.ProjectPath;
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(dataRoot)) return;
        OpenDialog(new FuiDialog(
            "capability:confirm",
            FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision),
            [FuiDialogField.Note("details", FuiRuntimeCatalogWorkbench.TrustDetail(trust))],
            [new("confirm", "确认"), new("cancel", "取消", Primary: true)],
            footerHint: "Tab 选择 · Enter 确认 · Esc 取消",
            onSubmit: (button, _) =>
            {
                if (button != "confirm")
                {
                    OpenProjectCapabilitiesPicker(selectedValue: "trust:" + decision, query: query);
                    return;
                }
                Begin("ext-project", _ =>
                {
                    string? notice = null;
                    string? error = null;
                    try
                    {
                        var updated = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetProjectTrust(projectPath, dataRoot, decision);
                        notice = $"项目信任 · {FuiRuntimeCatalogWorkbench.TrustStatusLabel(updated.Decision)} · {updated.ProjectPath}";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                    {
                        error = ex.GetBaseException().Message;
                    }
                    var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
                    return Task.FromResult(new Result(
                        Action: notice is null ? null : new(notice),
                        Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(snap),
                        Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                        Query: query,
                        Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                        PanelKind: FuiOverlayKind.Extensions,
                        Error: error));
                });
            },
            onCancel: _ => OpenProjectCapabilitiesPicker(selectedValue: "trust:" + decision, query: query)));
    }

    private void OpenProjectLockDetail(FuFuCode.Core.Backend.StaticLockEntry lockEntry, string? selectedValue = null)
    {
        _selectedLockEntry = lockEntry;
        OpenPicker("ext-lock-detail", $"{FuiStaticCapabilitiesWorkbench.ProjectTitle} › {lockEntry.Key}",
            FuiStaticCapabilitiesWorkbench.BuildLockDetailChoices(lockEntry, "当前项目配置"),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptProjectLockDetailChoice(FuiChoice choice)
    {
        var lockEntry = _selectedLockEntry;
        if (lockEntry is null || choice.Value == "back")
        {
            OpenProjectCapabilitiesPicker(selectedValue: lockEntry is null ? null : FuiStaticCapabilitiesWorkbench.LockChoiceKey(lockEntry));
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenProjectLockDetail(lockEntry, selectedValue: choice.Value);
        }
    }

    private void OpenConfigFileSafely(string scope)
    {
        try
        {
            string anchor;
            string path;
            string initial;
            if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
            {
                var projectPath = CurrentProjectPath();
                if (string.IsNullOrWhiteSpace(projectPath))
                {
                    Error("当前没有打开项目，无法打开项目级 mcp.json。");
                    return;
                }
                anchor = Path.GetFullPath(projectPath);
                path = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ProjectMcpPath(anchor);
                initial = FuiStaticCapabilitiesWorkbench.InitialProjectMcpJson;
            }
            else
            {
                anchor = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ResolveUserHome();
                path = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalMcpPath(anchor);
                initial = FuiStaticCapabilitiesWorkbench.InitialGlobalMcpJson;
            }
            FuFuCode.Core.Backend.StaticCapabilitiesCatalog.EnsureConfigFileExists(anchor, path, initial);
            OpenTargetAndReport(path, isDirectory: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Error($"准备配置文件失败：{ex.GetBaseException().Message}");
        }
    }

    private void OpenTargetAndReport(string fullPath, bool isDirectory)
    {
        var result = FuiStaticCapabilitiesWorkbench.OpenTargetSafely(fullPath, isDirectory);
        if (result.Success)
        {
            Info(result.Message);
            return;
        }
        var copied = _clipboard.CopyText(fullPath);
        Info(result.Message + (copied.Success ? "\n（路径已复制）" : ""));
    }
}
