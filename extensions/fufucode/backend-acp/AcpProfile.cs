namespace FuFuCode.Extensions.Acp;

/// <summary>
/// 声明式 ACP v1 后端配置档。
/// 统一扩展只描述可执行文件、参数、环境变量与能力差异，不硬编码各家私有协议或凭据逻辑。
/// </summary>
public sealed record AcpProfile(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Executables,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string>? ExtraSearchDirs = null,
    string? ExecutableEnvVar = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? CompanionExecutableEnvVar = null,
    IReadOnlyList<string>? CompanionExecutables = null,
    IReadOnlyList<string>? CompanionSearchDirs = null,
    string? LoginHint = null,
    IReadOnlyList<string>? SystemPromptMetaPath = null,
    string? Description = null,
    bool Enabled = true,
    string Source = "builtin");

/// <summary>内置 ACP 预设清单（不包含 pi：无原生 ACP；不包含 antigravity：避免与 backend.antigravity 重 ID 冲突）。</summary>
public static class AcpBuiltinProfiles
{
    public static IReadOnlyList<AcpProfile> CreateDefaults() => OperatingSystem.IsWindows()
        ? CreateWindowsDefaults()
        : CreateUnixDefaults();

    private static IReadOnlyList<AcpProfile> CreateWindowsDefaults() =>
    [
        new(
            Id: "omp",
            DisplayName: "OMP (ACP)",
            Executables: ["omp.exe"],
            Arguments: ["acp"],
            ExtraSearchDirs: [@"%LOCALAPPDATA%\Tern\omp\bin"],
            ExecutableEnvVar: "OMP_PATH",
            LoginHint: "omp login",
            Description: "Oh My Pi 原生 omp acp（stdio）；直接定位 omp.exe 以绕过 PowerShell 函数包装。"),
        new(
            Id: "dsh",
            DisplayName: "DeepSeek Harness (ACP)",
            Executables: ["dsh.exe", "dsh.cmd"],
            Arguments: ["--profile", "acp"],
            ExtraSearchDirs: [@"%APPDATA%\npm"],
            ExecutableEnvVar: "DSH_PATH",
            Description: "DSH 原生最小标准 ACP v1 profile（session/list、session/resume、session/set_config_option，无流式 delta 与附加目录）。"),
        new(
            Id: "claude",
            DisplayName: "Claude Code (claude-agent-acp)",
            Executables: ["claude-agent-acp.exe", "claude-agent-acp.cmd"],
            Arguments: [],
            ExtraSearchDirs: [@"%APPDATA%\npm"],
            ExecutableEnvVar: "CLAUDE_ACP_PATH",
            CompanionExecutableEnvVar: "CLAUDE_CODE_EXECUTABLE",
            CompanionExecutables: ["claude.exe", "claude.cmd"],
            CompanionSearchDirs: [@"%APPDATA%\npm", @"%USERPROFILE%\.local\bin"],
            LoginHint: "claude auth login",
            Description: "经 @agentclientprotocol/claude-agent-acp 桥接官方 claude CLI；优先传入官方 claude.exe，跳过个人包装脚本与 .ps1。"),
        new(
            Id: "codex",
            DisplayName: "Codex (codex-acp)",
            Executables: ["codex-acp.exe", "codex-acp.cmd"],
            Arguments: [],
            ExtraSearchDirs: [@"%APPDATA%\npm"],
            ExecutableEnvVar: "CODEX_ACP_PATH",
            LoginHint: "codex login",
            Description: "经 @zed-industries/codex-acp 桥接 Codex；若本机 config.toml 与桥版本不兼容会如实上报启动错误。"),
    ];

    private static IReadOnlyList<AcpProfile> CreateUnixDefaults() =>
    [
        new(
            Id: "omp",
            DisplayName: "OMP (ACP)",
            Executables: ["omp"],
            Arguments: ["acp"],
            ExtraSearchDirs: ["~/.local/bin", "/usr/local/bin", "/opt/homebrew/bin"],
            ExecutableEnvVar: "OMP_PATH",
            LoginHint: "omp login",
            Description: "Oh My Pi 原生 omp acp（stdio）。"),
        new(
            Id: "dsh",
            DisplayName: "DeepSeek Harness (ACP)",
            Executables: ["dsh"],
            Arguments: ["--profile", "acp"],
            ExtraSearchDirs: ["~/.local/bin", "/usr/local/bin", "/opt/homebrew/bin"],
            ExecutableEnvVar: "DSH_PATH",
            Description: "DSH 原生最小标准 ACP v1 profile。"),
        new(
            Id: "claude",
            DisplayName: "Claude Code (claude-agent-acp)",
            Executables: ["claude-agent-acp"],
            Arguments: [],
            ExtraSearchDirs: ["~/.local/bin", "/usr/local/bin", "/opt/homebrew/bin"],
            ExecutableEnvVar: "CLAUDE_ACP_PATH",
            CompanionExecutableEnvVar: "CLAUDE_CODE_EXECUTABLE",
            CompanionExecutables: ["claude"],
            CompanionSearchDirs: ["~/.local/bin", "/usr/local/bin", "/opt/homebrew/bin"],
            LoginHint: "claude auth login",
            Description: "经 @agentclientprotocol/claude-agent-acp 桥接官方 claude CLI。"),
        new(
            Id: "codex",
            DisplayName: "Codex (codex-acp)",
            Executables: ["codex-acp"],
            Arguments: [],
            ExtraSearchDirs: ["~/.local/bin", "/usr/local/bin", "/opt/homebrew/bin"],
            ExecutableEnvVar: "CODEX_ACP_PATH",
            LoginHint: "codex login",
            Description: "经 @zed-industries/codex-acp 桥接 Codex。"),
    ];
}
