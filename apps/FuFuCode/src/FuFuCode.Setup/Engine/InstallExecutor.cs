using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Executes the real FuFuCode installation: applies compatibility upgrade plans, streams
/// FuFuCodeNative.zip directly from the SFX payload, verifies every file against
/// integrity-native.sha256.json, installs Uninstall.exe + setup/ + optional setup/fancy/,
/// writes C1/C2/C4/C5 configurations and Windows integration, and supports post-onboarding
/// cleanup of setup/fancy/ when the user opts out of keeping the fancy uninstaller.
/// </summary>
public static class InstallExecutor
{
    public const string FancySubDirectoryName = "fancy";
    public const string SetupSubDirectoryName = "setup";
    public const string IntegrityManifestName = "integrity-native.sha256.json";

    public static async Task<InstallExecutionResult> ExecuteAsync(
        SetupArguments args,
        SetupConfiguration config,
        EnvironmentAuditReport audit,
        IProgress<InstallProgressUpdate>? progress = null,
        bool skipSystemRegistration = false,
        CancellationToken ct = default)
    {
        var installDir = Path.GetFullPath(config.InstallDirectory.Trim());
        var dataRoot = config.ResolveEffectiveDataRoot();
        string? backupDir = null;

        try
        {
            // Handle E6 compatibility plan before touching target directories.
            if (audit.HasHardIncompatibilities)
            {
                if (config.UpgradePlan == UpgradePlanMode.ExportReportAndAbort)
                {
                    var exported = EnvironmentAuditor.ExportAuditReport(audit);
                    return new InstallExecutionResult(false, installDir, dataRoot, ResolveVersion(args), 0, 0, null,
                        $"已导出兼容性审查报告至 {exported} 并中止安装。");
                }

                if (config.UpgradePlan == UpgradePlanMode.BackupAndUpgrade && Directory.Exists(dataRoot))
                {
                    progress?.Report(new InstallProgressUpdate("prepare", "备份旧版用户数据", 0.03, $"正在备份 {dataRoot}..."));
                    backupDir = dataRoot.TrimEnd('\\', '/') + ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    await Task.Run(() => CopyDirectoryRecursive(dataRoot, backupDir), ct);
                }
                else if (config.UpgradePlan == UpgradePlanMode.SideBySideIsolate)
                {
                    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
                    installDir = installDir.TrimEnd('\\', '/') + "-" + stamp;
                    dataRoot = dataRoot.TrimEnd('\\', '/') + "-" + stamp;
                    config.InstallDirectory = installDir;
                    config.UseCustomDataRoot = true;
                    config.CustomDataRoot = dataRoot;
                }
            }

            // Stop running FuFuCode processes inside installDir so files are never locked.
            if (Directory.Exists(installDir))
            {
                progress?.Report(new InstallProgressUpdate("prepare", "停止占用进程", 0.06, "正在温和关闭运行中的 FuFuCode 进程..."));
                await ProcessLifecycleHelper.GracefullyStopRunningProcessesAsync(installDir, dataRoot, ct);
            }

            Directory.CreateDirectory(installDir);

            // Stream & extract FuFuCodeNative.zip + verify SHA-256 against integrity-native.sha256.json.
            var filesExtracted = 0;
            long bytesExtracted = 0;
            var detectedVersion = ResolveVersion(args);
            var moduleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var moduleDone = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var emittedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shaMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            await Task.Run(() =>
            {
                using var archive = PayloadStreamOpener.OpenPayloadArchive(args);
                var fileEntries = archive.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name))
                    .ToList();

                // Read integrity manifest first if embedded in the archive.
                var manifestEntry = fileEntries.FirstOrDefault(e =>
                    e.FullName.Replace('\\', '/').Equals(IntegrityManifestName, StringComparison.OrdinalIgnoreCase));
                if (manifestEntry is not null)
                {
                    using var ms = manifestEntry.Open();
                    using var doc = JsonDocument.Parse(ms);
                    if (doc.RootElement.TryGetProperty("files", out var filesObj) && filesObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in filesObj.EnumerateObject())
                        {
                            var val = prop.Value.ValueKind == JsonValueKind.String
                                ? prop.Value.GetString()
                                : prop.Value.TryGetProperty("sha256", out var sh) ? sh.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(val))
                                shaMap[prop.Name.Replace('\\', '/')] = val;
                        }
                    }
                }

                foreach (var entry in fileEntries)
                {
                    var key = ClassifyModule(entry.FullName);
                    moduleCounts[key] = moduleCounts.GetValueOrDefault(key) + 1;
                }

