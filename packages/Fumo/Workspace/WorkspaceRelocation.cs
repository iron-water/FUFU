using Fumo.Kernel;

namespace Fumo;

/// <summary>单个检查点存储目录在项目重定位过程中的迁移状态。</summary>
public enum CheckpointStoreMoveStatus
{
    None,
    Moved,
    WouldMove,
    SkippedConflict,
    Failed,
}

/// <summary>工作区级路径键控存储（检查点库与托管分叉视图元数据）的重定位结果。</summary>
public sealed record WorkspaceRelocationResult(
    CheckpointStoreMoveStatus RefsStatus,
    int ForkViewsUpdated,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 工作区级路径键控存储重定位（单一事实源）：
/// 复用 <see cref="CheckpointBackends"/> 与 <see cref="WorkspacePool"/>
/// 的同一套路径规范化与哈希计算，避免外部复制哈希公式导致路径错位。
/// </summary>
public static class WorkspaceRelocation
{
    public static bool HasRefsStore(string projectPath, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot)) return false;
        try
        {
            var fullData = Path.GetFullPath(dataRoot);
            return Directory.Exists(CheckpointBackends.StorePathFor(projectPath, fullData));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 将与 <paramref name="oldProjectPath"/> 绑定的检查点库（Starry v4）
    /// 与托管分叉视图元数据无损重定位至 <paramref name="newProjectPath"/>。
    /// 若目标路径已有独立检查点库，绝不覆盖，记录 <see cref="CheckpointStoreMoveStatus.SkippedConflict"/> 与告警。
    /// </summary>
    public static WorkspaceRelocationResult Relocate(
        string dataRoot,
        string oldProjectPath,
        string newProjectPath,
        string? oldProjectId = null,
        string? newProjectId = null,
        bool dryRun = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newProjectPath);

        var fullData = Path.GetFullPath(dataRoot);
        var oldFull = WorkspaceFiles.Full(oldProjectPath);
        var newFull = WorkspaceFiles.Full(newProjectPath);
        if (WorkspaceFiles.Comparer.Equals(oldFull, newFull))
            return new(CheckpointStoreMoveStatus.None, 0, []);

        var oldRefs = CheckpointBackends.StorePathFor(oldFull, fullData);
        var newRefs = CheckpointBackends.StorePathFor(newFull, fullData);
        var warnings = new List<string>();
        var refsStatus = RelocateStoreDirectory(oldRefs, newRefs, oldFull, dryRun, warnings);
        var oldRefsKey = Path.GetFileName(oldRefs);
        var newRefsKey = Path.GetFileName(newRefs);
        var refsRelocated = refsStatus is CheckpointStoreMoveStatus.Moved or CheckpointStoreMoveStatus.WouldMove;
        var forkViewsUpdated = UpdateForkViewMetadata(
            fullData, oldFull, newFull, oldProjectId, newProjectId,
            oldRefs, newRefs, oldRefsKey, newRefsKey, refsRelocated,
            dryRun, warnings);

        return new WorkspaceRelocationResult(refsStatus, forkViewsUpdated, warnings);
    }

    private static CheckpointStoreMoveStatus RelocateStoreDirectory(
        string source,
        string destination,
        string oldProject,
        bool dryRun,
        List<string> warnings)
    {
        const string label = "Starry v4 检查点库";
        if (!Directory.Exists(source)) return CheckpointStoreMoveStatus.None;
        if (WorkspaceFiles.Comparer.Equals(source, destination)) return CheckpointStoreMoveStatus.None;

        if (Directory.Exists(destination))
        {
            warnings.Add($"{label}未迁移：新路径已存在独立检查点库（保留目标库，原库留在 {source}）。");
            return CheckpointStoreMoveStatus.SkippedConflict;
        }

        // 探测主锁文件是否正被其他进程占用；避免把正在写入的检查点库半途挪走。
        EnsureStoreUnlocked(source, label);

        if (dryRun) return CheckpointStoreMoveStatus.WouldMove;

        WorkspaceFiles.NoLinks(source);
        WorkspaceFiles.NoLinks(destination);
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent)) PlatformFs.EnsurePrivateDirectory(parent);

        using var from = new FileStream(source + ".init.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var to = new FileStream(destination + ".init.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var user = new FileStream(source + ".user.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Starry.Store.SnapshotStore.Open(source).ForgetWorkspace(oldProject);
        ProjectStore.Forget(source);
        Directory.Move(source, destination);
        return CheckpointStoreMoveStatus.Moved;
    }

    private static void EnsureStoreUnlocked(string storePath, string label)
    {
        var lockFile = storePath + ".user.lock";
        if (!File.Exists(lockFile)) return;
        try
        {
            using var probe = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException($"{label}正在被其他进程使用，请先关闭相关会话后再迁移：{lockFile}", ex);
        }
    }

    private static int UpdateForkViewMetadata(
        string fullData,
        string oldFull,
        string newFull,
        string? oldProjectId,
        string? newProjectId,
        string oldRefs,
        string newRefs,
        string oldRefsKey,
        string newRefsKey,
        bool refsRelocated,
        bool dryRun,
        List<string> warnings)
    {
        var pools = new List<WorkspacePool>();
        try { pools.Add(WorkspacePool.For(fullData)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        try
        {
            if (WorkspacePool.GetProjection(fullData) is { } projection)
                pools.Add(projection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }

        var updated = 0;
        var seenFiles = new HashSet<string>(WorkspaceFiles.Comparer);
        foreach (var pool in pools)
        {
            if (!Directory.Exists(pool.Views)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(pool.Views, "*.json"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                if (!seenFiles.Add(file)) continue;
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!WorkspaceFiles.ShortId(stem)) continue;

                WorkspaceRecord record;
                try { record = WorkspaceFiles.Read<WorkspaceRecord>(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                {
                    continue;
                }

                var changed = false;
                var identity = record.Identity;
                var matchesPath = WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(identity.ProjectPath), oldFull);
                var matchesId = !string.IsNullOrWhiteSpace(oldProjectId) &&
                    string.Equals(identity.ProjectId, oldProjectId, StringComparison.Ordinal);

                if (matchesPath)
                {
                    identity = identity with { ProjectPath = newFull };
                    changed = true;
                }
                if ((matchesPath || matchesId) && !string.IsNullOrWhiteSpace(newProjectId) &&
                    !string.Equals(identity.ProjectId, newProjectId, StringComparison.Ordinal))
                {
                    identity = identity with { ProjectId = newProjectId };
                    changed = true;
                }

                var repo = record.Repository;
                if (WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(repo), oldFull))
                {
                    repo = newFull;
                    changed = true;
                }

                var sourceGit = record.SourceGit;
                if (refsRelocated && WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(sourceGit), oldRefs))
                {
                    sourceGit = newRefs;
                    changed = true;
                }

                var historyStoreKey = record.HistoryStoreKey;
                if (refsRelocated && string.Equals(historyStoreKey, oldRefsKey, StringComparison.OrdinalIgnoreCase))
                {
                    historyStoreKey = newRefsKey;
                    changed = true;
                }

                if (!changed) continue;
                updated++;
                if (!dryRun)
                {
                    try
                    {
                        var next = record with
                        {
                            Identity = identity,
                            Repository = repo,
                            SourceGit = sourceGit,
                            HistoryStoreKey = historyStoreKey,
                        };
                        WorkspaceFiles.Save(file, next);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"更新托管分叉视图元数据失败（{Path.GetFileName(file)}）：{ex.Message}");
                    }
                }
            }
        }
        return updated;
    }
}
