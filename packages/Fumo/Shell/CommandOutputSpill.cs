using Fumo.Kernel;
using System.Text;

namespace Fumo.Shell;

/// <summary>一次命令输出流溢出到磁盘的元数据。</summary>
public readonly record struct CommandOutputSpillInfo(string Path, long BytesWritten, bool Capped);

/// <summary>单条命令输出流（stdout 或 stderr）的有界采集结果：保留头尾内存快照，超限时附带磁盘暂存路径。</summary>
public readonly record struct CommandCapturedStream(
    string Head,
    string Tail,
    bool Dropped,
    long TotalChars,
    CommandOutputSpillInfo? Spill);

/// <summary>
/// 命令超大输出溢出暂存目录与生命周期管理：
/// 私有临时目录（Unix 0700 / 文件 0600），按需创建、单流上限 16 MiB、机会式清理 24 小时前旧日志。
/// </summary>
public static class CommandOutputSpillStore
{
    public const long DefaultMaxSpillBytes = 16L * 1024 * 1024;
    /// <summary>与 grep_search 默认单文件上限对齐，用于决定提示是否提醒传入 max_filesize。</summary>
    public const long GrepDefaultFileLimitBytes = 5L * 1024 * 1024;

    private const int PruneMaxFiles = 200;
    private const long PruneMaxTotalBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetentionMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan SoftCapMinAge = TimeSpan.FromHours(1);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static long _lastPruneUtcTicks;

