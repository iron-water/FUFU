using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

internal sealed record SessionMirrorIndex(string HostId, string SessionId, string Generation,
    List<string> Pages, Dictionary<string, string> Assets);

[JsonSourceGenerationOptions(AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SessionMirrorIndex))]
internal sealed partial class SessionMirrorJsonContext : JsonSerializerContext;

public sealed partial class SessionMirrorStore
{
    private const int IndexLimit = 4 * 1024 * 1024;
    private const string Manifest = "mirror.index";

    /// <summary>
    /// Lists published IDs in ordinal order using only local manifests. An unreadable partition
    /// does not hide its healthy siblings. Read still verifies the actual page and asset contents.
    /// </summary>
    public IReadOnlyList<string> ListSessions(string hostId)
    {
        var root = HostPath(hostId);
        var host = Hosts.GetOrAdd(root, static _ => new Host());
        lock (host.Gate)
        {
            if (!DirectoryReady(root, create: false)) return [];
            var ids = new List<string>();
            foreach (var path in Directory.EnumerateDirectories(root))
            {
                var key = Path.GetFileName(path);
                if (key.Length != 64 || key.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0) continue;
                try
                {
                    if (ReadIndex(path, hostId) is { } index) ids.Add(index.SessionId);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                               or JsonException or ArgumentException)
                {
                    // No attempt to repair an invalid mirror or follow its paths during enumeration.
                }
            }
            ids.Sort(StringComparer.Ordinal);
            return ids.AsReadOnly();
        }
    }

    private static SessionMirrorIndex? ReadIndex(string path, string hostId)
    {
        if (!DirectoryReady(path, create: false)) return null;
        var head = Path.Combine(path, Manifest);
        if (!RegularFile(head)) return null;
        var index = JsonSerializer.Deserialize(ReadBytes(head, IndexLimit), SessionMirrorJsonContext.Default.SessionMirrorIndex)
            ?? throw new InvalidDataException("镜像索引为空。");
        Require(index.HostId == hostId && IsSessionId(index.SessionId) && Key(index.SessionId) == Path.GetFileName(path) &&
                Guid.TryParseExact(index.Generation, "N", out var id) &&
                id.ToString("N") == index.Generation && index.Pages is { Count: > 0 and <= MaxPages } &&
                index.Assets is { Count: <= MaxAssets }, "镜像索引与分区不符或容量超限。");
        return index;
    }

    private static Snapshot? Load(string path, string hostId, string sessionId, CancellationToken ct)
    {
        var index = ReadIndex(path, hostId);
        if (index is null) return null;
        Require(index.SessionId == sessionId, "镜像会话标识不匹配。");
        var state = new Snapshot(path, index);
        Require(DirectoryReady(state.Assets, create: false), "镜像附件目录缺失。");
        for (var i = 0; i < index.Pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = ReadBytes(PagePath(state, i), PageBytes);
            Require(index.Pages[i] == Convert.ToHexString(SHA256.HashData(bytes)), "镜像事件页校验失败。");
            var page = ParsePage(bytes, state.Cursor, PageLimit);
            Require(i == 0 || page.Events.Count > 0, "镜像包含空续页。");
            AcceptPage(state, page);
            foreach (var (name, hash) in page.Assets)
            {
                if (!index.Assets.TryGetValue(name, out var digest) || string.IsNullOrEmpty(digest))
                    throw new InvalidDataException("缺少镜像附件索引。");
                CheckDigest(hash, digest);
            }
        }
        Require(index.Assets.Count == state.Names.Count, "镜像含未引用的附件。");
        foreach (var (name, digest) in index.Assets)
        {
            ct.ThrowIfCancellationRequested();
            var asset = Path.Combine(state.Assets, Leaf(name));
            using var file = OpenRead(asset, Math.Min(MaxAssetBytes, MaxMirrorBytes - state.Bytes));
            state.Bytes += file.Length;
            Require(Convert.ToHexString(SHA256.HashData(file)) == digest, "镜像附件校验失败。");
        }
        return state;
    }

    private static string PagePath(Snapshot state, int number) => Path.Combine(state.Folder, $"{number:D5}.page");

