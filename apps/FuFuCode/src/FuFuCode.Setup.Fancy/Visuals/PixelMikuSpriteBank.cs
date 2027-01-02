using SkiaSharp;

namespace FuFuCode.Setup.Fancy.Visuals;

public enum PixelSpriteKind
{
    Welcome = 0,
    Encore = 1,
    Farewell = 2
}

public enum PixelExpression
{
    Normal = 0,
    Calm = 1,
    Blink = 2,
    BlinkOpen = 3,
    TalkMid = 4,
    Wink = 5,
    HappyBlush = 6,
    Starry = 7,
    Flustered = 8
}

public enum PixelGazeBucket
{
    Center = 0,
    Left = 1,
    Right = 2,
    UpRight = 3,
    DownRight = 4,
    UpLeft = 5,
    DownLeft = 6
}

public enum PixelOutlineTone
{
    Cyan = 0,
    Pink = 1,
    BrightAqua = 2,
    AlertRed = 3,
    TwilightViolet = 4
}

public enum PixelHitZone
{
    None = 0,
    Head = 1,
    Headset = 2,
    HighFiveHand = 3,
    TwintailLeft = 4,
    TwintailRight = 5,
    Body = 6
}

/// <summary>
/// Loads embedded hi-bit pixel Miku sprites once and pre-bakes:
/// - 9 pixel-grid-accurate facial expressions + 7 real pupil eye-gaze buckets (for live mouse eye tracking!),
/// - 5 pre-tinted 1px crisp neon silhouette outlines (zero per-frame SKColorFilter allocation),
/// - Pre-baked soft radial stage halo SKImages (zero per-frame SKMaskFilter.CreateBlur!),
/// - Flat O(1) byte[] opacity mask (zero SKBitmap.GetPixel on pointer move!).
/// </summary>
internal static class PixelMikuSpriteBank
{
    internal readonly record struct EyeBox(int Cx, int Cy, int Rx, int Ry);
    internal readonly record struct MouthBox(int Cx, int Cy, int Rx, int Ry, bool NativeOpen);
    internal readonly record struct IntRect(int X0, int Y0, int X1, int Y1)
    {
        public bool Contains(int x, int y) => x >= X0 && x <= X1 && y >= Y0 && y <= Y1;
    }

    internal sealed record SpriteSpec(
        string FileName,
        EyeBox LeftEye,
        EyeBox RightEye,
        MouthBox Mouth,
        (int X, int Y) LeftCheek,
        (int X, int Y) RightCheek,
        (int X, int Y) SweatPos,
        SKColor Skin,
        SKColor SkinShadow,
        SKColor Lash,
        int BlushHalfWidth,
        IntRect HeadZone,
        IntRect[] HeadsetZones,
        IntRect[] HandZones,
        IntRect LeftTailZone,
        IntRect RightTailZone,
        SKPoint EyesCenter,
        SKPoint HandCenter,
        SKPoint HeadsetCenter,
        SKPoint HeadTop,
        SKPoint EmoteAnchor,
        SKPoint PropAnchor);

    internal sealed class SpritePack
    {
        public required IReadOnlyDictionary<PixelExpression, SKImage> Expressions { get; init; }
        public required IReadOnlyDictionary<PixelGazeBucket, SKImage> NormalGaze { get; init; }
        public required IReadOnlyDictionary<PixelGazeBucket, SKImage> CalmGaze { get; init; }
        public required IReadOnlyDictionary<PixelOutlineTone, SKImage> Outlines { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required SKPoint EyesCenter { get; init; }
        public required SKPoint HandCenter { get; init; }
        public required SKPoint HeadsetCenter { get; init; }
        public required SKPoint HeadTop { get; init; }
        public required SKPoint EmoteAnchor { get; init; }
        public required SKPoint PropAnchor { get; init; }
        private readonly SpriteSpec _spec;
        private readonly byte[] _opaqueMask;

        internal SpritePack(SpriteSpec spec, byte[] opaqueMask)
        {
            _spec = spec;
            _opaqueMask = opaqueMask;
        }

        public SKImage GetFrame(PixelExpression expr, PixelGazeBucket gaze)
        {
            if (expr == PixelExpression.Normal && NormalGaze.TryGetValue(gaze, out var ng)) return ng;
            if (expr == PixelExpression.Calm && CalmGaze.TryGetValue(gaze, out var cg)) return cg;
            return Expressions.TryGetValue(expr, out var img) ? img : Expressions[PixelExpression.Normal];
        }

        public SKImage GetOutline(PixelOutlineTone tone) =>
            Outlines.TryGetValue(tone, out var img) ? img : Outlines[PixelOutlineTone.Cyan];

        public bool IsOpaqueAt(int x, int y)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return false;
            return _opaqueMask[y * Width + x] != 0;
        }

