using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

/// <summary>
/// 统一权限锁图标控件（三态：自由 LockOpen / 锁定 LockClosed / 范围锁 LockBounded）。
/// 极简图标态，点击弹出轻浮层切换开关锁/范围锁与项目层锁，底层直连 <see cref="IPermissionLocks"/>。
/// </summary>
internal static class SettingsLockControl
{
    public static Button Create(
        RegistryEntry entry,
        IPermissionLocks? locks,
        Func<JsonElement?>? readCurrentValue = null,
        Action<string>? onError = null,
        Action? onChanged = null,
        string? automationId = null)
    {
        var icon = new PathIcon
        {
            Width = 14,
            Height = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Width = 28,
            Height = 28,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = icon,
            IsEnabled = locks is not null && entry.Lockable,
        };
        button.Classes.Add("iconButton");
        button.Classes.Add("subtle");
        if (!string.IsNullOrWhiteSpace(automationId))
            AutomationProperties.SetAutomationId(button, automationId);

        if (locks is not null && entry.Lockable)
        {
            button.Click += (_, _) => ShowFlyout(button, entry, locks, readCurrentValue, onError, () =>
            {
                Refresh(button, entry, locks);
                onChanged?.Invoke();
            });
        }

        Refresh(button, entry, locks);
        return button;
    }

    public static void Refresh(Button button, RegistryEntry entry, IPermissionLocks? locks)
    {
        if (button.Content is not PathIcon icon)
        {
            icon = new PathIcon { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            button.Content = icon;
        }
        if (locks is null || !entry.Lockable)
        {
            IconResources.Apply(icon, "Icon.LockOpen");
            icon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension("AppTextDim"));
            ToolTip.SetTip(button, entry.Lockable ? "不可用" : "只读");
            AutomationProperties.SetName(button, $"{entry.Title} 锁不可用");
            return;
        }
        var res = locks.Resolve(entry.Key);
        var (iconKey, brushKey, stateLabel) = res.State switch
        {
            PermissionLockState.Locked => ("Icon.LockClosed", "AppAccent", "已锁"),
            PermissionLockState.Bounded => ("Icon.LockBounded", "AppCautionForeground", "范围锁"),
            _ => ("Icon.LockOpen", "AppTextSecondary", "自由"),
        };
        IconResources.Apply(icon, iconKey);
        icon.Bind(PathIcon.ForegroundProperty, new DynamicResourceExtension(brushKey));
        ToolTip.SetTip(button, BuildTooltip(res));
        AutomationProperties.SetName(button, $"{entry.Title} {stateLabel}");
    }

    private static string BuildTooltip(PermissionLockResolution res)
    {
        var layer = string.IsNullOrWhiteSpace(res.Layer) ? "" : $" · {res.Layer}";
        return res.State switch
        {
            PermissionLockState.Locked => $"已锁{layer}",
            PermissionLockState.Bounded => res.Bound is { } b ? $"范围：{PermissionLockBound.Format(b)}{layer}" : $"范围锁{layer}",
            _ => "自由",
        };
    }

