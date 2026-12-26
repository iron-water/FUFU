using static FuFuCode.Rendering.PlotDiagram;

namespace FuFuCode.Fui;

internal static class PlotDiagram
{
    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error) =>
        SkiaDiagramRaster.TryRender("plot", source, availableColumns, cell, isDark, out raster, out error);

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error) =>
        Rendering.PlotDiagram.TryRenderPng(source, isDark, out error);

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParse(source, out var spec, out error) || spec is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(spec.Title))
            rows.Add("  ◆ " + spec.Title);

        if (spec.Kind == ChartKind.Pie)
        {
            var slices = CollectPieSlices(spec);
            var sum = Math.Max(1e-9, slices.Sum(s => s.Value));
            var labelW = Math.Clamp(slices.Max(s => TerminalText.Width(s.Label)), 4, Math.Min(18, width / 3));
            var barW = Math.Max(6, width - labelW - 14);
            foreach (var (lbl, val, _) in slices)
            {
                var pct = val / sum * 100.0;
                var len = Math.Max(1, (int)Math.Round(val / sum * barW));
                rows.Add($"  {PadRight(TerminalText.Clip(lbl, labelW), labelW)} │ {new string('█', len)} {pct:0.0}%");
            }
        }
        else
        {
            var maxAbs = Math.Max(1e-9, spec.Series.SelectMany(s => s.Points).Select(p => Math.Abs(p.Y)).DefaultIfEmpty(1).Max());
            var labelW = Math.Clamp(spec.Labels.Select(l => TerminalText.Width(l)).DefaultIfEmpty(4).Max(), 4, Math.Clamp(width / 4, 4, 14));
            var barW = Math.Max(6, width - labelW - 14);
            foreach (var s in spec.Series)
            {
                if (spec.Series.Count > 1) rows.Add("  ▸ " + s.Name);
                for (var i = 0; i < Math.Min(s.Points.Count, 12); i++)
                {
                    var pt = s.Points[i];
                    var lbl = i < spec.Labels.Count ? spec.Labels[i] : FormatNum(pt.X);
                    var len = Math.Clamp((int)Math.Round(Math.Max(0, pt.Y) / maxAbs * barW), 0, barW);
                    var bar = spec.Kind is ChartKind.Line or ChartKind.Scatter
                        ? (len > 0 ? new string('─', Math.Max(0, len - 1)) + "●" : "●")
                        : new string('█', len);
                    rows.Add($"  {PadRight(TerminalText.Clip(lbl, labelW), labelW)} │ {bar} {FormatNum(pt.Y)}");
                }
            }
        }

        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
