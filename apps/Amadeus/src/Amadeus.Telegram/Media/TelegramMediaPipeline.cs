using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace Amadeus.Telegram;

public enum TelegramOutboundMediaKind
{
    Photo,
    Animation,
    Sticker,
    Document,
    Video,
    Audio,
    Voice,
}

public sealed record TelegramImageInspection(
    TelegramOutboundMediaKind RecommendedKind,
    string ContentType,
    int? Width,
    int? Height,
    bool IsAnimated);

/// <summary>
/// 媒体检查与可选 FFmpeg 抽帧管线（融合 01/02/04/05/06 全部经验）：
/// - 出站图片按真实魔数/VP8X/IHDR/SOF 判别（绝不盲信扩展名）：
///   GIF → sendAnimation；静态 WebP ≤512KiB 且 512px 规范 → sendSticker；
///   静态图 &gt;10MiB / W+H&gt;10000 / 宽高比&gt;20 → 自动降级 sendDocument；
/// - 可选本机 ffmpeg/ffprobe 抽帧（-protocol_whitelist file, -enable_drefs 0, -nostdin, 30s 强杀进程树）；
/// - 缺失 ffmpeg 时诚实返回空列表供上层保留 [视频] 占位，绝不崩溃或假装看见。
/// </summary>
public sealed class TelegramMediaPipeline
{
    private readonly TelegramOptions _options;
    private readonly TelegramLog _log;
    private readonly SemaphoreSlim _ffmpegGate;
    private readonly Lock _dedupeGate = new();
    private readonly Dictionary<string, Task<IReadOnlyList<byte[]>>> _inFlight = new(StringComparer.Ordinal);
    private bool _ffmpegProbed;
    private string? _resolvedFfmpeg;
    private string? _resolvedFfprobe;
    private bool _warnedMissingFfmpeg;

