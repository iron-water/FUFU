using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fumo;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 真实子进程强杀 + 重启恢复（--starry-contract 独立测试 root/服务上的第 4 步补充，不替代既有 Crash() 依赖安装期强杀）。
/// 仅用夹具自有 Git 延迟 smudge filter 与受信依赖安装命令，在已预留 / 检出中 / pin + 基线物化待发布 /
/// 视图物化待发布阶段强杀真实 --fork-child 子进程；重启后核对暂存、未交付视图、半成品依赖缓存与保护引用
/// （合法基线缓存 pin 除外）的回收，以及中断提交可重新分叉。不修改生产代码、不注入宿主、不放宽 DACL。
/// </summary>
internal static class StarryCrashTests
{
    private const string Host = "workspace-test";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(string root, WorkspaceService ws)
    {
        root = Path.GetFullPath(root);
        var relative = Path.GetRelativePath(Path.GetTempPath(), root);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) || Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("Expected a fresh crash fixture root inside the isolated temporary home");

        var supported = ws.Pool.Support.Supported;
        Console.WriteLine($"StarryCrashTests: volume={ws.Pool.Support.FileSystem ?? "unknown"} supported={supported} pool={ws.Pool.Root}");
        var service = ws;
        if (supported)
        {
            service = await CheckoutCrashAsync(root, service, "refs-checkout", supported: true);
            service = await InstallCrashAsync(root, service, "refs-install", supported: true);
            await ViewMaterializedCrashAsync(root, service, "refs-ready");
        }
        else
        {
            service = await CheckoutCrashAsync(root, service, "ntfs-checkout", supported: false);
            service = await InstallCrashAsync(root, service, "ntfs-install", supported: false);
            Console.WriteLine("SKIP starry-crash/refs-pin-staged-materialized-awaiting-publish: 当前卷不支持写时复制；请在 ReFS/Dev Drive 测试卷上运行 --starry-contract 覆盖 pin/基线物化待发布阶段");
        }
        _ = service;
    }

    // 已预留记录 + pin 已建，强杀发生在检出中（NTFS 直接检入视图；ReFS 先检出暂存基线，尚未发布到 b/）。
    private static async Task<WorkspaceService> CheckoutCrashAsync(string root, WorkspaceService ws, string name, bool supported)
    {
        var phase = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(phase, "repo")).FullName;
        var commit = await InitCheckoutRepoAsync(repo);
        var marker = Path.Combine(phase, "checkout-started");
        await ArmDelayFilterAsync(repo);
        await KillForkChildAsync(ws.Pool.DataRoot, repo, marker);

        var meta = InterruptedMeta(ws.Pool, repo, commit);
        var view = Path.ChangeExtension(meta, null)!;
        Check(File.Exists(WorkspaceService.OwnerFile(view)), $"Starry crash {name}: 已预留视图记录与 owner 文件并存");
        var refs = await FumoRefsAsync(repo);
        CheckPin(refs, ws.Pool, commit, true, name + " at kill");
        Check(!HasBaseEntry(ws.Pool, commit), $"Starry crash {name}: 基线尚未发布到 b/");
        var stages = StageDirs(ws.Pool);
        Check(stages.Any(stage => JournalCommit(stage) == commit), $"Starry crash {name}: 暂存保留 starry-view 日志");
        if (supported)
        {
            var baseStage = stages.SingleOrDefault(stage => File.Exists(Path.Combine(stage, "pin.json")));
            Check(baseStage is not null && JsonString(Path.Combine(baseStage, "pin.json"), "commit") == commit &&
                File.Exists(Path.Combine(baseStage, "tree", ".git", "HEAD")),
                $"Starry crash {name}: pin.json 与检出中的暂存基线并存（pin + 基线物化待发布）");
        }
        else
        {
            Check(Directory.Exists(view) && File.Exists(Path.Combine(view, ".git", "HEAD")),
                $"Starry crash {name}: 已预留视图目录在强杀时处于部分检出");
        }

        await Git(repo, "config", "--local", "--remove-section", "filter.delay");
        var trigger = await CommitTriggerAsync(repo, "recovery trigger\n", "recovery trigger");

        var restarted = Restart(ws);
        Check(!CanOpen(restarted, view), $"Starry crash {name}: 重启后未交付预留视图不可打开");
        await using (var recovered = await restarted.ForkAsync(Request(repo, "recover-" + name), "HEAD"))
        {
            Check(recovered.Record.Ready && recovered.BaseCommit == trigger &&
                File.ReadAllText(Path.Combine(recovered.Root, "tracked.txt")) == "recovery trigger\n" &&
                File.ReadAllBytes(Path.Combine(recovered.Root, "delayed.bin")).AsSpan().SequenceEqual(CheckoutPayload()),
                $"Starry crash {name}: 重启后新分叉可用且延迟 filter 已移除");
            AssertInterruptedCleaned(restarted.Pool, meta, view, commit, name);
            var during = await FumoRefsAsync(repo);
            CheckPin(during, restarted.Pool, commit, false, name + " recovered");
            CheckPin(during, restarted.Pool, trigger, true, name + " live recovery view");
        }
        var after = await FumoRefsAsync(repo);
        if (supported)
        {
            Check(HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 恢复触发的基线缓存合法保留");
            CheckPin(after, restarted.Pool, trigger, true, name + " cached baseline");
        }
        else
        {
            Check(!HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 非 CoW 卷不产生基线缓存");
            CheckPin(after, restarted.Pool, trigger, false, name + " after dispose");
        }
        Check(!after.Keys.Any(IsExtraProtection), $"Starry crash {name}: 无 kept/import 额外保护引用");

        await using (var retry = await restarted.ForkAsync(Request(repo, "retry-" + name), commit))
        {
            Check(retry.Record.Ready && retry.BaseCommit == commit &&
                File.ReadAllText(Path.Combine(retry.Root, "tracked.txt")) == "checkout crash base\n" &&
                File.ReadAllBytes(Path.Combine(retry.Root, "delayed.bin")).AsSpan().SequenceEqual(CheckoutPayload()),
                $"Starry crash {name}: 中断提交可重新分叉并完整检出");
        }
        var final = await FumoRefsAsync(repo);
        if (supported)
        {
            Check(HasBaseEntry(restarted.Pool, commit) && HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 两个基线缓存均已发布");
            CheckPin(final, restarted.Pool, commit, true, name + " retried cached baseline");
            CheckPin(final, restarted.Pool, trigger, true, name + " cached baseline");
            Check(!final.Keys.Any(IsExtraProtection), $"Starry crash {name}: 释放后无 kept/import 额外保护引用");
        }
        else
        {
            Check(!HasBaseEntry(restarted.Pool, commit) && !HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 非 CoW 卷不产生基线缓存");
            CheckPin(final, restarted.Pool, commit, false, name + " retried released");
            CheckPin(final, restarted.Pool, trigger, false, name + " released");
            Check(final.Count == 0, $"Starry crash {name}: 释放后无任何 refs/fumo 保护引用");
        }
        Check(!RecordFiles(restarted.Pool).Any(), $"Starry crash {name}: 无残留视图记录");
        Check(!Directory.EnumerateDirectories(Path.Combine(restarted.Pool.Root, "s")).Any(), $"Starry crash {name}: 暂存目录已清空");
        return restarted;
    }

    // 受信依赖安装期强杀：NTFS 为视图已完整检出待 Ready；ReFS 为暂存基线已完整检出待发布。
    private static async Task<WorkspaceService> InstallCrashAsync(string root, WorkspaceService ws, string name, bool supported)
    {
        var phase = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(phase, "repo")).FullName;
        var commit = await InitInstallRepoAsync(repo);
        var marker = Path.Combine(phase, "install-started");
        var delayInstall = OperatingSystem.IsWindows()
            ? $"echo start>\"{marker}\" && ping -n 60 127.0.0.1 >nul"
            : $"touch '{marker}' && sleep 60";
        await ConfigureDependencyAsync(repo, delayInstall);
        await KillForkChildAsync(ws.Pool.DataRoot, repo, marker);

        var meta = InterruptedMeta(ws.Pool, repo, commit);
        var view = Path.ChangeExtension(meta, null)!;
        Check(File.Exists(WorkspaceService.OwnerFile(view)), $"Starry crash {name}: 已预留视图记录与 owner 文件并存");
        var refs = await FumoRefsAsync(repo);
        CheckPin(refs, ws.Pool, commit, true, name + " at kill");
        Check(!HasBaseEntry(ws.Pool, commit), $"Starry crash {name}: 基线尚未发布到 b/");
        var stages = StageDirs(ws.Pool);
        Check(stages.Any(stage => JournalCommit(stage) == commit), $"Starry crash {name}: 暂存保留 starry-view 日志");
        var treeStages = stages.Where(stage => Directory.Exists(Path.Combine(stage, "tree"))).ToArray();
        Check(treeStages.Length == (supported ? 2 : 1), $"Starry crash {name}: 暂存包含受信安装工作树 {treeStages.Length} 个");
        if (supported)
        {
            var baseStage = stages.SingleOrDefault(stage => File.Exists(Path.Combine(stage, "pin.json")));
            Check(baseStage is not null && JsonString(Path.Combine(baseStage, "pin.json"), "commit") == commit &&
                File.Exists(Path.Combine(baseStage, "tree", ".git", "HEAD")) && File.Exists(Path.Combine(baseStage, "tree", "lock")),
                $"Starry crash {name}: 暂存基线已完成检出并等待发布（pin + 已物化待发布）");
            Check(!Directory.Exists(view), $"Starry crash {name}: 基线未发布前视图目录尚未创建");
        }
        else
        {
            Check(File.Exists(Path.Combine(view, ".git", "HEAD")) && File.Exists(Path.Combine(view, "lock")) && File.Exists(Path.Combine(view, "tracked.txt")),
                $"Starry crash {name}: 视图已完成检出（视图已物化待发布）");
        }
        var incomplete = Directory.EnumerateDirectories(ws.Pool.Dependencies).Where(d => !File.Exists(Path.Combine(d, "entry.json"))).ToArray();
        Check(incomplete.Length >= 1, $"Starry crash {name}: 依赖缓存留有安装中的半成品条目");

        var quickInstall = OperatingSystem.IsWindows() ? "mkdir deps && echo pkg>deps\\pkg" : "mkdir -p deps && echo pkg > deps/pkg";
        await ConfigureDependencyAsync(repo, quickInstall);
        var trigger = await CommitTriggerAsync(repo, "install recovery trigger\n", "install recovery trigger");

        var restarted = Restart(ws);
        Check(!CanOpen(restarted, view), $"Starry crash {name}: 重启后未交付预留视图不可打开");
        await using (var recovered = await restarted.ForkAsync(Request(repo, "recover-" + name), "HEAD"))
        {
            Check(recovered.Record.Ready && recovered.BaseCommit == trigger &&
                File.ReadAllText(Path.Combine(recovered.Root, "tracked.txt")) == "install recovery trigger\n" &&
                File.ReadAllText(Path.Combine(recovered.Root, "deps", "pkg")).Trim() == "pkg",
                $"Starry crash {name}: 重启后新分叉可用且受信依赖重新安装");
            AssertInterruptedCleaned(restarted.Pool, meta, view, commit, name);
            foreach (var stale in incomplete)
                Check(!Directory.Exists(stale), $"Starry crash {name}: 半成品依赖缓存已回收 ({Path.GetFileName(stale)})");
            Check(Directory.EnumerateDirectories(restarted.Pool.Dependencies).All(d => File.Exists(Path.Combine(d, "entry.json"))),
                $"Starry crash {name}: 依赖缓存无半成品");
            var during = await FumoRefsAsync(repo);
            CheckPin(during, restarted.Pool, commit, false, name + " recovered");
            CheckPin(during, restarted.Pool, trigger, true, name + " live recovery view");
        }
        var after = await FumoRefsAsync(repo);
        if (supported)
        {
            Check(HasBaseEntry(restarted.Pool, trigger) && !HasBaseEntry(restarted.Pool, commit), $"Starry crash {name}: 仅恢复触发的基线缓存合法保留");
            CheckPin(after, restarted.Pool, trigger, true, name + " cached baseline");
        }
        else
        {
            Check(!HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 非 CoW 卷不产生基线缓存");
            CheckPin(after, restarted.Pool, trigger, false, name + " after dispose");
        }
        Check(!after.Keys.Any(IsExtraProtection), $"Starry crash {name}: 无 kept/import 额外保护引用");

        await using (var retry = await restarted.ForkAsync(Request(repo, "retry-" + name), commit))
        {
            Check(retry.Record.Ready && retry.BaseCommit == commit &&
                File.ReadAllText(Path.Combine(retry.Root, "tracked.txt")) == "install crash base\n" &&
                File.ReadAllText(Path.Combine(retry.Root, "deps", "pkg")).Trim() == "pkg",
                $"Starry crash {name}: 中断提交可重新分叉并复用受信依赖");
        }
        var final = await FumoRefsAsync(repo);
        if (supported)
        {
            Check(HasBaseEntry(restarted.Pool, commit) && HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 两个基线缓存均已发布");
            CheckPin(final, restarted.Pool, commit, true, name + " retried cached baseline");
            CheckPin(final, restarted.Pool, trigger, true, name + " cached baseline");
            Check(!final.Keys.Any(IsExtraProtection), $"Starry crash {name}: 释放后无 kept/import 额外保护引用");
        }
        else
        {
            Check(!HasBaseEntry(restarted.Pool, commit) && !HasBaseEntry(restarted.Pool, trigger), $"Starry crash {name}: 非 CoW 卷不产生基线缓存");
            CheckPin(final, restarted.Pool, commit, false, name + " retried released");
            CheckPin(final, restarted.Pool, trigger, false, name + " released");
            Check(final.Count == 0, $"Starry crash {name}: 释放后无任何 refs/fumo 保护引用");
        }
        Check(!RecordFiles(restarted.Pool).Any(), $"Starry crash {name}: 无残留视图记录");
        Check(!Directory.EnumerateDirectories(Path.Combine(restarted.Pool.Root, "s")).Any(), $"Starry crash {name}: 暂存目录已清空");
        return restarted;
    }

    // ReFS 视图已克隆物化、但记录尚未 Ready 时的最后强杀点：使用真实 Trim 驱逐路径。
    // 独立数据根 + 嵌套小预算池：先留下 repoA 的缓存基线并销毁其视图，再独占 repoA 的
    // fumo-base-refs.lock；子进程 fork 完全独立的 repoB，克隆完成后 Trim 驱逐 A 的基线并
    // 在 UnpinIfUnused 等待 A 的锁，此时强杀。重启回收 B，同时验证 A 的孤儿 pin 被恢复释放。
    private static async Task ViewMaterializedCrashAsync(string root, WorkspaceService ws, string name)
    {
        var phase = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var repoA = Directory.CreateDirectory(Path.Combine(phase, "repo-a")).FullName;
        var repoB = Directory.CreateDirectory(Path.Combine(phase, "repo-b")).FullName;
        var commitA = await InitRefsRepoAsync(repoA, "A");
        var commitB = await InitRefsRepoAsync(repoB, "B");
        var sandbox = Path.Combine(ws.Pool.Root, "crash-" + Guid.NewGuid().ToString("N")[..10]);
        if (Path.Exists(sandbox)) throw new IOException("Unexpected refs crash sandbox collision");
        var sandboxRoot = Directory.CreateDirectory(sandbox);
        var data = Directory.CreateDirectory(Path.Combine(phase, "data")).FullName;
        var poolRoot = Path.Combine(sandbox, "pool");
        var initial = new WorkspaceOptions(Root: poolRoot, BudgetBytes: 256L << 20);
        File.WriteAllText(Path.Combine(data, "workspace-root.json"), JsonSerializer.Serialize(initial, JsonSerializerOptions.Web));
        FileStream? blocker = null;
        try
        {
            var isolated = new WorkspaceService(data);
            Check(isolated.Pool.Support.Supported && SamePath(isolated.Pool.Root, poolRoot),
                $"Starry crash {name}: 独立数据根的嵌套池位于支持写时复制的卷");
            await using (var viewA = await isolated.ForkAsync(Request(repoA, "cache-" + name), "HEAD"))
            {
                Check(viewA.Record.Ready && viewA.BaseCommit == commitA,
                    $"Starry crash {name}: repoA 缓存基线视图创建成功");
            }
            Check(!RecordFiles(isolated.Pool).Any() && HasBaseEntry(isolated.Pool, commitA),
                $"Starry crash {name}: repoA 视图销毁后缓存基线保留");
            CheckPin(await FumoRefsAsync(repoA), isolated.Pool, commitA, true, name + " A cached baseline");
            var baseDir = Directory.EnumerateDirectories(isolated.Pool.Bases)
                .Single(dir => JsonString(Path.Combine(dir, "entry.json"), "commit") == commitA);
            var aBytes = JsonLong(Path.Combine(baseDir, "entry.json"), "bytes");
            Check(aBytes > 0, $"Starry crash {name}: repoA 基线大小可计量");
            var options = initial with { BudgetBytes = aBytes + Math.Max(1, aBytes / 2) };
            WorkspacePool.Configure(data, options);
            isolated = new WorkspaceService(data);
            Check(isolated.Pool.BudgetBytes == options.BudgetBytes, $"Starry crash {name}: 预算只容得下一个基线缓存");

            var lockPath = Path.Combine(repoA, ".git", "fumo-base-refs.lock");
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
            blocker = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            const string committedB = "refs crash B\n";
            bool AtTrimPause()
            {
                try
                {
                    if (HasBaseEntry(isolated.Pool, commitA) || !HasBaseEntry(isolated.Pool, commitB)) return false;
                    var records = RecordFiles(isolated.Pool).Select(ReadRecord)
                        .Where(record => record.Provider == "starry" && !record.Ready && record.Identity.BaseCommit == commitB).ToArray();
                    if (records.Length != 1) return false;
                    var view = records[0].Identity.ViewRoot;
                    if (!File.Exists(Path.Combine(view, "tracked.txt")) || File.ReadAllText(Path.Combine(view, "tracked.txt")) != committedB) return false;
                    return File.Exists(Path.Combine(view, ".git", "HEAD"));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
            }
            await KillForkChildWhenAsync(data, repoB, AtTrimPause, async () =>
            {
                var record = RecordFiles(isolated.Pool).Select(ReadRecord)
                    .Single(item => item.Provider == "starry" && item.Identity.BaseCommit == commitB && !item.Ready);
                var view = record.Identity.ViewRoot;
                Check(!record.Ready && File.Exists(Path.Combine(view, ".git", "HEAD")) &&
                    File.ReadAllText(Path.Combine(view, "tracked.txt")) == committedB,
                    $"Starry crash {name}: 强杀时 B 视图已克隆物化，预留记录尚未 Ready");
                Check(HasBaseEntry(isolated.Pool, commitB) && !HasBaseEntry(isolated.Pool, commitA),
                    $"Starry crash {name}: 强杀时 A 缓存基线已被驱逐、B 基线保留");
                await Task.Delay(150);
                Check(RecordFiles(isolated.Pool).Select(ReadRecord).Any(item => item.Identity.BaseCommit == commitB && !item.Ready),
                    $"Starry crash {name}: Trim 在 UnpinIfUnused 等待 A 锁，B 尚未发布");
                CheckPin(await FumoRefsAsync(repoA), isolated.Pool, commitA, true, name + " A pin waiting behind lock");
            }, "视图物化待 Ready");

            var interrupted = RecordFiles(isolated.Pool).Select(ReadRecord)
                .Single(record => record.Provider == "starry" && record.Identity.BaseCommit == commitB && !record.Ready);
            var interruptedView = interrupted.Identity.ViewRoot;
            var interruptedMeta = interruptedView + ".json";
            Check(!interrupted.Ready && File.Exists(interruptedMeta) && Directory.Exists(interruptedView) &&
                File.Exists(WorkspaceService.OwnerFile(interruptedView)),
                $"Starry crash {name}: 强杀后 B 视图/预留记录/owner 并存且未交付");
            CheckPin(await FumoRefsAsync(repoA), isolated.Pool, commitA, true, name + " A pin orphaned at kill");

            blocker.Dispose(); blocker = null;
            WorkspacePool.Configure(data, options);
            var restarted = new WorkspaceService(data);
            await using (var recovered = await restarted.ForkAsync(Request(repoB, "recover-" + name), "HEAD"))
            {
                Check(recovered.Record.Ready && recovered.BaseCommit == commitB &&
                    File.ReadAllText(Path.Combine(recovered.Root, "tracked.txt")) == committedB,
                    $"Starry crash {name}: 重启后 B 可重新分叉并完整检出");
                Check(!SamePath(recovered.Root, interruptedView) &&
                    !RecordFiles(restarted.Pool).Select(ReadRecord).Any(record => SamePath(record.Identity.ViewRoot, interruptedView)),
                    $"Starry crash {name}: 中断的 B 预留视图记录已回收");
                Check(!File.Exists(interruptedMeta) && !Directory.Exists(interruptedView) &&
                    !File.Exists(WorkspaceService.OwnerFile(interruptedView)),
                    $"Starry crash {name}: 中断的 B 视图、记录和所有者均已回收");
                Check(!Directory.EnumerateDirectories(Path.Combine(restarted.Pool.Root, "s")).Any(),
                    $"Starry crash {name}: 暂存目录（含待释放 pin 日志）已清空");
                var refsA = await FumoRefsAsync(repoA);
                CheckPin(refsA, restarted.Pool, commitA, false, name + " orphaned A pin released after recovery");
                Check(refsA.Count == 0, $"Starry crash {name}: A 仓库无残留 refs/fumo 引用");
                Check(HasBaseEntry(restarted.Pool, commitB) && !HasBaseEntry(restarted.Pool, commitA),
                    $"Starry crash {name}: 仅 B 缓存基线保留");
                CheckPin(await FumoRefsAsync(repoB), restarted.Pool, commitB, true, name + " B cached baseline pin");
            }
            var final = await FumoRefsAsync(repoB);
            CheckPin(final, restarted.Pool, commitB, true, name + " B cache outlives last view");
            Check(!final.Keys.Any(IsExtraProtection), $"Starry crash {name}: 无 kept/import 额外保护引用");
            Check(!RecordFiles(restarted.Pool).Any(), $"Starry crash {name}: 无残留视图记录");
            Check(!Directory.EnumerateDirectories(Path.Combine(restarted.Pool.Root, "s")).Any(),
                $"Starry crash {name}: 暂存目录已清空");
        }
        finally
        {
            try { blocker?.Dispose(); } catch { }
            CleanAndVerifyRemoved(sandboxRoot);
        }
    }

    private static async Task<string> InitRefsRepoAsync(string repo, string label)
    {
        await InitRepoAsync(repo);
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "refs crash " + label + "\n");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-qm", "refs crash base");
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static byte[] CheckoutPayload() => Enumerable.Range(0, 257).Select(i => (byte)((i * 37 + 11) % 251)).ToArray();

    private static async Task<string> InitCheckoutRepoAsync(string repo)
    {
        await InitRepoAsync(repo);
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "delayed.bin filter=delay\n");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "checkout crash base\n");
        File.WriteAllBytes(Path.Combine(repo, "delayed.bin"), CheckoutPayload());
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-qm", "checkout crash base");
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static async Task<string> InitInstallRepoAsync(string repo)
    {
        await InitRepoAsync(repo);
        File.WriteAllText(Path.Combine(repo, "lock"), "one\r\n");
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), "install crash base\n");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-qm", "install crash base");
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static async Task InitRepoAsync(string repo)
    {
        Directory.CreateDirectory(repo);
        await Git(repo, "init", "-q", "--template=", "--initial-branch=main");
        await Git(repo, "config", "core.autocrlf", "false");
        await Git(repo, "config", "core.eol", "lf");
        await Git(repo, "config", "core.longpaths", "true");
        await Git(repo, "config", "commit.gpgsign", "false");
        await Git(repo, "config", "gc.auto", "0");
    }

    // 延迟由夹具仓库自己的 Git smudge filter 提供；命令经 sh 读取子进程环境变量，避免路径引号问题。
    private static async Task ArmDelayFilterAsync(string repo)
    {
        var delay = OperatingSystem.IsWindows()
            ? "printf started > \"$STARRY_CRASH_MARKER\" && ping -n 60 127.0.0.1 > /dev/null && cat"
            : "printf started > \"$STARRY_CRASH_MARKER\" && sleep 60 && cat";
        await Git(repo, "config", "--local", "filter.delay.smudge", delay);
        await Git(repo, "config", "--local", "filter.delay.required", "true");
    }

    private static async Task ConfigureDependencyAsync(string repo, string install)
    {
        var dir = Directory.CreateDirectory(Path.Combine(repo, ".fumo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "workspace.json"), JsonSerializer.Serialize(new
        {
            dependencies = new[] { new { lockfiles = new[] { "lock" }, install, share = new[] { "deps" } } }
        }));
    }

    private static async Task<string> CommitTriggerAsync(string repo, string text, string message)
    {
        File.WriteAllText(Path.Combine(repo, "tracked.txt"), text);
        await Git(repo, "add", "tracked.txt");
        await Git(repo, "commit", "-qm", message);
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static WorkspaceRequest Request(string repo, string task) => new(repo, repo, "P", task, Host, Trusted: () => true);

    private static WorkspaceService Restart(WorkspaceService ws)
    {
        WorkspacePool.Configure(ws.Pool.DataRoot, ws.Pool.Options);
        return new WorkspaceService(ws.Pool.DataRoot);
    }

    private static bool CanOpen(WorkspaceService service, string view)
    {
        try { _ = service.Open(view); return true; }
        catch (IOException) { return false; }
    }

    private static async Task KillForkChildAsync(string dataRoot, string repo, string marker)
    {
        var start = new ProcessStartInfo(FindDotnet())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { typeof(WorkspaceScenarios).Assembly.Location, "--fork-child", dataRoot, repo })
            start.ArgumentList.Add(arg);
        start.Environment["STARRY_CRASH_MARKER"] = marker.Replace('\\', '/');
        using var child = Process.Start(start) ?? throw new IOException("无法启动 --fork-child 强杀子进程");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            var watch = Stopwatch.StartNew();
            while (!File.Exists(marker) && watch.Elapsed.TotalSeconds < 30 && !child.HasExited) await Task.Delay(25);
            if (!File.Exists(marker))
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                throw new Exception($"强杀点 {Path.GetFileName(marker)} 未到达：子进程退出码 {child.ExitCode}；stderr={await stderr}");
            }
            if (child.HasExited)
                throw new Exception($"子进程在强杀前已退出（{child.ExitCode}）：{await stderr}");
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                catch { }
            }
            try { await Task.WhenAll(stdout, stderr); } catch { }
        }
        await Task.Delay(100);
    }

    // 与 KillForkChildAsync 相同地启动真实 --fork-child 子进程，但以状态谓词和核实回调
    // 代替标记文件：在核实回调通过后强杀，且任何失败都会在 finally 中回收子进程。
    private static async Task KillForkChildWhenAsync(string dataRoot, string repo, Func<bool> reached, Func<Task> verify, string description)
    {
        var start = new ProcessStartInfo(FindDotnet())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { typeof(WorkspaceScenarios).Assembly.Location, "--fork-child", dataRoot, repo })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("无法启动 --fork-child 强杀子进程");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        Exception? failure = null;
        try
        {
            var watch = Stopwatch.StartNew();
            while (!reached())
            {
                if (child.HasExited) { failure = new Exception($"子进程在{description}前已退出（{child.ExitCode}）"); break; }
                if (watch.Elapsed.TotalSeconds >= 30) { failure = new Exception($"未在 30 秒内到达{description}"); break; }
                await Task.Delay(25);
            }
            if (failure is null)
            {
                if (child.HasExited) failure = new Exception($"子进程在强杀前已退出（{child.ExitCode}）");
                else
                {
                    try { await verify(); }
                    catch (Exception error) { failure = error; }
                }
            }
            if (failure is null)
            {
                if (child.HasExited) failure = new Exception($"子进程在强杀前已退出（{child.ExitCode}）");
                else
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    await Task.Delay(100);
                }
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                catch { }
            }
            try { await Task.WhenAll(stdout, stderr); } catch { }
        }
        if (failure is not null)
        {
            string? error = null;
            try { error = await stderr; } catch { }
            if (!string.IsNullOrWhiteSpace(error)) throw new Exception(failure.Message + "；stderr=" + error.Trim(), failure);
            throw new Exception(failure.Message, failure);
        }
    }

    private static string InterruptedMeta(WorkspacePool pool, string repo, string commit)
    {
        var matches = RecordFiles(pool)
            .Select(path => (Path: path, Record: ReadRecord(path)))
            .Where(x => x.Record.Provider == "starry" && !x.Record.Ready && !x.Record.Retired &&
                x.Record.Identity.BaseCommit == commit && SamePath(x.Record.Identity.ProjectPath, repo))
            .ToArray();
        if (matches.Length != 1)
            throw new Exception($"预期恰好一个已预留视图记录，实际 {matches.Length} 个");
        var (meta, record) = matches[0];
        var view = Path.Combine(pool.Views, Path.GetFileNameWithoutExtension(meta));
        if (!SamePath(record.Identity.ViewRoot, view) || !SamePath(Path.GetDirectoryName(meta)!, pool.Views))
            throw new Exception("预留视图记录的身份与托管视图路径不一致");
        return meta;
    }

    private static void AssertInterruptedCleaned(WorkspacePool pool, string meta, string view, string commit, string name)
    {
        Check(!File.Exists(meta) && !Directory.Exists(view) && !File.Exists(WorkspaceService.OwnerFile(view)),
            $"Starry crash {name}: 中断的预留视图、记录和所有者均已回收");
        Check(!RecordFiles(pool).Select(ReadRecord).Any(record => record.Provider == "starry" && record.Identity.BaseCommit == commit),
            $"Starry crash {name}: 无指向中断提交的残留视图记录");
        Check(!Directory.EnumerateDirectories(Path.Combine(pool.Root, "s")).Any(), $"Starry crash {name}: 暂存目录已清空");
    }

    private static IEnumerable<string> RecordFiles(WorkspacePool pool) =>
        Directory.Exists(pool.Views)
            ? Directory.GetFiles(pool.Views, "*.json").Where(path => IsShortId(Path.GetFileNameWithoutExtension(path)))
            : Enumerable.Empty<string>();

    private static bool IsShortId(string name) => name.Length == 10 && name.All(char.IsAsciiHexDigit);

    private static WorkspaceRecord ReadRecord(string path) =>
        JsonSerializer.Deserialize<WorkspaceRecord>(File.ReadAllBytes(path), Web) ?? throw new InvalidDataException(path);

    private static string[] StageDirs(WorkspacePool pool)
    {
        var staging = Path.Combine(pool.Root, "s");
        return Directory.Exists(staging) ? Directory.GetDirectories(staging) : [];
    }

    private static string? JournalCommit(string stage)
    {
        var file = Path.Combine(stage, "starry-view.json");
        return File.Exists(file) ? JsonString(file, "commit") : null;
    }

    private static string? JsonString(string file, string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in document.RootElement.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        return null;
    }

    private static long JsonLong(string file, string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        if (document.RootElement.ValueKind != JsonValueKind.Object) return 0;
        foreach (var property in document.RootElement.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var value))
                return value;
        return 0;
    }

    private static bool HasBaseEntry(WorkspacePool pool, string commit)
    {
        if (!Directory.Exists(pool.Bases)) return false;
        foreach (var dir in Directory.EnumerateDirectories(pool.Bases))
        {
            var file = Path.Combine(dir, "entry.json");
            if (File.Exists(file) && JsonString(file, "commit") == commit) return true;
        }
        return false;
    }

    private static async Task<Dictionary<string, string>> FumoRefsAsync(string repo)
    {
        var lines = await Git(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/fumo/");
        return lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ')).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
    }

    private static bool IsExtraProtection(string refName) =>
        refName.StartsWith("refs/fumo/kept/", StringComparison.Ordinal) || refName.StartsWith("refs/fumo/import/", StringComparison.Ordinal);

    private static string PoolPinHash(WorkspacePool pool)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pool.Root));
        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static void CheckPin(Dictionary<string, string> refs, WorkspacePool pool, string commit, bool present, string phase)
    {
        var prefix = "refs/fumo/pins/" + commit + "/";
        var pin = prefix + PoolPinHash(pool);
        var alias = "refs/fumo/bases/" + commit;
        var pins = refs.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        var hasAlias = refs.TryGetValue(alias, out var target) && target == commit;
        Check(present ? pins.Length == 1 && pins[0].Key == pin && pins[0].Value == commit && hasAlias
                      : pins.Length == 0 && !refs.ContainsKey(alias),
            $"Starry crash {phase}: 共享池保护引用（单 pin + base 别名）{(present ? "存在" : "已释放")} {commit[..10]}");
    }

    private static bool SamePath(string? left, string? right)
    {
        if (left is null || right is null) return false;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return comparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));
    }
}
