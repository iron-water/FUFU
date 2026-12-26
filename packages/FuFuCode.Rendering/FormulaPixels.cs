using SkiaSharp;

namespace FuFuCode.Rendering;

/// <summary>Adaptive supersampling and alpha-aware linear-light filtering for math and vector drawings.</summary>
public static class FormulaPixels
{
    public static int GetSsaaFactor(int targetWidth, int targetHeight)
    {
        var area = (long)targetWidth * targetHeight;
        return area <= 360_000 ? 4 : area <= 800_000 ? 3 : 2;
    }

    public static void ApplyAlphaCoverageLift(byte[] rgba, float brightness)
    {
        var gain = Math.Clamp(brightness, 0.5f, 2.0f);
        var k = Math.Clamp(2.20f * gain, 0.70f, 4.50f);
        var rgbBoost = gain >= 1.0f ? 1.0f + (gain - 1.0f) * 0.25f : 0.75f + 0.25f * gain;
        var adjustRgb = MathF.Abs(rgbBoost - 1.0f) > 0.001f;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var a = rgba[i + 3];
            if (a == 0) continue;
            if (a < 255)
            {
                var norm = a / 255f;
                // Smooth monotonic rational coverage curve preserves 1..255 gradation with zero highlight clipping.
                var lifted = (k * norm) / (1f + (k - 1f) * norm);
                rgba[i + 3] = (byte)Math.Clamp((int)MathF.Round(lifted * 255f), 0, 255);
            }
            if (adjustRgb)
            {
                rgba[i] = (byte)Math.Clamp((int)MathF.Round(rgba[i] * rgbBoost), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 1] * rgbBoost), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[i + 2] * rgbBoost), 0, 255);
            }
        }
    }

    public static RenderedBitmap? Downsample(SKBitmap ssaaBitmap, int targetWidth, int targetHeight,
        float brightness = 1.15f, bool applyAlphaLift = true)
    {
        if (targetWidth is < 1 or > FormulaRenderer.MaxWidthPx || targetHeight is < 1 or > FormulaRenderer.MaxHeightPx)
            return null;

        SKBitmap? downsampled = null;
        try
        {
            byte[]? rgba = null;
            if (ssaaBitmap.Width != targetWidth || ssaaBitmap.Height != targetHeight)
            {
                var factor = ssaaBitmap.Width / targetWidth;
                if (factor >= 2 &&
                    ssaaBitmap.Width == targetWidth * factor &&
                    ssaaBitmap.Height == targetHeight * factor)
                {
                    rgba = DownsampleSsaaCrisp(ssaaBitmap, targetWidth, targetHeight, factor);
                }
                if (rgba is null)
                {
                    downsampled = ssaaBitmap.Resize(
                        new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul),
                        new SKSamplingOptions(SKCubicResampler.Mitchell));
                    if (downsampled is null) return null;
                    rgba = RenderedBitmap.ReadRgba(downsampled);
                }
            }
            else
            {
                rgba = RenderedBitmap.ReadRgba(ssaaBitmap);
            }

            if (rgba is null) return null;

            if (applyAlphaLift) ApplyAlphaCoverageLift(rgba, brightness);
            return new RenderedBitmap(rgba, targetWidth, targetHeight);
        }
        finally
        {
            downsampled?.Dispose();
        }
    }

    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();
    private static readonly byte[] LinearToSrgbLut = BuildLinearToSrgbLut();

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var c = i / 255f;
            lut[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static byte[] BuildLinearToSrgbLut()
    {
        var lut = new byte[4097];
        for (var i = 0; i <= 4096; i++)
        {
            var lin = i / 4096f;
            var srgb = lin <= 0.0031308f ? lin * 12.92f : 1.055f * MathF.Pow(lin, 1f / 2.4f) - 0.055f;
            lut[i] = (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
        }
        return lut;
    }

    private static float SrgbToLinear(int channel) => SrgbToLinearLut[Math.Clamp(channel, 0, 255)];

    private static byte LinearToSrgb(float linear) =>
        LinearToSrgbLut[Math.Clamp((int)(linear * 4096f + 0.5f), 0, 4096)];

    private static unsafe byte[]? DownsampleSsaaCrisp(SKBitmap ssaa, int targetWidth, int targetHeight, int factor)
    {
        if (ssaa.ColorType != SKColorType.Rgba8888 || ssaa.AlphaType != SKAlphaType.Premul)
            return null;
        var basePtr = (byte*)ssaa.GetPixels();
        if (basePtr is null) return null;
        var stride = ssaa.RowBytes;
        if (stride < ssaa.Width * 4) return null;

        var pixelCount = checked(targetWidth * targetHeight);
        var alphaBuf = new float[pixelCount];
        var rgba = new byte[checked(pixelCount * 4)];
        var invArea = 1f / (factor * factor);

        for (var y = 0; y < targetHeight; y++)
        {
            var srcY0 = y * factor;
            var dstRow = y * targetWidth;
            for (var x = 0; x < targetWidth; x++)
            {
                var srcX0 = x * factor;
                int sumA = 0;
                float linR = 0f, linG = 0f, linB = 0f;
                for (var sy = 0; sy < factor; sy++)
                {
                    var rowPtr = basePtr + (srcY0 + sy) * stride + srcX0 * 4;
                    for (var sx = 0; sx < factor; sx++)
                    {
                        var p = rowPtr + sx * 4;
                        var sa = p[3];
                        if (sa == 0) continue;
                        sumA += sa;
                        int sr, sg, sb;
                        if (sa == 255)
                        {
                            sr = p[0]; sg = p[1]; sb = p[2];
                        }
                        else
                        {
                            var half = sa >> 1;
                            sr = Math.Min(255, (p[0] * 255 + half) / sa);
                            sg = Math.Min(255, (p[1] * 255 + half) / sa);
                            sb = Math.Min(255, (p[2] * 255 + half) / sa);
                        }
                        linR += SrgbToLinear(sr) * sa;
                        linG += SrgbToLinear(sg) * sa;
                        linB += SrgbToLinear(sb) * sa;
                    }
                }

                var idx = dstRow + x;
                if (sumA > 0)
                {
                    alphaBuf[idx] = sumA * invArea;
                    var invSumA = 1f / sumA;
                    var dst = idx * 4;
                    rgba[dst] = LinearToSrgb(linR * invSumA);
                    rgba[dst + 1] = LinearToSrgb(linG * invSumA);
                    rgba[dst + 2] = LinearToSrgb(linB * invSumA);
                }
            }
        }

        // Clamped halo-free 3x3 Laplacian micro-contrast pass tightens thin horizontal/diagonal strokes.
        const float sharpen = 0.18f;
        for (var y = 0; y < targetHeight; y++)
        {
            var rowBase = y * targetWidth;
            for (var x = 0; x < targetWidth; x++)
            {
                var idx = rowBase + x;
                var a = alphaBuf[idx];
                float aOut;
                if (x > 0 && x < targetWidth - 1 && y > 0 && y < targetHeight - 1 && a > 0f && a < 254.5f)
                {
                    var up = alphaBuf[idx - targetWidth];
                    var down = alphaBuf[idx + targetWidth];
                    var left = alphaBuf[idx - 1];
                    var right = alphaBuf[idx + 1];
                    var nAvg = 0.25f * (up + down + left + right);
                    var minB = MathF.Min(a, MathF.Min(MathF.Min(up, down), MathF.Min(left, right)));
                    var maxB = MathF.Max(a, MathF.Max(MathF.Max(up, down), MathF.Max(left, right)));
                    aOut = Math.Clamp(a + (a - nAvg) * sharpen, minB, maxB);
                }
                else
                {
                    aOut = a;
                }
                rgba[idx * 4 + 3] = (byte)Math.Clamp((int)MathF.Round(aOut), 0, 255);
            }
        }
        return rgba;
    }
}
