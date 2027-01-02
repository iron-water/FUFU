using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using Fumo.Kernel;

namespace FuFuCode.Imports;

/// <summary>导入保真档位。</summary>
public enum ImportFidelityMode
{
    /// <summary>双层保真：事件日志完整留存思考、工具轨迹与图片，供 UI 回放与模型 recall；同时为模型生成协议安全的首代视图与隔离尾注。</summary>
    Standard,
    /// <summary>轻量纯对话：仅保留人机正文、图片与单行工具摘要。</summary>
    TranscriptOnly,
}

/// <summary>已导入源会话发生变更或重复导入时的冲突处理策略。</summary>
public enum ImportConflictPolicy
{
    /// <summary>默认幂等跳过（已有映射一律不动）。</summary>
    Skip,
    /// <summary>当外部源有更新且本机会话尚未续聊时原地原子刷新；若本机已续聊分叉仍拒绝覆盖。</summary>
    Update,
    /// <summary>无论是否存在映射均另存为一条新的独立会话。</summary>
    Duplicate,
}

/// <summary>外部候选与本机索引对账后的同步状态。</summary>
public static class ImportSyncStatuses
{
    public const string New = "new";
    public const string Unchanged = "unchanged";
    public const string Updatable = "updatable";
    public const string Diverged = "diverged";
}

/// <summary>导入规范化后的图片载荷（尚未外置到目标会话 .assets/）。</summary>
public sealed record ImportedImage(
    byte[]? Bytes,
    string? Base64Data,
    string MimeType,
    string? SourceFilePath = null,
    string? Label = null);

/// <summary>导入规范化后的外部工具调用及其配对结果。</summary>
public sealed record ImportedToolCall(
    string CallId,
    string RawName,
    string ArgumentsJson,
    string? ResultText = null,
    bool IsError = false,
    bool Cancelled = false,
    int? ExitCode = null,
    IReadOnlyList<ImportedImage>? ResultImages = null);

/// <summary>统一中间表示（IR）中的单条轮次。</summary>
public sealed record ImportedTurnItem(
    PureAgentRole Role,
    string Content,
    string? ReasoningContent = null,
    IReadOnlyList<ImportedToolCall>? ToolCalls = null,
    IReadOnlyList<ImportedImage>? Images = null,
    PureUsage? Usage = null,
    DateTimeOffset? Timestamp = null,
    bool IsCompactionSummary = false);

/// <summary>单条外部会话的来源与定位信息。</summary>
public sealed record ImportedSessionOrigin(
    string SourceId,
    string SourceDisplayName,
    string SourceBadge,
    string ExternalId,
    string BranchId,
    string SourcePath,
    string SourceFingerprint,
    string? OriginalWorkspace,
    string? SourceModel,
    string? Title,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? UpdatedUtc,
    long SizeBytes,
    bool IsSubagent);

/// <summary>扫描阶段产出的轻量候选（不要求全量解析整份大日志）。</summary>
public sealed record ImportedSessionCandidate(
    string SourceId,
    string SourceDisplayName,
    string SourceBadge,
    string ExternalId,
    string BranchId,
    string SourcePath,
    string SourceFingerprint,
    string? Title,
    string? OriginalWorkspace,
    string? SourceModel,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? UpdatedUtc,
    int MessageCountEstimate,
    long SizeBytes,
    bool IsSubagent,
    string? AuxiliaryPath = null);

/// <summary>完整只读解析产出的统一会话文档。</summary>
public sealed record ImportedSessionDocument(
    ImportedSessionOrigin Origin,
    IReadOnlyList<ImportedTurnItem> Turns,
    IReadOnlyList<string> Warnings)
{
    public string? FirstUserText => Turns
        .FirstOrDefault(t => t.Role == PureAgentRole.User && !t.IsCompactionSummary && !string.IsNullOrWhiteSpace(t.Content))
        ?.Content;
}

/// <summary>源扫描上下文。</summary>
public sealed record ImportDiscoveryContext(
    AppDataLayout TargetLayout,
    IReadOnlyList<string>? ExplicitRoots,
    bool IncludeSubagents);

