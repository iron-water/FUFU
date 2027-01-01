namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private TerminalFrame ArrangeRichViewportWorkspace(TuiView view, FuiRichViewport viewport, int width, int height,
        ImageCells? cell)
    {
        var totalColumns = Math.Max(1, width - 1);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var themeKey = view.Theme ?? "auto";
        var palette = TuiTheme.FromEnvironment(themeKey).Palette;
        var isDark = palette switch
        {
            TuiPalette.Light => false,
            TuiPalette.Dark => true,
            _ => cell is { } c ? FuiDiagramHost.IsDarkBackground(c.Background) : true
        };

        var painted = viewport.RenderRegion(totalColumns, height, isDark, cell,
            out var barRow, out var barZones, out var tabRow, out var tabZones, out var contentTop, out var contentBottom);
        for (var i = 0; i < painted.Length && i < rows.Length; i++)
            rows[i] = painted[i];

        return new TerminalFrame(
            width,
            rows,
            -1,
            0,
            Math.Max(1, contentBottom - contentTop + 1),
            0,
            0,
            false,
            new MouseRegions(
                TranscriptTopRow: contentTop,
                TranscriptBottomRow: contentBottom,
                ChatWidth: totalColumns,
                RichViewportBarZones: barZones,
                RichViewportBarRow: barRow,
                RichViewportTop: contentTop,
                RichViewportBottom: contentBottom,
                RichViewportTabRow: tabRow,
                RichViewportTabZones: tabZones));
    }
}
