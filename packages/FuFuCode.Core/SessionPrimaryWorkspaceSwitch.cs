using Fumo.Kernel;

namespace FuFuCode.Core;

public sealed record SessionWorkspaceSwitchOptions(
    bool KeepOldAsAdditional = false,
    bool Trust = false,
    bool CheckSessionLease = true);

public sealed record SessionWorkspaceSwitchResult(
    bool Changed,
    string SessionId,
    ProjectRecord PreviousProject,
    ProjectRecord NewProject,
    string? PreviousFilePath,
    string? NewFilePath,
    IReadOnlyList<SessionDirectoryBinding> AdditionalDirectories,
    int FilesMoved);

/// <summary>
/// 单会话主工作区热切换的唯一原子事务引擎：
/// - 保留原会话 ID、完整对话历史、草稿、标题、计费与原项目 Starry 检查点库；
/// - 仅搬移该会话自身的事件日志与资产目录到目标项目目录（失败自动回滚）；
/// - 单事务更新 desktop.db，追加 workspace-switch 边界事件以隔离跨项目 Starry 检查点；
/// - 零影响原项目或目标项目的其他任何会话。
/// </summary>
public static class SessionPrimaryWorkspaceSwitch
{
    /// <summary>解析目标路径或当前会话已绑定的附加目录别名。</summary>
    public static string ResolveTargetPath(
        DesktopMetadataStore metadata,
        string sessionId,
        string currentPrimaryPath,
        string rawPathOrAlias)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPrimaryPath);
        if (string.IsNullOrWhiteSpace(rawPathOrAlias))
            throw new ArgumentException("目标目录路径或别名不能为空。", nameof(rawPathOrAlias));

        var trimmed = rawPathOrAlias.Trim().Trim('"', '\'');
        if (trimmed.Length == 0)
            throw new ArgumentException("目标目录路径或别名不能为空。", nameof(rawPathOrAlias));

        var extras = metadata.ListSessionDirectories(sessionId);
        string? resolved = null;
        foreach (var item in extras)
        {
            if (!string.IsNullOrWhiteSpace(item.Alias) &&
                string.Equals(item.Alias, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                resolved = item.Path;
                break;
            }
        }
        if (resolved is null)
        {
            var byName = extras
                .Where(d => string.Equals(d.DisplayName, trimmed, PlatformFs.PathComparison))
                .ToArray();
            if (byName.Length == 1 && !Directory.Exists(TryNormalizeSafe(trimmed, currentPrimaryPath)))
                resolved = byName[0].Path;
        }

        var normalized = resolved is not null
            ? AppDataLayout.NormalizeProjectPath(resolved)
            : SessionDirectoryBinding.NormalizePath(trimmed, currentPrimaryPath);

        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"目标目录不存在：{normalized}");

        var leaf = Path.GetFileName(PlatformFs.TrimEndSeparators(normalized));
        if (string.Equals(leaf, ".git", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"不能将 .git 元数据目录设为主工作区：{normalized}");

        var existingTarget = metadata.TryGetProjectByPathWithoutExistence(normalized);
        if (existingTarget is not null && metadata.TryGetProjectWithSource(existingTarget.Id)?.SourceId is not null)
            throw new InvalidOperationException($"目标路径 '{normalized}' 是受管分叉子视图，不能作为独立会话主工作区。");

        return AppDataLayout.NormalizeProjectPath(normalized);
    }

    /// <summary>执行单会话主工作区原子切换（调用方须保证该会话已无活跃运行写者）。</summary>
    public static SessionWorkspaceSwitchResult Execute(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        string sessionId,
        string pathOrAlias,
        SessionWorkspaceSwitchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        options ??= new SessionWorkspaceSwitchOptions();

        var session = metadata.GetSession(sessionId);
        if (session.Backend != BackendId.NativeCSharp)
            throw new NotSupportedException("仅 FUMO 原生会话支持热切换主工作区。");

        var oldProjectWithSource = metadata.TryGetProjectWithSource(session.ProjectId);
        if (oldProjectWithSource?.SourceId is not null)
            throw new InvalidOperationException("受管分叉子工作区会话不能切换主工作区。");

        var oldProject = metadata.GetProject(session.ProjectId);
        var targetPath = ResolveTargetPath(metadata, sessionId, oldProject.Path, pathOrAlias);

        var oldKey = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(oldProject.Path));
        var targetKey = AppDataLayout.PathKey(targetPath);
        if (string.Equals(oldKey, targetKey, StringComparison.Ordinal))
        {
            return new SessionWorkspaceSwitchResult(
                Changed: false,
                SessionId: session.Id,
                PreviousProject: oldProject,
                NewProject: oldProject,
                PreviousFilePath: session.FilePath,
                NewFilePath: session.FilePath,
                AdditionalDirectories: metadata.ListSessionDirectories(session.Id),
                FilesMoved: 0);
        }

        var trustStatus = ProjectTrustState.Inspect(metadata, layout.Root, targetPath);
        if (trustStatus.RequiresDecision)
        {
            if (!options.Trust)
                throw new ProjectTrustDecisionRequiredException(trustStatus);
            ProjectTrustState.Decide(metadata, layout.Root, targetPath, ProjectTrustDecision.Trust);
        }

        var oldFumoDir = Path.Combine(layout.ProjectSessionsDirectory(oldProject.Id), "fumo");
        if (options.CheckSessionLease && Directory.Exists(oldFumoDir))
        {
            try
            {
                using var lease = SessionLease.Acquire(oldFumoDir, session.Id);
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException($"会话 {session.Id} 正被其他进程独占使用，请先关闭后再切换主工作区。");
            }
        }

        var targetProject = metadata.GetOrCreateProject(targetPath);
        var targetFumoDir = Path.Combine(layout.ProjectSessionsDirectory(targetProject.Id), "fumo");

        var sourceFile = NativeSessionFactory.SessionFilePath(layout, oldProject.Id, session.Id);
        var destFile = Path.GetFullPath(NativeSessionFactory.SessionFilePath(layout, targetProject.Id, session.Id));
        var plannedMoves = PlanSingleSessionMoves(oldFumoDir, targetFumoDir, session.Id);
        var hasFile = File.Exists(sourceFile);
        var newFilePath = hasFile || !string.IsNullOrWhiteSpace(session.FilePath) ? destFile : null;

        if (newFilePath is not null && metadata.IsSessionFileRegisteredToAnother(newFilePath, session.Id))
            throw new IOException($"目标项目已登记同路径会话文件：{newFilePath}");

        var executedMoves = new List<(string From, string To, bool IsDirectory)>(plannedMoves.Count);
        try
        {
            ExecutePlannedMoves(plannedMoves, executedMoves);
            metadata.SwitchSessionProject(
                session.Id,
                oldProject.Id,
                targetProject.Id,
                newFilePath,
                oldProject.Path,
                targetProject.Path,
                options.KeepOldAsAdditional);
        }
        catch
        {
            RollbackExecutedMoves(executedMoves);
            throw;
        }

        SessionAdoption.WriteMarker(layout, targetProject.Id, targetProject.Path, required: true);

        if (newFilePath is not null && File.Exists(newFilePath))
        {
            var log = new KernelEventLog { CurrentGenerationOnly = true };
            log.Bind(newFilePath);
            log.Append(new KernelEvent(
                KernelEventLog.WorkspaceSwitchEventKind,
                Detail: $"{oldProject.Path} -> {targetProject.Path}")
            {
                WorkspaceSwitch = new WorkspaceSwitchRecord(oldProject.Path, targetProject.Path, options.KeepOldAsAdditional),
            });
        }

        var updatedExtras = metadata.ListSessionDirectories(session.Id);
        return new SessionWorkspaceSwitchResult(
            Changed: true,
            SessionId: session.Id,
            PreviousProject: oldProject,
            NewProject: targetProject,
            PreviousFilePath: session.FilePath,
            NewFilePath: newFilePath,
            AdditionalDirectories: updatedExtras,
            FilesMoved: executedMoves.Count);
    }

    private static List<(string From, string To, bool IsDirectory)> PlanSingleSessionMoves(
        string sourceFumoDir,
        string targetFumoDir,
        string sessionId)
    {
        var planned = new List<(string From, string To, bool IsDirectory)>();
        if (!Directory.Exists(sourceFumoDir)) return planned;

        var exactFile = sessionId + ".jsonl";
        var exactAssets = sessionId + ".jsonl.assets";
        var backupPrefix = sessionId + ".jsonl.";

        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceFumoDir))
        {
            var name = Path.GetFileName(entry);
            var isMatch =
                string.Equals(name, exactFile, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, exactAssets, StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith(backupPrefix, StringComparison.OrdinalIgnoreCase) &&
                 name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
            if (!isMatch) continue;

            var isDir = Directory.Exists(entry);
            var dest = Path.Combine(targetFumoDir, name);
            if (File.Exists(dest) || Directory.Exists(dest))
                throw new IOException($"目标项目会话目录中已存在同名条目，拒绝覆盖：{dest}");
            planned.Add((entry, dest, isDir));
        }

        return planned;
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

    private static string TryNormalizeSafe(string raw, string baseDir)
    {
        try { return SessionDirectoryBinding.NormalizePath(raw, baseDir); }
        catch { return string.Empty; }
    }
}
