using FuFuCode.Rendering;
using SkiaSharp;
using Svg.Skia;

namespace FuFuCode.Fui;

internal readonly record struct ImageCells(
    int Width,
    int Height,
    int Foreground = 0xFFFFFF,
    int Background = 0x181818,
    TerminalGraphicsProtocol Protocol = TerminalGraphicsProtocol.Sixel)
{
    internal static readonly ImageCells Default = new(8, 16);
}

internal sealed record FormulaRenderOptions(
    float Scale = 1.0f,
    float Brightness = 1.15f,
    string ColorMode = "explicit",
    string InlineMode = "auto",
    string MathSyntax = "latex",
    string TikzMode = "builtin",
    bool IsDark = true,
    int MaxWidthPxOverride = 0,
    int MaxHeightPxOverride = 0)
{
    internal static readonly FormulaRenderOptions Default = new();
}

// Terminal sizing, graphics protocol encoding and external engine selection.
internal sealed class FormulaRaster
{
    internal const int MaxSourceLength = FormulaRenderer.MaxSourceLength;
    internal const int MaxBraceDepth = FormulaRenderer.MaxBraceDepth;
    internal const int MaxWidthPx = FormulaRenderer.MaxWidthPx;
    internal const int MaxHeightPx = FormulaRenderer.MaxHeightPx;
    internal const int DefaultDarkForeground = FormulaRenderer.DefaultDarkForeground;
    internal const int DefaultLightForeground = FormulaRenderer.DefaultLightForeground;
    internal const int DefaultDarkBackground = 0x12151C;
    internal const int DefaultLightBackground = 0xF8FAFC;
    [ThreadStatic]
    internal static string? LastError;

    internal static int GetSsaaFactor(int targetWidth, int targetHeight) =>
        FormulaPixels.GetSsaaFactor(targetWidth, targetHeight);

    internal static void ApplyAlphaCoverageLift(byte[] rgba, float brightness) =>
        FormulaPixels.ApplyAlphaCoverageLift(rgba, brightness);

    private readonly string[] _strips;
    private readonly int _columns;

    internal FormulaRaster(string[] strips, int columns, bool isHalfBlock = false, string? unicodeFallback = null)
    {
        _strips = strips;
        _columns = columns;
        IsHalfBlock = isHalfBlock;
        UnicodeFallback = unicodeFallback;
    }

    internal int Columns => _columns;
    internal IReadOnlyList<string> Strips => _strips;
    internal bool IsHalfBlock { get; }
    internal string? UnicodeFallback { get; }

    internal ScreenRow[] ToScreenRows(Ink ink = Ink.Plain)
    {
        if (_strips.Length == 0)
        {
            return string.IsNullOrEmpty(UnicodeFallback)
                ? []
                : [new ScreenRow(UnicodeFallback, ink)];
        }
        var rows = new ScreenRow[_strips.Length];
        for (var i = 0; i < _strips.Length; i++)
        {
            var strip = _strips[i];
            rows[i] = strip.Length == 0
                ? new ScreenRow("", ink)
                : new ScreenRow("", ink, [new ImageStrip(0, strip)]);
        }
        return rows;
    }

    // Backward-compatible 4-argument overload (infers dark/light theme from cell background).
    internal static FormulaRaster? Create(string latex, bool display, int availableColumns, ImageCells cell) =>
        Create(latex, display, availableColumns, (ImageCells?)cell, new FormulaRenderOptions(IsDark: InferIsDark(cell)));

    // Full-featured entry point: supports HD 2x SSAA full-color SIXEL (when cell is provided) or
    // TrueColor half-block fallback (when cell is null), xcolor, semantic mode, chemistry, and composites.
    internal static FormulaRaster? Create(string latex, bool display, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options)
    {
        if (availableColumns < 1) return null;
        var opt = ResolveOptions(cell, options);
        if (cell is not { } pixels)
            return CreateHalfBlock(latex, display, availableColumns, opt, ResolveBackgroundRgb(null, opt.IsDark));
        var fontSize = MathF.Max(display ? 12.5f : 10.5f, pixels.Height * (display ? 0.82f : 0.66f));
        var settings = ToPixelOptions(availableColumns, cell, opt, fontSize);
        var image = FormulaRenderer.TryRenderMath(latex, display, out var error, settings);
        LastError = image is null ? error : null;
        return EncodePixels(image, availableColumns, cell, opt, 16);
    }

