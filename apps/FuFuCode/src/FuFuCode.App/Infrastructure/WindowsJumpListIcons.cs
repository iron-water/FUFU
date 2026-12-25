using System;
using System.IO;
using SkiaSharp;

namespace FuFuCode.App.Infrastructure;

internal enum JumpListTaskIconKind
{
    ContinueSession,
    NewChat,
    OpenFui,
    NewWindow,
}

internal sealed record JumpListIconSet(
    string ContinueSessionPath,
    string NewChatPath,
    string OpenFuiPath,
    string NewWindowPath);

/// <summary>
/// 为 Windows 任务栏跳转列表（Jump List）生成多分辨率 PNG-in-ICO 图标（16/24/32/48px），
/// 随系统任务栏深浅色自动分文件缓存，避免资源管理器图标缓存串色且零第三方图标库依赖。
/// </summary>
internal static class WindowsJumpListIcons
{
    private const string CacheVersion = "v1";
    private static readonly int[] IconSizes = [16, 24, 32, 48];

    private static readonly SKColor DarkTaskbarStroke = new(0xEC, 0xEC, 0xEC, 0xFF);
    private static readonly SKColor LightTaskbarStroke = new(0x1F, 0x1F, 0x1F, 0xFF);

    internal static JumpListIconSet EnsureIcons(string dataRoot, bool useLightTaskbar)
    {
        var cacheDir = Path.Combine(dataRoot, "cache", "jumplist-icons", CacheVersion);
        Directory.CreateDirectory(cacheDir);
        var suffix = useLightTaskbar ? "light" : "dark";
        var stroke = useLightTaskbar ? LightTaskbarStroke : DarkTaskbarStroke;

        return new JumpListIconSet(
            EnsureSingleIcon(cacheDir, $"continue-{suffix}.ico", JumpListTaskIconKind.ContinueSession, stroke),
            EnsureSingleIcon(cacheDir, $"new-chat-{suffix}.ico", JumpListTaskIconKind.NewChat, stroke),
            EnsureSingleIcon(cacheDir, $"open-fui-{suffix}.ico", JumpListTaskIconKind.OpenFui, stroke),
            EnsureSingleIcon(cacheDir, $"new-window-{suffix}.ico", JumpListTaskIconKind.NewWindow, stroke));
    }

    private static string EnsureSingleIcon(string cacheDir, string fileName, JumpListTaskIconKind kind, SKColor strokeColor)
    {
        var path = Path.Combine(cacheDir, fileName);
        if (File.Exists(path) && new FileInfo(path).Length > 64)
            return path;

        var bytes = BuildMultiSizeIco(kind, strokeColor);
        var tempPath = Path.Combine(cacheDir, $"{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (IOException) when (File.Exists(path))
        {
            // 多窗口并发首次写入：已有完整文件时安全复用。
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (IOException) { }
        }
        return path;
    }

    internal static byte[] BuildMultiSizeIco(JumpListTaskIconKind kind, SKColor strokeColor)
    {
        var pngBlobs = new byte[IconSizes.Length][];
        for (var i = 0; i < IconSizes.Length; i++)
            pngBlobs[i] = RenderPng(kind, IconSizes[i], strokeColor);

        using var ms = new MemoryStream(capacity: 8_192);
        using var writer = new BinaryWriter(ms);

        // ICONDIR (6 bytes): Reserved=0, Type=1 (ICO), Count=N
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)IconSizes.Length);

        var offset = 6 + 16 * IconSizes.Length;
        for (var i = 0; i < IconSizes.Length; i++)
        {
            var size = IconSizes[i];
            var png = pngBlobs[i];
            writer.Write((byte)(size >= 256 ? 0 : size)); // bWidth
            writer.Write((byte)(size >= 256 ? 0 : size)); // bHeight
            writer.Write((byte)0);                        // bColorCount
            writer.Write((byte)0);                        // bReserved
            writer.Write((ushort)1);                      // wPlanes
            writer.Write((ushort)32);                     // wBitCount
            writer.Write((uint)png.Length);               // dwBytesInRes
            writer.Write((uint)offset);                   // dwImageOffset
            offset += png.Length;
        }

        for (var i = 0; i < pngBlobs.Length; i++)
            writer.Write(pngBlobs[i]);

