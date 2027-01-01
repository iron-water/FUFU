using Fumo.Kernel.Diagnostics;
using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fumo.Kernel;

public sealed record KernelLogSummary(
    long EventCount,
    int MessageCount,
    string? FirstUserText,
    bool HasHumanMessage = false,
    bool HasNonHumanInbound = false);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KernelEvent))]
internal sealed partial class KernelEventJsonContext : JsonSerializerContext;

public sealed partial class KernelEventLog
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly KernelEventJsonContext Readable = new(new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    private string? _file;
    private long _length;
    private string? _recoveryNotice;
    /// <summary>本实例最近一次自动修复的操作和备份文件名，供宿主在恢复会话时提示用户。</summary>
    public string? RecoveryNotice { get { lock (_gate) return _recoveryNotice; } }
    private int _latestGenerationIndex = -1;
    private bool _hasPrunedEntries;
    public Func<string>? RulesStamp { get; set; }
    public bool HasPrunedEntries { get { lock (_gate) return _hasPrunedEntries; } }
    internal bool HasGeneration { get { lock (_gate) return _latestGenerationIndex >= 0; } }
    public long CurrentGeneration { get { lock (_gate) return _events.LastOrDefault()?.Generation ?? 1; } }
    public string? CurrentCheckpoint { get { lock (_gate) return _events.LastOrDefault()?.Checkpoint; } }
    public GenerationFrame? Frame { get { lock (_gate) return _events.FindLast(e => e.Kind is "frame" or "generation")?.Frame; } }
    public SessionSelection? LastSelection { get { lock (_gate) return _events.FindLast(e => e.Selection is not null)?.Selection ?? _carriedSelection; } }
    public int Count { get { lock (_gate) return checked((int)(_base + _events.Count)); } }
    private string ToolVersion(KernelEvent entry) => entry.Frame is { } f
        ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(f.Tools, Json)))[..16]
        : _events.LastOrDefault()?.ToolsVersion ?? "1";

    public void Bind(string? path)
    {
        if (path is null) return;
        lock (_gate)
        {
            if (_file == Path.GetFullPath(path)) { Refresh(); return; }
            if (_file is not null || _events.Count != 0) throw new InvalidOperationException("非空日志不能重绑到其他文件。");
            _file = Path.GetFullPath(path);
            Refresh();
        }
    }
    public bool Refresh()
    {
        lock (_gate)
        {
            if (_file is null || !File.Exists(_file)) return false;
            long length;
            List<KernelEvent>? additions = null;
            using (var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                length = stream.Length;
                if (length == _length) return false;
                if (length < _length) throw new InvalidDataException("只追加事件日志被缩短。");
                stream.Position = length - 1;
                if (stream.ReadByte() == '\n')
                {
                    additions = TryParseWindow(stream, length);
                    if (additions is null) { stream.Position = _length; additions = Parse(stream, Count); }
                }
            }
            additions ??= RecoverTailLocked(_file, ref length);
            foreach (var entry in additions)
            {
                AddToMemoryLocked(entry);
                foreach (var listener in _listeners) listener.TryWrite(entry);
            }
            if (CurrentGenerationOnly && additions.Exists(e => e.Carry is not null))
                using (var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read)) _windowOffset = FindLastGeneration(stream, length);
            _length = length;
            return true;
        }
    }

    // Only enter this path for an unterminated last line. Hold the writer lock across
    // validation, durable backup and repair. Ordinary reads require no write access.
    private List<KernelEvent> RecoverTailLocked(string path, ref long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length != length) throw new IOException("会话日志已变化，请重新读取。");
        var start = FindLastLine(stream);
        if (start < _length || start == length) throw new IOException("会话日志边界已变化，请重新读取。");
        stream.Position = start;
        var bytes = new byte[checked((int)(length - start))];
        stream.ReadExactly(bytes);
        ReadOnlySpan<byte> tail = bytes;
        if (start == 0 && tail.StartsWith(System.Text.Encoding.UTF8.Preamble)) tail = tail[3..];
        var json = new Utf8JsonReader(tail, isFinalBlock: false, state: default);
        if (!json.Read() || json.TokenType != JsonTokenType.StartObject || tail.Contains((byte)'\r'))
            throw new InvalidDataException("无法确认日志末行是未写完的事件，原件未改动。");
        var complete = false;
        long? sequence = null;
        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.EndObject && json.CurrentDepth == 0) complete = true;
            if (json.CurrentDepth != 1 || json.TokenType != JsonTokenType.PropertyName) continue;
            var isSequence = json.ValueTextEquals("Sequence"u8);
            if (!isSequence && !json.ValueTextEquals("Generation"u8)) continue;
            if (!json.Read()) break;
            if (json.TokenType != JsonTokenType.Number || !json.TryGetInt64(out var value) || value < 1)
                throw new InvalidDataException("日志末行序号或代无效，原件未改动。");
            if (isSequence) sequence = value;
        }
        // A prefix of a UTF-8 character is possible at EOF. Invalid bytes earlier in the row are corruption.
        try { _ = new System.Text.UTF8Encoding(false, true).GetDecoder().GetCharCount(tail, flush: complete); }
        catch (System.Text.DecoderFallbackException ex)
        {
            throw new InvalidDataException("日志末行 UTF-8 无效，原件未改动。", ex);
        }

        // Validate every earlier event even on incremental Refresh. A closed JSON
        // object must also pass the full event schema, sequence and asset checks.
        // 只留当前代的日志从最近一次换代起校验，备份也只存残缺的末行。
        var window = TryParseWindow(stream, complete ? length : start);
        stream.Position = _base > 0 ? _windowOffset : 0;
        using var prefix = new LogPrefixStream(stream, complete ? length : start);
        var parsed = window ?? ParseLines(prefix, _base, path);
        var last = parsed.LastOrDefault()?.Sequence ?? 0;
        if (!complete && sequence is { } written && written != last + 1L)
            throw new InvalidDataException("日志末行序号不连续，原件未改动。");
        if (last < Count) throw new InvalidDataException("日志前缀与已加载事件不符。");
        var partial = window is not null || _base > 0;
        var backup = path + $".{Guid.NewGuid():N}.bak";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PlatformFs.PrivateFileMode;
        using (var original = new FileStream(backup, options))
        {
            stream.Position = partial ? start : 0;
            stream.CopyTo(original);
            original.Flush(flushToDisk: true);
            if (original.Length != (partial ? length - start : length)) throw new IOException("日志备份不完整，原件未改动。");
        }
        if (complete)
        {
            stream.Position = length;
            stream.WriteByte((byte)'\n');
        }
        else stream.SetLength(start);
        stream.Flush(flushToDisk: true);
        length = stream.Length;
        var action = complete ? "已保留完整末条事件并补写换行" : "已移除未写完的末条事件";
        _recoveryNotice = $"会话日志已恢复。{action}，{(partial ? "末行" : "原件")}备份为 {Path.GetFileName(backup)}。";
        parsed.RemoveAll(e => e.Sequence <= Count);
        return parsed;
    }

    private static long FindLastLine(FileStream stream)
    {
        Span<byte> buffer = stackalloc byte[4096];
        for (var end = stream.Length; end > 0;)
        {
            var count = (int)Math.Min(buffer.Length, end);
            end -= count;
            stream.Position = end;
            stream.ReadExactly(buffer[..count]);
            var index = buffer[..count].LastIndexOf((byte)'\n');
            if (index >= 0) return end + index + 1;
        }
        return 0;
    }

    /// <summary>
    /// 文件持久化日志落盘后保留最新一代 View 与完整 message 在内存热路径；
    /// 已被取代的旧代 View、以及与 tool message 重复的大块 result/标记事件参数与输出仅留磁盘，
    /// 按需经 <see cref="ReadFull"/> 还原。纯内存日志（未绑定文件）始终完整保留。
    /// </summary>
    private void AddToMemoryLocked(KernelEvent entry)
    {
        ProjectInbound(entry);
        if (entry.WorkspaceSwitch is { } sw)
        {
            _hasWorkspaceSwitch = true;
            _activeWorkspace = sw.To;
        }
        if (!entry.Inherited && entry.Kind == "inference-usage" && entry.Usage is { IsEmpty: false } infUsage)
        {
            _statelessCount++;
            var cacheRead = Math.Max(0L, infUsage.CacheReadTokens ?? 0L);
            var cacheWrite = Math.Max(0L, infUsage.CacheWriteTokens ?? 0L);
            var output = Math.Max(0L, infUsage.OutputTokens ?? 0L);
            long uncachedInput;
            if (infUsage.InputTokens is { } input)
                uncachedInput = Math.Max(0L, input - cacheRead - cacheWrite);
            else if (infUsage.TotalTokens is { } total)
                uncachedInput = Math.Max(0L, total - output - cacheRead - cacheWrite);
            else
                uncachedInput = 0L;
            _statelessUncachedInput += uncachedInput;
            _statelessOutput += output;
            _statelessCacheRead += cacheRead;
            _statelessCacheWrite += cacheWrite;
        }
        if (_file is null)
        {
            if (entry.Kind == "generation") _latestGenerationIndex = _events.Count;
            _events.Add(entry);
            return;
        }

        if (CurrentGenerationOnly && entry is { Kind: "generation", Carry: { } carry })
        {
            OpenWindowLocked(entry, carry);
            return;
        }

        if (entry.Kind == "generation")
        {
            if (_latestGenerationIndex >= 0 && _latestGenerationIndex < _events.Count &&
                _events[_latestGenerationIndex] is { Kind: "generation", View: not null } prior)
            {
                _events[_latestGenerationIndex] = prior with { View = null };
                _hasPrunedEntries = true;
            }
            _latestGenerationIndex = _events.Count;
            _events.Add(entry);
            return;
        }

        _events.Add(SlimMarkerForMemoryLocked(entry));
    }

    private KernelEvent SlimMarkerForMemoryLocked(KernelEvent entry)
    {
        if (entry.Kind is not ("result" or "dispatched" or "executed" or "interrupted" or "before" or "checkpoint"))
            return entry;

        var call = entry.Call;
        var slimCall = call is { ArgumentsJson.Length: > 0 }
            ? new PureToolCall(call.Id, call.Name, "")
            : call;

        var result = entry.Result;
        var slimResult = entry.Kind is "executed" or "result" && result is not null &&
            (result.Content.Length > 0 || result.Images is { Count: > 0 })
            ? result with { Content = "", Images = null }
            : result;

        if (ReferenceEquals(slimCall, call) && ReferenceEquals(slimResult, result))
            return entry;

        _hasPrunedEntries = true;
        return entry with { Call = slimCall, Result = slimResult };
    }
    // StreamReader reads ahead. Bound its input before decoding, even when the last character was torn.
    private sealed class LogPrefixStream(FileStream file, long limit) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => limit;
        public override long Position { get => file.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => file.Position >= limit ? 0
            : file.Read(buffer[..(int)Math.Min(limit - file.Position, buffer.Length)]);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static List<KernelEvent> Parse(Stream stream, long after = 0) => ParseLines(stream, after, (stream as FileStream)?.Name);

    private static List<KernelEvent> ParseLines(Stream stream, long after, string? logPath, long until = long.MaxValue)
    {
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false, true), leaveOpen: true);
        List<KernelEvent> result = [];
        while (after < until && reader.ReadLine() is { } line)
        {
            var e = JsonSerializer.Deserialize(line, KernelEventJsonContext.Default.KernelEvent);
            if (after < 0 && e is not null) after = e.Sequence - 1; // 从中间开始读：以首行序号为准，之后仍须连续
            if (e is null || string.IsNullOrEmpty(e.Kind) || e.Sequence != ++after || e.Generation < 1)
                throw new InvalidDataException("事件日志格式或序号无效；原文件未改动。");
            result.Add(logPath is not null ? MapImages(e, image =>
            {
                if (image.FilePath is not { } leaf) return image;
                if (leaf != Path.GetFileName(leaf) || leaf is "." or ".." || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("会话图片引用必须是资产目录内的文件名。");
                return image with { FilePath = Path.Combine(logPath + ".assets", leaf) };
            }) : e);
        }
        return result;
    }

    /// <summary>
    /// 轻量扫描事件日志：严格校验每行 JSON、Kind 与连续序号/代，但跳过无关嵌套对象分配，
    /// 仅统计事件/消息数并按需提取第一条候选用户消息文本（用于 /resume 列表与存在性校验）。
    /// </summary>
    public static KernelLogSummary InspectSummary(Stream stream, Func<string, bool>? isPreviewCandidate = null, long after = 0,
        bool stopOnFirstContent = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        const int initialCapacity = 64 * 1024;
        var readBuffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        try
        {
            long count = 0;
            var messages = 0;
            string? preview = null;
            HashSet<string>? humanInboundIds = null;
            var hasHumanMessage = false;
            var hasNonHumanInbound = false;
            var lineLength = 0;

            while (true)
            {
                var bytesRead = stream.Read(readBuffer, 0, readBuffer.Length);
                if (bytesRead == 0) break;

                var chunk = readBuffer.AsSpan(0, bytesRead);
                while (!chunk.IsEmpty)
                {
                    var nl = chunk.IndexOf((byte)'\n');
                    if (nl < 0)
                    {
                        AppendLineBytes(ref lineBuffer, ref lineLength, chunk);
                        break;
                    }

                    ReadOnlySpan<byte> lineSpan;
                    if (lineLength == 0)
                    {
                        lineSpan = chunk[..nl];
                    }
                    else
                    {
                        AppendLineBytes(ref lineBuffer, ref lineLength, chunk[..nl]);
                        lineSpan = lineBuffer.AsSpan(0, lineLength);
                        lineLength = 0;
                    }

                    if (lineSpan.Length > 0 && lineSpan[^1] == (byte)'\r')
                        lineSpan = lineSpan[..^1];
                    if (count == 0 && lineSpan.Length >= 3 && lineSpan[0] == 0xEF && lineSpan[1] == 0xBB && lineSpan[2] == 0xBF)
                        lineSpan = lineSpan[3..];
                    InspectSummaryLine(lineSpan, ref after, ref count, ref messages, ref preview,
                        ref humanInboundIds, ref hasHumanMessage, ref hasNonHumanInbound, isPreviewCandidate);
                    if (stopOnFirstContent && (messages > 0 || hasHumanMessage || hasNonHumanInbound))
                        return new(count, messages, preview, hasHumanMessage, hasNonHumanInbound);
                    chunk = chunk[(nl + 1)..];
                }
            }

            if (lineLength > 0)
            {
                var span = lineBuffer.AsSpan(0, lineLength);
                if (count == 0 && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                    span = span[3..];
                InspectSummaryLine(span, ref after, ref count, ref messages, ref preview,
                    ref humanInboundIds, ref hasHumanMessage, ref hasNonHumanInbound, isPreviewCandidate);
            }

            return new(count, messages, preview, hasHumanMessage, hasNonHumanInbound);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            if (lineBuffer.Length <= initialCapacity) ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private static void AppendLineBytes(ref byte[] lineBuffer, ref int lineLength, ReadOnlySpan<byte> slice)
    {
        if (slice.IsEmpty) return;
        var required = lineLength + slice.Length;
        if (required > lineBuffer.Length)
        {
            const int pooledLimit = 64 * 1024;
            var newSize = lineBuffer.Length;
            while (newSize < required) newSize *= 2;
            // 超出 64 KiB SOH 的长行直接按需分配，绝不归还 LOH 数组到全局 ArrayPool<byte>.Shared 长期驻留。
            var grown = newSize <= pooledLimit ? ArrayPool<byte>.Shared.Rent(newSize) : new byte[newSize];
            if (lineLength > 0) Buffer.BlockCopy(lineBuffer, 0, grown, 0, lineLength);
            if (lineBuffer.Length <= pooledLimit) ArrayPool<byte>.Shared.Return(lineBuffer);
            lineBuffer = grown;
        }
        slice.CopyTo(lineBuffer.AsSpan(lineLength));
        lineLength = required;
    }

    private static void InspectSummaryLine(ReadOnlySpan<byte> utf8Line, ref long after, ref long count,
        ref int messages, ref string? preview, ref HashSet<string>? humanInboundIds,
        ref bool hasHumanMessage, ref bool hasNonHumanInbound, Func<string, bool>? isPreviewCandidate)
    {
        if (utf8Line.IsEmpty) throw new JsonException("事件日志包含空行。");
        var reader = new Utf8JsonReader(utf8Line, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("事件日志行必须是 JSON 对象。");

        var kindNonEmpty = false;
        var isMessage = false;
        long sequence = 0;
        long generation = 0;
        var userRole = false;
        var hasImages = false;
        string? candidateContent = null;
        string? candidateOrigin = null;
        string? consumedInboundId = null;
        var hasInbound = false;
        string? inboundId = null;
        var inboundHumanDirect = false;
        var inspectMessage = !hasHumanMessage || (preview is null && isPreviewCandidate is not null);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("事件日志对象格式无效。");

            if (reader.ValueTextEquals("Kind"u8))
            {
                if (!reader.Read()) throw new JsonException("Kind 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                {
                    isMessage = reader.ValueTextEquals("message"u8);
                    kindNonEmpty = isMessage || !reader.ValueTextEquals(ReadOnlySpan<byte>.Empty);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("Sequence"u8))
            {
                if (!reader.Read()) throw new JsonException("Sequence 值不完整。");
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var seq))
                    sequence = seq;
                else
                    reader.Skip();
            }
            else if (reader.ValueTextEquals("Generation"u8))
            {
                if (!reader.Read()) throw new JsonException("Generation 值不完整。");
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var gen))
                    generation = gen;
                else
                    reader.Skip();
            }
            else if (reader.ValueTextEquals("Inbound"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound 值不完整。");
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    hasInbound = true;
                    ReadInboundMetaFields(ref reader, out inboundId, out inboundHumanDirect);
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("ConsumedInboundId"u8))
            {
                if (!reader.Read()) throw new JsonException("ConsumedInboundId 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    consumedInboundId = reader.GetString();
                else
                    reader.Skip();
            }
            else if (inspectMessage && reader.ValueTextEquals("Message"u8))
            {
                if (!reader.Read()) throw new JsonException("Message 值不完整。");
                if (reader.TokenType == JsonTokenType.StartObject)
                    ReadUserPreviewFields(ref reader, out userRole, out candidateContent, out candidateOrigin, out hasImages);
                else
                    reader.Skip();
            }
            else
            {
                if (!reader.Read()) throw new JsonException("事件字段值不完整。");
                reader.Skip();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new JsonException("事件日志行存在未结束或多余的 JSON 记号。");
        if (!kindNonEmpty || sequence != ++after || generation < 1)
            throw new InvalidDataException("事件日志格式或序号无效；原文件未改动。");

        count++;
        if (hasInbound)
        {
            if (inboundHumanDirect)
            {
                hasHumanMessage = true;
                if (!string.IsNullOrEmpty(inboundId))
                    (humanInboundIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(inboundId);
            }
            else
            {
                hasNonHumanInbound = true;
            }
        }

        if (isMessage)
        {
            messages++;
            if (userRole)
            {
                if (consumedInboundId is not null)
                {
                    if (humanInboundIds?.Contains(consumedInboundId) == true)
                    {
                        hasHumanMessage = true;
                        if (preview is null && candidateContent is not null &&
                            (isPreviewCandidate is null || isPreviewCandidate(candidateContent)))
                        {
                            preview = candidateContent;
                        }
                    }
                    else
                    {
                        hasNonHumanInbound = true;
                    }
                }
                else
                {
                    var isInternalOrigin = candidateOrigin is PureAgentMessage.OriginKernelNote or PureAgentMessage.OriginBackgroundNotification;
                    if (hasImages && !isInternalOrigin)
                        hasHumanMessage = true;
                    if (!isInternalOrigin && candidateContent is not null &&
                        (candidateOrigin is not null || !IsInternalUserNote(candidateContent)) &&
                        (isPreviewCandidate is null || isPreviewCandidate(candidateContent)))
                    {
                        hasHumanMessage = true;
                        preview ??= candidateContent;
                    }
                }
            }
        }
    }

    private static void ReadInboundMetaFields(ref Utf8JsonReader reader, out string? id, out bool humanDirect)
    {
        id = null;
        var isHumanAuthority = false;
        var external = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                humanDirect = isHumanAuthority && !external;
                return;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Inbound 对象格式无效。");

            if (reader.ValueTextEquals("Id"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.Id 值不完整。");
                if (reader.TokenType == JsonTokenType.String) id = reader.GetString();
                else reader.Skip();
            }
            else if (reader.ValueTextEquals("Authority"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.Authority 值不完整。");
                isHumanAuthority = reader.TokenType == JsonTokenType.Number
                    ? reader.TryGetInt32(out var auth) && auth == (int)InboundAuthority.Human
                    : reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("Human"u8);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else if (reader.ValueTextEquals("External"u8))
            {
                if (!reader.Read()) throw new JsonException("Inbound.External 值不完整。");
                if (reader.TokenType == JsonTokenType.True) external = true;
                else if (reader.TokenType == JsonTokenType.False) external = false;
                else reader.Skip();
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Inbound 字段值不完整。");
                reader.Skip();
            }
        }
        throw new JsonException("Inbound 对象未闭合。");
    }

    private static void ReadUserPreviewFields(ref Utf8JsonReader reader, out bool userRole, out string? content,
        out string? origin, out bool hasImages)
    {
        userRole = false;
        content = null;
        origin = null;
        hasImages = false;
        var seenRole = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Message 对象格式无效。");

            if (reader.ValueTextEquals("Role"u8))
            {
                if (!reader.Read()) throw new JsonException("Role 值不完整。");
                seenRole = true;
                userRole = reader.TokenType == JsonTokenType.Number
                    ? reader.TryGetInt32(out var role) && role == (int)PureAgentRole.User
                    : reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("User"u8);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Content"u8))
            {
                if (!reader.Read()) throw new JsonException("Content 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    content = reader.GetString();
                else
                    reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Origin"u8))
            {
                if (!reader.Read()) throw new JsonException("Origin 值不完整。");
                if (reader.TokenType == JsonTokenType.String)
                    origin = reader.GetString();
                else
                    reader.Skip();
            }
            else if ((!seenRole || userRole) && reader.ValueTextEquals("Images"u8))
            {
                if (!reader.Read()) throw new JsonException("Images 值不完整。");
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    if (!reader.Read()) throw new JsonException("Images 数组不完整。");
                    if (reader.TokenType != JsonTokenType.EndArray)
                    {
                        hasImages = true;
                        var depth = 1;
                        while (depth > 0)
                        {
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                reader.Skip();
                            if (!reader.Read()) throw new JsonException("Images 数组未闭合。");
                            if (reader.TokenType == JsonTokenType.EndArray) depth--;
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read()) throw new JsonException("Message 字段值不完整。");
                reader.Skip();
            }
        }
        throw new JsonException("Message 对象未闭合。");
    }

    private static bool IsInternalUserNote(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return true;
        if (PromptSectionEngine.IsKernelNoteContent(content) ||
            content.StartsWith("[预算提示]", StringComparison.Ordinal) ||
            content.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal))
        {
            return true;
        }
        var trimmed = content.AsSpan().TrimStart();
        return trimmed.StartsWith("<background_command_completed", StringComparison.Ordinal);
    }
    private void Persist(KernelEvent entry)
    {
        if (_file is null) return;
        using var span = Diagnostics.PerfTracer.Step("persist.event", "kind", entry.Kind);
        span.Tag("sequence", entry.Sequence);
        PlatformFs.EnsurePrivateDirectory(Path.GetDirectoryName(_file)!);
        // POSIX 语义差异：Linux .NET 中 FileShare.Read 仅映射为 flock(LOCK_SH)，多写者会并发覆写同一偏移。
        // 非 Windows 必须用 FileShare.None（flock(LOCK_EX)）保证与 Windows “单写者互斥”等价，并以 0600 落盘保护会话隐私。
        var openOptions = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            openOptions.UnixCreateMode = PlatformFs.PrivateFileMode;
        using var stream = new FileStream(_file, openOptions);
        if (stream.Length != _length) throw new IOException("另一客户端已追加事件，请重新读取后再试。");
        stream.Position = _length;
        // 写入前先序列化；磁盘写入失败直接报错，不能假装内存里的事件已经持久化。
        var stored = MapImages(entry, image =>
        {
            if (image.FilePath is not { Length: > 0 } path)
            {
                if (string.IsNullOrEmpty(image.Base64Data)) return image;
                var saved = SessionImageStore.Save(_file, image.Base64Data, image.MimeType);
                if (string.IsNullOrEmpty(saved)) return image;
                return image with { Base64Data = "", FilePath = Path.GetFileName(saved) };
            }
            var folder = _file + ".assets"; var leaf = Path.GetFileName(path);
            var target = Path.Combine(folder, leaf);
            if (!File.Exists(target))
            {
                PlatformFs.EnsurePrivateDirectory(folder);
                File.Copy(path, target);
                PlatformFs.EnsurePrivateFileMode(target);
            }
            return image with { Base64Data = "", FilePath = leaf };
        });
        // 先流式序列化到独立 MemoryStream，避免大 generation 事件走 SerializeToUtf8Bytes 时向 ArrayPool<byte>.Shared 永久驻留 LOH 数组；
        // 且序列化异常时不会产生半行落盘。
        using var payload = new MemoryStream(1024);
        JsonSerializer.Serialize(payload, stored, Readable.KernelEvent);
        payload.WriteByte((byte)'\n');
        var segment = payload.TryGetBuffer(out var buffer) ? buffer : new ArraySegment<byte>(payload.ToArray());
        stream.Write(segment);
        stream.Flush(flushToDisk: true);
        span.Tag("bytes", segment.Count);
        _length = stream.Position;
    }

    private static KernelEvent MapImages(KernelEvent e, Func<PureImageAttachment, PureImageAttachment> map)
    {
        PureAgentMessage Message(PureAgentMessage m) => m.Images is { Count: > 0 } images ? m with { Images = images.Select(map).ToArray() } : m;
        PureToolResult Result(PureToolResult r) => r.Images is { Count: > 0 } images ? r with { Images = images.Select(map).ToArray() } : r;
        return e with
        {
            Message = e.Message is { } message ? Message(message) : null,
            Inbound = e.Inbound is { Images.Count: > 0 } input
                ? input with { Images = Array.AsReadOnly(input.Images.Select(map).ToArray()) } : e.Inbound,
            View = e.View?.Select(Message).ToArray(),
            Result = e.Result is { } result ? Result(result) : null,
            Carry = e.Carry is { Open: { } open } carry ? carry with { Open = open.Select(x => MapImages(x, map)).ToArray() } : e.Carry
        };
    }
}

/// <summary>换代记录只决定视图；原始消息、工具原文和已退休的视图仍可按事件序号读取。</summary>
public sealed class ContextRenderer : IContextRenderer
{
    public IReadOnlyList<PureAgentMessage> Render(RenderContext context) => Project(context.Events, applyViews: true);
    public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events) => Project(events, applyViews: true);
    public static List<PureAgentMessage> Transcript(IEnumerable<KernelEvent> events) => Project(events, applyViews: false);

    private static List<PureAgentMessage> Project(IEnumerable<KernelEvent> events, bool applyViews)
    {
        List<PureAgentMessage> messages = [];
        var outcomes = new Dictionary<(string? Batch, string Call), PureToolResult>();
        string? batch = null;
        foreach (var entry in events)
        {
            if (entry.Kind == "result" && entry.Result is { } res)
            {
                // 旧 result 缺 BatchId 时仅关联当前协议组，不把状态和退出码带到复用同一 ID 的下一批。
                var id = !string.IsNullOrEmpty(entry.Call?.Id) ? entry.Call.Id : res.Id;
                if (!string.IsNullOrEmpty(id)) outcomes[(entry.BatchId ?? batch, id)] = res;
            }
            if (applyViews && entry.Kind == "generation" && entry.View is { } replacement)
            {
                messages.Clear();
                batch = null;
                foreach (var item in replacement) Append(item);
            }
            if (entry.Kind == "message" && entry.Message is { } message) Append(message);
        }
        return messages;

        void Append(PureAgentMessage message)
        {
            if (message.Role != PureAgentRole.Tool)
                batch = message is { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } ? message.EntryId : null;
            else if (message.ToolIsError is null && message.ToolCallId is { } id && outcomes.TryGetValue((batch, id), out var result))
                message = message with
                {
                    ToolIsError = !result.Success,
                    ToolCancelled = result.Cancelled ? true : message.ToolCancelled,
                    ToolExitCode = result.ExitCode ?? message.ToolExitCode,
                };
            messages.Add(message);
        }
    }
}
