using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 会话图片附件的外部存储。
///
/// 之前图片以 base64 直接写进会话 JSON：实测一个会话 20.1 MB 里约 19 MB 是两张图，
/// 而长回合每 5 秒节流落盘一次，等于每 5 秒重写 20 MB。这里把字节挪到
/// <c>&lt;会话文件&gt;.assets/</c> 下，会话 JSON 只留引用，读取时按路径回取。
/// </summary>
public static class SessionImageStore
{
    private const long MiB = 1024L * 1024L;
    private sealed record CacheEntry(string Path, string Base64, long EstimatedBytes);

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> CacheIndex = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<CacheEntry> CacheLru = new();
    private static long _cachedBytes;
    private static long? _budgetOverrideForTests;

    internal static int CachedCount { get { lock (CacheGate) return CacheIndex.Count; } }
    internal static long CachedBytes { get { lock (CacheGate) return _cachedBytes; } }

    internal static void ResetCacheForTests(long? budgetBytesOverride = null)
    {
        lock (CacheGate)
        {
            CacheIndex.Clear();
            CacheLru.Clear();
            _cachedBytes = 0;
            _budgetOverrideForTests = budgetBytesOverride;
        }
    }

    internal static bool IsCachedForTests(string path)
    {
        lock (CacheGate) return CacheIndex.ContainsKey(path);
    }

    internal static long ComputeAdaptiveBudgetBytes()
    {
        if (_budgetOverrideForTests is { } forced) return Math.Max(1, forced);
        var info = GC.GetGCMemoryInfo();
        return ComputeAdaptiveBudgetBytes(
            info.TotalAvailableMemoryBytes,
            info.MemoryLoadBytes,
            info.HighMemoryLoadThresholdBytes);
    }

    internal static long ComputeAdaptiveBudgetBytes(long totalAvailableBytes, long memoryLoadBytes, long highLoadThresholdBytes)
    {
        var baseBudget = totalAvailableBytes > 0
            ? Math.Clamp((long)(totalAvailableBytes * 0.015), 16 * MiB, 256 * MiB)
            : 32 * MiB;
        if (memoryLoadBytes <= 0) return baseBudget;
        var denom = highLoadThresholdBytes > 0 ? highLoadThresholdBytes : totalAvailableBytes;
        if (denom <= 0) return baseBudget;
        var ratio = (double)memoryLoadBytes / denom;
        if (ratio >= 0.82) return Math.Max(8 * MiB, baseBudget / 4);
        if (ratio >= 0.65) return Math.Max(12 * MiB, baseBudget / 2);
        return baseBudget;
    }

    /// <summary>把图片字节落盘并返回引用路径；<paramref name="sessionFilePath"/> 为空时返回 null（无持久化会话内联即可）。</summary>
    public static string? Save(string? sessionFilePath, string base64, string mimeType)
    {
        if (string.IsNullOrEmpty(sessionFilePath) || string.IsNullOrEmpty(base64)) return null;
        try
        {
            var directory = sessionFilePath + ".assets";
            Directory.CreateDirectory(directory);
            var extension = ExtensionFor(mimeType);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(base64)))[..24];
            var path = Path.Combine(directory, key + extension);
            if (!File.Exists(path))
            {
                var bytes = Convert.FromBase64String(base64);
                var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    try
                    {
                        File.Move(temp, path, overwrite: true);
                    }
                    catch (Exception) when (IsCompleteExistingFile(path, bytes.Length))
                    {
                        // 同一内容哈希的并发写入方已先完成原子落盘，直接复用已落盘文件。
                    }
                }
                finally
                {
                    if (File.Exists(temp)) try { File.Delete(temp); } catch { }
                }
            }
            return path;
        }
        catch
        {
            // 存不下就退回内联：正确性优先于体积。
            return null;
        }
    }

    private static bool IsCompleteExistingFile(string path, int expectedLength)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expectedLength;
        }
        catch { return false; }
    }

    /// <summary>取回图片字节：优先命中字节预算 LRU 缓存，其次读盘；文件缺失时返回 null。</summary>
    public static string? Resolve(PureImageAttachment image)
    {
        if (!string.IsNullOrEmpty(image.Base64Data)) return image.Base64Data;
        if (image.FilePath is not { Length: > 0 } path) return null;
        lock (CacheGate)
        {
            if (CacheIndex.TryGetValue(path, out var hit))
            {
                CacheLru.Remove(hit);
                CacheLru.AddFirst(hit);
                return hit.Value.Base64;
            }
        }
        try
        {
            if (!File.Exists(path)) return null;
            var data = Convert.ToBase64String(File.ReadAllBytes(path));
            var entryBytes = Math.Max(64L, (long)data.Length * sizeof(char));
            var budget = ComputeAdaptiveBudgetBytes();
            if (entryBytes <= budget)
            {
                lock (CacheGate)
                {
                    if (CacheIndex.TryGetValue(path, out var existing))
                    {
                        _cachedBytes -= existing.Value.EstimatedBytes;
                        CacheLru.Remove(existing);
                        CacheIndex.Remove(path);
                    }
                    var node = new LinkedListNode<CacheEntry>(new CacheEntry(path, data, entryBytes));
                    CacheLru.AddFirst(node);
                    CacheIndex[path] = node;
                    _cachedBytes += entryBytes;
                    while (_cachedBytes > budget && CacheLru.Last is { } oldest && !ReferenceEquals(oldest, node))
                    {
                        CacheLru.RemoveLast();
                        CacheIndex.Remove(oldest.Value.Path);
                        _cachedBytes -= oldest.Value.EstimatedBytes;
                    }
                }
            }
            return data;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 落盘成功后补上引用路径。内存里继续保留 base64：本轮请求不必回读磁盘；
    /// 会话 JSON 由 <c>WithoutInlineImages</c> 在序列化时剥离字节，只留引用。
    /// </summary>
    public static PureImageAttachment Externalize(this PureImageAttachment image, string? sessionFilePath)
    {
        if (image.FilePath is { Length: > 0 }) return image;
        var path = Save(sessionFilePath, image.Base64Data, image.MimeType);
        return path is null ? image : image with { FilePath = path };
    }

    private static string ExtensionFor(string mimeType) => mimeType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/bmp" => ".bmp",
        _ => ".img",
    };
}
