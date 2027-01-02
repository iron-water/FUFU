using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using FuFuVrm.Stage;
using SkiaSharp;

namespace FuFuCode.Setup.Fancy.Visuals;

/// <summary>
/// 100% static GPU-resident pixel-neon stage backdrop:
/// - Renders the chamfered obsidian frame, outer neon bloom, ambient glows, dithered corners,
///   CRT scanlines, pixel-stepped neon border, vents, and decorative corner notes ONCE per
///   (width, height, mood) directly into a GPU-resident SKSurface (via lease.GrContext when GPU
///   is active, or CPU SKSurface in headless fallback).
/// - NEVER invalidates on animation ticks (0.0% idle CPU, zero re-painting of right-hand HUD controls!).
///   Animated circular spectrum lives exclusively in the disjoint left character column.
/// </summary>
public sealed class FastPixelStageCanvas : Control
{
    private SKImage? _cachedBackdrop;
    private IntPtr _cacheGrHandle;
    private int _cacheW;
    private int _cacheH;
    private StageMood _cacheMood;
    private float _cacheInset;

    private StageMood _mood = StageMood.DeepSpace;
    private StageThemePalette _palette = StageThemePalette.ForMood(StageMood.DeepSpace);
    private bool _reducedMotion;

    public FastPixelStageCanvas()
    {
        IsHitTestVisible = false;
    }

    public float FrameInset { get; set; } = 32f;
    public float SpectrumAnchorX { get; set; } = 0.24f;
    public float SpectrumAnchorY { get; set; } = 0.53f;
    public float ExternalPulse { get; set; }

    public bool ReducedMotion
    {
        get => _reducedMotion;
        set
        {
            if (_reducedMotion == value) return;
            _reducedMotion = value;
            InvalidateVisual();
        }
    }

    public StageMood Mood
    {
        get => _mood;
        set
        {
            if (_mood == value) return;
            _mood = value;
            _palette = StageThemePalette.ForMood(value);
            InvalidateBackdropCache();
            InvalidateVisual();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        InvalidateBackdropCache();
        base.OnDetachedFromVisualTree(e);
    }

    private void InvalidateBackdropCache()
    {
        _cachedBackdrop?.Dispose();
        _cachedBackdrop = null;
        _cacheGrHandle = IntPtr.Zero;
        _cacheW = 0;
        _cacheH = 0;
    }

    internal SKImage? EnsureGpuOrCpuCache(GRContext? grContext, int w, int h)
    {
        if (w < 120 || h < 90) return null;
        var grHandle = grContext?.Handle ?? IntPtr.Zero;
        if (_cachedBackdrop is not null &&
            _cacheGrHandle == grHandle &&
            _cacheW == w && _cacheH == h &&
            _cacheMood == _mood &&
            MathF.Abs(_cacheInset - FrameInset) < 0.5f)
        {
            return _cachedBackdrop;
        }

        InvalidateBackdropCache();

        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = grContext is not null
            ? SKSurface.Create(grContext, budgeted: false, info) ?? SKSurface.Create(info)
            : SKSurface.Create(info);
        if (surface is null) return null;

        BakeStaticBackdrop(surface.Canvas, w, h, _palette, FrameInset, SpectrumAnchorX, SpectrumAnchorY);
        _cachedBackdrop = surface.Snapshot();
        _cacheGrHandle = grHandle;
        _cacheW = w;
        _cacheH = h;
        _cacheMood = _mood;
        _cacheInset = FrameInset;
        return _cachedBackdrop;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width < 120 || Bounds.Height < 90) return;
        context.Custom(new StaticBackdropDrawOp(new Rect(Bounds.Size), this));
    }

