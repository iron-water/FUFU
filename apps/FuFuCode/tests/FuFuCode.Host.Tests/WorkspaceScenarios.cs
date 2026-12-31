using Fumo;
using Fumo.Kernel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Starry;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Host.Tests;

internal static class WorkspaceScenarios
{
    private const string FixtureHost = "workspace-test";

    // Child processes must reach this dispatch before the normal Host suite starts.
    internal static async Task<bool> TryRunAsync(string[] args)
    {
        if (args is ["--fork-child", var dataRoot, var project])
        {
            await new WorkspaceService(dataRoot).ForkAsync(
                new(project, project, "P", "crash", FixtureHost, Trusted: () => true), "HEAD");
        }
        else if (args is ["--starry-contract", var volume])
        {
            await StarryContract(volume);
        }
        else if (args is ["--retire-child", var retireData, var retireView])
        {
            await new WorkspaceService(retireData).Open(retireView).DisposeAsync();
        }
        else if (args is ["--clone-quota", var quotaDrive])
        {
            await CloneQuota(quotaDrive);
        }
        else if (args is ["--workspace-hotpaths", var drive, var count, var runs, .. var shape] && shape.Length <= 1)
        {
            await WorkspaceHotPaths.Run(drive, int.Parse(count), int.Parse(runs), shape.FirstOrDefault() ?? "deep");
        }
        else if (args.Contains("--workspace") || args.Contains("--refs-bench"))
        {
            await Run(args);
        }
        else return false;
        return true;
    }

    // Real FSCTL stress, not 10,000 Git subprocess launches. Keep the clones alive so R: actually
    // accrues block references. The separate same-commit test exercises the durable provider rotation.
    internal static async Task CloneQuota(string drive)
    {
        var support = Trees.Probe(drive); if (!support.SupportsBlockCloning) throw new PlatformNotSupportedException(support.UnavailableReason);
        var root=Directory.CreateDirectory(Path.Combine(Path.GetFullPath(drive),"ff-dev-quota-"+Guid.NewGuid().ToString("N")));
        try
        {
            var basis=Directory.CreateDirectory(Path.Combine(root.FullName,"original")).FullName;var random=new byte[support.ClusterBytes];Random.Shared.NextBytes(random);File.WriteAllBytes(Path.Combine(basis,"block"),random);
            long fallbacks=0;for(int i=0;i<10_000;i++){var dest=Path.Combine(root.FullName,i.ToString());fallbacks+=Trees.CloneDirectory(basis,dest).ReferenceLimitFallbacks; if(i%1000==0 || i==9999)Check(File.ReadAllBytes(Path.Combine(dest,"block")).SequenceEqual(random),"block clone "+(i+1));}
            Console.WriteLine($"PASS 10,000 retained clones; error-347 physical fallbacks: {fallbacks}");await Task.CompletedTask;
        }
        finally {CleanAndVerifyRemoved(root);}
    }
    internal static async Task Run(string[] args)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var drive = Array.IndexOf(args, "--dev-drive");
        if (drive >= 0 || args.Contains("--refs-bench"))
        {
            await RunSingleFixture(args, id, drive);
            if (drive >= 0 && !args.Contains("--refs-bench")) await StarryContract(args[drive + 1]);
            return;
        }

