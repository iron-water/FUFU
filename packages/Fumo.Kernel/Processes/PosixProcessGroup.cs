using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Fumo.Kernel.Processes;

/// <summary>
/// POSIX 进程组隔离与整组收割单一事实源（零外部依赖，供 Shell / MCP / ACP 共用）：
/// 通过 <c>setsid</c>（不加 <c>--fork</c>）让子进程 PID == PGID，收尾时通过 <c>kill(-pgid, sig)</c>
/// 一并清理脱离父进程的后台孙进程。
/// </summary>
public static class PosixProcessGroup
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int Esrch = 3;

    /// <summary>查找本机可执行的 <c>setsid</c> 路径（标准路径优先，回退 PATH，兼容 NixOS / 容器）。</summary>
    public static string? FindSetsid()
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var candidate in (ReadOnlySpan<string>)["/usr/bin/setsid", "/bin/setsid"])
        {
            if (PlatformFs.IsExecutableFile(candidate)) return candidate;
        }
        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), "setsid");
                    if (PlatformFs.IsExecutableFile(full)) return full;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    /// <summary>尽力终止整个 POSIX 进程组（SIGTERM 后补 SIGKILL），不因进程已退出或非 libc 环境抛异常。</summary>
    public static void TerminateProcessGroup(int processGroupId)
    {
        if (OperatingSystem.IsWindows() || processGroupId <= 1) return;
        try
        {
            _ = UnixKill(-processGroupId, SigTerm);
            _ = UnixKill(-processGroupId, SigKill);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>严格强杀整个 POSIX 进程组（SIGKILL）；除 ESRCH（组已无活进程）外的内核错误均抛出 <see cref="Win32Exception"/>。</summary>
    public static void KillProcessGroupStrict(int processGroupId)
    {
        if (OperatingSystem.IsWindows() || processGroupId <= 1) return;
        if (UnixKill(-processGroupId, SigKill) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno != Esrch)
                throw new Win32Exception(errno);
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);
}
