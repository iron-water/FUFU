using System.Collections.Concurrent;
using System.Text.Json;
using Starry;
using Starry.Store;
using Fumo.Kernel;

namespace Fumo;

/// <summary>One object database and one slot scheduler per project. The user tree is capture-only.</summary>
public sealed class ProjectStore
{
    internal const string UserRef = "history";
    private static readonly ConcurrentDictionary<string, WeakReference<ProjectStore>> Opened = new(WorkspaceFiles.Comparer);
    private readonly WorkspaceEntryPolicy policy;
    private readonly Lazy<SlotPool> slots;
    private readonly string dataRoot;
    private readonly SemaphoreSlim rechecks = new(1, 1);
    public SnapshotStore Store { get; }
    public string ProjectRoot { get; }
    public WorkspaceConfiguration Configuration { get; }
    public SlotPool Slots => slots.Value;

    public static ProjectStore Open(string projectRoot, string dataRoot, CancellationToken ct = default) =>
        Open(projectRoot, dataRoot, null, ct);

    internal static ProjectStore Open(string projectRoot, string dataRoot, CheckpointLimits? limits, CancellationToken ct,
        WorkspaceDependencyKey[]? dependencies = null)
    {
        var source = WorkspaceFiles.Full(projectRoot);
        var path = CheckpointBackends.StorePathFor(source, dataRoot);
        if (WorkspaceFiles.Within(path, source) || WorkspaceFiles.Within(source, path))
            throw new IOException("项目存储与源目录不能重叠。");
        WorkspaceFiles.NoLinks(source);
        WorkspaceFiles.NoLinks(path);
        using var guard = WorkspaceFiles.LockAsync(path + ".init.lock", ct).GetAwaiter().GetResult();
        if (Opened.TryGetValue(path, out var weak) && weak.TryGetTarget(out var active) && File.Exists(Path.Combine(path, "format")))
            return active;
        var project = new ProjectStore(source, path, limits ?? CheckpointLimits.Unlimited, ct, dependencies, dataRoot);
        Opened[path] = new(project);
        return project;
    }

    internal static void Forget(string path) => Opened.TryRemove(path, out _);

    private ProjectStore(string source, string path, CheckpointLimits limits, CancellationToken ct, WorkspaceDependencyKey[]? dependencies, string dataRoot)
    {
        ProjectRoot = source;
        this.dataRoot = dataRoot;
        var fresh = !Path.Exists(path);
        if (!fresh && !File.Exists(Path.Combine(path, "format"))) throw new InvalidDataException("项目存储缺少格式标识。");
        policy = new(source, path, fresh, dependencies);
        Configuration = policy.Configuration;
        if (fresh)
        {
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
            try
            {
                CaptureWithRetries(limits, ct, (store, token) => store.Initialize(UserRef, source, token));
                policy.Seal();
            }
            catch
            {
                if (Directory.Exists(path)) WorkspaceFiles.DeleteTree(path);
                throw;
            }
        }
        Store = OpenDatabase(CheckpointLimits.Unlimited, []);
        _ = Store.Head(UserRef);
        void Seed(string root) => policy.InjectSeeds(root, CancellationToken.None);
        slots = new(() => Configuration.ProjectFiles is { Length: > 0 } files
            ? new SlotPool(Store, path + ".slots", Configuration.SlotCapacity, Seed) { ProjectFiles = files }
            : new SlotPool(Store, path + ".slots", Configuration.SlotCapacity, Seed));
    }

    private SnapshotStore OpenDatabase(CheckpointLimits limits, HashSet<string> skipped) => SnapshotStore.Open(policy.Location, new()
    {
        PolicyVersion = "project-v4:" + WorkspaceFiles.Hash(string.Join('\n', skipped.Order(StringComparer.Ordinal))),
        Policy = path => skipped.Contains(path.Replace('\\', '/')) ? EntryPolicy.Exclude : policy.Classify(path),
        UseTreeSnapshots = OperatingSystem.IsLinux(),
        MaxFiles = limits.MaxFiles,
        MaxLogicalBytes = limits.MaxTotalBytes
    });

