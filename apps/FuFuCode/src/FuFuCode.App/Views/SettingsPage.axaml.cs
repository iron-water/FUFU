using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Features.Shortcuts;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App.Views;

public partial class SettingsPage : UserControl
{
    private readonly Dictionary<Grid, RowLayout> _rowLayouts = new();
    private readonly Dictionary<string, Vector> _categoryOffsets = new();
    private readonly Dictionary<string, Control> _sectionCache = new(StringComparer.Ordinal);
    private SettingsPageViewModel? _viewModel;
    private NotificationDeliveryViewModel? _notificationDelivery;
    private BrowserSettingsViewModel? _browserSettings;
    private WorkbenchSectionsView? _workbenchSections;
    private AgentSettingsView? _agentSettings;
    private TeamSettingsView? _teamSettings;
    private SecurityCenterView? _securityCenter;
    private MemorySettingsView? _memorySettings;
    private SettingsAboutView? _aboutView;
    private string? _displayedCategory;
    private string _displayedPageId = "";
    private bool _restoringScroll;
    private int _scrollGeneration;
    private bool? _compactNavigation;
    private bool _syncingNav;
    private IDisposable? _contentAnim;
    private IDisposable? _crumbAnim;
    private readonly TranslateTransform _contentOffset = new();
    private readonly ScaleTransform _contentScale = new(1, 1);
    private readonly TranslateTransform _crumbOffset = new();

    private sealed record Position(Control Control, int Column, int Row, int ColumnSpan, int RowSpan,
        Thickness Margin, HorizontalAlignment Alignment);
    private sealed record RowLayout(ColumnDefinitions Columns, RowDefinitions Rows, IReadOnlyList<Position> Positions);

    public SettingsPage()
    {
        Infrastructure.ScopedStyles.Attach(this, "SettingsStyles.axaml");
        InitializeComponent();
        InitializeNavigationMarker();
        SettingsScrollContent.RenderTransformOrigin = new RelativePoint(0.5, 0.15, RelativeUnit.Relative);
        SettingsScrollContent.RenderTransform = new TransformGroup { Children = { _contentScale, _contentOffset } };
        SettingsBreadcrumb.RenderTransform = _crumbOffset;
        SettingsCategoryList.SelectionChanged += OnNavSelectionChanged;
        CompactSettingsCategories.SelectionChanged += OnNavSelectionChanged;
        Loaded += (_, _) =>
        {
            AttachViewModel();
            _viewModel?.RefreshNavPreference();
            SyncActiveSection();
            UpdateResponsiveLayout();
            Dispatcher.UIThread.Post(SyncNavSelection, DispatcherPriority.Loaded);
        };
        DataContextChanged += (_, _) => AttachViewModel();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        SettingsScroller.ScrollChanged += (_, _) =>
        {
            if (!_restoringScroll && _displayedCategory is { } id) _categoryOffsets[id] = SettingsScroller.Offset;
        };
    }

    internal void AttachNotificationDelivery(NotificationDeliveryViewModel delivery)
    {
        _notificationDelivery = delivery;
        _workbenchSections?.AttachNotificationDelivery(delivery);
    }

    internal void AttachBrowserSettings(BrowserSettingsViewModel browserSettings)
    {
        _browserSettings = browserSettings;
        _browserSettings.SetProjectRoot(_viewModel?.ActiveProjectPath);
        _workbenchSections?.AttachBrowserSettings(browserSettings);
    }