/// <summary>外部 Agent 会话源适配器契约（纯只读，绝不改动源文件）。</summary>
public interface ISessionImportSource
{
    string SourceId { get; }
    string DisplayName { get; }
    string Badge { get; }
    string Description { get; }
    IReadOnlyList<string> Aliases { get; }

    /// <summary>返回该源在本机上的默认数据根目录列表（不要求全部存在）。</summary>
    IReadOnlyList<string> DefaultRoots(AppDataLayout targetLayout);

    /// <summary>给定显式 --from 文件或目录时，判断是否可能属于本源格式。</summary>
    bool CanSniffPath(string path);

    /// <summary>发现外部会话候选（轻量头尾扫描，禁止全量读大文件进内存）。</summary>
    IEnumerable<ImportedSessionCandidate> Discover(ImportDiscoveryContext context, CancellationToken cancellationToken = default);

    /// <summary>只读解析单条外部会话为统一 IR。</summary>
    ImportedSessionDocument Parse(ImportedSessionCandidate candidate, CancellationToken cancellationToken = default);
}

internal static class ImportHelpers
{
    public const int MaxSingleImageBytes = 20 * 1024 * 1024;
    public const int MaxSessionImageBytes = 64 * 1024 * 1024;
    public const int MaxToolSummaryChars = 160;
    public const int MaxNameChars = 72;

    private static readonly string[] ToolSummaryKeys =
    [
        "command", "cmd", "file_path", "filePath", "path", "target_file", "pattern",
        "query", "url", "description", "prompt", "notebook_path", "workdir", "directory",
    ];