        // Standard offline --workspace: fan out independent scenarios across isolated temp homes.
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = new (string Name, Func<Task> Run)[]
        {
            ("core-fork-publish", () => RunCoreForkPublishAsync(id + "-core")),
            ("crash-recovery", () => RunIsolatedCrashAsync(id + "-crash")),
            ("legacy-chat-protection", () => RunIsolatedLegacyChatProtectionAsync(id + "-legacy")),
            ("kept-workspace-commits", KeptWorkspaceCommitTests.RunAsync),
        };
        var results = await Task.WhenAll(tasks.Select(async t =>
        {
            await gate.WaitAsync();
            try
            {
                var sw = Stopwatch.StartNew();
                await t.Run();
                Console.WriteLine($"WORKSPACE CASE {t.Name}: PASS ({sw.ElapsedMilliseconds} ms)");
                return (Exception?)null;
            }
            catch (Exception e) { return e; }
            finally { gate.Release(); }
        }));
        var errors = results.OfType<Exception>().ToArray();
        if (errors.Length > 0) throw new AggregateException("Workspace scenarios failed", errors);
        if (OperatingSystem.IsWindows()) await StarryContract(Path.Combine(Directory.GetCurrentDirectory(), "tmp"));
    }

    private static async Task StarryContract(string volume)
    {
        var home = Directory.CreateTempSubdirectory("stw-");
        var pool = new DirectoryInfo(Path.Combine(Path.GetFullPath(volume), "sw-" + Guid.NewGuid().ToString("N")[..12]));
        if (pool.Exists || File.Exists(pool.FullName)) throw new IOException("Fixture collision");
        try
        {
            var data = home.CreateSubdirectory("data").FullName;
            File.WriteAllText(Path.Combine(data, "workspace-root.json"), JsonSerializer.Serialize(
                new WorkspaceOptions(Root: pool.FullName), JsonSerializerOptions.Web));
            var ws = new WorkspaceService(data);
            Check(ws.Pool.Root == pool.FullName, "Starry isolated contract pool");
            if (!ws.Pool.Support.Supported && ws.Pool.Support.FileSystem is not null)
                Check(ws.Pool.Status == "当前卷不支持写时复制，将完整检出", "Starry 非写时复制卷状态说明将完整检出");
            await StarryCheckoutTests.RunAsync(home.CreateSubdirectory("co").FullName, ws);
            await StarryLifecycleTests.RunAsync(home.CreateSubdirectory("gc").FullName, ws);
            await StarryCrashTests.RunAsync(home.CreateSubdirectory("crash").FullName, ws);
        }
        finally
        {
            if (File.Exists(Path.Combine(pool.FullName, "store.json")) && JsonSerializer.Deserialize<string>(
                File.ReadAllText(Path.Combine(pool.FullName, "store.json"))) == Path.Combine(home.FullName, "data"))
                CleanAndVerifyRemoved(pool);
            CleanAndVerifyRemoved(home);
        }
    }

    private static async Task<string> InitBasicRepoAsync(string repo, int commitCount)
    {
        await Git(repo, "init", "-q");
        await Git(repo, "config", "core.autocrlf", "true");
        await Git(repo, "config", "core.longpaths", "true");
        File.WriteAllText(Path.Combine(repo, "lock"), "one\r\n");
        string sha = "";
        for (int i = 0; i < commitCount; i++)
        {
            File.WriteAllText(Path.Combine(repo, "base.txt"), i + "\r\n");
            await Git(repo, "add", "-A");
            await Git(repo, "commit", "-qm", "base " + i);
            sha = await Git(repo, "rev-parse", "HEAD");
        }
        return sha;
    }

    private static async Task RunCoreForkPublishAsync(string id)
    {
        var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fws-" + id)).FullName;
        var layout = new AppDataLayout(Path.Combine(home, "data"));
        var repo = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        var ws = new WorkspaceService(layout.Root);
        var owned = ws.Pool.Root;
        try
        {
            await WorkspaceShadowLayoutChecks.Run(home);
            async Task RequireBaseline(string label)
            {
                try
                {
                    await using var invalid = await ws.ForkAsync(new(repo, repo, Host: FixtureHost), "HEAD");
                    throw new Exception("Fork succeeded without a committed baseline");
                }
                catch (IOException) { Check(true, label); }
            }
            await RequireBaseline("非仓库不能分叉");
            Check(!Directory.Exists(Path.Combine(repo, ".git")), "失败的分叉不初始化来源仓库");
            await Git(repo, "init", "-q");
            await RequireBaseline("还没有首次提交的仓库不能分叉");
            await Git(repo, "config", "core.autocrlf", "true");
            await Git(repo, "config", "core.longpaths", "true");
            var deep = Directory.CreateDirectory(Path.Combine(repo, string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat(new string('x', 41), 6)))).FullName;
            File.WriteAllText(Path.Combine(deep, "long.txt"), "long\r\n"); File.WriteAllText(Path.Combine(repo, "lock"), "one\r\n");
            var large = new byte[2 << 20]; large[0] = 27; large[^1] = 83;
            File.WriteAllBytes(Path.Combine(repo, "large.bin"), large);
            var commits = new List<string>(); for (int i = 0; i < 8; i++) { File.WriteAllText(Path.Combine(repo, "base.txt"), i + "\r\n"); await Git(repo, "add", "-A"); await Git(repo, "commit", "-qm", "base " + i); commits.Add(await Git(repo, "rev-parse", "HEAD")); }
            Directory.CreateDirectory(Path.Combine(repo, ".fumo")); var cfg = Path.Combine(repo, ".fumo", "workspace.json");
            var counter = Path.Combine(home, "installs"); var shell = OperatingSystem.IsWindows() ? $"mkdir deps\\.pnpm && echo pkg>deps\\.pnpm\\pkg && copy /b large.bin deps\\.pnpm\\native.bin >nul && mklink /J deps\\pkg deps\\.pnpm && echo install>>\"{counter}\"" : $"mkdir -p deps/.pnpm && echo pkg >deps/.pnpm/pkg && cp large.bin deps/.pnpm/native.bin && ln -s \"$PWD/deps/.pnpm\" deps/pkg && echo install >>'{counter}'";
            void Configure(string version, string? provider = null) => File.WriteAllText(cfg, JsonSerializer.Serialize(new { provider, dependencies = new[] { new { lockfiles = new[] { "lock" }, install = shell, share = new[] { "deps" }, versionCmd = "echo " + version } } }));
            Configure("v1");
            var request = new WorkspaceRequest(repo, repo, "P", "task", FixtureHost, Trusted: () => true);
            try { await ws.ForkAsync(request with { Trusted = () => false }, commits[0]); throw new Exception("untrusted install accepted"); } catch (UnauthorizedAccessException) { }
            Check(!File.Exists(counter), "未信任来源不执行版本/安装命令");
            var source = Path.Combine(repo, "base.txt");
            var original = File.ReadAllBytes(source);
            File.WriteAllText(source, "private edit\r\n");
            var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
            var views = await Task.WhenAll(commits.Select((sha, i) => ws.ForkAsync(request with { TaskId = "t" + i }, sha)));
            Check(views.Select(v => v.Root).Distinct().Count() == 8 && views.Select(v => v.BaseCommit).SequenceEqual(commits), "8 个并发请求按指定 commit 隔离");
            Check(views.All(v => v.Record.Provider == "starry"), "默认托管视图使用内置 starry 提供者");
            Check(File.ReadAllLines(counter).Length == 1 && Directory.GetDirectories(ws.Pool.Dependencies).Length == 1, "8 个基线仅安装一次依赖");
            using (var viewGate = new SemaphoreSlim(4, 4))
            {
                await Task.WhenAll(views.Select(async (v, i) =>
                {
                    await viewGate.WaitAsync();
                    try
                    {
                        Check(File.ReadAllBytes(Path.Combine(v.Root, "base.txt")).SequenceEqual(Encoding.ASCII.GetBytes(i + "\r\n")) && File.Exists(Path.Combine(v.Root, Path.GetRelativePath(repo, deep), "long.txt")), "CRLF 与长路径 " + i);
                        Check(new DirectoryInfo(Path.Combine(v.Root, "deps", "pkg")).ResolveLinkTarget(true)!.FullName == Path.Combine(v.Root, "deps", ".pnpm"), "内部 junction 指向本视图 " + i);
                        var package = Path.Combine(v.Root, "deps", "pkg", "pkg");
                        Check(File.ReadAllText(package).Trim() == "pkg", "兄弟视图不会改写共享依赖 " + i);
                        File.WriteAllText(package, "changed");
                        File.WriteAllText(Path.Combine(v.Root, "deps", "new"), "ignored");
                        var history = new ShadowGitHistory(v.Root, layout.Root);
                        var checkpoint = await history.CheckpointAsync(default);
                        Check(await Git(v.Root, "--git-dir=" + history.Repository, "ls-tree", checkpoint, "--", "deps") == "",
                            "影子检查点不遍历共享依赖 " + i);
                        var result = "result-" + i;
                        File.WriteAllText(Path.Combine(v.Root, result), "out");
                        var candidate = await v.PublishAsync();
                        Check(candidate.ChangedFiles.SequenceEqual([result]), "补丁只含交付文件 " + i);
                        var version = await WorkspaceCandidate.CreateAsync(repo, candidate, home, default);
                        Check(await Git(repo, "rev-parse", version.Reference) == version.Commit &&
                            await Git(repo, "rev-parse", version.Commit + "^") == commits[i] &&
                            await Git(repo, "show", version.Commit + ":" + result) == "out", "候选引用、父提交和内容匹配 " + i);
                    }
                    finally { viewGate.Release(); }
                }));
            }
            Check(index.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(repo, ".git", "index"))) &&
                await Git(repo, "rev-parse", "HEAD") == commits[^1] && File.ReadAllText(source) == "private edit\r\n",
                "生成全部候选后用户 HEAD、索引和未提交改动均未变化");
            File.WriteAllBytes(source, original);
            await Git(repo, "gc", "--prune=now"); Check((await views[0].PublishAsync()).ChangedFiles.Count == 1, "来源 gc 后仍可发布");
            if (OperatingSystem.IsWindows()) await Sandbox(views[0].Root, layout.Root);
            var destroyMs = new List<double>(); foreach (var v in views) { var t = Stopwatch.StartNew(); await v.DisposeAsync(); destroyMs.Add(t.Elapsed.TotalMilliseconds); }
            Check(!Directory.EnumerateDirectories(Path.Combine(layout.Root, "workspace-history")).Any(), "任务销毁连同影子仓库回收；最慢销毁 " + destroyMs.Max().ToString("F1") + " ms");
            if (OperatingSystem.IsWindows())
            {
                var transient = await ws.ForkAsync(request with { TaskId = "transient-reader" }, commits[0]);
                var shadow = new ShadowGitHistory(transient.Root, layout.Root); await shadow.CheckpointAsync(default);
                using (File.Open(Path.Combine(shadow.Repository, "HEAD"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var launch = new ProcessStartInfo(FindDotnet()) { UseShellExecute = false, CreateNoWindow = true };
                    foreach (var arg in new[] { typeof(WorkspaceScenarios).Assembly.Location, "--retire-child", layout.Root, transient.Root }) launch.ArgumentList.Add(arg);
                    using var child = Process.Start(launch)!;
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Check(child.ExitCode == 0 && !Directory.Exists(transient.Root) && File.Exists(Path.Combine(shadow.Repository, "fumo-retiring")), "影子仓库读者仍持有句柄时，视图可释放且宿主可退出");
                }
                WorkspacePool.Configure(layout.Root, ws.Pool.Options);
                var restarted = new WorkspaceService(layout.Root);
                await using var probe = await restarted.ForkAsync(request with { TaskId = "recovery-probe" }, commits[0]);
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (Directory.Exists(shadow.Repository)) await Task.Delay(25, wait.Token);
                Check(!Directory.Exists(shadow.Repository), "新宿主根据持久凭证回收原进程未能改名的影子仓库");
            }
            Configure("v2", "starry"); await using (var starry = await ws.ForkAsync(request, "HEAD")) { Check(starry.Record.Provider == "starry" && File.ReadAllLines(counter).Length == 2, "显式 starry 提供者、工具版本变化重新安装"); }
            await CheckProviderKeysAsync(ws, repo, commits[^1]);
        }
        finally
        {
            if (owned is not null && Directory.Exists(owned) && File.Exists(Path.Combine(owned, "store.json")) &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(owned, "store.json"))) == layout.Root)
                Clean(new DirectoryInfo(owned));
            Clean(new DirectoryInfo(home));
        }
    }

    private static async Task RunIsolatedCrashAsync(string id)
    {
        var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fumo-workspace-crash-" + id)).FullName;
        var layout = new AppDataLayout(Path.Combine(home, "data"));
        var repo = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        var ws = new WorkspaceService(layout.Root);
        var owned = ws.Pool.Root;
        try
        {
            Directory.CreateDirectory(layout.Root);
            await InitBasicRepoAsync(repo, 1);
            Directory.CreateDirectory(Path.Combine(repo, ".fumo"));
            await Crash(layout, repo, ws);
        }
        finally
        {
            if (owned is not null && Directory.Exists(owned) && File.Exists(Path.Combine(owned, "store.json")) &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(owned, "store.json"))) == layout.Root)
                Clean(new DirectoryInfo(owned));
            Clean(new DirectoryInfo(home));
        }
    }

    private static async Task RunIsolatedLegacyChatProtectionAsync(string id)
    {
        var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fumo-workspace-legacy-" + id)).FullName;
        var layout = new AppDataLayout(Path.Combine(home, "data"));
        var repo = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        var ws = new WorkspaceService(layout.Root);
        var owned = ws.Pool.Root;
        try
        {
            await InitBasicRepoAsync(repo, 1);
            await LegacyChatProtection(layout, repo, ws);
        }
        finally
        {
            if (owned is not null && Directory.Exists(owned) && File.Exists(Path.Combine(owned, "store.json")) &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(owned, "store.json"))) == layout.Root)
                Clean(new DirectoryInfo(owned));
            Clean(new DirectoryInfo(home));
        }
    }

    private static async Task RunSingleFixture(string[] args, string id, int drive)
    {
        var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fws-" + id)).FullName;
        var layout = new AppDataLayout(Path.Combine(home, "data")); var repo = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        string? owned = null;
        if (drive >= 0)
        {
            var root = Path.GetFullPath(args[drive + 1]); var support = DevDriveSupport.Probe(root); if (!support.Supported || !support.IsDevDrive) throw new IOException("--dev-drive 必须是实际 Dev Drive");
            owned = Path.Combine(root, "ff-dev-" + Guid.NewGuid().ToString("N")); WorkspacePool.Configure(layout.Root, new(Root: owned, RotationLimit: 4));
        }
        var ws = new WorkspaceService(layout.Root); owned ??= ws.Pool.Root;
        try
        {
            await WorkspaceShadowLayoutChecks.Run(home);
            async Task RequireBaseline(string label)
            {
                try
                {
                    await using var invalid = await ws.ForkAsync(new(repo, repo, Host: FixtureHost), "HEAD");
                    throw new Exception("Fork succeeded without a committed baseline");
                }
                catch (IOException) { Check(true, label); }
            }
            await RequireBaseline("非仓库不能分叉");
            Check(!Directory.Exists(Path.Combine(repo, ".git")), "失败的分叉不初始化来源仓库");
            await Git(repo, "init", "-q");
            await RequireBaseline("还没有首次提交的仓库不能分叉");
            await Git(repo, "config", "core.autocrlf", "true");
            await Git(repo, "config", "core.longpaths", "true");
            var deep = Directory.CreateDirectory(Path.Combine(repo, string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat(new string('x', 41), 6)))).FullName;
            File.WriteAllText(Path.Combine(deep, "long.txt"), "long\r\n"); File.WriteAllText(Path.Combine(repo, "lock"), "one\r\n");
            var large = new byte[2 << 20]; large[0] = 27; large[^1] = 83;
            File.WriteAllBytes(Path.Combine(repo, "large.bin"), large);
            var commits = new List<string>(); for (int i = 0; i < 8; i++) { File.WriteAllText(Path.Combine(repo, "base.txt"), i + "\r\n"); await Git(repo, "add", "-A"); await Git(repo, "commit", "-qm", "base " + i); commits.Add(await Git(repo, "rev-parse", "HEAD")); }
            Directory.CreateDirectory(Path.Combine(repo, ".fumo")); var cfg = Path.Combine(repo, ".fumo", "workspace.json");
            var counter = Path.Combine(home, "installs"); var shell = OperatingSystem.IsWindows() ? $"mkdir deps\\.pnpm && echo pkg>deps\\.pnpm\\pkg && copy /b large.bin deps\\.pnpm\\native.bin >nul && mklink /J deps\\pkg deps\\.pnpm && echo install>>\"{counter}\"" : $"mkdir -p deps/.pnpm && echo pkg >deps/.pnpm/pkg && cp large.bin deps/.pnpm/native.bin && ln -s \"$PWD/deps/.pnpm\" deps/pkg && echo install >>'{counter}'";
            void Configure(string version, string? provider = null) => File.WriteAllText(cfg, JsonSerializer.Serialize(new { provider, dependencies = new[] { new { lockfiles = new[] { "lock" }, install = shell, share = new[] { "deps" }, versionCmd = "echo " + version } } }));
            Configure("v1");
            var request = new WorkspaceRequest(repo, repo, "P", "task", FixtureHost, Trusted: () => true);
            try { await ws.ForkAsync(request with { Trusted = () => false }, commits[0]); throw new Exception("untrusted install accepted"); } catch (UnauthorizedAccessException) { }
            Check(!File.Exists(counter), "未信任来源不执行版本/安装命令");
            var source = Path.Combine(repo, "base.txt");
            var original = File.ReadAllBytes(source);
            File.WriteAllText(source, "private edit\r\n");
            var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
            var views = await Task.WhenAll(commits.Select((sha, i) => ws.ForkAsync(request with { TaskId = "t" + i }, sha)));
            Check(views.Select(v => v.Root).Distinct().Count() == 8 && views.Select(v => v.BaseCommit).SequenceEqual(commits), "8 个并发请求按指定 commit 隔离");
            Check(views.All(v => v.Record.Provider == "starry"), "默认托管视图使用内置 starry 提供者");
            Check(File.ReadAllLines(counter).Length == 1 && Directory.GetDirectories(ws.Pool.Dependencies).Length == 1, "8 个基线仅安装一次依赖");
            if (drive >= 0)
            {
                Check(views.All(v => v.Record.Provider == "starry"), "真实 ReFS provider（starry，不允许回退）");
                var tree = Path.Combine(ws.Pool.Bases, views[0].Record.Materialization.BaseKey![..10], "tree");
                Check(new[] {"base.txt", "large.bin"}.All(name => File.GetLastWriteTimeUtc(Path.Combine(tree, name)) == File.GetLastWriteTimeUtc(Path.Combine(views[0].Root, name))),
                    "小文件实写和区块克隆都保留基线修改时间");
                using (var changed = File.OpenWrite(Path.Combine(views[0].Root,"large.bin"))) changed.WriteByte(52);
                Check(File.ReadAllBytes(Path.Combine(tree,"large.bin"))[0] == 27 && File.ReadAllBytes(Path.Combine(views[1].Root,"large.bin"))[0] == 27,
                    "在视图中原地写入同一簇不修改基线或兄弟视图");
                using (var restored = File.OpenWrite(Path.Combine(views[0].Root,"large.bin"))) restored.WriteByte(27);
            }
            using (var viewGate = new SemaphoreSlim(4, 4))
            {
                await Task.WhenAll(views.Select(async (v, i) =>
                {
                    await viewGate.WaitAsync();
                    try
                    {
                        Check(File.ReadAllBytes(Path.Combine(v.Root, "base.txt")).SequenceEqual(Encoding.ASCII.GetBytes(i + "\r\n")) && File.Exists(Path.Combine(v.Root, Path.GetRelativePath(repo, deep), "long.txt")), "CRLF 与长路径 " + i);
                        Check(new DirectoryInfo(Path.Combine(v.Root, "deps", "pkg")).ResolveLinkTarget(true)!.FullName == Path.Combine(v.Root, "deps", ".pnpm"), "内部 junction 指向本视图 " + i);
                        var package = Path.Combine(v.Root, "deps", "pkg", "pkg");
                        Check(File.ReadAllText(package).Trim() == "pkg", "兄弟视图不会改写共享依赖 " + i);
                        File.WriteAllText(package, "changed");
                        File.WriteAllText(Path.Combine(v.Root, "deps", "new"), "ignored");
                        var history = new ShadowGitHistory(v.Root, layout.Root);
                        var checkpoint = await history.CheckpointAsync(default);
                        Check(await Git(v.Root, "--git-dir=" + history.Repository, "ls-tree", checkpoint, "--", "deps") == "",
                            "影子检查点不遍历共享依赖 " + i);
                        var result = "result-" + i;
                        File.WriteAllText(Path.Combine(v.Root, result), "out");
                        var candidate = await v.PublishAsync();
                        Check(candidate.ChangedFiles.SequenceEqual([result]), "补丁只含交付文件 " + i);
                        var version = await WorkspaceCandidate.CreateAsync(repo, candidate, home, default);
                        Check(await Git(repo, "rev-parse", version.Reference) == version.Commit &&
                            await Git(repo, "rev-parse", version.Commit + "^") == commits[i] &&
                            await Git(repo, "show", version.Commit + ":" + result) == "out", "候选引用、父提交和内容匹配 " + i);
                    }
                    finally { viewGate.Release(); }
                }));
            }
            Check(index.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(repo, ".git", "index"))) &&
                await Git(repo, "rev-parse", "HEAD") == commits[^1] && File.ReadAllText(source) == "private edit\r\n",
                "生成全部候选后用户 HEAD、索引和未提交改动均未变化");
            File.WriteAllBytes(source, original);
            await Git(repo, "gc", "--prune=now"); Check((await views[0].PublishAsync()).ChangedFiles.Count == 1, "来源 gc 后仍可发布");
            if (OperatingSystem.IsWindows()) await Sandbox(views[0].Root, layout.Root);
            var destroyMs = new List<double>(); foreach (var v in views) { var t = Stopwatch.StartNew(); await v.DisposeAsync(); destroyMs.Add(t.Elapsed.TotalMilliseconds); }
            Check(!Directory.EnumerateDirectories(Path.Combine(layout.Root, "workspace-history")).Any(), "任务销毁连同影子仓库回收；最慢销毁 " + destroyMs.Max().ToString("F1") + " ms");
            if (OperatingSystem.IsWindows())
            {
                var transient = await ws.ForkAsync(request with { TaskId="transient-reader" }, commits[0]);
                var shadow = new ShadowGitHistory(transient.Root, layout.Root); await shadow.CheckpointAsync(default);
                using (File.Open(Path.Combine(shadow.Repository,"HEAD"),FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    var launch = new ProcessStartInfo(FindDotnet()) { UseShellExecute=false, CreateNoWindow=true };
                    foreach (var arg in new[]{typeof(WorkspaceScenarios).Assembly.Location,"--retire-child",layout.Root,transient.Root}) launch.ArgumentList.Add(arg);
                    using var child = Process.Start(launch)!;
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Check(child.ExitCode == 0 && !Directory.Exists(transient.Root) && File.Exists(Path.Combine(shadow.Repository,"fumo-retiring")), "影子仓库读者仍持有句柄时，视图可释放且宿主可退出");
                }
                WorkspacePool.Configure(layout.Root, ws.Pool.Options);
                var restarted = new WorkspaceService(layout.Root);
                // The first pool lease after restart sweeps pending shadow retirements.
                await using var probe = await restarted.ForkAsync(request with { TaskId = "recovery-probe" }, commits[0]);
                ws = restarted;
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while(Directory.Exists(shadow.Repository)) await Task.Delay(25, wait.Token);
                Check(!Directory.Exists(shadow.Repository), "新宿主根据持久凭证回收原进程未能改名的影子仓库");
            }
            Configure("v2", "starry"); await using (var starry = await ws.ForkAsync(request, "HEAD")) { Check(starry.Record.Provider == "starry" && File.ReadAllLines(counter).Length == 2, "显式 starry 提供者、工具版本变化重新安装"); }
            await CheckProviderKeysAsync(ws, repo, commits[^1]);
            File.Delete(cfg);
            if (drive >= 0)
            {
                await Git(repo, "config", "--add", "core.autocrlf", "false"); await Git(repo, "config", "core.eol", "lf");
                try
                {
                    await using var lf = await ws.ForkAsync(request, commits[0]);
                    Check(File.ReadAllBytes(Path.Combine(lf.Root, "base.txt")).SequenceEqual("0\n"u8.ToArray()) &&
                        await Git(lf.Root, "config", "--local", "--get", "core.eol") == "lf", "同一 commit 换行配置改变时重建，重复键取最后生效值");
                }
                finally { await Git(repo, "config", "--replace-all", "core.autocrlf", "true"); await Git(repo, "config", "--unset", "core.eol"); }
                var same = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => ws.ForkAsync(request with { TaskId = "same" + i }, commits[0]))); var meta = Path.Combine(ws.Pool.Bases, same[0].Record.Materialization.BaseKey![..10], "entry.json");
                foreach (var v in same) await v.DisposeAsync(); var wait = Stopwatch.StartNew(); while (JsonDocument.Parse(File.ReadAllBytes(meta)).RootElement.GetProperty("rotations").GetInt32() == 0 && wait.Elapsed.TotalSeconds < 20) await Task.Delay(100);
                Check(JsonDocument.Parse(File.ReadAllBytes(meta)).RootElement.GetProperty("rotations").GetInt32() > 0, "同 commit 并发分叉、降低阈值触发实体换源");
            }
            ws = await Crash(layout, repo, ws);
            await LegacyChatProtection(layout, repo, ws);
            if (drive >= 0 && OperatingSystem.IsWindows())
                await VerifyRefsV3DaemonAndBatchAsync(Path.GetFullPath(args[drive + 1]));

            if (args.Contains("--refs-bench")) await WorkspaceBench.Run(ws, repo, args);
        }
        finally
        {
            if (owned is not null && Directory.Exists(owned) && File.Exists(Path.Combine(owned, "store.json")) &&
                JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(owned, "store.json"))) == layout.Root)
            {
                if (drive >= 0) CleanAndVerifyRemoved(new DirectoryInfo(owned));
                else Clean(new DirectoryInfo(owned));
            }
            Clean(new DirectoryInfo(home));
        }
    }
    // Old workspace-views stay untouched: no automatic migration, registration or cleanup on startup.
    private static async Task LegacyChatProtection(AppDataLayout layout, string repo, WorkspaceService service)
    {
        var metadata = new DesktopMetadataStore(layout); var src = metadata.GetOrCreateProject(repo); var parent = metadata.CreateSession(src); var old = Path.Combine(layout.Root, "workspace-views", Guid.NewGuid().ToString("N"));
        // Keep the legacy .git file layout without registering an extra checkout in the source repository.
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        await Git(repo, "clone", "--no-local", "--separate-git-dir", old + ".git", "--", repo, old);
        var record = metadata.GetOrCreateProject(old);
        var child = metadata.CreateForkSession(record, parent.Id, "event:1");
        File.WriteAllText(Path.Combine(old, "scratch"), "dirty"); await Git(old, "add", "scratch"); File.WriteAllText(Path.Combine(old, "scratch"), "unstaged"); var staged = await Git(old, "diff", "--cached");
        await new ShadowGitHistory(old, layout.Root).CheckpointAsync(default);
        string[] viewsBefore = Directory.Exists(service.Pool.Views)
            ? Directory.GetFileSystemEntries(service.Pool.Views).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        var manager = new PersistentSessionManager(layout);
        string[] viewsAfter = Directory.Exists(service.Pool.Views)
            ? Directory.GetFileSystemEntries(service.Pool.Views).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        Check(Directory.Exists(old) && File.Exists(Path.Combine(old, ".git")) && File.ReadAllText(Path.Combine(old, "scratch")) == "unstaged" && await Git(old, "diff", "--cached") == staged,
            "旧 Chat 视图原地保留，暂存和未暂存内容不变");
        Check(viewsBefore.SequenceEqual(viewsAfter) && service.Lookup(old) is null, "旧 Chat 启动不新建托管视图、不注册旧视图");
        Check(manager.Metadata.GetProject(record.Id).Path == old && manager.Metadata.ListSessions(record.Id).Any(s => s.Id == child.Id) &&
            manager.Metadata.ListSessions(src.Id).All(s => s.Id != child.Id),
            "旧 Chat 项目与会话保持原位，不迁移到来源项目");
        Check(!File.Exists(Path.Combine(layout.Root, "workspace-views", Path.GetFileName(old) + ".migration.json")) &&
            Directory.Exists(ShadowGitHistory.RepositoryPath(old, layout.Root)),
            "旧 Chat 不产生迁移日志且原检查点仓库保留");
    }
    internal static async Task<string> Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        // Never inherit a calling hook's working tree, index or repository.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var arg in new[] { "-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "core.longpaths=true" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEndAsync();
        var error = git.StandardError.ReadToEndAsync();
        await git.WaitForExitAsync();
        if (git.ExitCode != 0) throw new IOException(await error);
        return (await output).TrimEnd();
    }
    internal static string FindDotnet() => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..")), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    private static async Task Sandbox(string path, string data)
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { WorkingDirectory = path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, Arguments = "/d /c echo sandbox>isolated.txt" };
        using var child = await new WindowsWriteSandbox(path, data, []).StartAsync(start, default); await child.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        Check(child.ExitCode == 0 && File.Exists(Path.Combine(path, "isolated.txt")), "分叉视图中的真实受限令牌写入");
    }
    private static async Task<WorkspaceService> Crash(AppDataLayout layout, string repo, WorkspaceService ws)
    {
        var marker = Path.Combine(layout.Root, "install-started"); var cfg = Path.Combine(repo, ".fumo", "workspace.json");
        var cmd = OperatingSystem.IsWindows() ? $"echo start>\"{marker}\" && ping -n 50 127.0.0.1 >nul" : $"touch '{marker}' && sleep 60";
        File.WriteAllText(cfg, JsonSerializer.Serialize(new { dependencies = new[] { new { lockfiles = new[] { "lock" }, install = cmd, share = new[] { "deps" } } } }));
        var start = new ProcessStartInfo(FindDotnet()) { UseShellExecute = false, CreateNoWindow = true }; foreach (var a in new[] { typeof(WorkspaceScenarios).Assembly.Location, "--fork-child", layout.Root, repo }) start.ArgumentList.Add(a);
        using var child = Process.Start(start)!; try { var watch = Stopwatch.StartNew(); while (!File.Exists(marker) && watch.Elapsed.TotalSeconds < 30 && !child.HasExited) await Task.Delay(50); Check(File.Exists(marker), "在物化进行中定位子进程"); }
        finally { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); File.Delete(cfg); }
        // All earlier forks have been disposed. Only the child's view record remains.
        var interrupted = Directory.EnumerateFiles(ws.Pool.Views, "*.json")
            .Single(path => Path.GetFileNameWithoutExtension(path).All(char.IsAsciiHexDigit));
        // A new pool lease must recover abandoned staging and incomplete dependency entries.
        WorkspacePool.Configure(layout.Root, ws.Pool.Options);
        var restarted = new WorkspaceService(layout.Root);
        await using var retry = await restarted.ForkAsync(new(repo, repo, "P", "crash", FixtureHost), "HEAD");
        try
        {
            _ = restarted.Open(Path.ChangeExtension(interrupted, null));
            throw new Exception("Interrupted workspace was reopened as ready");
        }
        catch (IOException) { Check(true, "重启后不能打开中断的半成品视图"); }
        Check(!File.Exists(interrupted) && !Directory.Exists(Path.ChangeExtension(interrupted, null)) &&
            !File.Exists(WorkspaceService.OwnerFile(Path.ChangeExtension(interrupted, null)!)), "中断的创建已回收视图、记录和所有者");
        Check(restarted.Lookup(retry.Root)?.Ready == true &&
            !Directory.EnumerateDirectories(Path.Combine(restarted.Pool.Root, "s")).Any() &&
            Directory.EnumerateDirectories(restarted.Pool.Dependencies).All(d => File.Exists(Path.Combine(d, "entry.json"))),
            "杀进程后重开可重新分叉，已回收中断的暂存和不完整依赖");
        return restarted;
    }
    private static async Task VerifyRefsV3DaemonAndBatchAsync(string devDrive)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(devDrive, "ff-dev-v3-" + Guid.NewGuid().ToString("N")));
        try
        {
            var src = sandbox.CreateSubdirectory("seed").FullName;
            var storePath = Path.Combine(sandbox.FullName, "store-v3");
            for (var i = 0; i < 128; i++)
                File.WriteAllText(Path.Combine(src, $"f{i:000}.txt"), $"line-{i}\n");
            var big = new byte[(1 << 20) + 64 * 1024];
            new Random(7).NextBytes(big);
            File.WriteAllBytes(Path.Combine(src, "big.bin"), big);

            var store = Starry.Store.SnapshotStore.Open(storePath);
            store.Initialize("main", src);

            // 1. 实机冷批读 VisitFilesBatch(QD=64) 校验大小文件（含 >=1 MiB Merkle 根）
            var head = store.Head("main");
            var seen = 0;
            RefsColdBatch.VisitSnapshotFiles(storePath, head.Value, (_, span) => { if (span.Length > 0) seen++; });
            Check(seen == 129, "R: Store v3 VisitFilesBatch(QD=64) 校验全部 129 个文件（含 >=1 MiB Merkle 根）");

            // 2. 实机离线安全审计 Trees.AuditSecurity
            var audit = RefsSecurityAudit.Audit(src);
            Check(audit.Complete && audit.Clean && audit.Files == 129, "R: Trees.AuditSecurity 实机清洁目录校验通过");

            // 3. 实机 Starry.Daemon 保活长连接 + 预热复用 + 优雅关闭重启复用 + 未启动透明降级
            var daemonBin = Environment.GetEnvironmentVariable("FUFUCODE_REFS_DAEMON_BIN");
            if (!string.IsNullOrWhiteSpace(daemonBin) && File.Exists(daemonBin))
            {
                var pipe = "fufucode-devtest-" + Guid.NewGuid().ToString("N")[..12];
                async Task<Process> StartDaemonAsync()
                {
                    var psi = new ProcessStartInfo(FindDotnet())
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    psi.ArgumentList.Add(daemonBin);
                    psi.ArgumentList.Add("--store");
                    psi.ArgumentList.Add(storePath);
                    psi.ArgumentList.Add("--pipe");
                    psi.ArgumentList.Add(pipe);
                    psi.ArgumentList.Add("--branch");
                    psi.ArgumentList.Add("main");
                    psi.ArgumentList.Add("--capacity");
                    psi.ArgumentList.Add("1");
                    var p = Process.Start(psi) ?? throw new IOException("无法启动 Starry.Daemon");
                    var ready = await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    if (ready != "READY")
                    {
                        var err = await p.StandardError.ReadToEndAsync();
                        throw new IOException($"Starry.Daemon 未就绪（stdout={ready}, stderr={err}）");
                    }
                    return p;
                }

                // Daemon 租约归还后不应留下私有目录或修改原始分代。
                using (var d1 = await StartDaemonAsync())
                {
                    try
                    {
                        using var adapter = RefsDaemonAdapter.Open(storePath, "main", pipe, connectTimeoutMs: 3000);
                        var st0 = adapter.Status();
                        Check(!st0.LocalFallback, "R: Starry.Daemon 保活命名管道已直连（LocalFallback=false）");
                        var fr1Watch = Stopwatch.StartNew();
                        var read1 = adapter.ReadFile("f000.txt");
                        var fr1Ms = fr1Watch.Elapsed.TotalMilliseconds;
                        var statWatch = Stopwatch.StartNew();
                        var stEntry = adapter.Stat("big.bin");
                        var statMs = statWatch.Elapsed.TotalMilliseconds;
                        var listWatch = Stopwatch.StartNew();
                        var listed = adapter.List();
                        var listMs = listWatch.Elapsed.TotalMilliseconds;
                        Check(Encoding.UTF8.GetString(read1) == "line-0\n" && stEntry?.Length == big.Length && listed.Count == 129,
                            $"R: Starry.Daemon 保活 ReadFile({fr1Ms:F2}ms)/Stat({statMs:F2}ms)/List({listMs:F2}ms) 全校验通过");

                        var l1 = adapter.Fork();
                        File.WriteAllText(Path.Combine(l1.Root, "f000.txt"), "edited-1\n");
                        var cp1 = adapter.Checkpoint(l1.Id);
                        Check(Guid.TryParseExact(cp1.Id, "N", out _), "R: Starry.Daemon 首次 Fork + Checkpoint 成功");
                        Check(adapter.Return(l1.Id), "R: Starry.Daemon Return 成功清理");

                        var l2 = adapter.Fork();
                        Check(!Directory.Exists(l1.Root) && File.ReadAllText(Path.Combine(l2.Root, "f000.txt")) == "line-0\n", "Daemon 归还清理并隔离更改");
                        Check(adapter.Return(l2.Id), "R: Starry.Daemon 二次 Return 清理成功");

                        adapter.ShutdownDaemon();
                        await d1.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        Check(d1.ExitCode == 0, "R: Starry.Daemon 优雅关闭");
                    }
                    finally { if (!d1.HasExited) { d1.Kill(true); await d1.WaitForExitAsync(); } }
                }

                // 重启后重新读取持久状态。
                using (var d2 = await StartDaemonAsync())
                {
                    try
                    {
                        using var adapter = RefsDaemonAdapter.Open(storePath, "main", pipe, connectTimeoutMs: 3000);
                        var st = adapter.Status();
                        Check(!st.LocalFallback && st.ActiveLeases == 0, "重启后连接到空闲 Daemon");
                        var l3 = adapter.Fork();
                        Check(Directory.Exists(l3.Root) && adapter.Status().ActiveLeases == 1, "重启后首次 Fork 获取独立目录");
                        var destroyReceipt = adapter.Destroy(l3.Id);
                        Check(destroyReceipt.Queued, "R: Starry.Daemon Destroy 异步回收队列受理成功");
                        adapter.ShutdownDaemon();
                        await d2.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    }
                    finally { if (!d2.HasExited) { d2.Kill(true); await d2.WaitForExitAsync(); } }
                }

                // 停止后回退验证：Daemon 不可达时通过 fallbackStore 透明回退纯库
                using (var fallback = RefsDaemonAdapter.Open(storePath, "main", pipe, connectTimeoutMs: 100))
                {
                    Check(fallback.Status().LocalFallback && Encoding.UTF8.GetString(fallback.ReadFile("f000.txt")) == "line-0\n",
                        "R: Starry.Daemon 停止后 RefsDaemonAdapter 通过 fallbackStore 透明降级纯库");
                }
            }
        }
        finally
        {
            CleanAndVerifyRemoved(sandbox);
        }
    }

    private static async Task CheckProviderKeysAsync(WorkspaceService ws, string repo, string commit)
    {
        Check(WorkspaceService.IsBuiltinProviderName("starry"), "starry 是内置工作区提供者名");
        Check(!WorkspaceService.IsBuiltinProviderName("git") && !WorkspaceService.IsBuiltinProviderName("refs"), "git/refs 已从内置提供者名移除");
        Check(WorkspaceService.IsReservedProviderName("starry") && WorkspaceService.IsReservedProviderName("git") &&
              WorkspaceService.IsReservedProviderName("refs") && WorkspaceService.IsReservedProviderName("snapshot"),
            "starry/git/refs/snapshot 保留为保留提供者名");
        Check(!WorkspaceService.IsBuiltinProviderName("chrix") && !WorkspaceService.IsReservedProviderName("chrix"), "外部 chrix 不是内置或保留提供者名");
        foreach (var removed in new[] { "git", "refs" })
        {
            var rejected = false;
            try { WorkspaceService.ThrowIfRemovedProvider(removed); }
            catch (SessionExecutionException error)
            {
                rejected = error.Reason == "providerUnavailable" && error.Message.Contains("已移除", StringComparison.Ordinal) &&
                    error.Message.Contains("starry", StringComparison.Ordinal) &&
                    error.Message.Contains("旧视图不会自动迁移或清理", StringComparison.Ordinal);
            }
            Check(rejected, $"已移除的 {removed} 提供者名明确拒绝并指向 starry");
            rejected = false;
            try { await using var view = await ws.ForkAsync(new(repo, repo, Host: FixtureHost, Trusted: () => true) { Materializer = removed }, commit); }
            catch (SessionExecutionException error)
            {
                rejected = error.Reason == "providerUnavailable" && error.Message.Contains("已移除", StringComparison.Ordinal);
            }
            Check(rejected, $"已移除的 {removed} 提供者不可再选择");
        }
        foreach (var legacy in new[] { "git", "refs" })
        {
            var id = legacy == "git" ? "a1b2c3d4e5" : "a1b2c3d4e6";
            var view = Path.Combine(ws.Pool.Views, id);
            var meta = view + ".json";
            Directory.CreateDirectory(ws.Pool.Views);
            Directory.CreateDirectory(view);
            var keep = Path.Combine(view, "keep.txt");
            File.WriteAllText(keep, "keep");
            var identity = new WorkspaceIdentity(repo, "provider-key-project", commit, null, view);
            var record = new WorkspaceRecord(identity, "chat", legacy, repo, Path.Combine(repo, ".git"),
                new(Path.Combine(view, ".git")), [], Ready: true);
            var json = JsonSerializer.Serialize(record, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllText(meta, json);
            var rejected = false;
            try { _ = ws.Open(view); }
            catch (SessionExecutionException error)
            {
                rejected = error.Reason == "providerUnavailable" && error.Message.Contains("已移除", StringComparison.Ordinal) &&
                    error.Message.Contains("starry", StringComparison.Ordinal);
            }
            Check(rejected && Directory.Exists(view) && File.Exists(meta) && File.ReadAllText(keep) == "keep" && File.ReadAllText(meta) == json,
                $"旧 {legacy} 视图报错且不删除原文件");
            rejected = false;
            try { await new WorkspaceView(ws, record).DisposeAsync(); }
            catch (SessionExecutionException error)
            {
                rejected = error.Reason == "providerUnavailable" && error.Message.Contains("已移除", StringComparison.Ordinal) &&
                    error.Message.Contains("starry", StringComparison.Ordinal);
            }
            Check(rejected && Directory.Exists(view) && File.Exists(meta) && File.ReadAllText(keep) == "keep" && File.ReadAllText(meta) == json,
                $"旧 {legacy} 视图不可退休且保留原文件");
            Directory.Delete(view, recursive: true);
            File.Delete(meta);
        }
        var legacyConfig = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(repo)!, "legacy-provider-config-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        Directory.CreateDirectory(Path.Combine(legacyConfig, ".fumo"));
        var legacyConfigFile = Path.Combine(legacyConfig, ".fumo", "workspace.json");
        foreach (var removed in new[] { "git", "refs" })
        {
            var json = "{\"provider\":\"" + removed + "\"}";
            File.WriteAllText(legacyConfigFile, json);
            var rejected = false;
            try { _ = WorkspaceConfiguration.Load(legacyConfig); }
            catch (SessionExecutionException error)
            {
                rejected = error.Reason == "providerUnavailable" && error.Message.Contains("已移除", StringComparison.Ordinal) &&
                    error.Message.Contains("starry", StringComparison.Ordinal);
            }
            Check(rejected && File.ReadAllText(legacyConfigFile) == json, $"旧 provider 配置 {removed} 明确报错且保留原文件");
        }
    }

    internal static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
    internal static void CleanAndVerifyRemoved(DirectoryInfo directory)
    {
        for (var attempt = 0; attempt < 40 && Directory.Exists(directory.FullName); attempt++)
        {
            Clean(directory);
            if (!Directory.Exists(directory.FullName)) return;
            Thread.Sleep(100);
        }
        if (Directory.Exists(directory.FullName))
            throw new IOException("测试目录未能彻底清除：" + directory.FullName);
    }

    internal static void Clean(DirectoryInfo directory)
    {
        // Pool trash may still be disappearing on a worker thread. Never follow a fixture link.
        try
        {
            if (directory.LinkTarget is null)
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if (entry is DirectoryInfo child) { Clean(child); continue; }
                    for (var attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            if (entry.LinkTarget is null && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                                entry.Attributes &= ~FileAttributes.ReadOnly;
                            entry.Delete();
                            break;
                        }
                        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { break; }
                        catch (Exception e) when ((e is UnauthorizedAccessException or IOException) && attempt < 4)
                        {
                            Thread.Sleep(50);
                        }
                    }
                }
            }
            directory.Delete();
        }
        catch (Exception e) when (e is DirectoryNotFoundException or UnauthorizedAccessException or IOException && !Directory.Exists(directory.FullName)) { }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException &&
            directory.FullName.Contains("workspace-history-trash", StringComparison.OrdinalIgnoreCase)) { }
    }
}
