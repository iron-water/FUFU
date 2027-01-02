using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Performs the pre-configuration host environment audit (E1–E6) and version/data compatibility scan.
/// All checks are read-only and never echo secret values.
/// </summary>
public static class EnvironmentAuditor
{
    public const int ExpectedDesktopDbMaxSchema = 7;

    public static async Task<EnvironmentAuditReport> RunAuditAsync(
        string? targetInstallDir = null,
        string? explicitDataRoot = null,
        bool probeNetwork = true,
        CancellationToken ct = default)
    {
        var checks = new List<AuditCheckItem>();
        var incompatibilities = new List<string>();
        var existing = OperatingSystem.IsWindows() ? RegistrySetupHelper.ProbeExistingRegistryInstall() : null;
        var effectiveInstallDir = !string.IsNullOrWhiteSpace(targetInstallDir)
            ? Path.GetFullPath(targetInstallDir)
            : existing?.InstallDir ?? SetupConfiguration.ResolveDefaultInstallDirectory();
        var effectiveDataRoot = !string.IsNullOrWhiteSpace(explicitDataRoot)
            ? Path.GetFullPath(explicitDataRoot)
            : existing?.DataRoot ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FuFuCode");

        // --- E1: 硬件与系统基线 ---
        var osVer = Environment.OSVersion.Version;
        var supportsDevDrive = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        checks.Add(new AuditCheckItem("E1", "硬件与系统基线", "操作系统与架构",
            AuditSeverity.Ok,
            $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            supportsDevDrive ? "支持 Windows 11 ReFS Dev Drive" : "低于 Win11 22621，跳过 Dev Drive 创建"));

        var totalMemBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var totalMemGb = totalMemBytes / (1024.0 * 1024.0 * 1024.0);
        var perfPreset = totalMemGb <= 8.5 ? "低内存" : totalMemGb <= 16.5 ? "均衡" : "高性能";
        checks.Add(new AuditCheckItem("E1", "硬件与系统基线", "物理内存与推荐档位",
            totalMemGb < 6 ? AuditSeverity.Warn : AuditSeverity.Ok,
            $"{totalMemGb:F1} GiB（推荐预设：{perfPreset}）"));

        var reducedMotion = OperatingSystem.IsWindows() && RegistrySetupHelper.IsSystemReducedMotionEnabled();
        var isElevated = OperatingSystem.IsWindows() && RegistrySetupHelper.IsCurrentProcessElevated();
        var gpuLikely = !reducedMotion;
        checks.Add(new AuditCheckItem("E1", "硬件与系统基线", "图形动效与权限态",
            AuditSeverity.Ok,
            $"系统减少动画={(reducedMotion ? "开启（自动降级轻动效）" : "关闭")} · 当前进程={(isElevated ? "管理员提权" : "标准用户（推荐免 UAC）")}"));

        var (freeGb, fsFormat) = ProbeVolume(effectiveInstallDir);
        checks.Add(new AuditCheckItem("E1", "硬件与系统基线", "目标卷空间与文件系统",
            freeGb < 0.8 ? AuditSeverity.Warn : AuditSeverity.Ok,
            $"{fsFormat} · 可用 {freeGb:F1} GiB" + (string.Equals(fsFormat, "ReFS", StringComparison.OrdinalIgnoreCase) ? "（支持 Starry 块克隆）" : "（NTFS/通用复制回退）")));

        var symlinkOk = ProbeSymlinkCapability();
        checks.Add(new AuditCheckItem("E1", "硬件与系统基线", "符号链接与开发者模式",
            symlinkOk ? AuditSeverity.Ok : AuditSeverity.Info,
            symlinkOk ? "支持无提权创建符号链接" : "未开启开发者模式（普通使用不受影响）"));

        // --- E2: 核心运行依赖 ---
        var gitPath = FindExecutableOnPath("git.exe", "git");
        checks.Add(new AuditCheckItem("E2", "核心运行依赖", "Git",
            gitPath is not null ? AuditSeverity.Ok : AuditSeverity.Warn,
            gitPath is not null ? $"已就绪：{gitPath}" : "未检测到 Git（不影响安装，但部分仓库操作建议安装 Git）"));

        var shells = DetectInstalledShells();
        checks.Add(new AuditCheckItem("E2", "核心运行依赖", "命令解释器（Shell）",
            shells.Count > 0 ? AuditSeverity.Ok : AuditSeverity.Warn,
            shells.Count > 0 ? string.Join(" / ", shells) : "仅 cmd 兜底"));

        var runtimes = new[] { "node", "bun", "python" }
            .Where(name => FindExecutableOnPath(name + ".exe", name) is not null)
            .ToArray();
        checks.Add(new AuditCheckItem("E2", "核心运行依赖", "常见工具链探测",
            AuditSeverity.Info,
            runtimes.Length > 0 ? $"已检测到：{string.Join(", ", runtimes)}" : "未检测到 node/bun/python（FUMO 纯 C# 内核零依赖）"));

        var hasDotnet11 = DetectSystemDotnet11();
        checks.Add(new AuditCheckItem("E2", "核心运行依赖", "系统 .NET 11 运行时",
            AuditSeverity.Info,
            hasDotnet11 ? "已安装系统级 .NET 11" : "未装系统级 .NET 11（标准包自带共享 cli\\dotnet）"));

        // --- E3: 终端与可选工具链 ---
        var wtPath = FindExecutableOnPath("wt.exe");
        var extraTools = new[] { "typst", "tectonic", "xelatex", "plantuml", "wsl" }
            .Where(t => FindExecutableOnPath(t + ".exe", t) is not null)
            .ToArray();
        checks.Add(new AuditCheckItem("E3", "终端与可选工具链", "终端与可选渲染工具",
            AuditSeverity.Info,
            $"Windows Terminal={(wtPath is not null ? "已安装" : "未检测到")} · 可选工具={(extraTools.Length > 0 ? string.Join(", ", extraTools) : "无")}"));

        // --- E4: 网络、代理与凭据存在性（绝不回显密文） ---
        var proxy = Environment.GetEnvironmentVariable("HTTPS_PROXY")
            ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
            ?? Environment.GetEnvironmentVariable("ALL_PROXY");
        var ghReachable = false;
        var ghSummary = "已跳过在线探针（离线模式）";
        if (probeNetwork)
        {
            (ghReachable, ghSummary) = await ProbeGitHubAsync(proxy, ct);
        }
        checks.Add(new AuditCheckItem("E4", "网络、代理与凭据态", "代理与 GitHub 连通性",
            ghReachable || !probeNetwork ? AuditSeverity.Ok : AuditSeverity.Info,
            $"代理={(string.IsNullOrWhiteSpace(proxy) ? "直连/系统默认" : proxy)} · {ghSummary}"));

        var credTargets = CredentialStoreHelper.EnumerateEndpointCredentialTargets();
        var envKeyNames = new[] { "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GEMINI_API_KEY", "DEEPSEEK_API_KEY" }
            .Where(k => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k)))
            .ToArray();
        checks.Add(new AuditCheckItem("E4", "网络、代理与凭据态", "模型 API Key 存在性",
            AuditSeverity.Info,
            $"Windows 凭据库 {credTargets.Count} 项 · 环境变量 {(envKeyNames.Length > 0 ? string.Join(", ", envKeyNames) : "无")}（仅测有无，不回显）"));

        // --- E5: 在途进程与占用冲突 ---
        var runningPids = ProcessLifecycleHelper.FindRunningProcesses(
            Directory.Exists(effectiveInstallDir) ? effectiveInstallDir : null,
            effectiveDataRoot);
        checks.Add(new AuditCheckItem("E5", "在途进程与占用冲突", "运行中进程扫描",
            runningPids.Count > 0 ? AuditSeverity.Warn : AuditSeverity.Ok,
            runningPids.Count > 0 ? $"检测到 {runningPids.Count} 个运行中 FuFuCode 进程（安装前将自动温和关闭）" : "无占用进程冲突"));

        // --- E6: 旧安装与硬兼容性审查 ---
        if (existing is not null)
        {
            checks.Add(new AuditCheckItem("E6", "旧安装与兼容性审查", "已有安装实例",
                AuditSeverity.Info,
                $"{existing.InstallDir}（版本 {existing.Version ?? "未知"}，渠道 {existing.Channel ?? "local"}{(existing.IsLegacyInno ? "，旧 Inno 安装" : "")}{(existing.IsFlatAppLayout ? "，旧平铺 app/" : "")}）"));
        }
        else
        {
            checks.Add(new AuditCheckItem("E6", "旧安装与兼容性审查", "已有安装实例",
                AuditSeverity.Ok, "全新安装（未检测到旧版安装记录）"));
        }

        InspectDataCompatibility(effectiveDataRoot, effectiveInstallDir, checks, incompatibilities);

        return new EnvironmentAuditReport(
            TimestampUtc: DateTimeOffset.UtcNow,
            Checks: checks,
            ExistingInstall: existing,
            RecommendedPerformancePreset: perfPreset,
            DetectedShells: shells,
            DetectedProxyUrl: proxy,
            GitHubReachable: ghReachable,
            HardwareGpuLikelyAvailable: gpuLikely,
            SystemReducedMotion: reducedMotion,
            IsElevated: isElevated,
            HasHardIncompatibilities: incompatibilities.Count > 0,
            IncompatibilityReasons: incompatibilities,
            RunningFuFuCodePids: runningPids);
    }

    public static void InspectDataCompatibility(
        string dataRoot,
        string? installDir,
        List<AuditCheckItem> checks,
        List<string> incompatibilities)
    {
        if (!Directory.Exists(dataRoot))
        {
            checks.Add(new AuditCheckItem("E6", "旧安装与兼容性审查", "用户数据兼容性",
                AuditSeverity.Ok, $"数据目录尚未建立（{dataRoot}）"));
            return;
        }

        // 1. Check 1.x legacy .json session snapshots.
        var sessionsDir = Path.Combine(dataRoot, "sessions");
        if (Directory.Exists(sessionsDir))
        {
            try
            {
                var legacySnapshots = Directory.EnumerateFiles(sessionsDir, "*.json", SearchOption.AllDirectories)
                    .Where(f => !Path.GetFileName(f).Equals("project.json", StringComparison.OrdinalIgnoreCase) &&
                                !f.EndsWith(".subagents.json", StringComparison.OrdinalIgnoreCase) &&
                                Path.GetFileName(Path.GetDirectoryName(f))?.Equals("fumo", StringComparison.OrdinalIgnoreCase) == true)
                    .Take(5)
                    .ToList();
                if (legacySnapshots.Count > 0)
                    incompatibilities.Add($"检测到 FUMO 1.x 旧版 .json 会话快照（{legacySnapshots.Count}+ 个），2.x/3.x 仅读取 .jsonl 事件日志且不自动迁移。");
            }
            catch { }
        }

        // 2. Check desktop.db schema version & legacy 'pi' backend rows.
        var dbPath = Path.Combine(dataRoot, "desktop.db");
        if (File.Exists(dbPath))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
                conn.Open();
                using var verCmd = conn.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version;";
                var schemaVer = Convert.ToInt32(verCmd.ExecuteScalar());
                if (schemaVer > ExpectedDesktopDbMaxSchema)
                    incompatibilities.Add($"desktop.db Schema 版本为 v{schemaVer}，高于本安装包支持的最高版本 v{ExpectedDesktopDbMaxSchema}（降级可能拒绝打开）。");

                using var tblCmd = conn.CreateCommand();
                tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='sessions';";
                if (tblCmd.ExecuteScalar() is not null)
                {
                    using var colCmd = conn.CreateCommand();
                    colCmd.CommandText = "PRAGMA table_info(sessions);";
                    var hasBackendId = false;
                    using (var r = colCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (string.Equals(r.GetString(1), "backend_id", StringComparison.OrdinalIgnoreCase))
                            {
                                hasBackendId = true;
                                break;
                            }
                        }
                    }
                    if (hasBackendId)
                    {
                        using var piCmd = conn.CreateCommand();
                        piCmd.CommandText = "SELECT COUNT(*) FROM sessions WHERE lower(backend_id) NOT IN ('fumo','csharp','native-csharp','');";
                        var legacyBackendCount = Convert.ToInt32(piCmd.ExecuteScalar());
                        if (legacyBackendCount > 0)
                            incompatibilities.Add($"desktop.db 中包含 {legacyBackendCount} 条已退役后端会话行（如 pi），建议备份后清理或隔离并存。");
                    }
                }
            }
            catch (Exception ex)
            {
                incompatibilities.Add($"无法只读审查 desktop.db：{ex.Message}");
            }
        }

        // 3. Check JSON config schema guards.
        CheckJsonVersion(Path.Combine(dataRoot, "settings.json"), "version", maxAllowed: 1, strictExact: false, "settings.json", incompatibilities);
        CheckJsonVersion(Path.Combine(dataRoot, "ui.json"), "version", maxAllowed: 1, strictExact: true, "ui.json", incompatibilities);
        CheckJsonVersion(Path.Combine(dataRoot, "keybindings.json"), "version", maxAllowed: 1, strictExact: true, "keybindings.json", incompatibilities);

        // 4. Check security.json readability (Fail-Closed guard).
        var secPath = Path.Combine(dataRoot, "security.json");
        if (File.Exists(secPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(secPath));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    incompatibilities.Add("security.json 格式异常（将触发 Fail-Closed 阻断全部原生工具）。");
            }
            catch
            {
                incompatibilities.Add("security.json 损坏或无法解析（将触发 Fail-Closed 阻断全部原生工具）。");
            }
        }

        // 5. Check legacy Starry v3 / old workspace-views directories.
        if (Directory.Exists(Path.Combine(dataRoot, "workspace-history-starry-v3")) ||
            Directory.Exists(Path.Combine(dataRoot, "workspace-views")))
        {
            incompatibilities.Add("检测到旧版工作区存储（Starry v3 / workspace-views）；v3.1+ 统一使用 Starry.Store/4，旧库不可直接打开。");
        }

        // 6. Check installed ext/*/manifest.json sdk != 2.
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            var extRoot = Path.Combine(installDir, "ext");
            if (Directory.Exists(extRoot))
            {
                try
                {
                    foreach (var manifest in Directory.EnumerateFiles(extRoot, "manifest.json", SearchOption.AllDirectories))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        if (doc.RootElement.TryGetProperty("sdk", out var sdk) && sdk.ValueKind == JsonValueKind.Number && sdk.GetInt32() != 2)
                        {
                            incompatibilities.Add($"已装扩展 {Path.GetFileName(Path.GetDirectoryName(manifest))} 使用不兼容的 sdk={sdk.GetInt32()}（要求 sdk=2）。");
                        }
                    }
                }
                catch { }
            }
        }

        if (incompatibilities.Count == 0)
        {
            checks.Add(new AuditCheckItem("E6", "旧安装与兼容性审查", "数据与配置兼容性",
                AuditSeverity.Ok, "全部配置文件、数据库与工作区格式均与当前版本兼容"));
        }
        else
        {
            foreach (var reason in incompatibilities)
            {
                checks.Add(new AuditCheckItem("E6", "旧安装与兼容性审查", "检测到硬不兼容项",
                    AuditSeverity.Incompatible, reason));
            }
        }
    }

    public static string ExportAuditReport(EnvironmentAuditReport report, string? targetPath = null)
    {
        var path = !string.IsNullOrWhiteSpace(targetPath)
            ? Path.GetFullPath(targetPath)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"FuFuCode-Compatibility-Report-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
        return path;
    }

    private static void CheckJsonVersion(
        string path,
        string propertyName,
        int maxAllowed,
        bool strictExact,
        string displayName,
        List<string> incompatibilities)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                incompatibilities.Add($"{displayName} 根节点不是 JSON 对象。");
                return;
            }
            if (doc.RootElement.TryGetProperty(propertyName, out var v) && v.ValueKind == JsonValueKind.Number)
            {
                var ver = v.GetInt32();
                if (strictExact ? ver != maxAllowed : ver > maxAllowed)
                    incompatibilities.Add($"{displayName} 版本为 v{ver}，与当前支持的 v{maxAllowed} 不兼容。");
            }
        }
        catch
        {
            incompatibilities.Add($"{displayName} 解析失败（JSON 损坏）。");
        }
    }

    private static (double FreeGb, string FsFormat) ProbeVolume(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return (0, "Unknown");
            var drive = new DriveInfo(root);
            return (drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), drive.DriveFormat);
        }
        catch
        {
            return (0, "Unknown");
        }
    }

    private static bool ProbeSymlinkCapability()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fufucode-symprobe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "a.txt");
            var link = Path.Combine(dir, "b.txt");
            File.WriteAllText(target, "ok");
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    public static IReadOnlyList<string> DetectInstalledShells()
    {
        var found = new List<string>();
        if (FindExecutableOnPath("pwsh.exe", "pwsh") is not null ||
            File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe")))
            found.Add("pwsh");
        if (FindExecutableOnPath("powershell.exe") is not null ||
            File.Exists(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")))
            found.Add("powershell");
        if (OperatingSystem.IsWindows())
            found.Add("cmd");
        if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")) ||
            FindExecutableOnPath("bash.exe", "bash") is not null)
            found.Add("git-bash");
        return found;
    }

    private static bool DetectSystemDotnet11()
    {
        try
        {
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.NETCore.App");
            if (Directory.Exists(pf) && Directory.EnumerateDirectories(pf, "11.*").Any())
                return true;
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(root))
            {
                var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
                if (Directory.Exists(shared) && Directory.EnumerateDirectories(shared, "11.*").Any())
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static async Task<(bool Reachable, string Summary)> ProbeGitHubAsync(string? proxyUrl, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler();
            if (!string.IsNullOrWhiteSpace(proxyUrl) && Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri))
            {
                handler.Proxy = new System.Net.WebProxy(proxyUri);
                handler.UseProxy = true;
            }
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FuFuCode-Setup/3.2");
            var sw = Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://api.github.com");
            using var resp = await client.SendAsync(req, ct);
            sw.Stop();
            return (true, $"GitHub 可达（HTTP {(int)resp.StatusCode}，{sw.ElapsedMilliseconds} ms）");
        }
        catch
        {
            return (false, "GitHub 暂不可达（离线安装完全不受影响）");
        }
    }

    public static string? FindExecutableOnPath(params string[] names)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }
}
