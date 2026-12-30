using Fumo.Kernel;
namespace Fumo;

internal static class WorkspaceCache
{
    internal static string Tree(WorkspacePool p, WorkspaceBase e) => Path.Combine(p.Bases, e.Key[..10], "tree");
    internal static IEnumerable<WorkspaceBase> Bases(WorkspacePool p) => Directory.EnumerateDirectories(p.Bases).Select(v => Path.Combine(v, "entry.json")).Where(File.Exists).Select(WorkspaceFiles.Read<WorkspaceBase>);
    internal static long Size(string root) => new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }).Sum(f => f.Length);
    internal static void CountClone(WorkspacePool p, WorkspaceBase e, bool overflow)
    {
        var meta = Path.Combine(p.Bases, e.Key[..10], "entry.json"); e = e with { Clones = overflow ? p.Options.RotationLimit : e.Clones + 1 }; WorkspaceFiles.Save(meta, e);
        if (e.Clones < p.Options.RotationLimit) return;
        Background(async () =>
        {
            using var lease = await p.Enter(default); if (!File.Exists(meta)) return; var current = WorkspaceFiles.Read<WorkspaceBase>(meta);
            if (current.Clones < p.Options.RotationLimit) return;
            var old = Tree(p, current); var s = p.Stage(); var fresh = Path.Combine(s, "fresh"); var replaced = Path.Combine(s, "old");
            try
            {
                WorkspaceFiles.Clone(old, fresh, p, default, new(old, old), physical: true); WorkspaceFiles.Save(Path.Combine(s, "rotate.json"), e.Key[..10]); Directory.Move(old, replaced);
                try { Directory.Move(fresh, old); } catch { Directory.Move(replaced, old); throw; }
                WorkspaceFiles.Save(meta, current with { Clones = 0, Rotations = current.Rotations + 1 });
            }
            finally { if (Directory.Exists(old)) p.Retire(s, p.Staging); }
        });
    }
    internal static void Refill(WorkspacePool p, string key, int k) => Background(async () =>
    {
        using var lease = await p.Enter(default);
        var meta = Path.Combine(p.Bases, key[..10], "entry.json"); if (!File.Exists(meta)) return;
        for (int i = Directory.GetDirectories(p.Warm, key[..10] + "-*").Length; i < k; i++)
        {
            var e = WorkspaceFiles.Read<WorkspaceBase>(meta); var tree = Tree(p, e); var target = Path.Combine(p.Warm, key[..10] + "-" + WorkspaceFiles.Id()); var scratch = p.Stage();
            try
            {
                var payload = Path.Combine(scratch, "tree");
                bool max = WorkspaceFiles.Clone(tree, payload, p, default, new(tree, target));
                Directory.Move(payload, target); CountClone(p, e, max);
            }
            finally { p.Retire(scratch, p.Staging); }
        }
    });
    private static void Background(Func<Task> f) => _ = Task.Run(async () => { try { await f(); } catch (Exception e) { System.Diagnostics.Trace.TraceWarning("工作区维护：" + e.Message); } });
    private static string Pin(WorkspacePool p, string commit) => "refs/fumo/pins/" + commit + "/" + WorkspaceFiles.Hash(WorkspaceFiles.Key(p.Root));
    // Views are writable by the agent/user: Git loads config (includes, hooks, commands)
    // from the Git directory or its commondir, so neither may resolve into pool.Views.
    private static bool InViews(WorkspacePool p, string path) =>
        WorkspaceFiles.Within(path, p.Views) ||
        WorkspaceFiles.Within(PlatformFs.ResolveRealPath(path), PlatformFs.ResolveRealPath(p.Views));
    private static bool TryCommonDirectory(WorkspacePool p, string git, out string common)
    {
        common = "";
        try
        {
            if (string.IsNullOrWhiteSpace(git)) return false;
            var full = WorkspaceFiles.Full(git);
            if (InViews(p, full)) return false;
            var marker = Path.Combine(full, "commondir");
            if (!File.Exists(marker)) { common = full; return true; }
            WorkspaceFiles.NoLinks(marker);
            var resolved = WorkspaceFiles.Full(Path.Combine(full, File.ReadAllText(marker).TrimEnd('\r', '\n')));
            if (InViews(p, resolved)) return false;
            common = resolved;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
    internal static string CommonDirectory(WorkspacePool p, string git) => TryCommonDirectory(p, git, out var common)
        ? common : throw new IOException("拒绝使用视图目录内或不可信的 Git 元数据：" + git);

    internal static async Task PinAsync(WorkspacePool p, string git, string repository, string commit, CancellationToken ct)
    {
        WorkspaceGit.Oid(commit);
        var common = CommonDirectory(p, git);
        using var lease = await WorkspaceFiles.LockAsync(Path.Combine(common, "fumo-base-refs.lock"), ct);
        var updates = $"update {Pin(p, commit)} {commit}\nupdate refs/fumo/bases/{commit} {commit}\n";
        await WorkspaceGit.Run(git, repository, ["update-ref", "--stdin"], ct,
            input: System.Text.Encoding.ASCII.GetBytes(updates));
    }
    internal static async Task UnpinIfUnused(WorkspacePool p, string git, string repository, string commit)
    {
        if (!Directory.Exists(git)) return;
        WorkspaceGit.Oid(commit);
        // An old pin.json or cache entry may name view-writable Git metadata: never lock or run Git there.
        if (!TryCommonDirectory(p, git, out var common)) return;
        bool SameRoot(string other) => TryCommonDirectory(p, other, out var otherCommon) && WorkspaceFiles.Comparer.Equals(common, otherCommon);
        // The caller holds this pool's lease. Check both pin owners before taking the cross-pool lock.
        if (Bases(p).Any(e => e.Commit == commit && SameRoot(e.Git))) return;
        foreach (var path in Directory.EnumerateFiles(p.Views, "*.json"))
        {
            if (!WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(path))) continue;
            var record = WorkspaceFiles.Read<WorkspaceRecord>(path);
            if (WorkspaceService.IsBuiltinProviderName(record.Provider) && record.Identity.BaseCommit == commit &&
                !record.Retired && SameRoot(record.SourceGit)) return;
        }
        if (!Directory.Exists(repository)) repository = git;
        using var lease = await WorkspaceFiles.LockAsync(Path.Combine(common, "fumo-base-refs.lock"), default);
        var pin = Pin(p, commit);
        var prefix = "refs/fumo/pins/" + commit + "/";
        var alias = "refs/fumo/bases/" + commit;
        var refs = (await WorkspaceGit.Text(git, repository,
            ["for-each-ref", "--format=%(refname)", prefix, alias], default)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var updates = refs.Contains(pin) ? $"delete {pin} {commit}\n" : "";
        if (refs.Contains(alias) && !refs.Any(name => name.StartsWith(prefix, StringComparison.Ordinal) && name != pin))
            updates += $"delete {alias} {commit}\n";
        if (updates.Length != 0) await WorkspaceGit.Run(git, repository, ["update-ref", "--stdin"], default,
            input: System.Text.Encoding.ASCII.GetBytes(updates));
    }
    internal static async Task EvictBaselineAsync(WorkspacePool p, WorkspaceBase e)
    {
        // Persist the pending unpin before removing the cached baseline. If the process dies
        // while UnpinIfUnused waits for the cross-pool lock (or during Git), the next pool
        // lease replays pin.json and releases an otherwise orphaned source pin. If death
        // happens before the baseline is retired, the normal Bases check makes recovery a
        // no-op so the cache entry keeps its valid pin.
        var release = p.Stage();
        WorkspaceFiles.Save(Path.Combine(release, "pin.json"), new PendingPin(e.Git, e.Repository, e.Commit));
        p.Retire(Path.Combine(p.Bases, e.Key[..10]), p.Bases);
        await UnpinIfUnused(p, e.Git, e.Repository, e.Commit);
        p.Retire(release, p.Staging);
    }
    internal static async Task Trim(WorkspacePool p, CancellationToken ct)
    {
        var records = Directory.GetFiles(p.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f))).Select(WorkspaceFiles.Read<WorkspaceRecord>).ToArray();
        var active = records.Select(r => r.Materialization.BaseKey).ToHashSet(); var bases = Bases(p).OrderBy(e => e.UsedUtc).ToList();
        var usedDependencies = records.SelectMany(r=>r.Dependencies).Select(d=>d.Hash[..10]).ToHashSet();
        var deps = Directory.GetDirectories(p.Dependencies).Where(d => File.Exists(Path.Combine(d, "entry.json"))).Select(d => new { Path = d, Stamp = File.GetLastWriteTimeUtc(Path.Combine(d, "entry.json")), Bytes = File.Exists(Path.Combine(d, "size")) ? long.Parse(File.ReadAllText(Path.Combine(d, "size"))) : SaveSize(d) }).OrderBy(d => d.Stamp).ToList();
        var db = deps.Sum(d => d.Bytes); var bb = bases.Sum(e => e.Bytes); long budget = p.BudgetBytes;
        var retainedBases = bases.ToHashSet();
        foreach (var e in bases.Where(e => !active.Contains(e.Key)))
        {
            if (bb + db <= budget || bb < budget / 2) break; ct.ThrowIfCancellationRequested();
            foreach (var warm in Directory.EnumerateDirectories(p.Warm, e.Key[..10] + "-*")) Directory.Move(warm, Path.Combine(p.Staging, WorkspaceFiles.Id()));
            await EvictBaselineAsync(p, e);
            bb -= e.Bytes; retainedBases.Remove(e);
        }
        // Cached and prewarmed baselines may contain junctions even while no view is leased.
        foreach (var hash in retainedBases.SelectMany(b => b.Dependencies))
            if (File.Exists(Path.Combine(p.Dependencies, hash[..10], "seal.json"))) usedDependencies.Add(hash[..10]);
        foreach (var d in deps.Where(d=>!usedDependencies.Contains(Path.GetFileName(d.Path)))) { if (bb + db <= budget) break; p.Retire(d.Path, p.Dependencies); db -= d.Bytes; }
        static long SaveSize(string d) { long size = Size(d); File.WriteAllText(Path.Combine(d, "size"), size.ToString()); return size; }
    }
}
