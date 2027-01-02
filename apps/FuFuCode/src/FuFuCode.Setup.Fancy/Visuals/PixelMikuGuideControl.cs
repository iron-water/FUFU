using System.Diagnostics;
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
/// High-craft pure-Skia animated pixel-neon Hatsune Miku guide presenter inspired by Image-1.
/// Renders crisp stepped pixel silhouettes, 6-segment spring-physics twin-tails overflowing past
/// the frame, mouse-tracking blinking eyes, lip-sync mouth, headset + "01" shoulder emblem,
/// distinct per-act poses, and an interactive pointing/reaching gesture beam.
/// Used automatically when no external .vrm avatar is placed in the drop-in VRM slot.
/// </summary>
public sealed class PixelMikuGuideControl : Control
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _timer;
    private double _lastTime;
    private float _elapsed;

    // Spring-simulated twin-tail secondary sway & impulse.
    private float _tailPhaseL;
    private float _tailVelL;
    private float _tailPhaseR;
    private float _tailVelR;

    // LookAt gaze normalized (-1..1).
    private float _gazeX;
    private float _gazeY;
    private float _targetGazeX;
    private float _targetGazeY;

    // Dynamic energy & lip-sync.
    private float _pulseEnergy;
    private float _speechEnergy;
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
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + s * 0.7f);
        _tailVelL += s * 4.8f;
        _tailVelR -= s * 4.2f;
    }

    public void TriggerSpeech(float durationSeconds = 1.4f)
    {
        _speechDecaySeconds = MathF.Max(_speechDecaySeconds, Math.Clamp(durationSeconds, 0.3f, 4.0f));
        _speechEnergy = 1.0f;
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
        _pulseEnergy = MathF.Max(0f, _pulseEnergy - dt * 1.9f);

        if (_speechDecaySeconds > 0f)
        {
            _speechDecaySeconds = MathF.Max(0f, _speechDecaySeconds - dt);
            _speechEnergy = _speechDecaySeconds > 0f
                ? 0.45f + 0.55f * MathF.Abs(MathF.Sin(_elapsed * 16.5f) * MathF.Cos(_elapsed * 9.2f))
                : 0f;
        }
        else
        {
            _speechEnergy = MathF.Max(0f, _speechEnergy - dt * 6f);
        }

        var smooth = Math.Clamp(dt * 9f, 0f, 1f);
        _gazeX += (_targetGazeX - _gazeX) * smooth;
        _gazeY += (_targetGazeY - _gazeY) * smooth;

        var targetReach = _reachTargetLocal is not null ? 1f : 0f;
        _reachWeight += (targetReach - _reachWeight) * Math.Clamp(dt * 7.5f, 0f, 1f);

        // Spring-damper physics for left & right twin-tails.
        var wind = MathF.Sin(_elapsed * 1.85f) * 0.65f + MathF.Sin(_elapsed * 3.7f) * 0.22f;
        var energyBoost = _pose is GuideActPose.InstallEncore or GuideActPose.CompleteCheer ? 1.45f : 1.0f;
        const float k = 18f;
        const float damp = 4.2f;

        var accL = (wind * energyBoost - _tailPhaseL) * k - _tailVelL * damp;
        _tailVelL += accL * dt;
        _tailPhaseL += _tailVelL * dt;

        var accR = ((-wind * 0.85f + 0.15f) * energyBoost - _tailPhaseR) * k - _tailVelR * damp;
        _tailVelR += accR * dt;
        _tailPhaseR += _tailVelR * dt;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new MikuDrawOp(
            new Rect(Bounds.Size),
            _pose,
            StageThemePalette.ForMood(_mood),
            _elapsed,
            _tailPhaseL,
            _tailPhaseR,
            _gazeX,
            _gazeY,
            _pulseEnergy,
            _speechEnergy,
            _reachWeight,
            _reachTargetLocal,
            _reducedMotion));
    }

    /// <summary>Headless rasterization helper used by self-tests to verify pixel output across all poses.</summary>
    public static SKBitmap RenderPoseToBitmap(GuideActPose pose, StageMood mood, int width = 420, int height = 560, float time = 1.25f)
    {
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        DrawMiku(
            canvas,
            width,
            height,
            pose,
            StageThemePalette.ForMood(mood),
            time,
            tailL: 0.25f,
            tailR: -0.20f,
            gazeX: 0.25f,
            gazeY: -0.05f,
            pulse: 0.45f,
            speech: pose is GuideActPose.WelcomeWave or GuideActPose.CompleteCheer ? 0.6f : 0.1f,
            reachWeight: pose == GuideActPose.ConfigPoint ? 0.9f : 0f,
            reachTarget: pose == GuideActPose.ConfigPoint ? new Point(width * 0.92, height * 0.46) : null,
            reducedMotion: false);
        return bmp;
    }

    private sealed class MikuDrawOp(
        Rect bounds,
        GuideActPose pose,
        StageThemePalette palette,
        float time,
        float tailL,
        float tailR,
        float gazeX,
        float gazeY,
        float pulse,
        float speech,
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
            DrawMiku(
                lease.SkCanvas,
                (float)Bounds.Width,
                (float)Bounds.Height,
                pose,
                palette,
                time,
                tailL,
                tailR,
                gazeX,
                gazeY,
                pulse,
                speech,
                reachWeight,
                reachTarget,
                reducedMotion);
        }
    }

    internal static void DrawMiku(
        SKCanvas canvas,
        float w,
        float h,
        GuideActPose pose,
        StageThemePalette palette,
        float time,
        float tailL,
        float tailR,
        float gazeX,
        float gazeY,
        float pulse,
        float speech,
        float reachWeight,
        Point? reachTarget,
        bool reducedMotion)
    {
        if (w < 80 || h < 120) return;

        // Character coordinate system normalized around a 360x520 virtual canvas centered on stage-left.
        var scale = MathF.Min(w / 370f, h / 540f);
        var cx = w * 0.50f;
        var baseY = h * 0.94f;
        var breath = reducedMotion ? 0f : MathF.Sin(time * 2.4f) * 3.5f;
        var bounce = pose switch
        {
            GuideActPose.InstallEncore => reducedMotion ? 0f : MathF.Abs(MathF.Sin(time * 5.2f)) * -10f,
            GuideActPose.CompleteCheer => reducedMotion ? 0f : MathF.Abs(MathF.Sin(time * 4.2f)) * -8f,
            GuideActPose.TwilightFarewell => 6f,
            _ => 0f
        };
        var headTilt = pose switch
        {
            GuideActPose.WelcomeWave => -4.5f + MathF.Sin(time * 1.9f) * 2.5f,
            GuideActPose.DisclaimerAttention => 2.5f,
            GuideActPose.AuditScan => -3.0f + gazeX * 5f,
            GuideActPose.ConfigPoint => 5.0f,
            GuideActPose.InstallEncore => MathF.Sin(time * 4.8f) * 6.5f,
            GuideActPose.CompleteCheer => -6.0f + MathF.Sin(time * 3.1f) * 3.0f,
            GuideActPose.TwilightFarewell => 8.5f,
            _ => 0f
        };

        // Palette tokens (Image-1 vibrant hi-bit cyan + neon magenta + deep indigo ink).
        var isFarewell = pose == GuideActPose.TwilightFarewell;
        var ink = new SKColor(0x0B, 0x10, 0x20);
        var tealMain = isFarewell ? new SKColor(0x46, 0xB8, 0xC6) : new SKColor(0x2E, 0xDF, 0xD3);
        var tealLight = isFarewell ? new SKColor(0x88, 0xE2, 0xEE) : new SKColor(0x86, 0xFF, 0xF7);
        var tealShadow = isFarewell ? new SKColor(0x1E, 0x5D, 0x79) : new SKColor(0x14, 0x7A, 0x8C);
        var tealDeep = new SKColor(0x0E, 0x3A, 0x52);
        var magenta = palette.SecondaryNeon;
        var skin = new SKColor(0xFF, 0xE6, 0xDC);
        var skinShade = new SKColor(0xF0, 0xBE, 0xB6);
        var blouse = new SKColor(0xD5, 0xE3, 0xF0);
        var blouseShade = new SKColor(0x95, 0xA8, 0xC4);
        var darkFabric = new SKColor(0x18, 0x1E, 0x32);
        var darkFabricHi = new SKColor(0x2C, 0x35, 0x52);

        canvas.Save();
        canvas.Translate(cx, baseY + breath + bounce);
        canvas.Scale(scale, scale);

        // 1. Subtle neon silhouette halo behind Miku (boosts on energy pulses).
        using (var haloPaint = new SKPaint
        {
            IsAntialias = true,
            Color = palette.PrimaryNeon.WithAlpha((byte)Math.Clamp(48 + pulse * 55, 30, 145)),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 26f)
        })
        {
            canvas.DrawOval(0, -250f, 128f, 178f, haloPaint);
        }

        // 2. Flowing 6-segment spring twin-tails (behind body, intentionally overflowing stage borders!).
        DrawTwinTail(canvas, side: -1, tailPhase: tailL, time, ink, tealMain, tealLight, tealShadow, tealDeep, magenta);
        DrawTwinTail(canvas, side: +1, tailPhase: tailR, time, ink, tealMain, tealLight, tealShadow, tealDeep, magenta);

        // 3. Back hair drape.
        using (var backHair = new SKPath())
        {
            backHair.MoveTo(-58, -322);
            backHair.QuadTo(-72, -255, -52, -206);
            backHair.LineTo(52, -206);
            backHair.QuadTo(72, -255, 58, -322);
            backHair.Close();
            FillAndOutline(canvas, backHair, tealShadow, ink, 4.5f);
        }

        // 4. Pleated skirt + cyan neon trim.
        DrawSkirt(canvas, ink, darkFabric, darkFabricHi, tealMain, magenta);

        // 5. Torso (silver-white sleeveless top + collar + cyan necktie + shoulder badge "01").
        DrawTorsoAndTie(canvas, ink, blouse, blouseShade, darkFabric, tealMain, tealLight, tealShadow, magenta, skin, skinShade, time);

        // 6. Left & Right Arms (dynamic per-act poses + interactive reach!).
        DrawArms(canvas, pose, time, reachWeight, reachTarget, cx, baseY + breath + bounce, scale,
            ink, skin, skinShade, darkFabric, darkFabricHi, tealMain, magenta, palette);

        // 7. Head + Face + Tracking Eyes + Blink + LipSync + Layered Pixel Bangs + Headset + Hair Cubes.
        canvas.Save();
        canvas.Translate(0, -328);
        canvas.RotateDegrees(headTilt);

        DrawNeckAndFace(canvas, pose, time, gazeX, gazeY, speech, ink, skin, skinShade, tealMain, tealLight, magenta);
        DrawFrontHairAndHeadset(canvas, time, tailL, tailR, ink, tealMain, tealLight, tealShadow, darkFabric, magenta);

        canvas.Restore();

        // 8. Floating pixel energy sparkles around Miku during high-energy / complete states.
        if (pose is GuideActPose.InstallEncore or GuideActPose.CompleteCheer || pulse > 0.25f)
        {
            DrawCharacterSparkles(canvas, time, palette, 0.55f + pulse * 0.6f);
        }

        canvas.Restore();
    }

    private static void DrawTwinTail(
        SKCanvas canvas,
        int side,
        float tailPhase,
        float time,
        SKColor ink,
        SKColor tealMain,
        SKColor tealLight,
        SKColor tealShadow,
        SKColor tealDeep,
        SKColor magenta)
    {
        // Anchor near upper temple; sweeps outward and cascades downward past frame bounds.
        var rootX = side * 66f;
        var rootY = -362f;

        Span<SKPoint> spine = stackalloc SKPoint[7];
        spine[0] = new SKPoint(rootX, rootY);
        for (var i = 1; i <= 6; i++)
        {
            var u = i / 6f;
            var sway = MathF.Sin(time * 2.1f - i * 0.55f + side) * (10f + u * 26f) + tailPhase * (18f * u);
            var outX = side * (66f + MathF.Sin(u * MathF.PI * 0.65f) * 98f + u * 44f) + sway;
            var downY = rootY - 26f * MathF.Sin(u * MathF.PI * 0.4f) + u * u * 355f;
            spine[i] = new SKPoint(outX, downY);
        }

        using var outer = new SKPath();
        using var innerLight = new SKPath();

        // Build tapered ribbon around spine.
        var leftPts = new SKPoint[7];
        var rightPts = new SKPoint[7];
        for (var i = 0; i <= 6; i++)
        {
            var u = i / 6f;
            var halfW = i == 0 ? 15f : Lerp(26f, 5f, u * u) + MathF.Sin(u * MathF.PI) * 14f;
            var tangent = i < 6
                ? new SKPoint(spine[i + 1].X - spine[i].X, spine[i + 1].Y - spine[i].Y)
                : new SKPoint(spine[i].X - spine[i - 1].X, spine[i].Y - spine[i - 1].Y);
            var len = MathF.Max(1f, MathF.Sqrt(tangent.X * tangent.X + tangent.Y * tangent.Y));
            var nx = -tangent.Y / len;
            var ny = tangent.X / len;

            leftPts[i] = new SKPoint(spine[i].X + nx * halfW, spine[i].Y + ny * halfW);
            rightPts[i] = new SKPoint(spine[i].X - nx * halfW, spine[i].Y - ny * halfW);
        }

        outer.MoveTo(leftPts[0]);
        for (var i = 1; i <= 6; i++) outer.LineTo(leftPts[i]);
        outer.LineTo(new SKPoint(spine[6].X + side * 12f, spine[6].Y + 26f));
        for (var i = 6; i >= 0; i--) outer.LineTo(rightPts[i]);
        outer.Close();

        // Secondary flowing wisp strand for Image-1 anime silhouette richness.
        using var wisp = new SKPath();
        wisp.MoveTo(spine[2]);
        wisp.QuadTo(spine[4].X + side * 36f, spine[4].Y - 12f, spine[5].X + side * 48f, spine[5].Y + 40f);
        wisp.QuadTo(spine[4].X + side * 16f, spine[4].Y + 18f, spine[3].X, spine[3].Y + 8f);
        wisp.Close();

        FillAndOutline(canvas, wisp, tealShadow, ink, 4f);

        using (var grad = new SKPaint
        {
            IsAntialias = false,
            Style = SKPaintStyle.Fill,
            Shader = SKShader.CreateLinearGradient(
                spine[0], spine[6],
                [tealMain, tealMain, tealShadow, tealDeep],
                [0f, 0.45f, 0.78f, 1f],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawPath(outer, grad);
        }

        // Crisp pixel highlight ribbon along upper curve of twin-tail.
        innerLight.MoveTo(spine[0].X, spine[0].Y - 4f);
        for (var i = 1; i <= 5; i++)
            innerLight.LineTo(spine[i].X - side * 4f, spine[i].Y - 6f);
        using (var hiPaint = new SKPaint
        {
            IsAntialias = false,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 7f,
            StrokeCap = SKStrokeCap.Square,
            Color = tealLight.WithAlpha(215)
        })
        {
            canvas.DrawPath(innerLight, hiPaint);
        }

        using (var outline = new SKPaint
        {
            IsAntialias = false,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 4.5f,
            StrokeJoin = SKStrokeJoin.Miter,
            Color = ink
        })
        {
            canvas.DrawPath(outer, outline);
        }

        // Iconic black & neon-magenta rectangular hair tie cube!
        canvas.Save();
        canvas.Translate(rootX + side * 4f, rootY - 6f);
        canvas.RotateDegrees(side * 24f);
        using var tieBg = new SKPaint { IsAntialias = false, Color = new SKColor(0x16, 0x1A, 0x2B) };
        using var tieRim = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 4.5f, Color = magenta };
        using var tieInk = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, Color = ink };
        var tieRect = new SKRect(-16, -24, 16, 24);
        canvas.DrawRect(tieRect, tieBg);
        canvas.DrawRect(tieRect, tieRim);
        canvas.DrawRect(new SKRect(-19, -27, 19, 27), tieInk);
        canvas.Restore();
    }

    private static void DrawSkirt(SKCanvas canvas, SKColor ink, SKColor darkFabric, SKColor darkFabricHi, SKColor tealMain, SKColor magenta)
    {
        using var skirt = new SKPath();
        skirt.MoveTo(-54, -124);
        skirt.LineTo(54, -124);
        skirt.LineTo(98, -28);
        skirt.LineTo(-98, -28);
        skirt.Close();
        FillAndOutline(canvas, skirt, darkFabric, ink, 4.5f);

        // Pleat highlights.
        using var pleatPaint = new SKPaint { IsAntialias = false, Color = darkFabricHi };
        for (var i = -3; i <= 3; i += 2)
        {
            using var pleat = new SKPath();
            var topX = i * 14f;
            var botX = i * 24f;
            pleat.MoveTo(topX - 4, -120);
            pleat.LineTo(topX + 4, -120);
            pleat.LineTo(botX + 10, -32);
            pleat.LineTo(botX - 6, -32);
            pleat.Close();
            canvas.DrawPath(pleat, pleatPaint);
        }

        // Cyan neon lower hem stripe + subtle magenta belt detail.
        using var trimPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 5f, Color = tealMain };
        canvas.DrawLine(-93, -38, 93, -38, trimPaint);
        using var beltPaint = new SKPaint { IsAntialias = false, Color = magenta };
        canvas.DrawRect(-52, -128, 104, 5, beltPaint);
    }

    private static void DrawTorsoAndTie(
        SKCanvas canvas,
        SKColor ink,
        SKColor blouse,
        SKColor blouseShade,
        SKColor darkFabric,
        SKColor tealMain,
        SKColor tealLight,
        SKColor tealShadow,
        SKColor magenta,
        SKColor skin,
        SKColor skinShade,
        float time)
    {
        // Shoulders (exposed sleeveless anime silhouette).
        using var shoulders = new SKPath();
        shoulders.MoveTo(-52, -252);
        shoulders.QuadTo(-72, -246, -74, -220);
        shoulders.LineTo(-50, -214);
        shoulders.LineTo(50, -214);
        shoulders.LineTo(74, -220);
        shoulders.QuadTo(72, -246, 52, -252);
        shoulders.Close();
        FillAndOutline(canvas, shoulders, skin, ink, 4f);

        // Iconic "01" pixel mark on left upper arm/shoulder (viewer's left).
        DrawPixel01Mark(canvas, -65, -234, magenta);

        // Main silver-white sleeveless vest/blouse.
        using var vest = new SKPath();
        vest.MoveTo(-48, -256);
        vest.LineTo(48, -256);
        vest.LineTo(56, -122);
        vest.LineTo(-56, -122);
        vest.Close();
        FillAndOutline(canvas, vest, blouse, ink, 4.5f);

        // Cel-shaded right side shadow of vest.
        using var shade = new SKPath();
        shade.MoveTo(18, -254);
        shade.LineTo(46, -254);
        shade.LineTo(54, -124);
        shade.LineTo(24, -124);
        shade.Close();
        using (var sp = new SKPaint { IsAntialias = false, Color = blouseShade })
            canvas.DrawPath(shade, sp);

        // Dark sailor-tech collar + teal trim.
        using var collar = new SKPath();
        collar.MoveTo(-44, -264);
        collar.LineTo(0, -224);
        collar.LineTo(44, -264);
        collar.LineTo(52, -248);
        collar.LineTo(0, -206);
        collar.LineTo(-52, -248);
        collar.Close();
        FillAndOutline(canvas, collar, darkFabric, ink, 4f);

        using (var trim = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, Color = tealMain })
        {
            canvas.DrawLine(-44, -252, 0, -214, trim);
            canvas.DrawLine(44, -252, 0, -214, trim);
        }

        // Cyan necktie (sways slightly with movement).
        var tieSway = MathF.Sin(time * 2.2f) * 3.5f;
        using var tie = new SKPath();
        tie.MoveTo(-11, -224);
        tie.LineTo(11, -224);
        tie.LineTo(18 + tieSway, -112);
        tie.LineTo(tieSway, -96);
        tie.LineTo(-18 + tieSway, -112);
        tie.Close();
        FillAndOutline(canvas, tie, tealMain, ink, 4f);

        using (var tieHi = new SKPaint { IsAntialias = false, Color = tealLight })
            canvas.DrawRect(-5 + tieSway * 0.4f, -214, 6, 86, tieHi);
        using (var tieClip = new SKPaint { IsAntialias = false, Color = darkFabric })
            canvas.DrawRect(-12 + tieSway * 0.3f, -172, 24, 6, tieClip);

        // Neck shadow triangle.
        using (var ns = new SKPaint { IsAntialias = false, Color = skinShade })
            canvas.DrawRect(-14, -278, 28, 16, ns);
    }

    private static void DrawArms(
        SKCanvas canvas,
        GuideActPose pose,
        float time,
        float reachWeight,
        Point? reachTarget,
        float originX,
        float originY,
        float scale,
        SKColor ink,
        SKColor skin,
        SKColor skinShade,
        SKColor darkFabric,
        SKColor darkFabricHi,
        SKColor tealMain,
        SKColor magenta,
        StageThemePalette palette)
    {
        // Viewer-left arm (Miku's right arm: open welcoming / cheer / subtle pose).
        var lShoulder = new SKPoint(-56, -232);
        var (lElbow, lHand) = pose switch
        {
            GuideActPose.WelcomeWave => (new SKPoint(-106, -182), new SKPoint(-132, -232 + MathF.Sin(time * 5.2f) * 14f)),
            GuideActPose.InstallEncore => (new SKPoint(-108, -226), new SKPoint(-124, -296 + MathF.Sin(time * 6.5f) * 10f)),
            GuideActPose.CompleteCheer => (new SKPoint(-104, -234), new SKPoint(-116, -304 + MathF.Sin(time * 4.5f) * 8f)),
            GuideActPose.DisclaimerAttention => (new SKPoint(-86, -170), new SKPoint(-62, -138)),
            GuideActPose.TwilightFarewell => (new SKPoint(-82, -172), new SKPoint(-48, -132)),
            _ => (new SKPoint(-92, -176), new SKPoint(-104, -124 + MathF.Sin(time * 2.1f) * 5f))
        };
        DrawSingleArm(canvas, lShoulder, lElbow, lHand, ink, skin, darkFabric, darkFabricHi, tealMain, magenta);

        // Viewer-right arm (Miku's left arm: points toward HUD / reaches to click buttons!).
        var rShoulder = new SKPoint(56, -232);
        var (rElbow, rHand) = pose switch
        {
            GuideActPose.WelcomeWave => (new SKPoint(94, -186), new SKPoint(72, -252)), // touching headset like Image-1!
            GuideActPose.DisclaimerAttention => (new SKPoint(108, -188), new SKPoint(148, -200)),
            GuideActPose.AuditScan => (new SKPoint(106, -196), new SKPoint(146, -234 + MathF.Sin(time * 3.4f) * 6f)),
            GuideActPose.ConfigPoint => (new SKPoint(112, -192), new SKPoint(156, -214 + MathF.Sin(time * 2.8f) * 5f)),
            GuideActPose.InstallEncore => (new SKPoint(108, -228), new SKPoint(128, -298 - MathF.Sin(time * 6.5f) * 10f)),
            GuideActPose.CompleteCheer => (new SKPoint(106, -232), new SKPoint(120, -302 - MathF.Sin(time * 4.5f) * 8f)),
            GuideActPose.TwilightFarewell => (new SKPoint(84, -172), new SKPoint(48, -132)),
            _ => (new SKPoint(94, -182), new SKPoint(110, -142))
        };

        // Smooth IK blend when reaching toward an actual HUD button!
        if (reachWeight > 0.02f && reachTarget is { } pt && scale > 0.05f)
        {
            var localTarget = new SKPoint(
                Math.Clamp((float)((pt.X - originX) / scale), 60f, 220f),
                Math.Clamp((float)((pt.Y - originY) / scale), -310f, -90f));
            rHand = new SKPoint(
                Lerp(rHand.X, localTarget.X, reachWeight),
                Lerp(rHand.Y, localTarget.Y, reachWeight));
            rElbow = new SKPoint(
                Lerp(rElbow.X, (rShoulder.X + rHand.X) * 0.52f, reachWeight),
                Lerp(rElbow.Y, (rShoulder.Y + rHand.Y) * 0.52f + 22f, reachWeight));
        }

        DrawSingleArm(canvas, rShoulder, rElbow, rHand, ink, skin, darkFabric, darkFabricHi, tealMain, magenta);

        // Luminous pixel pointer ring at hand when actively guiding/reaching.
        if (reachWeight > 0.25f)
        {
            using var ringPaint = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3.5f,
                Color = palette.PrimaryNeon.WithAlpha((byte)(220 * reachWeight))
            };
            var r = 10f + MathF.Sin(time * 8f) * 3f;
            canvas.DrawCircle(rHand.X + 8f, rHand.Y, r, ringPaint);
            ringPaint.Color = palette.SecondaryNeon.WithAlpha((byte)(170 * reachWeight));
            canvas.DrawCircle(rHand.X + 8f, rHand.Y, r + 6f, ringPaint);
        }
    }

    private static void DrawSingleArm(
        SKCanvas canvas,
        SKPoint shoulder,
        SKPoint elbow,
        SKPoint hand,
        SKColor ink,
        SKColor skin,
        SKColor darkFabric,
        SKColor darkFabricHi,
        SKColor tealMain,
        SKColor magenta)
    {
        // Upper arm (skin).
        using (var inkStroke = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeWidth = 24f, Color = ink })
            canvas.DrawLine(shoulder, elbow, inkStroke);
        using (var skinStroke = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeWidth = 16f, Color = skin })
            canvas.DrawLine(shoulder, elbow, skinStroke);

        // Detached black cyber-sleeve (arm warmer) from elbow to wrist with magenta/cyan trim.
        using (var inkSleeve = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Square, StrokeWidth = 30f, Color = ink })
            canvas.DrawLine(elbow, hand, inkSleeve);
        using (var sleeveFill = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Square, StrokeWidth = 22f, Color = darkFabric })
            canvas.DrawLine(elbow, hand, sleeveFill);
        using (var sleeveHi = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Square, StrokeWidth = 6f, Color = darkFabricHi })
            canvas.DrawLine(new SKPoint(elbow.X, elbow.Y - 4f), new SKPoint(hand.X, hand.Y - 4f), sleeveHi);

        // Cuff trim near hand.
        var cuffT = 0.84f;
        var cuffPt = new SKPoint(Lerp(elbow.X, hand.X, cuffT), Lerp(elbow.Y, hand.Y, cuffT));
        using (var cuffPaint = new SKPaint { IsAntialias = false, Color = tealMain })
            canvas.DrawCircle(cuffPt, 11f, cuffPaint);
        using (var dotPaint = new SKPaint { IsAntialias = false, Color = magenta })
            canvas.DrawRect(elbow.X - 4f, elbow.Y - 4f, 8f, 8f, dotPaint);

        // Crisp stylized hand silhouette.
        using (var handOutline = new SKPaint { IsAntialias = false, Color = ink })
            canvas.DrawCircle(hand, 14f, handOutline);
        using (var handFill = new SKPaint { IsAntialias = false, Color = skin })
            canvas.DrawCircle(hand, 10.5f, handFill);
    }

    private static void DrawNeckAndFace(
        SKCanvas canvas,
        GuideActPose pose,
        float time,
        float gazeX,
        float gazeY,
        float speech,
        SKColor ink,
        SKColor skin,
        SKColor skinShade,
        SKColor tealMain,
        SKColor tealLight,
        SKColor magenta)
    {
        // Neck.
        using (var neckPath = new SKPath())
        {
            neckPath.AddRect(new SKRect(-13, 42, 13, 66));
            FillAndOutline(canvas, neckPath, skin, ink, 4f);
        }

        // Anime jawline & head contour.
        using var face = new SKPath();
        face.MoveTo(-54, -22);
        face.QuadTo(-56, 26, -34, 44);
        face.QuadTo(0, 62, 34, 44);
        face.QuadTo(56, 26, 54, -22);
        face.QuadTo(52, -72, 0, -76);
        face.QuadTo(-52, -72, -54, -22);
        face.Close();
        FillAndOutline(canvas, face, skin, ink, 4.5f);

        // Soft cheek blush pixel stripes.
        using (var blush = new SKPaint { IsAntialias = false, Color = new SKColor(0xFF, 0x6B, 0x9C, 120) })
        {
            canvas.DrawRect(-42, 14, 16, 6, blush);
            canvas.DrawRect(26, 14, 16, 6, blush);
        }

        // Periodic natural blink (every ~3.8s).
        var blinkCycle = time % 3.8f;
        var isBlinking = blinkCycle > 3.66f;
        var happyArcEyes = pose is GuideActPose.CompleteCheer or GuideActPose.InstallEncore && MathF.Sin(time * 2.3f) > 0.35f;

        DrawEye(canvas, centerX: -24f, centerY: -2f, gazeX, gazeY, isBlinking, happyArcEyes, pose == GuideActPose.TwilightFarewell, ink, tealMain, tealLight);
        DrawEye(canvas, centerX: +24f, centerY: -2f, gazeX, gazeY, isBlinking, happyArcEyes, pose == GuideActPose.TwilightFarewell, ink, tealMain, tealLight);

        // Small anime nose dot.
        using (var nose = new SKPaint { IsAntialias = false, Color = skinShade })
            canvas.DrawRect(-2, 14, 4, 4, nose);

        // Mouth (lip-sync + pose expression).
        DrawMouth(canvas, pose, speech, ink, magenta);
    }

    private static void DrawEye(
        SKCanvas canvas,
        float centerX,
        float centerY,
        float gazeX,
        float gazeY,
        bool blinking,
        bool happyArc,
        bool gentleHalfClose,
        SKColor ink,
        SKColor tealMain,
        SKColor tealLight)
    {
        if (blinking || happyArc)
        {
            using var arc = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 4.5f, Color = ink };
            using var path = new SKPath();
            if (happyArc)
            {
                path.MoveTo(centerX - 14, centerY + 3);
                path.QuadTo(centerX, centerY - 11, centerX + 14, centerY + 3);
            }
            else
            {
                path.MoveTo(centerX - 14, centerY + 2);
                path.LineTo(centerX + 14, centerY + 2);
            }
            canvas.DrawPath(path, arc);
            return;
        }

        // Sclera.
        var eyeRect = new SKRect(centerX - 14, centerY - 14, centerX + 14, centerY + 13);
        using (var white = new SKPaint { IsAntialias = false, Color = SKColors.White })
            canvas.DrawRect(eyeRect, white);

        // Cursor-tracking iris.
        var ox = Math.Clamp(gazeX * 4.5f, -4.5f, 4.5f);
        var oy = Math.Clamp(gazeY * 3.0f, -3.0f, 3.0f);
        var irisRect = new SKRect(centerX - 10 + ox, centerY - 11 + oy, centerX + 10 + ox, centerY + 11 + oy);
        using (var iris = new SKPaint
        {
            IsAntialias = false,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(irisRect.Left, irisRect.Top),
                new SKPoint(irisRect.Left, irisRect.Bottom),
                [new SKColor(0x0D, 0x35, 0x4C), tealMain, tealLight],
                [0f, 0.55f, 1f],
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(irisRect, iris);
        }

        // Deep pupil + twin anime sparkle highlights.
        using (var pupil = new SKPaint { IsAntialias = false, Color = ink })
            canvas.DrawRect(centerX - 5 + ox, centerY - 4 + oy, 10, 9, pupil);
        using (var sparkle = new SKPaint { IsAntialias = false, Color = SKColors.White })
        {
            canvas.DrawRect(centerX - 8 + ox, centerY - 9 + oy, 6, 6, sparkle);
            canvas.DrawRect(centerX + 3 + ox, centerY + 4 + oy, 4, 4, sparkle);
        }

        // Upper eyelash arch.
        using var lash = new SKPaint { IsAntialias = false, Color = ink };
        var lashH = gentleHalfClose ? 8f : 5.5f;
        canvas.DrawRect(centerX - 16, centerY - 16, 32, lashH, lash);
    }

    private static void DrawMouth(SKCanvas canvas, GuideActPose pose, float speech, SKColor ink, SKColor magenta)
    {
        var openAmount = pose switch
        {
            GuideActPose.WelcomeWave or GuideActPose.CompleteCheer or GuideActPose.InstallEncore => MathF.Max(0.42f, speech),
            GuideActPose.TwilightFarewell => speech * 0.35f,
            _ => speech * 0.7f
        };

        if (openAmount > 0.16f)
        {
            var h = 6f + openAmount * 11f;
            var w = 13f + openAmount * 5f;
            using var mouthPath = new SKPath();
            mouthPath.MoveTo(-w, 26);
            mouthPath.LineTo(w, 26);
            mouthPath.QuadTo(0, 26 + h * 1.45f, -w, 26);
            mouthPath.Close();
            FillAndOutline(canvas, mouthPath, new SKColor(0xD8, 0x3F, 0x6B), ink, 3.5f);
            using var tongue = new SKPaint { IsAntialias = false, Color = new SKColor(0xFF, 0x8F, 0xA8) };
            canvas.DrawRect(-w * 0.55f, 26 + h * 0.52f, w * 1.1f, MathF.Max(3f, h * 0.35f), tongue);
        }
        else
        {
            using var smile = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, Color = ink };
            using var p = new SKPath();
            if (pose == GuideActPose.TwilightFarewell)
            {
                p.MoveTo(-9, 31);
                p.QuadTo(0, 34, 9, 31);
            }
            else
            {
                p.MoveTo(-10, 28);
                p.QuadTo(0, 35, 10, 28);
            }
            canvas.DrawPath(p, smile);
        }
    }

    private static void DrawFrontHairAndHeadset(
        SKCanvas canvas,
        float time,
        float tailL,
        float tailR,
        SKColor ink,
        SKColor tealMain,
        SKColor tealLight,
        SKColor tealShadow,
        SKColor darkFabric,
        SKColor magenta)
    {
        // Crown & swept anime bangs (layered pixel silhouette).
        using var crown = new SKPath();
        crown.MoveTo(-66, -12);
        crown.QuadTo(-72, -76, 0, -90);
        crown.QuadTo(72, -76, 66, -12);
        crown.LineTo(52, 26);
        crown.LineTo(42, -14);
        crown.LineTo(26, -6);
        crown.LineTo(16, -24);
        crown.LineTo(4, -2);
        crown.LineTo(-8, -22);
        crown.LineTo(-22, -4);
        crown.LineTo(-38, -16);
        crown.LineTo(-52, 26);
        crown.Close();
        FillAndOutline(canvas, crown, tealMain, ink, 4.5f);

        // Ahoge (lively top hair sprig that bounces!).
        var ahogeSway = MathF.Sin(time * 3.4f) * 5f + (tailL - tailR) * 4f;
        using var ahoge = new SKPath();
        ahoge.MoveTo(-4, -88);
        ahoge.QuadTo(10 + ahogeSway, -118, 28 + ahogeSway, -96);
        ahoge.QuadTo(12 + ahogeSway * 0.5f, -104, 4, -86);
        ahoge.Close();
        FillAndOutline(canvas, ahoge, tealLight, ink, 3.5f);

        // Signature horizontal pixel anime hair highlight halo across bangs.
        using (var hi = new SKPaint { IsAntialias = false, Color = tealLight })
        {
            canvas.DrawRect(-44, -52, 22, 8, hi);
            canvas.DrawRect(-12, -56, 26, 9, hi);
            canvas.DrawRect(24, -50, 20, 8, hi);
        }
        using (var sh = new SKPaint { IsAntialias = false, Color = tealShadow })
        {
            canvas.DrawRect(-56, -28, 12, 28, sh);
            canvas.DrawRect(44, -28, 12, 28, sh);
        }

        // Cyber headset band + earcups + boom mic (Image-1 neon magenta glow accents).
        using (var band = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 8f, Color = darkFabric })
            canvas.DrawArc(new SKRect(-70, -96, 70, 32), 192, 156, false, band);
        using (var bandNeon = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, Color = magenta })
            canvas.DrawArc(new SKRect(-70, -96, 70, 32), 198, 144, false, bandNeon);

        DrawEarcup(canvas, -66, -12, ink, darkFabric, magenta);
        DrawEarcup(canvas, +66, -12, ink, darkFabric, magenta);

        // Boom microphone curving from left earcup toward cheek.
        using var mic = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, Color = darkFabric };
        using var micPath = new SKPath();
        micPath.MoveTo(-64, 4);
        micPath.QuadTo(-54, 24, -30, 24);
        canvas.DrawPath(micPath, mic);
        using var micTip = new SKPaint { IsAntialias = false, Color = tealLight };
        canvas.DrawRect(-33, 21, 7, 6, micTip);
    }

    private static void DrawEarcup(SKCanvas canvas, float x, float y, SKColor ink, SKColor darkFabric, SKColor magenta)
    {
        var rect = new SKRect(x - 11, y - 20, x + 11, y + 20);
        using var bg = new SKPaint { IsAntialias = false, Color = darkFabric };
        using var rim = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f, Color = ink };
        using var led = new SKPaint { IsAntialias = false, Color = magenta };
        canvas.DrawRect(rect, bg);
        canvas.DrawRect(rect, rim);
        canvas.DrawRect(x - 6, y - 12, 12, 6, led);
        canvas.DrawRect(x - 6, y - 2, 12, 6, led);
        canvas.DrawRect(x - 6, y + 8, 12, 5, led);
    }

    private static void DrawPixel01Mark(SKCanvas canvas, float x, float y, SKColor color)
    {
        using var p = new SKPaint { IsAntialias = false, Color = color };
        // Crisp 3px pixel "0"
        canvas.DrawRect(x, y, 9, 3, p);
        canvas.DrawRect(x, y + 12, 9, 3, p);
        canvas.DrawRect(x, y, 3, 15, p);
        canvas.DrawRect(x + 6, y, 3, 15, p);
        // Crisp 3px pixel "1"
        canvas.DrawRect(x + 13, y, 3, 15, p);
        canvas.DrawRect(x + 11, y + 2, 3, 3, p);
    }

    private static void DrawCharacterSparkles(SKCanvas canvas, float time, StageThemePalette p, float intensity)
    {
        using var paint = new SKPaint { IsAntialias = false };
        for (var i = 0; i < 6; i++)
        {
            var angle = time * 1.4f + i * (MathF.PI / 3f);
            var rx = MathF.Cos(angle) * (128f + (i % 2) * 24f);
            var ry = -245f + MathF.Sin(angle) * 145f;
            var alpha = (byte)Math.Clamp((150 + 95 * MathF.Sin(time * 5f + i)) * intensity, 40, 255);
            paint.Color = (i % 2 == 0 ? p.PrimaryNeon : p.SecondaryNeon).WithAlpha(alpha);
            canvas.DrawRect(rx - 2, ry - 7, 4, 14, paint);
            canvas.DrawRect(rx - 7, ry - 2, 14, 4, paint);
        }
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static void FillAndOutline(SKCanvas canvas, SKPath path, SKColor fill, SKColor outline, float strokeWidth)
    {
        using var f = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Fill, Color = fill };
        using var s = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = strokeWidth, StrokeJoin = SKStrokeJoin.Miter, Color = outline };
        canvas.DrawPath(path, f);
        canvas.DrawPath(path, s);
    }
}
