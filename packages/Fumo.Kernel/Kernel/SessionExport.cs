using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Fumo.Kernel;

/// <summary>
/// 两端共用的 session.events / session.asset 只读导出。宿主先核准 export 权限和会话归属，
/// 再传入受管会话根和本机绝对日志路径。远端不得指定宿主路径。
/// </summary>
public static class SessionExport
{
    private const int MaxExportEventsPerBatch = 200;
    private const int MaxExportPayloadBytes = 7 * 1024 * 1024;
    private const int MaxAssetChunkBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>按独占事件序号导出原始事件，只列出本页实际引用且可下载的附件。</summary>
    public static string EventsJson(string rootDirectory, string sessionFile, KernelEventLog? liveLog,
        long after, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        limit = Math.Min(limit, MaxExportEventsPerBatch);
        var target = Resolve(rootDirectory, sessionFile);
        var remaining = ReadEvents(target, liveLog, after, ct);
        var selected = new List<KernelEvent>(Math.Min(limit, remaining.Count));
        long usedBytes = 0;
        foreach (var raw in remaining)
        {
            if (selected.Count == limit) break;
            ct.ThrowIfCancellationRequested();
            var clean = Sanitize(raw, target.Assets);
            var size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(clean, Json)) + 2L;
            if (usedBytes + size > MaxExportPayloadBytes - 64 * 1024)
            {
                if (selected.Count == 0) throw new InvalidOperationException("单个会话事件超过移动导出帧大小上限。");
                break;
            }
            selected.Add(clean);
            usedBytes += size;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var next = selected.Count == 0 ? after : selected[^1].Sequence;
            var hasMore = selected.Count < remaining.Count;
            var assets = AssetLeaves(selected, target.Assets, ct).Distinct(PlatformFs.PathComparer)
                .Where(leaf => IsAvailable(target, leaf)).ToArray();
            var json = JsonSerializer.Serialize(new { after, next, hasMore, events = selected, assets }, Json);
            if (Encoding.UTF8.GetByteCount(json) <= MaxExportPayloadBytes) return json;
            if (selected.Count <= 1) throw new InvalidOperationException("移动导出响应超过帧大小上限。");
            selected.RemoveAt(selected.Count - 1);
        }
    }

    /// <summary>只读返回当前会话实际引用的一份附件分片，偏移按原字节计。</summary>
    public static string AssetJson(string rootDirectory, string sessionFile, KernelEventLog? liveLog,
        string name, long offset, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsLeaf(name)) throw new ArgumentException("资产名必须是相对叶名。", nameof(name));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var target = Resolve(rootDirectory, sessionFile);
        var events = ReadEvents(target, liveLog, 0, ct);
        if (!AssetLeaves(events, target.Assets, ct).Contains(name, PlatformFs.PathComparer))
            throw new UnauthorizedAccessException("该资产未被当前会话事件引用。");
        ct.ThrowIfCancellationRequested();
        using var handle = OpenRegularFile(target.Assets, name, anchor: target.Root);
        using var stream = new FileStream(handle, FileAccess.Read);
        var total = stream.Length;
        if (offset > total) throw new ArgumentOutOfRangeException(nameof(offset));
        var take = (int)Math.Min(Math.Min(count, MaxAssetChunkBytes), total - offset);
        var bytes = new byte[take];
        stream.Position = offset;
        stream.ReadExactly(bytes);
        ct.ThrowIfCancellationRequested();
        var data = Convert.ToBase64String(bytes);
        return JsonSerializer.Serialize(new { name, offset, total, data, next = offset + take }, Json);
    }

    private sealed record Target(string Root, string File, string Assets);

    private static Target Resolve(string rootDirectory, string sessionFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionFile);
        if (!Path.IsPathFullyQualified(rootDirectory) || !Path.IsPathFullyQualified(sessionFile) ||
            !string.Equals(Path.GetExtension(sessionFile), ".jsonl", PlatformFs.PathComparison) ||
            !IsLeaf(Path.GetFileName(sessionFile)) || Path.GetFileNameWithoutExtension(sessionFile).Length == 0)
            throw new ArgumentException("需要受管会话目录和本机 .jsonl 绝对路径。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var file = Path.GetFullPath(sessionFile);
        if (!PlatformFs.IsSubPathOf(file, root) || string.Equals(root, file, PlatformFs.PathComparison))
            throw new UnauthorizedAccessException("会话文件不在受管会话目录内。");
        return new(root, file, file + ".assets");
    }

    private static IReadOnlyList<KernelEvent> ReadEvents(Target target, KernelEventLog? liveLog, long after, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CheckFile(target.Root, target.File))
        {
            // 发生内存裁剪的日志可能在 ReadFull 时自行重开绑定文件。缺少已核准路径时禁止隐式读盘。
            if (liveLog?.HasPrunedEntries == true) throw new FileNotFoundException("会话日志不存在。");
            return liveLog?.ReadFull(after) ?? [];
        }
        using var handle = OpenChecked(target.Root, target.File, FileShare.ReadWrite | FileShare.Delete);
        using var file = new FileStream(handle, FileAccess.Read, 64 * 1024);
        // Parse 仅对 FileStream 扩展图片绝对路径。保留落盘叶名，禁止 Bind/Refresh 修复损坏的尾行。
        using var buffered = new BufferedStream(file, 64 * 1024);
        var parsed = KernelEventLog.Parse(buffered);
        ct.ThrowIfCancellationRequested();
        if (after >= parsed.Count) return [];
        if (after > 0) parsed.RemoveRange(0, (int)after);
        return parsed;
    }

    private static bool IsAvailable(Target target, string leaf)
    {
        try
        {
            using var handle = OpenRegularFile(target.Assets, leaf, anchor: target.Root);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    // 检查可信根本身及以下的每一级。先排除链接和特殊文件，再打开流，避免阻塞在 FIFO。
    private static bool CheckFile(string root, string path)
    {
        if (PlatformFs.IsSymlinkOrReparsePoint(root))
            throw new UnauthorizedAccessException("会话根目录不允许使用链接。");
        try { PlatformFs.EnsureNoSymlinkBelowAnchor(root, path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 不能把 PlatformFs 错误中的宿主绝对路径回送给远端。
            throw new UnauthorizedAccessException("会话路径越界或包含链接。");
        }
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            PlatformFs.TryGetNonRegularFileKind(path, out _, followSymlinks: false))
            throw new UnauthorizedAccessException("只允许导出普通文件。");
        return true;
    }

    // 共享给同内核的只读附件消费者。调用方提供受信任根下已解析的本机目录。
    internal static SafeFileHandle OpenRegularFile(string directory, string leaf, FileShare share = FileShare.Read,
        string? anchor = null)
    {
        if (!Path.IsPathFullyQualified(directory) || !IsLeaf(leaf))
            throw new UnauthorizedAccessException("附件路径无效。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = anchor ?? full;
        var path = Path.Combine(full, leaf);
        if (!CheckFile(root, path)) throw new FileNotFoundException("附件不存在。");
        return OpenChecked(root, path, share);
    }

    // 验证后仍可能发生路径替换。只读已固定的普通文件句柄，排除硬链接及所有特殊文件。
    private static SafeFileHandle OpenChecked(string root, string path, FileShare share)
    {
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        if (parts.Any(static p => p is "" or "." or "..")) throw UnsafeFile();
        var handle = OperatingSystem.IsWindows() ? OpenWindows(root, parts, share) : OpenUnix(root, parts);
        try
        {
            if (handle.Type != FileHandleType.RegularFile) throw UnsafeFile();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static UnauthorizedAccessException UnsafeFile() => new("会话文件不可读或含有不安全的链接。");

    private static SafeFileHandle OpenWindows(string root, string[] parts, FileShare share)
    {
        var parents = new Stack<SafeFileHandle>();
        try
        {
            // Managed paths are absolute and normalized. CreateFileW still honors MAX_PATH on
            // hosts without a longPathAware manifest, including some embedded .NET hosts.
            var current = root.StartsWith(@"\\?\", StringComparison.Ordinal) ? root :
                root.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + root[2..] : @"\\?\" + root;
            for (var i = 0; ; ++i)
            {
                var directory = i < parts.Length;
                // OPEN_REPARSE_POINT | BACKUP_SEMANTICS。固定父目录至叶文件打开，期间不共享删除权限。
                var handle = CreateFile(current, directory ? 0x80u : 0x80000000u, directory ? FileShare.Read : share,
                    IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) !=
                        (directory ? FileAttributes.Directory : 0) || (!directory && info.Links != 1))
                {
                    handle.Dispose();
                    throw UnsafeFile();
                }
                if (!directory) return handle;
                parents.Push(handle);
                current = Path.Combine(current, parts[i]);
            }
        }
        finally { foreach (var handle in parents) handle.Dispose(); }
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WinFileInfo
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WinFileInfo info);

    private static SafeFileHandle OpenUnix(string root, string[] parts)
    {
        var darwin = OperatingSystem.IsMacOS();
        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() && !darwin) ||
            (!arm64 && RuntimeInformation.ProcessArchitecture != Architecture.X64)) throw UnsafeFile();
        // CLOEXEC | NONBLOCK | NOFOLLOW。Linux/Android 的 arm64 asm/fcntl.h 覆盖了通用标志。
        var nonBlock = darwin ? 0x4 : 0x800;
        int flags = darwin ? 0x01000000 | nonBlock | 0x100 : 0x80000 | nonBlock | (arm64 ? 0x8000 : 0x20000);
        // Search-only ancestors such as Android /data need O_PATH. The leaf still requires read access.
        var directoryFlags = flags | (darwin ? 0x100000 : 0x200000 | (arm64 ? 0x4000 : 0x10000));
        Span<byte> stat = stackalloc byte[256];
        var parent = OpenAt(-1, root, directoryFlags);
        try
        {
            for (var i = 0; i < parts.Length; ++i)
            {
                if (parent.IsInvalid) throw UnsafeFile();
                var last = i == parts.Length - 1;
                var next = OpenAt(parent.DangerousGetHandle().ToInt32(), parts[i], last ? flags : directoryFlags);
                if (last)
                {
                    if (!next.IsInvalid && FStat(next, ref MemoryMarshal.GetReference(stat)) == 0)
                    {
                        // st_nlink in Darwin stat64, Linux/Android arm64 and Linux/Android x86_64.
                        var links = darwin ? MemoryMarshal.Read<ushort>(stat[6..]) :
                            arm64 ? MemoryMarshal.Read<uint>(stat[20..]) : MemoryMarshal.Read<ulong>(stat[16..]);
                        if (links == 1 && ClearNonBlock(next, darwin, arm64, nonBlock)) return next;
                    }
                    next.Dispose();
                    throw UnsafeFile();
                }
                parent.Dispose();
                parent = next;
            }
            throw UnsafeFile();
        }
        finally { parent.Dispose(); }
    }

    // openat 阶段带 O_NONBLOCK 防 FIFO 阻塞；固定句柄并核对完链接数后在构造 FileStream 前清除 O_NONBLOCK，
    // 否则 .NET 11+ 会把该 SafeFileHandle 判定为 IsAsync=true，导致按偏移 seek/pread 退化为从 0 顺序读。
    private static bool ClearNonBlock(SafeFileHandle handle, bool darwin, bool arm64, int nonBlock)
    {
        const int FGetFl = 3;
        const int FSetFl = 4;
        var current = FcntlGet(handle, FGetFl);
        if (current < 0) return false;
        var cleared = current & ~nonBlock;
        if (cleared == current) return true;
        var rc = darwin && arm64
            ? FcntlSetDarwinArm64(handle, FSetFl, 0, 0, 0, 0, 0, 0, cleared)
            : FcntlSet(handle, FSetFl, cleared);
        return rc >= 0;
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern SafeFileHandle OpenAt(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int FStat(SafeFileHandle handle, ref byte stat);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int FcntlGet(SafeFileHandle handle, int cmd);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int FcntlSet(SafeFileHandle handle, int cmd, int arg);

    // Apple Silicon ABI 将 variadic 参数放在栈顶（x0..x7 之后的第 1 个槽位）。
    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int FcntlSetDarwinArm64(SafeFileHandle handle, int cmd,
        nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, nint arg);

    private static IEnumerable<string> AssetLeaves(IEnumerable<KernelEvent> events, string directory, CancellationToken ct)
    {
        foreach (var entry in events)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var leaf in Leaves(entry.Message?.Images)) yield return leaf;
            foreach (var leaf in Leaves(entry.Result?.Images)) yield return leaf;
            foreach (var leaf in Leaves(entry.Inbound?.Images)) yield return leaf;
            if (entry.View is not { } view) continue;
            foreach (var message in view)
                foreach (var leaf in Leaves(message.Images)) yield return leaf;
        }

        IEnumerable<string> Leaves(IReadOnlyList<PureImageAttachment>? images)
        {
            if (images is null) yield break;
            foreach (var image in images)
            {
                ct.ThrowIfCancellationRequested();
                if (NormalizeLeaf(image.FilePath, directory) is { } leaf) yield return leaf;
            }
        }
    }

    private static KernelEvent Sanitize(KernelEvent entry, string directory)
    {
        PureImageAttachment Image(PureImageAttachment image) => image.FilePath is null ? image
            : image with { FilePath = NormalizeLeaf(image.FilePath, directory) };
        PureAgentMessage Message(PureAgentMessage m) => m.Images is { Count: > 0 } images
            ? m with { Images = images.Select(Image).ToArray() } : m;
        return entry with
        {
            Message = entry.Message is { } msg ? Message(msg) : null,
            Result = entry.Result is { Images.Count: > 0 } result
                ? result with { Images = result.Images.Select(Image).ToArray() } : entry.Result,
            Inbound = entry.Inbound is { Images.Count: > 0 } input
                ? input with { Images = input.Images.Select(Image).ToArray() } : entry.Inbound,
            View = entry.View?.Select(Message).ToArray(),
        };
    }

    private static string? NormalizeLeaf(string? path, string directory)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024 || path.Any(char.IsControl)) return null;
        if (IsLeaf(path)) return path;
        if (!Path.IsPathFullyQualified(path)) return null;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!string.Equals(Path.GetDirectoryName(full), directory, PlatformFs.PathComparison)) return null;
        var leaf = Path.GetFileName(full);
        return IsLeaf(leaf) ? leaf : null;
    }

    private static bool IsLeaf(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name[^1] is ' ' or '.') return false;
        if (name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || name.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(name) > 255) return false;
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "0123456789¹²³".Contains(stem[3]));
    }
}
