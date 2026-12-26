using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 扩展：Windows 设置式二级菜单（已安装的扩展 / MCP 服务器 / 技能 / 脚本与工具 / 当前项目配置）。
/// 统一复用 <see cref="SettingsLayout"/> 构件，无作用域切换栏、无辅助说明文案、无内联卡片样式 hacks。
/// </summary>
public sealed partial class SettingsExtensionsView : UserControl
{
    private SettingsPageViewModel? _model;
    private bool _syncing;

    private readonly StackPanel _marketplace = new() { Spacing = 0 };
    private readonly StackPanel _installed = new() { Spacing = 0 };
    private readonly StackPanel _group = new() { Spacing = 0 };
    private readonly StackPanel _mcp = new() { Spacing = 0 };
    private readonly StackPanel _mcpDetail = new() { Spacing = 0 };
    private readonly StackPanel _skills = new() { Spacing = 0 };
    private readonly StackPanel _skillDetail = new() { Spacing = 0 };
    private readonly StackPanel _scripts = new() { Spacing = 0 };
    private readonly StackPanel _project = new() { Spacing = 0 };
    private readonly StackPanel _projectMcpDetail = new() { Spacing = 0 };
    private readonly StackPanel _projectSkillDetail = new() { Spacing = 0 };

    private readonly TextBlock _browserStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _statusCard;
    private readonly ExtensionDetailView _detail = new();

    private static readonly HashSet<string> WatchedProperties = new(StringComparer.Ordinal)
    {
        nameof(SettingsPageViewModel.CurrentPageId),
        nameof(SettingsPageViewModel.SelectedCategory),
        nameof(SettingsPageViewModel.ActivePageId),
        nameof(SettingsPageViewModel.SearchText),
        nameof(SettingsPageViewModel.ShowMarketplace),
        nameof(SettingsPageViewModel.ShowMarketplaceInstalled),
        nameof(SettingsPageViewModel.ShowMarketplaceGroup),
        nameof(SettingsPageViewModel.ShowExtensionDetail),
        nameof(SettingsPageViewModel.ExtensionDetail),
        nameof(SettingsPageViewModel.MarketplaceGroups),
        nameof(SettingsPageViewModel.MarketplaceGroupPlugins),
        nameof(SettingsPageViewModel.MarketplaceInstalledPlugins),
        nameof(SettingsPageViewModel.MarketplaceInstalledSummary),
        nameof(SettingsPageViewModel.BrowserUseStatusText),
        nameof(SettingsPageViewModel.IsBrowserUseInstalled),
        nameof(SettingsPageViewModel.IsCdpActive),
        nameof(SettingsPageViewModel.ShowMarketplaceMcp),
        nameof(SettingsPageViewModel.ShowMarketplaceMcpDetail),
        nameof(SettingsPageViewModel.ShowMarketplaceSkills),
        nameof(SettingsPageViewModel.ShowMarketplaceSkillDetail),
        nameof(SettingsPageViewModel.ShowMarketplaceScripts),
        nameof(SettingsPageViewModel.ShowMarketplaceProject),
        nameof(SettingsPageViewModel.ShowMarketplaceProjectMcpDetail),
        nameof(SettingsPageViewModel.ShowMarketplaceProjectSkillDetail),
        nameof(SettingsPageViewModel.HasActiveProject),
        nameof(SettingsPageViewModel.ActiveProjectPath),
        nameof(SettingsPageViewModel.CapabilitiesVersion),
        nameof(SettingsPageViewModel.CapabilitiesError),
        nameof(SettingsPageViewModel.CapabilitiesNotice),
        nameof(SettingsPageViewModel.MarketplaceMcpSummary),
        nameof(SettingsPageViewModel.MarketplaceSkillsSummary),
        nameof(SettingsPageViewModel.MarketplaceScriptsSummary),
        nameof(SettingsPageViewModel.MarketplaceProjectSummary),
    };