    // TrueColor half-block ('▀') fallback renderer for non-SIXEL terminals.
    internal static FormulaRaster? CreateHalfBlock(string latex, bool display, int availableColumns,
        FormulaRenderOptions? options = null, int? backgroundRgb = null, int maxRows = 14)
    {
        if (availableColumns < 2 || maxRows < 1) return null;
        var opt = options ?? FormulaRenderOptions.Default;
        var settings = ToPixelOptions(availableColumns, null, opt, 20f * (display ? 0.85f : 0.68f));
        var image = FormulaRenderer.TryRenderMath(latex, display, out var error, settings);
        LastError = image is null ? error : null;
        return EncodePixels(image, availableColumns, null, opt, maxRows, backgroundRgb);
    }

    internal static ScreenRow[] CreateHalfBlockRows(string latex, bool display, int availableColumns,
        FormulaRenderOptions? options = null, int? backgroundRgb = null, int maxRows = 14, Ink ink = Ink.Plain)
    {
        var raster = CreateHalfBlock(latex, display, availableColumns, options, backgroundRgb, maxRows);
        if (raster is not null) return raster.ToScreenRows(ink);
        var unicode = UnicodeMath.Format(latex, options?.IsDark ?? true);
        return unicode.Length == 0 ? [] : [new ScreenRow(unicode, ink)];
    }

    // Renders mixed LaTeX prose + math blocks (\textbf, \textit, \color, $...$, $$...$$, \par, theorem/proof)
    // via CSharpMath.SkiaSharp.TextPainter at 2x SSAA into full-color SIXEL or half-block strips.
    internal static FormulaRaster? RenderTextBlock(string latexDoc, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null)
    {
        if (availableColumns < 4) return null;
        var opt = ResolveOptions(cell, options);
        var settings = ToPixelOptions(availableColumns, cell, opt, MathF.Max(11.5f, (cell?.Height ?? 20) * 0.78f));
        var image = FormulaRenderer.TryRenderTextBlock(latexDoc, out var error, settings);
        LastError = image is null ? error : null;
        return EncodePixels(image, availableColumns, cell, opt, 24);
    }

    internal static FormulaOptions ToPixelOptions(int availableColumns, ImageCells? cell, FormulaRenderOptions opt,
        float fontSize = 16f)
    {
        var maxWidth = (int)Math.Min(MaxWidthPx, availableColumns * (long)(cell?.Width ?? 10));
        if (opt.MaxWidthPxOverride > 0)
            maxWidth = Math.Min(maxWidth, Math.Max(16, opt.MaxWidthPxOverride));
        var maxHeight = opt.MaxHeightPxOverride > 0 ? Math.Clamp(opt.MaxHeightPxOverride, 12, MaxHeightPx) : MaxHeightPx;
        return new FormulaOptions(opt.IsDark, fontSize, opt.Scale, opt.Brightness, opt.ColorMode,
            ResolveForeground(cell, opt.IsDark), maxWidth, maxHeight,
            FitToBounds: opt.MaxWidthPxOverride > 0 || opt.MaxHeightPxOverride > 0);
    }

    // Unified entry point routing LaTeX math, mixed LaTeX documents, TikZ, Typst documents, and Typst math.
    internal static FormulaRaster? RenderUnified(string source, bool display, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null, string? languageHint = null)
    {
        if (string.IsNullOrWhiteSpace(source) || availableColumns < 1) return null;
        var opt = ResolveOptions(cell, options);
        var lang = languageHint?.Trim().ToLowerInvariant() ?? "";

        if (lang == "tikz" || TikzRaster.IsTikzSource(source))
            return TikzRaster.RenderWithFallback(source, availableColumns, cell, opt);

        if (lang is "typst" or "typ")
            return TypstRaster.RenderDocument(source, availableColumns, cell, opt);

        if (lang is "typst-math" or "typ-math" ||
            (lang.Length == 0 && string.Equals(opt.MathSyntax, "typst", StringComparison.OrdinalIgnoreCase)))
            return TypstRaster.RenderMath(source, display, availableColumns, cell, opt);

        if (display && (lang is "latex" or "tex" or "katex" or "text") && LatexPreprocessor.IsMixedLatexDocument(source))
        {
            var textBlock = RenderTextBlock(source, availableColumns, cell, opt);
            if (textBlock is not null) return textBlock;
        }

        return Create(source, display, availableColumns, cell, opt);
    }

    // ─── Shared High-DPI 2x SSAA & SVG Pipeline Helpers ──────────────────────

