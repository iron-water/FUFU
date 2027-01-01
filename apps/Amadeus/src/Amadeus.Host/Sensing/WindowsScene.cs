using System.Diagnostics;
using System.Runtime.InteropServices;
using Amadeus.Mind;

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

/// <summary>环境快照：锁屏状态、无操作时长、前台程序名与可选窗口标题（标题默认关闭以防泄密）。</summary>
public sealed record SceneSnapshot(
    bool IsLocked,
    TimeSpan IdleDuration,
    string? ForegroundProcessName,
    string? WindowTitle = null);

/// <summary>
/// Windows 环境感知器：
/// - 提供锁屏状态、键鼠无操作档位（阈值可配，默认 5 分钟 / 1 小时）和前台程序名；
/// - 窗口标题默认不采集，可通过 includeWindowTitle 显式开启；
/// - 任何采集失败都安静返回 null，不影响她说话。
/// </summary>
public sealed class WindowsScene
{
    public static readonly TimeSpan AwayBrieflyThreshold = MindTuning.Default.SceneAwayBrieflyThreshold;
    public static readonly TimeSpan AwayLongThreshold = MindTuning.Default.SceneAwayLongThreshold;

    private readonly Func<SceneSnapshot?> _probe;
    private readonly string _ownerName;
    private readonly TimeSpan _awayBriefly;
    private readonly TimeSpan _awayLong;
    private readonly bool _includeWindowTitle;

    public WindowsScene(
        string ownerName = "他",
        Func<SceneSnapshot?>? probe = null,
        TimeSpan? awayBrieflyThreshold = null,
        TimeSpan? awayLongThreshold = null,
        bool includeWindowTitle = false)
    {
        _ownerName = string.IsNullOrWhiteSpace(ownerName) ? "他" : ownerName.Trim();
        _awayBriefly = awayBrieflyThreshold is { } b && b > TimeSpan.Zero ? b : AwayBrieflyThreshold;
        _awayLong = awayLongThreshold is { } l && l >= _awayBriefly ? l : AwayLongThreshold;
        _includeWindowTitle = includeWindowTitle;
        _probe = probe ?? (() => TryCaptureWindowsSnapshot(_includeWindowTitle));
    }

    public string? GetSceneText()
    {
        try
        {
            return FormatScene(_probe(), _ownerName, _awayBriefly, _awayLong, _includeWindowTitle);
        }
        catch
        {
            return null;
        }
    }

    public static IdleBucket ClassifyIdle(TimeSpan idleDuration, TimeSpan? awayBrieflyThreshold = null, TimeSpan? awayLongThreshold = null)
    {
        var briefly = awayBrieflyThreshold is { } b && b > TimeSpan.Zero ? b : AwayBrieflyThreshold;
        var longIdle = awayLongThreshold is { } l && l >= briefly ? l : AwayLongThreshold;
        if (idleDuration >= longIdle) return IdleBucket.AwayLong;
        if (idleDuration >= briefly) return IdleBucket.AwayBriefly;
        return IdleBucket.Active;
    }

    public static string? FormatScene(
        SceneSnapshot? snapshot,
        string ownerName = "他",
        TimeSpan? awayBrieflyThreshold = null,
        TimeSpan? awayLongThreshold = null,
        bool includeWindowTitle = false)
    {
        if (snapshot is null) return null;
        var who = string.IsNullOrWhiteSpace(ownerName) ? "他" : ownerName.Trim();
        var bucket = ClassifyIdle(snapshot.IdleDuration, awayBrieflyThreshold, awayLongThreshold);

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
        var title = includeWindowTitle && !string.IsNullOrWhiteSpace(snapshot.WindowTitle)
            ? snapshot.WindowTitle.Trim()
            : null;
        var activeDetail = (proc, title) switch
        {
            ({ } p, { } t) => $"{p}（{t}）",
            ({ } p, null) => p,
            (null, { } t) => t,
            _ => null,
        };
        return bucket switch
        {
            IdleBucket.AwayLong => $"{who}离开很久了。",
            IdleBucket.AwayBriefly => $"{who}离开了一会儿。",
            _ => activeDetail is not null ? $"{who}在电脑前，前台是 {activeDetail}。" : $"{who}在电脑前。",
        };
    }

    private static string? SanitizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = Path.GetFileNameWithoutExtension(name.Trim());
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static SceneSnapshot? TryCaptureWindowsSnapshot(bool includeWindowTitle)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var isLocked = IsWorkstationLocked();
            var idle = GetIdleDuration();
            var hwnd = isLocked ? IntPtr.Zero : GetForegroundWindow();
            var procName = hwnd != IntPtr.Zero ? TryGetForegroundProcessName(hwnd) : null;
            var title = hwnd != IntPtr.Zero && includeWindowTitle ? TryGetWindowTitle(hwnd) : null;
            return new SceneSnapshot(isLocked, idle, procName, title);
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

    private static string? TryGetForegroundProcessName(IntPtr hwnd)
    {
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

    private static string? TryGetWindowTitle(IntPtr hwnd)
    {
        var len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return null;
        var buf = new char[len + 1];
        var read = GetWindowTextW(hwnd, buf, buf.Length);
        return read > 0 ? new string(buf, 0, read) : null;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, char[] lpString, int nMaxCount);
}
