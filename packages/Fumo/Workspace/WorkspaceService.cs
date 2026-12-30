using Fumo.Kernel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fumo.Kernel.Services;

namespace Fumo;

public sealed record WorkspaceRequest(string Repository, string ProjectPath, string? ProjectId = null, string? TaskId = null,
    string Host = "chat", string? GitDirectory = null, Func<bool>? Trusted = null, int Concurrency = 1)
{
    public string? Materializer { get; init; }
    public bool RequireMaterializer { get; init; }
    public Func<Action>? CaptureExecutionPolicy { get; init; }
    public Func<WorkspaceBuild, WorkspacePermissionBinding, JsonElement, IReadOnlyDictionary<string, JsonElement>, Action>? ExecutionPolicy { get; init; }
}
public sealed record WorkspaceBuild(WorkspacePool Pool, WorkspaceRequest Request, string GitDirectory, string Commit, string ViewRoot,
    WorkspaceConfiguration Configuration, WorkspaceDependencyKey[] Dependencies)
{
    internal Action? Check { get; init; }
    public void VerifyCurrent() => (Check ?? throw new SessionExecutionException("bindingInvalid", "No active host workspace build."))();

    public Action AuthorizeMutation(WorkspacePermissionBinding target, JsonElement binding, IReadOnlyDictionary<string, JsonElement> candidate)
    {
        VerifyCurrent();
        var issue = Request.ExecutionPolicy ?? throw new UnauthorizedAccessException("No host authorization for provider mutations.");
        var demand = issue(this, target, binding.Clone(), candidate);
        return () => { VerifyCurrent(); demand(); };
    }
}
public sealed record WorkspaceMaterialization(string GitDirectory, string? BaseKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkspaceExecutionBinding? ExecutionBinding = null);
public interface IWorkspaceForkProvider
{
    string Name { get; }
    bool RequiresSessionExecution => false;
    /// <summary>Use the explicitly registered NTFS pool for bound projections.</summary>
    bool RequiresProjectionPool => false;
    string? ExpectedExecutionProviderId => RequiresSessionExecution ? Name : null;
    SessionExecutionAvailability Availability => new(true);
    bool AllowUnboundFallback => false;
    void VerifyExecutionWorkspace(WorkspaceRecord record)
    {
        var root = record.Identity.ViewRoot;
        WorkspaceFiles.NoLinks(root);
        if (!Directory.Exists(root)) throw new IOException("Execution view is unavailable.");
    }
    // Override only for a verified projected filesystem. The host still checks canonical ownership
    // and rejects links; this permits the provider to attest its non-link filesystem tags.
    void VerifyExecutionDirectory(WorkspaceRecord record, string canonicalHostCwd) =>
        WorkspaceFiles.NoLinksBelow(record.Identity.ViewRoot, canonicalHostCwd);
    WorkspacePermissionBinding? GetExecutionPermissionBinding(WorkspaceRecord record) => null;
    /// <summary>Opt in to a settings-only scope of the same owned instance after verifying the
    /// provider's durable workspace attachment. This does not attest a connected guest projection
    /// or grant execution. Return null for an unsupported scope; the value handler must also
    /// verify the daemon state and an atomic mutation precondition.</summary>
    WorkspacePermissionBinding? VerifySettingsPermissionBinding(WorkspaceRecord record, string scope) => null;
    Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild build, CancellationToken ct);
    Task RemoveAsync(WorkspacePool pool, WorkspaceRecord record, CancellationToken ct);
}
public sealed record WorkspaceRecord(WorkspaceIdentity Identity, string Host, string Provider, string Repository, string SourceGit,
    WorkspaceMaterialization Materialization, WorkspaceDependencyKey[] Dependencies, bool Ready)
{
    public string? HistoryStoreKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionProviderId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ExecutionBinding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionIntentProviderId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresSessionExecution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Retired { get; init; }
}

public interface ICheckpointForkHistory
{
    Task<IWorkspaceView> ForkAsync(WorkspaceRequest request, string checkpoint, CancellationToken ct);
}
public sealed record WorkspaceOwner(string TaskId, DateTimeOffset CreatedUtc, int? ProcessId = null);

