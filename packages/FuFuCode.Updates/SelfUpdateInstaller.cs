using FuFuCode.Core;
using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Updates;

/// <summary>原地自更新作用范围。</summary>
public enum UpdateComponentScope
{
    All,
    Fui,
    Host,
    Cli,
    App,
}

/// <summary>单个安装组件在本次自更新中的状态。</summary>
public enum ComponentUpdateState
{
    /// <summary>已覆盖更新。</summary>
    Updated,

    /// <summary>已写入独立版本目录并原子切换指针（或 POSIX 原子替换），不中断运行中实例。</summary>
    HotSwitched,

    /// <summary>已与目标内容一致或未包含在本次更新范围内。</summary>
    Skipped,

    /// <summary>组件正在运行被锁定，本次已安全跳过，待关闭对应程序后重试。</summary>
    Deferred,

    /// <summary>更新归档中不包含该组件。</summary>
    NotPresent,
}

public sealed record ComponentUpdateReport(
    string Component,
    ComponentUpdateState State,
    string Detail,
    string? ActiveTarget = null);

public sealed record SelfUpdateResult(
    bool Success,
    string InstallRoot,
    string TargetVersion,
    string? PreviousVersion,
    IReadOnlyList<ComponentUpdateReport> Components,
    bool FuiRelaunchAvailable,
    string? FuiLauncherPath,
    string Message,
    bool AppRestartAvailable = false,
    string? AppLauncherPath = null);

public sealed record PendingFuiUpdateInfo(
    string InstallRoot,
    string RunningDirectory,
    string CurrentTargetDirectory,
    string? RunningVersion,
    string? TargetVersion,
    string LauncherPath);

public sealed record PendingAppUpdateInfo(
    string InstallRoot,
    string RunningDirectory,
    string CurrentTargetDirectory,
    string? RunningVersion,
    string? TargetVersion,
    string LauncherPath);

/// <summary>
/// 面向普通用户的跨平台原地自更新安装器：
/// - 校验归档 SHA-256 与包内 integrity-native.sha256.json 后才触碰安装目录；
/// - Windows 下对 app/、fui/ 与 host/ 写入 versions/&lt;id&gt;/ 并原子切换 current.txt，绝不强关运行中的桌面端、FUI 或 FumoHost；
/// - Windows 下对 cli/ 正在占用的程序集采用同卷重命名旁移（.update-old/）再写入新文件，下次调用即生效；
/// - 若收到旧平铺布局归档且检测到桌面端 App 正在运行，安全跳过 app/ 避免半替换；
/// - Linux 下采用临时文件 + POSIX 原子重命名替换并保留可执行位；
/// - ext/ 仅更新归档自带的随包扩展，绝不删除用户已安装的可选扩展。
/// </summary>
public static class SelfUpdateInstaller
{
    private const string OldTrashDirectoryName = ".update-old";
    private const string IntegrityManifestName = "integrity-native.sha256.json";