    public static string DefaultDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Path.GetTempPath(), "fufucode-cmd-output");
            var userTag = string.Concat((Environment.UserName ?? "user").Where(char.IsAsciiLetterOrDigit));
            if (userTag.Length == 0) userTag = "user";
            return Path.Combine(Path.GetTempPath(), "fufucode-cmd-output-" + userTag);
        }
    }

    internal static string ResolveDirectory(string? customDirectory) =>
        string.IsNullOrWhiteSpace(customDirectory) ? DefaultDirectory : Path.GetFullPath(customDirectory);

    internal static (FileStream Stream, string Path)? TryOpenForStreaming(string streamLabel, string? customDirectory)
    {
        try
        {
            var dir = ResolveDirectory(customDirectory);
            PlatformFs.EnsurePrivateDirectory(dir);
            MaybePrune(dir, customDirectory is null);
            var path = BuildSpillFilePath(dir, streamLabel);
            var stream = PlatformFs.OpenPrivateFileForCreate(path, FileShare.Read);
            return (stream, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 二阶按需落盘：当输出量处于 40KB–64KB（流式阶段未丢弃，但格式化阶段仍需折叠）时一次性落盘。
    /// 失败时静默降级返回 null，不影响命令结果返回。
    /// </summary>
    internal static CommandOutputSpillInfo? TryWriteCompleteSpill(
        string cleanText,
        string streamLabel,
        string? customDirectory,
        long maxSpillBytes = DefaultMaxSpillBytes)
    {
        if (string.IsNullOrEmpty(cleanText)) return null;
        try
        {
            var dir = ResolveDirectory(customDirectory);
            PlatformFs.EnsurePrivateDirectory(dir);
            MaybePrune(dir, customDirectory is null);
            var path = BuildSpillFilePath(dir, streamLabel);
            var bytes = Utf8NoBom.GetBytes(cleanText);
            var capped = bytes.Length > maxSpillBytes;
            var writeLen = capped ? SafeUtf8PrefixLength(bytes, (int)Math.Min(maxSpillBytes, int.MaxValue)) : bytes.Length;
            using (var fs = PlatformFs.OpenPrivateFileForCreate(path, FileShare.Read))
            {
                fs.Write(bytes, 0, writeLen);
                fs.Flush(flushToDisk: false);
            }
            if (!OperatingSystem.IsWindows())
                PlatformFs.EnsurePrivateFileMode(path);
            return new CommandOutputSpillInfo(path, writeLen, capped);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    internal static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string BuildFoldSuffix(CommandOutputSpillInfo? spill)
    {
        if (spill is not { } info) return string.Empty;
        var grepHint = info.BytesWritten > GrepDefaultFileLimitBytes
            ? $"grep_search（大文件请传 max_filesize: \"{Math.Max(16, (info.BytesWritten + 1024 * 1024 - 1) / (1024 * 1024))}M\"）/ read_file"
            : "grep_search / read_file";
        if (info.Capped)
        {
            var mb = Math.Max(1, info.BytesWritten / (1024 * 1024));
            return $"；前 {mb}MB 输出已暂存至 {info.Path}（超出磁盘上限部分已丢弃），可用 {grepHint} 检索，无需重跑命令";
        }
        return $"；完整输出已暂存至 {info.Path}，可用 {grepHint} 检索，无需重跑命令";
    }

    private static string BuildSpillFilePath(string dir, string streamLabel)
    {
        var label = string.IsNullOrWhiteSpace(streamLabel) ? "out" : streamLabel;
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid().ToString("N")[..8];
        return Path.Combine(dir, $"cmd-{stamp}-{id}-{label}.log");
    }

    private static void MaybePrune(string dir, bool throttle)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        if (throttle)
        {
            var prev = Volatile.Read(ref _lastPruneUtcTicks);
            if (prev != 0 && nowTicks - prev < PruneInterval.Ticks) return;
            if (Interlocked.CompareExchange(ref _lastPruneUtcTicks, nowTicks, prev) != prev) return;
        }

        PruneDirectory(dir, DateTime.UtcNow);
    }

    public static void PruneDirectory(string dir, DateTime utcNow)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var entries = new List<(string Path, DateTime LastWriteUtc, long Length)>();
            long totalBytes = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "cmd-*.log"))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.LinkTarget is not null) continue;
                    if (utcNow - fi.LastWriteTimeUtc >= RetentionMaxAge)
                    {
                        TryDeleteQuietly(file);
                        continue;
                    }
                    entries.Add((file, fi.LastWriteTimeUtc, fi.Length));
                    totalBytes += fi.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            if (entries.Count <= PruneMaxFiles && totalBytes <= PruneMaxTotalBytes) return;

            entries.Sort(static (a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
            var count = entries.Count;
            foreach (var entry in entries)
            {
                if (count <= PruneMaxFiles && totalBytes <= PruneMaxTotalBytes) break;
                if (utcNow - entry.LastWriteUtc < SoftCapMinAge) continue;
                TryDeleteQuietly(entry.Path);
                count--;
                totalBytes -= entry.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static int SafeUtf8PrefixLength(ReadOnlySpan<byte> utf8, int maxBytes)
    {
        if (maxBytes <= 0) return 0;
        if (maxBytes >= utf8.Length) return utf8.Length;
        var len = maxBytes;
        // 若截断点落在 UTF-8 续字节（10xxxxxx）上，退回到当前码点的首字节之前，避免撕裂多字节字符。
        while (len > 0 && (utf8[len] & 0xC0) == 0x80) len--;
        return len;
    }
}

/// <summary>
/// 单条命令输出流的流式采集器：
/// 1) 入口即剥离 ANSI 转义序列（跨分块边界安全），避免彩色日志挤占头尾内存预算或污染暂存文件；
/// 2) 维持有界头尾内存快照（Head + CircularTail），小输出零磁盘写入；
/// 3) 一旦超过头尾内存上限，在丢弃首个字符前惰性打开私有暂存文件，流式镜像完整干净文本（硬上限 16 MiB）；
/// 4) 若未调用 <see cref="Finish(bool)"/>(true) 即释放（如用户取消），自动清理未使用的暂存文件。
/// </summary>
public sealed class CommandStreamCapture : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly int _headLimit;
    private readonly int _tailLimit;
    private readonly string _streamLabel;
    private readonly string? _spillDirectory;
    private readonly long _maxSpillBytes;

    private readonly StringBuilder _head;
    private readonly CircularCharBuffer _tail;
    private readonly StreamingAnsiStripper _ansi = new();
    private readonly Encoder _utf8Encoder = Utf8NoBom.GetEncoder();

    private FileStream? _spillStream;
    private string? _spillPath;
    private long _spillBytesWritten;
    private bool _spillAttempted;
    private bool _spillCapped;
    private bool _finished;
    private bool _keptSpill;
    private long _totalChars;

    public CommandStreamCapture(
        int headLimit,
        int tailLimit,
        string streamLabel,
        string? spillDirectory = null,
        long maxSpillBytes = CommandOutputSpillStore.DefaultMaxSpillBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(headLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(tailLimit, 1);
        _headLimit = headLimit;
        _tailLimit = tailLimit;
        _streamLabel = streamLabel;
        _spillDirectory = spillDirectory;
        _maxSpillBytes = maxSpillBytes;
        _head = new StringBuilder(capacity: Math.Min(headLimit, 8192));
        _tail = new CircularCharBuffer(tailLimit);
    }

    public void Append(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty || _finished) return;
        _ansi.Feed(raw, OnCleanSpan);
    }

    public CommandCapturedStream Finish(bool keepSpill)
    {
        if (!_finished)
        {
            _ansi.Flush(OnCleanSpan);
            FlushSpillEncoder();
            _finished = true;
        }

        CloseSpillStream();
        CommandOutputSpillInfo? spill = null;
        if (_spillPath is not null)
        {
            if (keepSpill)
            {
                _keptSpill = true;
                spill = new CommandOutputSpillInfo(_spillPath, _spillBytesWritten, _spillCapped);
            }
            else
            {
                CommandOutputSpillStore.TryDeleteQuietly(_spillPath);
                _spillPath = null;
            }
        }

        return new CommandCapturedStream(
            _head.ToString(),
            _tail.ToString(),
            _totalChars > (long)_headLimit + _tailLimit,
            _totalChars,
            spill);
    }

    public void Dispose()
    {
        CloseSpillStream();
        if (!_keptSpill && _spillPath is not null)
        {
            CommandOutputSpillStore.TryDeleteQuietly(_spillPath);
            _spillPath = null;
        }
    }

    private void OnCleanSpan(ReadOnlySpan<char> clean)
    {
        if (clean.IsEmpty) return;
        _totalChars += clean.Length;

        var spillAlreadyOpen = _spillStream is not null;
        var toHead = Math.Min(clean.Length, _headLimit - _head.Length);
        if (toHead > 0)
            _head.Append(clean[..toHead]);

        var tailPart = clean[toHead..];
        if (!tailPart.IsEmpty)
        {
            var willDrop = _tail.Count + tailPart.Length > _tailLimit;
            if (willDrop && !_spillAttempted)
            {
                TryStartStreamingSpill();
                // 首次打开时把尚未写入磁盘的 Head + 已有 Tail 先行刷入，再写入当前 tailPart。
                if (_spillStream is not null)
                {
                    WriteToSpill(_head.ToString().AsSpan());
                    var existingTail = _tail.ToString();
                    if (existingTail.Length > 0)
                        WriteToSpill(existingTail.AsSpan());
                    WriteToSpill(tailPart);
                }
            }
            else if (spillAlreadyOpen)
            {
                WriteToSpill(clean);
            }

            _tail.Append(tailPart);
        }
        else if (spillAlreadyOpen)
        {
            WriteToSpill(clean);
        }
    }

    private void TryStartStreamingSpill()
    {
        _spillAttempted = true;
        if (CommandOutputSpillStore.TryOpenForStreaming(_streamLabel, _spillDirectory) is not { } opened)
            return;
        _spillStream = opened.Stream;
        _spillPath = opened.Path;
    }

    private void WriteToSpill(ReadOnlySpan<char> chars)
    {
        if (_spillStream is null || _spillCapped || chars.IsEmpty) return;
        WriteSpillBytes(chars, flush: false);
    }

    private void FlushSpillEncoder()
    {
        if (_spillStream is null || _spillCapped) return;
        WriteSpillBytes(ReadOnlySpan<char>.Empty, flush: true);
    }

    private void WriteSpillBytes(ReadOnlySpan<char> chars, bool flush)
    {
        if (_spillStream is null || _spillCapped) return;
        try
        {
            // 按严格低于 LOH 阈值的 64 KiB 块流式编码落盘，避免超大单次输出向 ArrayPool<byte>.Shared 滞留巨型数组。
            const int maxRentBytes = 64 * 1024;
            const int maxCharChunk = 16 * 1024;
            var rentSize = chars.Length <= maxCharChunk
                ? Math.Clamp(_utf8Encoder.GetByteCount(chars, flush), 16, maxRentBytes)
                : maxRentBytes;
            var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(rentSize);
            try
            {
                var offset = 0;
                do
                {
                    var takeChars = Math.Min(maxCharChunk, chars.Length - offset);
                    var isLast = offset + takeChars >= chars.Length;
                    var slice = chars.Slice(offset, takeChars);
                    offset += takeChars;

                    var encoded = _utf8Encoder.GetBytes(slice, rented, isLast && flush);
                    if (encoded == 0) continue;
                    var remaining = _maxSpillBytes - _spillBytesWritten;
                    if (remaining <= 0)
                    {
                        _spillCapped = true;
                        CloseSpillStream();
                        return;
                    }
                    if (encoded > remaining)
                    {
                        var take = CommandOutputSpillStore.SafeUtf8PrefixLength(rented.AsSpan(0, encoded), (int)Math.Min(remaining, int.MaxValue));
                        if (take > 0)
                        {
                            _spillStream.Write(rented, 0, take);
                            _spillBytesWritten += take;
                        }
                        _spillCapped = true;
                        CloseSpillStream();
                        return;
                    }
                    _spillStream.Write(rented, 0, encoded);
                    _spillBytesWritten += encoded;
                } while (offset < chars.Length);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 磁盘写满或句柄失效时静默降级：保留已写部分或关闭流，绝不拖垮命令执行。
            CloseSpillStream();
            if (_spillBytesWritten == 0)
            {
                CommandOutputSpillStore.TryDeleteQuietly(_spillPath);
                _spillPath = null;
            }
            else
            {
                _spillCapped = true;
            }
        }
    }

    private void CloseSpillStream()
    {
        if (_spillStream is null) return;
        try
        {
            _spillStream.Flush(flushToDisk: false);
            _spillStream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        finally
        {
            _spillStream = null;
        }
    }

    /// <summary>固定容量字符环形缓冲：追加 O(1)，溢出时丢弃最旧字符，只保留最近 tailLimit 个字符。</summary>
    private sealed class CircularCharBuffer(int capacity)
    {
        private readonly char[] _buffer = new char[capacity];
        private int _start;
        private int _count;

        public int Count => _count;

        public void Append(ReadOnlySpan<char> source)
        {
            while (!source.IsEmpty)
            {
                var overflow = _count + source.Length - capacity;
                var drop = overflow > 0 ? Math.Min(overflow, _count) : 0;
                _start = (_start + drop) % capacity;
                _count -= drop;

                var take = Math.Min(source.Length, capacity - _count);
                var write = (_start + _count) % capacity;
                var first = Math.Min(take, capacity - write);
                source[..first].CopyTo(_buffer.AsSpan(write, first));
                if (take > first) source.Slice(first, take - first).CopyTo(_buffer);
                _count += take;
                source = source[take..];
            }
        }

        public override string ToString()
        {
            if (_count == 0) return string.Empty;
            var first = Math.Min(_count, capacity - _start);
            return first == _count
                ? new string(_buffer, _start, _count)
                : string.Concat(_buffer.AsSpan(_start, first), _buffer.AsSpan(0, _count - first));
        }
    }
}

/// <summary>
/// 跨分块边界安全的流式 ANSI 转义剥离器：
/// 语义与 <c>AnsiEscapeRegex</c>（OSC / CSI / 2-byte ESC / 8-bit CSI）保持一致，
/// 未闭合或超长的非法序列会原样吐出，不会误吞普通文本。
/// </summary>
internal sealed class StreamingAnsiStripper
{
    private const int MaxCsiChars = 64;
    private const int MaxOscChars = 512;

    private enum State { Normal, Esc, CsiParam, CsiIntermediate, Osc, OscEsc }

    private State _state = State.Normal;
    private readonly StringBuilder _pending = new(64);

    internal delegate void SpanConsumer(ReadOnlySpan<char> chunk);

    internal void Feed(ReadOnlySpan<char> input, SpanConsumer emit)
    {
        var i = 0;
        while (i < input.Length)
        {
            if (_state == State.Normal)
            {
                var start = i;
                while (i < input.Length && input[i] != '\x1B' && input[i] != '\x9B')
                    i++;
                if (i > start)
                    emit(input.Slice(start, i - start));
                if (i >= input.Length) break;

                var ch = input[i++];
                _pending.Clear();
                _pending.Append(ch);
                _state = ch == '\x1B' ? State.Esc : State.CsiParam;
                continue;
            }

            var c = input[i++];
            switch (_state)
            {
                case State.Esc:
                    if (c == '[')
                    {
                        _pending.Append(c);
                        _state = State.CsiParam;
                    }
                    else if (c == ']')
                    {
                        _pending.Append(c);
                        _state = State.Osc;
                    }
                    else if (IsTwoByteEscFinal(c))
                    {
                        _pending.Clear();
                        _state = State.Normal;
                    }
                    else
                    {
                        FlushPending(emit);
                        _state = State.Normal;
                        i--;
                    }
                    break;

                case State.CsiParam:
                    if (c is >= (char)0x30 and <= (char)0x3F)
                    {
                        if (_pending.Length >= MaxCsiChars)
                        {
                            FlushPending(emit);
                            _state = State.Normal;
                            i--;
                        }
                        else
                        {
                            _pending.Append(c);
                        }
                    }
                    else if (c is >= (char)0x20 and <= (char)0x2F)
                    {
                        _pending.Append(c);
                        _state = State.CsiIntermediate;
                    }
                    else if (c is >= (char)0x40 and <= (char)0x7E)
                    {
                        _pending.Clear();
                        _state = State.Normal;
                    }
                    else
                    {
                        FlushPending(emit);
                        _state = State.Normal;
                        i--;
                    }
                    break;

                case State.CsiIntermediate:
                    if (c is >= (char)0x20 and <= (char)0x2F)
                    {
                        if (_pending.Length >= MaxCsiChars)
                        {
                            FlushPending(emit);
                            _state = State.Normal;
                            i--;
                        }
                        else
                        {
                            _pending.Append(c);
                        }
                    }
                    else if (c is >= (char)0x40 and <= (char)0x7E)
                    {
                        _pending.Clear();
                        _state = State.Normal;
                    }
                    else
                    {
                        FlushPending(emit);
                        _state = State.Normal;
                        i--;
                    }
                    break;

                case State.Osc:
                    if (c == '\x07')
                    {
                        _pending.Clear();
                        _state = State.Normal;
                    }
                    else if (c == '\x1B')
                    {
                        _pending.Append(c);
                        _state = State.OscEsc;
                    }
                    else if (_pending.Length >= MaxOscChars)
                    {
                        FlushPending(emit);
                        _state = State.Normal;
                        i--;
                    }
                    else
                    {
                        _pending.Append(c);
                    }
                    break;

                case State.OscEsc:
                    if (c == '\\')
                    {
                        _pending.Clear();
                        _state = State.Normal;
                    }
                    else
                    {
                        // 上一个 \x1B 并非 ST (ESC \) 终止符：把未闭合的 OSC 内容原样吐出，再从该 \x1B 重新判定。
                        var prefix = _pending.ToString(0, _pending.Length - 1);
                        if (prefix.Length > 0) emit(prefix.AsSpan());
                        _pending.Clear();
                        _pending.Append('\x1B');
                        _state = State.Esc;
                        i--;
                    }
                    break;
            }
        }
    }

    internal void Flush(SpanConsumer emit)
    {
        if (_pending.Length > 0)
            FlushPending(emit);
        _state = State.Normal;
    }

    private void FlushPending(SpanConsumer emit)
    {
        if (_pending.Length == 0) return;
        emit(_pending.ToString().AsSpan());
        _pending.Clear();
    }

    private static bool IsTwoByteEscFinal(char c) =>
        (c >= '@' && c <= 'Z') || c == '\\' || c == '-' || c == '_';
}
