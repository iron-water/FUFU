using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.SettingsExperience;

namespace FuFuCode.App.ViewModels;

/// <summary>
/// 统一面包屑页面固定与「其他」收纳桶路由：
/// 侧栏 = (默认固定 \ Unpinned) + Pinned（含任意子页/扩展设置页）+ 「其他」。
/// 「其他」= 默认未固定项 + 大型扩展设置页 + 用户取消固定的默认项。
/// </summary>
public sealed partial class SettingsPageViewModel
{
    public ObservableCollection<SettingsRelatedLink> RelatedLinks { get; } = new();
    public bool HasRelatedSettings => RelatedLinks.Count > 0;

    private SettingsNavPreferenceStore _navStore = new(null);
    public event EventHandler? NavigationRebuilt;

    public const string OtherHubId = "other";

    internal IReadOnlyList<ExtensionSettingsPage> EnumerateExtensionSettingsPages()
    {
        var host = ResolveExtensionHost();
        if (host is null) return [];
        return host.SettingsPages.Entries
            .Select(e => e.Item)
            .OrderBy(p => p.Order)
            .ThenBy(p => p.Title, StringComparer.CurrentCulture)
            .ToArray();
    }

    internal ExtensionSettingsPage? FindExtensionSettingsPage(string pageId) =>
        EnumerateExtensionSettingsPages()
            .FirstOrDefault(p => string.Equals(p.PageId, pageId, StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    public void SelectCategory(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        NavigateTo(id);
    }

    internal void RaiseNavigationRebuilt() => NavigationRebuilt?.Invoke(this, EventArgs.Empty);

    public void AttachNavPreference(string? dataRoot)
    {
        _navStore.Changed -= OnNavPreferenceChanged;
        _navStore = new SettingsNavPreferenceStore(dataRoot);
        _navStore.Changed += OnNavPreferenceChanged;
        RebuildCategories();
    }

    public void RefreshNavPreference()
    {
        _navStore.Reload();
        var projectRoot = ResolveActiveProjectPath();
        Security.SetProjectRoot(projectRoot);
        Agent.SetProjectRoot(projectRoot);
        Team.SetProjectRoot(projectRoot);
        RebuildCategories();
    }

    private void OnNavPreferenceChanged(SettingsNavPreference preference) => RebuildCategories();

    internal SettingsNavPreference NavPreference => _navStore.Current;

    private void RebuildCategories()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(RebuildCategories);
            return;
        }
        UpdateCategoryFilter();
    }

    /// <summary>一级侧栏条目流：(默认固定 \ Unpinned) + Pinned（含子页与大型扩展页）+ 「其他」。</summary>
    internal static IEnumerable<SettingsCategoryViewModel> EnumerateSidebarItems(
        SettingsNavPreference preference,
        IReadOnlyList<ExtensionSettingsPage>? extensionPages = null,
        Func<string, string?>? fallbackTitle = null)
    {
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in SettingsNavCatalog.All)
        {
            if (SettingsNavPreference.IsDefaultPinned(definition.Id) && preference.IsPinned(definition.Id) && emitted.Add(definition.Id))
                yield return ToCategory(definition, preference);
        }

        ExtensionSettingsPage? LookupExt(string extId) =>
            extensionPages?.FirstOrDefault(p => string.Equals(p.PageId, extId, StringComparison.OrdinalIgnoreCase));

        foreach (var routeId in preference.Pinned)
        {
            if (!emitted.Add(routeId)) continue;
            var def = SettingsNavCatalog.ResolveRouteDefinition(routeId, LookupExt, fallbackTitle);
            if (def is not null)
                yield return ToCategory(def, preference);
        }

