using SkiaSharp;

namespace FuFuCode.Rendering;

/// <summary>Owned, tightly packed RGBA8888 pixels with straight alpha, in top-to-bottom row order.</summary>
public sealed class RenderedBitmap
{
    internal RenderedBitmap(byte[] rgba, int width, int height)
    {
        Rgba = rgba;
        Width = width;
        Height = height;
    }

    public byte[] Rgba { get; }
    public int Width { get; }
    public int Height { get; }

    internal static unsafe byte[]? ReadRgba(SKBitmap bitmap)
    {
        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var rgba = new byte[checked(info.Width * info.Height * 4)];
        using var pixels = bitmap.PeekPixels();
        fixed (byte* ptr = rgba)
            return pixels is not null && pixels.ReadPixels(info, (nint)ptr, info.Width * 4, 0, 0) ? rgba : null;
    }

    public byte[]? TryEncodePng(out string error)
    {
        try
        {
            var info = new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var image = SKImage.FromPixelCopy(info, Rgba);
            using var data = image?.Encode(SKEncodedImageFormat.Png, 100);
            if (data is not null && data.Size > 0)
            {
                error = "";
                return data.ToArray();
            }
            error = "PNG 编码失败";
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            error = $"PNG 编码失败（{ex.Message}）";
        }
        return null;
    }
}
