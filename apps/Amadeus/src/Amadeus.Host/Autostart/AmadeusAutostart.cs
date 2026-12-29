using System.Security.Cryptography;
using System.Text;

namespace Amadeus.Host.Autostart;

public sealed record AutostartStatus(
    bool Supported,
    bool Enabled,
    string EntryName,
    string Location,
    string? Command);

/// <summary>抽象当前用户 Run 注册表存取，便于离线单元测试不污染宿主真实注册表。</summary>
public interface IRunRegistryStore
{
    string? GetValue(string subKey, string name);
    void SetValue(string subKey, string name, string value);
    void DeleteValue(string subKey, string name);
}

internal sealed class WindowsRunRegistryStore : IRunRegistryStore
{
    public static WindowsRunRegistryStore Instance { get; } = new();

    public string? GetValue(string subKey, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        return key?.GetValue(name) as string;
    }

    public void SetValue(string subKey, string name, string value)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("仅 Windows 支持注册表 Run 开机自启。");
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey, writable: true)
            ?? throw new InvalidOperationException($@"无法打开注册表键 HKCU\{subKey}");
        key.SetValue(name, value, Microsoft.Win32.RegistryValueKind.String);
    }

    public void DeleteValue(string subKey, string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>
/// Amadeus.Host 独立开机自启管理（不引用 FuFuCode.Core，默认关闭）。
/// Windows 写入 HKCU\Software\Microsoft\Windows\CurrentVersion\Run。
/// </summary>
public static class AmadeusAutostart
{
    public const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string EntryNameFor(HostLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(layout.RootDir));
        var defaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amadeus")));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(root, defaultRoot, comparison))
            return "AmadeusHost";

        var keyText = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(keyText));
        return "AmadeusHost." + Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
    }

    public static string BuildCommandLine(string executablePath, HostLayout layout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(layout);
        var exe = Path.GetFullPath(executablePath);
        var root = Path.GetFullPath(layout.RootDir);
        return $"\"{exe}\" --home \"{root}\"";
    }

    public static AutostartStatus GetStatus(HostLayout layout, IRunRegistryStore? registry = null, bool? isWindowsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var entry = EntryNameFor(layout);
        var isWin = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!isWin)
            return new AutostartStatus(false, false, entry, string.Empty, null);

        var store = registry ?? WindowsRunRegistryStore.Instance;
        var cmd = store.GetValue(WindowsRunKey, entry);
        return new AutostartStatus(true, !string.IsNullOrWhiteSpace(cmd), entry, @"HKCU\" + WindowsRunKey, cmd);
    }

    public static AutostartStatus Enable(
        string executablePath,
        HostLayout layout,
        IRunRegistryStore? registry = null,
        bool? isWindowsOverride = null,
        bool verifyExecutableExists = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(layout);
        var isWin = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!isWin)
            throw new PlatformNotSupportedException("当前平台暂不支持自动配置 Amadeus 开机自启。");

        var fullExe = Path.GetFullPath(executablePath);
        if (verifyExecutableExists && !File.Exists(fullExe))
            throw new FileNotFoundException($"找不到可执行文件：{fullExe}", fullExe);

        var entry = EntryNameFor(layout);
        var cmd = BuildCommandLine(fullExe, layout);
        var store = registry ?? WindowsRunRegistryStore.Instance;
        store.SetValue(WindowsRunKey, entry, cmd);
        return new AutostartStatus(true, true, entry, @"HKCU\" + WindowsRunKey, cmd);
    }

    public static AutostartStatus Disable(HostLayout layout, IRunRegistryStore? registry = null, bool? isWindowsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var isWin = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (!isWin)
            return GetStatus(layout, registry, isWindowsOverride);

        var entry = EntryNameFor(layout);
        var store = registry ?? WindowsRunRegistryStore.Instance;
        store.DeleteValue(WindowsRunKey, entry);
        return GetStatus(layout, registry, isWindowsOverride);
    }
}
