using Fumo.Kernel;
using System.Text.Json;

namespace Fumo;

/// <summary>检查点的规模上限只统计纳入项目库的文件。</summary>
public sealed record CheckpointLimits(int MaxFiles, long MaxTotalBytes)
{
    public static CheckpointLimits GitDefault { get; } = new(350_000, 2L << 30);
    public static CheckpointLimits NonGitDefault { get; } = new(10_000, 512L << 20);
    public static CheckpointLimits Unlimited { get; } = new(int.MaxValue, long.MaxValue);

    public bool IsUnlimited => MaxFiles == int.MaxValue && MaxTotalBytes == long.MaxValue;

    public static CheckpointLimits DefaultFor(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit) ? GitDefault : NonGitDefault;
    }

    internal void Validate()
    {
        if (MaxFiles <= 0) throw new ArgumentOutOfRangeException(nameof(MaxFiles), "检查点文件数上限必须大于 0。");
        if (MaxTotalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxTotalBytes), "检查点字节上限必须大于 0。");
    }
}

/// <summary>Windows 和 Linux 共享同一项目库。存储不可用时保留原始错误，禁止切换检查点命名空间。</summary>
public static class CheckpointBackends
{
    public const string Refs = "refs";
    internal const string RefsHistoryDirectoryName = "project-starry-v4";
    internal static string StorePathFor(string root, string dataRoot) => Path.Combine(
        Path.GetFullPath(dataRoot), RefsHistoryDirectoryName, WorkspaceFiles.Hash(WorkspaceFiles.Key(root)));

    public sealed record HistorySetup(RefsCheckpointHistory? History, string Backend, string? UnavailableReason);

    public static HistorySetup Create(string workspaceRoot, string projectRoot, string dataRoot,
        string? globalMode, string? hostOverrideMode, WorkspaceService? workspaces, string? currentCheckpoint = null)
    {
        if (!TryResolveConfiguredLimits(workspaceRoot, projectRoot, globalMode, hostOverrideMode, out var limits, out var reason))
            return new(null, Refs, reason);
        if (currentCheckpoint != null && !Guid.TryParseExact(currentCheckpoint, "N", out _))
            return new(null, Refs, "此会话的检查点不属于当前项目库。");
        RefsCheckpointHistory.TryCreate(workspaceRoot, dataRoot, out var history, out reason, workspaces, limits, currentCheckpoint);
        return new(history, Refs, reason);
    }

    /// <summary>按宿主、项目、全局设置的优先级解析检查点开关和体量上限。</summary>
    public static bool TryResolveConfiguredLimits(string workspaceRoot, string projectRoot,
        string? globalMode, string? hostOverrideMode,
        out CheckpointLimits limits, out string? unavailableReason)
    {
        limits = CheckpointLimits.DefaultFor(workspaceRoot);
        string? normalizedHost = null;
        if (!string.IsNullOrWhiteSpace(hostOverrideMode))
        {
            try { normalizedHost = FumoSettings.NormalizeCheckpointsMode(hostOverrideMode); }
            catch (ArgumentException ex) { unavailableReason = ex.Message; return false; }
        }
        if (normalizedHost == FumoSettings.CheckpointsOff)
        {
            unavailableReason = "检查点已关闭（由启动参数禁用）。";
            return false;
        }

        WorkspaceConfiguration projectConfig;
        try
        {
            projectConfig = LoadProjectConfiguration(workspaceRoot, projectRoot);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            unavailableReason = ".fumo/workspace.json 配置无效：" + ex.Message;
            return false;
        }

        string effectiveMode;
        string disabledSource;
        if (normalizedHost is not null)
        {
            effectiveMode = normalizedHost;
            disabledSource = "由启动参数禁用";
        }
        else if (!string.IsNullOrWhiteSpace(projectConfig.Checkpoints))
        {
            effectiveMode = projectConfig.Checkpoints;
            disabledSource = "由项目 .fumo/workspace.json 禁用";
        }
        else
        {
            try { effectiveMode = FumoSettings.NormalizeCheckpointsMode(globalMode); }
            catch (ArgumentException ex) { unavailableReason = ex.Message; return false; }
            disabledSource = "由全局设置禁用";
        }

        if (effectiveMode == FumoSettings.CheckpointsOff)
        {
            unavailableReason = $"检查点已关闭（{disabledSource}）。";
            return false;
        }

        var defaultLimits = effectiveMode == FumoSettings.CheckpointsOn
            ? CheckpointLimits.Unlimited
            : CheckpointLimits.DefaultFor(workspaceRoot);
        limits = new CheckpointLimits(
            projectConfig.CheckpointMaxFiles ?? defaultLimits.MaxFiles,
            projectConfig.CheckpointMaxTotalBytes ?? defaultLimits.MaxTotalBytes);
        unavailableReason = null;
        return true;
    }

    private static WorkspaceConfiguration LoadProjectConfiguration(string workspaceRoot, string projectRoot)
    {
        var workspaceConfigFile = Path.Combine(workspaceRoot, ".fumo", "workspace.json");
        if (File.Exists(workspaceConfigFile))
            return WorkspaceConfiguration.Load(workspaceRoot);
        if (!string.IsNullOrWhiteSpace(projectRoot) &&
            !WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(workspaceRoot), WorkspaceFiles.Full(projectRoot)))
        {
            var projectConfigFile = Path.Combine(projectRoot, ".fumo", "workspace.json");
            if (File.Exists(projectConfigFile))
                return WorkspaceConfiguration.Load(projectRoot);
        }
        return new WorkspaceConfiguration();
    }

    /// <summary>校验目录是否允许启用检查点；允许时返回 null，否则返回明确原因。</summary>
    public static string? DiagnoseRoot(string root, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(root)) return "工作区目录为空。";
        var fullRoot = WorkspaceFiles.Full(root);
        if (fullRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase))
            return "不能将用户 Git 元数据目录绑定为工作区。";
        var pathRoot = Path.GetPathRoot(fullRoot);
        if (!string.IsNullOrEmpty(pathRoot) &&
            WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(pathRoot)))
            return "盘根或文件系统根目录不支持检查点。";
        var repo = StorePathFor(fullRoot, dataRoot);
        if (WorkspaceFiles.Within(repo, fullRoot))
            return "检查点数据根不能位于受跟踪的工作区内。";
        if (IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.UserProfile))
            return "用户主目录不支持检查点。";
        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp) && WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(temp)))
            return "系统临时目录不支持检查点。";
        if (IsSystemDirectory(fullRoot))
            return "系统目录不支持检查点。";
        return null;
    }

    private static bool IsExactSpecialDirectory(string fullRoot, Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder);
        return !string.IsNullOrWhiteSpace(path) && WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(path));
    }

    private static bool IsSystemDirectory(string fullRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windows) && WorkspaceFiles.Within(fullRoot, WorkspaceFiles.Full(windows)))
                return true;
            return IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.ProgramFiles) ||
                   IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.ProgramFilesX86) ||
                   IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.CommonApplicationData);
        }
        if (fullRoot is "/" or "/etc" or "/usr" or "/var" or "/proc" or "/sys" or "/dev" or "/bin" or "/sbin"
            or "/lib" or "/lib64" or "/boot" or "/run" or "/root" or "/opt" or "/srv" or "/snap")
            return true;
        return WorkspaceFiles.Within(fullRoot, "/proc") ||
               WorkspaceFiles.Within(fullRoot, "/sys") ||
               WorkspaceFiles.Within(fullRoot, "/dev");
    }
}
