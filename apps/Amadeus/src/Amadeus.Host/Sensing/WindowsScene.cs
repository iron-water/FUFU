using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Amadeus.Host.Sensing;

/// <summary>用户离开电脑的离散档位（只分三档，档位不变时不产生新环境文本）。</summary>
public enum IdleBucket
{
    /// <summary>在电脑前（小于 5 分钟未动）。</summary>
    Active,

    /// <summary>离开了一会儿（5 分钟以上、不足 1 小时）。</summary>
    AwayBriefly,

    /// <summary>离开很久了（1 小时以上）。</summary>
    AwayLong,
}

/// <summary>环境快照：只含锁屏状态、无操作时长与前台程序名（严禁采集窗口标题）。</summary>
public sealed record SceneSnapshot(
    bool IsLocked,
    TimeSpan IdleDuration,
    string? ForegroundProcessName);

/// <summary>
/// Windows 环境感知器：
/// - 提供锁屏状态、键鼠无操作档位（在 / 离开了一会儿 >=5m / 离开很久了 >=1h）和前台程序名；
/// - 绝不读取或暴露窗口标题（防止把文件名、聊天对象带进上下文并泄露到群聊）；
/// - 任何采集失败都安静返回 null，不影响她说话。
/// </summary>
public sealed class WindowsScene
{
    public static readonly TimeSpan AwayBrieflyThreshold = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AwayLongThreshold = TimeSpan.FromHours(1);

    private readonly Func<SceneSnapshot?> _probe;
    private readonly string _ownerName;

    public WindowsScene(string ownerName = "他", Func<SceneSnapshot?>? probe = null)
    {
        _ownerName = string.IsNullOrWhiteSpace(ownerName) ? "他" : ownerName.Trim();
        _probe = probe ?? TryCaptureWindowsSnapshot;
    }

    public string? GetSceneText()
    {
        try
        {
            return FormatScene(_probe(), _ownerName);
        }
        catch
        {
            return null;
        }
    }

    public static IdleBucket ClassifyIdle(TimeSpan idleDuration)
    {
        if (idleDuration >= AwayLongThreshold) return IdleBucket.AwayLong;
        if (idleDuration >= AwayBrieflyThreshold) return IdleBucket.AwayBriefly;
        return IdleBucket.Active;
    }

    public static string? FormatScene(SceneSnapshot? snapshot, string ownerName = "他")
    {
        if (snapshot is null) return null;
        var who = string.IsNullOrWhiteSpace(ownerName) ? "他" : ownerName.Trim();
        var bucket = ClassifyIdle(snapshot.IdleDuration);

        if (snapshot.IsLocked)
        {
            return bucket switch
            {
                IdleBucket.AwayLong => $"{who}离开很久了，屏幕锁着。",
                IdleBucket.AwayBriefly => $"{who}离开了一会儿，屏幕锁着。",
                _ => $"{who}离开了电脑，屏幕锁着。",
            };
        }

        var proc = SanitizeProcessName(snapshot.ForegroundProcessName);
        return bucket switch
        {
            IdleBucket.AwayLong => $"{who}离开很久了。",
            IdleBucket.AwayBriefly => $"{who}离开了一会儿。",
            _ => proc is not null ? $"{who}在电脑前，前台是 {proc}。" : $"{who}在电脑前。",
        };
    }

    private static string? SanitizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = Path.GetFileNameWithoutExtension(name.Trim());
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static SceneSnapshot? TryCaptureWindowsSnapshot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var isLocked = IsWorkstationLocked();
            var idle = GetIdleDuration();
            var procName = isLocked ? null : TryGetForegroundProcessName();
            return new SceneSnapshot(isLocked, idle, procName);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWorkstationLocked()
    {
        // DESKTOP_SWITCHDESKTOP = 0x0100：锁屏时切换到 Winlogon 桌面，普通进程打不开输入桌面
        const uint desktopSwitchDesktop = 0x0100;
        var desk = OpenInputDesktop(0, false, desktopSwitchDesktop);
        if (desk == IntPtr.Zero) return true;
        CloseDesktop(desk);
        return false;
    }

    private static TimeSpan GetIdleDuration()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        var nowTick = unchecked((uint)Environment.TickCount64);
        var elapsedMs = unchecked(nowTick - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    private static string? TryGetForegroundProcessName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
