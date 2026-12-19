using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 扩展：扩展管理（分类入口、分类内插件列表、单个扩展详情）。
/// 统一复用 <see cref="SettingsLayout"/> 的标准行与二级跳转行（<c>settingsRow.jumpRow</c>），
/// 禁止自研卡片边框与英文 On/Off 开关。数据来自 <see cref="SettingsPageViewModel"/>。
/// </summary>
public sealed class SettingsExtensionsView : UserControl
{
    private SettingsPageViewModel? _model;
    private bool _syncing;

    private readonly StackPanel _marketplace = new() { Spacing = 0 };
    private readonly StackPanel _group = new() { Spacing = 0 };
    private readonly TextBlock _browserStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _statusCard;
    private readonly ExtensionDetailView _detail = new();

    public SettingsExtensionsView()
    {
        _browserStatus.Classes.Add("caption");
        AutomationProperties.SetAutomationId(_browserStatus, "marketplace-browser-use-status");

        var statusTitle = new TextBlock { Text = "能力解锁状态" };
        statusTitle.Classes.Add("bodyStrong");
        var statusBody = new StackPanel { Spacing = 6 };
        statusBody.Children.Add(statusTitle);
        statusBody.Children.Add(_browserStatus);
        _statusCard = new Border { Child = statusBody, Margin = new Thickness(0, 0, 0, 8) };
        _statusCard.Classes.Add("settingsPanel");

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(_marketplace);
        body.Children.Add(_group);
        body.Children.Add(_detail);
        Content = body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SettingsPageViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Sync();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Sync();

    private void Sync()
    {
        if (_model is not { } vm) return;
        _syncing = true;
        try
        {
            _browserStatus.Text = vm.BrowserUseStatusText;

            _marketplace.IsVisible = vm.ShowMarketplace;
            _group.IsVisible = vm.ShowMarketplaceGroup;

            RebuildMarketplace(vm);
            RebuildGroup(vm);

            _detail.DataContext = vm.ExtensionDetail;
            _detail.IsVisible = vm.ShowExtensionDetail;
        }
        finally { _syncing = false; }
    }

    private void RebuildMarketplace(SettingsPageViewModel vm)
    {
        _marketplace.Children.Clear();
        _marketplace.Children.Add(SettingsLayout.GroupHeader("扩展管理", first: true));
        _marketplace.Children.Add(_statusCard);

        var rows = new List<Control>();
        foreach (var group in vm.MarketplaceGroups)
            rows.Add(SettingsLayout.ChevronRow(group.Title, group.Summary,
                () => vm.OpenMarketplaceGroupCommand.Execute(group), "PuzzlePiece"));
        if (rows.Count > 0) _marketplace.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private void RebuildGroup(SettingsPageViewModel vm)
    {
        _group.Children.Clear();
        var rows = new List<Control>();
        foreach (var item in vm.MarketplaceGroupPlugins) rows.Add(BuildPluginCard(vm, item));
        if (rows.Count > 0) _group.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private Control BuildPluginCard(SettingsPageViewModel vm, PluginItemViewModel item)
    {
        var subtitle = $"{item.CategoryName} · v{item.Version} · {item.StatusBadgeText}";
        var state = new TextBlock { Text = item.IsEnabled ? "开" : "关", VerticalAlignment = VerticalAlignment.Center, MinWidth = 18 };
        state.Classes.Add("settingsRowDesc");

        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        toggle.Bind(ToggleSwitch.IsCheckedProperty, new Binding(nameof(PluginItemViewModel.IsEnabled)));
        toggle.Bind(IsEnabledProperty, new Binding(nameof(PluginItemViewModel.CanToggle)));
        toggle.IsCheckedChanged += (_, _) =>
        {
            state.Text = toggle.IsChecked == true ? "开" : "关";
            if (!_syncing) vm.TogglePluginEnabledCommand.Execute(item);
        };

        Control lockControl;
        var extLocks = vm.ResolveExtensionLockStore();
        if (extLocks is not null && CapabilityRegistry.TryResolve("ext." + item.Id, out var extDef))
        {
            var ctrl = SettingsLockControl.Create(
                extDef,
                extLocks,
                onError: msg => item.StatusMessage = "操作失败：" + msg,
                onChanged: () => vm.SyncExtensionLockFromStore(item, extLocks),
                automationId: "extension-lock-" + item.Id);
            ctrl.Bind(IsEnabledProperty, new Binding(nameof(PluginItemViewModel.CanToggleLock)));
            lockControl = ctrl;
        }
        else
        {
            var lockButton = new Button { VerticalAlignment = VerticalAlignment.Center };
            lockButton.Bind(ContentControl.ContentProperty, new Binding(nameof(PluginItemViewModel.LockButtonText)));
            lockButton.Bind(IsEnabledProperty, new Binding(nameof(PluginItemViewModel.CanToggleLock)));
            AutomationProperties.SetName(lockButton, "锁状态：" + item.Name);
            AutomationProperties.SetAutomationId(lockButton, "extension-lock-" + item.Id);
            lockButton.Click += (_, _) => vm.TogglePluginLockCommand.Execute(item);
            lockControl = lockButton;
        }

        var action = new Button { VerticalAlignment = VerticalAlignment.Center };
        action.Bind(ContentControl.ContentProperty, new Binding(nameof(PluginItemViewModel.ActionButtonText)));
        action.Bind(IsVisibleProperty, new Binding(nameof(PluginItemViewModel.CanAction)));
        action.Click += (_, _) => vm.ResetOrRetryPluginCommand.Execute(item);

        var chevron = new PathIcon { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(chevron, "Icon.ChevronRight");
        chevron.Classes.Add("meta");

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(state);
        controls.Children.Add(toggle);
        controls.Children.Add(lockControl);
        controls.Children.Add(action);
        controls.Children.Add(chevron);

        var row = SettingsLayout.JumpRowWithControls(item.Name, subtitle, controls,
            () => vm.OpenExtensionDetailCommand.Execute(item), "PuzzlePiece");
        row.DataContext = item;
        AutomationProperties.SetName(row, "打开：" + item.Name);
        AutomationProperties.SetAutomationId(row, "extension-open-" + item.Id);
        return row;
    }
}
