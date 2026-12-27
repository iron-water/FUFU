using Fumo.Kernel;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>设置页默认布局分组：App 与 FUI 共用同一套主题目录；App 内任意面包屑页面均可自由固定到侧栏或收入「其他」。</summary>
public enum SettingsSectionTier
{
    /// <summary>基础类：外观、关于、网络、键盘、模型、智能体、团队、安全防护、储存、性能。</summary>
    Basic,

    /// <summary>大功能：扩展总览、浏览器、终端。</summary>
    Features,

    /// <summary>其他：默认收纳未定归属小功能、大型扩展内部设置与被取消固定的侧栏页。</summary>
    Other,
}

/// <summary>一个设置分区的身份（id / 标题 / 层级）。</summary>
public sealed record SettingsSectionDefinition(string Id, string Title, SettingsSectionTier Tier);

/// <summary>
/// App 与 FUI 设置页同构的主题分区目录（唯一真源）：id、标题、层级与先后顺序。
/// 权限是底层横切机制，不设独立「权限」或「高级」大杂烩页；按真实主题分治。
/// </summary>
public static class SettingsSections
{
    public const string Appearance = "appearance";
    public const string About = "about";
    public const string Network = "network";
    public const string Shortcuts = "shortcuts";
    public const string Models = "models";
    public const string Agent = "agent";
    public const string Team = "team";
    public const string Security = "security";
    public const string Storage = "storage";
    public const string Performance = "performance";
    public const string Extensions = "marketplace";
    public const string Browser = "browser";
    public const string Terminal = "terminal";
    public const string Notifications = "notifications";
    public const string Background = "background";
    public const string Config = "config";
    public const string Functions = "functions";
    public const string Memory = "memory";

    public static readonly IReadOnlyList<SettingsSectionTier> TierOrder =
        [SettingsSectionTier.Basic, SettingsSectionTier.Features, SettingsSectionTier.Other];

    public static readonly IReadOnlyList<SettingsSectionDefinition> All =
        CapabilityRegistry.GetNavPages()
            .Select(p => new SettingsSectionDefinition(
                p.Ref ?? p.Key["ui.page.".Length..],
                p.Title,
                Enum.TryParse<SettingsSectionTier>(p.Ui?.Tier, ignoreCase: true, out var tier) ? tier : SettingsSectionTier.Other))
            .ToArray();

    public static SettingsSectionDefinition? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    public static string TierTitle(SettingsSectionTier tier) => tier switch
    {
        SettingsSectionTier.Basic => "基础类",
        SettingsSectionTier.Features => "大功能",
        _ => "其他",
    };
}
