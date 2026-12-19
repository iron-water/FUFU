using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;

namespace FuFuCode.App.Views;

/// <summary>
/// Windows 设置风格的唯一布局构件来源：分组标题 + 行卡。
/// 一行 = 可选图标 + 标题/说明 + 右侧控件，或一个进入箭头（点击跳到二级页）。
/// 每项是一张独立圆角行卡，组只负责纵向节奏（8px），不包大卡。
/// 新设置页必须经这里构建行，禁止在页面里手写 settingsRow 结构。
/// </summary>
internal static class SettingsLayout
{
    private sealed class SearchTermsOwner { }

    /// <summary>供设置页搜索使用的行语义词。由标准行构件统一写入，页面不重复维护过滤条件。</summary>
    public static readonly AttachedProperty<string?> SearchTermsProperty =
        AvaloniaProperty.RegisterAttached<SearchTermsOwner, Control, string?>("SearchTerms");

    public static void SetSearchTerms(Control control, string? value) => control.SetValue(SearchTermsProperty, value);
    public static string? GetSearchTerms(Control control) => control.GetValue(SearchTermsProperty);

    /// <summary>分组标题（卡片外面）。</summary>
    public static TextBlock GroupHeader(string text, bool first = false)
    {
        var block = new TextBlock { Text = text };
        block.Classes.Add("settingsGroupHeader");
        if (first) block.Classes.Add("first");
        return block;
    }

    /// <summary>
    /// Windows 11 SettingsExpander 折叠收纳卡：顶部为「浮条」头部（可点展开/收起，带右箭头旋转），
    /// 展开后子条目平铺于同一张无缝圆角卡内，由 1px 发丝横线分隔（禁止嵌套卡片框，也禁止把分组小标题做成下拉框）。
    /// </summary>
    public static Border ExpanderCard(string title, string? description, string? summary,
        Control[] children, string? iconKey = null, bool expanded = false, string? automationId = null)
    {
        var chevronRotate = new RotateTransform(expanded ? 180 : 0);
        var chevron = new PathIcon
        {
            Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = chevronRotate,
        };
        TryGeometry("Icon.ChevronDown", chevron);
        chevron.Classes.Add("meta");

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(summary))
        {
            var summaryText = new TextBlock { Text = summary, VerticalAlignment = VerticalAlignment.Center };
            summaryText.Classes.Add("settingsRowDesc");
            right.Children.Add(summaryText);
        }
        right.Children.Add(chevron);

        var body = new StackPanel { Spacing = 0, IsVisible = expanded };
        foreach (var child in children)
        {
            child.Classes.Add("expanderChild");
            body.Children.Add(child);
        }

        var card = new Border();
        card.Classes.Add("expanderCard");

        var header = Build(title, description, right, iconKey, null);
        header.Classes.Add("clickable");
        header.Classes.Add("jumpRow");
        header.Classes.Add("expanderHeader");
        if (expanded) header.Classes.Add("expanded");
        if (header.Child is Grid headerGrid)
        {
            header.Child = null;
            headerGrid.Margin = string.IsNullOrEmpty(description) ? new Thickness(16, 8) : new Thickness(16, 12);
            var innerStroke = new Border();
            innerStroke.Classes.Add("jumpHoverInner");
            var host = new Panel();
            host.Children.Add(innerStroke);
            host.Children.Add(headerGrid);
            header.Child = host;
        }
        header.Focusable = true;
        KeyboardNavigation.SetIsTabStop(header, true);
        AutomationProperties.SetName(header, "展开或折叠 " + title);
        if (!string.IsNullOrWhiteSpace(automationId))
        {
            AutomationProperties.SetAutomationId(header, automationId);
            AutomationProperties.SetAutomationId(body, automationId + "-body");
        }

