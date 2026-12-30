using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fumo;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class StarryLifecycleTests
{
    internal static async Task RunAsync(string root, WorkspaceService ws)
    {
        root = Path.GetFullPath(root);
        var relative = Path.GetRelativePath(Path.GetTempPath(), root);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) || Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("Expected a fresh, empty temporary lifecycle fixture");

        var repo = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var git = Path.Combine(repo, ".git");
        var objects = Path.Combine(git, "objects");
        var source = Path.Combine(repo, "tracked.txt");
        var loose = Path.Combine(repo, "loose.txt");
        // WorkspaceScenarios.Git clears inherited GIT_* and disables system/global configuration.
        // Pin every invocation to its own .git, including init, so discovery can never climb out.
        await Local(repo, "init", "-q", "--template=", "--initial-branch=main");
        await Local(repo, "config", "core.autocrlf", "false");
        File.WriteAllText(source, "committed\n");
        await Local(repo, "add", "tracked.txt");
        await Local(repo, "commit", "-qm", "user-head");
        var head = await Local(repo, "rev-parse", "HEAD");
        // A parentless commit with no branch, tag or reflog entry. User HEAD cannot rescue a lost pin.
        var baseline = await Local(repo, "commit-tree", "HEAD^{tree}", "-m", "view-base");
        File.WriteAllText(source, "staged\n");
        await Local(repo, "add", "tracked.txt");
        File.WriteAllText(source, "unstaged\n");
        File.WriteAllText(loose, "private\n");
        var index = File.ReadAllBytes(Path.Combine(git, "index"));
        var originalHead = File.ReadAllBytes(Path.Combine(git, "HEAD"));
        var originalRefs = await UserRefs();
        var started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var live = new List<WorkspaceView>();
        var chain = new List<(WorkspaceView View, string Commit)>();
        var kept = new List<(string Id, string Commit, string Contents)>();
        var marker = Path.Combine(root, "unexpected-callback");
        var token = Guid.NewGuid().ToString("N");
        DirectoryInfo? evictionRoot = null;

        Task<string> UserRefs() => Local(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/", "refs/tags/");
        async Task SourceUnchanged(string phase)
        {
            var actual = await Local(repo, "rev-parse", "HEAD");
            var refs = await UserRefs();
            Check(actual == head && refs == originalRefs && originalHead.SequenceEqual(File.ReadAllBytes(Path.Combine(git, "HEAD"))) &&
                index.SequenceEqual(File.ReadAllBytes(Path.Combine(git, "index"))) && File.ReadAllText(source) == "unstaged\n" &&
                File.ReadAllText(loose) == "private\n" && !Path.Exists(Path.Combine(git, "worktrees")) &&
                !Path.Exists(Path.Combine(objects, "info", "alternates")) && !File.Exists(marker),
                $"Starry {phase}: source HEAD, user refs, index, dirty files and worktree registrations unchanged");
        }

        async Task CollectFixture()
        {
            // This is the only gc call. Never accept a path from the provider or from a view.
            if (File.GetAttributes(repo).HasFlag(FileAttributes.ReparsePoint) || File.GetAttributes(git).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(objects).HasFlag(FileAttributes.ReparsePoint) || Path.Exists(Path.Combine(git, "commondir")) ||
                Path.Exists(Path.Combine(objects, "info", "alternates")) || !originalHead.SequenceEqual(File.ReadAllBytes(Path.Combine(git, "HEAD"))))
                throw new IOException("Unexpected fixture repository layout before gc");
            await Local(repo, "-c", "gc.reflogExpire=now", "-c", "gc.reflogExpireUnreachable=now", "gc", "--prune=now");
        }

        async Task<WorkspaceView> Fork(string parent, string from, string expected, string task, WorkspaceService? service = null)
        {
            service ??= ws;
            var view = await service.ForkAsync(new(parent, repo, token, task, "workspace-test", Trusted: () => true), from);
            live.Add(view);
            var alt = Path.Combine(view.Root, ".git", "objects", "info", "alternates");
            var paths = File.ReadAllLines(alt);
            Check(view.Record.Provider == "starry" && view.BaseCommit == expected && Directory.Exists(Path.Combine(view.Root, ".git")) &&
                paths.Length == 1 && Path.IsPathFullyQualified(paths[0]) && Path.GetRelativePath(objects, paths[0]) == "." &&
                !File.Exists(Path.Combine(view.Root, "loose.txt")) && !Path.Exists(Path.Combine(git, "worktrees")) && !File.Exists(marker),
                $"Starry {task}: one alternate directly to the source object store");
            CheckPin(await ManagedRefs(), service.Pool, expected, true, task);
            return view;
        }

        async Task Retire(WorkspaceView view, WorkspaceService? service = null)
        {
            var pool = (service ?? ws).Pool;
            await view.DisposeAsync();
            live.Remove(view);
            var shared = live.Any(v => v.BaseCommit == view.BaseCommit && Path.GetDirectoryName(v.Root) == pool.Views);
            var cached = pool.Support.Supported && view.Record.Materialization.BaseKey is { } key &&
                File.Exists(Path.Combine(pool.Bases, key[..10], "entry.json"));
            CheckPin(await ManagedRefs(), pool, view.BaseCommit, shared || cached,
                shared ? "live sibling" : cached ? "cached baseline" : "last release without cache");
            Check(!Path.Exists(view.Root) && !File.Exists(view.Root + ".json") && !File.Exists(WorkspaceService.OwnerFile(view.Root)) &&
                !File.Exists(marker), $"Starry {Path.GetFileName(view.Root)}: retired without executing view configuration");
        }

        async Task<Dictionary<string, string>> ManagedRefs()
        {
            var lines = await Local(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/fumo/");
            return lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split(' ')).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        }

        async Task CheckEviction()
        {
            // Never trim other scenarios' caches or change the caller's budget. Use the same volume,
            // a separate fresh pool and a separate source commit. Write its explicit root before For().
            var sandbox = Path.Combine(ws.Pool.Root, "lifecycle-" + token);
            if (Path.Exists(sandbox)) throw new IOException("Unexpected pin fixture collision");
            evictionRoot = Directory.CreateDirectory(sandbox);
            var data = Directory.CreateDirectory(Path.Combine(root, "pin-data")).FullName;
            var options = new WorkspaceOptions(Root: Path.Combine(sandbox, "cache"), BudgetBytes: 16L << 20);
            File.WriteAllText(Path.Combine(data, "workspace-root.json"), JsonSerializer.Serialize(options, JsonSerializerOptions.Web));
            var isolated = new WorkspaceService(data);
            var pool = isolated.Pool;
            if (pool.Root != options.Root || !pool.Support.Supported || pool.BudgetBytes != options.BudgetBytes)
                throw new IOException("Unexpected eviction pool");
            var orphan = await Local(repo, "commit-tree", "HEAD^{tree}", "-m", "evict-me");
            var cached = await Fork(repo, orphan, orphan, "eviction-base", isolated);
            var key = cached.Record.Materialization.BaseKey ?? throw new IOException("Expected a cached baseline");
            var entry = Path.Combine(pool.Bases, key[..10], "entry.json");
            await Retire(cached, isolated);
            Check(File.Exists(entry), "Starry unused baseline remains cached after the last view");
            CheckPin(await ManagedRefs(), pool, orphan, true, "cache outlives last view");
            // Changing the isolated pool root invokes ReleaseUnusedCacheAsync without perturbing ws.
            WorkspacePool.Configure(data, options with { Root = Path.Combine(sandbox, "empty") });
            Check(!File.Exists(entry), "Starry isolated pool switch evicted the idle baseline");
            CheckPin(await ManagedRefs(), pool, orphan, false, "after baseline eviction");
        }

        try
        {
            var first = await Fork(repo, baseline, baseline, "level-1");
            await CollectFixture(); // No retired view can yet have retained a copy of the orphan.
            Check(await Local(first.Root, "show", "HEAD:tracked.txt") == "committed", "Starry live view protects an otherwise unreachable commit");
            var sibling = await Fork(repo, baseline, baseline, "sibling");
            await Retire(sibling);
            CheckPin(await ManagedRefs(), ws.Pool, baseline, true, "surviving first view");
            await SourceUnchanged("fork");
            await CollectFixture();
            Check(await Local(first.Root, "status", "--porcelain") == "" && await Local(first.Root, "log", "-1", "--format=%H") == baseline &&
                File.ReadAllText(Path.Combine(first.Root, "tracked.txt")) == "committed\n", "Starry view readable after source prune");

            string parent = baseline;
            for (int level = 1; level <= 10; level++)
            {
                var view = level == 1 ? first : await Fork(chain[^1].View.Root, "HEAD", parent, "level-" + level);
                var path = Path.Combine(view.Root, "tracked.txt");
                var previous = level == 1 ? "committed" : "level-" + (level - 1);
                Check(File.ReadAllText(path) == previous + "\n" && await Local(view.Root, "rev-parse", "HEAD") == parent,
                    $"Starry level {level}: child starts at the selected parent commit");
                var id = Path.GetFileName(view.Root);
                if (level is 1 or 5)
                {
                    // Preserve divergent branch tips even when a child already holds this view's HEAD.
                    var branch = "side-branch-" + level;
                    await Local(view.Root, "checkout", "-qb", "agent-only");
                    File.WriteAllText(path, branch + "\n");
                    await Local(view.Root, "commit", "-qam", branch);
                    kept.Add((id, await Local(view.Root, "rev-parse", "HEAD"), branch));
                    await Local(view.Root, "checkout", "-q", "--detach", parent);
                }
                var text = "level-" + level;
                File.WriteAllText(path, text + "\n");
                var diff = await Local(view.Root, "diff", "--no-ext-diff", "--", "tracked.txt");
                Check(diff.Contains("+" + text, StringComparison.Ordinal), $"Starry level {level}: working diff is local");
                await Local(view.Root, "commit", "-qam", text);
                var commit = await Local(view.Root, "rev-parse", "HEAD");
                Check(commit != parent && await Local(view.Root, "rev-parse", "HEAD^") == parent &&
                    (level == 1 || await Local(chain[^1].View.Root, "rev-parse", "HEAD") == parent &&
                        File.ReadAllText(Path.Combine(chain[^1].View.Root, "tracked.txt")) == previous + "\n"),
                    $"Starry level {level}: private commit leaves parent worktree and HEAD unchanged");
                chain.Add((view, commit));
                kept.Add((id, commit, text));
                if (level == 1) await ArmMarkers(view.Root, marker);
                parent = commit;
            }
            Check(chain.Select(x => x.Commit).Distinct().Count() == 10 && !File.Exists(marker),
                "Starry ten independent commits, no callbacks during descendant import");
            await SourceUnchanged("ten levels");
            // Delete the middle before its direct child. Keep the leaf alive while removing every ancestor.
            await Retire(chain[4].View);
            var during = await ManagedRefs();
            CheckPin(during, ws.Pool, chain[4].Commit, true, "child survives middle retirement");
            var middleId = Path.GetFileName(chain[4].View.Root);
            Check(kept.Where(k => k.Id == middleId).All(k => during.Any(p => p.Value == k.Commit &&
                    p.Key.StartsWith("refs/fumo/kept/", StringComparison.Ordinal) && p.Key.EndsWith($"/{middleId}/{k.Commit}", StringComparison.Ordinal))),
                "Starry middle HEAD and divergent branch retained while descendants are still alive");
            await CollectFixture();
            var child = chain[5].View.Root;
            Check(await Local(child, "status", "--porcelain") == "" && await Local(child, "log", "-1", "--format=%H", "HEAD^") == chain[4].Commit &&
                await Local(child, "show", "HEAD^:tracked.txt") == "level-5", "Starry child survives missing middle and source GC");
            foreach (var (view, _) in chain.Take(9).Where((_, i) => i != 4)) await Retire(view);
            await CollectFixture();
            var leaf = chain[^1].View;
            var history = (await Local(leaf.Root, "log", "--format=%H")).Split('\n', StringSplitOptions.TrimEntries);
            Check(history.SequenceEqual(chain.Select(x => x.Commit).Reverse().Append(baseline)) &&
                await Local(leaf.Root, "diff", "--name-only", baseline, "HEAD") == "tracked.txt",
                "Starry full single-hop history remains readable after all ancestors retire");
            await Retire(leaf);
            if (ws.Pool.Support.Supported) await CheckEviction();
            await CollectFixture();
            var final = await ManagedRefs();
            var ended = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!ws.Pool.Support.Supported)
                Check(!final.Keys.Any(name => name.StartsWith("refs/fumo/pins/", StringComparison.Ordinal) ||
                    name.StartsWith("refs/fumo/bases/", StringComparison.Ordinal)), "Starry no uncached pins remain after the last view");
            foreach (var (viewId, oid, contents) in kept)
            {
                var matching = final.Where(p => p.Key.StartsWith("refs/fumo/kept/", StringComparison.Ordinal) && p.Value == oid)
                    .Select(p => p.Key.Split('/')).Where(parts => parts.Length == 6 && parts[4] == viewId && parts[5] == oid).ToArray();
                Check(matching.Length == 1 && long.TryParse(matching[0][3], out var seconds) && seconds >= started && seconds <= ended &&
                    await Local(repo, "show", oid + ":tracked.txt") == contents, $"Starry kept {contents} under its own view ID and timestamp");
            }
            await SourceUnchanged("retirement and pruning");
        }
        finally
        {
            // The caller owns the fixture and pool. Release only views created above.
            List<Exception> failures = [];
            foreach (var view in live.AsEnumerable().Reverse())
            {
                try { await view.DisposeAsync(); }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count != 0) throw new AggregateException("Starry lifecycle cleanup failed", failures);
            if (evictionRoot != null) CleanAndVerifyRemoved(evictionRoot);
        }
    }

    private static void CheckPin(Dictionary<string, string> refs, WorkspacePool pool, string commit, bool present, string phase)
    {
        // This fixture never shares a commit with another pool. Two views in the same pool
        // must therefore produce exactly one pool pin and a single aggregate bases ref.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pool.Root));
        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var prefix = "refs/fumo/pins/" + commit + "/";
        var pins = refs.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        var hasBase = refs.TryGetValue("refs/fumo/bases/" + commit, out var basis);
        Check(present ? pins.Length == 1 && pins[0].Key == prefix + hash && pins[0].Value == commit && hasBase && basis == commit
                      : pins.Length == 0 && !hasBase,
            $"Starry {phase}: shared pool pin and base ref {(present ? "present" : "released")} for {commit[..10]}");
    }

    private static Task<string> Local(string tree, params string[] args) => Git(tree,
        ["--git-dir=.git", "--work-tree=.", "-c", "gc.auto=0", "-c", "gc.autoDetach=false", "-c", "core.fsmonitor=false",
         "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), .. args]);

    private static async Task ArmMarkers(string view, string marker)
    {
        // Only touch a marker in this fixture. No shell command comes from the environment or repository.
        var dir = Directory.CreateDirectory(Path.Combine(view, ".git", "marker-hooks")).FullName;
        var target = marker.Replace(Path.DirectorySeparatorChar, '/').Replace("'", "'\\''", StringComparison.Ordinal);
        foreach (var name in new[] { "watch", "reference-transaction", "post-checkout", "post-index-change", "pre-commit" })
        {
            var file = Path.Combine(dir, name);
            File.WriteAllText(file, $"#!/bin/sh\n: > '{target}'\nexit 0\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        await Local(view, "config", "--local", "core.hooksPath", dir.Replace(Path.DirectorySeparatorChar, '/'));
        await Local(view, "config", "--local", "core.fsmonitor", ".git/marker-hooks/watch");
    }
}