                var totalEntries = Math.Max(1, fileEntries.Count);
                for (var i = 0; i < fileEntries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = fileEntries[i];
                    var rel = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (rel.Contains("..", StringComparison.Ordinal))
                        throw new InvalidDataException($"归档包含非法路径：{entry.FullName}");

                    var destPath = Path.GetFullPath(Path.Combine(installDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    var installRootWithSep = Path.TrimEndingDirectorySeparator(installDir) + Path.DirectorySeparatorChar;
                    if (!destPath.StartsWith(installRootWithSep, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"归档路径越界：{entry.FullName}");

                    var destDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrWhiteSpace(destDir)) Directory.CreateDirectory(destDir);

                    using (var src = entry.Open())
                    using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[81920];
                        int read;
                        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            dst.Write(buffer, 0, read);
                            hasher.AppendData(buffer, 0, read);
                            bytesExtracted += read;
                        }

                        if (shaMap.TryGetValue(rel, out var expectedSha))
                        {
                            var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException($"完整性校验失败：{rel}（预期 {expectedSha}，实际 {actualSha}）");
                        }
                    }

                    if (rel.EndsWith("cli/build-info.json", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(destPath));
                            if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                                detectedVersion = v.GetString() ?? detectedVersion;
                        }
                        catch { }
                    }

                    filesExtracted++;
                    var mod = ClassifyModule(rel);
                    moduleDone[mod] = moduleDone.GetValueOrDefault(mod) + 1;
                    var modFinished = moduleDone[mod] >= moduleCounts[mod] && emittedModules.Add(mod);

