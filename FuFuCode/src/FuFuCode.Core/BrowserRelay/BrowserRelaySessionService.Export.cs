using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// 移动协议 F4：以宿主实际会话只读导出内核原始事件与已引用附件。
/// 不 Bind 内核事件日志（Bind 会触发损坏尾行修复写盘）；离线会话直接只读 parse。
/// </summary>
public sealed partial class BrowserRelaySessionService
{
    private const int MaxExportEventsPerBatch = 200;
    private const int MaxExportPayloadBytes = 7 * 1024 * 1024;
    private const int MaxAssetChunkBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static StringComparer ExportPathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison ExportPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record ExportTarget(string SessionFile, string AssetsDirectory, KernelEventLog? LiveLog);

    /// <summary>按游标返回内核原始事件页与当前页引用的可下载资产名。</summary>
    public Task<string> ExportEventsJsonAsync(string sessionId, long after, int limit, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateExportSessionId(sessionId);
            var target = ResolveExportTarget(sessionId);
            return Task.FromResult(BuildExportEventsJson(target, after, limit, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(ct);
        }
        catch (Exception error)
        {
            return Task.FromException<string>(error);
        }
    }

    /// <summary>只读读取当前会话事件已引用的资产分片，返回标准 base64 与下一偏移。</summary>
    public Task<string> ExportAssetJsonAsync(string sessionId, string name, long offset, int count, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateExportSessionId(sessionId);
            var target = ResolveExportTarget(sessionId);
            return Task.FromResult(BuildExportAssetJson(target, name, offset, count, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(ct);
        }
        catch (Exception error)
        {
            return Task.FromException<string>(error);
        }
    }

    private static void ValidateExportSessionId(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 128 || sessionId is "." or ".." ||
            sessionId.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("会话 ID 非法。", nameof(sessionId));
    }

    /// <summary>
    /// 以宿主实际会话 ID 定位本地会话：只读借用活的宿主会话（不触发 Resume/Bind），
    /// 否则仅从元数据索引推导受管会话文件路径。
    /// </summary>
    private ExportTarget ResolveExportTarget(string sessionId)
    {
        PersistentSession? live = null;
        if (HostSessionResolver?.Invoke(sessionId) is { } resolved)
            live = resolved;
        else if (_sessions.TryGetValue(sessionId, out var tracked))
            live = tracked.Session;

        string actualSessionId;
        string projectId;
        KernelEventLog? liveLog = null;
        if (live is not null)
        {
            actualSessionId = live.Session.Id;
            projectId = live.Project.Id;
            if (live.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                liveLog = log;
        }
        else
        {
            var record = _metadata.GetSession(sessionId);
            actualSessionId = record.Id;
            projectId = record.ProjectId;
        }

        ValidateExportSessionId(projectId);
        if (!string.Equals(actualSessionId, sessionId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("宿主会话与请求不匹配。");

        var fumoDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.Combine(_layout.ProjectSessionsDirectory(projectId), "fumo")));
        if (!AppDataLayout.IsUnderDirectory(fumoDirectory, _layout.SessionsDirectory))
            throw new UnauthorizedAccessException("会话目录不在受管数据目录内。");
        var sessionFile = Path.GetFullPath(NativeSessionFactory.SessionFilePath(_layout, projectId, actualSessionId));
        if (!AppDataLayout.IsUnderDirectory(sessionFile, fumoDirectory) ||
            !string.Equals(Path.GetDirectoryName(sessionFile), fumoDirectory, ExportPathComparison) ||
            !string.Equals(Path.GetFileName(sessionFile), actualSessionId + ".jsonl", ExportPathComparison))
            throw new UnauthorizedAccessException("会话文件不在受管会话目录内。");
        var assetsDirectory = Path.GetFullPath(sessionFile + ".assets");
        if (!AppDataLayout.IsUnderDirectory(assetsDirectory, fumoDirectory))
            throw new UnauthorizedAccessException("会话资产目录不在会话目录内。");
        return new ExportTarget(sessionFile, assetsDirectory, liveLog);
    }

    /// <summary>
    /// 对已落盘的会话统一读取持久化事件。活会话的内存记录可能仍有原始路径或内嵌图片，
    /// 只有持久化事件里的叶名能与 .assets 文件逐一对应。纯内存会话保留 ReadFull。
    /// 绝不 new KernelEventLog().Bind(...)：Bind/Refresh 会修复或改写损坏日志。
    /// </summary>
    private IReadOnlyList<KernelEvent> ReadExportEvents(ExportTarget target, long after, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cursor = Math.Max(0, after);
        EnsureNoExportReparsePoints(target.SessionFile, _layout.SessionsDirectory);
        if (!File.Exists(target.SessionFile))
            return target.LiveLog?.ReadFull(cursor) ?? Array.Empty<KernelEvent>();
        using var file = new FileStream(target.SessionFile, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        using var buffered = new BufferedStream(file, 64 * 1024);
        // BufferedStream 不是 FileStream：Parse 因此不会把盘上的相对叶名改写成宿主绝对路径。
        var parsed = KernelEventLog.Parse(buffered);
        if (cursor >= parsed.Count)
            return Array.Empty<KernelEvent>();
        return parsed.Skip((int)cursor).ToArray();
    }

    private string BuildExportEventsJson(ExportTarget target, long requestedAfter, int requestedLimit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestedAfter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedLimit);
        var after = requestedAfter;
        var limit = Math.Min(requestedLimit, MaxExportEventsPerBatch);
        var remaining = ReadExportEvents(target, after, ct);
        if (remaining.Count == 0)
            return JsonSerializer.Serialize(new
            {
                after,
                next = after,
                hasMore = false,
                events = Array.Empty<KernelEvent>(),
                assets = Array.Empty<string>(),
            }, ExportJsonOptions);

        var selected = new List<KernelEvent>(Math.Min(limit, remaining.Count));
        long usedBytes = 0;
        foreach (var raw in remaining)
        {
            if (selected.Count >= limit) break;
            ct.ThrowIfCancellationRequested();
            var clean = SanitizeExportEvent(raw, target.AssetsDirectory);
            var size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(clean, ExportJsonOptions)) + 2;
            if (selected.Count > 0 && usedBytes + size > MaxExportPayloadBytes - 64 * 1024) break;
            if (selected.Count == 0 && size > MaxExportPayloadBytes - 64 * 1024)
                throw new InvalidOperationException("单个会话事件超过移动导出帧大小上限。");
            selected.Add(clean);
            usedBytes += size;
        }

        var hasMore = selected.Count < remaining.Count;
        var next = selected[^1].Sequence;
        var assets = CollectExportAssets(target, selected);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var json = JsonSerializer.Serialize(new { after, next, hasMore, events = selected, assets }, ExportJsonOptions);
            if (Encoding.UTF8.GetByteCount(json) <= MaxExportPayloadBytes)
                return json;
            if (selected.Count <= 1)
                throw new InvalidOperationException("移动导出响应超过帧大小上限。");
            selected.RemoveAt(selected.Count - 1);
            hasMore = true;
            next = selected[^1].Sequence;
            assets = CollectExportAssets(target, selected);
        }
    }

    private string BuildExportAssetJson(ExportTarget target, string name, long offset, int count, CancellationToken ct)
    {
        if (!IsValidExportLeaf(name))
            throw new ArgumentException("资产名必须是相对叶名。", nameof(name));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        ct.ThrowIfCancellationRequested();

        var allowed = new HashSet<string>(ExportPathComparer);
        foreach (var entry in ReadExportEvents(target, 0, ct))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var leaf in ExportEventAssetLeaves(entry, target.AssetsDirectory))
                allowed.Add(leaf);
        }
        if (!allowed.Contains(name))
            throw new UnauthorizedAccessException("该资产未被当前会话事件引用。");

