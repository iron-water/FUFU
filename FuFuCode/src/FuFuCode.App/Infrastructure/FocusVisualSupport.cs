using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;

namespace FuFuCode.App.Infrastructure;

/// <summary>
/// 基础焦点视觉支持：
/// 1. 确保 AdornerLayer.DefaultFocusAdorner 始终关闭裁剪（AdornerLayer.IsClipEnabled=False），
///    并按被聚焦控件的实际圆角同步内外同心圆角（FocusVisualMargin=-3、外 2px 对比色 + 内 1px 反向间隔）；
/// 2. 为非透明内嵌的 TextBox 在聚焦态于 AdornerLayer 上叠画 WinUI 3 同款底边 2px 主题色指示线，
///    同时保持上/左/右 1px 中性立体边框不被整框染色。
/// </summary>
internal static class FocusVisualSupport
{
    private static readonly ConditionalWeakTable<TextBox, UnderlineState> Underlines = new();
    private static bool _installed;

    private sealed class UnderlineState
    {
        public AdornerLayer? Layer;
        public Border? Bar;
    }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        AdornerLayer.AdornedElementProperty.Changed.AddClassHandler<Border>(OnAdornedElementChanged);
        InputElement.IsKeyboardFocusWithinProperty.Changed.AddClassHandler<TextBox>(OnTextBoxFocusWithinChanged);
    }

    private static void OnAdornedElementChanged(Border outer, AvaloniaPropertyChangedEventArgs e)
    {
        if (!outer.Classes.Contains("focusAdorner")) return;
        AdornerLayer.SetIsClipEnabled(outer, false);
        if (e.NewValue is not Control target) return;

        var radius = ResolveFocusCornerRadius(target);
        outer.CornerRadius = ExpandRadius(radius, 3);
        if (outer.Child is Border inner)
            inner.CornerRadius = ExpandRadius(radius, 1);
    }

    private static CornerRadius ResolveFocusCornerRadius(Control target) => target switch
    {
        ToggleSwitch => new CornerRadius(4),
        TemplatedControl tc => tc.CornerRadius,
        Border border => border.CornerRadius,
        _ => new CornerRadius(4),
    };

    private static CornerRadius ExpandRadius(CornerRadius r, double delta) => new(
        ExpandCorner(r.TopLeft, delta),
        ExpandCorner(r.TopRight, delta),
        ExpandCorner(r.BottomRight, delta),
        ExpandCorner(r.BottomLeft, delta));

    private static double ExpandCorner(double value, double delta) => value <= 0 ? 0 : value + delta;

    private static void OnTextBoxFocusWithinChanged(TextBox textBox, AvaloniaPropertyChangedEventArgs e)
    {
        if (textBox.Classes.Contains("composerInput") || textBox.Classes.Contains("flatInput"))
        {
            DetachUnderline(textBox);
            return;
        }

        if (e.NewValue is true && textBox.IsEffectivelyVisible)
            AttachUnderline(textBox);
        else
            DetachUnderline(textBox);
    }

    private static void AttachUnderline(TextBox textBox)
    {
        var layer = AdornerLayer.GetAdornerLayer(textBox);
        if (layer is null) return;

        var state = Underlines.GetOrCreateValue(textBox);
        var r = textBox.CornerRadius;
        if (state.Bar is not null && ReferenceEquals(state.Layer, layer))
        {
            state.Bar.CornerRadius = new CornerRadius(0, 0, r.BottomRight, r.BottomLeft);
            return;
        }

        DetachUnderline(textBox);
        var bar = new Border
        {
            Height = 2,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(0, 0, r.BottomRight, r.BottomLeft),
            IsHitTestVisible = false,
        };
        bar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentFillColorDefaultBrush"));

        AdornerLayer.SetAdornedElement(bar, textBox);
        AdornerLayer.SetIsClipEnabled(bar, true);
        layer.Children.Add(bar);

        state.Layer = layer;
        state.Bar = bar;
        textBox.DetachedFromVisualTree += OnTextBoxDetached;
    }

    private static void OnTextBoxDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextBox textBox)
            DetachUnderline(textBox);
    }

    private static void DetachUnderline(TextBox textBox)
    {
        textBox.DetachedFromVisualTree -= OnTextBoxDetached;
        if (!Underlines.TryGetValue(textBox, out var state)) return;
        if (state.Layer is { } layer && state.Bar is { } bar)
        {
            layer.Children.Remove(bar);
            AdornerLayer.SetAdornedElement(bar, null);
        }
        state.Layer = null;
        state.Bar = null;
    }
}