        var isExpanded = expanded;
        IDisposable? chevronAnim = null;
        void Toggle()
        {
            isExpanded = !isExpanded;
            header.Classes.Set("expanded", isExpanded);
            var targetAngle = isExpanded ? 180 : 0;
            chevronAnim?.Dispose();
            chevronAnim = null;
            if (Motion.Reduced)
            {
                chevronRotate.Angle = targetAngle;
                body.IsVisible = isExpanded;
            }
            else
            {
                chevronAnim = Motion.AnimateValue(chevronRotate.Angle, targetAngle, Motion.Base,
                    angle => chevronRotate.Angle = angle, frameOwner: TopLevel.GetTopLevel(header),
                    easing: Motion.Decelerate);
                Motion.SetVisible(body, isExpanded, offsetY: -4);
            }
        }
        header.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Space) || e.Handled) return;
            Toggle();
            e.Handled = true;
        };
        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) return;
            Toggle();
        };

        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(header);
        stack.Children.Add(body);
        card.Child = stack;
        SetSearchTerms(card, string.Join(" ", new[] { title, description, summary }
            .Where(value => !string.IsNullOrWhiteSpace(value))));
        return card;
    }

    private static void TryGeometry(string key, PathIcon icon)
    {
        Infrastructure.IconResources.Apply(icon, key);
    }

    /// <summary>
    /// 一组设置项。在默认/Win11 模式下为无边框分组容器；
    /// 在 Apple Inset Grouped / LiquidGlass 下作为一体化连续圆角卡片渲染（组内发丝分割线）。
    /// </summary>
    public static Control Group(params Control[] rows)
    {
        var inner = new StackPanel();
        inner.Classes.Add("settingsGroupList");
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            if (row is Border border)
            {
                if (index == 0) border.Classes.Add("first");
                if (index == rows.Length - 1) border.Classes.Add("last");
                else border.Classes.Add("hasDivider");
            }
            inner.Children.Add(row);
        }
        var group = new Border { Child = inner };
        group.Classes.Add("settingsGroup");
        return group;
    }

    /// <summary>普通行：标题 + 说明，右侧放控件。</summary>
    public static Border Row(string title, string? description, Control? control, string? iconKey = null)
        => Build(title, description, control, iconKey, null);

    /// <summary>
    /// 开关行：控件左侧带"开/关"状态字，且点击整行任意处都会切换开关
    /// （Windows 设置的行为：行本身就是开关的热区）。
    /// </summary>
    public static Border ToggleRow(string title, string? description, ToggleSwitch toggle,
        string? iconKey = null, string onText = "开", string offText = "关")
    {
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 20 };
        state.Classes.Add("settingsRowDesc");
        void Sync()
        {
            var on = toggle.IsChecked == true;
            state.Text = on ? onText : offText;
        }
        toggle.IsCheckedChanged += (_, _) => Sync();
        Sync();
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        host.Children.Add(state); host.Children.Add(toggle);

        var row = Build(title, description, host, iconKey, null);
        // 静条：右侧已承载开关控件，整行不悬浮不高亮不变形，仅点击空白区同步切换开关。
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            // 点在开关自身时不重复切换（控件已处理）。
            if (e.Source is ToggleSwitch or Button) return;
            if (e.Source is Visual visual && visual.GetVisualAncestors().Any(a => a is ToggleSwitch or Button)) return;
            toggle.IsChecked = toggle.IsChecked != true;
        };
        return row;
    }

    /// <summary>可点击行：右侧显示进入箭头，点击执行 open。</summary>
    public static Border ChevronRow(string title, string? description, Action open, string? iconKey = null)
    {
        var chevron = new PathIcon { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        TryGeometry("Icon.ChevronRight", chevron);
        chevron.Classes.Add("meta");
        var row = Build(title, description, chevron, iconKey, open);
        AutomationProperties.SetName(row, "打开：" + title);
        return row;
    }

    /// <summary>带行内操作控件的二级跳转行（点击行空白处触发 open，点右侧控件由控件自行处理）。</summary>
    public static Border JumpRowWithControls(string title, string? description, Control controls, Action open, string? iconKey = null)
        => Build(title, description, controls, iconKey, open);

    private static Border Build(string title, string? description, Control? control, string? iconKey, Action? open)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock { Text = title };
        titleBlock.Classes.Add("settingsRowTitle");
        text.Children.Add(titleBlock);
        if (!string.IsNullOrEmpty(description))
        {
            // Win11 设置：描述直接以次级文字渲染在标题下方——唯一的提示方式。
            var desc = new TextBlock { Text = description };
            desc.Classes.Add("settingsRowDesc");
            desc.TextTrimming = TextTrimming.None;
            text.Children.Add(desc);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        if (iconKey is not null)
        {
            var icon = new PathIcon { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
            TryGeometry("Icon." + iconKey, icon);
            icon.Classes.Add("meta");
            grid.Children.Add(icon);
        }
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (control is not null)
        {
            var host = new Border { VerticalAlignment = VerticalAlignment.Center, Child = control };
            Grid.SetColumn(host, 2); grid.Children.Add(host);
        }

        var row = new Border();
        var isCompact = string.IsNullOrEmpty(description);
        if (open is not null)
        {
            grid.Margin = isCompact ? new Thickness(16, 8) : new Thickness(16, 12);
            var innerStroke = new Border();
            innerStroke.Classes.Add("jumpHoverInner");
            var host = new Panel();
            host.Children.Add(innerStroke);
            host.Children.Add(grid);
            row.Child = host;
        }
        else
        {
            row.Child = grid;
        }
        SetSearchTerms(row, string.Join(" ", new[] { title, description }
            .Where(value => !string.IsNullOrWhiteSpace(value))));
        row.Classes.Add("settingsRow");
        // Win11 行高：带说明 64，仅标题 52。compact 只给无说明行。
        if (isCompact) row.Classes.Add("compact");
        if (open is not null)
        {
            row.Classes.Add("clickable");
            row.Classes.Add("jumpRow");
            row.Focusable = true;
            KeyboardNavigation.SetIsTabStop(row, true);
            row.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Enter or Key.Space) || e.Handled) return;
                if (e.Source is Button or ComboBox or ToggleSwitch or TextBox or Slider or CheckBox
                    || (e.Source is Visual visual && visual.GetVisualAncestors().Any(a => a is Button or ComboBox or ToggleSwitch or TextBox or Slider or CheckBox))) return;
                open();
                e.Handled = true;
            };
            row.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
                // 右侧控件（下拉、开关、按钮）自行处理点击，行不再触发跳转。
                if (e.Source is Button or ComboBox or ToggleSwitch or TextBox or Slider or CheckBox
                    || (e.Source is Visual visual && visual.GetVisualAncestors().Any(a => a is Button or ComboBox or ToggleSwitch or TextBox or Slider or CheckBox))) return;
                open();
            };
        }
        return row;
    }

    /// <summary>把换行/说明文字统一成行内说明块（用于多行补充说明）。</summary>
    public static TextBlock Note(string text, bool warning = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 8) };
        block.Classes.Add("meta");
        if (warning) block.Foreground = Application.Current?.TryGetResource("AppCriticalForeground", null, out var brush) == true ? brush as IBrush : null;
        return block;
    }
}
