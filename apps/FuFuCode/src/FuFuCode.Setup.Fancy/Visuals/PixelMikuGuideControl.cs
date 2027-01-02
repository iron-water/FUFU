using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using FuFuVrm.Stage;
using SkiaSharp;

namespace FuFuCode.Setup.Fancy.Visuals;

public enum GuideActPose
{
    WelcomeWave = 0,
    DisclaimerAttention = 1,
    AuditScan = 2,
    ConfigPoint = 3,
    InstallEncore = 4,
    CompleteCheer = 5,
    TwilightFarewell = 6
}

/// <summary>
/// Hi-bit pixel-art cyber-idol guide presenter embedded directly into FuFuCode.Setup.Fancy
/// (default GitHub-safe presenter when no local drop-in VRM model is used).
/// Renders crisp nearest-neighbor pixel sprites (Welcome / Encore / Farewell) with smooth
/// cross-fade transitions, rhythm/breathing motion, pointer-responsive parallax, audio-reactive
/// stage halo, pixel music sparkles, and interactive guide pointer ring.
/// </summary>
public sealed class PixelMikuGuideControl : Control
{
    private enum SpriteKind { Welcome = 0, Encore = 1, Farewell = 2 }

    private static readonly Lazy<SKBitmap?> WelcomeSprite = new(() => LoadEmbeddedSprite("pixel-miku-welcome.png"));
    private static readonly Lazy<SKBitmap?> EncoreSprite = new(() => LoadEmbeddedSprite("pixel-miku-encore.png"));
    private static readonly Lazy<SKBitmap?> FarewellSprite = new(() => LoadEmbeddedSprite("pixel-miku-farewell.png"));

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _timer;
    private double _lastTime;
    private float _elapsed;

    // Smooth sprite cross-fade when pose switches.
    private SpriteKind _prevSprite = SpriteKind.Welcome;
    private SpriteKind _currSprite = SpriteKind.Welcome;
    private float _crossFade = 1f;

    // Pointer parallax (-1..1).
    private float _gazeX;
    private float _gazeY;
    private float _targetGazeX;
    private float _targetGazeY;

    // Dynamic stage energy & guide beam.
    private float _pulseEnergy;
    private float _speechDecaySeconds;
    private float _reachWeight;
    private Point? _reachTargetLocal;

    private GuideActPose _pose = GuideActPose.WelcomeWave;
    private StageMood _mood = StageMood.DeepSpace;
    private bool _reducedMotion;

    public PixelMikuGuideControl()
    {
        ClipToBounds = false;
        IsHitTestVisible = false;
    }

    public GuideActPose Pose
    {
        get => _pose;
        set
        {
            if (_pose == value) return;
            var nextSprite = MapPoseToSprite(value);
            if (nextSprite != _currSprite)
            {
                _prevSprite = _currSprite;
                _currSprite = nextSprite;
                _crossFade = _reducedMotion ? 1f : 0f;
            }
            _pose = value;
            InjectImpulse(0.85f);
            InvalidateVisual();
        }
    }

    public StageMood Mood
    {
        get => _mood;
        set
        {
            _mood = value;
            InvalidateVisual();
        }
    }

    public bool ReducedMotion
    {
        get => _reducedMotion;
        set
        {
            _reducedMotion = value;
            if (value) _crossFade = 1f;
            SyncTimer();
            InvalidateVisual();
        }
    }

    public void SetGazeNormalized(float nx, float ny)
    {
        _targetGazeX = Math.Clamp(nx, -1f, 1f);
        _targetGazeY = Math.Clamp(ny, -1f, 1f);
    }

    public void ClearGaze()
    {
        _targetGazeX = 0f;
        _targetGazeY = 0f;
    }

