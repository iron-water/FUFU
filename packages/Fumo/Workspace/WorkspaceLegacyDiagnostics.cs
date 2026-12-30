using System.Security;

namespace Fumo;

/// <summary>旧版工作区数据目录的只读诊断记录。逻辑占用是普通文件长度之和，不含未跟随的链接与不可访问条目。</summary>
public sealed record LegacyWorkspaceStore(
    string Name,
    string Path,
    long LogicalBytes,
    long FileCount,
    long DirectoryCount,
    long SkippedEntries);

/// <summary>
/// 旧版 FuFuReFS 工作区目录（<c>workspace-history-refs-v3</c>、<c>labmem-workspaces-v3</c>、
/// <c>workspace-history-refs</c>、<c>labmem-workspaces</c>）的只读诊断。
/// 新版不读取这些目录的内容，也不迁移、删除或改写它们；这里只在 doctor 扫描时枚举元数据，
/// 报告绝对路径、逻辑占用与旧格式提示，跳过链接/重解析点和不可访问位置，不写任何目录。
/// </summary>
public static class WorkspaceLegacyDiagnostics
{
    public const string Message = "旧格式，新版不读取，可手动删除";

    public static IReadOnlyList<string> DirectoryNames { get; } =
    [
        "workspace-history-refs-v3",
        "labmem-workspaces-v3",
        "workspace-history-refs",
        "labmem-workspaces",
    ];

    /// <summary>只读扫描 <paramref name="dataRoot"/> 下存在的旧格式目录；路径无效或不存在时返回空列表。</summary>
    public static IReadOnlyList<LegacyWorkspaceStore> Inspect(string? dataRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return [];
        string root;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)); }
        catch (Exception error) when (IsRecoverable(error)) { return []; }

        var found = new List<LegacyWorkspaceStore>(DirectoryNames.Count);
        foreach (var name in DirectoryNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(root, name);
            var usage = InspectDirectory(path, cancellationToken);
            if (usage is null) continue;
            found.Add(new(name, path, usage.Value.Bytes, usage.Value.Files, usage.Value.Directories, usage.Value.Skipped));
        }
        return found;
    }

    /// <summary>doctor 一行的稳定文本：绝对路径、逻辑占用、旧格式提示；有跳过条目时如实标注。</summary>
    public static string Describe(LegacyWorkspaceStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var line = $"{store.Path} · 逻辑占用 {FormatBytes(store.LogicalBytes)}";
        if (store.SkippedEntries > 0)
            line += $"（跳过 {store.SkippedEntries} 个链接或不可访问条目）";
        return $"{line} · {Message}";
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 0 => "未知",
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024d:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024):0.0} MB",
        _ => $"{bytes / (1024d * 1024 * 1024):0.0} GB"
    };

    private readonly record struct Usage(long Bytes, long Files, long Directories, long Skipped);

    private static Usage? InspectDirectory(string path, CancellationToken cancellationToken)
    {
        FileAttributes rootAttributes;
        try { rootAttributes = File.GetAttributes(path); }
        catch (Exception error) when (IsRecoverable(error)) { return null; }
        if ((rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & FileAttributes.ReparsePoint) != 0) return null;

        long bytes = 0, files = 0, directories = 0, skipped = 0;
        var stack = new Stack<(string Path, bool IsRoot)>();
        stack.Push((path, true));
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, isRoot) = stack.Pop();

            DirectoryInfo info;
            try { info = new DirectoryInfo(current); }
            catch (Exception error) when (IsRecoverable(error))
            {
                if (isRoot) return null;
                skipped++;
                continue;
            }

            try
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }
            }
            catch (Exception error) when (IsRecoverable(error))
            {
                if (isRoot) return null;
                skipped++;
                continue;
            }

            directories++;
            IEnumerator<FileSystemInfo> entries;
            try { entries = info.EnumerateFileSystemInfos().GetEnumerator(); }
            catch (Exception error) when (IsRecoverable(error))
            {
                if (isRoot) return null;
                skipped++;
                continue;
            }

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileSystemInfo entry;
                    try
                    {
                        if (!entries.MoveNext()) break;
                        entry = entries.Current;
                    }
                    catch (Exception error) when (IsRecoverable(error))
                    {
                        if (isRoot) return null;
                        skipped++;
                        break;
                    }

                    FileAttributes attributes;
                    try { attributes = entry.Attributes; }
                    catch (Exception error) when (IsRecoverable(error))
                    {
                        skipped++;
                        continue;
                    }
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // 链接目标可能指向卷外或形成循环：不跟随，按未统计条目计数。
                        skipped++;
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        stack.Push((entry.FullName, false));
                        continue;
                    }

                    long length;
                    try { length = ((FileInfo)entry).Length; }
                    catch (Exception error) when (IsRecoverable(error))
                    {
                        skipped++;
                        continue;
                    }
                    bytes += length;
                    files++;
                }
            }
            finally { entries.Dispose(); }
        }

        return new Usage(bytes, files, directories, skipped);
    }

    private static bool IsRecoverable(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException;
}