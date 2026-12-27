using Fumo.Kernel;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.Views;

/// <summary>设置 → 团队（二级页：协作汇报 team.reports / 派发边界 team.dispatch）。</summary>
public sealed class TeamSettingsView : UserControl
{
    public static readonly StyledProperty<string> PageProperty =
        AvaloniaProperty.Register<TeamSettingsView, string>(nameof(Page), SettingsSections.Team);

    public string Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    private TeamSettingsViewModel? _model;
    private readonly TextBlock _status = SettingsLayout.Note(string.Empty, warning: true);
    private readonly StackPanel _body = new() { Spacing = 0 };
    private readonly List<Action> _refreshActions = [];

    public TeamSettingsView()
    {
        _status.IsVisible = false;
        Content = _body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as TeamSettingsViewModel;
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
        _body.Children.Clear();
        _refreshActions.Clear();

        switch (Page)
        {
            case "team.reports":
                BuildReportsPage();
                break;
            case "team.dispatch":
                BuildDispatchPage();
                break;
            default:
                BuildOverviewPage();
                break;
        }
        _body.Children.Add(_status);
    }

    private void BuildOverviewPage()
    {
        if (_model is null) return;
        var rows = new Control[]
        {
            SettingsLayout.ChevronRow("协作汇报", null, () => _model.Navigate?.Invoke("team.reports"), "Chat"),
            SettingsLayout.ChevronRow("派发边界", null, () => _model.Navigate?.Invoke("team.dispatch"), "Branch"),
        };
        _body.Children.Add(SettingsLayout.GroupHeader("团队", first: true));
        _body.Children.Add(SettingsLayout.Group(rows));
    }

    private void BuildReportsPage()
    {
        if (_model is null) return;
        var locks = _model.PermissionLocks;
        var entries = CapabilityRegistry.EntriesForPage(SettingsSections.Team);
        var controls = new List<Control>();
        foreach (var entry in entries.Where(e => e.Ui?.Group == "协作汇报"))
        {
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                entry,
                ReadValue: () => entry.Key switch
                {
                    SettingKeys.TeamCompletionDelivery => _model.TeamReports.EffectiveCompletionDelivery,
                    SettingKeys.TeamBusyOperatorSend => _model.TeamReports.EffectiveBusyOperatorSend,
                    SettingKeys.TeamIdleRootSend => _model.TeamReports.EffectiveIdleRootSend,
                    _ => null,
                },
                WriteValue: v =>
                {
                    var mode = v?.ToString() ?? "";
                    switch (entry.Key)
                    {
                        case SettingKeys.TeamCompletionDelivery: _model.SetTeamCompletionDelivery(mode); break;
                        case SettingKeys.TeamBusyOperatorSend: _model.SetTeamBusyOperatorSend(mode); break;
                        case SettingKeys.TeamIdleRootSend: _model.SetTeamIdleRootSend(mode); break;
                    }
                },
                Locks: locks,
                ControlAutomationId: "team-" + entry.Key,
                LockAutomationId: "team-lock-" + entry.Key,
                OnError: msg => _model.ReportError(msg),
                AfterChange: Sync));
            controls.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }
        if (controls.Count > 0)
        {
            _body.Children.Add(SettingsLayout.GroupHeader("协作汇报", first: true));
            _body.Children.Add(SettingsLayout.Group(controls.ToArray()));
        }
    }

    private void BuildDispatchPage()
    {
        if (_model is null || !_model.IsPolicyAvailable) return;
        var locks = _model.PermissionLocks;
        var entries = CapabilityRegistry.EntriesForPage(SettingsSections.Team);
        var dispatchRows = new List<Control>();
        foreach (var entry in entries.Where(e => e.Ui?.Group == "派发边界"))
        {
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                entry,
                ReadValue: () => ReadDispatchForUi(_model.Policy, entry.Key),
                WriteValue: v =>
                {
                    var text = v switch
                    {
                        null => "null",
                        bool b => b ? "true" : "false",
                        IEnumerable<string> seq => string.Join(',', seq),
                        _ => v.ToString() ?? "",
                    };
                    _model.SetDispatchFromRegistry(entry.Key, text);
                },
                Locks: locks,
                ControlAutomationId: "team-" + entry.Key,
                LockAutomationId: "team-lock-" + entry.Key,
                OnError: msg => _model.ReportError(msg),
                AfterChange: Sync));
            dispatchRows.Add(rendered.Row);
            _refreshActions.Add(rendered.Refresh);
        }

        var reset = new Button { Content = "恢复默认", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(reset, "team-dispatch-reset");
        reset.Click += (_, _) => _model.ResetDispatch();
        dispatchRows.Add(SettingsLayout.Row("恢复默认派发边界", null, reset, "ArrowUndo"));

        _body.Children.Add(SettingsLayout.GroupHeader("派发边界", first: true));
        _body.Children.Add(SettingsLayout.Group(dispatchRows.ToArray()));
    }

    private static object? ReadDispatchForUi(SecuritySettings policy, string key)
    {
        var raw = SecurityPolicyKeys.Read(policy, key);
        if (string.Equals(key, SecurityPolicyKeys.DispatchDefaultEffort, StringComparison.OrdinalIgnoreCase))
            return raw is null ? "null" : raw.ToString();
        if (raw is IEnumerable<string> seq)
            return string.Join(", ", seq);
        return raw;
    }

    private void Sync()
    {
        if (_model is null) return;
        _status.Text = _model.Status ?? string.Empty;
        _status.IsVisible = _model.HasError;
        IsEnabled = _model.IsAvailable;
        foreach (var refresh in _refreshActions) refresh();
    }
}
