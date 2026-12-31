using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Fumo.Processes;

namespace Fumo.Acp;

/// <summary>Duplex CLI transport. Leased turns own a dedicated Job on Windows or a dedicated process group on Linux.</summary>
public sealed class ExternalAgentProcess : IDisposable
{
    private readonly Process? child;
    private readonly WindowsJobTransport? job;
    private readonly bool owned;
    private readonly int group;
    private readonly Lock gate = new();
    private bool terminated;

    private ExternalAgentProcess(WindowsJobTransport job)
    {
        this.job = job;
        owned = true;
    }
    private ExternalAgentProcess(Process child, bool owned, int group) =>
        (this.child, this.owned, this.group) = (child, owned, group);

    public static ExternalAgentProcess Start(ProcessStartInfo start, bool ownProcessTree)
    {
        if (ownProcessTree && OperatingSystem.IsWindows())
            return new(WindowsJobTransport.Start(start, interactive: true));
        var grouped = ownProcessTree && OperatingSystem.IsLinux();
        if (grouped)
        {
            var setsid = File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid" : "/bin/setsid";
            if (!File.Exists(setsid)) throw new IOException("外部 CLI 租约需要 setsid 管理进程组。");
            start.ArgumentList.Insert(0, start.FileName);
            start.FileName = setsid;
        }
        var process = Process.Start(start) ?? throw new IOException("未能启动外部 CLI 进程。");
        return new(process, ownProcessTree, grouped ? process.Id : 0);
    }

    public int Id => job?.Id ?? child!.Id;
    public bool HasExited => job?.HasExited ?? child!.HasExited;
    public int ExitCode => job?.ExitCode ?? child!.ExitCode;
    public StreamWriter StandardInput => job?.StandardInput ?? child!.StandardInput;
    public StreamReader StandardOutput => job?.StandardOutput ?? child!.StandardOutput;
    public StreamReader StandardError => job?.StandardError ?? child!.StandardError;

    public async Task WaitForExitAsync(CancellationToken ct = default)
    {
        await (job?.WaitForExitAsync(ct) ?? child!.WaitForExitAsync(ct)).ConfigureAwait(false);
        // A descendant may keep either pipe open after the main CLI exits. Close the tree before draining.
        if (owned) KillTree();
    }

    public void KillTree()
    {
        lock (gate)
        {
            if (terminated) return;
            if (job != null) job.Kill();
            else
            {
                if (group > 1 && UnixKill(-group, 9) != 0 && Marshal.GetLastPInvokeError() != 3)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (!child!.HasExited) child.Kill(entireProcessTree: true);
            }
            terminated = true;
        }
    }

    public void Dispose()
    {
        try { if (owned || !HasExited) KillTree(); }
        finally { job?.Dispose(); child?.Dispose(); }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);
}