        yield return OtherHubItem();
    }

    private static SettingsCategoryViewModel OtherHubItem() =>
        new(OtherHubId, "其他", "通知 配置 记忆 后台 会话 扩展 other misc",
            "AppsList", SettingsNavPalette.Neutral, SettingsNavTier.Basic, SettingsNavTier.Basic);

    /// <summary>「其他」收纳桶：默认未固定功能 + 大型扩展内部设置 + 用户取消固定的默认分类。</summary>
    public IReadOnlyList<SettingsCategoryViewModel> OtherHubItems
    {
        get
        {
            var pref = _navStore.Current;
            var result = new List<SettingsCategoryViewModel>();

            // 1. 默认未固定（Other）且未被用户固定的功能
            foreach (var d in SettingsNavCatalog.All)
            {
                if (d.Tier == SettingsNavTier.Other && !pref.IsPinned(d.Id))
                    result.Add(ToCategory(d, pref));
            }

            // 2. 大型扩展独立设置页（未被用户固定到侧栏）
            foreach (var ext in EnumerateExtensionSettingsPages())
            {
                var routeId = "ext." + ext.PageId;
                if (!pref.IsPinned(routeId))
                    result.Add(ToExtensionCategory(ext, pref));
            }

            // 3. 用户取消固定的默认侧栏页面（如外观、关于等）
            foreach (var id in pref.Unpinned)
            {
                if (SettingsNavCatalog.Find(id) is { } d)
                    result.Add(ToCategory(d, pref));
            }

            return result;
        }
    }

    internal static SettingsCategoryViewModel ToCategory(SettingsNavDefinition definition, SettingsNavPreference preference) =>
        new(definition.Id, definition.Title, definition.SearchTerms, definition.Icon, definition.IconColor,
            preference.EffectiveTier(definition.Id), definition.Tier);

    private static SettingsCategoryViewModel ToExtensionCategory(ExtensionSettingsPage ext, SettingsNavPreference preference) =>
        new("ext." + ext.PageId, ext.Title, ext.SearchTerms ?? ext.Title,
            string.IsNullOrWhiteSpace(ext.IconKey) ? "PuzzlePiece" : ext.IconKey,
            SettingsNavCatalog.ResolvePaletteColor(ext.PaletteKey),
            preference.EffectiveTier("ext." + ext.PageId),
            SettingsNavTier.Other);

    /// <summary>当前面包屑页能否固定到侧栏（除「其他」桶自身外，所有页面均可）。</summary>
    public bool CanPinCurrentPage => SettingsNavPreference.CanPin(ActivePageId);

    /// <summary>当前面包屑页是否已固定在侧栏。</summary>
    public bool IsCurrentPagePinned => _navStore.Current.IsPinned(ActivePageId);

    public string CurrentPinToolTip => IsCurrentPagePinned ? "取消固定到侧栏" : "固定到侧栏";

    [RelayCommand]
    private void ToggleNavTier(SettingsCategoryViewModel? category)
    {
        if (category is null || !SettingsNavPreference.CanPin(category.Id)) return;
        _navStore.Save(_navStore.Current.TogglePin(category.Id));
        NotifyPinState();
    }

    [RelayCommand]
    private void ToggleCurrentPin()
    {
        var route = ActivePageId;
        if (!SettingsNavPreference.CanPin(route)) return;
        _navStore.Save(_navStore.Current.TogglePin(route));
        NotifyPinState();
    }

    private void NotifyPinState()
    {
        OnPropertyChanged(nameof(CanPinCurrentPage));
        OnPropertyChanged(nameof(IsCurrentPagePinned));
        OnPropertyChanged(nameof(CurrentPinToolTip));
        OnPropertyChanged(nameof(Breadcrumb));
        OnPropertyChanged(nameof(BreadcrumbTrail));
        OnPropertyChanged(nameof(OtherHubItems));
    }

    /// <summary>
    /// 统一原子路由跳转：支持顶级分类、任意二级/三级子页、快捷键分组、大型扩展设置页（ext.*）与「其他」。
    /// </summary>
    public void NavigateTo(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (SearchText.Length > 0) SearchText = string.Empty;

        if (string.Equals(id, OtherHubId, StringComparison.Ordinal))
        {
            CurrentPageId = "";
            SelectedCategory = FilteredCategories.FirstOrDefault(c => c.Id == OtherHubId) ?? OtherHubItem();
            NotifyPageState();
            return;
        }

        if (id.StartsWith("ext.", StringComparison.Ordinal))
        {
            var extPage = FindExtensionSettingsPage(id["ext.".Length..]);
            if (extPage is null) return;
            CurrentPageId = "";
            SelectedCategory = ToExtensionCategory(extPage, _navStore.Current);
            NotifyPageState();
            return;
        }

        var rootId = SettingsNavCatalog.Find(id)?.Id ?? SettingsNavCatalog.Find(id.Split('.')[0])?.Id;
        if (rootId is null) return;

        var rootDef = SettingsNavCatalog.Find(rootId)!;
        var targetSubPage = string.Equals(id, rootId, StringComparison.Ordinal) ? "" : id;
        var rootCategory = FilteredCategories.FirstOrDefault(c => c.Id == rootId)
            ?? ToCategory(rootDef, _navStore.Current);

        if (SelectedCategory?.Id != rootId)
            SelectedCategory = rootCategory;
        if (!string.Equals(CurrentPageId, targetSubPage, StringComparison.Ordinal))
            CurrentPageId = targetSubPage;
        NotifyPageState();
    }

    [RelayCommand]
    private void OpenNotificationChannels() => NavigateTo("functions.floating");

    [RelayCommand]
    private void OpenRelated(SettingsRelatedLink? link)
    {
        if (link is null) return;
        NavigateTo(link.Id);
    }

    private void RebuildRelatedLinks()
    {
        RelatedLinks.Clear();
        foreach (var link in SettingsRelatedSettings.For(SelectedCategory?.Id))
            RelatedLinks.Add(link);
        OnPropertyChanged(nameof(HasRelatedSettings));
    }
}
