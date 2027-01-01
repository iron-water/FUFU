using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.VisualTree;

namespace FuFuCode.App.Views;

/// <summary>
/// 单个会话窗口内富内容插件与当前会话之间的实例级窄接口（消除进程级静态全局委托串台）。
///
/// 回调通过 Avalonia 继承附加属性挂在对应的 <see cref="ChatPage"/> 视觉树上；
/// 多窗口并存时每个窗口各自解析到自身 <see cref="ChatPage"/> 的处理器，互不劫持、关闭互不清空。
/// </summary>
public sealed record PluginContentHandler(
    Func<string, Task<bool>> SubmitAsync,
    Action<string> InsertDraft)
{
    public static PluginContentHandler Empty { get; } = new(_ => Task.FromResult(false), _ => { });
}

public static class PluginContentBridge
{
    public static readonly AttachedProperty<PluginContentHandler?> HandlerProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, PluginContentHandler?>(
            "Handler", typeof(PluginContentBridge), defaultValue: null, inherits: true);

    public static void SetHandler(AvaloniaObject target, PluginContentHandler? handler) =>
        target.SetValue(HandlerProperty, handler);

    public static PluginContentHandler? GetHandler(AvaloniaObject target) =>
        target.GetValue(HandlerProperty);

    public static PluginContentHandler Resolve(Visual? origin)
    {
        if (origin is not null)
        {
            if (GetHandler(origin) is { } inherited) return inherited;
            foreach (var ancestor in origin.GetVisualAncestors())
            {
                if (ancestor is AvaloniaObject obj && GetHandler(obj) is { } found)
                    return found;
            }
        }
        return PluginContentHandler.Empty;
    }
}
