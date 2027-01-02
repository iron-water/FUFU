using System.Diagnostics;
using System.Text.Json;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Scans and executes the zero-leftover FuFuCode uninstallation (U0 mandatory + U1–U6 optional).
/// Never touches user repository folders (.fumo/.fufucode inside git repos) or system .NET/DWM keys.
/// </summary>
public static class UninstallExecutor
{
    public static UninstallInventory ScanInventory(string installDir, string? explicitDataRoot = null)
    {
        var fullInstall = Path.GetFullPath(installDir);
        var dataRoot = !string.IsNullOrWhiteSpace(explicitDataRoot)
            ? Path.GetFullPath(explicitDataRoot)
            : OperatingSystem.IsWindows()
                ? RegistrySetupHelper.ResolveInstallDataRoot(fullInstall)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");

        var shippedExtIds = ReadShippedExtensionIds(fullInstall);
        var userExts = new List<string>();
        long userExtBytes = 0;
        var extRoot = Path.Combine(fullInstall, "ext");
        if (Directory.Exists(extRoot))
        {
            foreach (var dir in Directory.GetDirectories(extRoot))
            {
                var id = Path.GetFileName(dir);
                if (!shippedExtIds.Contains(id))
                {
                    userExts.Add(id);
                    userExtBytes += ComputeDirectoryBytes(dir);
                }
            }
        }

        var creds = CredentialStoreHelper.EnumerateEndpointCredentialTargets();
        var globalFumo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fumo");

        var pools = DiscoverWorkspacePools(dataRoot);
        var poolBytes = pools.Sum(ComputeDirectoryBytes);

        var devDriveVhdx = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "FuFuCode Dev Drive",
            "workspace.vhdx");
        var hasDevDrive = File.Exists(devDriveVhdx);
        var devDriveBytes = hasDevDrive ? new FileInfo(devDriveVhdx).Length : 0;

        var runningPids = ProcessLifecycleHelper.FindRunningProcesses(
            Directory.Exists(fullInstall) ? fullInstall : null,
            dataRoot);

