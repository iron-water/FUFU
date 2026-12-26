using Fumo.Extensions;

namespace FuFuCode.Extensions.Sdk;

public enum SidebarZone
{
    Left,
    Right,
    Bottom,
}

public enum SidebarPanelTone
{
    Plain,
    Quiet,
    Header,
    Info,
    Success,
    Warning,
    Error,
    Accent,
}

/// <summary>声明式侧栏的一行富文本与可选行级交互动作。</summary>
public sealed record SidebarPanelLine(
    string Text,
    SidebarPanelTone Tone = SidebarPanelTone.Plain,
    string? ActionId = null);

/// <summary>扩展面板在双端侧栏中的呈现元数据。</summary>
public sealed record SidebarPanelOptions(
    bool ShowInSidebar = true,
    string Icon = "◫",
    string AppIconKey = "AppsList",
    string ShortTitle = "",
    SidebarZone DefaultZone = SidebarZone.Right,
    int Order = 100,
    string? FullscreenCommand = null,
    IReadOnlyList<string>? Aliases = null);

public sealed record ExtensionPanelMetric(string Label, string Value);

public sealed record ExtensionPanelAction(
    string Id,
    string Label,
    Func<CancellationToken, ValueTask<string>> ExecuteAsync);

public sealed record ExtensionPanelSnapshot(
    string Title,
    IReadOnlyList<ExtensionPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<ExtensionPanelAction> Actions,
    string? Badge = null,
    IReadOnlyList<SidebarPanelLine>? Lines = null);

/// <summary>扩展的声明式数据面板，提供侧栏选项且 <see cref="SidebarPanelOptions.ShowInSidebar"/> 为 true 时挂载到侧边栏。</summary>
public sealed record ExtensionPanel(
    string PanelId,
    string Title,
    Func<ExtensionPanelSnapshot> BuildSnapshot,
    SidebarPanelOptions? Sidebar = null)
{
    public bool IsSidebarPanel => Sidebar?.ShowInSidebar == true;
}

public static class ExtensionPanelExtensions
{
    public static void AddPanel(this IExtensionScope scope, ExtensionPanel panel) => scope.Contribute(panel);
}