        if (!Directory.Exists(target.AssetsDirectory))
            throw new FileNotFoundException("会话资产目录不存在。");
        var assetsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.AssetsDirectory));
        var candidate = Path.GetFullPath(Path.Combine(assetsDirectory, name));
        if (!string.Equals(Path.GetDirectoryName(candidate), assetsDirectory, ExportPathComparison))
            throw new ArgumentException("资产路径非法。", nameof(name));
        EnsureNoExportReparsePoints(candidate, _layout.SessionsDirectory);
        if (!File.Exists(candidate))
            throw new FileNotFoundException("资产不存在。");

        using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
        var total = stream.Length;
        if (offset > total)
            throw new ArgumentOutOfRangeException(nameof(offset));
        var take = (int)Math.Min(Math.Min((long)count, MaxAssetChunkBytes), total - offset);
        string data;
        if (take == 0) data = string.Empty;
        else
        {
            var buffer = new byte[take];
            stream.Position = offset;
            stream.ReadExactly(buffer);
            data = Convert.ToBase64String(buffer);
        }
        return JsonSerializer.Serialize(new { name, offset, total, data, next = offset + take }, ExportJsonOptions);
    }

    private string[] CollectExportAssets(ExportTarget target, IReadOnlyList<KernelEvent> events)
    {
        var seen = new HashSet<string>(ExportPathComparer);
        var names = new List<string>();
        foreach (var entry in events)
            foreach (var leaf in ExportEventAssetLeaves(entry, target.AssetsDirectory))
                if (!seen.Contains(leaf) && IsAvailableExportAsset(target, leaf))
                {
                    seen.Add(leaf);
                    names.Add(leaf);
                }
        return names.ToArray();
    }

    private bool IsAvailableExportAsset(ExportTarget target, string leaf)
    {
        if (!IsValidExportLeaf(leaf) || !Directory.Exists(target.AssetsDirectory))
            return false;
        var assetsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.AssetsDirectory));
        var candidate = Path.GetFullPath(Path.Combine(assetsDirectory, leaf));
        if (!string.Equals(Path.GetDirectoryName(candidate), assetsDirectory, ExportPathComparison))
            return false;
        try
        {
            if (!File.Exists(candidate)) return false;
            EnsureNoExportReparsePoints(candidate, _layout.SessionsDirectory);
            var attributes = File.GetAttributes(candidate);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            return new FileInfo(candidate).LinkTarget is null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static IEnumerable<string> ExportEventAssetLeaves(KernelEvent entry, string assetsDirectory)
    {
        foreach (var leaf in ImageAssetLeaves(entry.Message?.Images, assetsDirectory)) yield return leaf;
        foreach (var leaf in ImageAssetLeaves(entry.Result?.Images, assetsDirectory)) yield return leaf;
        foreach (var leaf in ImageAssetLeaves(entry.Inbound?.Images, assetsDirectory)) yield return leaf;
        if (entry.View is not { } view) yield break;
        foreach (var message in view)
            foreach (var leaf in ImageAssetLeaves(message.Images, assetsDirectory))
                yield return leaf;
    }

    private static IEnumerable<string> ImageAssetLeaves(IReadOnlyList<PureImageAttachment>? images, string assetsDirectory)
    {
        if (images is null) yield break;
        foreach (var image in images)
            if (image.FilePath is { Length: > 0 } path && NormalizeExportEventLeaf(path, assetsDirectory) is { } leaf)
                yield return leaf;
    }

    private static KernelEvent SanitizeExportEvent(KernelEvent entry, string assetsDirectory)
    {
        var message = entry.Message;
        if (message is { Images: { Count: > 0 } messageImages })
            message = message with { Images = SanitizeExportImages(messageImages, assetsDirectory) };
        var result = entry.Result;
        if (result is { Images: { Count: > 0 } resultImages })
            result = result with { Images = SanitizeExportImages(resultImages, assetsDirectory) };
        var inbound = entry.Inbound;
        if (inbound is { Images: { Count: > 0 } inboundImages })
            inbound = inbound with { Images = SanitizeExportImages(inboundImages, assetsDirectory) };
        var view = entry.View;
        if (view is not null)
            view = view.Select(item =>
            {
                var sanitized = item;
                if (sanitized.Images is { Count: > 0 } viewImages)
                    sanitized = sanitized with { Images = SanitizeExportImages(viewImages, assetsDirectory) };
                return sanitized;
            }).ToArray();
        return entry with { Message = message, Result = result, Inbound = inbound, View = view };
    }

    private static IReadOnlyList<PureImageAttachment> SanitizeExportImages(
        IReadOnlyList<PureImageAttachment> images, string assetsDirectory)
    {
        var mapped = new PureImageAttachment[images.Count];
        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            if (image.FilePath is null)
            {
                mapped[i] = image;
                continue;
            }
            var leaf = NormalizeExportEventLeaf(image.FilePath, assetsDirectory);
            mapped[i] = string.Equals(leaf, image.FilePath, StringComparison.Ordinal)
                ? image
                : image with { FilePath = leaf };
        }
        return mapped;
    }

    /// <summary>事件的 FilePath 只输出相对叶名；会话资产目录外的绝对路径一律剥离为空。</summary>
    private static string? NormalizeExportEventLeaf(string path, string assetsDirectory)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024 || path.Any(char.IsControl))
            return null;
        if (!path.Contains('/') && !path.Contains('\\'))
            return IsValidExportLeaf(path) ? path : null;
        if (!Path.IsPathRooted(path))
            return null;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(assetsDirectory));
        if (!string.Equals(Path.GetDirectoryName(full), directory, ExportPathComparison))
            return null;
        var leaf = Path.GetFileName(full);
        return IsValidExportLeaf(leaf) ? leaf : null;
    }

    private static bool IsValidExportLeaf(string name)
    {
        if (name.Length is 0 or > 255 || name is "." or "..") return false;
        if (name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl)) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (name[^1] is ' ' or '.') return false;
        var dot = name.IndexOf('.');
        var stem = dot >= 0 ? name[..dot] : name;
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(stem.Length == 4 &&
                 (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                  stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                 stem[3] is >= '1' and <= '9');
    }

    /// <summary>拒绝路径上的符号链接、junction 与重解析点（含资产目录本身）。</summary>
    private static void EnsureNoExportReparsePoints(string path, string rootDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var current = Path.GetFullPath(path);
        while (true)
        {
            if (File.Exists(current))
            {
                var info = new FileInfo(current);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                    throw new UnauthorizedAccessException("不允许访问符号链接或重解析点。");
            }
            else if (Directory.Exists(current))
            {
                var info = new DirectoryInfo(current);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                    throw new UnauthorizedAccessException("不允许访问符号链接或重解析点。");
            }
            if (string.Equals(current, root, ExportPathComparison))
                break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, ExportPathComparison))
                break;
            if (!string.Equals(parent, root, ExportPathComparison) && !AppDataLayout.IsUnderDirectory(parent, root))
                throw new UnauthorizedAccessException("路径不在受管会话目录内。");
            current = parent;
        }
    }
}