    public SettingsExtensionsView()
    {
        _browserStatus.Classes.Add("caption");
        AutomationProperties.SetAutomationId(_browserStatus, "marketplace-browser-use-status");

        var statusTitle = new TextBlock { Text = "能力解锁状态" };
        statusTitle.Classes.Add("bodyStrong");
        var statusBody = new StackPanel { Spacing = 4 };
        statusBody.Children.Add(statusTitle);
        statusBody.Children.Add(_browserStatus);
        _statusCard = new Border { Child = statusBody };
        _statusCard.Classes.Add("settingsPanel");

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(_marketplace);
        body.Children.Add(_installed);
        body.Children.Add(_group);
        body.Children.Add(_detail);
        body.Children.Add(_mcp);
        body.Children.Add(_mcpDetail);
        body.Children.Add(_skills);
        body.Children.Add(_skillDetail);
        body.Children.Add(_scripts);
        body.Children.Add(_project);
        body.Children.Add(_projectMcpDetail);
        body.Children.Add(_projectSkillDetail);
        Content = body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SettingsPageViewModel;
            _detail.ToolsResolver = _model is null ? null : _model.GetExtensionToolNames;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Sync();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName) || WatchedProperties.Contains(args.PropertyName))
            Sync();
    }

    private void Sync()
    {
        if (_model is not { } vm) return;
        _syncing = true;
        try
        {
            _browserStatus.Text = vm.BrowserUseStatusText;

            _marketplace.IsVisible = vm.ShowMarketplace;
            _installed.IsVisible = vm.ShowMarketplaceInstalled;
            _group.IsVisible = vm.ShowMarketplaceGroup;
            _detail.IsVisible = vm.ShowExtensionDetail;
            _mcp.IsVisible = vm.ShowMarketplaceMcp;
            _mcpDetail.IsVisible = vm.ShowMarketplaceMcpDetail;
            _skills.IsVisible = vm.ShowMarketplaceSkills;
            _skillDetail.IsVisible = vm.ShowMarketplaceSkillDetail;
            _scripts.IsVisible = vm.ShowMarketplaceScripts;
            _project.IsVisible = vm.ShowMarketplaceProject;
            _projectMcpDetail.IsVisible = vm.ShowMarketplaceProjectMcpDetail;
            _projectSkillDetail.IsVisible = vm.ShowMarketplaceProjectSkillDetail;

            if (vm.ShowMarketplace) RebuildMarketplace(vm);
            if (vm.ShowMarketplaceInstalled) RebuildInstalled(vm);
            if (vm.ShowMarketplaceGroup) RebuildGroup(vm);

            _detail.DataContext = vm.ExtensionDetail;

            if (vm.ShowMarketplaceMcp) RebuildMcp(vm);
            if (vm.ShowMarketplaceMcpDetail) RebuildMcpDetail(vm, _mcpDetail, projectScope: false);
            if (vm.ShowMarketplaceSkills) RebuildSkills(vm);
            if (vm.ShowMarketplaceSkillDetail) RebuildSkillDetail(vm, _skillDetail, projectScope: false);
            if (vm.ShowMarketplaceScripts) RebuildScripts(vm);
            if (vm.ShowMarketplaceProject) RebuildProject(vm);
            if (vm.ShowMarketplaceProjectMcpDetail) RebuildMcpDetail(vm, _projectMcpDetail, projectScope: true);
            if (vm.ShowMarketplaceProjectSkillDetail) RebuildSkillDetail(vm, _projectSkillDetail, projectScope: true);
        }
        finally { _syncing = false; }
    }

    private void RebuildMarketplace(SettingsPageViewModel vm)
    {
        _marketplace.Children.Clear();
        _marketplace.Children.Add(SettingsLayout.GroupHeader("扩展管理", first: true));
        _marketplace.Children.Add(_statusCard);

        var search = vm.SearchText;
        var rows = new List<Control>();

        void AddEntry(string title, string summary, string route, string iconKey, string automationId, string extraTerms)
        {
            if (!MatchesSearch(search, title, summary, extraTerms)) return;
            var row = SettingsLayout.ChevronRow(title, summary, () => vm.OpenPage(route), iconKey);
            SettingsLayout.SetSearchTerms(row, $"{title} {summary} {extraTerms}");
            AutomationProperties.SetAutomationId(row, automationId);
            rows.Add(row);
        }

        AddEntry("已安装的扩展", vm.MarketplaceInstalledSummary, "marketplace.installed", "PuzzlePiece",
            "marketplace-entry-installed", "扩展 插件 已安装 启用 停用 锁 installed extensions");
        AddEntry("MCP 服务器", vm.MarketplaceMcpSummary, "marketplace.mcp", "PlugConnected",
            "marketplace-entry-mcp", "mcp 服务器 协议 信任 server trustProjectConfig");
        AddEntry("技能", vm.MarketplaceSkillsSummary, "marketplace.skills", "Sparkle",
            "marketplace-entry-skills", "技能 断链 空目录 skill skills SKILL.md");
        AddEntry("脚本与工具", vm.MarketplaceScriptsSummary, "marketplace.scripts", "Wrench",
            "marketplace-entry-scripts", "脚本 工具 script tools");
        if (vm.HasActiveProject)
        {
            AddEntry("当前项目配置", vm.MarketplaceProjectSummary, "marketplace.project", "Folder",
                "marketplace-entry-project", "项目 信任 mcp 技能 脚本 权限锁 project trust locks");
        }

        if (rows.Count > 0)
            _marketplace.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private void RebuildInstalled(SettingsPageViewModel vm)
    {
        _installed.Children.Clear();
        var search = vm.SearchText;
        var rows = new List<Control>();
        foreach (var item in vm.MarketplaceInstalledPlugins)
        {
            if (!MatchesSearch(search, item.Name, item.Id, item.CategoryName, item.StatusBadgeText, item.Description))
                continue;
            rows.Add(BuildPluginCard(vm, item));
        }

        if (rows.Count > 0)
        {
            _installed.Children.Add(SettingsLayout.GroupHeader("已安装的扩展", first: true));
            _installed.Children.Add(SettingsLayout.Group(rows.ToArray()));
        }
        else if (!string.IsNullOrWhiteSpace(search))
        {
            _installed.Children.Add(SettingsLayout.Note("没有匹配的扩展"));
        }
        else
        {
            _installed.Children.Add(SettingsLayout.Note("未发现扩展"));
        }
    }

    private void RebuildGroup(SettingsPageViewModel vm)
    {
        _group.Children.Clear();
        var search = vm.SearchText;
        var rows = new List<Control>();
        foreach (var item in vm.MarketplaceGroupPlugins)
        {
            if (!MatchesSearch(search, item.Name, item.Id, item.CategoryName, item.StatusBadgeText, item.Description))
                continue;
            rows.Add(BuildPluginCard(vm, item));
        }
        if (rows.Count > 0) _group.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private Control BuildPluginCard(SettingsPageViewModel vm, PluginItemViewModel item)
    {
        var subtitle = $"v{item.Version} · {item.StatusBadgeText} · {item.CategoryName}";
        var state = new TextBlock { Text = item.IsEnabled ? "开" : "关", VerticalAlignment = VerticalAlignment.Center, MinWidth = 18 };
        state.Classes.Add("settingsRowDesc");

        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        toggle.Bind(ToggleSwitch.IsCheckedProperty, new Binding(nameof(PluginItemViewModel.IsEnabled)) { Mode = BindingMode.OneWay });
        toggle.Bind(IsEnabledProperty, new Binding(nameof(PluginItemViewModel.CanToggle)));
        toggle.IsCheckedChanged += (_, _) =>
        {
            var isChecked = toggle.IsChecked == true;
            state.Text = isChecked ? "开" : "关";
            if (!_syncing && isChecked != item.IsEnabled)
                vm.TogglePluginEnabledCommand.Execute(item);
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
        SettingsLayout.SetSearchTerms(row, $"{item.Name} {item.Id} {item.CategoryName} {item.StatusBadgeText} {item.Description}");
        AutomationProperties.SetName(row, "打开：" + item.Name);
        AutomationProperties.SetAutomationId(row, "extension-open-" + item.Id);
        return row;
    }

    private static bool MatchesSearch(string? search, params string?[] fields)
    {
        var term = search?.Trim() ?? string.Empty;
        if (term.Length == 0) return true;
        foreach (var field in fields)
        {
            if (!string.IsNullOrEmpty(field) && field.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