    // Never relax policy for a slot because a user's editor locked a file. A distinct policy version
    // forces the next user scan to revisit temporarily excluded files, even with a working journal.
    private GenerationId CaptureWithRetries(CheckpointLimits limits, CancellationToken ct,
        Func<SnapshotStore, CancellationToken, GenerationId> capture)
    {
        HashSet<string> skipped = new(WorkspaceFiles.Comparer);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return capture(OpenDatabase(limits, skipped), ct); }
            catch (Exception ex) when (skipped.Count < 32 &&
                UnreadableWorkspacePaths.TryExtract(ex, ProjectRoot, out var unreadable, out _) &&
                !WorkspaceFiles.Comparer.Equals(Path.GetFileName(unreadable), ".gitignore") && skipped.Add(unreadable)) { }
        }
    }

    public GenerationId Collect(CancellationToken ct = default) => Collect(CheckpointLimits.Unlimited, ct);
    internal GenerationId Collect(CheckpointLimits limits, CancellationToken ct)
    {
        using var guard = WorkspaceFiles.LockAsync(Store.Root + ".user.lock", ct).GetAwaiter().GetResult();
        return CaptureWithRetries(limits, ct, (store, token) =>
        {
            Workspace Connect()
            {
                try { return store.OpenWorkspace(ProjectRoot); }
                catch (FileNotFoundException) { return store.Attach(UserRef, ProjectRoot, token); }
            }
            using var view = Connect();
            var expected = store.Head(UserRef);
            var captured = view.Checkpoint(token).Id;
            if (expected != captured && !store.TryUpdateRef(new(UserRef), expected, captured, token))
                throw new IOException("用户目录检查点已被其他会话推进。");
            return captured;
        });
    }

    private static readonly HashSet<string> DependencyNames = new(WorkspaceFiles.Comparer)
    {
        "packages.lock.json", "Directory.Packages.props", "global.json", "NuGet.Config", "package-lock.json",
        "yarn.lock", "pnpm-lock.yaml", "bun.lock", "bun.lockb", "Cargo.lock", "go.sum", "go.mod", "poetry.lock",
        "Pipfile.lock", "uv.lock", "requirements.txt", "composer.lock", "Gemfile.lock", "gradle.lockfile"
    };

    public SlotKey KeyFor(GenerationId generation) => KeyFor(generation, Configuration);
    private SlotKey KeyFor(GenerationId generation, WorkspaceConfiguration config)
    {
        var locks = new HashSet<string>((config.Dependencies ?? []).SelectMany(d => d.Lockfiles)
            .Concat(config.Lockfiles ?? []), WorkspaceFiles.Comparer);
        var entries = Store.Manifest(generation).Entries.Where(e => e.Kind == EntryKind.File &&
            (DependencyNames.Contains(Path.GetFileName(e.RelativePath)) || locks.Contains(e.RelativePath.Replace('\\', '/'))))
            .OrderBy(e => e.RelativePath, StringComparer.Ordinal).Select(e => e.RelativePath + "\0" + e.Sha256);
        return new(config.Toolchain ?? "unknown", WorkspaceFiles.Hash(string.Join('\n', entries)));
    }

    public WorkspaceConfiguration ConfigurationAt(GenerationId target)
    {
        var path = Path.Combine(".fumo", "workspace.json");
        if (Store.Manifest(target).GetEntry(path) is null) return new();
        using var stream = Store.OpenRead(target, path);
        return JsonSerializer.Deserialize<WorkspaceConfiguration>(stream, WorkspaceFiles.Json)
            ?? throw new InvalidDataException("目标状态的工作区配置无效。");
    }

    internal static DerivedPolicy Cleaning(WorkspaceConfiguration config) => config.DerivedPolicy switch
    {
        "CleanAll" or "cleanAll" or "clean_all" => DerivedPolicy.CleanAll,
        // Only this toolchain passed the switching checks. SlotPool still enforces any recorded downgrade.
        "Trust" when config.Toolchain == "dotnet-msbuild" => DerivedPolicy.Trust,
        _ => DerivedPolicy.CleanAffected
    };

    private sealed record CheckSpec(GenerationId Candidate, StateId State, string Command, string EnvironmentKey,
        string Shell, SlotKey Key, DerivedPolicy Policy, bool External, CommandTargetRoute Target);

    private CheckSpec? DescribeCheck(GenerationId target, GenerationId candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var targetRoute = CommandTargetRoute.Load(dataRoot);
        if (targetRoute.ConfigurationError is not null)
            throw new InvalidOperationException("目标执行配置无效：" + targetRoute.ConfigurationError);
        var config = ConfigurationAt(target);
        var command = config.Check;
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (targetRoute.IsChrixLinux && config.CheckShell is not (null or "sh" or "bash" or "srbk"))
            throw new InvalidDataException("chrix-linux check 只支持 sh、bash 或已打包的 srbk，未回退到宿主。");
        var key = KeyFor(candidate, config);
        var state = Store.GetStateId(candidate, ct);
        var descriptor = targetRoute.IsChrixLinux
            ? JsonSerializer.Serialize(new
            {
                key, Environment.OSVersion, Environment.Version, config.CheckShell, config.CheckInputs,
                // The floor can change during invalidation. It must not change the lookup key of a pending recheck.
                Cleaning = Cleaning(config), Seeds = policy.SeedIdentity(), Target = targetRoute.Runtime
            })
            : JsonSerializer.Serialize(new
            {
                key, Environment.OSVersion, Environment.Version, config.CheckShell, config.CheckInputs,
                // The floor can change during invalidation. It must not change the lookup key of a pending recheck.
                Cleaning = Cleaning(config), Seeds = policy.SeedIdentity()
            });
        var environment = (config.CheckExternal ? "external:" : "local:") + WorkspaceFiles.Hash(descriptor);
        var shell = config.CheckShell ?? (targetRoute.IsChrixLinux ? "sh" : OperatingSystem.IsWindows() ? "pwsh" : "sh");
        return new(candidate, state, command, environment, shell, key, Cleaning(config), config.CheckExternal, targetRoute);
    }

    /// <summary>Lookup only. Export may require clean evidence and must never implicitly execute a command.</summary>
    public Evidence? FindCheckEvidence(GenerationId target, GenerationId candidate, bool requireClean = false, CancellationToken ct = default)
    {
        if (CommandTargetRoute.Load(dataRoot).ConfigurationError is not null) return null;
        return DescribeCheck(target, candidate, ct) is { } spec ? Find(spec, requireClean) : null;
    }

    private Evidence? Find(CheckSpec spec, bool clean)
    {
        if (spec.Target.IsChrixLinux || spec.External || Slots.IsFlaky(spec.State)) return null;
        var hit = Slots.FindEvidence(spec.State, spec.Command, spec.EnvironmentKey, clean);
        return hit is { ExitCode: 0 } && hit.Before == spec.State && hit.After == spec.State && (!clean || hit.CleanSlot) ? hit : null;
    }

    public async ValueTask<Evidence> CheckAsync(GenerationId target, GenerationId candidate,
        bool requireClean = false, CancellationToken ct = default)
    {
        var spec = DescribeCheck(target, candidate, ct) ?? throw new InvalidOperationException("目标 Ref 尚未配置 check。");
        var result = Find(spec, requireClean) ?? await ExecuteCheckAsync(spec, requireClean || Slots.IsFlaky(spec.State), ct).ConfigureAwait(false);
        // ExecuteCheckAsync has already returned its slot. Rechecks must also make progress in a single-slot pool.
        await RecheckHeadsAsync(ct).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<Evidence> ExecuteCheckAsync(CheckSpec spec, bool requireClean, CancellationToken ct)
    {
        await using var slot = await Slots.BorrowAsync(spec.Candidate, spec.Key, spec.Policy, "check", requireClean, ct).ConfigureAwait(false);
        var tools = new ProductionToolDispatcher(slot.Root) { ProcessEnvironment = WorkspaceExecution.EnvironmentFor(slot), CommandTarget = spec.Target };
        var call = new PureToolCall(Guid.NewGuid().ToString("N"), "run_command", JsonSerializer.Serialize(new
        {
            command = spec.Command, shell = spec.Shell
        }));
        var result = await tools.DispatchAsync(call, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!result.Success || result.ExitCode is null) throw new IOException("宿主 check 未能取得可信的退出码。");
        var text = new WorkspacePaths(ProductionToolDispatcher.LogicalRoot, slot.Root).ToLogical(result.Content);
        // The Linux task ran against its selected /work manifest. A host slot cannot attest
        // that the guest left those inputs unchanged. Never publish this as clean slot evidence.
        if (spec.Target.IsChrixLinux)
            return new Evidence(spec.State, spec.State, spec.Command, spec.EnvironmentKey, result.ExitCode.Value,
                WorkspaceFiles.Hash(text), call.Id, false, DateTimeOffset.UtcNow);
        return slot.Record(spec.Command, spec.EnvironmentKey, result.ExitCode.Value, WorkspaceFiles.Hash(text));
    }

    private async Task RecheckHeadsAsync(CancellationToken ct)
    {
        if (Slots.PendingRechecks().Count == 0) return;
        await rechecks.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read the authoritative command from the live target. Never execute commands supplied by the journal,
            // private views, retention pins, or the user history. A later check can retry interrupted work.
            var attempted = new HashSet<(StateId State, string Command, string Environment)>();
            var heads = Store.ListBranches(ct).Where(b => b.Error == null &&
                (b.Name.StartsWith("team-", StringComparison.Ordinal) || b.Name.StartsWith("nested-", StringComparison.Ordinal) ||
                 b.Name.StartsWith("scope-", StringComparison.Ordinal))).ToArray();
            while (true)
            {
                var pending = Slots.PendingRechecks().Select(f => (f.Before, f.Command, f.Environment)).ToHashSet();
                pending.ExceptWith(attempted);
                if (pending.Count == 0) break;
                var count = attempted.Count;
                var states = pending.Select(p => p.Before).ToHashSet();
                foreach (var head in heads)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!states.Contains(Store.GetStateId(head.Head, ct))) continue;
                    var spec = DescribeCheck(head.Head, head.Head, ct);
                    if (spec == null || spec.External) continue;
                    var key = (spec.State, spec.Command, spec.EnvironmentKey);
                    if (!pending.Contains(key) || !Store.TryHead(head.Name, out var live) || live != head.Head || !attempted.Add(key)) continue;
                    await ExecuteCheckAsync(spec, true, ct).ConfigureAwait(false);
                }
                if (count == attempted.Count) break;
            }
        }
        finally { rechecks.Release(); }
    }
}
