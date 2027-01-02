using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Discovers and gracefully terminates running FuFuCode processes scoped to an installation
/// or data root before overwrite/uninstallation (no hardcoded extension names).
/// </summary>
public static class ProcessLifecycleHelper
{
    private static readonly HashSet<string> KnownCoreNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FuFuCode",
        "FuFuCode.App",
        "FuFuCode.Cli",
        "fufucode",
        "ffc",
        "fui",
        "FumoHost"
    };

    public static IReadOnlyList<int> FindRunningProcesses(string? installDir, string? dataRoot)
    {
        var selfPid = Environment.ProcessId;
        var normInstall = !string.IsNullOrWhiteSpace(installDir)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir)) + Path.DirectorySeparatorChar
            : null;
        var pids = new HashSet<int>();

        // 1. Check FumoHost endpoint.json PID directly if present.
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var endpointPath = Path.Combine(dataRoot, "host", "endpoint.json");
            if (File.Exists(endpointPath))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(endpointPath));
                    if (doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out var hostPid) && hostPid != selfPid)
                    {
                        using var p = Process.GetProcessById(hostPid);
                        if (!p.HasExited) pids.Add(hostPid);
                    }
                }
                catch { }
            }
        }

        // 2. Scan processes residing under installDir (discovers any running app/fui/cli/host/extension helper cleanly).
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == selfPid || proc.HasExited) continue;
                string? modulePath = null;
                try { modulePath = proc.MainModule?.FileName; } catch { }

                if (!string.IsNullOrWhiteSpace(normInstall) &&
                    !string.IsNullOrWhiteSpace(modulePath) &&
                    modulePath.StartsWith(normInstall, StringComparison.OrdinalIgnoreCase))
                {
                    pids.Add(proc.Id);
                    continue;
                }

                if (normInstall is null && KnownCoreNames.Contains(proc.ProcessName))
                    pids.Add(proc.Id);
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return pids.OrderBy(p => p).ToArray();
    }

    public static async Task<IReadOnlyList<string>> GracefullyStopRunningProcessesAsync(
        string installDir,
        string dataRoot,
        CancellationToken ct = default)
    {
        var actions = new List<string>();

        // 1. Signal SingleInstanceGuard shutdown event so tray-resident App exits cleanly.
        TrySignalSingleInstanceShutdown(dataRoot);

        // 2. Ask FumoHost to stop cleanly via installed CLI if available.
        var cliExe = Path.Combine(installDir, "cli", "fufucode.exe");
        if (File.Exists(cliExe))
        {
            try
            {
                var psi = new ProcessStartInfo(cliExe, "host stop")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.Environment["FUFUCODE_DATA_ROOT"] = dataRoot;
                using var stopProc = Process.Start(psi);
                if (stopProc is not null)
                {
                    using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stopCts.CancelAfter(TimeSpan.FromSeconds(4));
                    try { await stopProc.WaitForExitAsync(stopCts.Token); } catch { }
                    actions.Add("已发送 FumoHost 优雅停机信号");
                }
            }
            catch { }
        }

        // 3. Close main windows politely on any remaining processes under installDir.
        var remaining = FindRunningProcesses(installDir, dataRoot);
        foreach (var pid in remaining)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                    proc.CloseMainWindow();
            }
            catch { }
        }

        if (remaining.Count > 0)
        {
            await Task.Delay(1200, ct);
            var stubborn = FindRunningProcesses(installDir, dataRoot);
            foreach (var pid in stubborn)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    if (!proc.HasExited)
                    {
                        var name = proc.ProcessName;
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                        actions.Add($"已结束占用进程 {name} (PID {pid})");
                    }
                }
                catch { }
            }
        }

        return actions;
    }

    private static void TrySignalSingleInstanceShutdown(string dataRoot)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var userScope = $"{Environment.UserDomainName}_{Environment.UserName}";
            var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");
            var candidates = new List<string>
            {
                $"Local\\FuFuCode.SingleInstance.v1.{userScope}.shutdown"
            };
            if (!string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultRoot)),
                StringComparison.OrdinalIgnoreCase))
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataRoot).ToLowerInvariant())))[..8].ToLowerInvariant();
                candidates.Add($"Local\\FuFuCode.SingleInstance.v1.{hash}.{userScope}.shutdown");
            }

            foreach (var name in candidates)
            {
                if (EventWaitHandle.TryOpenExisting(name, out var handle))
                {
                    using (handle) handle.Set();
                }
            }
        }
        catch { }
    }
}
