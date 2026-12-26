using Fumo.Extensions;
using System.Collections.Concurrent;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string ExtensionInteractionDialogPrefix = "extension-ui:";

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
}
