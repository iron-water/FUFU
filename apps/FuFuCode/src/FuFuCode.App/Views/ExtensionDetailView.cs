using Fumo.Extensions;
using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Views;

/// <summary>设置 → 扩展 → 某扩展。清单信息、运行模式、工具、扩展贡献的设置分区与状态面板；与设置页共用行卡样式。</summary>
public sealed class ExtensionDetailView : UserControl
{
    private ExtensionDetailViewModel? _model;
    private readonly StackPanel _body = new() { Spacing = 0 };

    /// <summary>可选：按扩展 ID 查询本进程已挂载的工具名。</summary>
    public Func<string, IReadOnlyList<string>>? ToolsResolver { get; set; }

    /// <summary>可选：解析包含当前项目根的权限锁存储，用于扩展自有权限键上锁。</summary>
    internal Func<PermissionLockStore?>? LockStoreResolver { get; set; }

    public ExtensionDetailView()
    {
        Content = _body;
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as ExtensionDetailViewModel;
            if (_model is not null)
            {
                _model.PropertyChanged += OnModelChanged;
                _ = _model.RefreshAsync();
            }
            Render();
        };
        // 每次显示都重读：面板是快照，设置可能被会话或其他端改过。
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible) _ = _model?.RefreshAsync();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Render();

    /// <summary>根据清单字段如实描述运行模式（不猜测）。</summary>
    public static string DescribeRuntimeMode(ExtensionManifest manifest)
    {
        var modes = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest.Fumo))
            modes.Add("宿主共享");
        if (manifest.Faces.Count > 0)
            modes.Add($"界面端（{string.Join(" / ", manifest.Faces.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))}）");
        if (!string.IsNullOrWhiteSpace(manifest.Bin))
            modes.Add(string.IsNullOrWhiteSpace(manifest.Command)
                ? "独立程序"
                : $"独立程序（CLI: {manifest.Command}）");
        return modes.Count > 0 ? string.Join(" · ", modes) : "未知";
    }

    private void Render()
    {
        _body.Children.Clear();
        if (_model is not { } model) return;
        var manifest = model.Manifest;
        var item = model.Item;

        var runtimeMode = DescribeRuntimeMode(manifest);
        var stateValue = new TextBlock { Text = item.StatusBadgeText, VerticalAlignment = VerticalAlignment.Center };
        stateValue.Classes.Add("mono");
        stateValue.Classes.Add("caption");

        var about = new List<Control>
        {
            SettingsLayout.Row(manifest.Description.Length > 0 ? manifest.Description : manifest.Name,
                $"{manifest.Id} · v{manifest.Version} · {manifest.Author}", null, "PuzzlePiece"),
            SettingsLayout.Row("运行模式", null, MonoText(runtimeMode), "Code"),
            SettingsLayout.Row("状态", string.IsNullOrWhiteSpace(item.StatusMessage) ? null : item.StatusMessage,
                stateValue, item.Phase == ExtensionPhase.Failed ? "Warning" : "Info"),
        };
        if (manifest.Requires.Count > 0)
            about.Add(SettingsLayout.Row("依赖", string.Join("、", manifest.Requires), null, "PlugConnected"));
        if (manifest.Permissions.Count > 0)
            about.Add(SettingsLayout.Row("权限", string.Join("\n", manifest.Permissions), null, "Key"));
        _body.Children.Add(SettingsLayout.GroupHeader("基本信息", first: true));
        _body.Children.Add(SettingsLayout.Group(about.ToArray()));

        if (manifest.PermissionKeys.Count > 0 && LockStoreResolver?.Invoke() is { } lockStore)
        {
            try { lockStore.ExtensionKeys.Register(manifest); } catch { }
            var permRows = new List<Control>();
            foreach (var pk in manifest.PermissionKeys)
            {
                var entry = lockStore.ExtensionKeys.TryResolve(pk.Key);
                if (entry is null) continue;
                var lockBtn = SettingsLockControl.Create(
                    entry,
                    lockStore,
                    onChanged: Render,
                    automationId: "extension-perm-lock-" + pk.Key);
                permRows.Add(SettingsLayout.Row(entry.Title, null, lockBtn, "Key"));
            }
            if (permRows.Count > 0)
            {
                _body.Children.Add(SettingsLayout.GroupHeader("权限控制"));
                _body.Children.Add(SettingsLayout.Group(permRows.ToArray()));
            }
        }

        var tools = ToolsResolver?.Invoke(manifest.Id) ?? [];
        if (tools.Count > 0)
        {
            _body.Children.Add(SettingsLayout.GroupHeader("工具"));
            _body.Children.Add(SettingsLayout.Group(tools.Select(name =>
                SettingsLayout.Row(name, null, null, "Wrench")).ToArray()));
        }

        if (model.Status is { Length: > 0 } status)
            _body.Children.Add(SettingsLayout.Note(status, warning: model.StatusIsError));
        if (model.Detail?.HostError is { Length: > 0 } hostError)
            _body.Children.Add(SettingsLayout.Note(hostError, warning: true));
        if (model.Detail is not { } detail) return;

        foreach (var section in detail.Sections)
        {
            _body.Children.Add(SettingsLayout.GroupHeader(section.Title));
            _body.Children.Add(SettingsLayout.Group(section.Fields.Select(field => FieldRow(model, field)).ToArray()));
        }
        foreach (var panel in detail.Panels)
        {
            _body.Children.Add(SettingsLayout.GroupHeader(panel.Title));
            var rows = new List<Control>();
            foreach (var metric in panel.Metrics)
            {
                var value = new TextBlock { Text = metric.Value, VerticalAlignment = VerticalAlignment.Center };
                value.Classes.Add("mono");
                rows.Add(SettingsLayout.Row(metric.Label, null, value));
            }
            foreach (var line in panel.Rows)
                rows.Add(SettingsLayout.Row(line, null, null));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var action in panel.Actions)
            {
                var button = new Button { Content = action.Label };
                AutomationProperties.SetAutomationId(button, $"extension-action-{panel.PanelId}-{action.Id}");
                button.Click += (_, _) => _ = model.RunAsync(action);
                actions.Children.Add(button);
            }
            var refresh = new Button { Content = "刷新" };
            AutomationProperties.SetAutomationId(refresh, $"extension-panel-refresh-{panel.PanelId}");
            refresh.Click += (_, _) => _ = model.RefreshAsync();
            actions.Children.Add(refresh);
            rows.Add(SettingsLayout.Row("操作", null, actions));
            _body.Children.Add(SettingsLayout.Group(rows.ToArray()));
        }
    }

    private static TextBlock MonoText(string text)
    {
        var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        block.Classes.Add("mono");
        block.Classes.Add("caption");
        return block;
    }

    private static Border FieldRow(ExtensionDetailViewModel model, ExtensionDetailField field)
    {
        var automationId = $"extension-setting-{field.Namespace}-{field.Key}";
        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
            {
                var toggle = new ToggleSwitch { OnContent = "", OffContent = "", IsChecked = ExtensionDetailViewModel.IsTruthy(field.Value) };
                AutomationProperties.SetAutomationId(toggle, automationId);
                toggle.IsCheckedChanged += (_, _) => _ = model.WriteAsync(field, toggle.IsChecked == true ? "true" : "false");
                return SettingsLayout.ToggleRow(field.Label, null, toggle);
            }
            case ExtensionSettingKind.Choice:
            {
                var combo = new ComboBox { ItemsSource = field.Choices, SelectedItem = field.Choices.FirstOrDefault(c => c == field.Value), MinWidth = 160 };
                AutomationProperties.SetAutomationId(combo, automationId);
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string choice && choice != field.Value) _ = model.WriteAsync(field, choice);
                };
                return SettingsLayout.Row(field.Label, null, combo);
            }
            case ExtensionSettingKind.Number:
            {
                var box = new NumericUpDown
                {
                    MinWidth = 140,
                    Minimum = field.Min is { } min ? (decimal)min : decimal.MinValue,
                    Maximum = field.Max is { } max ? (decimal)max : decimal.MaxValue,
                    Increment = (decimal)(field.Step ?? 1),
                    Value = double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (decimal)number : null,
                };
                AutomationProperties.SetAutomationId(box, automationId);
                void Commit()
                {
                    if (box.Value is not { } value) return;
                    var text = ExtensionDetailViewModel.FormatNumber((double)value);
                    if (text != field.Value) _ = model.WriteAsync(field, text);
                }
                box.LostFocus += (_, _) => Commit();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
                return SettingsLayout.Row(field.Label, null, box);
            }
            default:
            {
                var box = new TextBox { Text = field.Value, MinWidth = 240 };
                AutomationProperties.SetAutomationId(box, automationId);
                void Commit()
                {
                    var text = box.Text ?? "";
                    if (text != field.Value) _ = model.WriteAsync(field, text);
                }
                box.LostFocus += (_, _) => Commit();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
                return SettingsLayout.Row(field.Label, null, box);
            }
        }
    }
}
