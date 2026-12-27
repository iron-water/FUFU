using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Linq;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Features.SettingsExperience;

/// <summary>设置左侧栏默认位置分类（Basic / Features 默认固定在侧栏；Other 默认收纳在「其他」）。</summary>
public enum SettingsNavTier
{
    Basic,
    Features,
    Other,
}

/// <summary>一条左侧栏条目的定义。Icon 为 Fluent 图标键（不含 <c>Icon.</c> 前缀）。</summary>
public sealed record SettingsNavDefinition(
    string Id,
    string Title,
    SettingsNavTier Tier,
    string SearchTerms,
    string Icon = "Settings",
    string IconColor = "");

/// <summary>二级/三级设置页路由元数据（唯一真源）。</summary>
public sealed record SettingsSubPageDefinition(
    string Id,
    string Title,
    string SearchTerms = "");

/// <summary>
/// 设置左侧栏与子页的权威目录（从 <see cref="CapabilityRegistry"/> 单表投影）。
/// </summary>
public static class SettingsNavCatalog
{
    public static readonly IReadOnlyList<SettingsNavTier> TierOrder =
    [
        SettingsNavTier.Basic,
        SettingsNavTier.Features,
        SettingsNavTier.Other,
    ];

    public static readonly IReadOnlyList<SettingsNavDefinition> All =
        CapabilityRegistry.GetNavPages()
            .Where(p => !string.Equals(p.Ref ?? p.Key["ui.page.".Length..], FuFuCode.Core.SettingsSections.Terminal, StringComparison.Ordinal))
            .Select(p => new SettingsNavDefinition(
                Id: p.Ref ?? p.Key["ui.page.".Length..],
                Title: p.Title,
                Tier: ParseTier(p.Ui?.Tier),
                SearchTerms: p.Ui?.SearchTerms ?? "",
                Icon: p.Ui?.Icon ?? "Settings",
                IconColor: ResolvePaletteColor(p.Ui?.PaletteKey)))
            .ToArray();

    public static readonly IReadOnlyList<SettingsSubPageDefinition> SubPages =
        CapabilityRegistry.GetNavSubPages()
            .Select(p => new SettingsSubPageDefinition(
                Id: p.Ref ?? p.Key["ui.subpage.".Length..],
                Title: p.Title,
                SearchTerms: p.Ui?.SearchTerms ?? ""))
            .ToArray();

    private static SettingsNavTier ParseTier(string? tier) => tier?.ToLowerInvariant() switch
    {
        "basic" => SettingsNavTier.Basic,
        "features" => SettingsNavTier.Features,
        _ => SettingsNavTier.Other,
    };

    public static string ResolvePaletteColor(string? key) => key switch
    {
        "Accent" => SettingsNavPalette.Accent,
        "Neutral" => SettingsNavPalette.Neutral,
        "Green" => SettingsNavPalette.Green,
        "Orange" => SettingsNavPalette.Orange,
        "Purple" => SettingsNavPalette.Purple,
        "Blue" => SettingsNavPalette.Blue,
        "Yellow" => SettingsNavPalette.Yellow,
        "Violet" => SettingsNavPalette.Violet,
        _ => SettingsNavPalette.Neutral,
    };

    public static string DefaultCategoryId => All[0].Id;

    public static string TierTitle(SettingsNavTier tier) => tier switch
    {
        SettingsNavTier.Basic => "基础类",
        SettingsNavTier.Features => "大功能",
        _ => "其他",
    };

    public static SettingsNavDefinition? Find(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    public static SettingsSubPageDefinition? FindSubPage(string id) =>
        SubPages.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    public static SettingsNavTier? TierOf(string id) => Find(id)?.Tier;

    /// <summary>把任意可固定路由（顶级页 / 子页 / 快捷键分组 / 扩展设置页）解析为侧栏展示元数据。</summary>
    public static SettingsNavDefinition? ResolveRouteDefinition(
        string routeId,
        Func<string, ExtensionSettingsPage?>? findExtensionPage = null,
        Func<string, string?>? fallbackTitle = null)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return null;
        if (Find(routeId) is { } top) return top;

        if (routeId.StartsWith("ext.", StringComparison.Ordinal))
        {
            var extPageId = routeId["ext.".Length..];
            var extPage = findExtensionPage?.Invoke(extPageId);
            if (extPage is null) return null;
            return new SettingsNavDefinition(
                routeId,
                extPage.Title,
                SettingsNavTier.Other,
                extPage.SearchTerms ?? extPage.Title,
                string.IsNullOrWhiteSpace(extPage.IconKey) ? "PuzzlePiece" : extPage.IconKey,
                ResolvePaletteColor(extPage.PaletteKey));
        }

        var rootId = routeId.Split('.')[0];
        var root = Find(rootId);
        if (root is null) return null;

        if (FindSubPage(routeId) is { } sub)
        {
            return new SettingsNavDefinition(
                routeId,
                sub.Title,
                SettingsNavTier.Other,
                $"{root.Title} {sub.Title} {sub.SearchTerms}".Trim(),
                root.Icon,
                root.IconColor);
        }

        if (routeId.StartsWith("shortcuts.", StringComparison.Ordinal))
        {
            var group = Uri.UnescapeDataString(routeId["shortcuts.".Length..]);
            return new SettingsNavDefinition(
                routeId,
                $"{root.Title} · {group}",
                SettingsNavTier.Other,
                $"{root.Title} {group} shortcuts 快捷键",
                root.Icon,
                root.IconColor);
        }

        var title = fallbackTitle?.Invoke(routeId);
        if (string.IsNullOrWhiteSpace(title)) return null;
        return new SettingsNavDefinition(
            routeId,
            title,
            SettingsNavTier.Other,
            $"{root.Title} {title}",
            root.Icon,
            root.IconColor);
    }
}