    internal static bool InferIsDark(ImageCells? cell)
    {
        if (cell is not { } c) return true;
        var r = (c.Background >> 16) & 255;
        var g = (c.Background >> 8) & 255;
        var b = c.Background & 255;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b < 128.0;
    }

    internal static FormulaRenderOptions ResolveOptions(ImageCells? cell, FormulaRenderOptions? options)
    {
        if (options is not null) return options;
        return new FormulaRenderOptions(IsDark: InferIsDark(cell));
    }

    internal static SKColor ResolveForeground(ImageCells? cell, bool isDark)
    {
        // High-contrast default foreground ink: luminous chalk (#F4F8FF) on dark bg, crisp ink (#0F172A) on light bg.
        if (cell is { } c && c.Foreground is not (0xFFFFFF or 0x000000))
        {
            var lifted = Rendering.LatexPreprocessor.EnsureContrast(c.Foreground & 0xFFFFFF, isDark);
            // Boost slightly toward chalk on dark themes if dim
            if (isDark)
            {
                var r = (lifted >> 16) & 255;
                var g = (lifted >> 8) & 255;
                var b = lifted & 255;
                if (0.2126 * r + 0.7152 * g + 0.0722 * b < 210)
                    return new SKColor(0xFF000000u | DefaultDarkForeground);
            }
            return new SKColor(0xFF000000u | (uint)lifted);
        }
        return new SKColor(0xFF000000u | (uint)(isDark ? DefaultDarkForeground : DefaultLightForeground));
    }

    internal static int ResolveBackgroundRgb(ImageCells? cell, bool isDark) =>
        cell is { } c ? (c.Background & 0xFFFFFF) : (isDark ? DefaultDarkBackground : DefaultLightBackground);

    internal static FormulaRaster? EncodeSsaaBitmap(SKBitmap ssaaBitmap, int targetWidth, int targetHeight,
        int availableColumns, ImageCells? cell, FormulaRenderOptions options,
        bool applyAlphaLift = true, int maxHalfBlockRows = 20, int? explicitHalfBlockBg = null) =>
        EncodePixels(FormulaPixels.Downsample(ssaaBitmap, targetWidth, targetHeight, options.Brightness, applyAlphaLift),
            availableColumns, cell, options, maxHalfBlockRows, explicitHalfBlockBg);