    public static ImportFidelityMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ImportFidelityMode.Standard;
        return raw.Trim().ToLowerInvariant() switch
        {
            "standard" or "full" or "dual" => ImportFidelityMode.Standard,
            "transcript-only" or "transcript" or "lite" or "light" => ImportFidelityMode.TranscriptOnly,
            _ => throw new ArgumentException($"不支持的导入模式：{raw}（可选：standard、transcript-only）。"),
        };
    }

    public static string FormatMode(ImportFidelityMode mode) => mode switch
    {
        ImportFidelityMode.Standard => "standard",
        ImportFidelityMode.TranscriptOnly => "transcript-only",
        _ => "standard",
    };

    public static ImportConflictPolicy ParseConflictPolicy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ImportConflictPolicy.Skip;
        return raw.Trim().ToLowerInvariant() switch
        {
            "skip" => ImportConflictPolicy.Skip,
            "update" or "sync" or "refresh" => ImportConflictPolicy.Update,
            "duplicate" or "new" or "copy" => ImportConflictPolicy.Duplicate,
            _ => throw new ArgumentException($"不支持的冲突策略：{raw}（可选：skip、update、duplicate）。"),
        };
    }

    public static string FormatConflictPolicy(ImportConflictPolicy policy) => policy switch
    {
        ImportConflictPolicy.Skip => "skip",
        ImportConflictPolicy.Update => "update",
        ImportConflictPolicy.Duplicate => "duplicate",
        _ => "skip",
    };

    /// <summary>打开支持共享读写的只读流；对 .zst 自动透明套用 .NET 11 原生 ZstandardStream。</summary>
    public static Stream OpenReadStream(string path, out bool isCompressed)
    {
        isCompressed = path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        if (!isCompressed) return file;
        try
        {
            return new ZstandardStream(file, CompressionMode.Decompress, leaveOpen: false);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>计算轻量内容指纹（文件长度 + 修改时间 + 尾 4 KiB 哈希），O(1) 判定外部源是否新增了回合。</summary>
    public static string ComputeFileFingerprint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "missing";
            Span<byte> tail = stackalloc byte[4096];
            var read = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length > 0)
                {
                    var take = (int)Math.Min(tail.Length, fs.Length);
                    fs.Position = fs.Length - take;
                    while (read < take)
                    {
                        var n = fs.Read(tail.Slice(read, take - read));
                        if (n <= 0) break;
                        read += n;
                    }
                }
            }
            var hash = Convert.ToHexString(SHA256.HashData(tail[..read]))[..16].ToLowerInvariant();
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{hash}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }

    /// <summary>仅读取文本文件头尾窗口行（用于快速扫描，不将几十 MB JSONL 全量读入内存）。</summary>
    public static (List<string> HeadLines, List<string> TailLines, long FileBytes) ReadHeadTailLines(
        string path,
        int maxHeadBytes = 64 * 1024,
        int maxTailBytes = 64 * 1024,
        int maxLinesPerEnd = 80)
    {
        var head = new List<string>();
        var tail = new List<string>();
        var info = new FileInfo(path);
        var length = info.Exists ? info.Length : 0L;

        if (path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
        {
            // 压缩流不支持 seek，顺读前 maxLinesPerEnd 行 + 环形保留末 maxLinesPerEnd 行。
            var ring = new Queue<string>(maxLinesPerEnd);
            using var stream = OpenReadStream(path, out _);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 32 * 1024);
            long approxRead = 0;
            while (reader.ReadLine() is { } line)
            {
                approxRead += line.Length + 1;
                if (head.Count < maxLinesPerEnd && approxRead <= maxHeadBytes * 2L)
                    head.Add(line);
                if (ring.Count == maxLinesPerEnd) ring.Dequeue();
                ring.Enqueue(line);
            }
            tail.AddRange(ring);
            return (head, tail, length);
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32 * 1024);
        var headSize = (int)Math.Min(maxHeadBytes, fs.Length);
        if (headSize > 0)
        {
            var buf = ArrayPool<byte>.Shared.Rent(headSize);
            try
            {
                var got = ReadUpTo(fs, buf, headSize);
                SplitLines(Encoding.UTF8.GetString(buf, 0, got), head, maxLinesPerEnd, dropFirstPartial: false,
                    dropLastPartial: got < fs.Length);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }

        if (fs.Length > maxHeadBytes)
        {
            var tailSize = (int)Math.Min(maxTailBytes, fs.Length);
            fs.Position = fs.Length - tailSize;
            var buf = ArrayPool<byte>.Shared.Rent(tailSize);
            try
            {
                var got = ReadUpTo(fs, buf, tailSize);
                var allTail = new List<string>();
                SplitLines(Encoding.UTF8.GetString(buf, 0, got), allTail, int.MaxValue,
                    dropFirstPartial: fs.Length > tailSize, dropLastPartial: false);
                if (allTail.Count > maxLinesPerEnd)
                    tail.AddRange(allTail.GetRange(allTail.Count - maxLinesPerEnd, maxLinesPerEnd));
                else
                    tail.AddRange(allTail);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }

        return (head, tail, length);
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = stream.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static void SplitLines(string text, List<string> target, int maxCount, bool dropFirstPartial, bool dropLastPartial)
    {
        var span = text.AsSpan();
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];
        var first = true;
        while (span.Length > 0 && target.Count < maxCount)
        {
            var nl = span.IndexOf('\n');
            ReadOnlySpan<char> line;
            var hasNewline = nl >= 0;
            if (hasNewline)
            {
                line = span[..nl];
                span = span[(nl + 1)..];
            }
            else
            {
                line = span;
                span = ReadOnlySpan<char>.Empty;
            }
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            if (first && dropFirstPartial) { first = false; continue; }
            first = false;
            if (!hasNewline && dropLastPartial) break;
            if (line.Length > 0) target.Add(line.ToString());
        }
    }

    public static bool IsUnder(string path, string scope)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
            return full.Equals(root, comparison) ||
                   full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>上级目录也算相关（伞目录会话服务于子仓），但盘根不算。</summary>
    public static bool IsAncestorOf(string path, string scope)
    {
        if (!IsUnder(scope, path)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Path.GetPathRoot(full) != full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool MatchesScope(string? originalWorkspace, string? scopePath)
    {
        if (string.IsNullOrWhiteSpace(scopePath)) return true;
        if (string.IsNullOrWhiteSpace(originalWorkspace)) return false;
        return IsUnder(originalWorkspace, scopePath) || IsAncestorOf(originalWorkspace, scopePath);
    }

    /// <summary>将消失的临时 worktree/子目录向上折叠到最近的现存项目祖先（绝不折叠到盘根）。</summary>
    public static (string Path, string? FoldedFrom)? ResolveExistingWorkspace(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var original = full;
        while (!Directory.Exists(full))
        {
            var parent = Directory.GetParent(full);
            if (parent is null) return null;
            full = Path.TrimEndingDirectorySeparator(parent.FullName);
            if (Path.GetPathRoot(full) == full) return null;
        }
        return (full, string.Equals(full, original, PlatformFs.PathComparison) ? null : original);
    }

    public static string SanitizeName(string? raw, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (single.Contains("  ", StringComparison.Ordinal))
            single = single.Replace("  ", " ", StringComparison.Ordinal);
        if (single.Length == 0) single = fallback;
        return single.Length > MaxNameChars ? single[..MaxNameChars] + "…" : single;
    }

    public static string SummarizeToolArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return SummarizeJsonElement(doc.RootElement);
        }
        catch (JsonException)
        {
            var single = argumentsJson.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return single.Length > MaxToolSummaryChars ? single[..MaxToolSummaryChars] + "…" : single;
        }
    }

    public static string SummarizeJsonElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var s = (element.GetString() ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return s.Length > MaxToolSummaryChars ? s[..MaxToolSummaryChars] + "…" : s;
        }
        if (element.ValueKind != JsonValueKind.Object) return "";

        string? candidate = null;
        foreach (var key in ToolSummaryKeys)
        {
            if (element.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
            {
                candidate = val.GetString();
                if (!string.IsNullOrWhiteSpace(candidate)) break;
            }
        }
        if (string.IsNullOrWhiteSpace(candidate))
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    candidate = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(candidate)) break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(candidate)) return "";
        var single = candidate.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > MaxToolSummaryChars ? single[..MaxToolSummaryChars] + "…" : single;
    }

    public static string? TrySniffImageMime(ReadOnlySpan<byte> bytes, string? declaredMime = null)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8' &&
            (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
            return "image/gif";
        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";
        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return "image/bmp";
        if (declaredMime is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp")
            return declaredMime;
        return null;
    }

    public static ImportedImage? TryParseDataUrlImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        var comma = url.IndexOf(',');
        if (comma <= 5) return null;
        var meta = url[5..comma];
        var isBase64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        if (!isBase64) return null;
        var mime = meta[..^7].Trim().ToLowerInvariant();
        if (mime is not ("image/png" or "image/jpeg" or "image/jpg" or "image/gif" or "image/webp" or "image/bmp"))
            return null;
        if (mime == "image/jpg") mime = "image/jpeg";
        var b64 = url[(comma + 1)..].Trim();
        return b64.Length == 0 ? null : new ImportedImage(null, b64, mime);
    }

    public static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    public static long? GetInt64(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n)) return n;
        if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    public static bool? GetBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    public static DateTimeOffset? ParseTimestamp(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(val.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto;
        if (val.ValueKind == JsonValueKind.Number)
        {
            if (val.TryGetInt64(out var n))
                return n > 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n);
            if (val.TryGetDouble(out var d) && d > 0)
                return d > 100_000_000_000d
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)d)
                    : DateTimeOffset.FromUnixTimeMilliseconds((long)(d * 1000d));
        }
        return null;
    }

    public static void TrackTime(DateTimeOffset? value, ref DateTimeOffset? started, ref DateTimeOffset? updated)
    {
        if (value is not { } ts) return;
        if (started is null || ts < started) started = ts;
        if (updated is null || ts > updated) updated = ts;
    }

    public static string StableExternalHashId(string sourcePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(sourcePath)));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    public static string NormalizeExternalId(string? candidate, string fallbackPath)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length is >= 2 and <= 128 && !trimmed.Any(char.IsControl))
                return trimmed;
        }
        return StableExternalHashId(fallbackPath);
    }

    /// <summary>生成安全的 FuFuCode 会话 ID：不依赖外部文件名合法性，保证多源零冲突。</summary>
    public static string CreateFreshSessionId() => Guid.NewGuid().ToString("N");
}
