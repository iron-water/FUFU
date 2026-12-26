using FuFuCode.Rendering;

namespace FuFuCode.Fui;

// Convert terminal bounds to pixels and encode the returned RGBA directly into terminal strips.
internal static class SkiaDiagramRaster
{
    internal static bool TryRender(string language, string source, int availableColumns, ImageCells? cell,
        bool isDark, out ImageRaster? raster, out string error, int maxRows = 16)
    {
        raster = null;
        error = "图表显示空间不足";
        if (availableColumns < 4 || maxRows < 1) return false;
        var (maxW, maxH) = (640, 400);
        if (cell is { } c)
        {
            if (c.Width < 2 || c.Height < 4) return false;
            maxW = (int)Math.Min(ImageRaster.MaxDisplayWidth, availableColumns * (long)c.Width);
            maxH = (int)Math.Min(ImageRaster.MaxDisplayHeight, maxRows * (long)c.Height);
        }

        var format = DiagramRenderer.NormalizeLanguage(language);
        if (format == "dot" && !string.IsNullOrEmpty(source)) source = TerminalText.Clean(source);
        var image = DiagramRenderer.TryRender(language, source, isDark, out error, maxW, maxH);
        if (image is null) return false;
        var label = format == "vega-lite" ? "PLOT" : format.ToUpperInvariant();
        var decoded = new DecodedImage(image.Rgba, image.Width, image.Height, label);
        try
        {
            raster = cell is { } pixels
                ? ImageRaster.Create([], null, availableColumns, pixels, maxRows, predecoded: decoded)
                : ImageRaster.CreateHalfBlock([], null, availableColumns, Math.Min(maxRows, 14),
                    DiagramRenderer.BackgroundRgb(isDark), predecoded: decoded);
            if (raster is null) error = $"{label} 图表终端编码失败";
            return raster is not null;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            error = $"{label} 图表终端编码失败（{ex.Message}）";
            return false;
        }
    }
}
