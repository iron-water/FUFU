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
    CheckpointStoreMoveStatus RefsV3Status,
    CheckpointStoreMoveStatus LegacyRefsStatus,
    CheckpointStoreMoveStatus ShadowGitStatus,
    int ForkViewsUpdated,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 工作区级路径键控存储重定位（单一事实源）：
/// 复用 <see cref="CheckpointBackends"/>、<see cref="ShadowGitHistory"/> 与 <see cref="WorkspacePool"/>
/// 的同一套路径规范化与哈希计算，避免外部复制哈希公式导致路径错位。
/// </summary>
public static class WorkspaceRelocation
{
    private const string LegacyRefsHistoryDirectoryName = "workspace-history-refs";

    public static bool HasRefsStore(string projectPath, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot)) return false;
        try
        {
            var fullData = Path.GetFullPath(dataRoot);
            return Directory.Exists(CheckpointBackends.StorePathFor(projectPath, fullData)) ||
                   Directory.Exists(LegacyRefsStorePathFor(projectPath, fullData));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool HasShadowGitStore(string projectPath, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot)) return false;
        try
        {
            return Directory.Exists(ShadowGitHistory.RepositoryPath(projectPath, Path.GetFullPath(dataRoot)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 将与 <paramref name="oldProjectPath"/> 绑定的检查点库（FuFuReFS v3 / 旧版 refs / 影子 Git）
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
            return new(CheckpointStoreMoveStatus.None, CheckpointStoreMoveStatus.None, CheckpointStoreMoveStatus.None, 0, []);

        var oldRefsV3 = CheckpointBackends.StorePathFor(oldFull, fullData);
        var newRefsV3 = CheckpointBackends.StorePathFor(newFull, fullData);
        var oldLegacyRefs = LegacyRefsStorePathFor(oldFull, fullData);
        var newLegacyRefs = LegacyRefsStorePathFor(newFull, fullData);
        var oldShadow = ShadowGitHistory.RepositoryPath(oldFull, fullData);
        var newShadow = ShadowGitHistory.RepositoryPath(newFull, fullData);

        var warnings = new List<string>();
        var movedPairs = new List<(string From, string To)>();

        CheckpointStoreMoveStatus refsV3Status;
        CheckpointStoreMoveStatus legacyRefsStatus;
        CheckpointStoreMoveStatus shadowStatus;

        try
        {
            refsV3Status = RelocateStoreDirectory(oldRefsV3, newRefsV3, "FuFuReFS v3 检查点库", dryRun, movedPairs, warnings,
                beforeMove: path => TryForgetRefsWorkspace(path, oldFull));
            legacyRefsStatus = RelocateStoreDirectory(oldLegacyRefs, newLegacyRefs, "旧版 FuFuReFS 检查点库", dryRun, movedPairs, warnings);
            shadowStatus = RelocateStoreDirectory(oldShadow, newShadow, "影子 Git 检查点库", dryRun, movedPairs, warnings);
        }
        catch
        {
            RollbackMoves(movedPairs);
            throw;
        }

        var oldRefsV3Key = Path.GetFileName(oldRefsV3);
        var newRefsV3Key = Path.GetFileName(newRefsV3);
        var refsV3Relocated = refsV3Status is CheckpointStoreMoveStatus.Moved or CheckpointStoreMoveStatus.WouldMove;
        var shadowRelocated = shadowStatus is CheckpointStoreMoveStatus.Moved or CheckpointStoreMoveStatus.WouldMove;
        var forkViewsUpdated = UpdateForkViewMetadata(
            fullData, oldFull, newFull, oldProjectId, newProjectId,
            oldRefsV3, newRefsV3, oldRefsV3Key, newRefsV3Key, refsV3Relocated,
            oldShadow, newShadow, shadowRelocated,
            dryRun, warnings);

        return new WorkspaceRelocationResult(refsV3Status, legacyRefsStatus, shadowStatus, forkViewsUpdated, warnings);
    }

    public static string RefsV3StorePathFor(string root, string dataRoot) =>
        CheckpointBackends.StorePathFor(root, Path.GetFullPath(dataRoot));

    public static string LegacyRefsStorePathFor(string root, string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), LegacyRefsHistoryDirectoryName, WorkspaceFiles.Hash(WorkspaceFiles.Key(root)));

    private static CheckpointStoreMoveStatus RelocateStoreDirectory(
        string source,
        string destination,
        string label,
        bool dryRun,
        List<(string From, string To)> movedPairs,
        List<string> warnings,
        Action<string>? beforeMove = null)
    {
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

        using (var lease = new FileStream(source + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            beforeMove?.Invoke(source);
            Directory.Move(source, destination);
        }
        movedPairs.Add((source, destination));

        // 清理原位置遗留的空闲 .lock 文件，避免空锁文件堆积。
        TryDeleteQuietly(source + ".lock");
        return CheckpointStoreMoveStatus.Moved;
    }

    private static void TryForgetRefsWorkspace(string storePath, string oldWorkspaceRoot)
    {
        try
        {
            FuFuReFS.Store.SnapshotStore.Open(storePath).ForgetWorkspace(oldWorkspaceRoot);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // 非完整初始化的目录或占位夹具忽略解绑；真实 FuFuReFS 仓会在此解绑旧路径以让新路径直接附着。
        }
    }

    private static void EnsureStoreUnlocked(string storePath, string label)
    {
        var lockFile = storePath + ".lock";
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

    private static void RollbackMoves(List<(string From, string To)> movedPairs)
    {
        for (var i = movedPairs.Count - 1; i >= 0; i--)
        {
            var (from, to) = movedPairs[i];
            try
            {
                if (Directory.Exists(to) && !Directory.Exists(from))
                    Directory.Move(to, from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static int UpdateForkViewMetadata(
        string fullData,
        string oldFull,
        string newFull,
        string? oldProjectId,
        string? newProjectId,
        string oldRefsV3,
        string newRefsV3,
        string oldRefsV3Key,
        string newRefsV3Key,
        bool refsV3Relocated,
        string oldShadow,
        string newShadow,
        bool shadowRelocated,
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
                if (refsV3Relocated && WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(sourceGit), oldRefsV3))
                {
                    sourceGit = newRefsV3;
                    changed = true;
                }
                else if (shadowRelocated && WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(sourceGit), oldShadow))
                {
                    sourceGit = newShadow;
                    changed = true;
                }

                var historyStoreKey = record.HistoryStoreKey;
                if (refsV3Relocated && string.Equals(historyStoreKey, oldRefsV3Key, StringComparison.OrdinalIgnoreCase))
                {
                    historyStoreKey = newRefsV3Key;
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

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
