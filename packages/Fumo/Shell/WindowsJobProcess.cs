using System.Diagnostics;
using Fumo.Kernel.Processes;
using Microsoft.Win32.SafeHandles;

namespace Fumo;

internal interface IJobProcess : ICommandProcess;
internal sealed class WindowsJobProcess(WindowsJobTransport job) : IJobProcess
{
    public static ICommandProcess Start(ProcessStartInfo info, SafeAccessTokenHandle? restricted = null, string? desktop = null) =>
        new WindowsJobProcess(WindowsJobTransport.Start(info, restricted, desktop));
    public int Id => job.Id;
    public int ExitCode => job.ExitCode;
    public bool HasExited => job.HasExited;
    public StreamReader StandardOutput => job.StandardOutput;
    public StreamReader StandardError => job.StandardError;
    public Task WaitForExitAsync(CancellationToken token) => job.WaitForExitAsync(token);
    public void Kill() => job.Kill();
    public void Dispose() => job.Dispose();
}