    internal void RefreshBrowserHostAvailability()
    {
        _workbenchSections?.RefreshBrowserHostAvailability();
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_viewModel, DataContext)) return;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel.NavigationRebuilt -= OnNavigationRebuilt;
        }
        _viewModel = DataContext as SettingsPageViewModel;
        _categoryOffsets.Clear();
        _displayedCategory = _viewModel?.SelectedCategory?.Id;
        _displayedPageId = _viewModel?.CurrentPageId ?? "";
        _scrollGeneration++;
        _restoringScroll = false;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
            _viewModel.NavigationRebuilt += OnNavigationRebuilt;
            _browserSettings?.SetProjectRoot(_viewModel.ActiveProjectPath);
        }
        SyncNavSelection();
        SyncActiveSection();
    }

    private void OnNavigationRebuilt(object? sender, EventArgs args) => SyncNavSelection();

    private void OnNavSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_syncingNav || _viewModel is null) return;
        if (sender is ListBox { SelectedItem: SettingsCategoryViewModel category })
            _viewModel.NavigateTo(category.Id);
    }

    private void SyncNavSelection()
    {
        if (_viewModel is null) return;
        _syncingNav = true;
        try
        {
            var activeId = _viewModel.ActivePageId;
            var selected = FindBestNavMatch(SettingsCategoryList, activeId, _viewModel.SelectedCategory?.Id);
            SettingsCategoryList.SelectedItem = selected;

            var compactSelected = FindBestNavMatch(CompactSettingsCategories, activeId, _viewModel.SelectedCategory?.Id);
            CompactSettingsCategories.SelectedItem = compactSelected;
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private static SettingsCategoryViewModel? FindBestNavMatch(ListBox list, string? activeId, string? categoryId)
    {
        // 1. 精确命中当前面包屑页（如固定了二级子页或快捷键分组）
        if (!string.IsNullOrEmpty(activeId))
        {
            if (FindNavItem(list, activeId) is { } exact) return exact;
            // 2. 沿路由前缀向上找最近的已固定祖先
            var candidate = activeId;
            while (candidate.LastIndexOf('.') is >= 0 and var dot)
            {
                candidate = candidate[..dot];
                if (FindNavItem(list, candidate) is { } ancestor) return ancestor;
            }
        }
        // 3. 命中当前分类
        if (FindNavItem(list, categoryId) is { } cat) return cat;
        // 4. 归属「其他」收纳桶
        return FindNavItem(list, SettingsPageViewModel.OtherHubId);
    }

    private static SettingsCategoryViewModel? FindNavItem(ListBox list, string? id) =>
        id is null ? null : list.ItemsSource?.OfType<SettingsCategoryViewModel>().FirstOrDefault(item => item.Id == id);

    private void SyncActiveSection()
    {
        var vm = _viewModel;
        var categoryId = vm?.SelectedCategory?.Id;
        if (vm is null || string.IsNullOrEmpty(categoryId) || categoryId == SettingsPageViewModel.OtherHubId)
        {
            ActiveSectionHost.Content = null;
            return;
        }

        object? content;
        if (categoryId.StartsWith("ext.", StringComparison.Ordinal))
        {
            content = GetOrCreateExtensionSettingsSection(vm, categoryId["ext.".Length..]);
        }
        else
        {
            content = categoryId switch
            {
                "appearance" or "functions" or "config" or "browser" => GetOrCreateWorkbenchSections(vm),
                "models" => GetOrCreateSection("models", () => new SettingsModelsView()),
                "network" => GetOrCreateSection("network", () => new SettingsNetworkView()),
                "marketplace" => GetOrCreateSection("extensions", () => new SettingsExtensionsView()),
                SettingsSections.Agent => GetOrCreateAgentSettings(vm),
                SettingsSections.Team => GetOrCreateTeamSettings(vm),
                SettingsSections.Security => GetOrCreateSecurityCenter(vm),
                "memory" => GetOrCreateMemorySettings(vm),
                "storage" or "performance" or "notifications" or "background" =>
                    GetOrCreateSection("system", () => new SettingsSystemView()),
                "about" => GetOrCreateAboutView(),
                "shortcuts" => vm.ShortcutsContent,
                _ => null,
            };
        }

        if (!ReferenceEquals(ActiveSectionHost.Content, content))
        {
            ActiveSectionHost.Content = content;
        }

        SyncSubSectionProperties(vm);
    }

    private Control? GetOrCreateExtensionSettingsSection(SettingsPageViewModel vm, string extPageId)
    {
        var key = "ext." + extPageId;
        if (_sectionCache.TryGetValue(key, out var cached)) return cached;
        var page = vm.FindExtensionSettingsPage(extPageId);
        if (page is null) return null;
        var created = page.Create() as Control ?? new ContentControl { Content = page.Create() };
        _sectionCache[key] = created;
        return created;
    }

    private Control GetOrCreateSection(string key, Func<Control> factory)
    {
        if (!_sectionCache.TryGetValue(key, out var control))
        {
            control = factory();
            _sectionCache[key] = control;
        }
        return control;
    }

    private Control GetOrCreateWorkbenchSections(SettingsPageViewModel vm)
    {
        if (_workbenchSections is null)
        {
            var view = new WorkbenchSectionsView();
            view.PageRequested += id => _viewModel?.NavigateTo(id);
            view.AttachContextProviders(() => _viewModel?.DataRoot, () => _viewModel?.ActiveProjectPath);
            if (_notificationDelivery is not null) view.AttachNotificationDelivery(_notificationDelivery);
            if (_browserSettings is not null) view.AttachBrowserSettings(_browserSettings);
            _workbenchSections = view;
            _sectionCache["workbench"] = view;
        }
        return _workbenchSections;
    }

    private Control GetOrCreateAgentSettings(SettingsPageViewModel vm)
    {
        if (_agentSettings is null)
        {
            _agentSettings = new AgentSettingsView { DataContext = vm.Agent };
            _sectionCache[SettingsSections.Agent] = _agentSettings;
        }
        return _agentSettings;
    }

    private Control GetOrCreateTeamSettings(SettingsPageViewModel vm)
    {
        if (_teamSettings is null)
        {
            _teamSettings = new TeamSettingsView { DataContext = vm.Team };
            _sectionCache[SettingsSections.Team] = _teamSettings;
        }
        return _teamSettings;
    }

    private Control GetOrCreateSecurityCenter(SettingsPageViewModel vm)
    {
        if (_securityCenter is null)
        {
            _securityCenter = new SecurityCenterView { DataContext = vm.Security };
            _sectionCache[SettingsSections.Security] = _securityCenter;
        }
        return _securityCenter;
    }

    private Control GetOrCreateMemorySettings(SettingsPageViewModel vm)
    {
        if (_memorySettings is null)
        {
            _memorySettings = new MemorySettingsView { DataContext = vm.Memory };
            _sectionCache["memory"] = _memorySettings;
        }
        return _memorySettings;
    }

    private Control GetOrCreateAboutView()
    {
        if (_aboutView is null)
        {
            _aboutView = new SettingsAboutView();
            _sectionCache["about"] = _aboutView;
        }
        return _aboutView;
    }

    private void SyncSubSectionProperties(SettingsPageViewModel vm)
    {
        _browserSettings?.SetProjectRoot(vm.ActiveProjectPath);
        if (_workbenchSections is not null)
        {
            if (!ReferenceEquals(_workbenchSections.DataContext, vm.Customization))
                _workbenchSections.DataContext = vm.Customization;
            _workbenchSections.Page = vm.ActivePageId;
            _workbenchSections.SearchActive = vm.IsSearching;
            _workbenchSections.SearchText = vm.SearchText;
        }
        if (_agentSettings is not null)
        {
            if (!ReferenceEquals(_agentSettings.DataContext, vm.Agent))
                _agentSettings.DataContext = vm.Agent;
            _agentSettings.Page = vm.ActivePageId;
        }
        if (_teamSettings is not null)
        {
            if (!ReferenceEquals(_teamSettings.DataContext, vm.Team))
                _teamSettings.DataContext = vm.Team;
            _teamSettings.Page = vm.ActivePageId;
        }
        if (_securityCenter is not null)
        {
            if (!ReferenceEquals(_securityCenter.DataContext, vm.Security))
                _securityCenter.DataContext = vm.Security;
            _securityCenter.Page = vm.ActivePageId;
        }
        if (_memorySettings is not null && !ReferenceEquals(_memorySettings.DataContext, vm.Memory))
            _memorySettings.DataContext = vm.Memory;
        if (vm.ShowShortcuts && vm.ShortcutsContent is ShortcutsPage shortcutsPage)
            shortcutsPage.SyncGroup(vm.ShortcutsGroupId);
    }

    private enum NavTransition { Entrance, DrillIn, DrillOut }

    private void AnimateContentIn(NavTransition kind, bool animateCrumb = false)
    {
        _contentAnim?.Dispose();
        _contentAnim = null;
        if (Motion.Reduced || Integration.MemoryProfile.DisableVisualEffects)
        {
            SettingsScrollContent.Opacity = 1;
            _contentOffset.Y = 0;
            _contentScale.ScaleX = _contentScale.ScaleY = 1;
            if (animateCrumb)
            {
                _crumbAnim?.Dispose();
                _crumbAnim = null;
                SettingsBreadcrumb.Opacity = 1;
                _crumbOffset.X = 0;
            }
            return;
        }

        var owner = TopLevel.GetTopLevel(this);
        var (startY, duration, fadeDurationMs) = kind switch
        {
            NavTransition.DrillOut => (-24.0, TimeSpan.FromMilliseconds(200), 83.0),
            _ => (48.0, Motion.Slow, 100.0),
        };
        _contentScale.ScaleX = _contentScale.ScaleY = 1;
        var fadeFraction = Math.Clamp(fadeDurationMs / duration.TotalMilliseconds, 0.2, 1.0);
        _contentAnim = Motion.AnimateValue(0, 1, duration, t =>
        {
            var move = Motion.Decelerate.Ease(t);
            var fade = Motion.Linear.Ease(Math.Clamp(t / fadeFraction, 0, 1));
            SettingsScrollContent.Opacity = (kind == NavTransition.DrillOut ? 0.35 : 0.15) +
                                            (kind == NavTransition.DrillOut ? 0.65 : 0.85) * fade;
            _contentOffset.Y = startY * (1 - move);
        }, () =>
        {
            _contentAnim = null;
            SettingsScrollContent.Opacity = 1;
            _contentOffset.Y = 0;
        }, frameOwner: owner, easing: Motion.Linear);

        if (animateCrumb)
        {
            _crumbAnim?.Dispose();
            _crumbAnim = null;
            SettingsBreadcrumb.Opacity = 1;
            _crumbOffset.X = 0;
        }
    }

    private static int PageDepth(string pageId) =>
        string.IsNullOrEmpty(pageId) ? 0 : pageId.Count(c => c == '.') + 1;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_viewModel is null) return;

        switch (args.PropertyName)
        {
            case nameof(SettingsPageViewModel.Customization):
            case nameof(SettingsPageViewModel.SearchText):
            case nameof(SettingsPageViewModel.IsSearching):
            case nameof(SettingsPageViewModel.ActiveProjectPath):
                SyncSubSectionProperties(_viewModel);
                return;

            case nameof(SettingsPageViewModel.ShortcutsContent):
                SyncActiveSection();
                return;

            case nameof(SettingsPageViewModel.ActivePageId):
            {
                var nextPage = _viewModel.CurrentPageId;
                var nextCategory = _viewModel.SelectedCategory?.Id;
                SyncNavSelection();
                if (!string.Equals(nextCategory, _displayedCategory, StringComparison.Ordinal)) return;
                if (string.Equals(nextPage, _displayedPageId, StringComparison.Ordinal)) return;
                var kind = PageDepth(nextPage) >= PageDepth(_displayedPageId)
                    ? NavTransition.DrillIn
                    : NavTransition.DrillOut;
                _displayedPageId = nextPage;
                SyncActiveSection();
                Dispatcher.UIThread.Post(() =>
                {
                    SettingsScroller.Offset = default;
                    AnimateContentIn(kind, animateCrumb: true);
                    UpdateResponsiveLayout();
                }, DispatcherPriority.Loaded);
                return;
            }

            case nameof(SettingsPageViewModel.SelectedCategory):
            {
                var nextCategory = _viewModel.SelectedCategory?.Id;
                var categoryChanged = !string.Equals(nextCategory, _displayedCategory, StringComparison.Ordinal);
                if (!categoryChanged) return;
                SyncNavSelection();
                SyncActiveSection();
                if (!_restoringScroll && _displayedCategory is { } previous) _categoryOffsets[previous] = SettingsScroller.Offset;
                _displayedCategory = nextCategory;
                _displayedPageId = _viewModel.CurrentPageId;
                var id = _displayedCategory;
                var generation = ++_scrollGeneration;
                _restoringScroll = true;
                AnimateContentIn(NavTransition.Entrance);
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scrollGeneration) return;
                    SettingsScroller.Offset = id is not null && _categoryOffsets.TryGetValue(id, out var offset) ? offset : default;
                    _restoringScroll = false;
                    UpdateResponsiveLayout();
                }, DispatcherPriority.Loaded);
                return;
            }
        }
    }

    internal void UpdateResponsiveLayout()
    {
        if (Bounds.Width <= 0) return;
        var compact = Bounds.Width < 720;
        if (_compactNavigation != compact)
        {
            _compactNavigation = compact;
            SettingsCategoryList.IsVisible = !compact;
            SettingsSearchBox.IsVisible = !compact;
            CompactSettingsCategories.IsVisible = compact;
            SettingsBody.ColumnDefinitions = new ColumnDefinitions(compact ? "*" : "300,*");
            SettingsBody.RowDefinitions = new RowDefinitions(compact ? "Auto,*" : "*");
            Grid.SetColumn(SettingsContentHost, compact ? 0 : 1);
            Grid.SetRow(SettingsContentHost, compact ? 1 : 0);
        }

        var controlBudget = Bounds.Width - 24 - (compact ? 0 : 308) - 44;
        var narrowRows = controlBudget < 640;
        foreach (var grid in this.GetVisualDescendants().OfType<Grid>().Where(x => x.Classes.Contains("settingsControlRow") || x.Classes.Contains("settingsPathRow")))
        {
            if (!_rowLayouts.TryGetValue(grid, out var original))
            {
                original = new RowLayout(grid.ColumnDefinitions, grid.RowDefinitions, grid.Children.Select(child => new Position(
                    child, Grid.GetColumn(child), Grid.GetRow(child), Grid.GetColumnSpan(child), Grid.GetRowSpan(child), child.Margin, child.HorizontalAlignment)).ToArray());
                _rowLayouts.Add(grid, original);
            }
            if (!narrowRows)
            {
                grid.ColumnDefinitions = original.Columns;
                grid.RowDefinitions = original.Rows;
                foreach (var position in original.Positions) RestorePosition(position);
                continue;
            }
            var isPath = grid.Classes.Contains("settingsPathRow");
            grid.ColumnDefinitions = new ColumnDefinitions(isPath ? "*,Auto" : "28,*");
            grid.RowDefinitions = new RowDefinitions("Auto,Auto");
            foreach (var position in original.Positions)
            {
                if (isPath)
                {
                    Grid.SetRow(position.Control, position.Column == 0 ? 0 : 1);
                    Grid.SetColumn(position.Control, position.Column == 2 ? 1 : 0);
                    Grid.SetColumnSpan(position.Control, position.Column == 0 ? 2 : 1);
                }
                else
                {
                    Grid.SetRow(position.Control, position.Column >= 2 ? 1 : 0);
                    Grid.SetColumn(position.Control, position.Column >= 2 ? 0 : position.Column);
                    Grid.SetColumnSpan(position.Control, position.Column >= 2 ? 2 : 1);
                }
                if (position.Column >= 2) position.Control.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        }
        _aboutView?.SetNarrowRows(narrowRows);
    }

    private static void RestorePosition(Position position)
    {
        Grid.SetColumn(position.Control, position.Column);
        Grid.SetRow(position.Control, position.Row);
        Grid.SetColumnSpan(position.Control, position.ColumnSpan);
        Grid.SetRowSpan(position.Control, position.RowSpan);
        position.Control.Margin = position.Margin;
        position.Control.HorizontalAlignment = position.Alignment;
    }
}
