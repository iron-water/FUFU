using Fumo;
using Fumo.Kernel;
using Fumo.Security;

namespace FuFuCode.Core;

public enum ProjectRelocationMode
{
    /// <summary>目标路径尚未登记：原地更新项目的路径与 path_key，保留原项目 ID 与全部会话文件位置。</summary>
    InPlace,

    /// <summary>目标路径存在一个零会话/零子分叉的空占位项目：自动吸收该空行后原地更新原项目路径。</summary>
    AbsorbEmptyTarget,

    /// <summary>目标路径已有独立会话且显式启用 --merge：搬移会话文件并将全部会话、分叉与信任并入目标项目。</summary>
    MergeIntoTarget,
}

public sealed record ProjectInventoryEntry(
    string Id,
    string Path,
    bool ExistsOnDisk,
    int SessionCount,
    int AdditionalDirectoryRefCount,
    bool HasRefsCheckpoints,
    bool HasShadowGitCheckpoints,
    ProjectTrustDecision? TrustDecision);

public sealed record ProjectRelocationOptions(bool Merge = false, bool DryRun = false);

public sealed record ProjectRelocationResult(
    bool DryRun,
    ProjectRelocationMode Mode,
    string OldProjectId,
    string EffectiveProjectId,
    string OldPath,
    string NewPath,
    int SessionsCount,
    int SessionFilesMoved,
    int ForkProjectsUpdated,
    int AdditionalDirectoryBindingsUpdated,
    bool RecentProjectsUpdated,
    bool TrustPreserved,
    bool SecurityPolicyUpdated,
    WorkspaceRelocationResult Workspace,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 项目重命名 / 挪盘无损重定位：
/// 单一事务统筹 <c>desktop.db</c>（<c>projects</c> / <c>sessions</c> / <c>session_directories</c> / <c>preferences</c>）、
/// <c>sessions/&lt;projectId&gt;/project.json</c>、工作区检查点库（FuFuReFS v3 / 旧 refs / 影子 Git）、
/// 托管分叉视图元数据以及 <c>security.json</c> 中的按项目路径键。
/// </summary>
public static class ProjectRelocation
{
    public static IReadOnlyList<ProjectInventoryEntry> ListProjects(AppDataLayout layout, DesktopMetadataStore? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var store = metadata ?? new DesktopMetadataStore(layout);
        var projects = store.ListProjects();
        var entries = new List<ProjectInventoryEntry>(projects.Count);
        foreach (var project in projects)
        {
            var exists = Directory.Exists(project.Path);
            var sessions = store.ListSessions(project.Id).Count;
            var extraRefs = store.CountAdditionalDirectoryReferences(project.Path);
            var hasRefs = WorkspaceRelocation.HasRefsStore(project.Path, layout.Root);
            var hasShadow = WorkspaceRelocation.HasShadowGitStore(project.Path, layout.Root);
            ProjectTrustDecision? trust = store.GetPreference(ProjectTrustState.PreferenceKey(project.Id)) switch
            {
                "trust" => ProjectTrustDecision.Trust,
                "deny" => ProjectTrustDecision.DoNotTrust,
                _ => null,
            };
            entries.Add(new ProjectInventoryEntry(
                project.Id,
                project.Path,
                exists,
                sessions,
                extraRefs,
                hasRefs,
                hasShadow,
                trust));
        }
        return entries;
    }

    /// <summary>按旧路径或项目 GUID 解析目标项目记录（不要求旧目录当前存在于磁盘上）。</summary>
    public static ProjectRecord ResolveSourceProject(DesktopMetadataStore metadata, string oldPathOrId)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (string.IsNullOrWhiteSpace(oldPathOrId))
            throw new ArgumentException("请提供旧项目路径或项目 ID。", nameof(oldPathOrId));

        var trimmed = oldPathOrId.Trim();
        if (metadata.TryGetProjectWithSource(trimmed) is { } byId)
        {
            if (byId.SourceId is not null)
                throw new InvalidOperationException($"'{trimmed}' 是受管分叉子视图，请直接重定位其根项目（ID: {byId.SourceId}）。");
            return byId.Project;
        }

        var normalized = AppDataLayout.NormalizePathWithoutExistence(trimmed);
        var byPath = metadata.TryGetProjectByPathWithoutExistence(normalized)
            ?? throw new KeyNotFoundException($"未在 FuFuCode 索引中找到项目：{oldPathOrId}");
        var withSource = metadata.TryGetProjectWithSource(byPath.Id);
        if (withSource?.SourceId is not null)
            throw new InvalidOperationException($"'{normalized}' 是受管分叉子视图，请直接重定位其根项目（ID: {withSource.Value.SourceId}）。");
        return byPath;
    }

    /// <summary>执行或预演（DryRun）项目路径无损重定位。</summary>
    public static ProjectRelocationResult Relocate(
        AppDataLayout layout,
        string oldPathOrId,
        string newPath,
        ProjectRelocationOptions? options = null,
        DesktopMetadataStore? metadata = null,
        IReadOnlySet<string>? hostOwnedSessionIds = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (string.IsNullOrWhiteSpace(newPath))
            throw new ArgumentException("请提供新项目目录路径。", nameof(newPath));

        options ??= new ProjectRelocationOptions();
        var store = metadata ?? new DesktopMetadataStore(layout);

        var source = ResolveSourceProject(store, oldPathOrId);
        var oldFull = AppDataLayout.NormalizePathWithoutExistence(source.Path);
        var newFull = options.DryRun
            ? AppDataLayout.NormalizePathWithoutExistence(newPath)
            : (Directory.Exists(newPath)
                ? AppDataLayout.NormalizeProjectPath(newPath)
                : throw new DirectoryNotFoundException($"目标项目目录不存在，请先在磁盘上完成目录改名或移动后再执行迁移：{AppDataLayout.NormalizePathWithoutExistence(newPath)}"));
        if (string.Equals(AppDataLayout.PathKey(oldFull), AppDataLayout.PathKey(newFull), StringComparison.Ordinal))
            throw new ArgumentException($"新旧项目路径相同，无需迁移：{newFull}");

        var sourceSessions = store.ListSessions(source.Id);
        var directSessions = sourceSessions.Where(s => string.Equals(s.ProjectId, source.Id, StringComparison.Ordinal)).ToArray();
        var (_, sourceChildForks) = store.CountProjectChildren(source.Id);
        var extraRefCount = store.CountAdditionalDirectoryReferences(oldFull);

        var existingTarget = store.TryGetProjectByPathWithoutExistence(newFull);
        ProjectRelocationMode mode;
        string effectiveProjectId;

        if (existingTarget is null)
        {
            mode = ProjectRelocationMode.InPlace;
            effectiveProjectId = source.Id;
        }
        else
        {
            var targetWithSource = store.TryGetProjectWithSource(existingTarget.Id);
            if (targetWithSource?.SourceId is not null)
                throw new InvalidOperationException($"目标路径 '{newFull}' 已被登记为受管分叉子视图，无法作为重定位目标。");

            var (targetDirectSessions, targetChildForks) = store.CountProjectChildren(existingTarget.Id);
            if (targetDirectSessions == 0 && targetChildForks == 0)
            {
                mode = ProjectRelocationMode.AbsorbEmptyTarget;
                effectiveProjectId = source.Id;
            }
            else if (!options.Merge)
            {
                throw new InvalidOperationException(
                    $"目标路径 '{newFull}' 已在索引中登记且包含 {targetDirectSessions} 条会话（及 {targetChildForks} 个分叉视图）。" +
                    "为防误并两个独立项目，默认已中止；若确认要将旧项目会话合并到该目标项目，请附加 --merge。");
            }
            else
            {
                mode = ProjectRelocationMode.MergeIntoTarget;
                effectiveProjectId = existingTarget.Id;
            }
        }

        // 校验全部受影响会话（含子分叉视图会话）的活跃文件锁（离线或宿主外部并发打开场景的最后防线）。
        var sessionsToCheck = new List<SessionRecord>(sourceSessions);
        if (existingTarget is not null && mode == ProjectRelocationMode.MergeIntoTarget)
            sessionsToCheck.AddRange(store.ListSessions(existingTarget.Id));
        var lockedSessionIds = CollectActiveSessionLeases(layout, sessionsToCheck, options.DryRun ? hostOwnedSessionIds : null);
        if (!options.DryRun && lockedSessionIds.Count > 0)
            throw new InvalidOperationException($"会话 {string.Join("、", lockedSessionIds)} 正被其他进程占用，请先关闭后再迁移项目。");

        // 合并模式预检文件名冲突并规划搬移清单。
        var plannedMoves = new List<(string From, string To, bool IsDirectory)>();
        var remappedSessionFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mode == ProjectRelocationMode.MergeIntoTarget)
        {
            PlanMergeSessionFileMoves(layout, store, source.Id, effectiveProjectId, directSessions, plannedMoves, remappedSessionFiles);
        }

        var securityWouldChange = WouldUpdateSecuritySettings(layout.Root, oldFull, newFull);

        if (options.DryRun)
        {
            var workspacePlan = WorkspaceRelocation.Relocate(
                layout.Root, oldFull, newFull, source.Id, effectiveProjectId, dryRun: true);
            var recentWouldChange = WouldUpdateRecentProjects(store, oldFull);
            var trustPresent = store.GetPreference(ProjectTrustState.PreferenceKey(source.Id)) is not null ||
                (existingTarget is not null && store.GetPreference(ProjectTrustState.PreferenceKey(existingTarget.Id)) is not null);
            var dryRunWarnings = new List<string>(workspacePlan.Warnings);
            if (!Directory.Exists(newFull))
                dryRunWarnings.Add($"预检提示：目标目录尚不存在于磁盘（{newFull}），正式迁移前请先完成目录改名或移动。");
            if (lockedSessionIds.Count > 0)
                dryRunWarnings.Add($"预检提示：会话 {string.Join("、", lockedSessionIds)} 正被其他进程占用，正式执行前需先关闭。");
            return new ProjectRelocationResult(
                DryRun: true,
                Mode: mode,
                OldProjectId: source.Id,
                EffectiveProjectId: effectiveProjectId,
                OldPath: oldFull,
                NewPath: newFull,
                SessionsCount: sourceSessions.Count,
                SessionFilesMoved: plannedMoves.Count,
                ForkProjectsUpdated: mode == ProjectRelocationMode.MergeIntoTarget ? sourceChildForks : 0,
                AdditionalDirectoryBindingsUpdated: extraRefCount,
                RecentProjectsUpdated: recentWouldChange,
                TrustPreserved: trustPresent,
                SecurityPolicyUpdated: securityWouldChange,
                Workspace: workspacePlan,
                Warnings: dryRunWarnings);
        }

        var warnings = new List<string>();
        var executedMoves = new List<(string From, string To, bool IsDirectory)>();
        DesktopMetadataStore.ProjectDbRelocationSummary dbSummary;

        try
        {
            if (mode == ProjectRelocationMode.MergeIntoTarget)
            {
                ExecutePlannedMoves(plannedMoves, executedMoves);
                dbSummary = store.MergeProjectIntoTarget(source.Id, effectiveProjectId, oldFull, newFull, remappedSessionFiles);
            }
            else
            {
                dbSummary = store.RelocateProjectInPlace(
                    source.Id,
                    oldFull,
                    newFull,
                    emptyTargetProjectIdToAbsorb: mode == ProjectRelocationMode.AbsorbEmptyTarget ? existingTarget!.Id : null);
            }
        }
        catch
        {
            RollbackExecutedMoves(executedMoves);
            throw;
        }

        // 写盘更新 project.json 标记，并清理已被吸收或搬空的旧会话目录，避免 SessionAdoption 误收养。
        SessionAdoption.WriteMarker(layout, effectiveProjectId, newFull, required: true);
        if (mode == ProjectRelocationMode.AbsorbEmptyTarget && existingTarget is not null)
        {
            TryRemoveEmptyProjectSessionDirectory(layout, existingTarget.Id);
        }
        else if (mode == ProjectRelocationMode.MergeIntoTarget)
        {
            TryRemoveEmptyProjectSessionDirectory(layout, source.Id);
        }

        // 重定位检查点库与分叉视图元数据。
        WorkspaceRelocationResult workspaceResult;
        try
        {
            workspaceResult = WorkspaceRelocation.Relocate(
                layout.Root, oldFull, newFull, source.Id, effectiveProjectId, dryRun: false);
            warnings.AddRange(workspaceResult.Warnings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"工作区检查点库未能自动迁移（老对话可正常续聊，但历史检查点回退受影响）：{ex.Message}");
            workspaceResult = new WorkspaceRelocationResult(
                CheckpointStoreMoveStatus.Failed,
                CheckpointStoreMoveStatus.Failed,
                CheckpointStoreMoveStatus.Failed,
                0,
                [ex.Message]);
        }

        // 同步更新 security.json 中的 ProjectModelGrants 与 WritableRoots。
        var securityUpdated = false;
        if (securityWouldChange)
        {
            try { securityUpdated = UpdateSecuritySettings(layout.Root, oldFull, newFull); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityPolicyException or ArgumentException)
            {
                warnings.Add($"未能更新 security.json 中的项目路径规则：{ex.Message}");
            }
        }

        return new ProjectRelocationResult(
            DryRun: false,
            Mode: mode,
            OldProjectId: source.Id,
            EffectiveProjectId: effectiveProjectId,
            OldPath: oldFull,
            NewPath: newFull,
            SessionsCount: sourceSessions.Count,
            SessionFilesMoved: executedMoves.Count,
            ForkProjectsUpdated: dbSummary.ForkProjectsUpdated,
            AdditionalDirectoryBindingsUpdated: dbSummary.AdditionalDirectoryBindingsUpdated,
            RecentProjectsUpdated: dbSummary.RecentProjectsUpdated,
            TrustPreserved: dbSummary.TrustPreserved,
            SecurityPolicyUpdated: securityUpdated,
            Workspace: workspaceResult,
            Warnings: warnings);
    }

    private static List<string> CollectActiveSessionLeases(
        AppDataLayout layout,
        IReadOnlyList<SessionRecord> sessions,
        IReadOnlySet<string>? ignoreSessionIds)
    {
        var locked = new List<string>();
        if (sessions.Count == 0) return locked;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (!seen.Add(session.Id)) continue;
            if (ignoreSessionIds is not null && ignoreSessionIds.Contains(session.Id)) continue;
            var projectDir = layout.ProjectSessionsDirectory(session.ProjectId);
            if (!Directory.Exists(projectDir)) continue;
            try
            {
                using var lease = SessionLease.Acquire(projectDir, session.Id);
            }
            catch (InvalidOperationException)
            {
                locked.Add(session.Id);
            }
        }
        return locked;
    }

    private static void PlanMergeSessionFileMoves(
        AppDataLayout layout,
        DesktopMetadataStore store,
        string sourceProjectId,
        string targetProjectId,
        IReadOnlyList<SessionRecord> directSessions,
        List<(string From, string To, bool IsDirectory)> plannedMoves,
        Dictionary<string, string> remappedSessionFiles)
    {
        var sourceFumoDir = Path.Combine(layout.ProjectSessionsDirectory(sourceProjectId), "fumo");
        var targetFumoDir = Path.Combine(layout.ProjectSessionsDirectory(targetProjectId), "fumo");

        foreach (var session in directSessions)
        {
            var expectedTarget = NativeSessionFactory.SessionFilePath(layout, targetProjectId, session.Id);
            if (store.IsSessionFileRegisteredToAnother(expectedTarget, session.Id))
                throw new IOException($"目标项目已登记同路径会话文件：{expectedTarget}");
            if (!string.IsNullOrWhiteSpace(session.FilePath) || File.Exists(NativeSessionFactory.SessionFilePath(layout, sourceProjectId, session.Id)))
                remappedSessionFiles[session.Id] = Path.GetFullPath(expectedTarget);
        }

        if (!Directory.Exists(sourceFumoDir)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceFumoDir))
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith(".", StringComparison.Ordinal)) continue;
            var isDir = Directory.Exists(entry);
            var dest = Path.Combine(targetFumoDir, name);
            if (File.Exists(dest) || Directory.Exists(dest))
                throw new IOException($"目标项目会话目录中已存在同名条目，拒绝覆盖：{dest}");
            plannedMoves.Add((entry, dest, isDir));
        }
    }

    private static void ExecutePlannedMoves(
        List<(string From, string To, bool IsDirectory)> planned,
        List<(string From, string To, bool IsDirectory)> executed)
    {
        foreach (var move in planned)
        {
            var parent = Path.GetDirectoryName(move.To);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (move.IsDirectory) Directory.Move(move.From, move.To);
            else File.Move(move.From, move.To);
            executed.Add(move);
        }
    }

    private static void RollbackExecutedMoves(List<(string From, string To, bool IsDirectory)> executed)
    {
        for (var i = executed.Count - 1; i >= 0; i--)
        {
            var (from, to, isDir) = executed[i];
            try
            {
                if (isDir)
                {
                    if (Directory.Exists(to) && !Directory.Exists(from))
                        Directory.Move(to, from);
                }
                else
                {
                    if (File.Exists(to) && !File.Exists(from))
                        File.Move(to, from);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryRemoveEmptyProjectSessionDirectory(AppDataLayout layout, string projectId)
    {
        var dir = layout.ProjectSessionsDirectory(projectId);
        if (!Directory.Exists(dir)) return;
        try
        {
            var marker = SessionAdoption.MarkerPath(layout, projectId);
            if (File.Exists(marker)) File.Delete(marker);
            var fumo = Path.Combine(dir, "fumo");
            if (Directory.Exists(fumo) && !Directory.EnumerateFileSystemEntries(fumo).Any())
                Directory.Delete(fumo);
            var locks = Path.Combine(dir, ".locks");
            if (Directory.Exists(locks))
            {
                try { Directory.Delete(locks, recursive: true); } catch { }
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool WouldUpdateRecentProjects(DesktopMetadataStore store, string oldFull)
    {
        var raw = store.GetPreference("app.recentProjects");
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            var items = System.Text.Json.JsonSerializer.Deserialize<List<string>>(raw);
            if (items is null) return false;
            var oldKey = AppDataLayout.PathKey(oldFull);
            return items.Any(item =>
            {
                if (string.IsNullOrWhiteSpace(item)) return false;
                try { return string.Equals(AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(item)), oldKey, StringComparison.Ordinal); }
                catch { return false; }
            });
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool WouldUpdateSecuritySettings(string dataRoot, string oldFull, string newFull)
    {
        var securityFile = Path.Combine(Path.GetFullPath(dataRoot), "security.json");
        if (!File.Exists(securityFile)) return false;
        try
        {
            var current = new SecurityPolicyStore(dataRoot).Current;
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var hasGrant = current.ProjectModelGrants.Keys.Any(k => comparer.Equals(NormalizeKey(k), oldFull));
            var hasWritable = current.WritableRoots.Any(r => comparer.Equals(NormalizeKey(r), oldFull));
            return hasGrant || hasWritable;
        }
        catch
        {
            return false;
        }
    }

    private static bool UpdateSecuritySettings(string dataRoot, string oldFull, string newFull)
    {
        var securityFile = Path.Combine(Path.GetFullPath(dataRoot), "security.json");
        if (!File.Exists(securityFile)) return false;
        var store = new SecurityPolicyStore(dataRoot);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var changed = false;

        store.Update(current =>
        {
            var grants = new Dictionary<string, ModelGrant>(comparer);
            ModelGrant? movedGrant = null;
            foreach (var (key, value) in current.ProjectModelGrants)
            {
                var norm = NormalizeKey(key);
                if (comparer.Equals(norm, oldFull))
                {
                    movedGrant = value;
                    changed = true;
                }
                else
                {
                    grants[norm] = value;
                }
            }
            if (movedGrant is { } g && !grants.ContainsKey(newFull))
                grants[newFull] = g;

            var roots = new List<string>(current.WritableRoots.Count);
            var seenRoots = new HashSet<string>(comparer);
            foreach (var root in current.WritableRoots)
            {
                var norm = NormalizeKey(root);
                var effective = comparer.Equals(norm, oldFull) ? newFull : root;
                if (comparer.Equals(norm, oldFull)) changed = true;
                if (seenRoots.Add(NormalizeKey(effective)))
                    roots.Add(effective);
            }

            if (!changed) return current;
            return current with
            {
                ProjectModelGrants = grants,
                WritableRoots = roots,
            };
        });

        return changed;
    }

    private static string NormalizeKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
