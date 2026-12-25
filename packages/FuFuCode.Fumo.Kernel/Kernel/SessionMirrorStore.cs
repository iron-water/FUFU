using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>Offline projection only. Image file paths are leaf names relative to AssetsDirectory.</summary>
public sealed record SessionMirror(string HostId, string SessionId, long Cursor,
    IReadOnlyList<KernelEvent> Events, string AssetsDirectory);

/// <summary>
/// F4 export cache. A single manifest publishes immutable event pages and their verified local assets.
/// No kernel log, session registration, replay, approval or tool execution is involved.
/// </summary>
public sealed partial class SessionMirrorStore(string directory)
{
    private const int PageLimit = 200, PageBytes = 7 * 1024 * 1024, ChunkBytes = 1024 * 1024;
    private const int MaxPages = 4096, MaxEvents = 100_000, MaxAssets = 2048;
    private const int MaxAssetBytes = 32 * 1024 * 1024, MaxMirrorBytes = 128 * 1024 * 1024;
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    // Store instances can be short lived. Share the publication lock and invalidate even queued pulls
    // on forget. Never hold the lock across an RPC or wait for a disconnected peer to acknowledge it.
    private sealed class Host
    {
        internal readonly Lock Gate = new();
        internal SemaphoreSlim Epoch = new(1, 1);
    }
    private static readonly ConcurrentDictionary<string, Host> Hosts = new(PlatformFs.PathComparer);

    private sealed class Snapshot(string directory, SessionMirrorIndex index)
    {
        internal readonly SessionMirrorIndex Index = index;
        internal readonly string Folder = Path.Combine(directory, index.Generation);
        internal string Assets => Path.Combine(Folder, "assets");
        internal readonly List<KernelEvent> Events = [];
        internal readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
        internal long Bytes;
        internal long Cursor => Events.Count;
        internal SessionMirror View() => new(Index.HostId, Index.SessionId, Cursor, Events.AsReadOnly(), Assets);
    }

