using System;
using Avalonia;
using Avalonia.Markup.Xaml.Styling;

namespace FuFuCode.App.Infrastructure;

/// <summary>
/// 将视图专属的 <c>Styles/*.axaml</c> 挂到拥有该子树的宿主控件上，而非堆进全局 <c>Application.Styles</c>。
/// Avalonia 会对作用域内每个同型控件为类/后代选择器创建 <c>StyleInstance</c>、<c>StyleClassActivator</c>
/// 与 <c>DynamicResourceExpression</c>；按宿主作用域隔离可在完整保留动态主题与外观切换能力的前提下，
/// 消除聊天时间线等高频控件树上的无关样式扇出。
/// </summary>
internal static class ScopedStyles
{
    private static readonly Uri BaseUri = new("avares://FuFuCode.App/");

    internal static void Attach(StyledElement target, string styleFileName)
    {
        var source = new Uri(BaseUri, "Styles/" + styleFileName);
        foreach (var existing in target.Styles)
        {
            if (existing is StyleInclude include && include.Source == source)
                return;
        }
        target.Styles.Add(new StyleInclude(BaseUri) { Source = source });
    }
}