        return new UninstallInventory(
            InstallDirectory: fullInstall,
            DataRoot: dataRoot,
            InstallDirBytes: ComputeDirectoryBytes(fullInstall),
            DataRootBytes: ComputeDirectoryBytes(dataRoot),
            UserInstalledExtensions: userExts,
            UserExtensionsBytes: userExtBytes,
            SavedCredentialTargets: creds,
            GlobalFumoDir: globalFumo,
            GlobalFumoBytes: ComputeDirectoryBytes(globalFumo),
            WorkspacePoolDirs: pools,
            WorkspacePoolBytes: poolBytes,
            HasDevDriveTaskOrVhdx: hasDevDrive,
            DevDriveVhdxPath: devDriveVhdx,
            DevDriveBytes: devDriveBytes,
            HasFancyGuidePack: InstallExecutor.HasInstalledFancyGuidePack(fullInstall),
            RunningProcessIds: runningPids);
    }

    public static async Task<UninstallExecutionResult> ExecuteAsync(
        UninstallInventory inventory,
        UninstallSelection selection,
        IProgress<UninstallProgressUpdate>? progress = null,
        bool skipSystemRegistryAndTemp = false,
        CancellationToken ct = default)
    {
        var cleaned = new List<string>();
        var warnings = new List<string>();
        string? preservedExtDir = null;

        try
        {
            // U0-1: Gracefully stop running FuFuCode processes inside installDir.
            progress?.Report(new UninstallProgressUpdate("processes", "关闭运行中的进程", 0.12, "优雅停机 App / FUI / FumoHost..."));
            var stopped = await ProcessLifecycleHelper.GracefullyStopRunningProcessesAsync(inventory.InstallDirectory, inventory.DataRoot, ct);
            cleaned.AddRange(stopped);

            // U2 handling: If user chose NOT to remove user-installed extensions AND is keeping user data,
            // preserve them into <dataRoot>\preserved-ext\ before removing installDir.
            if (!selection.RemoveUserExtensions && !selection.RemoveUserDataRoot && inventory.UserInstalledExtensions.Count > 0)
            {
                progress?.Report(new UninstallProgressUpdate("extensions", "保留用户自装扩展", 0.22, $"备份 {inventory.UserInstalledExtensions.Count} 个用户扩展..."));
                preservedExtDir = Path.Combine(inventory.DataRoot, "preserved-ext");
                Directory.CreateDirectory(preservedExtDir);
                foreach (var extId in inventory.UserInstalledExtensions)
                {
                    var src = Path.Combine(inventory.InstallDirectory, "ext", extId);
                    var dst = Path.Combine(preservedExtDir, extId);
                    if (Directory.Exists(src))
                        InstallExecutor.CopyDirectoryRecursive(src, dst);
                }
                cleaned.Add($"已保留 {inventory.UserInstalledExtensions.Count} 个用户扩展至 {preservedExtDir}");
            }

            // U0-2: Delete install directory completely (versions/*, .update-old/, setup/, Uninstall.exe).
            progress?.Report(new UninstallProgressUpdate("program", "清理程序目录", 0.38, inventory.InstallDirectory));
            if (Directory.Exists(inventory.InstallDirectory))
            {
                await Task.Run(() => TryDeleteDirectory(inventory.InstallDirectory, warnings), ct);
                cleaned.Add($"程序目录：{inventory.InstallDirectory}");
            }

            // U0-3: Shortcuts, Registry (including all runtime keys), and %TEMP% footprints.
            if (!skipSystemRegistryAndTemp && OperatingSystem.IsWindows())
            {
                progress?.Report(new UninstallProgressUpdate("registry", "清理快捷方式与注册表", 0.56, "移除 PATH、协议、Toast AUMID、自启与浏览器桥..."));
                foreach (var lnk in new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FuFuCode.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FuFuCode Native.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FuFuCode.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FuFuCode Native.lnk")
                })
                {
                    if (File.Exists(lnk))
                    {
                        ShortcutHelper.TryDeleteShortcut(lnk);
                        cleaned.Add($"快捷方式：{Path.GetFileName(lnk)}");
                    }
                }

                cleaned.AddRange(RegistrySetupHelper.CleanupAllRegistryFootprints(inventory.InstallDirectory, inventory.DataRoot));
                var tempRemoved = CleanupTempFootprints();
                if (tempRemoved > 0) cleaned.Add($"%TEMP% 临时残留（{tempRemoved} 项）");
            }

            // U1: Optional user data root.
            if (selection.RemoveUserDataRoot && Directory.Exists(inventory.DataRoot))
            {
                progress?.Report(new UninstallProgressUpdate("data", "删除用户数据目录", 0.70, inventory.DataRoot));
                await Task.Run(() => TryDeleteDirectory(inventory.DataRoot, warnings), ct);
                cleaned.Add($"用户数据目录：{inventory.DataRoot}");
            }

            // U3: Optional Windows Credential Manager API keys.
            if (selection.RemoveCredentials && !skipSystemRegistryAndTemp)
            {
                progress?.Report(new UninstallProgressUpdate("credentials", "清理 Windows 凭据库", 0.78, "移除模型端点 API Key..."));
                var count = CredentialStoreHelper.DeleteAllEndpointCredentials();
                if (count > 0) cleaned.Add($"Windows 凭据库 API Key（{count} 项）");
            }

            // U4: Optional global ~/.fumo/.
            if (selection.RemoveGlobalFumoDir && Directory.Exists(inventory.GlobalFumoDir))
            {
                progress?.Report(new UninstallProgressUpdate("global-fumo", "清理全局 .fumo 目录", 0.85, inventory.GlobalFumoDir));
                await Task.Run(() => TryDeleteDirectory(inventory.GlobalFumoDir, warnings), ct);
                cleaned.Add($"全局资产目录：{inventory.GlobalFumoDir}");
            }

            // U5: Optional workspace pools.
            if (selection.RemoveWorkspacePools && inventory.WorkspacePoolDirs.Count > 0)
            {
                progress?.Report(new UninstallProgressUpdate("pools", "清理工作区缓存池", 0.91, $"{inventory.WorkspacePoolDirs.Count} 处缓存池..."));
                foreach (var pool in inventory.WorkspacePoolDirs)
                {
                    if (Directory.Exists(pool))
                    {
                        await Task.Run(() => TryDeleteDirectory(pool, warnings), ct);
                        cleaned.Add($"工作区缓存池：{pool}");
                    }
                }
            }

            // U6: Optional Dev Drive scheduled task & VHDX (requires elevation).
            if (selection.RemoveDevDrive && inventory.HasDevDriveTaskOrVhdx && OperatingSystem.IsWindows() && !skipSystemRegistryAndTemp)
            {
                progress?.Report(new UninstallProgressUpdate("devdrive", "移除 FuFuCode Dev Drive", 0.96, inventory.DevDriveVhdxPath));
                RemoveDevDrive(inventory.DevDriveVhdxPath, cleaned, warnings);
            }

            progress?.Report(new UninstallProgressUpdate("done", "卸载完成", 1.0, "已全部清理完毕"));
            return new UninstallExecutionResult(true, cleaned, warnings, preservedExtDir, null);
        }
        catch (Exception ex)
        {
            return new UninstallExecutionResult(false, cleaned, warnings, preservedExtDir, ex.Message);
        }
    }

    private static HashSet<string> ReadShippedExtensionIds(string installDir)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifestPath = Path.Combine(installDir, InstallExecutor.IntegrityManifestName);
        if (!File.Exists(manifestPath)) return ids;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("files", out var filesObj) && filesObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in filesObj.EnumerateObject())
                {
                    var norm = prop.Name.Replace('\\', '/');
                    if (norm.StartsWith("ext/", StringComparison.OrdinalIgnoreCase))
                    {
                        var segs = norm.Split('/');
                        if (segs.Length >= 2 && !string.IsNullOrWhiteSpace(segs[1]))
                            ids.Add(segs[1]);
                    }
                }
            }
        }
        catch { }
        return ids;
    }

    private static IReadOnlyList<string> DiscoverWorkspacePools(string dataRoot)
    {
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wsFile = Path.Combine(dataRoot, "workspace-root.json");
        if (File.Exists(wsFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(wsFile));
                if (doc.RootElement.TryGetProperty("root", out var r) && r.ValueKind == JsonValueKind.String)
                {
                    var p = r.GetString();
                    if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                        list.Add(Path.GetFullPath(p));
                }
            }
            catch { }
        }

        var publicFumo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Fumo");
        if (Directory.Exists(publicFumo))
            list.Add(publicFumo);

        return list.ToArray();
    }

    private static int CleanupTempFootprints()
    {
        var removed = 0;
        var temp = Path.GetTempPath();
        var currentBase = Path.GetFullPath(AppContext.BaseDirectory);
        var patterns = new[] { "fufucode*", "fumo-*", "fui-*" };

        foreach (var pat in patterns)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(temp, pat))
                {
                    var full = Path.GetFullPath(entry);
                    if (currentBase.StartsWith(full, StringComparison.OrdinalIgnoreCase) ||
                        full.StartsWith(currentBase, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        if (Directory.Exists(full)) Directory.Delete(full, true);
                        else if (File.Exists(full)) File.Delete(full);
                        removed++;
                    }
                    catch { }
                }
            }
            catch { }
        }
        return removed;
    }

    private static void RemoveDevDrive(string vhdxPath, List<string> cleaned, List<string> warnings)
    {
        try
        {
            var script = $"Dismount-DiskImage -ImagePath '{vhdxPath.Replace("'", "''")}' -ErrorAction SilentlyContinue; " +
                         "Unregister-ScheduledTask -TaskName 'FuFuCode Dev Drive' -Confirm:$false -ErrorAction SilentlyContinue; " +
                         "Unregister-ScheduledTask -TaskName 'Fufucode Dev Drive' -Confirm:$false -ErrorAction SilentlyContinue; " +
                         $"Remove-Item -LiteralPath '{Path.GetDirectoryName(vhdxPath)?.Replace("'", "''")}' -Recurse -Force -ErrorAction SilentlyContinue";
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(15000);
            cleaned.Add("FuFuCode Dev Drive 计划任务与虚拟磁盘");
        }
        catch (Exception ex)
        {
            warnings.Add($"移除 Dev Drive 未完成：{ex.Message}");
        }
    }

    private static void TryDeleteDirectory(string path, List<string> warnings)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 2)
                {
                    warnings.Add($"部分文件未能立即删除（{path}）：{ex.Message}");
                    return;
                }
                Thread.Sleep(250);
            }
        }
    }

    public static long ComputeDirectoryBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
