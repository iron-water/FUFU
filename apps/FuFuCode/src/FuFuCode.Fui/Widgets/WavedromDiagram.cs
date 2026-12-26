using System.Text;
using static FuFuCode.Rendering.WavedromDiagram;

namespace FuFuCode.Fui;

internal static class WavedromDiagram
{
    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error) =>
        SkiaDiagramRaster.TryRender("wavedrom", source, availableColumns, cell, isDark, out raster, out error);

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error) =>
        Rendering.WavedromDiagram.TryRenderPng(source, isDark, out error);

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 16) { error = "窗口宽度不足"; return false; }
        if (!TryParse(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Head?.Text))
            rows.Add("  ◆ " + doc.Head.Text);

        var nameW = Math.Clamp(doc.Lanes.Where(l => !l.IsSpacer).Select(l => TerminalText.Width(l.Name)).DefaultIfEmpty(4).Max(),
            4, Math.Min(16, width / 4));
        var waveBudget = Math.Max(8, width - nameW - 6);

        foreach (var lane in doc.Lanes)
        {
            if (lane.IsSpacer) { rows.Add(""); continue; }
            var sb = new StringBuilder();
            var prev = '0';
            var dataIdx = 0;
            foreach (var ch in lane.Wave)
            {
                var eff = ch == '.' ? prev : ch;
                switch (eff)
                {
                    case 'p' or 'P': sb.Append("┌┐"); break;
                    case 'n' or 'N': sb.Append("└┘"); break;
                    case '1' or 'h' or 'H' or 'u': sb.Append("▀▀"); break;
                    case '0' or 'l' or 'L' or 'd': sb.Append("▄▄"); break;
                    case 'x': sb.Append("╳╳"); break;
                    case 'z': sb.Append("──"); break;
                    case '|': sb.Append("//"); break;
                    case '=' or (>= '2' and <= '9'):
                        if (ch != '.' && dataIdx < lane.Data.Length)
                        {
                            var lbl = lane.Data[dataIdx++];
                            sb.Append('[').Append(lbl).Append(']');
                        }
                        else sb.Append("══");
                        break;
                    default: sb.Append("  "); break;
                }
                if (ch is not '.' and not '|') prev = ch;
            }
            rows.Add($"  {PadRight(TerminalText.Clip(lane.Name, nameW), nameW)} │ {TerminalText.Clip(sb.ToString(), waveBudget)}");
        }

        if (!string.IsNullOrWhiteSpace(doc.Foot?.Text))
            rows.Add("  " + doc.Foot.Text);

        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