    private static void ShowFlyout(
        Button anchor,
        RegistryEntry entry,
        IPermissionLocks locks,
        Func<JsonElement?>? readCurrentValue,
        Action<string>? onError,
        Action refreshAll)
    {
        var res = locks.Resolve(entry.Key);
        var panel = new StackPanel { Spacing = 8, MaxWidth = 280 };

        var header = new TextBlock { Text = entry.Title, TextWrapping = TextWrapping.Wrap };
        header.Classes.Add("bodyStrong");
        panel.Children.Add(header);

        var detail = new TextBlock
        {
            Text = FormatStateText(res),
            IsVisible = !res.IsFree,
            TextWrapping = TextWrapping.Wrap,
        };
        detail.Classes.Add("caption");
        panel.Children.Add(detail);

        var errorText = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        errorText.Classes.Add("caption");

        var projectCheck = new CheckBox
        {
            Content = "仅当前项目",
            IsChecked = string.Equals(res.Layer, "project", StringComparison.OrdinalIgnoreCase),
            IsVisible = locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath),
        };
        panel.Children.Add(projectCheck);

        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedRight };

        void ApplyResult(PermissionLockResult result)
        {
            if (!result.Success)
            {
                errorText.Text = result.Message;
                errorText.IsVisible = true;
                onError?.Invoke(result.Message);
                return;
            }
            flyout.Hide();
            refreshAll();
        }

        var useProject = () => projectCheck.IsChecked == true;
        var currentVal = readCurrentValue?.Invoke();

        var freeBtn = new Button { Content = "自由", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (res.IsFree) freeBtn.Classes.Add("accent");
        freeBtn.Click += (_, _) =>
        {
            var targetProject = useProject();
            var r = targetProject ? locks.ClearProject(entry.Key) : locks.ClearHuman(entry.Key);
            if (!r.Success)
            {
                ApplyResult(r);
                return;
            }
            var after = locks.Resolve(entry.Key);
            if (!after.IsFree)
            {
                refreshAll();
                detail.Text = FormatStateText(after);
                detail.IsVisible = true;
                errorText.Text = targetProject ? "全局锁仍生效" : "项目或会话锁仍生效";
                errorText.IsVisible = true;
                return;
            }
            ApplyResult(r);
        };

        var lockBtn = new Button { Content = "锁定", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (res.IsLocked) lockBtn.Classes.Add("accent");
        lockBtn.Click += (_, _) =>
        {
            var spec = new LockSpec(PermissionLockState.Locked, CurrentValue: currentVal);
            ApplyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
        };

        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { freeBtn, lockBtn },
        });

        AddBoundedSection(panel, entry, res, useProject, currentVal, locks, ApplyResult, errorText);

        panel.Children.Add(errorText);
        flyout.ShowAt(anchor);
    }

    private static void AddBoundedSection(
        StackPanel panel,
        RegistryEntry entry,
        PermissionLockResolution res,
        Func<bool> useProject,
        JsonElement? currentVal,
        IPermissionLocks locks,
        Action<PermissionLockResult> applyResult,
        TextBlock errorText)
    {
        if (entry.Schema is not { ValueKind: JsonValueKind.Object } schema) return;

        // 1. 枚举白名单范围锁
        if (schema.TryGetProperty("enum", out var enumEl) && enumEl.ValueKind == JsonValueKind.Array)
        {
            var allowedSet = ReadEnumBoundSet(res.Bound);
            var options = enumEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
            if (options.Length < 2) return;

            var sectionTitle = new TextBlock { Text = "允许值" };
            sectionTitle.Classes.Add("caption");
            panel.Children.Add(sectionTitle);

            var boxes = new List<(string Value, CheckBox Box)>();
            foreach (var opt in options)
            {
                var label = entry.Ui?.ChoiceItems?.FirstOrDefault(c => string.Equals(c.Value, opt, StringComparison.OrdinalIgnoreCase))?.Label
                            ?? opt;
                var box = new CheckBox
                {
                    Content = label,
                    IsChecked = allowedSet is null || allowedSet.Contains(opt),
                };
                boxes.Add((opt, box));
                panel.Children.Add(box);
            }

            var applyBtn = new Button { Content = "应用", HorizontalAlignment = HorizontalAlignment.Left };
            applyBtn.Click += (_, _) =>
            {
                var selected = boxes.Where(x => x.Box.IsChecked == true).Select(x => x.Value).ToArray();
                if (selected.Length == 0)
                {
                    errorText.Text = "至少勾选 1 项";
                    errorText.IsVisible = true;
                    return;
                }
                var bound = JsonSerializer.SerializeToElement(new { @enum = selected });
                var safeCur = currentVal is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : currentVal;
                var spec = new LockSpec(PermissionLockState.Bounded, bound, CurrentValue: safeCur);
                applyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
            };
            panel.Children.Add(applyBtn);
            return;
        }

        // 2. 数值区间范围锁
        var kind = ReadSchemaPrimaryType(schema);
        if (kind is "integer" or "number")
        {
            var schemaMin = schema.TryGetProperty("minimum", out var mn) && mn.TryGetDouble(out var mnv) ? mnv : 0d;
            var schemaMax = schema.TryGetProperty("maximum", out var mx) && mx.TryGetDouble(out var mxv) ? mxv : 100000d;
            var curMin = res.Bound is { ValueKind: JsonValueKind.Object } rb && rb.TryGetProperty("minimum", out var rmn) && rmn.TryGetDouble(out var rmnv) ? rmnv : schemaMin;
            var curMax = res.Bound is { ValueKind: JsonValueKind.Object } rb2 && rb2.TryGetProperty("maximum", out var rmx) && rmx.TryGetDouble(out var rmxv) ? rmxv : schemaMax;

            var sectionTitle = new TextBlock { Text = "允许范围" };
            sectionTitle.Classes.Add("caption");
            panel.Children.Add(sectionTitle);

            var minBox = new NumericUpDown
            {
                Minimum = (decimal)schemaMin,
                Maximum = (decimal)schemaMax,
                Value = (decimal)Math.Clamp(curMin, schemaMin, schemaMax),
                Width = 112,
                FormatString = kind == "integer" ? "0" : "0.##",
            };
            var maxBox = new NumericUpDown
            {
                Minimum = (decimal)schemaMin,
                Maximum = (decimal)schemaMax,
                Value = (decimal)Math.Clamp(curMax, schemaMin, schemaMax),
                Width = 112,
                FormatString = kind == "integer" ? "0" : "0.##",
            };
            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { minBox, new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center }, maxBox },
            });

            var applyBtn = new Button { Content = "应用", HorizontalAlignment = HorizontalAlignment.Left };
            applyBtn.Click += (_, _) =>
            {
                var lo = (double)(minBox.Value ?? (decimal)schemaMin);
                var hi = (double)(maxBox.Value ?? (decimal)schemaMax);
                if (lo > hi)
                {
                    errorText.Text = "下限不能大于上限";
                    errorText.IsVisible = true;
                    return;
                }
                var bound = kind == "integer"
                    ? JsonSerializer.SerializeToElement(new { minimum = (long)Math.Round(lo), maximum = (long)Math.Round(hi) })
                    : JsonSerializer.SerializeToElement(new { minimum = lo, maximum = hi });
                var safeCur = currentVal is { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : currentVal;
                var spec = new LockSpec(PermissionLockState.Bounded, bound, CurrentValue: safeCur);
                applyResult(useProject() ? locks.SetProject(entry.Key, spec) : locks.SetHuman(entry.Key, spec));
            };
            panel.Children.Add(applyBtn);
        }
    }

    private static HashSet<string>? ReadEnumBoundSet(JsonElement? bound)
    {
        if (bound is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("enum", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        return new HashSet<string>(
            arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string? ReadSchemaPrimaryType(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var t)) return null;
        if (t.ValueKind == JsonValueKind.String) return t.GetString();
        if (t.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in t.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() != "null")
                    return item.GetString();
            }
        }
        return null;
    }

    private static string FormatStateText(PermissionLockResolution res) => res.State switch
    {
        PermissionLockState.Locked => $"已锁 · {res.Layer ?? "global"}",
        PermissionLockState.Bounded => $"范围：{(res.Bound is { } b ? PermissionLockBound.Format(b) : "")} · {res.Layer ?? "global"}",
        _ => "自由",
    };
}