        public PixelHitZone HitTestZone(int x, int y)
        {
            if (!IsOpaqueAt(x, y)) return PixelHitZone.None;
            foreach (var r in _spec.HandZones)
                if (r.Contains(x, y)) return PixelHitZone.HighFiveHand;
            foreach (var r in _spec.HeadsetZones)
                if (r.Contains(x, y)) return PixelHitZone.Headset;
            if (_spec.HeadZone.Contains(x, y))
                return PixelHitZone.Head;
            if (_spec.LeftTailZone.Contains(x, y))
                return PixelHitZone.TwintailLeft;
            if (_spec.RightTailZone.Contains(x, y))
                return PixelHitZone.TwintailRight;
            return PixelHitZone.Body;
        }
    }

    private static readonly Dictionary<PixelOutlineTone, SKColor> OutlineColors = new()
    {
        [PixelOutlineTone.Cyan] = new SKColor(0x39, 0xC5, 0xBB, 175),
        [PixelOutlineTone.Pink] = new SKColor(0xFF, 0x5C, 0xAA, 210),
        [PixelOutlineTone.BrightAqua] = new SKColor(0x78, 0xFF, 0xF5, 215),
        [PixelOutlineTone.AlertRed] = new SKColor(0xFF, 0x4F, 0x6D, 235),
        [PixelOutlineTone.TwilightViolet] = new SKColor(0xA8, 0x7A, 0xFF, 185)
    };

    private static readonly Lazy<IReadOnlyDictionary<PixelOutlineTone, SKImage>> HaloImages = new(BakeHalos);
    private static readonly object GpuCacheLock = new();
    private static IntPtr _gpuCacheContextHandle;
    private static readonly Dictionary<SKImage, SKImage> GpuTextureCache = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Promotes a CPU-backed SKImage to a VRAM-resident GPU texture once per GRContext so per-frame
    /// blits perform zero PCIe texture uploads. Falls back cleanly to the CPU image in headless mode.
    /// </summary>
    public static SKImage ResolveForCanvas(SKImage cpuImage, GRContext? grContext)
    {
        if (grContext is null) return cpuImage;
        var handle = grContext.Handle;
        lock (GpuCacheLock)
        {
            if (_gpuCacheContextHandle != handle)
            {
                foreach (var old in GpuTextureCache.Values)
                    old.Dispose();
                GpuTextureCache.Clear();
                _gpuCacheContextHandle = handle;
            }
            if (GpuTextureCache.TryGetValue(cpuImage, out var cached))
                return cached;

            var tex = cpuImage.ToTextureImage(grContext);
            if (tex is null) return cpuImage;
            GpuTextureCache[cpuImage] = tex;
            return tex;
        }
    }

    private static readonly Dictionary<PixelSpriteKind, SpriteSpec> Specs = new()
    {
        [PixelSpriteKind.Welcome] = new SpriteSpec(
            FileName: "pixel-miku-welcome.png",
            LeftEye: new EyeBox(105, 59, 8, 7),
            RightEye: new EyeBox(133, 61, 7, 7),
            Mouth: new MouthBox(118, 80, 7, 5, NativeOpen: true),
            LeftCheek: (104, 69),
            RightCheek: (134, 71),
            SweatPos: (142, 47),
            Skin: new SKColor(0xFF, 0xE6, 0xD1),
            SkinShadow: new SKColor(0xEA, 0xBF, 0xAA),
            Lash: new SKColor(0x36, 0x24, 0x38),
            BlushHalfWidth: 5,
            HeadZone: new IntRect(82, 4, 152, 50),
            HeadsetZones: [new IntRect(70, 46, 88, 78), new IntRect(138, 58, 162, 92)],
            HandZones: [new IntRect(28, 78, 72, 130)],
            LeftTailZone: new IntRect(0, 18, 68, 255),
            RightTailZone: new IntRect(156, 20, 216, 248),
            EyesCenter: new SKPoint(119f, 60f),
            HandCenter: new SKPoint(51f, 108f),
            HeadsetCenter: new SKPoint(79f, 62f),
            HeadTop: new SKPoint(116f, 18f),
            EmoteAnchor: new SKPoint(168f, 34f),
            PropAnchor: new SKPoint(186f, 128f)),

        [PixelSpriteKind.Encore] = new SpriteSpec(
            FileName: "pixel-miku-encore.png",
            LeftEye: new EyeBox(104, 77, 8, 7),
            RightEye: new EyeBox(133, 79, 7, 7),
            Mouth: new MouthBox(117, 97, 7, 5, NativeOpen: true),
            LeftCheek: (104, 87),
            RightCheek: (134, 89),
            SweatPos: (142, 65),
            Skin: new SKColor(0xFF, 0xE6, 0xD1),
            SkinShadow: new SKColor(0xEA, 0xBF, 0xAA),
            Lash: new SKColor(0x36, 0x24, 0x38),
            BlushHalfWidth: 5,
            HeadZone: new IntRect(82, 20, 152, 68),
            HeadsetZones: [new IntRect(70, 62, 88, 96)],
            HandZones: [new IntRect(6, 0, 50, 54), new IntRect(172, 94, 215, 150)],
            LeftTailZone: new IntRect(0, 58, 66, 275),
            RightTailZone: new IntRect(156, 38, 216, 275),
            EyesCenter: new SKPoint(119f, 78f),
            HandCenter: new SKPoint(191f, 122f),
            HeadsetCenter: new SKPoint(79f, 79f),
            HeadTop: new SKPoint(116f, 34f),
            EmoteAnchor: new SKPoint(170f, 52f),
            PropAnchor: new SKPoint(186f, 165f)),

        [PixelSpriteKind.Farewell] = new SpriteSpec(
            FileName: "pixel-miku-farewell.png",
            LeftEye: new EyeBox(79, 41, 5, 4),
            RightEye: new EyeBox(96, 39, 5, 4),
            Mouth: new MouthBox(88, 50, 4, 2, NativeOpen: false),
            LeftCheek: (78, 47),
            RightCheek: (97, 45),
            SweatPos: (103, 31),
            Skin: new SKColor(0xFF, 0xEE, 0xDC),
            SkinShadow: new SKColor(0xEE, 0xCA, 0xB8),
            Lash: new SKColor(0x3A, 0x27, 0x3D),
            BlushHalfWidth: 3,
            HeadZone: new IntRect(64, 2, 112, 35),
            HeadsetZones: [new IntRect(102, 26, 118, 52)],
            HandZones: [new IntRect(34, 46, 62, 84)],
            LeftTailZone: new IntRect(0, 48, 56, 208),
            RightTailZone: new IntRect(112, 8, 181, 218),
            EyesCenter: new SKPoint(88f, 40f),
            HandCenter: new SKPoint(48f, 65f),
            HeadsetCenter: new SKPoint(109f, 40f),
            HeadTop: new SKPoint(88f, 12f),
            EmoteAnchor: new SKPoint(132f, 22f),
            PropAnchor: new SKPoint(144f, 112f))
    };

