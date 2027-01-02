using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Manages per-user Windows registry integration for installation and complete zero-leftover uninstallation:
/// user PATH (fui ordered before cli + WM_SETTINGCHANGE), Uninstall entry, fufucode:// protocol,
/// optional FumoHost logon startup, and removal of all runtime-created registry keys.
/// </summary>
[SupportedOSPlatform("windows")]
public static class RegistrySetupHelper
{
    public const string UninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FuFuCode_Native";
    public const string LegacyInnoUninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7C4D2E31-5B60-4F27-9F0E-2A6C1D8B3E54}_is1";
    public const string InstallerStateSubKey = @"Software\FuFuCode\Installer\Native";
    public const string FuFuCodeRootSubKey = @"Software\FuFuCode";
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string EnvironmentSubKey = "Environment";

    private static readonly string[] BrowserNativeMessagingKeys =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\sh.fufucode.browser",
        @"Software\Microsoft\Edge\NativeMessagingHosts\sh.fufucode.browser",
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\sh.fufucode.browser",
        @"Software\Chromium\NativeMessagingHosts\sh.fufucode.browser"
    ];

    public static bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008 /* TOKEN_QUERY */, out var token))
            return false;
        try
        {
            var size = Marshal.SizeOf<int>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 20 /* TokenElevation */, buffer, (uint)size, out _))
                    return false;
                return Marshal.ReadInt32(buffer) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public static bool IsSystemReducedMotionEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var enabled = true;
        if (SystemParametersInfoW(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref enabled, 0))
            return !enabled;
        return false;
    }

    public static bool DirectoryRequiresElevation(string targetDirectory)
    {
        try
        {
            var probeDir = Path.GetFullPath(targetDirectory);
            while (!string.IsNullOrWhiteSpace(probeDir) && !Directory.Exists(probeDir))
            {
                var parent = Path.GetDirectoryName(probeDir);
                if (string.IsNullOrWhiteSpace(parent) || parent == probeDir) break;
                probeDir = parent;
            }
            if (string.IsNullOrWhiteSpace(probeDir) || !Directory.Exists(probeDir))
                return false;

            var probeFile = Path.Combine(probeDir, ".fufucode-write-probe-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probeFile, 16, FileOptions.DeleteOnClose)) { }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void RegisterUninstallEntry(
        string installDir,
        string appVersion,
        long estimatedSizeBytes,
        bool fancyGuideKept)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallSubKey);
        var uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
        var launcherPath = Path.Combine(installDir, "FuFuCode.exe");
        key.SetValue("DisplayName", "FuFuCode");
        key.SetValue("DisplayVersion", appVersion);
        key.SetValue("Publisher", "FuFuCode");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", launcherPath);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\"");
        key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" --silent");
        key.SetValue("EstimatedSize", (int)Math.Clamp(estimatedSizeBytes / 1024, 1, int.MaxValue), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));

        using var stateKey = Registry.CurrentUser.CreateSubKey(InstallerStateSubKey);
        stateKey.SetValue("InstallLocation", installDir);
        stateKey.SetValue("Version", appVersion);
        stateKey.SetValue("FancyGuideKept", fancyGuideKept ? 1 : 0, RegistryValueKind.DWord);

        // Migrate away from legacy Inno Setup entry if it pointed to the same directory.
        TryRemoveMatchingLegacyInnoKey(installDir);
    }

    public static void RegisterUrlProtocol(string installDir)
    {
        var appExe = Path.Combine(installDir, "app", "FuFuCode.App.exe");
        using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\fufucode");
        root.SetValue(null, "URL:FuFuCode Session");
        root.SetValue("URL Protocol", string.Empty);
        using var cmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\fufucode\shell\open\command");
        cmd.SetValue(null, $"\"{appExe}\" \"%1\"");
    }

    public static void SetFumoHostAutostart(string installDir, string dataRoot, bool enable)
    {
        var valueName = ComputeFumoHostRunValueName(dataRoot);
        using var runKey = Registry.CurrentUser.CreateSubKey(RunSubKey);
        if (!enable)
        {
            runKey.DeleteValue(valueName, throwOnMissingValue: false);
            return;
        }
        var hostExe = Path.Combine(installDir, "host", "FumoHost.exe");
        var defaultDataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");
        var cmd = CanonicalPath(dataRoot) == CanonicalPath(defaultDataRoot)
            ? $"\"{hostExe}\""
            : $"\"{hostExe}\" --app-data \"{dataRoot}\"";
        runKey.SetValue(valueName, cmd, RegistryValueKind.String);
    }

    public static string ComputeFumoHostRunValueName(string dataRoot)
    {
        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");
        if (CanonicalPath(dataRoot) == CanonicalPath(defaultRoot))
            return "FumoHost";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalPath(dataRoot))))[..8].ToLowerInvariant();
        return "FumoHost." + hash;
    }

    /// <summary>
    /// Adds fui and cli directories to HKCU\Environment\Path, keeping fui ahead of cli and preserving
    /// all existing entries including %VAR% expansions.
    /// </summary>
    public static void AddUserPathEntries(string installDir)
    {
        var fuiPath = Path.Combine(installDir, "fui");
        var cliPath = Path.Combine(installDir, "cli");

        using var envKey = Registry.CurrentUser.CreateSubKey(EnvironmentSubKey);
        var current = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
        var updated = BuildPathWithEntries(current, fuiPath, cliPath, out var addedFui, out var addedCli);

        if (!string.Equals(current, updated, StringComparison.Ordinal))
        {
            envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
            BroadcastEnvironmentChange();
        }

        using var stateKey = Registry.CurrentUser.CreateSubKey(InstallerStateSubKey);
        if (addedFui) stateKey.SetValue("FuiPathAdded", fuiPath);
        if (addedCli) stateKey.SetValue("CliPathAdded", cliPath);
    }

    public static string BuildPathWithEntries(
        string currentPath,
        string fuiPath,
        string cliPath,
        out bool addedFui,
        out bool addedCli)
    {
        var parts = SplitPathEntries(currentPath);
        var canonFui = CanonicalPath(fuiPath);
        var canonCli = CanonicalPath(cliPath);
        var hasFui = parts.Any(p => CanonicalPath(p) == canonFui);
        var hasCli = parts.Any(p => CanonicalPath(p) == canonCli);
        addedFui = !hasFui;
        addedCli = !hasCli;

        if (!hasFui) parts.Add(fuiPath);
        if (!hasCli) parts.Add(cliPath);

        // Ensure fui precedes cli when both exist.
        var idxFui = parts.FindIndex(p => CanonicalPath(p) == canonFui);
        var idxCli = parts.FindIndex(p => CanonicalPath(p) == canonCli);
        if (idxFui > idxCli && idxCli >= 0)
        {
            var item = parts[idxFui];
            parts.RemoveAt(idxFui);
            parts.Insert(idxCli, item);
        }

        return string.Join(';', parts);
    }

    public static string RemovePathEntries(string currentPath, IEnumerable<string> targetsToRemove, out int removedCount)
    {
        var removeSet = targetsToRemove
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(CanonicalPath)
            .ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        removedCount = 0;

        foreach (var entry in SplitPathEntries(currentPath))
        {
            if (removeSet.Contains(CanonicalPath(entry)))
                removedCount++;
            else
                kept.Add(entry);
        }
        return string.Join(';', kept);
    }

    public static IReadOnlyList<string> CleanupAllRegistryFootprints(string installDir, string dataRoot)
    {
        var cleaned = new List<string>();

        // 1. User PATH (remove installDir\fui, installDir\cli, and recorded markers).
        var targets = new List<string>
        {
            Path.Combine(installDir, "fui"),
            Path.Combine(installDir, "cli")
        };
        using (var stateKey = Registry.CurrentUser.OpenSubKey(InstallerStateSubKey))
        {
            if (stateKey?.GetValue("FuiPathAdded") is string f) targets.Add(f);
            if (stateKey?.GetValue("CliPathAdded") is string c) targets.Add(c);
        }
        using (var envKey = Registry.CurrentUser.OpenSubKey(EnvironmentSubKey, writable: true))
        {
            if (envKey is not null)
            {
                var current = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
                var updated = RemovePathEntries(current, targets, out var removed);
                if (removed > 0)
                {
                    envKey.SetValue("Path", updated, RegistryValueKind.ExpandString);
                    BroadcastEnvironmentChange();
                    cleaned.Add($"用户 PATH（移除 {removed} 项）");
                }
            }
        }

        // 2. Uninstall keys (new + legacy Inno).
        if (TryDeleteSubKeyTree(UninstallSubKey)) cleaned.Add($"HKCU\\{UninstallSubKey}");
        if (TryRemoveMatchingLegacyInnoKey(installDir)) cleaned.Add($"HKCU\\{LegacyInnoUninstallSubKey}");

        // 3. Entire HKCU\Software\FuFuCode tree (no empty parent shell left).
        if (TryDeleteSubKeyTree(FuFuCodeRootSubKey)) cleaned.Add($"HKCU\\{FuFuCodeRootSubKey}");

        // 4. URL protocol + runtime-registered approval protocol + Toast AppUserModelId.
        foreach (var clsKey in new[]
        {
            @"Software\Classes\fufucode",
            @"Software\Classes\fufucode-approval",
            @"Software\Classes\AppUserModelId\FuFuCode.Desktop"
        })
        {
            if (TryDeleteSubKeyTree(clsKey)) cleaned.Add($"HKCU\\{clsKey}");
        }

        // 5. FumoHost logon autostart entries (both default and data-root scoped).
        using (var runKey = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true))
        {
            if (runKey is not null)
            {
                var runName = ComputeFumoHostRunValueName(dataRoot);
                foreach (var candidate in new[] { runName, "FumoHost" }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (runKey.GetValue(candidate) is string cmd &&
                        (cmd.Contains(installDir, StringComparison.OrdinalIgnoreCase) ||
                         cmd.Contains(dataRoot, StringComparison.OrdinalIgnoreCase) ||
                         candidate.Equals(runName, StringComparison.OrdinalIgnoreCase)))
                    {
                        runKey.DeleteValue(candidate, throwOnMissingValue: false);
                        cleaned.Add($"HKCU\\{RunSubKey}\\{candidate}");
                    }
                }
            }
        }

        // 6. Browser NativeMessagingHosts entries (Chrome / Edge / Brave / Chromium).
        foreach (var nmKey in BrowserNativeMessagingKeys)
        {
            if (TryDeleteSubKeyTree(nmKey)) cleaned.Add($"HKCU\\{nmKey}");
        }

        return cleaned;
    }

    public static DetectedExistingInstall? ProbeExistingRegistryInstall()
    {
        foreach (var (subKey, isLegacy) in new[] { (UninstallSubKey, false), (LegacyInnoUninstallSubKey, true) })
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey);
            if (key is null) continue;
            var loc = key.GetValue("InstallLocation")?.ToString()?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(loc) || !Directory.Exists(loc)) continue;
            var ver = key.GetValue("DisplayVersion")?.ToString();
            return BuildDetectedInstall(loc, ver, isLegacy);
        }

        foreach (var dir in new[]
        {
            SetupConfiguration.ResolveDefaultInstallDirectory(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "FuFuCode Native")
        })
        {
            if (Directory.Exists(dir) && (File.Exists(Path.Combine(dir, "FuFuCode.exe")) || Directory.Exists(Path.Combine(dir, "app"))))
                return BuildDetectedInstall(dir, null, isLegacy: dir.EndsWith("Native", StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private static DetectedExistingInstall BuildDetectedInstall(string installDir, string? regVersion, bool isLegacy)
    {
        var dataRoot = ResolveInstallDataRoot(installDir);
        string? version = regVersion;
        string? channel = null;

        var buildInfoCandidates = new[]
        {
            Path.Combine(installDir, "cli", "build-info.json"),
            Path.Combine(installDir, "app", "build-info.json")
        };
        foreach (var path in buildInfoCandidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String)
                    version = v.GetString() ?? version;
                if (doc.RootElement.TryGetProperty("channel", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String)
                    channel = c.GetString();
                break;
            }
            catch { }
        }

        var isFlatApp = File.Exists(Path.Combine(installDir, "app", "FuFuCode.App.dll")) &&
                        !File.Exists(Path.Combine(installDir, "app", "current.txt"));

        return new DetectedExistingInstall(installDir, version, channel, dataRoot, isLegacy, isFlatApp);
    }

    public static string ResolveInstallDataRoot(string installDir)
    {
        var marker = Path.Combine(installDir, "data-root.txt");
        if (File.Exists(marker))
        {
            try
            {
                var raw = File.ReadAllText(marker).Trim().TrimStart('\uFEFF');
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    if (Path.IsPathRooted(raw)) return Path.GetFullPath(raw);
                    return Path.GetFullPath(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        raw));
                }
            }
            catch { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");
    }

    public static bool TryRelaunchElevated(string rawArguments)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return false;
            var psi = new ProcessStartInfo(exe)
            {
                Arguments = rawArguments,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryRemoveMatchingLegacyInnoKey(string installDir)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyInnoUninstallSubKey);
            if (key is null) return false;
            var loc = key.GetValue("InstallLocation")?.ToString()?.Trim().Trim('"') ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(loc) && CanonicalPath(loc) != CanonicalPath(installDir))
                return false;
        }
        catch { return false; }

        return TryDeleteSubKeyTree(LegacyInnoUninstallSubKey);
    }

    private static bool TryDeleteSubKeyTree(string subKey)
    {
        try
        {
            using var existing = Registry.CurrentUser.OpenSubKey(subKey);
            if (existing is null) return false;
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> SplitPathEntries(string pathValue)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(pathValue)) return list;
        foreach (var raw in pathValue.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            list.Add(raw);
        }
        return list;
    }

    public static string CanonicalPath(string value)
    {
        var s = value.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            s = s[1..^1].Trim();
        return s.TrimEnd('\\', '/').ToLowerInvariant();
    }

    public static void BroadcastEnvironmentChange()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int HwndBroadcast = 0xFFFF;
        const uint WmSettingChange = 0x001A;
        const uint SmtoAbortIfHung = 0x0002;
        SendMessageTimeoutW((IntPtr)HwndBroadcast, WmSettingChange, IntPtr.Zero, "Environment", SmtoAbortIfHung, 2000, out _);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref bool pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr lpdwResult);
}
