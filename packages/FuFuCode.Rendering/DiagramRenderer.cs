using SkiaSharp;

namespace FuFuCode.Rendering;

internal sealed record DiagramScene(int Width, int Height, Action<SKCanvas, DiagramPalette, float, float> Draw);

/// <summary>Built-in chart and graph renderers. All dimensions are in pixels.</summary>
public static class DiagramRenderer
{
    public static string NormalizeLanguage(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        "mindmap" or "markmap" => "mindmap",
        "plot" or "chart" or "flot" => "plot",
        "vega-lite" or "vegalite" => "vega-lite",
        "wavedrom" or "wave" => "wavedrom",
        "relation" or "network" or "graph-net" => "relation",
        "decision" or "decision-tree" or "decision-map" => "decision",
        "venn" => "venn",
        "upset" or "upset-plot" => "upset",
        "dot" or "graphviz" => "dot",
        _ => ""
    };

    public static int BackgroundRgb(bool isDark) => DiagramPalette.For(isDark).BackgroundRgb;

    public static byte[]? TryRenderPng(string language, string source, bool isDark, out string error,
        int maxWidthPx = 1600, int maxHeightPx = 1600)
    {
        var bitmap = TryRender(language, source, isDark, out error, maxWidthPx, maxHeightPx);
        return bitmap?.TryEncodePng(out error);
    }

    /// <summary>Fit the natural layout inside the requested rectangle without upscaling it.</summary>
    public static RenderedBitmap? TryRender(string language, string source, bool isDark, out string error,
        int maxWidthPx = 1600, int maxHeightPx = 1600)
    {
        error = "";
        if (maxWidthPx < 16 || maxHeightPx < 16)
        {
            error = "图表宽高均需至少 16 像素";
            return null;
        }
        var format = NormalizeLanguage(language);
        if (format.Length == 0)
        {
            error = "不支持的富图表类型：" + language;
            return null;
        }

        try
        {
            var scene = format switch
            {
                "dot" => DotDiagram.Layout(source, out error),
                "mindmap" => MindmapDiagram.Layout(source, out error),
                "plot" or "vega-lite" => PlotDiagram.Layout(source, out error),
                "wavedrom" => WavedromDiagram.Layout(source, out error),
                "relation" => AdvancedCharts.LayoutRelation(source, out error),
                "decision" => AdvancedCharts.LayoutDecision(source, out error),
                "venn" => AdvancedCharts.LayoutVenn(source, out error),
                "upset" => AdvancedCharts.LayoutUpSet(source, out error),
                _ => null
            };
            var image = scene is null ? null : SkiaDiagramRaster.Render(scene, isDark, maxWidthPx, maxHeightPx);
            if (image is null && string.IsNullOrEmpty(error)) error = $"{format} 图表位图栅格化失败";
            return image;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            error = $"{format} 图表渲染失败（{ex.Message}）";
            return null;
        }
    }
}
