using FuFuCode.Rendering;

namespace FuFuCode.Fui;

internal static class TikzRaster
{
    internal static bool IsTikzSource(string source) => TikzRenderer.IsTikzSource(source);

    // Unified TikZ entry point honoring options.TikzMode:
    //   "builtin" (default) = T1 pure C#
    //   "tex"               = T2 local TeX engine, fallback to T1 if unavailable
    //   "auto"              = T1 builtin, fallback to T2 if T1 fails
    //   "typst"             = T3 Typst engine, fallback to T1 if unavailable
    internal static FormulaRaster? RenderWithFallback(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null) =>
        RenderWithFallback(tikz, availableColumns, cell, options, out _);

    internal static FormulaRaster? RenderWithFallback(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options, out string engineUsed)
    {
        engineUsed = "none";
        if (string.IsNullOrWhiteSpace(tikz) || availableColumns < 2) return null;
        var opt = FormulaRaster.ResolveOptions(cell, options);
        var mode = (opt.TikzMode ?? "builtin").Trim().ToLowerInvariant();

        switch (mode)
        {
            case "tex" or "t2" or "external":
            {
                var t2 = ExternalTexRaster.RenderTikz(tikz, availableColumns, cell, opt, out var diag);
                if (t2 is not null) { engineUsed = "t2-tex"; return t2; }
                var fallback = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (fallback is not null) { engineUsed = "t1-builtin (fallback: " + diag + ")"; return fallback; }
                engineUsed = "failed: " + diag;
                return null;
            }
            case "typst" or "t3":
            {
                var t3 = TypstRaster.RenderDocument(tikz, availableColumns, cell, opt, out var diag);
                if (t3 is not null) { engineUsed = "t3-typst"; return t3; }
                var fallback = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (fallback is not null) { engineUsed = "t1-builtin (fallback: " + diag + ")"; return fallback; }
                engineUsed = "failed: " + diag;
                return null;
            }
            case "auto":
            {
                var t1 = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (t1 is not null) { engineUsed = "t1-builtin"; return t1; }
                var t2 = ExternalTexRaster.RenderTikz(tikz, availableColumns, cell, opt, out var diag);
                if (t2 is not null) { engineUsed = "t2-tex"; return t2; }
                engineUsed = "failed: " + diag;
                return null;
            }
            default: // "builtin" / "t1"
            {
                var t1 = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (t1 is not null) { engineUsed = "t1-builtin"; return t1; }
                return null;
            }
        }
    }

    internal static FormulaRaster? RenderBuiltin(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(tikz) || tikz.Length > 32768 || availableColumns < 2) return null;
        var opt = FormulaRaster.ResolveOptions(cell, options);
        var settings = FormulaRaster.ToPixelOptions(availableColumns, cell, opt);
        var image = TikzRenderer.TryRender(tikz, out _, settings);
        return FormulaRaster.EncodePixels(image, availableColumns, cell, opt, maxHalfBlockRows: 24);
    }

    internal static bool TryRenderBitmap(string tikz, FormulaRenderOptions options, out DecodedImage? bitmap, out string error)
    {
        bitmap = null;
        error = "";
        if (string.IsNullOrWhiteSpace(tikz)) { error = "TikZ 源码为空"; return false; }
        var opt = FormulaRaster.ResolveOptions(null, options);
        var mode = (opt.TikzMode ?? "builtin").Trim().ToLowerInvariant();
        var maxW = opt.MaxWidthPxOverride > 0 ? Math.Clamp(opt.MaxWidthPxOverride, 64, FormulaRaster.MaxWidthPx) : FormulaRaster.MaxWidthPx;
        var maxH = opt.MaxHeightPxOverride > 0 ? Math.Clamp(opt.MaxHeightPxOverride, 64, FormulaRaster.MaxHeightPx) : FormulaRaster.MaxHeightPx;
        if (mode is "typst" or "t3")
        {
            if (TypstRaster.TryRenderDocumentBitmap(tikz, maxW, maxH, opt, out bitmap, out error))
                return true;
        }
        var settings = new FormulaOptions(opt.IsDark, 16f, Math.Clamp(opt.Scale, 0.5f, 3.0f), opt.Brightness, opt.ColorMode,
            FormulaRaster.ResolveForeground(null, opt.IsDark), maxW, maxH, FitToBounds: true);
        var image = TikzRenderer.TryRender(tikz, out error, settings);
        if (image is not null)
        {
            bitmap = new DecodedImage(image.Rgba, image.Width, image.Height, "TIKZ");
            return true;
        }
        if (mode is "auto" or "tex" or "t2" or "external")
            return ExternalTexRaster.TryRenderTikzBitmap(tikz, maxW, maxH, opt, out bitmap, out error);
        return false;
    }
}