    public void InjectImpulse(float strength = 1.0f)
    {
        var s = Math.Clamp(strength, 0.1f, 2.0f);
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + s * 0.75f);
    }

    public void TriggerSpeech(float durationSeconds = 1.4f)
    {
        _speechDecaySeconds = MathF.Max(_speechDecaySeconds, Math.Clamp(durationSeconds, 0.3f, 3.2f));
    }

    public void SetReachTarget(Point? localPoint)
    {
        _reachTargetLocal = localPoint;
        if (localPoint is not null)
            InjectImpulse(0.45f);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _lastTime = _clock.Elapsed.TotalSeconds;
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }
        SyncTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void SyncTimer()
    {
        if (_timer is null) return;
        if (!_reducedMotion && VisualRoot is not null) _timer.Start();
        else _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp((float)(now - _lastTime), 0.001f, 0.05f);
        _lastTime = now;
        if (_reducedMotion || !IsEffectivelyVisible) return;

        StepSimulation(dt);
        InvalidateVisual();
    }

    internal void StepSimulation(float dt)
    {
        _elapsed += dt;
        _pulseEnergy = MathF.Max(0f, _pulseEnergy - dt * 1.85f);
        if (_speechDecaySeconds > 0f)
            _speechDecaySeconds = MathF.Max(0f, _speechDecaySeconds - dt);
        if (_crossFade < 1f)
            _crossFade = MathF.Min(1f, _crossFade + dt * 5.2f);

        var smooth = Math.Clamp(dt * 7.5f, 0f, 1f);
        _gazeX += (_targetGazeX - _gazeX) * smooth;
        _gazeY += (_targetGazeY - _gazeY) * smooth;

        var targetReach = _reachTargetLocal is not null ? 1f : 0f;
        _reachWeight += (targetReach - _reachWeight) * Math.Clamp(dt * 7.5f, 0f, 1f);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new SpriteDrawOp(
            new Rect(Bounds.Size),
            _pose,
            _prevSprite,
            _currSprite,
            _crossFade,
            StageThemePalette.ForMood(_mood),
            _elapsed,
            _gazeX,
            _gazeY,
            _pulseEnergy,
            _speechDecaySeconds > 0f,
            _reachWeight,
            _reachTargetLocal,
            _reducedMotion));
    }

    /// <summary>Headless rasterization helper verifying all embedded hi-bit sprites render cleanly.</summary>
    public static SKBitmap RenderPoseToBitmap(GuideActPose pose, StageMood mood, int width = 420, int height = 560, float time = 1.25f)
    {
        var kind = MapPoseToSprite(pose);
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        DrawSpriteStage(
            canvas,
            width,
            height,
            pose,
            kind,
            kind,
            1f,
            StageThemePalette.ForMood(mood),
            time,
            gazeX: 0.2f,
            gazeY: -0.05f,
            pulse: 0.5f,
            isSpeaking: true,
            reachWeight: 0f,
            reachTarget: null,
            reducedMotion: false);
        return bmp;
    }

    private static SpriteKind MapPoseToSprite(GuideActPose pose) => pose switch
    {
        GuideActPose.InstallEncore or GuideActPose.CompleteCheer => SpriteKind.Encore,
        GuideActPose.TwilightFarewell => SpriteKind.Farewell,
        _ => SpriteKind.Welcome
    };

    private static SKBitmap? GetSpriteBitmap(SpriteKind kind) => kind switch
    {
        SpriteKind.Encore => EncoreSprite.Value ?? WelcomeSprite.Value,
        SpriteKind.Farewell => FarewellSprite.Value ?? WelcomeSprite.Value,
        _ => WelcomeSprite.Value
    };

    private static SKBitmap? LoadEmbeddedSprite(string fileName)
    {
        var asm = typeof(PixelMikuGuideControl).Assembly;
        var resName = $"FuFuCode.Setup.Fancy.Assets.{fileName}";
        using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null) return null;
        return SKBitmap.Decode(stream);
    }

    private sealed class SpriteDrawOp(
        Rect bounds,
        GuideActPose pose,
        SpriteKind prevKind,
        SpriteKind currKind,
        float crossFade,
        StageThemePalette palette,
        float time,
        float gazeX,
        float gazeY,
        float pulse,
        bool isSpeaking,
        float reachWeight,
        Point? reachTarget,
        bool reducedMotion) : ICustomDrawOperation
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
            DrawSpriteStage(
                lease.SkCanvas,
                (float)Bounds.Width,
                (float)Bounds.Height,
                pose,
                prevKind,
                currKind,
                crossFade,
                palette,
                time,
                gazeX,
                gazeY,
                pulse,
                isSpeaking,
                reachWeight,
                reachTarget,
                reducedMotion);
        }
    }

    private static void DrawSpriteStage(
        SKCanvas canvas,
        float w,
        float h,
        GuideActPose pose,
        SpriteKind prevKind,
        SpriteKind currKind,
        float crossFade,
        StageThemePalette palette,
        float time,
        float gazeX,
        float gazeY,
        float pulse,
        bool isSpeaking,
        float reachWeight,
        Point? reachTarget,
        bool reducedMotion)
    {
        if (w < 80 || h < 120) return;

        var currBmp = GetSpriteBitmap(currKind);
        if (currBmp is null) return;

        // Motion choreography per act (pixel-art lively breathing, rhythm bounce, subtle mouse parallax).
        var breathY = reducedMotion ? 0f : MathF.Sin(time * 2.35f) * 4.0f;
        var bounceY = reducedMotion ? 0f : pose switch
        {
            GuideActPose.InstallEncore => -MathF.Abs(MathF.Sin(time * 5.4f)) * 9.5f,
            GuideActPose.CompleteCheer => -MathF.Abs(MathF.Sin(time * 4.0f)) * 7.5f,
            _ => 0f
        };
        var tiltDeg = reducedMotion ? 0f : pose switch
        {
            GuideActPose.InstallEncore => MathF.Sin(time * 4.2f) * 2.2f,
            GuideActPose.CompleteCheer => MathF.Sin(time * 3.1f) * 1.8f,
            GuideActPose.ConfigPoint => 1.6f + gazeX * 1.2f,
            GuideActPose.TwilightFarewell => -1.4f,
            _ => gazeX * 1.5f
        };
        var paraX = reducedMotion ? 0f : gazeX * 6.5f;
        var paraY = reducedMotion ? 0f : -gazeY * 3.5f;

        // 1. Luminous stage aura behind pixel Miku (pulses on step advance & module completion).
        var haloCenter = new SKPoint(w * 0.49f + paraX * 0.5f, h * 0.54f + breathY * 0.5f);
        using (var haloPaint = new SKPaint
        {
            IsAntialias = true,
            Color = palette.PrimaryNeon.WithAlpha((byte)Math.Clamp(44 + pulse * 62, 28, 150)),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 28f)
        })
        {
            canvas.DrawOval(haloCenter.X, haloCenter.Y, w * 0.34f, h * 0.36f, haloPaint);
        }

        // 2. Draw crisp nearest-neighbor pixel sprite(s) with smooth cross-fade.
        if (crossFade < 0.99f && prevKind != currKind && GetSpriteBitmap(prevKind) is { } prevBmp)
        {
            DrawFittedPixelSprite(canvas, prevBmp, w, h, 1f - crossFade, breathY + bounceY, paraX, paraY, tiltDeg, pulse);
        }
        DrawFittedPixelSprite(canvas, currBmp, w, h, crossFade, breathY + bounceY, paraX, paraY, tiltDeg, pulse);

        // 3. Floating pixel sparkles & eighth-notes around sprite on high energy / encore / pulses.
        if (pose is GuideActPose.InstallEncore or GuideActPose.CompleteCheer || pulse > 0.22f || (isSpeaking && !reducedMotion))
        {
            var intensity = (pose is GuideActPose.InstallEncore or GuideActPose.CompleteCheer ? 0.55f : 0.28f) + pulse * 0.65f;
            DrawPixelSparkles(canvas, w, h, time, palette, intensity, reducedMotion);
        }

        // 5. Luminous pixel guide beam when actively guiding toward an Act-1 card.
        if (reachWeight > 0.1f && reachTarget is { } pt)
        {
            var origin = new SKPoint(w * 0.72f + paraX, h * 0.48f + breathY);
            var target = new SKPoint((float)pt.X, (float)pt.Y);
            using var beam = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                PathEffect = SKPathEffect.CreateDash([8f, 6f], -time * 42f),
                Color = palette.PrimaryNeon.WithAlpha((byte)(215 * reachWeight))
            };
            canvas.DrawLine(origin, target, beam);

            using var ring = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                Color = palette.SecondaryNeon.WithAlpha((byte)(220 * reachWeight))
            };
            var r = 10f + MathF.Sin(time * 8f) * 3f;
            canvas.DrawRect(target.X - r, target.Y - r, r * 2f, r * 2f, ring);
        }
    }

    private static void DrawFittedPixelSprite(
        SKCanvas canvas,
        SKBitmap bmp,
        float w,
        float h,
        float alpha,
        float offsetY,
        float offsetX,
        float paraY,
        float tiltDeg,
        float pulse)
    {
        if (alpha <= 0.01f) return;

        // Scale to fill ~91% of stage height (with twin-tails generously framing the left side).
        var maxW = w * 0.96f;
        var maxH = h * 0.91f;
        var scale = MathF.Min(maxW / bmp.Width, maxH / bmp.Height);
        // Subtle zoom pop on energy pulses.
        scale *= 1f + pulse * 0.018f;

        var drawW = bmp.Width * scale;
        var drawH = bmp.Height * scale;
        var cx = w * 0.49f + offsetX;
        var bottomY = h * 0.97f + offsetY + paraY;
        var dst = new SKRect(cx - drawW * 0.5f, bottomY - drawH, cx + drawW * 0.5f, bottomY);

        canvas.Save();
        canvas.RotateDegrees(tiltDeg, cx, bottomY - drawH * 0.35f);

        using var img = SKImage.FromBitmap(bmp);
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Clamp(alpha * 255f, 0f, 255f))
        };
        // Nearest-neighbor keeps every pixel art cluster razor-sharp!
        canvas.DrawImage(img, dst, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        canvas.Restore();
    }

    private static void DrawPixelSparkles(SKCanvas canvas, float w, float h, float time, StageThemePalette p, float intensity, bool reducedMotion)
    {
        using var paint = new SKPaint { IsAntialias = false };
        for (var i = 0; i < 6; i++)
        {
            var angle = (reducedMotion ? 0f : time * 1.15f) + i * (MathF.PI / 3f);
            var rx = w * 0.49f + MathF.Cos(angle) * (w * 0.37f);
            var ry = h * 0.44f + MathF.Sin(angle) * (h * 0.32f);
            var alpha = (byte)Math.Clamp((150 + 95 * MathF.Sin(time * 5.2f + i)) * intensity, 45, 255);
            paint.Color = (i % 2 == 0 ? p.PrimaryNeon : p.SecondaryNeon).WithAlpha(alpha);
            canvas.DrawRect(rx - 2, ry - 7, 4, 14, paint);
            canvas.DrawRect(rx - 7, ry - 2, 14, 4, paint);
        }
    }
}
