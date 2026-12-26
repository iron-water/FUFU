using FuFuCode.Rendering;

namespace FuFuCode.Fui;

internal static class FuiRichDiagramDispatcher
{
    internal static bool IsSupportedLanguage(string? lang) => DiagramRenderer.NormalizeLanguage(lang).Length != 0;

    internal static bool TryRender(string lang, string source, int width, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string[]? textFallback, out string? error)
    {
        textFallback = null;
        error = null;
        if (SkiaDiagramRaster.TryRender(lang, source, width, cell, isDark, out raster, out var renderError))
            return true;
        if (TryRenderTextOnly(lang, source, width, out textFallback, out _)) return true;
        error = renderError;
        return false;
    }

    internal static bool TryRenderTextOnly(string lang, string source, int width, out string[]? textFallback, out string? error)
    {
        textFallback = null;
        error = null;
        var normalized = DiagramRenderer.NormalizeLanguage(lang);
        if (normalized.Length == 0)
        {
            error = "不支持的富图表类型：" + lang;
            return false;
        }

        string err;
        string[] rows;
        var ok = normalized switch
        {
            "mindmap" => MindmapDiagram.TryRenderText(source, width, out rows, out err),
            "plot" or "vega-lite" => PlotDiagram.TryRenderText(source, width, out rows, out err),
            "wavedrom" => WavedromDiagram.TryRenderText(source, width, out rows, out err),
            "relation" => AdvancedCharts.TryRenderRelationText(source, width, out rows, out err),
            "decision" => AdvancedCharts.TryRenderDecisionText(source, width, out rows, out err),
            "venn" => AdvancedCharts.TryRenderVennText(source, width, out rows, out err),
            "upset" => AdvancedCharts.TryRenderUpSetText(source, width, out rows, out err),
            "dot" => DotDiagram.TryRenderText(source, width, out rows, out err),
            _ => Fail(out rows, out err, "不支持的富图表类型：" + lang)
        };

        if (ok && rows.Length > 0)
        {
            textFallback = rows;
            return true;
        }
        error = err;
        return false;

        static bool Fail(out string[] r, out string e, string msg) { r = []; e = msg; return false; }
    }
}
