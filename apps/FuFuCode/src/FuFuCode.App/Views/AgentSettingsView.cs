using Fumo.Kernel;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>设置 → 智能体（二级页：执行与环境 agent.runtime / 审批与模型授权 agent.grants）。</summary>
public sealed class AgentSettingsView : UserControl
{
    public static readonly StyledProperty<string> PageProperty =
        AvaloniaProperty.Register<AgentSettingsView, string>(nameof(Page), SettingsSections.Agent);

    public string Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    private AgentSettingsViewModel? _model;
    private bool _syncing;
    private readonly ComboBox _shell = new() { MinWidth = 190 };
    private readonly TextBlock _status = SettingsLayout.Note(string.Empty, warning: true);
    private readonly StackPanel _body = new() { Spacing = 0 };
    private readonly List<Action> _refreshActions = [];

    public AgentSettingsView()
    {
        AutomationProperties.SetAutomationId(_shell, "agent-fumo-shell");
        _status.IsVisible = false;
        _shell.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _shell.SelectedItem is AgentSettingsViewModel.ShellOption option)
                _model?.SetShell(option.Id);
        };

        Content = _body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as AgentSettingsViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            RebuildOrSync();
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == PageProperty) RebuildOrSync();
            else if (args.Property == IsVisibleProperty && IsVisible) _model?.Refresh();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => RebuildOrSync();

    private void RebuildOrSync()
    {
        if (_model is null)
        {
            _body.Children.Clear();
            return;
        }
        BuildPage();
        Sync();
    }

    private void BuildPage()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            _body.Children.Clear();
            _refreshActions.Clear();

            switch (Page)
            {
                case "agent.runtime":
                    BuildRuntimePage();
                    break;
                case "agent.grants":
                    BuildGrantsPage();
                    break;
                default:
                    BuildOverviewPage();
                    break;
            }
            _body.Children.Add(_status);
        }
        finally { _syncing = false; }
    }

    private void BuildOverviewPage()
    {
        if (_model is null) return;
        var rows = new Control[]
        {
            SettingsLayout.ChevronRow("执行与环境", null, () => _model.Navigate?.Invoke("agent.runtime"), "Terminal"),
            SettingsLayout.ChevronRow("审批与模型授权", null, () => _model.Navigate?.Invoke("agent.grants"), "ShieldCheckmark"),
        };
        _body.Children.Add(SettingsLayout.GroupHeader("智能体", first: true));
        _body.Children.Add(SettingsLayout.Group(rows));
    }

    private void BuildRuntimePage()
    {
        if (_model is null) return;
        var locks = _model.PermissionLocks;
        var entries = CapabilityRegistry.EntriesForPage(SettingsSections.Agent);

        var shellEntry = entries.FirstOrDefault(e => e.Key == "fumo.shell");
        var shellRow = SettingsLayout.Row(shellEntry?.Title ?? "命令解释器", " ", _shell, shellEntry?.Ui?.Icon ?? "Terminal");
        var effText = shellRow.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
        AutomationProperties.SetAutomationId(effText, "agent-fumo-shell-effective");
        if (shellEntry is not null && locks is not null)
        {
            var shellLock = SettingsLockControl.Create(
                shellEntry, locks, () => JsonSerializer.SerializeToElement(_model.SelectedShellId),
                msg => _model.ReportError(msg), Sync, "agent-lock-fumo.shell");
            AppendInline(shellRow, shellLock);
            _refreshActions.Add(() => SettingsLockControl.Refresh(shellLock, shellEntry, locks));
        }
        _refreshActions.Add(() => effText.Text = _model.EffectiveShellText);

        var fumoControls = new List<Control> { shellRow };
        foreach (var entry in entries.Where(e => e.Ui?.Group == "执行与环境" && e.Key != "fumo.shell"))
        {
            var binding = CreateFumoBinding(entry, locks);
            if (binding is null) continue;
            var rendered = SettingsEntryRenderer.Render(binding);
            fumoControls.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

        var reset = Button("恢复默认", () => _model.ResetRuntime(), "agent-runtime-reset");
        fumoControls.Add(SettingsLayout.Row("恢复默认设置", null, reset, "ArrowUndo"));

        _body.Children.Add(SettingsLayout.GroupHeader("执行与环境", first: true));
        _body.Children.Add(SettingsLayout.Group(fumoControls.ToArray()));
    }

    private void BuildGrantsPage()
    {
        if (_model is null) return;
        var locks = _model.PermissionLocks;
        var entries = CapabilityRegistry.EntriesForPage(SettingsSections.Agent);

        var sessionControls = new List<Control>();
        if (CapabilityRegistry.TryResolve(SettingKeys.FumoDefaultApproval, out var defaultApprovalEntry))
        {
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                defaultApprovalEntry,
                ReadValue: () => _model.SelectedDefaultApproval,
                WriteValue: v => _model.SetDefaultApproval(v?.ToString() ?? "Full"),
                Locks: locks,
                ControlAutomationId: "agent-default-approval",
                LockAutomationId: "agent-lock-default-approval",
                OnError: msg => _model.ReportError(msg),
                AfterChange: Sync));
            sessionControls.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

        foreach (var (key, autoId, icon) in new[]
                 {
                     (CapabilityRegistry.SessionApproval, "agent-lock-session.approval", "ShieldCheckmark"),
                     (CapabilityRegistry.SessionPlan, "agent-lock-session.plan", "Sparkle"),
                     (CapabilityRegistry.SessionDirectories, "agent-lock-session.directories", "Folder"),
                 })
        {
            if (locks is null || !CapabilityRegistry.TryResolve(key, out var def)) continue;
            var lockBtn = SettingsLockControl.Create(def, locks, null, msg => _model.ReportError(msg), Sync, autoId);
            sessionControls.Add(SettingsLayout.Row(def.Title, null, lockBtn, icon));
            _refreshActions.Add(() => SettingsLockControl.Refresh(lockBtn, def, locks));
        }

        if (sessionControls.Count > 0)
        {
            _body.Children.Add(SettingsLayout.GroupHeader("默认审批与会话锁", first: true));
            _body.Children.Add(SettingsLayout.Group(sessionControls.ToArray()));
        }

        if (!_model.IsPolicyAvailable) return;

        var p = _model.Policy;
        var grantRows = new List<Control>();
        foreach (var pair in ModelAuthority.Labels)
        {
            var key = "fumo.model-grant." + pair.Key.ToString().ToLowerInvariant();
            var def = entries.FirstOrDefault(e => e.Key == key);
            if (def is null) continue;
            var autoId = "agent-grant-" + pair.Key;
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                def,
                ReadValue: () => _model.Policy.ModelGrants.HasFlag(pair.Key),
                WriteValue: v =>
                {
                    var enabled = v is true;
                    _model.SavePolicy(x => x with { ModelGrants = enabled ? x.ModelGrants | pair.Key : x.ModelGrants & ~pair.Key });
                },
                Locks: locks,
                ControlAutomationId: autoId,
                LockAutomationId: autoId + "-lock",
                OnError: msg => _model.ReportError(msg),
                AfterChange: Sync));
            grantRows.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

        _body.Children.Add(SettingsLayout.GroupHeader("模型授权"));
        _body.Children.Add(SettingsLayout.Group(grantRows.ToArray()));

        var projRows = new List<Control>();
        var projectInput = new TextBox
        {
            PlaceholderText = "项目完整路径",
            MinWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(projectInput, "agent-project-grant-path");
        var addProjectBtn = Button("添加", () =>
        {
            if (_model.AddProjectModelGrant(projectInput.Text ?? "")) projectInput.Text = "";
        }, "agent-add-project-grant");
        projRows.Add(Panel(Actions(projectInput, addProjectBtn)));

        foreach (var entry in p.ProjectModelGrants.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var projPath = entry.Key;
            var projGrants = entry.Value;
            var checks = new List<Control>();
            foreach (var label in ModelAuthority.Labels)
            {
                var flag = label.Key;
                var cb = new CheckBox { Content = label.Value, IsChecked = projGrants.HasFlag(flag) };
                cb.IsCheckedChanged += (_, _) =>
                {
                    if (!_syncing) _model.UpdateProjectModelGrant(projPath, flag, cb.IsChecked == true);
                };
                checks.Add(cb);
            }
            projRows.Add(Panel(
                SettingsLayout.Row(projPath, null, TrashButton(() => _model.RemoveProjectModelGrant(projPath), "删除 " + projPath), "Folder"),
                Actions(checks.ToArray())));
        }

        projRows.Add(SettingsLayout.Row("恢复默认授权", null,
            Button("恢复默认", () => _model.ResetModelGrants(), "agent-grants-reset"), "ArrowUndo"));

        _body.Children.Add(SettingsLayout.GroupHeader("按项目覆写"));
        _body.Children.Add(SettingsLayout.Group(projRows.ToArray()));
    }

    private void Sync()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_shell.ItemsSource, _model.ShellOptions)) _shell.ItemsSource = _model.ShellOptions;
            _shell.SelectedItem = _model.ShellOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedShellId, StringComparison.OrdinalIgnoreCase));
            _status.Text = _model.Status ?? string.Empty;
            _status.IsVisible = _model.HasError;
            IsEnabled = _model.IsAvailable;
            foreach (var refresh in _refreshActions) refresh();
        }
        finally { _syncing = false; }
    }

    private SettingEntryBinding? CreateFumoBinding(RegistryEntry entry, IPermissionLocks? locks)
    {
        if (_model is null) return null;
        return new SettingEntryBinding(
            entry,
            ReadValue: () => entry.Key switch
            {
                "fumo.shell-profile" => _model.Current.LoadShellProfile,
                "fumo.command-timeout" => _model.Current.CommandTimeoutSeconds,
                "fumo.allow-command-timeout-override" => _model.Current.AllowCommandTimeoutOverride,
                "fumo.native-web-search" => _model.Current.NativeWebSearch,
                SettingKeys.FumoCheckpoints => _model.SelectedCheckpointsMode,
                "fumo.project-doc-max-chars" => _model.Current.ProjectDocMaxChars,
                "fumo.rules-max-chars" => _model.Current.RulesMaxChars,
                SettingKeys.FumoAdditionalDirInstructions => _model.Current.LoadAdditionalDirectoryInstructions,
                _ => null,
            },
            WriteValue: v =>
            {
                switch (entry.Key)
                {
                    case "fumo.shell-profile": _model.SetLoadProfile(v is true); break;
                    case "fumo.command-timeout": _model.SetCommandTimeout(Convert.ToInt32(v)); break;
                    case "fumo.allow-command-timeout-override": _model.SetAllowCommandTimeoutOverride(v is true); break;
                    case "fumo.native-web-search": _model.SetNativeWebSearch(v is true); break;
                    case SettingKeys.FumoCheckpoints: _model.SetCheckpoints(v?.ToString() ?? FumoSettings.CheckpointsAuto); break;
                    case "fumo.project-doc-max-chars": _model.SetProjectDocMaxChars(Convert.ToInt32(v)); break;
                    case "fumo.rules-max-chars": _model.SetRulesMaxChars(Convert.ToInt32(v)); break;
                    case SettingKeys.FumoAdditionalDirInstructions: _model.SetLoadAdditionalDirectoryInstructions(v is true); break;
                }
            },
            Locks: locks,
            ControlAutomationId: "agent-" + entry.Key,
            LockAutomationId: "agent-lock-" + entry.Key,
            OnError: msg => _model.ReportError(msg),
            AfterChange: Sync);
    }

    private static void AppendInline(Border row, Control control)
    {
        if (row.Child is not Grid grid) return;
        var hostBorder = grid.Children.OfType<Border>().FirstOrDefault();
        if (hostBorder is null) return;
        if (hostBorder.Child is StackPanel stack && stack.Orientation == Orientation.Horizontal)
        {
            stack.Children.Add(control);
            return;
        }
        var existing = hostBorder.Child;
        hostBorder.Child = null;
        var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (existing is not null) wrap.Children.Add(existing);
        wrap.Children.Add(control);
        hostBorder.Child = wrap;
    }

    private static Button Button(string text, Action action, string? id = null)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, text);
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button TrashButton(Action action, string accessibleName)
    {
        var icon = new PathIcon { Width = 14, Height = 14 };
        IconResources.Apply(icon, "Icon.Trash");
        var btn = new Button
        {
            Width = 28,
            Height = 28,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(4),
            Content = icon,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Classes.Add("iconButton");
        btn.Classes.Add("subtle");
        ToolTip.SetTip(btn, "删除");
        AutomationProperties.SetName(btn, accessibleName);
        btn.Click += (_, _) => action();
        return btn;
    }

    private static WrapPanel Actions(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var c in controls) wrap.Children.Add(c);
        return wrap;
    }

    private static Border Panel(params Control[] controls)
    {
        var stack = new StackPanel { Spacing = 8 };
        foreach (var c in controls) stack.Children.Add(c);
        var panel = new Border { Child = stack };
        panel.Classes.Add("settingsPanel");
        return panel;
    }
}