        writer.Flush();
        return ms.ToArray();
    }

    private static byte[] RenderPng(JumpListTaskIconKind kind, int size, SKColor strokeColor)
    {
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // 统一以 24x24 逻辑画布绘制，高 DPI 下按比例缩放并略微补偿 16px 线宽以保持锐利。
        var scale = size / 24f;
        canvas.Scale(scale);

        var strokeWidth = size <= 16 ? 2.15f : size <= 24 ? 1.85f : 1.75f;
        using var paint = new SKPaint
        {
            Color = strokeColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
        };

        switch (kind)
        {
            case JumpListTaskIconKind.ContinueSession:
                DrawContinueHistory(canvas, paint);
                break;
            case JumpListTaskIconKind.NewChat:
                DrawNewChatBubble(canvas, paint);
                break;
            case JumpListTaskIconKind.OpenFui:
                DrawCodeChevrons(canvas, paint);
                break;
            case JumpListTaskIconKind.NewWindow:
                DrawNewWindowFrames(canvas, paint);
                break;
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>逆时针历史时钟图标（对应「继续「最近会话」」）。</summary>
    private static void DrawContinueHistory(SKCanvas canvas, SKPaint paint)
    {
        var arcRect = new SKRect(4.2f, 4.2f, 19.8f, 19.8f);
        using var arcPath = new SKPath();
        // 从左上角约 -142° 起顺时针扫 302°，留出左上角回溯箭头缺口。
        arcPath.AddArc(arcRect, -142f, 302f);
        canvas.DrawPath(arcPath, paint);

        // 左上角逆时针回溯箭头（V 形）
        using var arrow = new SKPath();
        arrow.MoveTo(4.0f, 4.6f);
        arrow.LineTo(4.3f, 8.8f);
        arrow.LineTo(8.5f, 8.5f);
        canvas.DrawPath(arrow, paint);

        // 时钟指针（12 点 → 圆心 → 4 点半）
        using var hands = new SKPath();
        hands.MoveTo(12.0f, 7.6f);
        hands.LineTo(12.0f, 12.2f);
        hands.LineTo(15.2f, 14.2f);
        canvas.DrawPath(hands, paint);
    }

    /// <summary>圆角对话气泡图标（对应「新建对话」）。</summary>
    private static void DrawNewChatBubble(SKCanvas canvas, SKPaint paint)
    {
        using var bubble = new SKPath();
        bubble.MoveTo(12.0f, 4.0f);
        bubble.CubicTo(16.8f, 4.0f, 20.2f, 7.2f, 20.2f, 11.4f);
        bubble.CubicTo(20.2f, 15.6f, 16.8f, 18.8f, 12.0f, 18.8f);
        bubble.CubicTo(10.6f, 18.8f, 9.2f, 18.5f, 8.0f, 18.0f);
        bubble.LineTo(4.2f, 19.5f);
        bubble.LineTo(5.4f, 16.0f);
        bubble.CubicTo(4.4f, 14.7f, 3.8f, 13.1f, 3.8f, 11.4f);
        bubble.CubicTo(3.8f, 7.2f, 7.2f, 4.0f, 12.0f, 4.0f);
        bubble.Close();
        canvas.DrawPath(bubble, paint);
    }

    /// <summary>代码 / 终端尖括号图标 `&lt; &gt;`（对应「在终端打开 FUI」）。</summary>
    private static void DrawCodeChevrons(SKCanvas canvas, SKPaint paint)
    {
        using var left = new SKPath();
        left.MoveTo(9.2f, 7.2f);
        left.LineTo(4.0f, 12.0f);
        left.LineTo(9.2f, 16.8f);
        canvas.DrawPath(left, paint);

        using var right = new SKPath();
        right.MoveTo(14.8f, 7.2f);
        right.LineTo(20.0f, 12.0f);
        right.LineTo(14.8f, 16.8f);
        canvas.DrawPath(right, paint);
    }

    /// <summary>双层叠加窗口图标（对应「新建窗口」）。</summary>
    private static void DrawNewWindowFrames(SKCanvas canvas, SKPaint paint)
    {
        // 前景主窗口（偏右下）
        var front = new SKRect(8.4f, 8.4f, 20.0f, 19.8f);
        canvas.DrawRoundRect(front, 2.2f, 2.2f, paint);

        // 背景偏移窗口（露出左上边与顶边）
        using var back = new SKPath();
        back.MoveTo(8.4f, 15.6f);
        back.LineTo(6.2f, 15.6f);
        back.QuadTo(4.0f, 15.6f, 4.0f, 13.4f);
        back.LineTo(4.0f, 6.2f);
        back.QuadTo(4.0f, 4.0f, 6.2f, 4.0f);
        back.LineTo(13.4f, 4.0f);
        back.QuadTo(15.6f, 4.0f, 15.6f, 6.2f);
        back.LineTo(15.6f, 8.4f);
        canvas.DrawPath(back, paint);
    }
}
