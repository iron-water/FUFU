using System.Diagnostics;
using System.Text;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Antigravity;

/// <summary>
/// 定位用户本机安装的官方 agy CLI 并读取版本号。
/// 绝不自动下载、不修改全局配置、不读取任何凭据或 OAuth 文件。
/// </summary>
public static class AntigravityLocator
{
    public const string ExecutableEnvVar = "AGY_PATH";

    public static IReadOnlyList<string> Candidates(
        IReadOnlyDictionary<string, string?>? env = null,
        string? home = null)
    {
        var windows = OperatingSystem.IsWindows();
        var names = windows ? new[] { "agy.exe", "agy.cmd", "agy.bat" } : new[] { "agy" };
        string GetEnv(string name)
        {
            if (env is not null)
            {
                if (env.TryGetValue(name, out var val) && !string.IsNullOrWhiteSpace(val)) return val;
                if (windows)
                {
                    foreach (var pair in env)
                        if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
                            return pair.Value;
                }
                return "";
            }
            return Environment.GetEnvironmentVariable(name) ?? "";
        }

        var userHome = !string.IsNullOrWhiteSpace(home)
            ? home
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<string>();
        var explicitPath = GetEnv(ExecutableEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitPath)) list.Add(explicitPath.Trim());

        var pathVar = GetEnv("PATH");
        var sep = windows ? ';' : ':';
        foreach (var rawDir in pathVar.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            foreach (var name in names) list.Add(Path.Combine(dir, name));
        }

        var directories = new List<string>();
        if (windows)
        {
            var local = GetEnv("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
                local = Path.Combine(userHome, "AppData", "Local");
            directories.Add(Path.Combine(local, "agy", "bin"));
            directories.Add(Path.Combine(local, "Programs", "Antigravity", "bin"));
            directories.Add(Path.Combine(userHome, ".local", "bin"));
            directories.Add(Path.Combine(userHome, ".gemini", "bin"));
        }
        else
        {
            directories.Add(Path.Combine(userHome, ".local", "bin"));
            directories.Add(Path.Combine(userHome, ".gemini", "bin"));
            directories.Add("/usr/local/bin");
            directories.Add("/opt/homebrew/bin");
        }
        foreach (var dir in directories)
            foreach (var name in names)
                list.Add(Path.Combine(dir, name));

        return list.Distinct(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    public static string? FindExecutable(IReadOnlyDictionary<string, string?>? env = null, string? home = null)
    {
        foreach (var candidate in Candidates(env, home))
        {
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch
            {
                // 跳过无权限或无效路径
            }
        }
        return null;
    }

    public static async Task<ExternalAgentProbeResult> ProbeAsync(
        string? explicitExecutable = null,
        CancellationToken cancellationToken = default)
    {
        var exe = !string.IsNullOrWhiteSpace(explicitExecutable) && File.Exists(explicitExecutable)
            ? Path.GetFullPath(explicitExecutable)
            : FindExecutable();
        if (exe is null)
            return new(false, null, null, $"未找到官方 agy CLI。请安装 Antigravity CLI 或设置 {ExecutableEnvVar}。");

        try
        {
            var start = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            start.ArgumentList.Add("--version");
            using var process = Process.Start(start);
            if (process is null) return new(false, exe, null, "无法启动 agy --version。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
                return new(false, exe, null, string.IsNullOrWhiteSpace(stderr) ? $"agy --version 退出码 {process.ExitCode}" : stderr);
            var version = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return new(true, exe, version, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
        {
            return new(false, exe, null, $"探测 agy 失败：{ex.Message}");
        }
    }
}
