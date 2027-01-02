namespace FuFuCode.Setup.Engine;

public enum AuditSeverity
{
    Ok = 0,
    Info = 1,
    Warn = 2,
    Incompatible = 3
}

public sealed record AuditCheckItem(
    string CategoryId,
    string CategoryTitle,
    string Name,
    AuditSeverity Severity,
    string Summary,
    string? Detail = null);

public enum UpgradePlanMode
{
    InPlaceUpgrade = 0,
    BackupAndUpgrade = 1,
    SideBySideIsolate = 2,
    ExportReportAndAbort = 3
}

public sealed record DetectedExistingInstall(
    string InstallDir,
    string? Version,
    string? Channel,
    string DataRoot,
    bool IsLegacyInno,
    bool IsFlatAppLayout);

public sealed record EnvironmentAuditReport(
    DateTimeOffset TimestampUtc,
    IReadOnlyList<AuditCheckItem> Checks,
    DetectedExistingInstall? ExistingInstall,
    string RecommendedPerformancePreset,
    IReadOnlyList<string> DetectedShells,
    string? DetectedProxyUrl,
    bool GitHubReachable,
    bool HardwareGpuLikelyAvailable,
    bool SystemReducedMotion,
    bool IsElevated,
    bool HasHardIncompatibilities,
    IReadOnlyList<string> IncompatibilityReasons,
    IReadOnlyList<int> RunningFuFuCodePids);

public sealed class SetupConfiguration
{
    // C1: 安装与系统集成
    public string InstallDirectory { get; set; } = ResolveDefaultInstallDirectory();
    public bool UseCustomDataRoot { get; set; }
    public string CustomDataRoot { get; set; } = string.Empty;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool AddToUserPath { get; set; } = true;
    public bool RegisterUrlProtocol { get; set; } = true;
    public bool EnableFumoHostAutostart { get; set; }

    // C2: 模型端点与网络
    public string ProxyUrl { get; set; } = string.Empty;
    public bool ConfigureEndpoint { get; set; }
    public string EndpointProviderName { get; set; } = "OpenAI-Compatible";
    public string EndpointBaseUrl { get; set; } = string.Empty;
    public string EndpointApiProtocol { get; set; } = "openai-completions";
    public string EndpointModelId { get; set; } = string.Empty;
    public string EndpointApiKeyEnvVar { get; set; } = "OPENAI_API_KEY";
    public string EndpointApiKeySecret { get; set; } = string.Empty;
    public string ThinkingLevel { get; set; } = "medium";
    public bool AutoCheckUpdates { get; set; } = true;

    // C4: 性能与工作区池
    public bool SoftwareRendering { get; set; }
    public bool DisableVisualEffects { get; set; }
    public bool ReduceTerminalScrollback { get; set; }
    public bool ReduceBackgroundBrowserMemory { get; set; }
    public string WorkspacePoolRoot { get; set; } = string.Empty;
    public long? WorkspacePoolBudgetGb { get; set; }

    // C5: FUMO 内核与安全（v3.1+/3.2 现役架构）
    public string PreferredShell { get; set; } = "auto";
    public bool LoadShellProfile { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 300;
    public bool NativeWebSearch { get; set; } = true;
    public string StarryCheckpointsMode { get; set; } = "auto"; // auto | on | off
    public string DefaultApprovalLevel { get; set; } = "Full"; // Full | Automatic | Rules | Human
    public string TeamCompletionDelivery { get; set; } = "pull"; // pull | passive | followup
    public string TeamBusyOperatorSend { get; set; } = "in_turn"; // in_turn | followup
    public string TeamIdleRootSend { get; set; } = "passive"; // passive | wake
    public bool EnableSecurityPolicy { get; set; }
    public bool LoadSensitiveFilePresets { get; set; }
    public bool EnableWriteIsolation { get; set; }
    public string WritableRootsSemicolon { get; set; } = string.Empty;
    public bool TrustProjectMcpConfig { get; set; }
    public string CustomShellId { get; set; } = string.Empty;
    public string CustomShellExecutable { get; set; } = string.Empty;
    public string CustomShellAliasesCsv { get; set; } = string.Empty;

    // 兼容性升级方案（当 E6 检出不兼容项时生效）
    public UpgradePlanMode UpgradePlan { get; set; } = UpgradePlanMode.InPlaceUpgrade;

    // 完成后自毁花哨引导资源（默认勾选：完成界面初始化后自动销毁 setup/fancy；取消勾选则保留用于卸载时的花哨告别引导）
    public bool CleanupFancyGuideOnExit { get; set; } = true;

    public string ResolveEffectiveDataRoot()
    {
        if (UseCustomDataRoot && !string.IsNullOrWhiteSpace(CustomDataRoot))
            return Path.GetFullPath(CustomDataRoot.Trim());
        var env = Environment.GetEnvironmentVariable("FUFUCODE_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FuFuCode");
    }

    public static string ResolveDefaultInstallDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "FuFuCode");
}

public sealed record InstallProgressUpdate(
    string ModuleKey,
    string StageTitle,
    double Fraction,
    string Detail,
    bool ModuleCompleted = false);

public sealed record InstallExecutionResult(
    bool Succeeded,
    string InstallDirectory,
    string DataRoot,
    string AppVersion,
    int FilesExtracted,
    long BytesExtracted,
    string? BackupDirectory,
    string? ErrorMessage);

public sealed record UninstallInventory(
    string InstallDirectory,
    string DataRoot,
    long InstallDirBytes,
    long DataRootBytes,
    IReadOnlyList<string> UserInstalledExtensions,
    long UserExtensionsBytes,
    IReadOnlyList<string> SavedCredentialTargets,
    string GlobalFumoDir,
    long GlobalFumoBytes,
    IReadOnlyList<string> WorkspacePoolDirs,
    long WorkspacePoolBytes,
    bool HasDevDriveTaskOrVhdx,
    string DevDriveVhdxPath,
    long DevDriveBytes,
    bool HasFancyGuidePack,
    IReadOnlyList<int> RunningProcessIds);

public sealed class UninstallSelection
{
    public bool RemoveUserDataRoot { get; set; }
    public bool RemoveUserExtensions { get; set; }
    public bool RemoveCredentials { get; set; }
    public bool RemoveGlobalFumoDir { get; set; }
    public bool RemoveWorkspacePools { get; set; }
    public bool RemoveDevDrive { get; set; }
}

public sealed record UninstallProgressUpdate(
    string StepKey,
    string Title,
    double Fraction,
    string Detail);

public sealed record UninstallExecutionResult(
    bool Succeeded,
    IReadOnlyList<string> CleanedItems,
    IReadOnlyList<string> Warnings,
    string? PreservedExtensionsDir,
    string? ErrorMessage);