    private sealed class StaticBackdropDrawOp(Rect bounds, FastPixelStageCanvas owner) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var w = (int)Math.Ceiling(Bounds.Width);
            var h = (int)Math.Ceiling(Bounds.Height);
            var cached = owner.EnsureGpuOrCpuCache(lease.GrContext, w, h);
            if (cached is not null)
                lease.SkCanvas.DrawImage(cached, 0f, 0f);
        }
    }

    private static void BakeStaticBackdrop(
        SKCanvas canvas, float w, float h, StageThemePalette p, float inset, float anchorX, float anchorY)
    {
        canvas.Clear(SKColors.Transparent);
        var pad = Math.Clamp(inset, 8f, MathF.Min(w, h) * 0.16f);
        var frame = new SKRect(pad, pad, w - pad, h - pad);
        const float px = 6f;

        using var clipPath = BuildChamferedPixelFrame(frame, px);

        // 1. Soft outer neon bloom (baked ONCE into GPU texture!).
        using (var glowPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 10f,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 11f),
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(frame.Left, frame.Top),
                new SKPoint(frame.Right, frame.Bottom),
                [p.PrimaryNeon.WithAlpha((byte)(155 * p.GlowIntensity)), p.SecondaryNeon.WithAlpha((byte)(155 * p.GlowIntensity))],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawPath(clipPath, glowPaint);
        }

        // 2. Clipped interior obsidian gradient + ambient glows + dither corners + faint scanlines.
        canvas.Save();
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: false);

        using (var bgPaint = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(frame.Left, frame.Top),
                new SKPoint(frame.Right, frame.Bottom),
                [p.BackdropTop, p.BackdropBottom],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(frame, bgPaint);
        }

        var auraCenter = new SKPoint(frame.Left + frame.Width * anchorX, frame.Top + frame.Height * anchorY);
        using (var auraPaint = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(
                auraCenter, frame.Width * 0.40f,
                [p.PrimaryNeon.WithAlpha(44), p.SecondaryNeon.WithAlpha(18), SKColors.Transparent],
                [0f, 0.55f, 1f], SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(frame, auraPaint);
        }

        using (var rightSheen = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(
                new SKPoint(frame.Right - frame.Width * 0.12f, frame.Top + frame.Height * 0.18f),
                frame.Width * 0.36f,
                [p.SecondaryNeon.WithAlpha(28), SKColors.Transparent],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(frame, rightSheen);
        }

        DrawDitherCorners(canvas, frame, p, px);

        if (p.ScanlineOpacity > 0.01f)
        {
            using var scanPaint = new SKPaint { Color = new SKColor(0, 0, 0, (byte)(255 * p.ScanlineOpacity * 0.5f)) };
            for (var y = frame.Top; y < frame.Bottom; y += 4f)
                canvas.DrawRect(frame.Left, y, frame.Width, 1.2f, scanPaint);
        }

        canvas.Restore();

        // 3. Pixel-stepped neon border & mecha vents.
        DrawPixelSteppedNeonBorder(canvas, frame, p, px);

        // 4. Crisp ambient pixel accent marks near right-side corners.
        using var accentPaint = new SKPaint { IsAntialias = false };
        ReadOnlySpan<(float X, float Y, bool Alt)> accents =
        [
            (0.76f, 0.82f, true),
            (0.92f, 0.22f, false),
            (0.51f, 0.88f, true)
        ];
        foreach (var a in accents)
        {
            var nx = MathF.Round(frame.Left + frame.Width * a.X);
            var ny = MathF.Round(frame.Top + frame.Height * a.Y);
            accentPaint.Color = (a.Alt ? p.SecondaryNeon : p.PrimaryNeon).WithAlpha(155);
            canvas.DrawRect(nx + 2, ny, 2, 8, accentPaint);
            canvas.DrawRect(nx - 1, ny + 3, 8, 2, accentPaint);
        }
    }

    private static SKPath BuildChamferedPixelFrame(SKRect r, float px)
    {
        var c = px * 5f;
        var path = new SKPath();
        path.MoveTo(r.Left + c, r.Top);
        path.LineTo(r.Left + r.Width * 0.52f, r.Top);
        path.LineTo(r.Left + r.Width * 0.55f, r.Top + px * 2f);
        path.LineTo(r.Left + r.Width * 0.72f, r.Top + px * 2f);
        path.LineTo(r.Left + r.Width * 0.75f, r.Top);
        path.LineTo(r.Right - c, r.Top);
        path.LineTo(r.Right, r.Top + c);
        path.LineTo(r.Right, r.Bottom - c);
        path.LineTo(r.Right - c, r.Bottom);
        path.LineTo(r.Left + r.Width * 0.72f, r.Bottom);
        path.LineTo(r.Left + r.Width * 0.69f, r.Bottom - px * 2f);
        path.LineTo(r.Left + r.Width * 0.54f, r.Bottom - px * 2f);
        path.LineTo(r.Left + r.Width * 0.51f, r.Bottom);
        path.LineTo(r.Left + c, r.Bottom);
        path.LineTo(r.Left, r.Bottom - c);
        path.LineTo(r.Left, r.Top + c);
        path.Close();
        return path;
    }

    private static void DrawDitherCorners(SKCanvas canvas, SKRect frame, StageThemePalette p, float px)
    {
        using var paint = new SKPaint { IsAntialias = false };
        for (var row = 0; row < 7; row++)
        {
            for (var col = 0; col < 10; col++)
            {
                if (((row + col) & 1) != 0) continue;
                var fade = 1f - (row + col) / 17f;
                if (fade <= 0.1f) continue;
                paint.Color = p.PrimaryNeon.WithAlpha((byte)(fade * 52));
                canvas.DrawRect(frame.Left + 18 + col * px, frame.Top + 14 + row * px, px - 1, px - 1, paint);
                paint.Color = p.SecondaryNeon.WithAlpha((byte)(fade * 46));
                canvas.DrawRect(frame.Right - 18 - (col + 1) * px, frame.Bottom - 14 - (row + 1) * px, px - 1, px - 1, paint);
            }
        }
    }

    private static void DrawPixelSteppedNeonBorder(SKCanvas canvas, SKRect r, StageThemePalette p, float px)
    {
        using var borderPath = BuildChamferedPixelFrame(r, px);
        using var stroke = new SKPaint
        {
            IsAntialias = false,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3.5f,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(r.Left, r.Top),
                new SKPoint(r.Right, r.Bottom),
                [p.PrimaryNeon, p.SecondaryNeon, p.PrimaryNeon, p.SecondaryNeon],
                [0f, 0.38f, 0.68f, 1f],
                SKShaderTileMode.Clamp)
        };
        canvas.DrawPath(borderPath, stroke);

        using var pxPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill };
        for (var i = 0; i < 5; i++)
        {
            var step = i * px;
            pxPaint.Color = p.PrimaryNeon;
            canvas.DrawRect(r.Left + (4 - i) * px, r.Top + step, px, px, pxPaint);
            canvas.DrawRect(r.Right - (5 - i) * px, r.Bottom - px - step, px, px, pxPaint);

            pxPaint.Color = p.SecondaryNeon;
            canvas.DrawRect(r.Right - (5 - i) * px, r.Top + step, px, px, pxPaint);
            canvas.DrawRect(r.Left + (4 - i) * px, r.Bottom - px - step, px, px, pxPaint);
        }

        for (var k = 0; k < 3; k++)
        {
            var vxTop = r.Left + r.Width * 0.76f + k * (px * 2.2f);
            pxPaint.Color = p.PrimaryNeon;
            DrawChevron(canvas, vxTop, r.Top + px * 0.5f, px * 1.3f, px * 1.8f, pxPaint);

            var vxBot = r.Left + r.Width * 0.74f + k * (px * 2.2f);
            pxPaint.Color = p.SecondaryNeon;
            DrawChevron(canvas, vxBot, r.Bottom - px * 2.3f, px * 1.3f, px * 1.8f, pxPaint);
        }
    }

    private static void DrawChevron(SKCanvas canvas, float x, float y, float w, float h, SKPaint paint)
    {
        using var path = new SKPath();
        path.MoveTo(x + w * 0.45f, y);
        path.LineTo(x + w, y);
        path.LineTo(x + w * 0.55f, y + h);
        path.LineTo(x, y + h);
        path.Close();
        canvas.DrawPath(path, paint);
    }
}
