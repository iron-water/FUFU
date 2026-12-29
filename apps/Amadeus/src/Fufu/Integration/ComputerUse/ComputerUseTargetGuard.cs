using System.Runtime.InteropServices;
using FuFuCode.Core.Plugins;

namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>Win32 window snapshot: same top-level window, same rect, same visibility, same display layout.</summary>
public sealed record WindowSnapshot(IntPtr Handle, ScreenArea WindowRect, ScreenArea Desktop);

/// <summary>
/// Foreground-only guard. It verifies the physical point still belongs to the same top-level
/// window with an unchanged rectangle. Geometry cannot prove that the button content is unchanged.
/// </summary>
public sealed class Win32ComputerUseTargetGuard : IComputerUseTargetGuard
{
    public Task<object?> ObserveAsync(ScreenPoint target, ComputerUseActionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<object?>(Observe(target));
    }

    public Task<bool> IsCurrentAsync(object snapshot, ScreenPoint target, ComputerUseActionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot is not WindowSnapshot expected) return Task.FromResult(false);
        var current = Observe(target);
        if (current is null) return Task.FromResult(false);
        var same = current.Handle == expected.Handle && current.WindowRect == expected.WindowRect &&
            current.Desktop == expected.Desktop;
        return Task.FromResult(same);
    }

    private static WindowSnapshot? Observe(ScreenPoint point)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var window = WindowFromPoint(new Point32(point.X, point.Y));
        if (window == IntPtr.Zero) return null;
        var root = GetAncestor(window, 2); // GA_ROOT
        if (root == IntPtr.Zero || !IsWindowVisible(root) || IsIconic(root)) return null;
        if (!GetWindowRect(root, out var rect)) return null;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;
        if (rect.Left == -32000 && rect.Top == -32000) return null; // minimized
        var desktop = new ScreenArea(GetSystemMetrics(76), GetSystemMetrics(77),
            GetSystemMetrics(78), GetSystemMetrics(79));
        return new WindowSnapshot(root, new ScreenArea(rect.Left, rect.Top, width, height), desktop);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Point32(int x, int y) { public readonly int X = x, Y = y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point32 point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}

/// <summary>Physical screen bounds for screenshot requests; empty bounds mean the full virtual desktop.</summary>
public sealed class Win32ComputerUseCaptureBounds : IComputerUseCaptureBounds
{
    public ScreenArea Resolve(ScreenRect requested)
    {
        var desktop = Desktop();
        if (requested.Width is not > 0 || requested.Height is not > 0) return desktop;
        var left = Math.Max(requested.Left ?? 0, desktop.X);
        var top = Math.Max(requested.Top ?? 0, desktop.Y);
        var right = Math.Min((long)(requested.Left ?? 0) + requested.Width.Value, desktop.Right);
        var bottom = Math.Min((long)(requested.Top ?? 0) + requested.Height.Value, desktop.Bottom);
        return new ScreenArea(left, top, (int)Math.Max(0, right - left), (int)Math.Max(0, bottom - top));
    }

    public static ScreenArea Desktop() => new(GetSystemMetrics(76), GetSystemMetrics(77),
        GetSystemMetrics(78), GetSystemMetrics(79));

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