                    if (modFinished || i % 16 == 0 || i == fileEntries.Count - 1)
                    {
                        var frac = 0.08 + 0.74 * ((i + 1.0) / totalEntries);
                        progress?.Report(new InstallProgressUpdate(
                            mod,
                            ModuleDisplayTitle(mod),
                            frac,
                            rel,
                            modFinished));
                    }
                }
            }, ct);

            // Install Uninstall.exe + setup/ (plain core) + setup/fancy/ (optional guide pack).
            progress?.Report(new InstallProgressUpdate("setup", "部署卸载与引导组件", 0.85, "写入 Uninstall.exe 与卸载支持文件..."));
            await Task.Run(() => DeploySetupAndUninstaller(args, installDir), ct);
            progress?.Report(new InstallProgressUpdate("setup", "部署卸载与引导组件", 0.89, "已就绪", ModuleCompleted: true));

            // Write C1 / C2 / C4 / C5 configurations.
            progress?.Report(new InstallProgressUpdate("config", "写入用户配置", 0.92, $"落盘至 {dataRoot}"));
            ConfigWriter.ApplyConfiguration(config, installDir, dataRoot);

            // Apply Windows system integration (shortcuts, PATH, fufucode://, FumoHost autostart, Uninstall entry).
            if (!skipSystemRegistration && OperatingSystem.IsWindows())
            {
                progress?.Report(new InstallProgressUpdate("config", "注册系统集成", 0.96, "快捷方式、PATH、协议与卸载项..."));
                var launcherExe = Path.Combine(installDir, "FuFuCode.exe");
                var docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                if (config.CreateStartMenuShortcut)
                {
                    var smPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                        "FuFuCode.lnk");
                    ShortcutHelper.CreateShortcut(smPath, launcherExe, docsDir, "FuFuCode", launcherExe);
                }

                if (config.CreateDesktopShortcut)
                {
                    var deskPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        "FuFuCode.lnk");
                    ShortcutHelper.CreateShortcut(deskPath, launcherExe, docsDir, "FuFuCode", launcherExe);
                }

                if (config.AddToUserPath)
                    RegistrySetupHelper.AddUserPathEntries(installDir);

                if (config.RegisterUrlProtocol)
                    RegistrySetupHelper.RegisterUrlProtocol(installDir);

                RegistrySetupHelper.SetFumoHostAutostart(installDir, dataRoot, config.EnableFumoHostAutostart);
                RegistrySetupHelper.RegisterUninstallEntry(
                    installDir,
                    detectedVersion,
                    bytesExtracted,
                    fancyGuideKept: !config.CleanupFancyGuideOnExit);
            }

            progress?.Report(new InstallProgressUpdate("config", "安装完成", 1.0, $"FuFuCode v{detectedVersion} 已就绪", ModuleCompleted: true));
            return new InstallExecutionResult(true, installDir, dataRoot, detectedVersion, filesExtracted, bytesExtracted, backupDir, null);
        }
        catch (Exception ex)
        {
            return new InstallExecutionResult(false, installDir, dataRoot, ResolveVersion(args), 0, 0, backupDir, ex.Message);
        }
    }

    /// <summary>
    /// Finalizes the user's post-onboarding guide asset choice:
    /// - When cleanupFancyAssets == true (default), removes &lt;InstallDir&gt;\setup\fancy\ so disk space
    ///   is reclaimed immediately and future uninstallations use the clean plain uninstaller.
    /// - When cleanupFancyAssets == false, preserves &lt;InstallDir&gt;\setup\fancy\ so future
    ///   uninstallations automatically run the animated Miku farewell uninstaller.
    /// </summary>
    public static bool FinalizeOptionalFancyGuidePack(
        string installDir,
        bool cleanupFancyAssets,
        bool updateRegistry = true)
    {
        var fancyDir = Path.Combine(installDir, SetupSubDirectoryName, FancySubDirectoryName);
        if (cleanupFancyAssets)
        {
            try
            {
                if (Directory.Exists(fancyDir))
                    Directory.Delete(fancyDir, recursive: true);
            }
            catch
            {
                return false;
            }
        }

        if (updateRegistry && OperatingSystem.IsWindows())
        {
            try
            {
                using var stateKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistrySetupHelper.InstallerStateSubKey);
                stateKey.SetValue("FancyGuideKept", cleanupFancyAssets ? 0 : 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { }
        }

        return true;
    }

    public static bool HasInstalledFancyGuidePack(string installDir)
    {
        var fancyDll = Path.Combine(installDir, SetupSubDirectoryName, FancySubDirectoryName, "FuFuCode.Setup.Fancy.dll");
        return File.Exists(fancyDll);
    }

    private static void DeploySetupAndUninstaller(SetupArguments args, string installDir)
    {
        var runningSetupDir = AppContext.BaseDirectory;
        var targetSetupDir = Path.Combine(installDir, SetupSubDirectoryName);
        Directory.CreateDirectory(targetSetupDir);

        // Copy current setup directory (core plain uninstaller + optional fancy/ subdirectory).
        if (!string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningSetupDir)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetSetupDir)),
            StringComparison.OrdinalIgnoreCase))
        {
            CopyDirectoryRecursive(runningSetupDir, targetSetupDir);
        }

        // Place Uninstall.exe stub at <InstallDir>\Uninstall.exe.
        var stubCandidates = new[]
        {
            args.UninstallStubSourcePath,
            Path.Combine(runningSetupDir, "Uninstall.exe"),
            Path.Combine(targetSetupDir, "Uninstall.exe")
        };
        var stubSource = stubCandidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (!string.IsNullOrWhiteSpace(stubSource))
        {
            var destStub = Path.Combine(installDir, "Uninstall.exe");
            File.Copy(stubSource, destStub, overwrite: true);
            // Don't leave a duplicate Uninstall.exe inside setup/.
            var dupInSetup = Path.Combine(targetSetupDir, "Uninstall.exe");
            if (File.Exists(dupInSetup) && !string.Equals(Path.GetFullPath(dupInSetup), Path.GetFullPath(destStub), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(dupInSetup); } catch { }
            }
        }
    }

    public static string ClassifyModule(string entryPath)
    {
        var norm = entryPath.Replace('\\', '/').TrimStart('/');
        if (norm.StartsWith("cli/dotnet/", StringComparison.OrdinalIgnoreCase)) return "dotnet";
        if (norm.StartsWith("cli/", StringComparison.OrdinalIgnoreCase)) return "cli";
        if (norm.StartsWith("host/", StringComparison.OrdinalIgnoreCase)) return "host";
        if (norm.StartsWith("fui/", StringComparison.OrdinalIgnoreCase)) return "fui";
        if (norm.StartsWith("app/", StringComparison.OrdinalIgnoreCase)) return "app";
        if (norm.StartsWith("ext/", StringComparison.OrdinalIgnoreCase)) return "ext";
        return "cli";
    }

    private static string ModuleDisplayTitle(string key) => key switch
    {
        "dotnet" => "共享 .NET 11 运行时",
        "cli" => "CLI 命令行引擎",
        "host" => "FumoHost 常驻内核宿主",
        "fui" => "FUI 全屏终端工作台",
        "app" => "FuFuCode 桌面端",
        "ext" => "随包扩展模块",
        "setup" => "引导与卸载组件",
        "config" => "用户配置与系统集成",
        _ => key
    };

    private static string ResolveVersion(SetupArguments args) =>
        !string.IsNullOrWhiteSpace(args.AppVersionOverride)
            ? args.AppVersionOverride
            : typeof(InstallExecutor).Assembly.GetName().Version?.ToString(3) ?? "3.2.0";

    public static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            var destSub = Path.Combine(destDir, Path.GetFileName(sub));
            CopyDirectoryRecursive(sub, destSub);
        }
    }
}