    public async Task<SessionMirror> PullAsync(string hostId, string sessionId,
        Func<string, object, CancellationToken, Task<JsonElement>> request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var (host, path) = Partition(hostId, sessionId);
        SemaphoreSlim epoch;
        lock (host.Gate) epoch = host.Epoch;
        void CheckActive()
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(epoch, Volatile.Read(ref host.Epoch)))
                throw new OperationCanceledException("该宿主的镜像已被清除。");
        }
        async Task<JsonElement> Send(string method, object args)
        {
            CheckActive();
            var response = await request(method, args, ct).ConfigureAwait(false);
            CheckActive();
            return response;
        }
        async Task<Page> Fetch(long after, int limit)
        {
            var raw = await Send("session.events", new { sessionId, after, limit }).ConfigureAwait(false);
            return ParsePage(CheckedBytes(raw, PageBytes), after, limit);
        }
        async Task<bool> Matches(KernelEvent expected)
        {
            var probe = await Fetch(expected.Sequence - 1, 1).ConfigureAwait(false);
            if (probe.Events.Count != 1) return false;
            var type = KernelEventJsonContext.Default.KernelEvent;
            return JsonSerializer.SerializeToUtf8Bytes(expected, type).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(probe.Events[0], type));
        }

        await epoch.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Snapshot? previous;
            lock (host.Gate)
            {
                CheckActive();
                previous = Load(path, hostId, sessionId, ct);
            }
            // F4 has no log identity. Check both ends before trusting a persisted cursor. A shortened
            // or replaced journal gets a fresh generation, preserving the old one until publication.
            var state = previous;
            if (state is { Cursor: > 0 } && (!await Matches(state.Events[0]).ConfigureAwait(false) ||
                (state.Cursor > 1 && !await Matches(state.Events[^1]).ConfigureAwait(false)))) state = null;
            state ??= new Snapshot(path, new(hostId, sessionId, Guid.NewGuid().ToString("N"), [], new()));
            var replacing = !ReferenceEquals(state, previous);
            var continuation = false;
            while (true)
            {
                var page = await Fetch(state.Cursor, PageLimit).ConfigureAwait(false);
                if (page.Events.Count == 0 && !replacing)
                {
                    Require(!continuation, "后续事件页为空。");
                    return state.View();
                }
                Require(state.Index.Pages.Count < MaxPages, "镜像事件页过多。");
                var boundary = state.Events.LastOrDefault();
                AcceptPage(state, page);
                var pending = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var (name, expected) in page.Assets)
                {
                    if (!state.Index.Assets.TryGetValue(name, out var digest))
                    {
                        var bytes = await DownloadAsync(sessionId, name, MaxMirrorBytes - state.Bytes, Send).ConfigureAwait(false);
                        state.Bytes += bytes.Length;
                        digest = Convert.ToHexString(SHA256.HashData(bytes));
                        VerifyImageKey(name, expected, digest, bytes);
                        pending.Add(name, bytes);
                        state.Index.Assets.Add(name, digest);
                    }
                    else CheckDigest(expected, digest);
                }
                // A new journal may also appear between page requests. Never publish a continuation
                // until the peer still reports the preceding tail after the page and its downloads.
                if (boundary is not null)
                    Require(await Matches(boundary).ConfigureAwait(false), "拉取期间远端日志已更换，请重新同步。");
                CheckActive();
                lock (host.Gate)
                {
                    CheckActive();
                    Publish(path, state, page, pending, ct);
                    if (replacing && previous is not null) RemoveOldGeneration(previous.Folder);
                }
                replacing = false;
                if (!page.More) return state.View();
                continuation = true;
            }
        }
        finally { epoch.Release(); }
    }

    public SessionMirror? Read(string hostId, string sessionId)
    {
        var (host, path) = Partition(hostId, sessionId);
        lock (host.Gate) return Load(path, hostId, sessionId, default)?.View();
    }

    public void ForgetHost(string hostId)
    {
        var path = HostPath(hostId);
        var host = Hosts.GetOrAdd(path, static _ => new Host());
        lock (host.Gate)
        {
            Volatile.Write(ref host.Epoch, new SemaphoreSlim(1, 1));
            if (DirectoryReady(path, create: false)) Directory.Delete(path, recursive: true);
        }
    }

    private (Host, string) Partition(string hostId, string sessionId)
    {
        var root = HostPath(hostId);
        if (!IsSessionId(sessionId)) throw new ArgumentException("无效的镜像会话标识。", nameof(sessionId));
        return (Hosts.GetOrAdd(root, static _ => new Host()), Path.Combine(root, Key(sessionId)));
    }

    private static bool IsSessionId(string? value) => value is { Length: > 0 and <= 128 } && value is not ("." or "..") &&
        !value.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.IsWhiteSpace(c));

    private string HostPath(string hostId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        if (hostId.Length > 512 || hostId.Any(char.IsControl)) throw new ArgumentException("无效宿主标识。", nameof(hostId));
        return Path.Combine(_root, "mirror-v1", Key(hostId));
    }

    private static string Key(string value) => Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(value)));

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static void CheckDigest(string? expected, string actual) =>
        Require(expected is null || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase), "镜像附件摘要不匹配。");

    // SessionImageStore.Save keys are the first 24 hex digits of SHA256(base64). For transcoded
    // images AttachmentId can be the source image's digest, not the digest of the wire bytes.
    private static bool HasImageKey(string name) => name.IndexOf('.') == 24 && name.AsSpan(0, 24).IndexOfAnyExcept("0123456789ABCDEF") < 0;

    private static void VerifyImageKey(string name, string? expected, string digest, byte[] bytes)
    {
        if (!HasImageKey(name)) { CheckDigest(expected, digest); return; }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> encoded = stackalloc byte[4096];
        for (var offset = 0; offset < bytes.Length; offset += 3072)
        {
            var part = bytes.AsSpan(offset, Math.Min(3072, bytes.Length - offset));
            System.Buffers.Text.Base64.EncodeToUtf8(part, encoded, out _, out var written);
            hash.AppendData(encoded[..written]);
        }
        Require(Convert.ToHexString(hash.GetHashAndReset()).StartsWith(name[..24], StringComparison.Ordinal), "持久图片内容与叶名不匹配。");
    }

    private static void AcceptPage(Snapshot state, Page page)
    {
        state.Bytes += page.Bytes.Length;
        Require(state.Bytes <= MaxMirrorBytes && state.Events.Count + page.Events.Count <= MaxEvents, "镜像超出容量上限。");
        foreach (var name in page.Assets.Keys)
        {
            var key = name.Normalize();
            if (state.Names.TryGetValue(key, out var known)) Require(known == name, "附件名称在本机有歧义。");
            else state.Names.Add(key, name);
        }
        Require(state.Names.Count <= MaxAssets, "镜像附件过多。");
        state.Events.AddRange(page.Events);
    }

    private sealed record Page(byte[] Bytes, bool More, List<KernelEvent> Events, Dictionary<string, string?> Assets);

    private static byte[] CheckedBytes(JsonElement response, int limit)
    {
        Require(response.ValueKind == JsonValueKind.Object, "导出结果必须是对象。");
        var bytes = JsonMarshal.GetRawUtf8Value(response);
        Require(bytes.Length <= limit, "导出帧过大。");
        return bytes.ToArray();
    }

    private static JsonElement Field(JsonElement value, string name) => value.TryGetProperty(name, out var field)
        ? field : throw new InvalidDataException($"缺少导出字段 {name}。");

    private static long Number(JsonElement value, string name)
    {
        var field = Field(value, name);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) && number >= 0
            ? number : throw new InvalidDataException($"导出字段 {name} 应为非负整数。");
    }

    private static string Leaf(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? Leaf(value.GetString()!) : throw new InvalidDataException("附件名称无效。");

    private static string Leaf(string name)
    {
        Require(name.Length is > 0 and <= 255 && Encoding.UTF8.GetByteCount(name) <= 255 &&
            name[^1] is not (' ' or '.') && !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0,
            "附件必须使用安全的叶名。");
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        Require(stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])), "附件名是设备名。");
        return name;
    }

    private static Page ParsePage(byte[] bytes, long after, int limit)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        Require(root.ValueKind == JsonValueKind.Object && Number(root, "after") == after, "事件页起点不匹配。");
        var more = Field(root, "hasMore");
        var events = Field(root, "events");
        var assets = Field(root, "assets");
        Require(more.ValueKind is JsonValueKind.True or JsonValueKind.False && events.ValueKind == JsonValueKind.Array &&
                events.GetArrayLength() <= limit && assets.ValueKind == JsonValueKind.Array && assets.GetArrayLength() <= MaxAssets,
            "事件页形状或数量无效。");
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in assets.EnumerateArray()) Require(listed.Add(Leaf(item)), "附件清单重复。");
        var page = new Page(bytes, more.GetBoolean(), [], new(StringComparer.Ordinal));
        foreach (var raw in events.EnumerateArray())
        {
            var entry = raw.Deserialize(KernelEventJsonContext.Default.KernelEvent) ?? throw new InvalidDataException("事件不能为空。");
            Require(!string.IsNullOrWhiteSpace(entry.Kind) && entry.Generation > 0 && entry.Sequence == ++after,
                "事件序号、类型或代数无效。");
            Collect(entry.Message?.Images);
            Collect(entry.Result?.Images);
            Collect(entry.Inbound?.Images);
            if (entry.View is not null)
                foreach (var message in entry.View)
                    Collect((message ?? throw new InvalidDataException("视图消息为空。")).Images);
            page.Events.Add(entry);
        }
        Require(Number(root, "next") == after && (!page.More || page.Events.Count > 0), "事件页游标未正确前进。");
        Require(listed.SetEquals(page.Assets.Keys), "附件清单与事件引用不一致。");
        return page;

        void Collect(IReadOnlyList<PureImageAttachment>? images)
        {
            if (images is null) return;
            foreach (var image in images)
            {
                if (image is null) throw new InvalidDataException("附件不能为空。");
                var hash = image.AttachmentId?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true
                    ? image.AttachmentId[7..] : null;
                if (image.FilePath is not { } path)
                {
                    Require(!string.IsNullOrWhiteSpace(image.Base64Data), "缺少内联附件数据。");
                    byte[] data;
                    try { data = Convert.FromBase64String(image.Base64Data); }
                    catch (FormatException error) { throw new InvalidDataException("内联附件编码无效。", error); }
                    CheckDigest(hash, Convert.ToHexString(SHA256.HashData(data)));
                    continue;
                }
                Leaf(path);
                Require(string.IsNullOrEmpty(image.Base64Data) && listed.Contains(path), "附件未列出或同时提供内联内容。");
                if (HasImageKey(path)) hash = null;
                if (page.Assets.TryGetValue(path, out var prior) && prior is not null)
                    CheckDigest(hash, prior);
                else page.Assets[path] = hash;
            }
        }
    }

    private static async Task<byte[]> DownloadAsync(string sessionId, string name, long remaining,
        Func<string, object, Task<JsonElement>> send)
    {
        byte[]? result = null;
        var offset = 0;
        for (var part = 0; part < 256; part++)
        {
            var count = result is null ? ChunkBytes : Math.Min(ChunkBytes, result.Length - offset);
            var response = await send("session.asset", new { sessionId, name, offset, count }).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(CheckedBytes(response, 2 * ChunkBytes), new JsonDocumentOptions { AllowDuplicateProperties = false });
            var chunk = doc.RootElement;
            var total = Number(chunk, "total");
            var next = Number(chunk, "next");
            Require(Leaf(Field(chunk, "name")) == name && Number(chunk, "offset") == offset &&
                    total is > 0 and <= MaxAssetBytes && total <= remaining && (result is null || result.Length == total) &&
                    next > offset && next <= total && next - offset <= count, "附件分片名称、偏移或长度无效。");
            var data = Field(chunk, "data");
            if (data.ValueKind != JsonValueKind.String || !data.TryGetBytesFromBase64(out var decoded) || decoded.Length != next - offset)
                throw new InvalidDataException("附件分片数据不完整。");
            result ??= new byte[(int)total];
            decoded.CopyTo(result, offset);
            offset = (int)next;
            if (offset == total) return result;
        }
        throw new InvalidDataException("附件分片过多。");
    }
}