    public TelegramMediaPipeline(TelegramOptions options, TelegramLog? log = null, int maxFfmpegConcurrency = 2)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _log = log ?? new TelegramLog();
        _ffmpegGate = new SemaphoreSlim(Math.Max(1, maxFfmpegConcurrency), Math.Max(1, maxFfmpegConcurrency));
    }

    public bool HasFfmpeg
    {
        get
        {
            EnsureProbed();
            return _resolvedFfmpeg is not null && _resolvedFfprobe is not null;
        }
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>按魔数/尺寸自动分类字节数组为正确的 Telegram 出站上传描述（Photo/Animation/Sticker/Document/Video/Voice/Audio）。</summary>
    public static TelegramUploadMedia CreateUploadFromBytes(
        byte[] bytes,
        string fileName,
        bool hasSpoiler = false,
        string? caption = null,
        IReadOnlyList<TelegramEntity>? captionEntities = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var info = InspectOutboundBytes(bytes, fileName);
        var kind = info.RecommendedKind switch
        {
            TelegramOutboundMediaKind.Photo => "photo",
            TelegramOutboundMediaKind.Animation => "animation",
            TelegramOutboundMediaKind.Sticker => "sticker",
            TelegramOutboundMediaKind.Video => "video",
            TelegramOutboundMediaKind.Audio => "audio",
            TelegramOutboundMediaKind.Voice => "voice",
            _ => "document",
        };
        return new TelegramUploadMedia(
            Kind: kind,
            FileName: fileName,
            OpenStream: () => new MemoryStream(bytes, writable: false),
            ByteLength: bytes.Length,
            ContentType: info.ContentType,
            HasSpoiler: hasSpoiler,
            Caption: caption,
            CaptionEntities: captionEntities,
            Width: info.Width,
            Height: info.Height);
    }

    public static TelegramImageInspection InspectOutboundBytes(ReadOnlySpan<byte> data, string? fileName = null)
    {
        var size = data.Length;
        // GIF87a / GIF89a
        if (size >= 6 &&
            data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8' &&
            data[4] is (byte)'7' or (byte)'9' && data[5] == 'a')
        {
            int? w = size >= 10 ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)) : null;
            int? h = size >= 10 ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2)) : null;
            return new TelegramImageInspection(TelegramOutboundMediaKind.Animation, "image/gif", w, h, IsAnimated: true);
        }

        // RIFF....WEBP (检测 VP8X chunk byte[20] & 0x02 判定动图)
        if (size >= 12 &&
            data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
        {
            var isAnimated = false;
            int? w = null, h = null;
            if (size >= 30 && data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == 'X')
            {
                isAnimated = (data[20] & 0x02) != 0;
                w = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                h = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            }
            var stickerReady = !isAnimated && size <= TelegramConstants.MaxStickerUploadBytes &&
                               w is > 0 && h is > 0 &&
                               ((w.Value == 512 && h.Value <= 512) || (h.Value == 512 && w.Value <= 512));
            return new TelegramImageInspection(
                stickerReady ? TelegramOutboundMediaKind.Sticker : TelegramOutboundMediaKind.Document,
                "image/webp", w, h, isAnimated);
        }

        // PNG IHDR ([16..24])
        if (size >= 24 &&
            data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G' &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            var w = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            var h = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            return new TelegramImageInspection(
                FitsPhotoLimits(size, w, h) ? TelegramOutboundMediaKind.Photo : TelegramOutboundMediaKind.Document,
                "image/png", w, h, IsAnimated: false);
        }

        // JPEG SOF0/SOF2
        if (size >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            TryReadJpegDimensions(data, out var w, out var h);
            return new TelegramImageInspection(
                FitsPhotoLimits(size, w, h) ? TelegramOutboundMediaKind.Photo : TelegramOutboundMediaKind.Document,
                "image/jpeg", w, h, IsAnimated: false);
        }

        // 按文件名兜底静态类型
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        var fallbackKind = ext switch
        {
            ".mp4" => TelegramOutboundMediaKind.Video,
            ".ogg" or ".opus" => TelegramOutboundMediaKind.Voice,
            ".mp3" or ".m4a" or ".flac" => TelegramOutboundMediaKind.Audio,
            _ => TelegramOutboundMediaKind.Document,
        };
        var mime = ext switch
        {
            ".mp4" => "video/mp4",
            ".ogg" or ".opus" => "audio/ogg",
            ".mp3" => "audio/mpeg",
            _ => "application/octet-stream",
        };
        return new TelegramImageInspection(fallbackKind, mime, null, null, IsAnimated: false);
    }

    public static bool FitsPhotoLimits(long byteLength, int? width, int? height)
    {
        if (byteLength > TelegramConstants.MaxPhotoUploadBytes) return false;
        if (width is > 0 and var w && height is > 0 and var h)
        {
            if (w + h > TelegramConstants.MaxPhotoDimensionSum) return false;
            var max = Math.Max(w, h);
            var min = Math.Min(w, h);
            if (max / (double)min > TelegramConstants.MaxPhotoAspectRatio) return false;
        }
        return true;
    }

    public static double[] ChooseFrameFractions(double durationSeconds) =>
        durationSeconds <= 0 || durationSeconds < 1.0 ? [0.5] :
        durationSeconds < 3.0 ? [1.0 / 3.0, 2.0 / 3.0] :
        [0.2, 0.5, 0.8];

    /// <summary>提取视频或视频贴纸关键帧（单飞去重 + 缺失 ffmpeg 诚实降级返回空列表）。</summary>
    public Task<IReadOnlyList<byte[]>> ExtractVideoFramesAsync(string key, byte[] videoBytes, string extension = ".mp4", CancellationToken ct = default)
    {
        if (!HasFfmpeg)
        {
            if (!_warnedMissingFfmpeg)
            {
                _warnedMissingFfmpeg = true;
                _log.Warn("telegram_media", "ffmpeg_unavailable", new Dictionary<string, object?> { ["category"] = "missing_ffmpeg" });
            }
            return Task.FromResult<IReadOnlyList<byte[]>>([]);
        }

        lock (_dedupeGate)
        {
            if (_inFlight.TryGetValue(key, out var existing))
                return existing;
            var task = ExtractFramesCoreAsync(key, videoBytes, extension, ct);
            _inFlight[key] = task;
            return task;
        }
    }

    private async Task<IReadOnlyList<byte[]>> ExtractFramesCoreAsync(string key, byte[] videoBytes, string extension, CancellationToken ct)
    {
        await _ffmpegGate.WaitAsync(ct).ConfigureAwait(false);
        var tempDir = Path.Combine(Path.GetTempPath(), "amadeus-tg-media-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var safeExt = extension is ".mp4" or ".webm" or ".mov" or ".mkv" or ".gif" or ".avi" ? extension : ".mp4";
            var inputPath = Path.Combine(tempDir, "input" + safeExt);
            await File.WriteAllBytesAsync(inputPath, videoBytes, ct).ConfigureAwait(false);

            var duration = await ProbeDurationSecondsAsync(inputPath, ct).ConfigureAwait(false);
            var fractions = ChooseFrameFractions(duration);
            var frames = new List<byte[]>(fractions.Length);

            for (var i = 0; i < fractions.Length; i++)
            {
                var seekSec = duration > 0 ? Math.Max(0, duration * fractions[i]) : 0;
                var outPath = Path.Combine(tempDir, $"frame-{i}.jpg");
                var args = new List<string>
                {
                    "-nostdin", "-y", "-threads", "1", "-filter_threads", "1",
                    "-protocol_whitelist", "file",
                };
                if (safeExt == ".mov")
                {
                    args.Add("-enable_drefs");
                    args.Add("0");
                }
                args.AddRange([
                    "-ss", seekSec.ToString("0.###", CultureInfo.InvariantCulture),
                    "-i", inputPath,
                    "-frames:v", "1",
                    "-vf", "scale=1024:1024:force_original_aspect_ratio=decrease",
                    "-q:v", "3",
                    "-fs", "5M",
                    outPath,
                ]);
                var ok = await RunProcessWithTimeoutAsync(_resolvedFfmpeg!, args, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (ok && File.Exists(outPath))
                    frames.Add(await File.ReadAllBytesAsync(outPath, ct).ConfigureAwait(false));
            }
            return frames;
        }
        catch
        {
            return [];
        }
        finally
        {
            _ffmpegGate.Release();
            lock (_dedupeGate) _inFlight.Remove(key);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private async Task<double> ProbeDurationSecondsAsync(string inputPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_resolvedFfprobe!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(inputPath);

        using var proc = Process.Start(psi);
        if (proc is null) return 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var output = await proc.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0
                ? d
                : 0;
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return 0;
        }
    }

    private static async Task<bool> RunProcessWithTimeoutAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc is null) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    private void EnsureProbed()
    {
        if (_ffmpegProbed) return;
        _ffmpegProbed = true;
        _resolvedFfmpeg = ResolveExecutable(_options.FfmpegPath, "ffmpeg");
        _resolvedFfprobe = ResolveExecutable(_options.FfprobePath, "ffprobe");
    }

    private static string? ResolveExecutable(string? explicitPath, string name)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return File.Exists(explicitPath) ? explicitPath : null;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", "" } : new[] { "" };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> data, out int? width, out int? height)
    {
        width = null;
        height = null;
        var i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF) { i++; continue; }
            var marker = data[i + 1];
            i += 2;
            if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (i + 2 > data.Length) break;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            if (segLen < 2 || i + segLen > data.Length) break;
            if (marker is 0xC0 or 0xC1 or 0xC2 && i + 7 <= data.Length)
            {
                height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 5, 2));
                return true;
            }
            i += segLen;
        }
        return false;
    }
}