public sealed partial class WorkspaceService
{
    private const string BuiltinProviderName = "starry";
    private static readonly KernelServices Builtins = new();
    static WorkspaceService()
    {
        IWorkspaceForkProvider provider = new StarryWorkspaceProvider();
        Builtins.RegisterAsync(new("workspace:" + provider.Name, [new(typeof(IWorkspaceForkProvider), ServiceCardinality.Collection)], [], [],
            (scope, _) => { scope.Provide(provider); return ValueTask.CompletedTask; })).AsTask().GetAwaiter().GetResult();
    }
    public WorkspacePool Pool { get; }
    private readonly KernelServices? services;
    public WorkspaceService(string dataRoot, KernelServices? services = null) { Pool = WorkspacePool.For(dataRoot); this.services = services; }
    /// <summary>
    /// 打开指定 Store v3 目录的可选本地 <c>Starry.Daemon</c> 会话适配器；未配置管道或服务不可达时透明回退纯库直连。
    /// </summary>
    public RefsDaemonAdapter OpenRefsDaemon(string storePath, string branch = "main",
        string? pipeName = null, int? connectTimeoutMs = null, string? projectRoot = null) =>
        RefsDaemonAdapter.Open(storePath, branch, pipeName, connectTimeoutMs, projectRoot);
    public static bool IsBuiltinProviderName(string? name) => name == BuiltinProviderName;
    private static bool IsRemovedProviderName(string? name) => name is "git" or "refs";
    // Snapshot records belong to the checkpoint backend. Removed IDs must never be reclaimed by extensions.
    public static bool IsReservedProviderName(string? name) =>
        IsBuiltinProviderName(name) || IsRemovedProviderName(name) || name == "snapshot";

    public static void ThrowIfRemovedProvider(string? name)
    {
        if (IsRemovedProviderName(name))
            throw new SessionExecutionException("providerUnavailable",
                $"工作区提供者“{name}”已移除。请将 provider 改为“{BuiltinProviderName}”并重新创建工作区。旧视图不会自动迁移或清理。");
    }

    private static WorkspaceConfiguration LoadConfiguration(string project)
    {
        var config = WorkspaceConfiguration.Load(project);
        ThrowIfRemovedProvider(config.Provider);
        return config;
    }