    /// <summary>从当前运行目录（app/、app/versions/&lt;id&gt;/、cli/、fui/、fui/versions/&lt;id&gt;/、host/versions/&lt;id&gt;/）向上定位安装根目录。</summary>
    public static string? ResolveInstallRoot(string? baseDirectory = null)
    {
        var dir = Path.GetFullPath((baseDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        for (var depth = 0; depth <= 3 && !string.IsNullOrEmpty(dir); depth++)
        {
            if (IsValidInstallRoot(dir))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>判断目录是否为合法的 FuFuCode 安装根（排除源码仓库根目录）。</summary>
    public static bool IsValidInstallRoot(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
        // 源码仓库根不是安装根：新布局的仓库根标记是 Fufu.slnx（旧布局兼容 FuFuCode.sln）。
        if (File.Exists(Path.Combine(directory, "Fufu.slnx")) ||
            File.Exists(Path.Combine(directory, "FuFuCode.sln"))) return false;
        var hasCli = Directory.Exists(Path.Combine(directory, "cli"));
        var hasUiOrFui = Directory.Exists(Path.Combine(directory, "fui")) || Directory.Exists(Path.Combine(directory, "app"));
        if (!hasCli || !hasUiOrFui) return false;

        return File.Exists(Path.Combine(directory, IntegrityManifestName)) ||
               File.Exists(Path.Combine(directory, "FuFuCode.exe")) ||
               File.Exists(Path.Combine(directory, "bin", "fufucode")) ||
               File.Exists(Path.Combine(directory, "cli", BuildInfo.FileName)) ||
               File.Exists(Path.Combine(directory, "fui", "current.txt")) ||
               File.Exists(Path.Combine(directory, "app", "current.txt"));
    }

    /// <summary>启动期历史版本清理结果。</summary>
    public sealed class VersionPruneReport
    {
        public List<string> Removed { get; } = new();
        public List<string> Retained { get; } = new();
        public List<string> TrashRemoved { get; } = new();
        public bool Changed => Removed.Count > 0 || TrashRemoved.Count > 0;
    }

    /// <summary>
    /// 启动期清理：收掉 <c>app/</c>、<c>fui/</c>、<c>host/</c> 的历史版本目录与安装根 <c>.update-old/</c> 残留。
    /// 保留规则：<c>current.txt</c> 指向的版本 + 其余最新完整版本目录（默认共 2 个，即当前 + 上一版）。
    /// 删除前必须先探测整个目录无任何进程占用/映射，严禁在 Windows 上非原子半删导致运行中进程丢失延迟加载 DLL（如 SkiaSharp.dll）。
    /// 仍被旧进程占用的目录静默完整保留（记录在 Retained），等下次任一宿主启动时再清。
    /// 永不抛异常，供各宿主在启动后台调用。
    /// </summary>
    public static VersionPruneReport PruneStaleVersions(string? installRoot = null, int keepVersions = 2)
    {
        var report = new VersionPruneReport();
        try
        {
            var root = string.IsNullOrWhiteSpace(installRoot) ? ResolveInstallRoot() : NormalizePath(installRoot);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return report;
            var keep = Math.Max(1, keepVersions);

            using var pruneMutex = TryAcquirePruneMutex(root, out var mutexAcquired);
            if (!mutexAcquired) return report;
            try
            {
                foreach (var component in new[] { "app", "fui", "host" })
                {
                    var componentDir = Path.Combine(root, component);
                    var versionsDir = Path.Combine(componentDir, "versions");
                    if (!Directory.Exists(versionsDir)) continue;

                    var activeFolder = string.Empty;
                    var pointer = ReadRelativePointer(Path.Combine(componentDir, "current.txt"));
                    if (!string.IsNullOrWhiteSpace(pointer))
                    {
                        var parts = pointer.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && string.Equals(parts[0], "versions", StringComparison.OrdinalIgnoreCase))
                            activeFolder = parts[1];
                    }

                    List<DirectoryInfo> dirs;
                    try
                    {
                        dirs = Directory.EnumerateDirectories(versionsDir)
                            .Select(d => new DirectoryInfo(d))
                            .ToList();
                    }
                    catch (Exception) { continue; }

                    var nowUtc = DateTime.UtcNow;
                    var regularDirs = new List<DirectoryInfo>(dirs.Count);
                    foreach (var dir in dirs)
                    {
                        if (dir.Name.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase))
                        {
                            // 保护并发部署正在写入的 .staging-*：仅清理超过 10 分钟且无占用的孤儿暂存目录。
                            if (nowUtc - dir.LastWriteTimeUtc >= TimeSpan.FromMinutes(10) &&
                                TryDeleteUnusedDirectory(dir))
                            {
                                report.Removed.Add($"{component}/{dir.Name}");
                            }
                            else
                            {
                                report.Retained.Add($"{component}/{dir.Name}");
                            }
                            continue;
                        }
                        regularDirs.Add(dir);
                    }

                    var ranked = RankVersionDirectories(regularDirs);
                    var kept = new List<string>(keep);
                    if (!string.IsNullOrEmpty(activeFolder) && regularDirs.Any(d => string.Equals(d.Name, activeFolder, PathComparison)))
                        kept.Add(activeFolder);
                    foreach (var dir in ranked)
                    {
                        if (kept.Count >= keep) break;
                        if (string.Equals(dir.Name, activeFolder, PathComparison)) continue;
                        kept.Add(dir.Name);
                    }
                    foreach (var dir in regularDirs)
                    {
                        if (kept.Contains(dir.Name, PathComparer)) continue;
                        if (TryDeleteUnusedDirectory(dir))
                            report.Removed.Add($"{component}/{dir.Name}");
                        else
                            report.Retained.Add($"{component}/{dir.Name}");
                    }
                }

                var trashRoot = Path.Combine(root, OldTrashDirectoryName);
                if (Directory.Exists(trashRoot))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(trashRoot).ToArray())
                    {
                        try
                        {
                            if (Directory.Exists(entry))
                            {
                                if (TryDeleteUnusedDirectory(new DirectoryInfo(entry)))
                                    report.TrashRemoved.Add(Path.GetFileName(entry));
                                else
                                    report.Retained.Add($"{OldTrashDirectoryName}/{Path.GetFileName(entry)}");
                            }
                            else
                            {
                                File.Delete(entry);
                                report.TrashRemoved.Add(Path.GetFileName(entry));
                            }
                        }
                        catch (Exception) { report.Retained.Add($"{OldTrashDirectoryName}/{Path.GetFileName(entry)}"); }
                    }
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(trashRoot).Any()) Directory.Delete(trashRoot);
                    }
                    catch (Exception) { }
                }
            }
            finally
            {
                if (pruneMutex is not null)
                {
                    try { pruneMutex.ReleaseMutex(); } catch { }
                }
            }
        }
        catch (Exception)
        {
            // 清理属维护性动作，任何异常都不应影响宿主启动。
        }
        return report;
    }

    /// <summary>
    /// 检测版本目录是否仍被当前进程或其它运行中进程占用/映射。
    /// Windows 上必须先遍历探测所有文件可独占读写打开（不改文件内容与时间），
    /// 严禁在探测未通过前直接递归删除导致仅删掉未延迟加载的 DLL（如 SkiaSharp.dll）。
    /// </summary>
    internal static bool IsDirectoryInUse(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return false;
        try
        {
            var fullDir = NormalizePath(directory);
            var prefix = fullDir + Path.DirectorySeparatorChar;

            // 任何进程都绝不能删除自己当前正在运行的基目录。
            var runningBase = NormalizePath(AppContext.BaseDirectory);
            if (string.Equals(runningBase, fullDir, PathComparison) ||
                runningBase.StartsWith(prefix, PathComparison))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                var procFull = NormalizePath(Environment.ProcessPath);
                if (procFull.StartsWith(prefix, PathComparison))
                    return true;
            }

            if (OperatingSystem.IsWindows())
            {
                foreach (var file in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (IOException)
                    {
                        return true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return true;
                    }
                }
                return false;
            }

            if (OperatingSystem.IsLinux())
            {
                return IsDirectoryMappedByLinuxProcess(prefix);
            }

            return false;
        }
        catch (Exception)
        {
            // 探测异常按保守策略视作占用，宁可延后清理也绝不破坏运行中实例。
            return true;
        }
    }

    private static bool IsDirectoryMappedByLinuxProcess(string normalizedDirPrefix)
    {
        try
        {
            if (!Directory.Exists("/proc")) return false;
            foreach (var procDir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(procDir);
                if (string.IsNullOrEmpty(name) || !char.IsAsciiDigit(name[0])) continue;
                var mapsPath = Path.Combine(procDir, "maps");
                try
                {
                    foreach (var line in File.ReadLines(mapsPath))
                    {
                        if (line.Contains(normalizedDirPrefix, StringComparison.Ordinal))
                            return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static bool TryDeleteUnusedDirectory(DirectoryInfo dir)
    {
        if (!dir.Exists) return true;
        if (IsDirectoryInUse(dir.FullName)) return false;
        try
        {
            dir.Delete(recursive: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 保留排序：合法版本目录优先 → 具备完整 <c>build-info.json</c> 的目录优先（防止残缺僵尸目录挤掉回滚版）→
    /// 版本号大者优先 → 不可变构建时间（<c>builtAtUtc</c>，缺省时回退目录写入时间）新者优先。
    /// </summary>
    private static List<DirectoryInfo> RankVersionDirectories(IReadOnlyList<DirectoryInfo> dirs)
    {
        var entries = new List<(DirectoryInfo Dir, Version? ParsedVersion, bool HasBuildInfo, DateTime TimestampUtc)>(dirs.Count);
        foreach (var dir in dirs)
        {
            var parsed = TryParseDirectoryVersion(dir.Name);
            var hasBuildInfo = TryReadBuildInfoTimestampUtc(dir.FullName, out var builtAtUtc);
            entries.Add((dir, parsed, hasBuildInfo, hasBuildInfo ? builtAtUtc : dir.LastWriteTimeUtc));
        }
        return entries
            .OrderByDescending(e => e.ParsedVersion is not null)
            .ThenByDescending(e => e.HasBuildInfo)
            .ThenByDescending(e => e.ParsedVersion)
            .ThenByDescending(e => e.TimestampUtc)
            .Select(e => e.Dir)
            .ToList();
    }

    private static bool TryReadBuildInfoTimestampUtc(string versionDir, out DateTime timestampUtc)
    {
        timestampUtc = default;
        var path = Path.Combine(versionDir, BuildInfo.FileName);
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("builtAtUtc", out var builtProp) &&
                builtProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(builtProp.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                timestampUtc = parsed.UtcDateTime;
                return true;
            }
            timestampUtc = File.GetLastWriteTimeUtc(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static Mutex? TryAcquirePruneMutex(string normalizedRoot, out bool acquired)
    {
        if (!OperatingSystem.IsWindows())
        {
            acquired = true;
            return null;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot.ToLowerInvariant())))[..16];
        var mutex = new Mutex(false, $"Local\\FuFuCode.VersionPrune.{hash}");
        try
        {
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                mutex.Dispose();
                return null;
            }
            return mutex;
        }
        catch (Exception)
        {
            mutex.Dispose();
            acquired = false;
            return null;
        }
    }

    /// <summary>解析桌面端 App 启动入口（Windows 为 app/FuFuCode.App.exe；非 Windows 仅当 app/FuFuCode.App 存在时返回，绝不误返 CLI 包装 bin/fufucode）。</summary>
    public static string? ResolveAppLauncherPath(string installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot)) return null;
        if (OperatingSystem.IsWindows())
        {
            var exe = Path.Combine(installRoot, "app", "FuFuCode.App.exe");
            if (File.Exists(exe)) return exe;
            var rootLauncher = Path.Combine(installRoot, "FuFuCode.exe");
            return File.Exists(rootLauncher) ? rootLauncher : null;
        }

        var direct = Path.Combine(installRoot, "app", "FuFuCode.App");
        return File.Exists(direct) ? direct : null;
    }

    /// <summary>
    /// 检测当前运行中的桌面端 App 是否落后于磁盘上已热切换的最新版（例如外部执行了 fufucode update）。
    /// 仅当 runningDirectory 位于安装根的 app/ 目录内时生效，避免其它组件误报。
    /// </summary>
    public static PendingAppUpdateInfo? DetectPendingAppRestart(
        string? runningDirectory = null,
        BuildInfo? runningBuild = null)
    {
        var runningDir = NormalizePath(runningDirectory ?? AppContext.BaseDirectory);
        var installRoot = ResolveInstallRoot(runningDir);
        if (installRoot is null) return null;

        var appRoot = NormalizePath(Path.Combine(installRoot, "app"));
        if (!string.Equals(runningDir, appRoot, PathComparison) &&
            !runningDir.StartsWith(appRoot + Path.DirectorySeparatorChar, PathComparison))
            return null;

        var launcher = ResolveAppLauncherPath(installRoot);
        if (launcher is null) return null;

        var currentRunning = runningBuild ?? BuildInfo.Read(runningDir);
        var ptrFile = Path.Combine(appRoot, "current.txt");
        if (File.Exists(ptrFile))
        {
            var rel = ReadRelativePointer(ptrFile);
            if (!string.IsNullOrWhiteSpace(rel))
            {
                var targetDll = Path.GetFullPath(Path.Combine(appRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                var targetDir = NormalizePath(Path.GetDirectoryName(targetDll) ?? appRoot);
                if (Directory.Exists(targetDir) &&
                    !string.Equals(runningDir, targetDir, PathComparison))
                {
                    var targetBuild = BuildInfo.Read(targetDir);
                    return new PendingAppUpdateInfo(
                        installRoot,
                        runningDir,
                        targetDir,
                        currentRunning?.Version,
                        targetBuild?.Version,
                        launcher);
                }
            }
            return null;
        }

        var diskBuild = BuildInfo.Read(appRoot);
        if (currentRunning is not null && diskBuild is not null &&
            (!currentRunning.SameBuild(diskBuild) || UpdateVersion.Compare(diskBuild.Version, currentRunning.Version) != 0))
        {
            return new PendingAppUpdateInfo(
                installRoot,
                runningDir,
                appRoot,
                currentRunning.Version,
                diskBuild.Version,
                launcher);
        }
        return null;
    }

    /// <summary>解析 FUI 启动入口（Windows 为 fui/fui.exe，Linux 为 bin/fui 或 fui/fui）。</summary>
    public static string? ResolveFuiLauncherPath(string installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot)) return null;
        if (OperatingSystem.IsWindows())
        {
            var exe = Path.Combine(installRoot, "fui", "fui.exe");
            return File.Exists(exe) ? exe : null;
        }

        var wrapper = Path.Combine(installRoot, "bin", "fui");
        if (File.Exists(wrapper)) return wrapper;
        var direct = Path.Combine(installRoot, "fui", "fui");
        return File.Exists(direct) ? direct : null;
    }

    /// <summary>
    /// 检测当前运行中的 FUI 是否落后于磁盘上已切换的最新版（例如外部执行了 fufucode update 或本地部署）。
    /// </summary>
    public static PendingFuiUpdateInfo? DetectPendingFuiRelaunch(
        string? runningDirectory = null,
        BuildInfo? runningBuild = null)
    {
        var runningDir = NormalizePath(runningDirectory ?? AppContext.BaseDirectory);
        var installRoot = ResolveInstallRoot(runningDir);
        if (installRoot is null) return null;

        var fuiRoot = NormalizePath(Path.Combine(installRoot, "fui"));
        if (!string.Equals(runningDir, fuiRoot, PathComparison) &&
            !runningDir.StartsWith(fuiRoot + Path.DirectorySeparatorChar, PathComparison))
            return null;

        var launcher = ResolveFuiLauncherPath(installRoot);
        if (launcher is null) return null;

        var currentRunning = runningBuild ?? BuildInfo.Read(runningDir);
        var ptrFile = Path.Combine(fuiRoot, "current.txt");
        if (File.Exists(ptrFile))
        {
            var rel = ReadRelativePointer(ptrFile);
            if (!string.IsNullOrWhiteSpace(rel))
            {
                var targetDll = Path.GetFullPath(Path.Combine(fuiRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                var targetDir = NormalizePath(Path.GetDirectoryName(targetDll) ?? fuiRoot);
                if (Directory.Exists(targetDir) &&
                    !string.Equals(runningDir, targetDir, PathComparison))
                {
                    var targetBuild = BuildInfo.Read(targetDir);
                    return new PendingFuiUpdateInfo(
                        installRoot,
                        runningDir,
                        targetDir,
                        currentRunning?.Version,
                        targetBuild?.Version,
                        launcher);
                }
            }
            return null;
        }

        // POSIX 覆盖布局：比较内存中的构建身份与磁盘最新 build-info.json。
        var diskBuild = BuildInfo.Read(fuiRoot);
        if (currentRunning is not null && diskBuild is not null &&
            (!currentRunning.SameBuild(diskBuild) || UpdateVersion.Compare(diskBuild.Version, currentRunning.Version) != 0))
        {
            return new PendingFuiUpdateInfo(
                installRoot,
                runningDir,
                NormalizePath(fuiRoot),
                currentRunning.Version,
                diskBuild.Version,
                launcher);
        }
        return null;
    }

    /// <summary>下载或复制更新归档至目标目录，并在远程下载时强制校验 SHA-256。</summary>
    public static async Task<string> DownloadArchiveAsync(
        string source,
        string destinationDirectory,
        string? expectedSha256 = null,
        HttpClient? httpClient = null,
        IProgress<UpdateProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(destinationDirectory);
        var isRemote = Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
                       (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        if (isRemote && string.IsNullOrWhiteSpace(expectedSha256))
            throw new InvalidDataException("远程更新归档缺少 SHA-256 校验值，已拒绝下载安装。");

        var fileName = isRemote
            ? Path.GetFileName(uri!.LocalPath)
            : Path.GetFileName(uri is { Scheme: "file" } ? uri.LocalPath : source);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "fufucode-update.zip";
        var targetPath = Path.Combine(destinationDirectory, fileName);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (isRemote)
        {
            var ownsClient = httpClient is null;
            var client = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.TryParseAdd("FuFuCode/1.0");
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                var total = resp.Content.Headers.ContentLength;
                await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await CopyAndHashAsync(input, output, hasher, total, "正在下载更新包", progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (ownsClient) client.Dispose();
            }
        }
        else
        {
            var localPath = uri is { Scheme: "file" } ? uri.LocalPath : source;
            if (!File.Exists(localPath))
                throw new FileNotFoundException($"更新归档不存在：{localPath}", localPath);
            var total = new FileInfo(localPath).Length;
            await using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await CopyAndHashAsync(input, output, hasher, total, "正在读取本地更新包", progress, cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var expected = expectedSha256.Trim().ToLowerInvariant();
            if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                expected = expected["sha256:".Length..];
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(targetPath); } catch { }
                throw new InvalidDataException($"更新归档 SHA-256 校验失败：期望 {expected}，实际 {actual}。");
            }
        }

        var finalSize = new FileInfo(targetPath).Length;
        progress?.Report(new UpdateProgressInfo(finalSize, finalSize, 100.0, "更新归档校验通过。"));
        return targetPath;
    }

    /// <summary>
    /// 解压、校验并应用归档到目标安装根。
    /// Windows 下对 fui/ 和 host/ 走版本目录 + current.txt 原子切换，不中断运行中的 FUI/FumoHost。
    /// </summary>
    public static SelfUpdateResult ApplyArchive(
        string archivePath,
        string installRoot,
        string? targetVersionOverride = null,
        UpdateComponentScope scope = UpdateComponentScope.All,
        string? stagingParentDir = null,
        int keepVersions = 3,
        bool? appRunningOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        if (!File.Exists(archivePath))
            throw new FileNotFoundException($"更新归档不存在：{archivePath}", archivePath);

        installRoot = Path.GetFullPath(installRoot);
        if (!IsValidInstallRoot(installRoot))
            throw new InvalidOperationException($"目标目录不是合法的 FuFuCode 安装根目录：{installRoot}");

        TryCleanupOldTrash(installRoot);

        var previousVersion = ReadInstalledVersion(installRoot);
        var stagingBase = string.IsNullOrWhiteSpace(stagingParentDir)
            ? Path.Combine(installRoot, ".update-staging")
            : stagingParentDir;
        var stagingDir = Path.Combine(stagingBase, "stage-" + Guid.NewGuid().ToString("N")[..12]);
        PlatformFs.EnsurePrivateDirectory(stagingBase);
        PlatformFs.EnsurePrivateDirectory(stagingDir);

        try
        {
            ExtractArchiveSafely(archivePath, stagingDir);
            var payloadRoot = ResolvePayloadRoot(stagingDir);
            VerifyIntegrityManifestIfPresent(payloadRoot);

            var targetVersion = !string.IsNullOrWhiteSpace(targetVersionOverride)
                ? targetVersionOverride.Trim()
                : ReadInstalledVersion(payloadRoot)
                  ?? throw new InvalidDataException("更新归档内未找到有效的 build-info.json 版本号。");

            var runTrashDir = Path.Combine(installRoot, OldTrashDirectoryName,
                $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
            var reports = new List<ComponentUpdateReport>();

            if (scope is UpdateComponentScope.All or UpdateComponentScope.Fui)
                reports.Add(ApplyVersionedHostComponent(payloadRoot, installRoot, "fui", "fui.exe", "fui.dll", targetVersion, keepVersions, runTrashDir));
            if (scope is UpdateComponentScope.All or UpdateComponentScope.Host)
                reports.Add(ApplyVersionedHostComponent(payloadRoot, installRoot, "host", "FumoHost.exe", "FumoHost.dll", targetVersion, keepVersions, runTrashDir));
            if (scope is UpdateComponentScope.All)
                reports.Add(ApplyBundledExtensions(payloadRoot, installRoot, runTrashDir));
            if (scope is UpdateComponentScope.All or UpdateComponentScope.App)
                reports.Add(ApplyDesktopApp(payloadRoot, installRoot, targetVersion, keepVersions, runTrashDir, appRunningOverride));
            if (scope is UpdateComponentScope.All or UpdateComponentScope.Cli)
                reports.Add(ApplyCliAndRootFiles(payloadRoot, installRoot, runTrashDir));

            var fuiReport = reports.FirstOrDefault(r => r.Component == "fui");
            var launcher = ResolveFuiLauncherPath(installRoot);
            var relaunchAvailable = launcher is not null &&
                                    fuiReport?.State is ComponentUpdateState.HotSwitched or ComponentUpdateState.Updated;
            var appReport = reports.FirstOrDefault(r => r.Component == "app");
            var appLauncher = ResolveAppLauncherPath(installRoot);
            var appRestartAvailable = appLauncher is not null &&
                                      appReport?.State is ComponentUpdateState.HotSwitched or ComponentUpdateState.Updated;
            var deferred = reports.Where(r => r.State == ComponentUpdateState.Deferred).Select(r => r.Component).ToArray();
            var summary = deferred.Length == 0
                ? $"已更新至 v{targetVersion}。"
                : $"已更新至 v{targetVersion}（{string.Join("、", deferred)} 因正在运行暂延后，关闭后重跑 update 即可补齐）。";

            return new SelfUpdateResult(
                Success: true,
                InstallRoot: installRoot,
                TargetVersion: targetVersion,
                PreviousVersion: previousVersion,
                Components: reports,
                FuiRelaunchAvailable: relaunchAvailable,
                FuiLauncherPath: launcher,
                Message: summary,
                AppRestartAvailable: appRestartAvailable,
                AppLauncherPath: appLauncher);
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            try
            {
                if (string.IsNullOrWhiteSpace(stagingParentDir) &&
                    Directory.Exists(stagingBase) &&
                    !Directory.EnumerateFileSystemEntries(stagingBase).Any())
                    Directory.Delete(stagingBase);
            }
            catch { }
        }
    }

    /// <summary>校验解压目录内的 integrity-native.sha256.json（若存在）。</summary>
    public static void VerifyIntegrityManifestIfPresent(string payloadRoot)
    {
        var manifestPath = Path.Combine(payloadRoot, IntegrityManifestName);
        if (!File.Exists(manifestPath)) return;

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        var root = doc.RootElement;
        if (!root.TryGetProperty("format", out var format) || format.GetInt32() != 1)
            throw new InvalidDataException($"不支持的完整性清单格式：{IntegrityManifestName}");
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"完整性清单缺少 files 数组：{IntegrityManifestName}");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullRoot = Path.GetFullPath(payloadRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var item in files.EnumerateArray())
        {
            var rel = item.TryGetProperty("path", out var p) ? p.GetString() : null;
            var sha = item.TryGetProperty("sha256", out var h) ? h.GetString() : null;
            if (string.IsNullOrWhiteSpace(rel) || string.IsNullOrWhiteSpace(sha) || sha.Length != 64 || !sha.All(Uri.IsHexDigit))
                throw new InvalidDataException($"完整性清单条目无效：{rel}");
            if (rel.Contains("..", StringComparison.Ordinal) || rel.StartsWith('/') || rel.Contains('\\') || rel.Contains(':'))
                throw new InvalidDataException($"完整性清单含非法路径：{rel}");
            if (!seen.Add(rel))
                throw new InvalidDataException($"完整性清单存在重复路径：{rel}");

            var full = Path.GetFullPath(Path.Combine(payloadRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(fullRoot, PathComparison))
                throw new InvalidDataException($"完整性清单路径越界：{rel}");
            if (!File.Exists(full))
                throw new InvalidDataException($"更新包缺少文件：{rel}");
            if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"更新包包含禁止的符号链接：{rel}");

            var actual = ComputeSha256Hex(full);
            if (!string.Equals(actual, sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"更新包内文件校验失败：{rel}");
        }
    }

    private static ComponentUpdateReport ApplyVersionedHostComponent(
        string payloadRoot,
        string installRoot,
        string componentDirName,
        string stubExeName,
        string managedDllName,
        string targetVersion,
        int keepVersions,
        string trashDir)
    {
        var stagedComponentRoot = Path.Combine(payloadRoot, componentDirName);
        if (!Directory.Exists(stagedComponentRoot))
            return new ComponentUpdateReport(componentDirName, ComponentUpdateState.NotPresent, "归档未包含该组件。");

        var targetComponentRoot = Path.Combine(installRoot, componentDirName);
        Directory.CreateDirectory(targetComponentRoot);

        if (OperatingSystem.IsWindows())
        {
            var stagedPayload = ResolveStagedVersionedPayload(stagedComponentRoot, managedDllName);
            if (stagedPayload is null)
                return new ComponentUpdateReport(componentDirName, ComponentUpdateState.NotPresent, $"归档 {componentDirName}/ 缺少 {managedDllName}。");

            var versionsDir = Path.Combine(targetComponentRoot, "versions");
            Directory.CreateDirectory(versionsDir);

            var versionFolderName = SanitizeVersionFolder(targetVersion);
            var destVersionDir = Path.Combine(versionsDir, versionFolderName);
            if (Directory.Exists(destVersionDir))
            {
                // 若同名版本目录已被当前进程占用或内容不同，写入带短随机后缀的新目录以保证原子无锁切换。
                var suffix = Guid.NewGuid().ToString("N")[..6];
                versionFolderName = $"{versionFolderName}-{suffix}";
                destVersionDir = Path.Combine(versionsDir, versionFolderName);
            }

            CopyDirectoryFresh(stagedPayload, destVersionDir);

            var pointerPath = Path.Combine(targetComponentRoot, "current.txt");
            var hadPointerBefore = File.Exists(pointerPath);

            // 更新原生存根 exe（仅当与当前存根内容不同时）。
            // 若是从旧平铺布局首次迁移至版本指针布局，旧存根不含 FUFUCODE_ALLOW_CURRENT_POINTER，
            // 必须先经同卷重命名旁移把新存根就位；若旁移也失败则延后本次组件，不写入不被读取的 current.txt。
            var stagedStub = Path.Combine(stagedComponentRoot, stubExeName);
            var targetStub = Path.Combine(targetComponentRoot, stubExeName);
            if (File.Exists(stagedStub) && !FilesIdentical(stagedStub, targetStub))
            {
                var stubUpdated = TryUpdateFileWithRenameFallback(stagedStub, targetStub, trashDir, componentDirName, ignoreLock: false);
                if (!stubUpdated && !hadPointerBefore)
                {
                    try { Directory.Delete(destVersionDir, recursive: true); } catch { }
                    return new ComponentUpdateReport(
                        componentDirName,
                        ComponentUpdateState.Deferred,
                        $"旧版 {stubExeName} 被占用且无法迁移至版本指针布局，关闭对应程序后重跑 fufucode update 即可完成一次性升级。");
                }
            }

            // 原子切换 current.txt 指针。
            var pointerRel = $"versions/{versionFolderName}/{managedDllName}";
            var pointerTmp = Path.Combine(targetComponentRoot, $"current.txt.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(pointerTmp, pointerRel + Environment.NewLine, Encoding.ASCII);
            File.Move(pointerTmp, pointerPath, overwrite: true);

            // 已切入版本指针布局后的后续更新，顺手尝试清理旧平铺残留的根入口清单。
            if (hadPointerBefore)
            {
                try { File.Delete(Path.Combine(targetComponentRoot, BuildInfo.FileName)); } catch { }
            }

            PruneOldVersionDirectories(versionsDir, versionFolderName, Math.Max(1, keepVersions));
            return new ComponentUpdateReport(
                componentDirName,
                ComponentUpdateState.HotSwitched,
                $"已热切换至 {pointerRel}（运行中实例不受影响）",
                pointerRel);
        }
        else
        {
            var stagedPayload = ResolveStagedVersionedPayload(stagedComponentRoot, managedDllName) ?? stagedComponentRoot;
            var changed = MirrorDirectoryAtomic(stagedPayload, targetComponentRoot, trashDir, componentDirName, removeExtra: true, out var deferredCount);
            if (componentDirName == "fui")
            {
                var stagedBinFui = Path.Combine(payloadRoot, "bin", "fui");
                if (File.Exists(stagedBinFui))
                    TryUpdateFileWithRenameFallback(stagedBinFui, Path.Combine(installRoot, "bin", "fui"), trashDir, "bin", ignoreLock: false);
            }
            return deferredCount > 0
                ? new ComponentUpdateReport(componentDirName, ComponentUpdateState.Deferred, $"{deferredCount} 个文件被占用未能替换。")
                : new ComponentUpdateReport(componentDirName, ComponentUpdateState.HotSwitched, $"已原子替换 {changed} 个文件（下次启动生效）", targetComponentRoot);
        }
    }

    private static ComponentUpdateReport ApplyBundledExtensions(string payloadRoot, string installRoot, string trashDir)
    {
        var stagedExt = Path.Combine(payloadRoot, "ext");
        if (!Directory.Exists(stagedExt))
            return new ComponentUpdateReport("ext", ComponentUpdateState.NotPresent, "归档未包含随包扩展。");

        var targetExt = Path.Combine(installRoot, "ext");
        Directory.CreateDirectory(targetExt);

        var updatedIds = new List<string>();
        var deferredIds = new List<string>();
        foreach (var stagedPluginDir in Directory.EnumerateDirectories(stagedExt))
        {
            var id = Path.GetFileName(stagedPluginDir);
            var targetPluginDir = Path.Combine(targetExt, id);
            MirrorDirectoryAtomic(stagedPluginDir, targetPluginDir, trashDir, $"ext/{id}", removeExtra: true, out var deferred);
            if (deferred > 0) deferredIds.Add(id);
            else updatedIds.Add(id);
        }

        if (deferredIds.Count > 0)
            return new ComponentUpdateReport("ext", ComponentUpdateState.Deferred,
                $"部分随包扩展被占用：{string.Join(", ", deferredIds)}；其余已更新（保留全部用户扩展）。");
        return new ComponentUpdateReport("ext", ComponentUpdateState.Updated,
            $"已更新 {updatedIds.Count} 个随包扩展（{string.Join(", ", updatedIds)}），用户可选扩展保持不变。");
    }

    private static ComponentUpdateReport ApplyDesktopApp(
        string payloadRoot,
        string installRoot,
        string targetVersion,
        int keepVersions,
        string trashDir,
        bool? appRunningOverride)
    {
        var stagedApp = Path.Combine(payloadRoot, "app");
        if (!Directory.Exists(stagedApp))
            return new ComponentUpdateReport("app", ComponentUpdateState.NotPresent, "归档未包含桌面端 App。");

        // 新版 Windows 归档已对 app/ 启用 versions/<ver>/ + current.txt 原子热切换布局：
        // 即使桌面端正在运行也不中断当前窗口，下次启动或点击重启即进入新版。
        if (OperatingSystem.IsWindows() &&
            File.Exists(Path.Combine(stagedApp, "current.txt")))
        {
            return ApplyVersionedHostComponent(
                payloadRoot, installRoot, "app", "FuFuCode.App.exe", "FuFuCode.App.dll",
                targetVersion, keepVersions, trashDir);
        }

        var targetApp = Path.Combine(installRoot, "app");
        if (OperatingSystem.IsWindows())
        {
            var appRunning = appRunningOverride ?? IsDesktopAppRunningUnder(targetApp);
            if (appRunning)
            {
                return new ComponentUpdateReport("app", ComponentUpdateState.Deferred,
                    "桌面端正在运行且归档为旧平铺布局，已跳过 app/ 以避免破坏运行中窗口；关闭桌面端后重跑 fufucode update 即可补齐。");
            }
        }

        var changed = MirrorDirectoryAtomic(stagedApp, targetApp, trashDir, "app", removeExtra: true, out var deferred);
        return deferred > 0
            ? new ComponentUpdateReport("app", ComponentUpdateState.Deferred, $"桌面端有 {deferred} 个文件被占用，关闭桌面端后重试。")
            : new ComponentUpdateReport("app", ComponentUpdateState.Updated, $"已更新桌面端（变动 {changed} 个文件）。");
    }

    private static ComponentUpdateReport ApplyCliAndRootFiles(string payloadRoot, string installRoot, string trashDir)
    {
        var stagedCli = Path.Combine(payloadRoot, "cli");
        if (!Directory.Exists(stagedCli))
            return new ComponentUpdateReport("cli", ComponentUpdateState.NotPresent, "归档未包含 CLI。");

        var targetCli = Path.Combine(installRoot, "cli");
        var changed = MirrorDirectoryAtomic(stagedCli, targetCli, trashDir, "cli", removeExtra: true, out var deferred);

        // 同步安装根目录入口与许可元数据（不删除用户目录中额外文件）。
        var rootFiles = new[]
        {
            "FuFuCode.exe", "FuFuCode.cmd", "FuFuCode.ps1", "README.txt",
            "LICENSE", "THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.md", IntegrityManifestName, "install.sh"
        };
        foreach (var file in rootFiles)
        {
            var src = Path.Combine(payloadRoot, file);
            if (!File.Exists(src)) continue;
            var dst = Path.Combine(installRoot, file);
            if (!TryUpdateFileWithRenameFallback(src, dst, trashDir, "root", ignoreLock: false))
                deferred++;
        }

        foreach (var subDir in new[] { "bin", "share", "licenses" })
        {
            var srcSub = Path.Combine(payloadRoot, subDir);
            if (!Directory.Exists(srcSub)) continue;
            MirrorDirectoryAtomic(srcSub, Path.Combine(installRoot, subDir), trashDir, subDir, removeExtra: true, out var subDeferred);
            deferred += subDeferred;
        }

        return deferred > 0
            ? new ComponentUpdateReport("cli", ComponentUpdateState.Deferred, $"CLI 有 {deferred} 个文件被占用，请关闭其它命令行实例后重试。")
            : new ComponentUpdateReport("cli", ComponentUpdateState.Updated, $"已更新 CLI 与共享运行时（变动 {changed} 个文件，未变文件自动跳过）。");
    }

    private static string? ResolveStagedVersionedPayload(string stagedComponentRoot, string managedDllName)
    {
        var ptr = Path.Combine(stagedComponentRoot, "current.txt");
        if (File.Exists(ptr))
        {
            var rel = ReadRelativePointer(ptr);
            if (!string.IsNullOrWhiteSpace(rel))
            {
                var dllPath = Path.GetFullPath(Path.Combine(stagedComponentRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                var dir = Path.GetDirectoryName(dllPath);
                if (!string.IsNullOrEmpty(dir) && File.Exists(dllPath))
                    return dir;
            }
        }
        if (File.Exists(Path.Combine(stagedComponentRoot, managedDllName)))
            return stagedComponentRoot;

        var versions = Path.Combine(stagedComponentRoot, "versions");
        if (Directory.Exists(versions))
        {
            foreach (var dir in Directory.EnumerateDirectories(versions))
            {
                if (File.Exists(Path.Combine(dir, managedDllName)))
                    return dir;
            }
        }
        return null;
    }

    private static int MirrorDirectoryAtomic(
        string sourceDir,
        string targetDir,
        string trashDir,
        string componentTag,
        bool removeExtra,
        out int deferredCount)
    {
        Directory.CreateDirectory(targetDir);
        var changed = 0;
        deferredCount = 0;
        var expectedRel = new HashSet<string>(PathComparer);

        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            expectedRel.Add(rel);
            var dstFile = Path.Combine(targetDir, rel);
            if (FilesIdentical(srcFile, dstFile)) continue;

            if (TryUpdateFileWithRenameFallback(srcFile, dstFile, trashDir, componentTag, ignoreLock: false))
                changed++;
            else
                deferredCount++;
        }

        if (removeExtra)
        {
            foreach (var existing in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories).ToArray())
            {
                var rel = Path.GetRelativePath(targetDir, existing);
                if (expectedRel.Contains(rel)) continue;
                try
                {
                    File.Delete(existing);
                    changed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (TryMoveAsideToTrash(existing, trashDir, componentTag, rel))
                        changed++;
                }
            }
            RemoveEmptySubdirectories(targetDir);
        }

        return changed;
    }

    private static bool TryUpdateFileWithRenameFallback(
        string sourceFile,
        string targetFile,
        string trashDir,
        string componentTag,
        bool ignoreLock)
    {
        var parent = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (!OperatingSystem.IsWindows())
        {
            var tmp = targetFile + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(sourceFile, tmp, overwrite: true);
                CopyUnixModeIfApplicable(sourceFile, tmp);
                File.Move(tmp, targetFile, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return ignoreLock;
            }
        }

        try
        {
            File.Copy(sourceFile, targetFile, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows NTFS 允许对正在运行的 exe/dll 执行同卷重命名旁移，从而就地放入新版文件。
            if (File.Exists(targetFile) && TryMoveAsideToTrash(targetFile, trashDir, componentTag, Path.GetFileName(targetFile)))
            {
                try
                {
                    File.Copy(sourceFile, targetFile, overwrite: true);
                    return true;
                }
                catch (Exception)
                {
                    return ignoreLock;
                }
            }
            return ignoreLock;
        }
    }

    private static bool TryMoveAsideToTrash(string filePath, string trashDir, string componentTag, string relativeName)
    {
        try
        {
            var safeTag = componentTag.Replace('/', Path.DirectorySeparatorChar);
            var safeRel = relativeName.Replace('/', Path.DirectorySeparatorChar);
            var dest = Path.Combine(trashDir, safeTag, safeRel);
            var destParent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);
            if (File.Exists(dest))
                dest = dest + "." + Guid.NewGuid().ToString("N")[..6];
            File.Move(filePath, dest);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsDesktopAppRunningUnder(string appDir)
    {
        if (!Directory.Exists(appDir)) return false;
        var normAppDir = NormalizePath(appDir) + Path.DirectorySeparatorChar;
        try
        {
            foreach (var proc in Process.GetProcessesByName("FuFuCode.App"))
            {
                try
                {
                    var path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) &&
                        Path.GetFullPath(path).StartsWith(normAppDir, PathComparison))
                        return true;
                }
                catch (Exception)
                {
                    // 无法读取其它会话进程路径时保守忽略。
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
        return false;
    }

    private static void CopyDirectoryFresh(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            var dstFile = Path.Combine(destinationDir, rel);
            var parent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(srcFile, dstFile, overwrite: true);
            CopyUnixModeIfApplicable(srcFile, dstFile);
        }
    }

    private static void PruneOldVersionDirectories(string versionsDir, string activeFolderName, int keepVersions)
    {
        try
        {
            var regularDirs = Directory.EnumerateDirectories(versionsDir)
                .Select(d => new DirectoryInfo(d))
                .Where(d => !d.Name.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var ranked = RankVersionDirectories(regularDirs);
            var keep = Math.Max(1, keepVersions);
            var kept = new List<string>(keep);
            if (!string.IsNullOrEmpty(activeFolderName) &&
                regularDirs.Any(d => string.Equals(d.Name, activeFolderName, PathComparison)))
            {
                kept.Add(activeFolderName);
            }
            foreach (var dir in ranked)
            {
                if (kept.Count >= keep) break;
                if (string.Equals(dir.Name, activeFolderName, PathComparison)) continue;
                kept.Add(dir.Name);
            }
            foreach (var dir in regularDirs)
            {
                if (kept.Contains(dir.Name, PathComparer)) continue;
                _ = TryDeleteUnusedDirectory(dir);
            }
        }
        catch (Exception)
        {
            // 清理旧版本失败不影响主更新成功。
        }
    }

    private static void TryCleanupOldTrash(string installRoot)
    {
        var trashRoot = Path.Combine(installRoot, OldTrashDirectoryName);
        if (!Directory.Exists(trashRoot)) return;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(trashRoot).ToArray())
            {
                try
                {
                    if (Directory.Exists(entry)) _ = TryDeleteUnusedDirectory(new DirectoryInfo(entry));
                    else File.Delete(entry);
                }
                catch { }
            }
            if (!Directory.EnumerateFileSystemEntries(trashRoot).Any())
                Directory.Delete(trashRoot);
        }
        catch { }
    }

    private static void ExtractArchiveSafely(string archivePath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(destinationDir, entry.FullName));
                if (!target.StartsWith(fullDest, PathComparison))
                    throw new InvalidDataException($"压缩包包含越界路径：{entry.FullName}");
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(target, overwrite: true);
            }
            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(archivePath);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);
            using var tar = new TarReader(gzip);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                    throw new InvalidDataException($"tar.gz 归档包含禁止的链接条目：{entry.Name}");

                var normalized = (entry.Name ?? string.Empty).Replace('\\', '/');
                while (normalized.StartsWith("./", StringComparison.Ordinal))
                    normalized = normalized[2..];
                if (string.IsNullOrWhiteSpace(normalized) || normalized == ".") continue;
                if (normalized.StartsWith('/') || normalized.Contains(':'))
                    throw new InvalidDataException($"tar.gz 归档包含绝对路径：{entry.Name}");
                var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(s => s == ".."))
                    throw new InvalidDataException($"tar.gz 归档包含越界路径：{entry.Name}");

                var target = Path.GetFullPath(Path.Combine(destinationDir, Path.Combine(segments)));
                if (!target.StartsWith(fullDest, PathComparison))
                    throw new InvalidDataException($"tar.gz 归档包含越界路径：{entry.Name}");
                if (entry.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(target);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    entry.ExtractToFile(target, overwrite: true);
                    if (!OperatingSystem.IsWindows() && entry.Mode != 0)
                    {
#pragma warning disable CA1416
                        var safeMode = entry.Mode & ~(UnixFileMode.SetUser | UnixFileMode.SetGroup);
                        try { File.SetUnixFileMode(target, safeMode); } catch { }
#pragma warning restore CA1416
                    }
                }
            }
            return;
        }

        throw new NotSupportedException($"不支持的更新归档格式（仅支持 .zip 与 .tar.gz）：{Path.GetFileName(archivePath)}");
    }

    private static string ResolvePayloadRoot(string extractedDir)
    {
        if (Directory.Exists(Path.Combine(extractedDir, "cli")) ||
            File.Exists(Path.Combine(extractedDir, IntegrityManifestName)))
            return extractedDir;

        var subDirs = Directory.GetDirectories(extractedDir);
        if (subDirs.Length == 1 &&
            (Directory.Exists(Path.Combine(subDirs[0], "cli")) ||
             File.Exists(Path.Combine(subDirs[0], IntegrityManifestName))))
            return subDirs[0];

        throw new InvalidDataException("更新归档结构无效：未找到 cli/ 目录或完整性清单。");
    }

    private static string? ReadInstalledVersion(string root)
    {
        var cliInfo = BuildInfo.Read(Path.Combine(root, "cli"));
        if (cliInfo is not null) return cliInfo.Version;
        return ReadComponentBuildVersion(Path.Combine(root, "app"))
               ?? ReadComponentBuildVersion(Path.Combine(root, "fui"))
               ?? ReadComponentBuildVersion(Path.Combine(root, "host"));
    }

    private static string? ReadComponentBuildVersion(string componentRoot)
    {
        var ptr = Path.Combine(componentRoot, "current.txt");
        if (File.Exists(ptr))
        {
            var rel = ReadRelativePointer(ptr);
            if (!string.IsNullOrWhiteSpace(rel))
            {
                var dir = Path.GetDirectoryName(Path.Combine(componentRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!string.IsNullOrEmpty(dir))
                {
                    var versioned = BuildInfo.Read(dir)?.Version;
                    if (!string.IsNullOrWhiteSpace(versioned))
                        return versioned;
                }
            }
        }
        return BuildInfo.Read(componentRoot)?.Version;
    }

    private static string? ReadRelativePointer(string pointerFile)
    {
        try
        {
            var raw = File.ReadAllText(pointerFile, Encoding.UTF8).Trim().TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains("..", StringComparison.Ordinal) ||
                Path.IsPathRooted(raw) || raw.Contains(':'))
                return null;
            return raw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool FilesIdentical(string fileA, string fileB)
    {
        if (!File.Exists(fileB)) return false;
        var infoA = new FileInfo(fileA);
        var infoB = new FileInfo(fileB);
        if (infoA.Length != infoB.Length) return false;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (File.GetUnixFileMode(fileA) != File.GetUnixFileMode(fileB))
                    return false;
            }
            catch { }
        }
        return string.Equals(ComputeSha256Hex(fileA), ComputeSha256Hex(fileB), StringComparison.Ordinal);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static async Task CopyAndHashAsync(
        Stream input,
        Stream output,
        IncrementalHash hasher,
        long? totalLength,
        string label,
        IProgress<UpdateProgressInfo>? progress,
        CancellationToken ct)
    {
        var buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;
        while ((bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            hasher.AppendData(buffer, 0, bytesRead);
            totalRead += bytesRead;
            var pct = totalLength is > 0 ? Math.Min(100.0, (double)totalRead / totalLength.Value * 100.0) : 0.0;
            progress?.Report(new UpdateProgressInfo(totalRead, totalLength, pct, $"{label}... {pct:F1}%"));
        }
    }

    private static void CopyUnixModeIfApplicable(string sourceFile, string destFile)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(destFile, File.GetUnixFileMode(sourceFile)); } catch { }
        }
    }

    private static void RemoveEmptySubdirectories(string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length)
                     .ToArray())
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { }
        }
    }

    private static string SanitizeVersionFolder(string version)
    {
        var sb = new StringBuilder(version.Length);
        foreach (var c in version.Trim())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.Length > 0 ? sb.ToString() : "latest";
    }

    private static Version? TryParseDirectoryVersion(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var digits = 0;
        while (digits < name.Length && (char.IsAsciiDigit(name[digits]) || name[digits] == '.')) digits++;
        if (digits == 0) return null;
        var text = name[..digits].TrimEnd('.');
        if (!text.Contains('.', StringComparison.Ordinal)) return null;
        return Version.TryParse(text, out var parsed) ? parsed : null;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