    // Only the final rename of the index makes a page visible. An interrupted write never updates
    // an existing asset, and an orphaned page past the published count can be safely replaced.
    private static void Publish(string path, Snapshot state, Page page, Dictionary<string, byte[]> pending, CancellationToken ct)
    {
        var number = state.Index.Pages.Count;
        Require(number < MaxPages, "镜像事件页过多。");
        state.Index.Pages.Add(Convert.ToHexString(SHA256.HashData(page.Bytes)));
        var manifest = JsonSerializer.SerializeToUtf8Bytes(state.Index, SessionMirrorJsonContext.Default.SessionMirrorIndex);
        Require(manifest.Length <= IndexLimit, "镜像索引过大。");
        DirectoryReady(state.Assets, create: true);
        var created = new List<string>();
        try
        {
            foreach (var (name, bytes) in pending)
            {
                var asset = Path.Combine(state.Assets, name);
                if (RegularFile(asset))
                {
                    // Reuse only a complete orphan from an interrupted publication of the same page.
                    using var file = OpenRead(asset, MaxAssetBytes);
                    Require(file.Length == bytes.Length && Convert.ToHexString(SHA256.HashData(file)) == state.Index.Assets[name],
                        "镜像附件名冲突。");
                    continue;
                }
                AtomicWrite(asset, bytes, overwrite: false, ct);
                created.Add(asset);
            }
            var destination = PagePath(state, number);
            AtomicWrite(destination, page.Bytes, overwrite: true, ct);
            created.Add(destination);
            AtomicWrite(Path.Combine(path, Manifest), manifest, overwrite: true, ct);
        }
        catch
        {
            foreach (var file in created) TryRemove(file, directory: false);
            if (number == 0) RemoveOldGeneration(state.Folder);
            throw;
        }
    }

    private static void RemoveOldGeneration(string directory) => TryRemove(directory, directory: true);

    private static void TryRemove(string path, bool directory)
    {
        try
        {
            if (!DirectoryReady(Path.GetDirectoryName(path)!, create: false)) return;
            if (directory)
            {
                if (DirectoryReady(path, create: false)) Directory.Delete(path, recursive: true);
            }
            else if (RegularFile(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static void AtomicWrite(string target, byte[] bytes, bool overwrite, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var folder = Path.GetDirectoryName(target)!;
        Require(DirectoryReady(folder, create: false), "镜像目录已失效。");
        var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PlatformFs.PrivateFileMode;
        var owned = false;
        try
        {
            using (var file = new FileStream(temp, options))
            {
                owned = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            Require(DirectoryReady(folder, create: false) && RegularFile(temp), "写入期间镜像目录已变化。");
            if (RegularFile(target) && !overwrite) throw new IOException("镜像文件已存在。");
            File.Move(temp, target, overwrite);
            owned = false;
        }
        finally { if (owned) TryRemove(temp, directory: false); }
    }

    private static byte[] ReadBytes(string path, int max)
    {
        using var file = OpenRead(path, max);
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }

    private static FileStream OpenRead(string path, long max)
    {
        var folder = Path.GetDirectoryName(path)!;
        Require(DirectoryReady(folder, create: false) && RegularFile(path), "镜像文件缺失。");
        var handle = SessionExport.OpenRegularFile(folder, Path.GetFileName(path));
        try
        {
            var length = RandomAccess.GetLength(handle);
            Require(length > 0 && length <= max, "镜像文件为空或超出上限。");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    // Validate from the volume down, including the supplied root and dangling links. A missing
    // component is only created after its parent has passed the physical directory check.
    private static bool DirectoryReady(string path, bool create)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is not null && !DirectoryReady(parent, create)) return false;
        var attributes = Attributes(path);
        if (attributes is null)
        {
            if (!create) return false;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, PlatformFs.PrivateDirMode);
            attributes = Attributes(path);
        }
        Require((attributes & FileAttributes.Directory) == FileAttributes.Directory, "镜像目录无效。");
        return true;
    }

    private static bool RegularFile(string path)
    {
        var attributes = Attributes(path);
        if (attributes is null) return false;
        Require((attributes & FileAttributes.Directory) == 0 && !PlatformFs.TryGetNonRegularFileKind(path, out _, followSymlinks: false),
            "镜像文件必须是普通文件。");
        return true;
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            Require((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0, "禁止访问镜像目录中的链接或设备。");
            return attributes;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            Require(new FileInfo(path).LinkTarget is null, "镜像路径中含悬空链接。");
            return null;
        }
    }
}
