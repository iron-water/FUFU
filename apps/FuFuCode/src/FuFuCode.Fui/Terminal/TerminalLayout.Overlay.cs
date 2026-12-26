using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private static (int Start, int Visible) PickerWindow(FuiOverlay overlay, int panelRows, int columns)
    {
        var count = overlay.Items.Count;
        if (panelRows < 4)
        {
            var compactRows = panelRows - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
            if (count == 0 || compactRows <= 1) return (0, 0);
            var compactSelected = Math.Clamp(overlay.Selected, 0, count - 1);
            var compactVisible = Math.Max(1, Math.Min(count, compactRows - 1));
            return (Math.Clamp(compactSelected - compactVisible / 2, 0, Math.Max(0, count - compactVisible)),
                compactVisible);
        }
        var bodyRows = panelRows - 2 - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
        if (count == 0 || bodyRows <= 0) return (0, 0);
        var selected = Math.Clamp(overlay.Selected, 0, count - 1);
        var split = columns >= 80 && (bodyRows >= 4 ||
            overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2);
        var visible = split
            ? Math.Max(1, Math.Min(count, bodyRows))
            : VisibleItems(overlay, bodyRows, selected);
        return (Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible)), visible);
    }

    private static int VisibleItems(FuiOverlay overlay, int bodyRows, int selected)
    {
        var detail = overlay.Kind == FuiOverlayKind.Jobs
            ? TerminalText.SingleLine(overlay.Items[selected].Detail ?? "")
            : TerminalText.SingleLine(overlay.Message ?? overlay.Items[selected].Detail ?? "");
        var hasDetail = detail.Length > 0 && bodyRows >= 2;
        return Math.Max(1, Math.Min(overlay.Items.Count, bodyRows - (hasDetail ? 1 : 0)));
    }

    private static int PickerHitColumns(FuiOverlay overlay, int panelRows, int columns)
    {
        var bodyRows = panelRows - 2 - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
        if (columns >= 80 && overlay.Items.Count > 0 &&
            (bodyRows >= 4 || overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2))
        {
            var left = PickerPanel.SplitLeftWidth(overlay, columns);
            if (columns - left - 7 >= 18) return left + 3;
        }
        return columns;
    }

    private static (int Start, int End) TextRange(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        if (index < 0) return (-1, -1);
        var start = TerminalText.Width(text.AsSpan(0, index));
        return (start, start + TerminalText.Width(value));
    }
}