    private static readonly Lazy<SpritePack?> WelcomePack = new(() => BuildPack(PixelSpriteKind.Welcome));
    private static readonly Lazy<SpritePack?> EncorePack = new(() => BuildPack(PixelSpriteKind.Encore));
    private static readonly Lazy<SpritePack?> FarewellPack = new(() => BuildPack(PixelSpriteKind.Farewell));

    public static SpritePack? Get(PixelSpriteKind kind) => kind switch
    {
        PixelSpriteKind.Encore => EncorePack.Value ?? WelcomePack.Value,
        PixelSpriteKind.Farewell => FarewellPack.Value ?? WelcomePack.Value,
        _ => WelcomePack.Value
    };

    public static SKImage GetHalo(PixelOutlineTone tone) =>
        HaloImages.Value.TryGetValue(tone, out var img) ? img : HaloImages.Value[PixelOutlineTone.Cyan];

    private static IReadOnlyDictionary<PixelOutlineTone, SKImage> BakeHalos()
    {
        var map = new Dictionary<PixelOutlineTone, SKImage>(OutlineColors.Count);
        const int sz = 128;
        foreach (var (tone, col) in OutlineColors)
        {
            using var surface = SKSurface.Create(new SKImageInfo(sz, sz, SKColorType.Rgba8888, SKAlphaType.Premul));
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);
            using var paint = new SKPaint
            {
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(sz * 0.5f, sz * 0.5f), sz * 0.48f,
                    [col.WithAlpha(92), col.WithAlpha(30), SKColors.Transparent],
                    [0f, 0.55f, 1f], SKShaderTileMode.Clamp)
            };
            c.DrawRect(0, 0, sz, sz, paint);
            map[tone] = surface.Snapshot();
        }
        return map;
    }

    private static SpritePack? BuildPack(PixelSpriteKind kind)
    {
        var spec = Specs[kind];
        var asm = typeof(PixelMikuSpriteBank).Assembly;
        using var stream = asm.GetManifestResourceStream($"FuFuCode.Setup.Fancy.Assets.{spec.FileName}");
        if (stream is null) return null;

        using var src = SKBitmap.Decode(stream);
        if (src is null) return null;

        var w = src.Width;
        var h = src.Height;
        var opaqueMask = new byte[w * h];
        var srcPixels = src.Pixels;
        for (var i = 0; i < srcPixels.Length; i++)
            opaqueMask[i] = srcPixels[i].Alpha > 40 ? (byte)1 : (byte)0;

        // 1. Pre-bake all 9 facial expressions.
        var exprs = new Dictionary<PixelExpression, SKImage>(9);
        using var calmBmp = BakeExpression(src, spec, PixelExpression.Calm);
        foreach (var expr in Enum.GetValues<PixelExpression>())
        {
            if (expr == PixelExpression.Calm)
            {
                exprs[expr] = SKImage.FromBitmap(calmBmp);
                continue;
            }
            using var variant = expr == PixelExpression.Normal ? src.Copy() : BakeExpression(src, spec, expr);
            exprs[expr] = SKImage.FromBitmap(variant);
        }

        // 2. Pre-bake 7 real pixel eye-gaze variants for BOTH Normal and Calm expressions!
        var normalGaze = new Dictionary<PixelGazeBucket, SKImage>(7);
        var calmGaze = new Dictionary<PixelGazeBucket, SKImage>(7);
        var maxShiftX = spec.LeftEye.Rx >= 7 ? 2 : 1;
        (PixelGazeBucket Bucket, int Dx, int Dy)[] gazeOffsets =
        [
            (PixelGazeBucket.Center, 0, 0),
            (PixelGazeBucket.Left, -Math.Min(1, maxShiftX), 0),
            (PixelGazeBucket.Right, maxShiftX, 0),
            (PixelGazeBucket.UpRight, maxShiftX, -1),
            (PixelGazeBucket.DownRight, maxShiftX, 1),
            (PixelGazeBucket.UpLeft, -1, -1),
            (PixelGazeBucket.DownLeft, -1, 1)
        ];
        foreach (var (bucket, dx, dy) in gazeOffsets)
        {
            if (bucket == PixelGazeBucket.Center)
            {
                normalGaze[bucket] = exprs[PixelExpression.Normal];
                calmGaze[bucket] = exprs[PixelExpression.Calm];
            }
            else
            {
                using var ng = ShiftEyes(src, spec.LeftEye, spec.RightEye, dx, dy);
                normalGaze[bucket] = SKImage.FromBitmap(ng);
                using var cg = ShiftEyes(calmBmp, spec.LeftEye, spec.RightEye, dx, dy);
                calmGaze[bucket] = SKImage.FromBitmap(cg);
            }
        }

        // 3. Pre-bake 5 pre-tinted 1px pixel silhouette outlines (zero per-frame SKColorFilter!).
        var outlines = BakeTintedOutlines(srcPixels, w, h);

        return new SpritePack(spec, opaqueMask)
        {
            Expressions = exprs,
            NormalGaze = normalGaze,
            CalmGaze = calmGaze,
            Outlines = outlines,
            Width = w,
            Height = h,
            EyesCenter = spec.EyesCenter,
            HandCenter = spec.HandCenter,
            HeadsetCenter = spec.HeadsetCenter,
            HeadTop = spec.HeadTop,
            EmoteAnchor = spec.EmoteAnchor,
            PropAnchor = spec.PropAnchor
        };
    }

    private static IReadOnlyDictionary<PixelOutlineTone, SKImage> BakeTintedOutlines(SKColor[] srcPixels, int w, int h)
    {
        var borderIndices = new List<int>(w * 4);
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                if (srcPixels[row + x].Alpha > 60) continue;
                var touchesOpaque =
                    (x > 0 && srcPixels[row + x - 1].Alpha > 90) ||
                    (x + 1 < w && srcPixels[row + x + 1].Alpha > 90) ||
                    (y > 0 && srcPixels[row - w + x].Alpha > 90) ||
                    (y + 1 < h && srcPixels[row + w + x].Alpha > 90);
                if (touchesOpaque)
                    borderIndices.Add(row + x);
            }
        }

        var map = new Dictionary<PixelOutlineTone, SKImage>(OutlineColors.Count);
        foreach (var (tone, col) in OutlineColors)
        {
            using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
            bmp.Erase(SKColors.Transparent);
            var px = new SKColor[w * h];
            foreach (var idx in borderIndices)
                px[idx] = col;
            bmp.Pixels = px;
            map[tone] = SKImage.FromBitmap(bmp);
        }
        return map;
    }

    private static bool IsIrisOrPupil(SKColor c)
    {
        if (c.Alpha < 180) return false;
        if (c.Red > 210 && c.Green > 165 && c.Red - c.Blue > 28) return false;
        if (c.Red > 225 && c.Green > 225 && c.Blue > 220) return false;
        return (c.Blue + c.Green) > c.Red * 1.45f || (c.Red < 120 && c.Green < 140 && c.Blue < 150);
    }

    private static SKBitmap ShiftEyes(SKBitmap src, EyeBox left, EyeBox right, int dx, int dy)
    {
        var w = src.Width;
        var h = src.Height;
        var srcPx = src.Pixels;
        var dstPx = (SKColor[])srcPx.Clone();
        if (dx != 0 || dy != 0)
        {
            var sclera = new SKColor(0xEE, 0xF4, 0xFA);
            var scleraShade = new SKColor(0xCE, 0xDB, 0xE8);

            foreach (var eye in new[] { left, right })
            {
                var x0 = Math.Max(1, eye.Cx - eye.Rx + 1);
                var x1 = Math.Min(w - 2, eye.Cx + eye.Rx - 1);
                var y0 = Math.Max(1, eye.Cy - eye.Ry + (eye.Ry >= 6 ? 3 : 2));
                var y1 = Math.Min(h - 2, eye.Cy + eye.Ry - 1);
                if (x1 <= x0 || y1 <= y0) continue;

                var irisMask = new bool[x1 - x0 + 1, y1 - y0 + 1];

                for (var y = y0; y <= y1; y++)
                {
                    var row = y * w;
                    for (var x = x0; x <= x1; x++)
                    {
                        var nx = (x - eye.Cx) / (float)Math.Max(1f, eye.Rx - 0.5f);
                        var ny = (y - (eye.Cy + 1)) / (float)Math.Max(1f, eye.Ry - 1.1f);
                        if (nx * nx + ny * ny > 1.0f) continue;

                        var c = srcPx[row + x];
                        var isIris = IsIrisOrPupil(c);
                        if (!isIris && c.Red > 210 && c.Green > 210 && c.Blue > 210)
                        {
                            var nearIris = 0;
                            if (IsIrisOrPupil(srcPx[row + x - 1])) nearIris++;
                            if (IsIrisOrPupil(srcPx[row + x + 1])) nearIris++;
                            if (IsIrisOrPupil(srcPx[row - w + x])) nearIris++;
                            if (IsIrisOrPupil(srcPx[row + w + x])) nearIris++;
                            if (nearIris >= 2) isIris = true;
                        }

                        if (isIris)
                        {
                            irisMask[x - x0, y - y0] = true;
                            dstPx[row + x] = y <= y0 + 2 ? scleraShade : sclera;
                        }
                    }
                }

                for (var y = y0; y <= y1; y++)
                {
                    var row = y * w;
                    for (var x = x0; x <= x1; x++)
                    {
                        if (!irisMask[x - x0, y - y0]) continue;
                        var tx = x + dx;
                        var ty = y + dy;
                        if (tx < x0 || tx > x1 || ty < y0 || ty > y1) continue;
                        var nx = (tx - eye.Cx) / (float)Math.Max(1f, eye.Rx - 0.3f);
                        var ny = (ty - (eye.Cy + 1)) / (float)Math.Max(1f, eye.Ry - 0.9f);
                        if (nx * nx + ny * ny > 1.05f) continue;
                        var orig = srcPx[ty * w + tx];
                        if (orig.Red < 75 && orig.Green < 60 && orig.Blue < 75 && ty <= y0 + 1) continue;
                        dstPx[ty * w + tx] = srcPx[row + x];
                    }
                }
            }
        }

        var dst = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        dst.Pixels = dstPx;
        return dst;
    }

    private static SKBitmap BakeExpression(SKBitmap src, SpriteSpec spec, PixelExpression expr)
    {
        var b = src.Copy();
        switch (expr)
        {
            case PixelExpression.Calm:
                if (spec.Mouth.NativeOpen)
                    DrawMouth(b, src, spec.Mouth, MouthMode.Closed);
                break;

            case PixelExpression.Blink:
                DrawClosedBlinkEye(b, spec.LeftEye, spec);
                DrawClosedBlinkEye(b, spec.RightEye, spec);
                if (spec.Mouth.NativeOpen)
                    DrawMouth(b, src, spec.Mouth, MouthMode.Closed);
                break;

            case PixelExpression.BlinkOpen:
                DrawClosedBlinkEye(b, spec.LeftEye, spec);
                DrawClosedBlinkEye(b, spec.RightEye, spec);
                if (!spec.Mouth.NativeOpen)
                    DrawMouth(b, src, spec.Mouth, MouthMode.HalfOpen);
                break;

            case PixelExpression.TalkMid:
                DrawMouth(b, src, spec.Mouth, MouthMode.HalfOpen);
                break;

            case PixelExpression.Wink:
                DrawHappyArcEye(b, spec.LeftEye, spec);
                DrawBlush(b, spec.LeftCheek, spec.BlushHalfWidth);
                DrawBlush(b, spec.RightCheek, spec.BlushHalfWidth);
                // Keep a natural cheerful smile on Wink (half-open on Welcome/Encore, dainty smile on Farewell).
                DrawMouth(b, src, spec.Mouth, MouthMode.HalfOpen);
                break;

            case PixelExpression.HappyBlush:
                DrawHappyArcEye(b, spec.LeftEye, spec);
                DrawHappyArcEye(b, spec.RightEye, spec);
                DrawBlush(b, spec.LeftCheek, spec.BlushHalfWidth + 1);
                DrawBlush(b, spec.RightCheek, spec.BlushHalfWidth + 1);
                if (!spec.Mouth.NativeOpen)
                    DrawMouth(b, src, spec.Mouth, MouthMode.SmileOpen);
                break;

            case PixelExpression.Starry:
                DrawStarCatchlight(b, spec.LeftEye);
                DrawStarCatchlight(b, spec.RightEye);
                DrawBlush(b, spec.LeftCheek, spec.BlushHalfWidth);
                DrawBlush(b, spec.RightCheek, spec.BlushHalfWidth);
                if (!spec.Mouth.NativeOpen)
                    DrawMouth(b, src, spec.Mouth, MouthMode.SmileOpen);
                break;

            case PixelExpression.Flustered:
                DrawFlusteredEye(b, spec.LeftEye, isLeft: true, spec);
                DrawFlusteredEye(b, spec.RightEye, isLeft: false, spec);
                DrawBlush(b, spec.LeftCheek, spec.BlushHalfWidth + 1);
                DrawBlush(b, spec.RightCheek, spec.BlushHalfWidth + 1);
                DrawMouth(b, src, spec.Mouth, MouthMode.WavyCat);
                DrawSweatdrop(b, spec.SweatPos);
                break;
        }
        return b;
    }

    private enum MouthMode { Closed, HalfOpen, SmileOpen, WavyCat }

    private static bool IsCleanSkinPixel(SKColor c) =>
        c.Alpha > 200 && c.Red > 210 && c.Green > 165 && c.Blue > 130 && (c.Red - c.Blue) >= 12;

    private static SKColor LerpColor(SKColor a, SKColor b, float t) => new(
        (byte)Math.Clamp(a.Red + (b.Red - a.Red) * t, 0, 255),
        (byte)Math.Clamp(a.Green + (b.Green - a.Green) * t, 0, 255),
        (byte)Math.Clamp(a.Blue + (b.Blue - a.Blue) * t, 0, 255),
        255);

    private static SKColor AverageSkinRow(SKBitmap src, int cx, int y, int halfSpan, SKColor fallback)
    {
        int r = 0, g = 0, b = 0, n = 0;
        if ((uint)y < (uint)src.Height)
        {
            for (var x = Math.Max(0, cx - halfSpan); x <= Math.Min(src.Width - 1, cx + halfSpan); x++)
            {
                var c = src.GetPixel(x, y);
                if (!IsCleanSkinPixel(c)) continue;
                r += c.Red; g += c.Green; b += c.Blue; n++;
            }
        }
        return n > 0 ? new SKColor((byte)(r / n), (byte)(g / n), (byte)(b / n), 255) : fallback;
    }

    private static bool IsHairCyan(SKColor c) =>
        c.Alpha > 200 && c.Green > c.Red + 18 && c.Blue > c.Red + 15 && c.Green > 125;

    private static void ClearEyeToSkin(SKBitmap bmp, EyeBox eye, SKColor skin, SKColor shadow)
    {
        var topExtend = eye.Ry >= 6 ? 1 : 0;
        for (var y = eye.Cy - eye.Ry - topExtend; y <= eye.Cy + eye.Ry; y++)
        {
            for (var x = eye.Cx - eye.Rx; x <= eye.Cx + eye.Rx; x++)
            {
                if ((uint)x >= (uint)bmp.Width || (uint)y >= (uint)bmp.Height) continue;
                var nx = (x - eye.Cx) / (float)(eye.Rx + 0.55f);
                var ny = (y - eye.Cy) / (float)(eye.Ry + 0.55f + topExtend * 0.45f);
                if (nx * nx + ny * ny > 1.0f) continue;
                var cur = bmp.GetPixel(x, y);
                if (cur.Alpha < 128) continue;
                if (ny < -0.28f && IsHairCyan(cur)) continue;
                bmp.SetPixel(x, y, ny < -0.38f ? shadow : skin);
            }
        }
    }

    private static void SetPx(SKBitmap bmp, int x, int y, SKColor c)
    {
        if ((uint)x < (uint)bmp.Width && (uint)y < (uint)bmp.Height && bmp.GetPixel(x, y).Alpha > 120)
            bmp.SetPixel(x, y, c);
    }

    private static void BlendPx(SKBitmap bmp, int x, int y, SKColor c, float a)
    {
        if ((uint)x >= (uint)bmp.Width || (uint)y >= (uint)bmp.Height) return;
        var dst = bmp.GetPixel(x, y);
        if (dst.Alpha < 120) return;
        var r = (byte)Math.Clamp(dst.Red + (c.Red - dst.Red) * a, 0, 255);
        var g = (byte)Math.Clamp(dst.Green + (c.Green - dst.Green) * a, 0, 255);
        var b = (byte)Math.Clamp(dst.Blue + (c.Blue - dst.Blue) * a, 0, 255);
        bmp.SetPixel(x, y, new SKColor(r, g, b, dst.Alpha));
    }

    private static void DrawClosedBlinkEye(SKBitmap bmp, EyeBox eye, SpriteSpec f)
    {
        ClearEyeToSkin(bmp, eye, f.Skin, f.SkinShadow);
        var yMid = eye.Cy + 1;
        var halfW = Math.Max(3, eye.Rx - 1);
        for (var dx = -halfW; dx <= halfW; dx++)
        {
            var t = dx / (float)halfW;
            var dy = (int)MathF.Round(t * t * 1.5f);
            SetPx(bmp, eye.Cx + dx, yMid + dy, f.Lash);
            if (Math.Abs(dx) < halfW)
                SetPx(bmp, eye.Cx + dx, yMid + dy + 1, new SKColor(0x6E, 0x4A, 0x5E));
        }
    }

    private static void DrawHappyArcEye(SKBitmap bmp, EyeBox eye, SpriteSpec f)
    {
        ClearEyeToSkin(bmp, eye, f.Skin, f.SkinShadow);
        var yBase = eye.Cy + 2;
        var halfW = Math.Max(3, eye.Rx - 1);
        var archH = Math.Max(2, eye.Ry / 2);
        for (var dx = -halfW; dx <= halfW; dx++)
        {
            var t = dx / (float)halfW;
            var dy = -(int)MathF.Round((1f - t * t) * archH);
            SetPx(bmp, eye.Cx + dx, yBase + dy, f.Lash);
            SetPx(bmp, eye.Cx + dx, yBase + dy - 1, f.Lash);
            if (Math.Abs(dx) < halfW - 1)
                BlendPx(bmp, eye.Cx + dx, yBase + dy + 1, f.SkinShadow, 0.45f);
        }
    }

    private static void DrawFlusteredEye(SKBitmap bmp, EyeBox eye, bool isLeft, SpriteSpec f)
    {
        ClearEyeToSkin(bmp, eye, f.Skin, f.SkinShadow);
        var halfW = Math.Max(3, eye.Rx - 2);
        var halfH = Math.Max(2, eye.Ry / 2);
        for (var step = 0; step <= halfW; step++)
        {
            var frac = step / (float)halfW;
            var dy = (int)MathF.Round(frac * halfH);
            var px = isLeft ? (eye.Cx + halfW / 2 - step) : (eye.Cx - halfW / 2 + step);
            SetPx(bmp, px, eye.Cy - dy, f.Lash);
            SetPx(bmp, px, eye.Cy - dy + 1, f.Lash);
            SetPx(bmp, px, eye.Cy + dy, f.Lash);
            SetPx(bmp, px, eye.Cy + dy - 1, f.Lash);
        }
    }

    private static void DrawStarCatchlight(SKBitmap bmp, EyeBox eye)
    {
        var star = new SKColor(0xFF, 0xFF, 0xEA);
        var glow = new SKColor(0x7A, 0xFF, 0xF8);
        var sx = eye.Cx;
        var sy = eye.Cy;
        SetPx(bmp, sx, sy, star);
        SetPx(bmp, sx - 1, sy, star);
        SetPx(bmp, sx + 1, sy, star);
        SetPx(bmp, sx, sy - 1, star);
        SetPx(bmp, sx, sy + 1, star);
        BlendPx(bmp, sx - 2, sy, glow, 0.85f);
        BlendPx(bmp, sx + 2, sy, glow, 0.85f);
        BlendPx(bmp, sx, sy - 2, glow, 0.85f);
        BlendPx(bmp, sx, sy + 2, glow, 0.85f);
    }

    private static void DrawBlush(SKBitmap bmp, (int X, int Y) c, int w)
    {
        var pink = new SKColor(0xFF, 0x5D, 0x98);
        var soft = new SKColor(0xFF, 0x8F, 0xB8);
        for (var dx = -w; dx <= w; dx++)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                var dist = MathF.Abs(dx) / (w + 0.5f) + MathF.Abs(dy) * 0.45f;
                if (dist < 1.0f) BlendPx(bmp, c.X + dx, c.Y + dy, soft, (1f - dist) * 0.62f);
            }
        }
        for (var i = -w + 1; i <= w - 1; i += 3)
        {
            BlendPx(bmp, c.X + i, c.Y - 1, pink, 0.82f);
            BlendPx(bmp, c.X + i - 1, c.Y, pink, 0.85f);
        }
    }

    private static void DrawMouth(SKBitmap bmp, SKBitmap src, MouthBox m, MouthMode mode)
    {
        if (mode == MouthMode.Closed && !m.NativeOpen) return;
        if (mode == MouthMode.SmileOpen && m.NativeOpen) return;

        // 1. Seamless skin inpainting: blend horizontal neighbor skin with smooth top-to-bottom skin gradient
        //    (eliminates both flat color patches and vertical cheek streaks while keeping boom mic intact).
        var x0 = m.Cx - m.Rx - 1;
        var x1 = m.Cx + m.Rx + 1;
        var y0 = m.Cy - m.Ry - 1;
        var y1 = m.Cy + m.Ry + 1;
        var fallback = new SKColor(0xFF, 0xE6, 0xD1);
        var topAvg = AverageSkinRow(src, m.Cx, y0 - 1, m.Rx, fallback);
        var botAvg = AverageSkinRow(src, m.Cx, y1 + 1, Math.Max(2, m.Rx - 2), topAvg);

        for (var y = y0; y <= y1; y++)
        {
            if ((uint)y >= (uint)bmp.Height) continue;
            var ty = Math.Clamp((y - y0) / (float)Math.Max(1, y1 - y0), 0f, 1f);
            var rowGrad = LerpColor(topAvg, botAvg, ty);

            var leftEdge = rowGrad;
            for (var sx = x0 - 1; sx >= Math.Max(0, x0 - 4); sx--)
            {
                var c = src.GetPixel(sx, y);
                if (IsCleanSkinPixel(c)) { leftEdge = c; break; }
            }
            var rightEdge = rowGrad;
            for (var sx = x1 + 1; sx <= Math.Min(src.Width - 1, x1 + 4); sx++)
            {
                var c = src.GetPixel(sx, y);
                if (IsCleanSkinPixel(c)) { rightEdge = c; break; }
            }

            for (var x = x0; x <= x1; x++)
            {
                if ((uint)x >= (uint)bmp.Width) continue;
                var nx = (x - m.Cx) / (float)(m.Rx + 1.15f);
                var ny = (y - m.Cy) / (float)(m.Ry + 1.15f);
                if (nx * nx + ny * ny > 1.0f) continue;

                var cur = src.GetPixel(x, y);
                if (cur.Alpha < 120) continue;
                // Preserve dark bluish-gray headset boom mic on the left corner of mouth box.
                if (cur.Red < 95 && cur.Green < 105 && cur.Blue < 125 && cur.Blue >= cur.Red - 5 && x < m.Cx - m.Rx + 2)
                    continue;

                var tx = Math.Clamp((x - x0) / (float)Math.Max(1, x1 - x0), 0f, 1f);
                var horiz = LerpColor(leftEdge, rightEdge, tx);
                bmp.SetPixel(x, y, LerpColor(rowGrad, horiz, 0.45f));
            }
        }

        // 2. Paint natural anime pixel mouth matching the exact palette & curve of the native sprites.
        var lipDark = new SKColor(0x9A, 0x52, 0x58);
        var lipSoft = new SKColor(0xC8, 0x84, 0x84);
        var innerTop = new SKColor(0xC8, 0x67, 0x6C);
        var innerMid = new SKColor(0xE8, 0x8B, 0x89);
        var innerLight = new SKColor(0xF6, 0xA8, 0x9E);
        var big = m.Rx >= 6;

        switch (mode)
        {
            case MouthMode.Closed:
            {
                var hw = big ? 4 : 3;
                var my = m.Cy - 1;
                for (var dx = -hw; dx <= hw; dx++)
                {
                    var t = MathF.Abs(dx) / (float)hw;
                    var dy = t > 0.72f ? 0 : 1;
                    BlendPx(bmp, m.Cx + dx, my + dy, t > 0.85f ? lipSoft : lipDark, t > 0.85f ? 0.72f : 0.92f);
                }
                BlendPx(bmp, m.Cx - 1, my + 2, lipSoft, 0.28f);
                BlendPx(bmp, m.Cx, my + 2, lipSoft, 0.34f);
                BlendPx(bmp, m.Cx + 1, my + 2, lipSoft, 0.28f);
                break;
            }
            case MouthMode.HalfOpen:
            {
                // Wide, gentle half-open anime smile (never a tiny red dot!).
                var hw = big ? 5 : 2;
                var topY = big ? m.Cy - 2 : m.Cy - 1;
                var maxDepth = big ? 3 : 2;
                for (var dx = -hw; dx <= hw; dx++)
                {
                    var t = MathF.Abs(dx) / (float)Math.Max(1, hw);
                    BlendPx(bmp, m.Cx + dx, topY, t > 0.82f ? lipSoft : lipDark, t > 0.82f ? 0.78f : 0.94f);
                    var depth = t < 0.55f ? maxDepth : (t < 0.85f ? Math.Max(1, maxDepth - 1) : 0);
                    for (var row = 1; row <= depth; row++)
                    {
                        var col = row == 1 ? innerTop : (row == depth ? innerLight : innerMid);
                        BlendPx(bmp, m.Cx + dx, topY + row, col, row == depth ? 0.88f : 0.96f);
                    }
                    if (depth > 0 && t < 0.65f)
                        BlendPx(bmp, m.Cx + dx, topY + depth + 1, lipSoft, 0.36f);
                }
                break;
            }
            case MouthMode.SmileOpen:
            {
                // Dainty open happy smile for Farewell when cheering/happy.
                var hw = 3;
                var topY = m.Cy - 1;
                for (var dx = -hw; dx <= hw; dx++)
                {
                    var t = MathF.Abs(dx) / (float)hw;
                    BlendPx(bmp, m.Cx + dx, topY, t > 0.8f ? lipSoft : lipDark, 0.92f);
                    var depth = t < 0.5f ? 3 : (t < 0.82f ? 2 : 0);
                    for (var row = 1; row <= depth; row++)
                        BlendPx(bmp, m.Cx + dx, topY + row, row == 1 ? innerTop : (row == depth ? innerLight : innerMid), 0.95f);
                }
                break;
            }
            case MouthMode.WavyCat:
            {
                var my = m.Cy;
                ReadOnlySpan<(int Dx, int Dy)> pts = big
                    ? [(-4, 0), (-3, 1), (-2, 1), (-1, 0), (0, 0), (1, 1), (2, 1), (3, 0)]
                    : [(-2, 0), (-1, 1), (0, 0), (1, 1), (2, 0)];
                foreach (var (dx, dy) in pts)
                    BlendPx(bmp, m.Cx + dx, my + dy, lipDark, 0.92f);
                break;
            }
        }
    }

    private static void DrawSweatdrop(SKBitmap bmp, (int X, int Y) p)
    {
        var outline = new SKColor(0x1E, 0x4B, 0x7A);
        var fill = new SKColor(0x6D, 0xE8, 0xFF);
        var hi = new SKColor(0xFF, 0xFF, 0xFF);
        string[] rows =
        [
            "..#..",
            ".#.#.",
            ".#f#.",
            "#fhf#",
            "#fff#",
            ".###."
        ];
        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                var ch = rows[r][c];
                if (ch == '.') continue;
                var col = ch == '#' ? outline : ch == 'h' ? hi : fill;
                var px = p.X + c - 2;
                var py = p.Y + r;
                if ((uint)px < (uint)bmp.Width && (uint)py < (uint)bmp.Height)
                    bmp.SetPixel(px, py, col);
            }
        }
    }
}