    internal static FormulaRaster? EncodePixels(RenderedBitmap? image, int availableColumns, ImageCells? cell,
        FormulaRenderOptions options, int maxHalfBlockRows, int? explicitHalfBlockBg = null)
    {
        if (image is null || cell is { Width: <= 0 } or { Height: <= 0 }) return null;
        try
        {
            if (cell is { } c)
            {
                var strips = SixelImage.EncodeColorStrips(image.Rgba, image.Width, image.Height, c, alphaCutoff: 8, allowDither: false);
                if (strips.Length == 0 || strips.All(string.IsNullOrEmpty)) return null;
                return new FormulaRaster(strips, Math.Max(1, (image.Width + c.Width - 1) / c.Width));
            }

            var bg = explicitHalfBlockBg ?? ResolveBackgroundRgb(null, options.IsDark);
            var (hbStrips, hbCols) = SixelImage.EncodeHalfBlockStrips(image.Rgba, image.Width, image.Height,
                availableColumns, maxHalfBlockRows, bg);
            return hbStrips.Length == 0 ? null : new FormulaRaster(hbStrips, hbCols, isHalfBlock: true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    internal static FormulaRaster? RasterizeSvg(ReadOnlySpan<byte> svgBytes, int availableColumns, ImageCells? cell,
        FormulaRenderOptions options, float contentScale = 1.0f, bool applyAlphaLift = true, int maxHalfBlockRows = 24)
    {
        if (svgBytes.IsEmpty || availableColumns < 1) return null;
        try
        {
            var audited = ImageDecoder.UnpackAndAuditSvg(svgBytes);
            if (audited is null) return null;

            using var svg = new SKSvg();
            using var stream = new MemoryStream(audited, writable: false);
            var picture = svg.Load(stream);
            if (picture is null) return null;

            var rect = picture.CullRect;
            if (!(rect.Width > 0 && rect.Height > 0 && float.IsFinite(rect.Width) && float.IsFinite(rect.Height)))
                return null;

            var cellW = cell?.Width ?? 10;
            var maxW = Math.Min(MaxWidthPx, availableColumns * cellW);
            if (options.MaxWidthPxOverride > 0)
                maxW = Math.Clamp(options.MaxWidthPxOverride, 16, maxW);
            var maxH = options.MaxHeightPxOverride > 0
                ? Math.Clamp(options.MaxHeightPxOverride, 12, MaxHeightPx)
                : MaxHeightPx;
            var desiredScale = Math.Clamp(contentScale * Math.Clamp(options.Scale, 0.35f, 2.5f), 0.20f, 4.0f);
            var fitScale = Math.Min(Math.Max(8f, maxW - 8) / rect.Width, Math.Max(6f, maxH - 8) / rect.Height);
            var finalScale = Math.Min(desiredScale, fitScale);
            if (!(finalScale > 0 && float.IsFinite(finalScale))) return null;

            const int margin = 3;
            var targetW = Math.Clamp((int)MathF.Ceiling(rect.Width * finalScale) + margin * 2, 2, MaxWidthPx);
            var targetH = Math.Clamp((int)MathF.Ceiling(rect.Height * finalScale) + margin * 2, 2, MaxHeightPx);
            var ssaaFactor = GetSsaaFactor(targetW, targetH);

            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Translate(margin, margin);
                canvas.Scale(finalScale);
                canvas.Translate(-rect.Left, -rect.Top);
                canvas.DrawPicture(picture);
                canvas.Flush();
            }

            return EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, options, applyAlphaLift, maxHalfBlockRows);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    internal static bool TryRenderBitmap(string source, bool display, FormulaRenderOptions options, out DecodedImage? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(source)) return false;
        var opt = ResolveOptions(null, options);
        var maxW = opt.MaxWidthPxOverride > 0 ? Math.Clamp(opt.MaxWidthPxOverride, 64, MaxWidthPx) : MaxWidthPx;
        var maxH = opt.MaxHeightPxOverride > 0 ? Math.Clamp(opt.MaxHeightPxOverride, 64, MaxHeightPx) : MaxHeightPx;
        var settings = new FormulaOptions(opt.IsDark, display ? 22f : 16f, Math.Clamp(opt.Scale, 0.5f, 3.0f),
            opt.Brightness, opt.ColorMode, ResolveForeground(null, opt.IsDark), maxW, maxH, FitToBounds: true);
        var rendered = LatexPreprocessor.IsMixedLatexDocument(source)
            ? FormulaRenderer.TryRenderTextBlock(source, out _, settings)
            : FormulaRenderer.TryRenderMath(source, display, out _, settings);
        if (rendered is null) return false;
        bitmap = new DecodedImage(rendered.Rgba, rendered.Width, rendered.Height, "LATEX");
        return true;
    }

    internal static DecodedImage? RasterizeSvgToBitmap(ReadOnlySpan<byte> svgBytes, int maxW, int maxH,
        FormulaRenderOptions options, float contentScale = 1.0f, bool applyAlphaLift = true)
    {
        if (svgBytes.IsEmpty) return null;
        try
        {
            var audited = ImageDecoder.UnpackAndAuditSvg(svgBytes);
            if (audited is null) return null;
            using var svg = new SKSvg();
            using var stream = new MemoryStream(audited, writable: false);
            var picture = svg.Load(stream);
            if (picture is null) return null;
            var rect = picture.CullRect;
            if (!(rect.Width > 0 && rect.Height > 0 && float.IsFinite(rect.Width) && float.IsFinite(rect.Height)))
                return null;
            var cw = Math.Clamp(maxW, 64, MaxWidthPx);
            var ch = Math.Clamp(maxH, 64, MaxHeightPx);
            var fitScale = Math.Min(Math.Max(16f, cw - 8) / rect.Width, Math.Max(16f, ch - 8) / rect.Height);
            var finalScale = fitScale * Math.Clamp(contentScale, 0.5f, 2.5f);
            if (!(finalScale > 0 && float.IsFinite(finalScale))) return null;
            const int margin = 4;
            var targetW = Math.Clamp((int)MathF.Ceiling(rect.Width * finalScale) + margin * 2, 16, cw);
            var targetH = Math.Clamp((int)MathF.Ceiling(rect.Height * finalScale) + margin * 2, 16, ch);
            var ssaaFactor = GetSsaaFactor(targetW, targetH);
            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Translate(margin, margin);
                canvas.Scale(finalScale);
                canvas.Translate(-rect.Left, -rect.Top);
                canvas.DrawPicture(picture);
                canvas.Flush();
            }
            var bmp = FormulaPixels.Downsample(ssaa, targetW, targetH, options.Brightness, applyAlphaLift);
            return bmp is null ? null : new DecodedImage(bmp.Rgba, bmp.Width, bmp.Height, "SVG");
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }
}
