using Fumo.Kernel;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Hosting;

/// <summary>正在运行的宿主写在数据根里的连接信息；令牌只在本用户可读的数据根里出现。</summary>
public sealed record HostEndpointInfo(int Pid, int Port, string Token, int Protocol, string Epoch, DateTimeOffset StartedAtUtc);

/// <summary>
/// 宿主按数据根划分：一个数据根至多一个宿主，开发用的隔离数据根自然连不到真实会话。
/// 布局：&lt;数据根&gt;/host/endpoint.json、host.lock 与启动交接锁 launch.lock / launch.owner。
/// </summary>
public static class HostEndpointFile
{
    public static string DirectoryOf(AppDataLayout layout) => Path.Combine(layout.Root, "host");

    public static string PathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "endpoint.json");

    public static string LockPathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "host.lock");

    public static string LaunchLockPathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "launch.lock");

    public static string LaunchOwnerPathOf(AppDataLayout layout) => Path.Combine(DirectoryOf(layout), "launch.owner");

    public static void Write(AppDataLayout layout, HostEndpointInfo info)
    {
        var directory = EnsureHostDirectory(layout);
        var temp = Path.Combine(directory, $".endpoint.{Guid.NewGuid():N}.tmp");
        var payload = JsonSerializer.SerializeToUtf8Bytes(info, HostProtocol.Json);
        if (!OperatingSystem.IsWindows())
        {
            using var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(payload);
        }
        else
        {
            File.WriteAllBytes(temp, payload);
        }
        File.Move(temp, PathOf(layout), overwrite: true);
    }

    internal static string EnsureHostDirectory(AppDataLayout layout)
    {
        var directory = Directory.CreateDirectory(DirectoryOf(layout)).FullName;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
        return directory;
    }

    /// <summary>读取活着的宿主；文件缺失、损坏或进程已退出时返回 null。</summary>
    public static HostEndpointInfo? Read(AppDataLayout layout)
    {
        HostEndpointInfo? info;
        try { info = JsonSerializer.Deserialize<HostEndpointInfo>(File.ReadAllBytes(PathOf(layout)), HostProtocol.Json); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        if (info is null || info.Port <= 0 || string.IsNullOrEmpty(info.Token) || !IsAlive(info)) return null;
        return info;
    }

    /// <summary>只删自己写的那份，避免误删接替者的端点。</summary>
    public static void Delete(AppDataLayout layout, string epoch)
    {
        try
        {
            var path = PathOf(layout);
            var current = JsonSerializer.Deserialize<HostEndpointInfo>(File.ReadAllBytes(path), HostProtocol.Json);
            if (current?.Epoch == epoch) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static bool IsAlive(HostEndpointInfo info)
    {
        if (info.Pid <= 0) return false;
        if (info.Pid == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(info.Pid);
            if (process.HasExited) return false;
            if (OperatingSystem.IsLinux())
            {
                // 独立守护进程为 FumoHost / dotnet，进程内嵌入式宿主（如 CLI / App / 测试可执行文件）为 FuFuCode*；
                // 同时结合启动时间，防止内核 PID 复用把无关进程误判为旧宿主。
                var nameMatches =
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "FumoHost") ||
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "FuFuCode") ||
                    PlatformFs.IsLinuxProcessMatchingName(info.Pid, "dotnet");
                if (!nameMatches) return false;
                if (info.StartedAtUtc != default)
                {
                    try
                    {
                        if (process.StartTime.ToUniversalTime() > info.StartedAtUtc.AddSeconds(5))
                            return false;
                    }
                    catch (Exception e) when (e is IOException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                }
            }
            return true;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 5) { return true; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }
}

/// <summary>数据根级单实例锁：独占打开锁文件，进程退出时操作系统自动释放。</summary>
public sealed class HostInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private HostInstanceLock(FileStream stream) => _stream = stream;

    public static HostInstanceLock? TryAcquire(AppDataLayout layout)
    {
        HostEndpointFile.EnsureHostDirectory(layout);
        try
        {
            return new(new FileStream(HostEndpointFile.LockPathOf(layout), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.None));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// 数据根级宿主启动/重启交接锁（<c>host/launch.lock</c> + <c>host/launch.owner</c>）：
/// 1) 串行化多客户端并发拉起，避免断线重连风暴重复派生进程；
/// 2) 重启切换权限（如普通权限 → 管理员权限）时，由发起方先持锁再发 <c>host.shutdown</c>，
///    既阻止其他新客户端在断线瞬间抢先拉起旧权限宿主，又通过 <see cref="TokenEnvironmentVariable"/>
///    让新宿主进程在启动入口拒绝任何未携带匹配交接令牌的抢占启动（连已运行的旧版客户端也无法劫持）。
/// 锁文件由操作系统内核维护：持锁进程异常退出时自动释放，永不留死锁。
/// </summary>
public sealed class HostLaunchLease : IDisposable
{
    public const string TokenEnvironmentVariable = "FUFUCODE_HOST_LAUNCH_TOKEN";

    private readonly FileStream _lock;
    private readonly string _ownerPath;
    private int _disposed;

    private HostLaunchLease(FileStream lockStream, string ownerPath, string token)
    {
        _lock = lockStream;
        _ownerPath = ownerPath;
        Token = token;
    }

    public string Token { get; }

    public static HostLaunchLease? TryAcquire(AppDataLayout layout)
    {
        HostEndpointFile.EnsureHostDirectory(layout);
        var lockPath = HostEndpointFile.LaunchLockPathOf(layout);
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.None);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        var ownerPath = HostEndpointFile.LaunchOwnerPathOf(layout);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        try
        {
            WriteOwnerToken(ownerPath, token);
            return new(lockStream, ownerPath, token);
        }
        catch
        {
            lockStream.Dispose();
            throw;
        }
    }

    public static async Task<HostLaunchLease> AcquireAsync(AppDataLayout layout, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquire(layout) is { } lease) return lease;
            if (timeout is { } limit && limit != Timeout.InfiniteTimeSpan && clock.Elapsed >= limit)
                throw new HostUnavailableException("等待其他客户端完成 FumoHost 启动/重启交接超时。");
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 检测当前是否存在活跃的启动/重启交接锁；若有，返回其交接令牌（尚未写出或不可读时为 null，调用方应 fail-closed）。
    /// 使用 <c>FileAccess.Read + FileShare.Read</c> 探针：在 Windows 与 Linux（<c>flock(LOCK_SH)</c>）上
    /// 均与持锁者的 <c>FileShare.None</c>（<c>LOCK_EX</c>）互斥，且多探针之间互不阻塞。
    /// </summary>
    public static bool IsActive(AppDataLayout layout, out string? expectedToken)
    {
        expectedToken = null;
        var lockPath = HostEndpointFile.LaunchLockPathOf(layout);
        if (!File.Exists(lockPath)) return false;
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException)
        {
            expectedToken = TryReadOwnerToken(layout);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            expectedToken = TryReadOwnerToken(layout);
            return true;
        }
    }

    /// <summary>
    /// 校验一个正在启动的宿主进程是否被允许接管本数据根：
    /// 无活跃交接锁时放行（手动启动 / 登录自启 / 独立测试）；有活跃交接锁时必须匹配持锁方签发的令牌。
    /// </summary>
    public static bool IsAuthorized(AppDataLayout layout, string? providedToken)
    {
        if (!IsActive(layout, out var expectedToken)) return true;
        if (string.IsNullOrEmpty(expectedToken) || string.IsNullOrEmpty(providedToken)) return false;
        var provided = Encoding.UTF8.GetBytes(providedToken);
        var expected = Encoding.UTF8.GetBytes(expectedToken);
        return provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private static void WriteOwnerToken(string ownerPath, string token)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite | FileShare.Delete,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(ownerPath, options);
        var bytes = Encoding.UTF8.GetBytes(token);
        stream.SetLength(0);
        stream.Write(bytes);
        stream.Flush();
    }

    private static string? TryReadOwnerToken(AppDataLayout layout)
    {
        var ownerPath = HostEndpointFile.LaunchOwnerPathOf(layout);
        try
        {
            using var stream = new FileStream(ownerPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd().Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            // 在仍持有 launch.lock 时清空令牌，避免下一次交接误读旧值，且不依赖 DeleteOnClose 规避 Windows pending-delete 竞态。
            WriteOwnerToken(_ownerPath, string.Empty);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally
        {
            _lock.Dispose();
        }
    }
}
