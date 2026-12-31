using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fumo.Coding;

public abstract partial class CodingToolSet
{
    private const int WriteFileMaxResultChars = 100 * 1024;
    internal const int WriteFileFullInspectBytes = 16 * 1024 * 1024;
    private const int WriteFileSampleBytes = 256 * 1024;
    internal const int MaxWriteDiffPreviewChars = 24 * 1024;
    private const int MaxEditableFileBytes = int.MaxValue;

    internal static readonly UTF8Encoding Utf8NoBom = TextFileEncoding.Utf8NoBom;

    private static readonly CodingPrimitive WriteFile = new(new(new("write_file",
            "新建、覆盖或追加写入文件（自动建父目录），支持单文件或批量 files[]。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "[单文件] 目标路径（支持 file_path 别名）" },
                    "content": { "type": "string", "description": "[单文件] 完整内容（或 append=true 时追加内容）" },
                    "append": { "type": "boolean", "description": "[单文件] true 追加到末尾，默认 false 覆盖" },
                    "files": {
                        "type": "array",
                        "description": "[批量] 多文件写入（与 path/content 二选一）",
                        "items": {
                            "type": "object",
                            "properties": {
                                "path": { "type": "string", "description": "目标路径（支持 file_path）" },
                                "content": { "type": "string", "description": "文件内容" },
                                "append": { "type": "boolean", "description": "true 追加，默认 false 覆盖" }
                            },
                            "required": ["path", "content"]
                        }
                    }
                }
            }
            """), ToolEffect.Write, PathArgument: "path")
    {
        MaxResultChars = WriteFileMaxResultChars,
        CustomClaims = BuildWriteFileClaims,
        Prompt = new CapabilityPromptMetadata(
            Group: "files",
            GroupTitle: "文件与检索",
            GuideKey: "file_edit",
            GuideTitle: "文件编辑与写入（edit_file / write_file）",
            BuildGuide: static _ =>
                "edit_file：已有文件局部修改优先用它；支持 old_string/new_string、同文件按序原子 edits[]、跨文件原子 files[]、start_line/end_line 行范围替换（可省 old_string）与 regex（$1/$2）。严禁把 read_file 输出的 '行号\\t' 前缀复制进 old_string/new_string。\n" +
                "write_file：用于新建、整文件覆盖或 append=true 追加，自动建父目录；多文件可批量传 files[]。"),
    },
        static (d, c, t) => d.ExecuteWriteFileAsync(c, t));

    private static IReadOnlyList<ResourceClaim> BuildWriteFileClaims(PureToolCall call, string root)
        => BuildMultiOrSingleWriteClaims(call, root, allowFilesArray: true);

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    internal static IReadOnlyList<ResourceClaim> BuildMultiOrSingleWriteClaims(PureToolCall call, string root, bool allowFilesArray)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [new("*", ResourceAccess.Barrier)];

            var keys = new HashSet<string>(PathComparer);
            var topPath = ToolJsonArgs.ReadOptionalString(doc.RootElement, "path", "file_path", "filePath")?.Trim();
            if (allowFilesArray &&
                doc.RootElement.TryGetProperty("files", out var filesElem) &&
                filesElem.ValueKind == JsonValueKind.Array &&
                filesElem.GetArrayLength() > 0)
            {
                var anyItemPath = false;
                var anyMissingPath = false;
                foreach (var item in filesElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        return [new("*", ResourceAccess.Barrier)];
                    if (ToolJsonArgs.ReadOptionalString(item, "path", "file_path", "filePath")?.Trim() is { Length: > 0 } pStr)
                    {
                        anyItemPath = true;
                        if (anyMissingPath)
                            return [new("*", ResourceAccess.Barrier)];
                        keys.Add(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(pStr, root)));
                    }
                    else
                    {
                        anyMissingPath = true;
                        if (anyItemPath)
                            return [new("*", ResourceAccess.Barrier)];
                    }
                }
                if (anyMissingPath && !anyItemPath && !string.IsNullOrEmpty(topPath))
                    return [new(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(topPath, root)), ResourceAccess.Write)];
                return keys.Count > 0 && !anyMissingPath
                    ? keys.OrderBy(k => k, PathComparer).Select(k => new ResourceClaim(k, ResourceAccess.Write)).ToArray()
                    : [new("*", ResourceAccess.Barrier)];
            }

            if (topPath is { Length: > 0 })
            {
                return [new(KernelPathResolver.ResolveRealPath(KernelPathResolver.ResolvePath(topPath, root)), ResourceAccess.Write)];
            }
            return [new("*", ResourceAccess.Barrier)];
        }
        catch
        {
            return [new("*", ResourceAccess.Barrier)];
        }
    }

    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsWindowsReservedDeviceName(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return true;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        return !string.IsNullOrEmpty(stem) && WindowsReservedDeviceNames.Contains(stem);
    }

    internal static string? CheckTargetWritableKind(string writeTarget, string displayPath, string verb)
    {
        if (IsWindowsReservedDeviceName(writeTarget))
            return $"'{displayPath}' 指向系统保留设备名，不能{verb}。";
        if (Directory.Exists(writeTarget))
            return $"'{displayPath}' 是目录，不能用{verb}操作。";
        if (File.Exists(writeTarget))
        {
            try
            {
                if (File.GetAttributes(writeTarget).HasFlag(FileAttributes.Device))
                    return $"'{displayPath}' 不是普通文件（设备或特殊句柄），不能{verb}。";
            }
            catch (IOException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                return $"无法检查 '{displayPath}' 属性：{ex.Message}";
            }
        }
        return null;
    }

    // 同进程所有会话共享；按路径字典序加锁以避免多文件并行批写互相死锁。
    private static readonly object PathLocksGate = new();
    private static readonly Dictionary<string, PathLock> PathLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class PathLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class PathLease(string path, PathLock entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            // 幂等：重复 Dispose 不能二次 Release 或把引用计数减成负数。
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            entry.Semaphore.Release();
            ReleasePathReference(path, entry);
        }
    }

    private sealed class MultiPathLease(List<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
        }
    }

    private static void ReleasePathReference(string path, PathLock entry)
    {
        lock (PathLocksGate)
        {
            if (--entry.Users != 0) return;
            PathLocks.Remove(path);
            entry.Semaphore.Dispose();
        }
    }

    private static Task<IDisposable> AcquirePathAsync(string target, CancellationToken ct) =>
        AcquirePathsAsync([target], ct);

    internal static async Task<IDisposable> AcquirePathsAsync(IEnumerable<string> targets, CancellationToken ct)
    {
        var keys = targets
            .Select(ResolveRealPath)
            .Distinct(PathComparer)
            .OrderBy(p => p, PathComparer)
            .ToArray();

        var leases = new List<IDisposable>(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                PathLock entry;
                lock (PathLocksGate)
                {
                    if (!PathLocks.TryGetValue(key, out entry!)) PathLocks[key] = entry = new PathLock();
                    entry.Users++;
                }
                try
                {
                    await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    leases.Add(new PathLease(key, entry));
                }
                catch
                {
                    ReleasePathReference(key, entry);
                    throw;
                }
            }
            return new MultiPathLease(leases);
        }
        catch
        {
            for (var i = leases.Count - 1; i >= 0; i--)
                leases[i].Dispose();
            throw;
        }
    }

    private static string ResolveWriteTarget(string target)
    {
        var resolved = ResolveRealPath(target);
        try
        {
            var info = new FileInfo(resolved);
            if (info.LinkTarget is not null)
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved;
        }
        catch
        {
        }
        return resolved;
    }

    private async Task<WriteCommitOutcome> WriteTextAtomicWithTargetAsync(
        string target, string content, Encoding encoding, bool existedHint, CancellationToken ct)
    {
        var (bytes, actualEncoding, upgradedToUtf8) = TextFileEncoding.EncodeWithPreamble(content, encoding, includePreamble: true);
        await WriteBytesAtomicAsync(target, bytes, existedHint, ct).ConfigureAwait(false);
        return new WriteCommitOutcome(bytes.Length, actualEncoding, upgradedToUtf8);
    }

    private Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding, CancellationToken ct) =>
        WriteTextAtomicWithTargetAsync(target, content, encoding, File.Exists(ResolveWriteTarget(target)), ct);

    private async Task WriteBytesAtomicAsync(string target, byte[] bytes, bool existedHint, CancellationToken ct)
    {
        var writeTarget = ResolveWriteTarget(target);
        if (DeniesWrite(target, writeTarget, committing: true))
            throw new UnauthorizedAccessException("安全策略禁止未经审批写入目标路径。");

        var writeDir = Path.GetDirectoryName(writeTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        // POSIX 语义对齐：Linux File.Replace 只执行 rename(2)，不会保留原文件的 +x 可执行位或 0600 私密权限。
        // 先读取目标文件权限（屏蔽 SUID/SGID），在创建临时文件时直接以该权限落盘，消除 0644 暴露窗口。
        var preservedMode = !OperatingSystem.IsWindows() ? PlatformFs.ReadPreservableMode(writeTarget) : null;
        var temp = writeTarget + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        var ownsTemp = false;
        try
        {
            if (!OperatingSystem.IsWindows() && preservedMode is { } mode)
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = mode,
                };
                await using (var stream = new FileStream(temp, options))
                {
                    ownsTemp = true;
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                }
                PlatformFs.ApplyPreservedMode(temp, mode);
            }
            else
            {
                await using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, useAsync: true);
                ownsTemp = true;
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            if (WorkspaceGuard is { } allowed && (!allowed(writeTarget) || !allowed(temp)))
                throw new UnauthorizedAccessException("写入目标已超出允许范围。");
            if (existedHint && File.Exists(writeTarget))
            {
                try
                {
                    // File.Replace 在 Windows 下调用 ReplaceFileW，保留原文件 DACL、时间戳与属性，同时不破坏指向它的符号链接。
                    File.Replace(temp, writeTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException or IOException)
                {
                    File.Move(temp, writeTarget, overwrite: true);
                }
            }
            else
            {
                File.Move(temp, writeTarget, overwrite: true);
            }
        }
        finally
        {
            try { if (ownsTemp && WorkspaceGuard?.Invoke(temp) != false && File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed record WriteCommitOutcome(int BytesWritten, Encoding ActualEncoding, bool UpgradedToUtf8);

    internal sealed record ExistingFileInspect(
        bool Existed,
        long LengthBytes,
        Encoding Encoding,
        string? LineEnding,
        string? FullText,
        int? PreviousLines,
        bool BinaryOrLargeSkippedDiff, string Digest = "");

    internal static int CountTextLines(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && i < text.Length - 1) lines++;
        }
        return lines;
    }

    internal static string? DetectMajorityLineEnding(string text)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') crlf++;
            else lf++;
        }
        if (crlf == 0 && lf == 0) return null;
        return crlf >= lf ? "\r\n" : "\n";
    }

    internal static async Task<ExistingFileInspect> InspectExistingForWriteAsync(string writeTarget, CancellationToken ct)
    {
        if (!File.Exists(writeTarget))
            return new(false, 0, Utf8NoBom, null, null, null, false);

        var info = new FileInfo(writeTarget);
        if (info.Length == 0)
            return new(true, 0, Utf8NoBom, null, string.Empty, 0, false, Digest([]));

        if (info.Length <= WriteFileFullInspectBytes)
        {
            var (existingBytes, tooLarge) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileFullInspectBytes, ct).ConfigureAwait(false);
            if (!tooLarge && existingBytes is not null)
            {
                if (TextFileEncoding.TryDecode(existingBytes) is { } decoded)
                {
                    return new(true, existingBytes.Length, decoded.Encoding, DetectMajorityLineEnding(decoded.Text),
                        decoded.Text, CountTextLines(decoded.Text), false, Digest(existingBytes));
                }
                return new(true, existingBytes.Length, TextFileEncoding.DetectBomEncoding(existingBytes) ?? Utf8NoBom,
                    null, null, null, true, Digest(existingBytes));
            }
        }

        // 大文件：仅采样头部检测 BOM / UTF-8 / 兼容代码页 / CRLF 风格，避免读爆内存也不退化瞎猜。
        var (sampleBytes, _) = await ReadFileBytesBoundedAsync(writeTarget, WriteFileSampleBytes, ct).ConfigureAwait(false);
        sampleBytes ??= [];
        var encoding = TextFileEncoding.DetectBomEncoding(sampleBytes);
        string? eol = null;
        if (encoding is not null)
        {
            try
            {
                var sampleLen = TextFileEncoding.TrimTrailingIncompleteBomChars(sampleBytes, encoding);
                var sampleText = encoding.GetString(sampleBytes, encoding.Preamble.Length, Math.Max(0, sampleLen - encoding.Preamble.Length));
                eol = DetectMajorityLineEnding(sampleText);
            }
            catch
            {
            }
        }
        else if (!sampleBytes.AsSpan().Contains((byte)0))
        {
            var utf8Len = TextFileEncoding.TrimTrailingIncompleteUtf8(sampleBytes);
            var sampleSlice = sampleBytes.AsSpan(0, utf8Len);
            try
            {
                var utf8Sample = TextFileEncoding.Utf8NoBomStrict.GetString(sampleSlice);
                encoding = Utf8NoBom;
                eol = DetectMajorityLineEnding(utf8Sample);
            }
            catch (DecoderFallbackException)
            {
                var fallbackSample = sampleBytes.AsSpan(0, TextFileEncoding.TrimTrailingIncompleteDbcs(sampleBytes));
                if (TextFileEncoding.TryDecodeFallbackCodePage(fallbackSample) is { } fb)
                {
                    encoding = fb.Encoding;
                    eol = DetectMajorityLineEnding(fb.Text);
                }
            }
        }

        var digest = "";
        try
        {
            await using var stream = new FileStream(writeTarget, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            digest = await StreamDigestAsync(stream, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new(true, info.Length, encoding ?? Utf8NoBom, eol, null, null, true, digest);
    }

    internal static string ApplyLineEndingConvention(string text, string? targetEol)
    {
        if (targetEol is null || !text.Contains('\n')) return text;
        if (targetEol == "\r\n")
            return text.Contains('\r') ? text : text.Replace("\n", "\r\n");
        return text.Replace("\r\n", "\n");
    }

    internal static string DescribeEncodingName(Encoding encoding) => TextFileEncoding.DescribeEncodingName(encoding);

    internal static string FormatConventionsNote(ExistingFileInspect inspect, Encoding actualEncoding, bool upgradedToUtf8, string? appliedEol)
    {
        var notes = new List<string>(3);
        if (upgradedToUtf8)
            notes.Add($"新增字符超出 {DescribeEncodingName(inspect.Encoding)} 范围，已自动转为无 BOM UTF-8");
        else if (inspect.Existed && actualEncoding.CodePage != 65001)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)} 编码");
        else if (inspect.Existed && actualEncoding.Preamble.Length > 0)
            notes.Add($"保留原 {DescribeEncodingName(actualEncoding)}");

        if (inspect.Existed && appliedEol is not null)
            notes.Add($"保留原 {(appliedEol == "\r\n" ? "CRLF" : "LF")} 行尾");

        return notes.Count == 0 ? string.Empty : "，" + string.Join("，", notes);
    }

    private static async Task<(byte[]? Bytes, bool TooLarge)> ReadFileBytesBoundedAsync(
        string path, int maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        if (stream.CanSeek && stream.Length > maxBytes)
            return (null, true);

        using var ms = stream.CanSeek && stream.Length is > 0 and <= int.MaxValue
            ? new MemoryStream((int)Math.Min(stream.Length, maxBytes))
            : new MemoryStream();
        var buffer = new byte[Math.Min(64 * 1024, Math.Max(1, maxBytes))];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return (null, true);
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), false);
    }

    internal sealed record WriteSpec(string RelPath, string Content, bool Append, string Target, string WriteTarget);

    internal PureToolResult? ParseWriteRequests(PureToolCall call, List<WriteSpec> specs)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

        var root = doc.RootElement;
        var hasFilesProp = root.TryGetProperty("files", out var filesElem) && filesElem.ValueKind != JsonValueKind.Null;
        var hasEmptyFilesArray = hasFilesProp && filesElem.ValueKind == JsonValueKind.Array && filesElem.GetArrayLength() == 0;
        var hasFiles = hasFilesProp && !hasEmptyFilesArray;
        var hasPath = ToolJsonArgs.HasAnyMeaningfulString(root, "path", "file_path", "filePath");
        var hasMeaningfulContent = ToolJsonArgs.HasMeaningfulString(root, "content");

        if (hasFiles && (hasPath || hasMeaningfulContent) &&
            !IsWriteTopLevelEchoOfFirstFile(root, filesElem, hasPath, hasMeaningfulContent))
            return new PureToolResult(call.Id, false, "path/content 与 files 不能同时提供，请二选一。");

        if (hasFiles)
        {
            if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            var idx = 0;
            foreach (var item in filesElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 必须是对象。");
                if (!ToolJsonArgs.TryGetOptionalString(item, out var fp, out var fpErr, trim: true, "path", "file_path", "filePath"))
                    return new PureToolResult(call.Id, false, $"files[{idx}] {fpErr}");
                if (string.IsNullOrEmpty(fp))
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'path'。");
                if (!item.TryGetProperty("content", out var fcElem) || fcElem.ValueKind != JsonValueKind.String ||
                    fcElem.GetString() is not { } fc)
                    return new PureToolResult(call.Id, false, $"files[{idx}] 缺少必需参数 'content'（字符串）。");
                var appendItem = item.TryGetProperty("append", out var faElem) && faElem.ValueKind == JsonValueKind.True;
                var t = ResolveWritablePath(fp, out var err);
                if (t is null) return new PureToolResult(call.Id, false, $"files[{idx}] {err}");
                specs.Add(new(fp, fc, appendItem, t, ResolveWriteTarget(t)));
                idx++;
            }
        }
        else
        {
            var hasContentProp = root.TryGetProperty("content", out var contentElem) && contentElem.ValueKind != JsonValueKind.Null;
            if (!ToolJsonArgs.TryGetOptionalString(root, out var relPath, out var pathErr, trim: true, "path", "file_path", "filePath"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (hasEmptyFilesArray && relPath is null && !hasContentProp)
                return new PureToolResult(call.Id, false, "files 必须是非空数组。");
            if (string.IsNullOrEmpty(relPath))
                return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");
            if (!hasContentProp || contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
                return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");
            var append = root.TryGetProperty("append", out var appElem) && appElem.ValueKind == JsonValueKind.True;
            var target = ResolveWritablePath(relPath, out var error);
            if (target is null) return new PureToolResult(call.Id, false, error);
            specs.Add(new(relPath, content, append, target, ResolveWriteTarget(target)));
        }

        return null;
    }

    private static bool IsWriteTopLevelEchoOfFirstFile(JsonElement root, JsonElement filesElem, bool hasPath, bool hasContent)
    {
        if (filesElem.ValueKind != JsonValueKind.Array || filesElem.GetArrayLength() == 0) return false;
        var first = filesElem[0];
        if (first.ValueKind != JsonValueKind.Object) return false;
        if (hasPath)
        {
            var topPath = ToolJsonArgs.ReadOptionalString(root, "path", "file_path", "filePath")?.Trim();
            var firstPath = ToolJsonArgs.ReadOptionalString(first, "path", "file_path", "filePath")?.Trim();
            if (!string.Equals(topPath, firstPath, StringComparison.Ordinal)) return false;
        }
        if (hasContent)
        {
            if (!root.TryGetProperty("content", out var tc) || tc.ValueKind != JsonValueKind.String) return false;
            if (!first.TryGetProperty("content", out var fc) || fc.ValueKind != JsonValueKind.String) return false;
            if (!string.Equals(tc.GetString(), fc.GetString(), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private sealed record PreparedWritePlan(
        WriteSpec Spec,
        ExistingFileInspect Inspect,
        string PreparedContent,
        string? AppliedEol,
        byte[]? EncodedBytes,
        Encoding ActualEncoding,
        bool UpgradedToUtf8,
        bool RewriteFullUtf8OnAppend);

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        var specs = new List<WriteSpec>();
        if (ParseWriteRequests(call, specs) is { } error) return error;
        using var lease = await AcquirePathsAsync(specs.Select(s => s.Target), ct).ConfigureAwait(false);

        // 先对全部目标做类型、父目录冲突与权限预检，避免批写半途失败留下半成品。
        foreach (var spec in specs)
        {
            if (CheckTargetWritableKind(spec.WriteTarget, spec.RelPath, "写入") is { } kindError)
                return new PureToolResult(call.Id, false, kindError);
            if (CheckParentDirectoryConflict(spec.WriteTarget, spec.RelPath) is { } parentErr)
                return new PureToolResult(call.Id, false, parentErr);
            if (DeniesWrite(spec.Target, spec.WriteTarget))
                return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止写入 '{spec.RelPath}'。");
        }

        var perFileDiffBudget = Math.Max(4 * 1024, MaxWriteDiffPreviewChars / Math.Max(1, specs.Count));
        var reports = new string[specs.Count];
        var observed = new List<Observation>(specs.Count);
        var seen = new HashSet<string>(PathComparer);
        void ObservePlan(PreparedWritePlan plan)
        {
            var target = plan.Spec.WriteTarget;
            if (!IsWithinWorkspace(target) || !seen.Add(target)) return;
            observed.Add(new(plan.Inspect.Existed ? ObservationKind.File : ObservationKind.Absent,
                ObservationTier.Critical, Relative(target), "", plan.Inspect.Digest));
        }
        var allDistinctTargets = specs.Count > 1 &&
            specs.Select(s => s.WriteTarget).Distinct(PathComparer).Count() == specs.Count;
        if (allDistinctTargets)
        {
            // 先全量预检与内存编码（并发），任一文件检测/编码失败整体取消落盘。
            var plans = new PreparedWritePlan?[specs.Count];
            var prepErrors = new string?[specs.Count];
            using (var prepGate = new SemaphoreSlim(Math.Min(specs.Count, BatchReadMaxConcurrency)))
            {
                var prepTasks = new Task[specs.Count];
                for (var i = 0; i < specs.Count; i++)
                {
                    var idx = i;
                    var spec = specs[idx];
                    prepTasks[idx] = Task.Run(async () =>
                    {
                        await prepGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var (plan, prepErr) = await PrepareSingleWritePlanAsync(spec, ct).ConfigureAwait(false);
                            plans[idx] = plan;
                            prepErrors[idx] = prepErr;
                        }
                        finally
                        {
                            prepGate.Release();
                        }
                    }, ct);
                }
                await Task.WhenAll(prepTasks).ConfigureAwait(false);
            }
            var firstPrepErr = prepErrors.FirstOrDefault(e => e is not null);
            if (firstPrepErr is not null)
                return new PureToolResult(call.Id, false, firstPrepErr);

            using var gate = new SemaphoreSlim(Math.Min(specs.Count, BatchReadMaxConcurrency));
            var tasks = new Task[specs.Count];
            for (var i = 0; i < specs.Count; i++)
            {
                var idx = i;
                var plan = plans[idx]!;
                ObservePlan(plan);
                tasks[idx] = Task.Run(async () =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        reports[idx] = await CommitPreparedWritePlanAsync(plan, perFileDiffBudget, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        else
        {
            for (var i = 0; i < specs.Count; i++)
            {
                var (plan, prepErr) = await PrepareSingleWritePlanAsync(specs[i], ct).ConfigureAwait(false);
                if (prepErr is not null)
                    return new PureToolResult(call.Id, false, prepErr);
                ObservePlan(plan!);
                reports[i] = await CommitPreparedWritePlanAsync(plan!, perFileDiffBudget, ct).ConfigureAwait(false);
            }
        }

        var content = specs.Count == 1 ? reports[0] : $"已成功写入 {specs.Count} 个文件：\n" + string.Join("\n\n", reports);
        return new PureToolResult(call.Id, true, content) { Observed = observed.AsReadOnly() };
    }

    private static string? CheckParentDirectoryConflict(string writeTarget, string displayPath)
    {
        var dir = Path.GetDirectoryName(writeTarget);
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(dir))
                return $"无法创建父目录：'{displayPath}' 的上级路径 '{dir}' 已被普通文件占用。";
            if (Directory.Exists(dir)) break;
            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, PathComparison)) break;
            dir = parent;
        }
        return null;
    }

    private static async Task<(PreparedWritePlan? Plan, string? Error)> PrepareSingleWritePlanAsync(WriteSpec spec, CancellationToken ct)
    {
        ExistingFileInspect inspect;
        try
        {
            inspect = await InspectExistingForWriteAsync(spec.WriteTarget, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"无法读取已有文件 '{spec.RelPath}'：{ex.Message}");
        }

        var appliedEol = inspect.Existed ? inspect.LineEnding : null;
        var preparedContent = ApplyLineEndingConvention(spec.Content, appliedEol);

        if (spec.Append)
        {
            var includePreamble = !inspect.Existed || inspect.LengthBytes == 0;
            if (!includePreamble && preparedContent.StartsWith('\uFEFF'))
                preparedContent = preparedContent[1..];

            var (bytes, actualEncoding, upgradedToUtf8) = TextFileEncoding.EncodeWithPreamble(preparedContent, inspect.Encoding, includePreamble);
            if (!includePreamble && upgradedToUtf8)
            {
                if (inspect.FullText is null)
                {
                    return (null,
                        $"原文件 '{spec.RelPath}' 为 {DescribeEncodingName(inspect.Encoding)} 且超过 16 MiB，追加内容包含不兼容字符；为避免混合编码损坏文件已拒绝直接追加，请先转码为 UTF-8 或使用 run_command 处理。");
                }
                return (new PreparedWritePlan(spec, inspect, preparedContent, appliedEol, null, Utf8NoBom, true, RewriteFullUtf8OnAppend: true), null);
            }
            return (new PreparedWritePlan(spec, inspect, preparedContent, appliedEol, bytes, actualEncoding, false, RewriteFullUtf8OnAppend: false), null);
        }

        return (new PreparedWritePlan(spec, inspect, preparedContent, appliedEol, null, inspect.Encoding, false, RewriteFullUtf8OnAppend: false), null);
    }

    private async Task<string> CommitPreparedWritePlanAsync(PreparedWritePlan plan, int diffBudgetChars, CancellationToken ct)
    {
        var spec = plan.Spec;
        var inspect = plan.Inspect;
        var appliedEol = plan.AppliedEol;
        var preparedContent = plan.PreparedContent;

        if (WorkspaceGuard?.Invoke(spec.WriteTarget) == false)
            throw new UnauthorizedAccessException("写入目标已超出允许范围。");
        var writeDir = Path.GetDirectoryName(spec.WriteTarget);
        if (!string.IsNullOrEmpty(writeDir) && !Directory.Exists(writeDir))
            Directory.CreateDirectory(writeDir);

        if (spec.Append)
        {
            if (plan.RewriteFullUtf8OnAppend)
            {
                var combined = inspect.FullText! + preparedContent;
                var commit = await WriteTextAtomicWithTargetAsync(spec.Target, combined, Utf8NoBom, inspect.Existed, ct).ConfigureAwait(false);
                var addedLines = CountTextLines(preparedContent);
                var conv = FormatConventionsNote(inspect, Utf8NoBom, upgradedToUtf8: true, preparedContent.Contains('\n') ? appliedEol : null);
                return $"已成功追加文件 '{spec.RelPath}'（原 {inspect.PreviousLines} 行，+{addedLines} 行，整文件共 {commit.BytesWritten} 字节{conv}）。";
            }

            await AppendBytesAsync(spec.Target, spec.WriteTarget, plan.EncodedBytes!, ct).ConfigureAwait(false);
            var deltaLines = CountTextLines(preparedContent);
            var eolNote = preparedContent.Contains('\n') ? appliedEol : null;
            var convAppend = FormatConventionsNote(inspect, plan.ActualEncoding, upgradedToUtf8: false, eolNote);
            var action = !inspect.Existed || inspect.LengthBytes == 0 ? "新建/写入" : "追加";
            return $"已成功{action}文件 '{spec.RelPath}'（{(inspect.Existed ? $"原 {inspect.PreviousLines?.ToString() ?? "未知"} 行，" : "")}+{deltaLines} 行，本次写入 {plan.EncodedBytes!.Length} 字节{convAppend}）。";
        }

        var outcome = await WriteTextAtomicWithTargetAsync(
            spec.Target, preparedContent, inspect.Encoding, inspect.Existed, ct).ConfigureAwait(false);
        var newLines = CountTextLines(preparedContent);
        var eolForNote = preparedContent.Contains('\n') ? appliedEol : null;
        var convNote = FormatConventionsNote(inspect, outcome.ActualEncoding, outcome.UpgradedToUtf8, eolForNote);

        var summary = !inspect.Existed
            ? $"已成功写入文件 '{spec.RelPath}'（新建，{newLines} 行，{outcome.BytesWritten} 字节）。"
            : inspect.PreviousLines is { } oldLines
                ? $"已成功写入文件 '{spec.RelPath}'（覆盖，原 {oldLines} 行 → {newLines} 行，{outcome.BytesWritten} 字节{convNote}）。"
                : $"已成功写入文件 '{spec.RelPath}'（覆盖，{newLines} 行，{outcome.BytesWritten} 字节{convNote}）。";

        if (!inspect.Existed) return summary;
        if (inspect.BinaryOrLargeSkippedDiff || inspect.FullText is null)
            return summary + (inspect.LengthBytes > WriteFileFullInspectBytes ? "\n（原文件超过 16 MiB，已跳过覆盖 diff 预览）" : "");

        var diffPreview = BuildTextDiffPreview(inspect.FullText, preparedContent, diffBudgetChars, ct);
        return string.IsNullOrEmpty(diffPreview) ? summary : $"{summary}\n{diffPreview}";
    }

    private async Task AppendBytesAsync(string target, string writeTarget, byte[] bytes, CancellationToken ct)
    {
        if (DeniesWrite(target, writeTarget))
            throw new UnauthorizedAccessException("安全策略禁止写入。");

        await using var stream = new FileStream(writeTarget, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
