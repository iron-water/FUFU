using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace FuFuCode.App.Views;

/// <summary>
/// 代码构建对话框的统一外观：对话框底色、标题区与底部操作条。
/// 此前各调用点各自 new Window，未设置背景，深色主题下会出现纯黑窗口，
/// 与设置页/主窗口的视觉语言不一致。
/// </summary>
internal static class AppDialog
{
    /// <summary>创建带应用对话框底色、居中、随内容高度的窗口。</summary>
    public static Window Create(string title, double width)
    {
        var dialog = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        dialog.Bind(Window.BackgroundProperty, new DynamicResourceExtension("AppDialogBackground"));
        return dialog;
    }

    /// <summary>标题区：Win11 时间点还原风格，20px SemiBold 标题 + 可选图标与说明。</summary>
    public static Control Header(string iconResourceKey, string title, string description)
    {
        var glyph = new PathIcon { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        Infrastructure.IconResources.Apply(glyph, iconResourceKey);
        glyph.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension("AppTextPrimary"));

        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = title, Classes = { "subtitle" } });
        if (!string.IsNullOrWhiteSpace(description))
            texts.Children.Add(new TextBlock { Text = description, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap });

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(24, 20, 24, 16),
        };
        row.Children.Add(glyph);
        row.Children.Add(texts);
        return row;
    }

    /// <summary>底部操作条：对齐 Windows「时间点还原」实色底条 + 1px 顶发丝线 + 等宽平铺按钮。</summary>
    public static Border Footer(params Control[] actions)
    {
        var buttons = new Grid
        {
            ColumnSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (var i = 0; i < actions.Length; i++)
        {
            buttons.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var action = actions[i];
            action.HorizontalAlignment = HorizontalAlignment.Stretch;
            action.VerticalAlignment = VerticalAlignment.Center;
            if (action is Button button)
            {
                button.Height = 32;
                button.MinWidth = 0;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                button.Padding = new Thickness(16, 0);
            }
            Grid.SetColumn(action, i);
            buttons.Children.Add(action);
        }

        var footer = new Border
        {
            Padding = new Thickness(24, 16),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = buttons,
        };
        footer.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AppDialogFooterBackground"));
        footer.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppDividerSubtle"));
        return footer;
    }

    /// <summary>表单主体：统一左右 24px 边距，内部以 12px 间距排布 4px 圆角卡片。</summary>
    public static Control Body(Control content) =>
        new Border { Margin = new Thickness(24, 0, 24, 20), Child = content };

    /// <summary>对话框内卡片容器（4px 圆角 + 1px 细描边，对齐 Win11 时间点还原）。</summary>
    public static Control Card(Control content)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12),
            Child = content,
        };
        card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AppCardBackground"));
        card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("AppCardStroke"));
        card.Bind(Border.CornerRadiusProperty, new DynamicResourceExtension("ControlCornerRadius"));
        return card;
    }
}