    private KernelServices DriverRegistry(string name)
    {
        ThrowIfRemovedProvider(name);
        return IsBuiltinProviderName(name) ? Builtins : services ??
            throw new SessionExecutionException("providerUnavailable", "Workspace materializer is not registered.");
    }
    private ValueTask<T> WithDriver<T>(string name, Func<IWorkspaceForkProvider, CancellationToken, ValueTask<T>> action, CancellationToken ct) =>
        DriverRegistry(name).CallSelectedAsync(p => string.Equals(p.Name, name, StringComparison.Ordinal), action, ct);
    internal static string Metadata(string path) => path + ".json";
    public static string OwnerFile(string path) => path + ".fumo-owner.json";
    public WorkspaceRecord? Lookup(string path)
    {
        path = WorkspaceFiles.Full(path);
        if (DirectViewPool(path) is not { } pool) return null;
        var r = ReadRouteRecord(path, pool);
        ThrowIfRemovedProvider(r.Provider);
        if (!HasExecutionIntent(r)) WorkspaceFiles.Direct(path, pool.Views);
        if (!r.Ready && r.HistoryStoreKey != null)
        {
            r = DeferredRefsFork.CanOpen(path) ? r with { Ready = true } : ReadRouteRecord(path, pool);
            ThrowIfRemovedProvider(r.Provider);
        }
        if (r.Retired || !r.Ready) throw new IOException("视图尚未就绪或已退休：" + path);
        return r;
    }
    public WorkspaceView Open(string path) => new(this, Lookup(path) ?? throw new IOException("不是托管视图：" + path));
    public async Task PrepareValidationAsync(WorkspaceView source, string integrationTree, Func<bool> trusted, CancellationToken ct)
    {
        ThrowIfRemovedProvider(source.Record.Provider);
        if (source.Record.Dependencies.Length == 0) return;
        var request = new WorkspaceRequest(source.Record.Identity.ProjectPath, source.Record.Identity.ProjectPath, Trusted: trusted);
        var config = LoadConfiguration(request.ProjectPath);
        var git = await WorkspaceGit.Text(null, integrationTree, ["rev-parse", "--absolute-git-dir"], ct);
        var commit = WorkspaceGit.Oid(await WorkspaceGit.Text(git, integrationTree, ["rev-parse", "HEAD^{commit}"], ct));
        var resolved = await WorkspaceDependencies.Resolve(config, request with { Repository = integrationTree }, git, commit, ct);
        if (!resolved.Select(k => k.Hash).SequenceEqual(source.Record.Dependencies.Select(k => k.Hash)))
            throw new InvalidDataException("集成版本的依赖已变化，须重新生成和验证候选。");
        using var lease = await Pool.Enter(ct);
        var gitPath = Path.Combine(git, "fumo-shared-excludes");
        var ownership = Path.Combine(git, "fumo-shared.json");
        var owned = File.Exists(ownership) ? WorkspaceFiles.Read<WorkspaceDependencyKey[]>(ownership) : [];
        var previous = owned.SelectMany(k => k.Share).ToHashSet(WorkspaceFiles.Comparer);
        var paths = resolved.SelectMany(k=>k.Share).ToArray();
        foreach (var path in paths)
            if (!previous.Contains(path) && Directory.Exists(Path.Combine(integrationTree,path))) throw new IOException("集成树中已存在未托管的共享目录：" + path);
        WorkspaceFiles.Save(ownership,resolved);
        foreach (var key in resolved)
        {
            var cached = Path.Combine(Pool.Dependencies, key.Hash[..10]);
            if (WorkspaceFiles.Read<WorkspaceDependencyKey>(Path.Combine(cached, "entry.json")).Hash != key.Hash) throw new InvalidDataException("依赖缓存身份不匹配。");
            foreach (var path in key.Share)
            {
                var tracked = await WorkspaceGit.Text(git, integrationTree, ["ls-files", "--", ":(top,literal)" + path], ct);
                if (tracked.Length != 0) throw new InvalidDataException("集成版本的新跟踪文件占用了共享路径：" + path);
                var dest = Path.Combine(integrationTree, path); WorkspaceFiles.NoLinks(dest);
                if (Directory.Exists(dest)) WorkspaceFiles.DeleteTree(dest);
                WorkspaceDependencies.CopyShare(Path.Combine(cached, "tree"), integrationTree, integrationTree, path, Pool, ct);
            }
        }
        // The integration transaction requires a clean Git tree. Keep these exact ignore rules private
        // to this disposable worktree; never change the project's .gitignore or common repo config.
        await File.WriteAllLinesAsync(gitPath, paths.Select(s => "/" + s.Replace("[", "\\[") + "/"), ct);
    }
    public async Task<WorkspaceView> ForkAsync(WorkspaceRequest request, string from, CancellationToken ct = default)
    {
        ThrowIfRemovedProvider(request.Materializer);
        var sourceRecord = FindOwningRecord(request.Repository);
        if (sourceRecord is { } sr)
        {
            ThrowIfRemovedProvider(sr.Provider);
            if (sr.Retired || !sr.Ready && (HasExecutionIntent(sr) || Lookup(sr.Identity.ViewRoot) is null))
                throw new SessionExecutionException("bindingInvalid", "Source workspace is not ready.");
            request = request with { ProjectPath = sr.Identity.ProjectPath, ProjectId = sr.Identity.ProjectId };
            if (HasExecutionIntent(sr))
            {
                if (request.Materializer is { } chosen && chosen != sr.Provider || request.GitDirectory is null)
                    throw new SessionExecutionException("bindingInvalid", "A bound source needs its materializer and host-owned Git metadata.");
                request = request with { Materializer = sr.Provider, RequireMaterializer = true };
            }
        }
        var cfg = LoadConfiguration(request.ProjectPath);
        var sourceDirectory = request.Repository;
        var nested = sourceRecord != null && IsBuiltinProviderName(sourceRecord.Provider) &&
            (request.GitDirectory == null || WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(request.GitDirectory),
                Path.Combine(sourceRecord.Identity.ViewRoot, ".git")));
        if (sourceRecord != null && !nested && !HasExecutionIntent(sourceRecord) &&
            (request.GitDirectory == null || !WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(request.GitDirectory),
                ShadowGitHistory.RepositoryPath(sourceRecord.Identity.ViewRoot, Pool.DataRoot))))
            throw new SessionExecutionException("bindingInvalid", "A managed source requires host-owned Git metadata.");
        if (nested) request = request with { Repository = sourceRecord!.Repository, GitDirectory = sourceRecord.SourceGit };
        var git = WorkspaceFiles.Full(request.GitDirectory ?? await WorkspaceGit.Text(null, request.Repository,
            ["rev-parse", "--absolute-git-dir"], ct));
        if (WorkspaceFiles.Within(git, Pool.Views))
            throw new SessionExecutionException("bindingInvalid", "Refusing view-owned Git configuration.");
        var selectedName = request.Materializer ?? cfg.Provider ?? BuiltinProviderName;
        if (!SessionExecutionProviderIds.IsValid(selectedName)) throw new SessionExecutionException("bindingInvalid", "Invalid materializer name.");
        if (!IsBuiltinProviderName(selectedName) && request.Trusted?.Invoke() != true)
            throw new UnauthorizedAccessException("External materializers require a trusted source project.");
        bool projectionRequired = false;
        if (!IsBuiltinProviderName(selectedName))
        {
            var probe = await WithDriver(selectedName, static (p, _) =>
                ValueTask.FromResult((p.Availability, p.AllowUnboundFallback, p.RequiresProjectionPool)), ct);
            if (!probe.Availability.Available)
            {
                if (!request.RequireMaterializer && probe.AllowUnboundFallback && !HasExecutionIntent(sourceRecord))
                    selectedName = BuiltinProviderName;
                else throw new SessionExecutionException("providerUnavailable", "The requested workspace materializer is unavailable.");
            }
            else projectionRequired = probe.RequiresProjectionPool;
        }
        var pool = projectionRequired ? WorkspacePool.GetProjection(Pool.DataRoot) ??
            throw new SessionExecutionException("capabilityUnavailable", "An explicitly configured NTFS projection pool is required.") : Pool;
        if (WorkspaceFiles.Within(git, pool.Views))
            throw new SessionExecutionException("bindingInvalid", "Refusing view-owned Git configuration.");
        try
        {
            _ = StarryObjectImport.ValidateTrustedGit(git, WorkspaceFiles.Full(request.Repository), pool.Views, requireExisting: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new SessionExecutionException("bindingInvalid", "Refusing view-owned Git configuration.");
        }
        if (nested && !IsBuiltinProviderName(selectedName))
            throw new SessionExecutionException("bindingInvalid", "A nested local view requires the Starry materializer.");
        using var lease = await pool.Enter(ct);
        if (sourceRecord != null && Snapshot(FindOwningRecord(sourceDirectory)) != Snapshot(sourceRecord))
            throw new SessionExecutionException("bindingInvalid", "The source changed before the pool lease was acquired.");
        var view = Path.Combine(pool.Views, WorkspaceFiles.Id());
        if (File.Exists(Metadata(view)) || Directory.Exists(view) || Directory.Exists(ShadowGitHistory.RepositoryPath(view, pool.DataRoot)) ||
            Directory.Exists(CheckpointBackends.StorePathFor(view, pool.DataRoot))) throw new IOException("视图 ID 冲突。");
        string? stage = null;
        StarryViewJournal? journal = null;
        if (IsBuiltinProviderName(selectedName))
        {
            await KeptWorkspaceCommits.PruneAsync(git, WorkspaceFiles.Full(request.Repository), ct);
            stage = pool.Stage();
            journal = new(Path.GetFileName(view), git, WorkspaceFiles.Full(request.Repository),
                nested ? Guid.NewGuid().ToString("N") : null, null);
            if (nested) journal.Write(stage);
        }
        try
        {
            string commit;
            if (nested)
            {
                var pendingJournal = journal!;
                commit = await StarryObjectImport.ImportForkAsync(sourceRecord!, from, pendingJournal.ImportRef,
                    expected => (pendingJournal with { Commit = expected }).Write(stage!),
                    () => (pendingJournal with { ImportId = null, Commit = null }).Write(stage!),
                    ct);
            }
            else
            {
                commit = WorkspaceGit.Oid(await WorkspaceGit.Text(git, request.Repository,
                    ["rev-parse", "--verify", (from == "HEAD" ? from : WorkspaceGit.Oid(from)) + "^{commit}"], ct));
            }
            var deps = await WorkspaceDependencies.Resolve(cfg, request, git, commit, ct);
            if (journal != null) (journal with { Commit = commit }).Write(stage!);
            return await CreateViewAsync(commit, deps);
        }
        finally
        {
            if (stage != null)
            {
                await StarryViewJournal.RecoverAsync(pool, stage);
                pool.Retire(stage, pool.Staging);
            }
        }

        async Task<WorkspaceView> CreateViewAsync(string commit, WorkspaceDependencyKey[] deps)
        {
            var identity = new WorkspaceIdentity(WorkspaceFiles.Full(request.ProjectPath), request.ProjectId, commit, request.TaskId, view);
            return await WithDriver<WorkspaceView>(selectedName, async (p, token) =>
            {
                if (!p.Availability.Available) throw new SessionExecutionException("providerUnavailable", "Materializer changed before the build.");
                if (p.RequiresProjectionPool != pool.IsProjection || (pool.IsProjection && !p.RequiresSessionExecution))
                    throw new SessionExecutionException("bindingInvalid", "The materializer does not match the selected workspace pool.");
                if (p.RequiresSessionExecution && (request.ExecutionPolicy is null || request.CaptureExecutionPolicy is null))
                    throw new UnauthorizedAccessException("This workspace build needs a host-issued provider policy scope.");
                var policy = IsBuiltinProviderName(selectedName) ? null : request.CaptureExecutionPolicy?.Invoke();
                var expectedProvider = p.ExpectedExecutionProviderId;
                if (p.RequiresSessionExecution && !SessionExecutionProviderIds.IsValid(expectedProvider))
                    throw new SessionExecutionException("bindingInvalid", "A session materializer must declare a valid execution intent.");
                var record = new WorkspaceRecord(identity, request.Host, selectedName, WorkspaceFiles.Full(request.Repository), git, new(Path.Combine(view, ".git")), deps, false)
                    { RequiresSessionExecution = p.RequiresSessionExecution, ExecutionIntentProviderId = expectedProvider };
                WorkspaceFiles.Save(Metadata(view), record);
                if (request.TaskId is not null) WorkspaceFiles.Save(OwnerFile(view), new WorkspaceOwner(request.TaskId, DateTimeOffset.UtcNow, Environment.ProcessId));
                var recorded = Snapshot(record);
                var sourceStamp = sourceRecord is null ? null : Snapshot(sourceRecord);
                var configurationStamp = policy is null ? null : JsonSerializer.Serialize(cfg, WorkspaceFiles.Json);
                var building = true;
                string ReservationStamp()
                {
                    var current = ReadRouteRecord(view);
                    ThrowIfRemovedProvider(current.Provider);
                    return Snapshot(current);
                }
                void Verify()
                {
                    token.ThrowIfCancellationRequested();
                    DriverRegistry(selectedName).RequireSelected<IWorkspaceForkProvider>(candidate => candidate.Name == selectedName, p);
                    if (!building || recorded != ReservationStamp() ||
                        (sourceStamp is not null && sourceStamp != Snapshot(FindOwningRecord(sourceDirectory))) ||
                        (!IsBuiltinProviderName(selectedName) && request.Trusted?.Invoke() != true) ||
                        (configurationStamp is not null && configurationStamp != JsonSerializer.Serialize(LoadConfiguration(request.ProjectPath), WorkspaceFiles.Json)))
                        throw new SessionExecutionException("bindingInvalid", "The reserved view, source or workspace configuration changed.");
                    policy?.Invoke();
                }
                bool created = false;
                try
                {
                    Verify();
                    if (journal != null && !pool.Support.Supported)
                        await WorkspaceCache.PinAsync(pool, git, request.Repository, commit, token);
                    var m = await p.CreateAsync(new(pool, request, git, commit, view, cfg, deps) { Check = Verify }, token);
                    created = true;
                    var b = m.ExecutionBinding;
                    if (b is not null && (!record.RequiresSessionExecution || b.ProviderId != record.ExecutionIntentProviderId))
                        throw new SessionExecutionException("bindingInvalid", "The materializer returned an unapproved execution provider.");
                    record = record with { Materialization = m with { ExecutionBinding = null },
                        ExecutionProviderId = b?.ProviderId, ExecutionBinding = b?.Binding.Clone() };
                    Verify();
                    if (HasExecutionIntent(record))
                    {
                        var id = RequireBinding(record);
                        if (!HasExecutionProvider(id)) throw new SessionExecutionException("providerUnavailable", "Execution provider is absent or ambiguous.");
                        p.VerifyExecutionWorkspace(record);
                        _ = WorkspaceDirectoryStamp.Capture(view);
                        using (File.Open(ExecutionLeaseFile(view), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    }
                    else WorkspaceFiles.Direct(view, pool.Views);
                    if (!pool.IsProjection) await WorkspaceCache.Trim(pool, token);
                    Verify();
                    if (HasExecutionIntent(record))
                    {
                        p.VerifyExecutionWorkspace(record);
                        if (!HasExecutionProvider(RequireBinding(record)))
                            throw new SessionExecutionException("providerUnavailable", "Execution provider changed before the workspace was ready.");
                    }
                    record = record with { Ready = true };
                    WorkspaceFiles.Save(Metadata(view), record);
                    return new(this, record);
                }
                catch
                {
                    // The provider must journal an uncertain create. Do not remove a remote instance by guesswork.
                    if (created && HasExecutionIntent(record) && record.ExecutionBinding is null) throw;
                    if (!created && record.RequiresSessionExecution) throw;
                    try { if (recorded != ReservationStamp()) throw new IOException("Reserved record changed; preserve it and the ownership journal."); }
                    catch (Exception error) when (IsBoundaryError(error))
                    { throw RouteError(error); }
                    await RemoveLocked(record, pool, p); throw;
                }
                finally { building = false; }
            }, ct);
        }
    }
    internal Task<GitCandidate> Publish(WorkspaceRecord r, CancellationToken ct)
    {
        ThrowIfRemovedProvider(r.Provider);
        if (r.HistoryStoreKey != null) throw new NotSupportedException("分代会话没有 Git 候选补丁。请通过分代分支发布。");
        if (HasExecutionIntent(r)) throw new NotSupportedException("A bound workspace must publish through its verified provider; local Git is not a fallback.");
        _ = Lookup(r.Identity.ViewRoot); WorkspaceFiles.NoLinks(r.Materialization.GitDirectory);
        var git = IsBuiltinProviderName(r.Provider) ? r.SourceGit : r.Materialization.GitDirectory;
        return WorkspaceGit.Candidate(git, r.Identity.ViewRoot, r.Identity.BaseCommit!, r.Dependencies.SelectMany(d => d.Share).ToArray(), Path.Combine(Pool.Root, WorkspaceFiles.Id() + ".index"), ct);
    }
    internal async Task Remove(WorkspaceRecord r)
    {
        ThrowIfRemovedProvider(r.Provider);
        var view = r.Identity.ViewRoot;
        var pool = DirectViewPool(view) ?? throw new SessionExecutionException("bindingInvalid", "Not a managed workspace root.");
        using var lease = await pool.Enter(default);
        if (!File.Exists(Metadata(view))) return;
        var current = ReadRouteRecord(view, pool);
        ThrowIfRemovedProvider(current.Provider);
        if (Snapshot(current with { Retired = r.Retired, Ready = r.Ready }) != Snapshot(r))
            throw new SessionExecutionException("bindingInvalid", "Cannot retire a changed workspace binding.");
        await RemoveLocked(current, pool);
    }
    private async Task RemoveLocked(WorkspaceRecord r, WorkspacePool pool, IWorkspaceForkProvider? held = null)
    {
        ThrowIfRemovedProvider(r.Provider);
        var view = r.Identity.ViewRoot;
        var bound = HasExecutionIntent(r);
        if (!bound) WorkspaceFiles.Direct(view, pool.Views);
        if (Directory.Exists(view) && r.Host == "chat")
        {
            // Only explicit Chat disposal reaches this path. A session/window closing never disposes a persistent fork.
            var dependents = Directory.GetFiles(pool.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f)) && f != Metadata(view)).Select(WorkspaceFiles.Read<WorkspaceRecord>);
            if (dependents.Any(child => WorkspaceFiles.Within(child.SourceGit, view) || WorkspaceFiles.Comparer.Equals(child.SourceGit, ShadowGitHistory.RepositoryPath(view, pool.DataRoot)))) throw new IOException("其他视图仍引用此 Chat 分叉。");
        }
        string? retirement = null;
        if (IsBuiltinProviderName(r.Provider) && !bound && r.Ready && !r.Retired)
        {
            bool missing = false;
            try { _ = File.GetAttributes(view); }
            catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { missing = true; }
            if (!missing) await StarryObjectImport.KeepAsync(r, default);
            retirement = pool.Stage();
            new StarryViewJournal(Path.GetFileName(view), r.SourceGit, r.Repository, null, r.Identity.BaseCommit).Write(retirement);
            WorkspaceFiles.Save(Metadata(view), r with { Ready = false, Retired = true });
        }
        if (r.HistoryStoreKey != null) await RefsCheckpointHistory.RemoveForkAsync(Pool, r);
        else
        if (bound)
        {
            _ = RequireBinding(r);
            r = r with { Ready = false, Retired = true };
            WorkspaceFiles.Save(Metadata(view), r);
            await StopWorkspaceCallsAsync(view).ConfigureAwait(false);
            using var exclusive = await WorkspaceFiles.LockAsync(ExecutionLeaseFile(view), default).ConfigureAwait(false);
            if (held is not null) await held.RemoveAsync(pool, r, default).ConfigureAwait(false);
            else await WithDriver(r.Provider, async (p, token) =>
            {
                await p.RemoveAsync(pool, r, token).ConfigureAwait(false);
                return true;
            }, default).ConfigureAwait(false);
        }
        else if (Directory.Exists(view))
        {
            if (held is not null) await held.RemoveAsync(pool, r, default).ConfigureAwait(false);
            else await WithDriver(r.Provider, async (p, token) =>
            {
                await p.RemoveAsync(pool, r, token).ConfigureAwait(false);
                return true;
            }, default).ConfigureAwait(false);
        }
        if (bound) File.Delete(ExecutionLeaseFile(view));
        var shadow = ShadowGitHistory.RepositoryPath(view, pool.DataRoot);
        if (Directory.Exists(shadow)) pool.RetireShadow(shadow);
        // Retain versioned data for recovery. Cleanup of closed histories is a separate, explicit retention operation.
        File.Delete(OwnerFile(view)); File.Delete(Metadata(view));
        if (retirement != null)
        {
            await StarryViewJournal.RecoverAsync(pool, retirement);
            pool.Retire(retirement, pool.Staging);
        }
    }
}
public sealed class WorkspaceView(WorkspaceService service, WorkspaceRecord record) : IWorkspaceView
{
    public WorkspaceRecord Record => record; public string Root => record.Identity.ViewRoot; public string BaseCommit => record.Identity.BaseCommit!;
    public Task<GitCandidate> PublishAsync(CancellationToken ct = default) => service.Publish(record, ct);
    public ValueTask DisposeAsync() => new(service.Remove(record));
}
