using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Fumo;

internal static partial class StarryObjectImport
{
    private static IOException UnsafePath(string path) => new("缺失或不安全的 Git 文件或目录，拒绝跟随链接或特殊文件：" + path);

    private static bool Present(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw UnsafePath(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RequireDirectory(string path)
    {
        if (!Present(path) || !Directory.Exists(path)) throw UnsafePath(path);
    }

    // Regular files are opened relative to a checked directory chain. On Windows hold
    // parents against rename until the leaf has opened. On Unix openat never resolves a
    // symlink component and O_NONBLOCK avoids getting stuck on an injected FIFO.
    private static SafeFileHandle OpenEntry(string root, string path, bool directory)
    {
        var relative = Path.GetRelativePath(root, path);
        string[] parts = relative == "." ? [] : relative.Split(Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative) || parts.Any(p => p is "" or "." or ".." || p.Contains(':') || p.Contains('\\')))
            throw UnsafePath(path);
        if (OperatingSystem.IsWindows())
        {
            string current = root.StartsWith(@"\\?\", StringComparison.Ordinal) ? root :
                root.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + root[2..] : @"\\?\" + root;
            var parents = new Stack<SafeFileHandle>();
            try
            {
                for (int i = 0; ; i++)
                {
                    bool dir = i < parts.Length || directory;
                    var handle = CreateFile(current, dir ? 0x80u : 0x80000000u, FileShare.Read, 0, 3, 0x02200000, 0);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                        (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) !=
                        (dir ? FileAttributes.Directory : 0) || !dir && (info.Links != 1 || handle.Type != FileHandleType.RegularFile))
                    {
                        handle.Dispose();
                        throw UnsafePath(path);
                    }
                    if (i == parts.Length) return handle;
                    parents.Push(handle);
                    current = Path.Combine(current, parts[i]);
                }
            }
            finally { foreach (var parent in parents) parent.Dispose(); }
        }

        bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        bool mac = OperatingSystem.IsMacOS();
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() || mac) ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) throw UnsafePath(path);
        int flags = mac ? 0x01000104 : 0x80800 | (arm ? 0x8000 : 0x20000);
        int directories = flags | (mac ? 0x100000 : arm ? 0x4000 : 0x10000);
        var entry = OpenAt(-1, root, directories);
        try
        {
            foreach (var part in parts.AsSpan(0, Math.Max(0, parts.Length - 1)))
            {
                if (entry.IsInvalid) throw UnsafePath(path);
                var child = OpenAt(entry.DangerousGetHandle().ToInt32(), part, directories);
                entry.Dispose();
                entry = child;
            }
            if (entry.IsInvalid) throw UnsafePath(path);
            if (parts.Length != 0)
            {
                var child = OpenAt(entry.DangerousGetHandle().ToInt32(), parts[^1], directory ? directories : flags);
                entry.Dispose();
                entry = child;
            }
            if (entry.IsInvalid) throw UnsafePath(path);
            if (!directory)
            {
                Span<byte> stat = stackalloc byte[256];
                if (entry.Type != FileHandleType.RegularFile || FStat(entry, ref MemoryMarshal.GetReference(stat)) != 0) throw UnsafePath(path);
                ulong links = mac ? MemoryMarshal.Read<ushort>(stat[6..]) :
                    arm ? MemoryMarshal.Read<uint>(stat[20..]) : MemoryMarshal.Read<ulong>(stat[16..]);
                if (links != 1) throw UnsafePath(path);
            }
            return entry;
        }
        catch { entry.Dispose(); throw; }
    }

    private static FileStream OpenViewFile(string root, string path) => new(OpenEntry(root, path, false), FileAccess.Read);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WinInfo
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(40)] internal uint Links;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WinInfo info);
    [DllImport("libc", EntryPoint = "openat")]
    private static extern SafeFileHandle OpenAt(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int FStat(SafeFileHandle file, ref byte stat);

    private sealed partial class Import
    {
        private IEnumerable<FileSystemInfo> Children(string path)
        {
            using var pin = OpenEntry(view, path, true);
            string directory = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? $"/proc/self/fd/{pin.DangerousGetHandle()}" : path;
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw UnsafePath(path);
                string actual = Path.Combine(path, item.Name);
                yield return item is DirectoryInfo ? new DirectoryInfo(actual) : new FileInfo(actual);
            }
        }

        private static bool Hex(string name, int width) => name.Length == width && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        // Git never sees the live object directory. Stage only the loose objects reported
        // missing from the root, and packs needed by that same walk. Never stage info/, a
        // commit graph, a promisor marker, or an index supplied by the view.
        private async Task SnapshotMissingAsync(string snapshot, HashSet<string> missing)
        {
            async Task Copy(string path, string target)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = OpenViewFile(view, path);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, ct);
            }

            string local = Path.Combine(git, "objects");
            string? packed = null;
            foreach (string id in missing)
            {
                ct.ThrowIfCancellationRequested();
                string dir = Path.Combine(local, id[..2]);
                string path = Path.Combine(dir, id[2..]);
                if (Present(dir) && Present(path)) await Copy(path, Path.Combine(snapshot, id[..2], id[2..]));
                else packed ??= id;
            }
            if (packed == null) return;

            string packDir = Path.Combine(local, "pack");
            if (!Present(packDir)) throw new InvalidDataException("视图中缺少所需 Git 对象。");
            byte[] wanted = Convert.FromHexString(packed);
            foreach (var file in Children(packDir))
            {
                string name = file.Name;
                if (!name.StartsWith("pack-", StringComparison.Ordinal) || !name.EndsWith(".pack", StringComparison.Ordinal)) continue;
                if (!Hex(name[5..^5], Width)) throw UnsafePath(file.FullName);
                string target = Path.Combine(snapshot, "pack", name);
                if (File.Exists(target) || !MayContain(Path.ChangeExtension(file.FullName, ".idx"), wanted)) continue;
                await Copy(file.FullName, target);
                // Index the snapshot from scratch. A forged hint cannot supply Git an offset,
                // change the selected commit or bypass validation of the destination pack.
                var checksum = await GitTextAsync(["index-pack", "--no-rev-index", "--threads=1", target]);
                if (name != "pack-" + Oid(checksum, Width) + ".pack") throw new InvalidDataException("视图 pack 校验失败。");
                return; // Rewalk before reading any other packs.
            }
            throw new InvalidDataException("视图中缺少所需 Git 对象，或 pack 索引已损坏。");
        }

        // An untrusted v2 index is only a negative hint. Binary-search the sorted OIDs with
        // checked file bounds. Older or missing indexes require inspecting the pack instead.
        private bool MayContain(string path, ReadOnlySpan<byte> wanted)
        {
            if (!Present(path)) return true;
            using var file = OpenViewFile(view, path);
            Span<byte> header = stackalloc byte[8 + 256 * 4];
            if (file.Length < header.Length) return true;
            file.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0xff744f6300000002UL) return true;
            long low = 0, high = BinaryPrimitives.ReadUInt32BigEndian(header[^4..]);
            if (high * wanted.Length > file.Length - header.Length) throw UnsafePath(path);
            Span<byte> oid = stackalloc byte[wanted.Length];
            while (low < high)
            {
                long middle = (low + high) / 2;
                file.Position = header.Length + middle * oid.Length;
                file.ReadExactly(oid);
                int order = oid.SequenceCompareTo(wanted);
                if (order == 0) return true;
                if (order < 0) low = middle + 1;
                else high = middle;
            }
            return false;
        }

        private async Task CopyLfsAsync()
        {
            var lfs = Path.Combine(git, "lfs");
            if (!Present(lfs)) return;
            RequireDirectory(lfs);
            var from = Path.Combine(lfs, "objects");
            if (!Present(from)) return;
            foreach (var a in Children(from))
            {
                if (!Hex(a.Name, 2)) throw UnsafePath(a.FullName);
                foreach (var b in Children(a.FullName))
                {
                    if (!Hex(b.Name, 2)) throw UnsafePath(b.FullName);
                    foreach (var file in Children(b.FullName))
                    {
                        string hash = file.Name;
                        if (!Hex(hash, 64) || !hash.StartsWith(a.Name + b.Name, StringComparison.Ordinal)) throw UnsafePath(file.FullName);
                        string dir = Path.Combine(common, "lfs", "objects", a.Name, b.Name);
                        string target = Path.Combine(dir, hash);
                        WorkspaceFiles.NoLinksBelow(common, target);
                        using var input = OpenViewFile(view, file.FullName);
                        if (Present(target))
                        {
                            using var existing = File.OpenRead(target);
                            if (existing.Length != input.Length || Convert.ToHexStringLower(await SHA256.HashDataAsync(existing, ct)) != hash)
                                throw new InvalidDataException("根仓库中的同名 LFS 对象校验失败，保留视图中的副本。");
                            continue;
                        }
                        Directory.CreateDirectory(dir);
                        string temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                        try
                        {
                            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                var buffer = new byte[65536];
                                int count;
                                while ((count = await input.ReadAsync(buffer, ct)) != 0)
                                {
                                    digest.AppendData(buffer, 0, count);
                                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                                }
                            }
                            if (Convert.ToHexStringLower(digest.GetHashAndReset()) != hash) throw new InvalidDataException("视图 LFS 对象校验失败。");
                            ct.ThrowIfCancellationRequested();
                            try { File.Move(temp, target); }
                            catch (IOException) when (File.Exists(target))
                            {
                                using var winner = File.OpenRead(target);
                                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(winner, ct)) != hash) throw;
                            }
                        }
                        finally { File.Delete(temp); }
                    }
                }
            }
        }
    }
}
