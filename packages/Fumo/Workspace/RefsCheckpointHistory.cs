using Fumo.Kernel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Starry;
using Starry.Store;

namespace Fumo;

/// <summary>History for an existing root. Only the external store is owned by this adapter.</summary>
public sealed class RefsCheckpointHistory : IWorkspaceHistory, ICheckpointForkHistory
{
    private readonly string Branch = "history";
    private readonly WorkspaceService workspaces;
    private readonly ShadowCheckpointLimits limits;
    private readonly HashSet<string> shared;
    private readonly HashSet<string> excludedUnreadable = new(WorkspaceFiles.Comparer);
    private HashSet<string>? transientExcluded;
    private SnapshotStore store;
    public string Root { get; }
    public string StorePath { get; }
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore | WorkspaceCaps.Fork;
    private string LockPath => Branch == "history" ? StorePath + ".lock" : StorePath + "." + Branch + ".lock";
    private static string ForkBranch(string path) => "fork-" + Path.GetFileName(path);
    private static string SharedStore(string dataRoot, WorkspaceRecord view)
    {
        var key = view.HistoryStoreKey!;
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) throw new InvalidDataException("无效的历史库标识。");
        var path = Path.Combine(Path.GetFullPath(dataRoot), CheckpointBackends.RefsHistoryDirectoryName, key);
        if (!WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(view.SourceGit), path))
            throw new InvalidDataException("分叉绑定的历史库与当前 Starry 库不一致，已保留原绑定。");
        if (!File.Exists(Path.Combine(path, "format"))) throw new DirectoryNotFoundException(path);
        return path;
    }
    public string? LastProtectionCheckpoint { get; private set; }
    public static string StorePathFor(string root, string dataRoot) => CheckpointBackends.StorePathFor(root, dataRoot);

    public static bool TryCreate(string root, string dataRoot, out RefsCheckpointHistory? history, out string? reason,
        WorkspaceService? workspaces = null, ShadowCheckpointLimits? limits = null) =>
        TryCreate(root, dataRoot, out history, out reason, workspaces, limits, null);

    internal static bool TryCreate(string root, string dataRoot, out RefsCheckpointHistory? history, out string? reason,
        WorkspaceService? workspaces, ShadowCheckpointLimits? limits, string? requiredCheckpoint)
    {
        try
        {
            history = new(root, dataRoot, workspaces, limits, requiredCheckpoint);
            reason = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException or JsonException)
        {
            history = null;
            reason = ex.Message;
            return false;
        }
    }

    public RefsCheckpointHistory(string root, string dataRoot, WorkspaceService? workspaces = null, ShadowCheckpointLimits? limits = null)
        : this(root, dataRoot, workspaces, limits, null) { }

    private RefsCheckpointHistory(string root, string dataRoot, WorkspaceService? workspaces, ShadowCheckpointLimits? limits,
        string? requiredCheckpoint)
    {
        Root = WorkspaceFiles.Full(root);
        if (ShadowGitHistory.DiagnoseRoot(Root, dataRoot) is { } reason) throw new ArgumentException(reason);
        WorkspaceFiles.NoLinks(Root);
        this.workspaces = workspaces ?? new WorkspaceService(dataRoot);
        var view = this.workspaces.Lookup(Root);
        StorePath = view?.HistoryStoreKey != null ? SharedStore(dataRoot, view) : StorePathFor(Root, dataRoot);
        if (requiredCheckpoint != null && !File.Exists(Path.Combine(StorePath, "format")))
            throw new InvalidDataException("此会话没有对应的 Starry 历史库。旧版检查点保留在原库，请用原版本访问。");
        if (view?.HistoryStoreKey != null) Branch = ForkBranch(Root);
        limits ??= ShadowCheckpointLimits.Unlimited;
        limits.Validate();
        this.limits = limits;
        if (WorkspaceFiles.Within(StorePath, Root) || WorkspaceFiles.Within(Root, StorePath)) throw new IOException("检查点存储与工作区不能重叠。");
        shared = new(view?.Dependencies.SelectMany(d => d.Share)
            ?? WorkspaceConfiguration.Load(Root).Dependencies?.SelectMany(d => d.Share) ?? [], WorkspaceFiles.Comparer);
        store = OpenStore();
        // A project can already have a fresh Starry history when an older session resumes.
        if (requiredCheckpoint != null) _ = store.GetCommitMetadata(new GenerationId(requiredCheckpoint));
    }

    private SnapshotStore OpenStore()
    {
        var policyKey = new StringBuilder("refs-v1\n");
        policyKey.Append(string.Join('\n', shared.Order(StringComparer.Ordinal)));
        if (excludedUnreadable.Count > 0 || transientExcluded is { Count: > 0 })
        {
            policyKey.Append("\n!unreadable\n");
            var combined = transientExcluded is { Count: > 0 }
                ? excludedUnreadable.Union(transientExcluded, WorkspaceFiles.Comparer)
                : (IEnumerable<string>)excludedUnreadable;
            policyKey.Append(string.Join('\n', combined.Order(StringComparer.Ordinal)));
        }
        return SnapshotStore.Open(StorePath, new()
        {
            Policy = Policy,
            MaxFiles = limits.MaxFiles,
            MaxLogicalBytes = limits.MaxTotalBytes,
            PolicyVersion = WorkspaceFiles.Hash(policyKey.ToString())
        });
    }

    public async Task<IWorkspaceView> ForkAsync(WorkspaceRequest request, string checkpoint, CancellationToken ct)
    {
        var pool = workspaces.Pool;
        var id = new GenerationId(checkpoint);
        string view = Path.Combine(pool.Views, WorkspaceFiles.Id());
        var branch = ForkBranch(view);
        var meta = WorkspaceService.Metadata(view);
        var dependencies = workspaces.Lookup(Root)?.Dependencies ?? [];
        var identity = new WorkspaceIdentity(WorkspaceFiles.Full(request.ProjectPath), request.ProjectId, checkpoint, null, view);
        var record = new WorkspaceRecord(identity, "chat", "snapshot", Root, StorePath, new(Path.Combine(view, ".git")), dependencies, false)
            { HistoryStoreKey = Path.GetFileName(StorePath) };
        using (var reservation = await pool.Enter(ct))
        {
            if (Path.Exists(view) || Path.Exists(meta)) throw new IOException("分叉目录已存在。");
            WorkspaceFiles.Save(meta, record);
        }
        bool createdBranch = false;
        try
        {
            store.CreateBranch(branch, id);
            createdBranch = true;
            if (dependencies.Length == 0 && Environment.GetEnvironmentVariable("FUFUCODE_REFS_DEFERRED_FORK") == "1")
            {
                DeferredRefsFork.Begin(store, id, record, ct);
                return new WorkspaceView(workspaces, record with { Ready = true });
            }
            using var fork = store.Fork(id, view, ct);
            try
            {
                foreach (var dep in dependencies)
                {
                    var item = Path.Combine(pool.Dependencies, dep.Hash[..10]);
                    if (WorkspaceFiles.Read<WorkspaceDependencyKey>(Path.Combine(item, "entry.json")).Hash != dep.Hash)
                        throw new IOException("依赖缓存已变化。");
                    foreach (var rel in dep.Share)
                        WorkspaceDependencies.CopyShare(Path.Combine(item, "tree"), view, view, rel, pool, ct);
                }
                ct.ThrowIfCancellationRequested();
                record = record with { Ready = true };
                WorkspaceFiles.Save(meta, record);
                return new WorkspaceView(workspaces, record);
            }
            catch { fork.Destroy(); throw; }
        }
        catch
        {
            if (createdBranch) store.DeleteBranch(branch, id);
            File.Delete(meta);
            throw;
        }
    }

    internal static async Task RemoveForkAsync(WorkspacePool pool, WorkspaceRecord record)
    {
        string view = record.Identity.ViewRoot, branch = ForkBranch(view);
        string path = SharedStore(pool.DataRoot, record);
        using var lease = await WorkspaceFiles.LockAsync(path + "." + branch + ".lock", default);
        var store = SnapshotStore.Open(path);
        await DeferredRefsFork.FinishRemoval(view).ConfigureAwait(false);
        if (store.DiscardIncompleteFork(view))
        {
            if (store.TryHead(branch, out var pendingHead)) store.DeleteBranch(branch, pendingHead);
            return;
        }
        if (Directory.Exists(view))
        {
            using var workspace = store.OpenWorkspace(view);
            workspace.Destroy();
        }
        else store.ForgetWorkspace(view);
        if (store.TryHead(branch, out var head)) store.DeleteBranch(branch, head);
    }

    private EntryPolicy Policy(string path)
    {
        string name = path.Replace(Path.DirectorySeparatorChar, '/');
        if (shared.Contains(name) ||
            excludedUnreadable.Contains(name) ||
            (transientExcluded != null && transientExcluded.Contains(name)) ||
            Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase))
            return EntryPolicy.Exclude;
        return Path.GetFileName(path) is "bin" or "obj" or "target" or "node_modules" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track;
    }

    internal static void MoveStore(string before, string after, string data)
    {
        var old = StorePathFor(before, data);
        if (!Directory.Exists(old)) return;
        var next = StorePathFor(after, data);
        WorkspaceFiles.NoLinks(old);
        WorkspaceFiles.NoLinks(next);
        using var lease = new FileStream(old + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SnapshotStore.Open(old).ForgetWorkspace(before);
        Directory.Move(old, next);
    }

    private Starry.Store.Workspace Connect(CancellationToken ct)
    {
        if (!store.TryHead(Branch, out _))
        {
            if (Branch != "history") throw new InvalidDataException("分叉的分支指针丢失。");
            store.Initialize(Branch, Root, ct);
        }
        try { return store.OpenWorkspace(Root); }
        catch (FileNotFoundException) { return store.Attach(Branch, Root, ct); }
    }
    private string Reference(string owner, GenerationId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return $"reference-{Branch}-{WorkspaceFiles.Hash(owner)}-{id.Value}";
    }

    // A timeline checkpoint is already reachable from its branch and workspace. Only durable external
    // owners request retention beyond the normal history window; their pins release independently.
    public void PinReference(string owner, string checkpoint)
    {
        var id = new GenerationId(checkpoint);
        var name = Reference(owner, id);
        if (!store.TryHead(name, out _)) store.CreateBranch(name, id);
    }
    public void ReleaseReference(string owner, string checkpoint)
    {
        var id = new GenerationId(checkpoint);
        var name = Reference(owner, id);
        if (store.TryHead(name, out _)) store.DeleteBranch(name, id);
    }
    private void Publish(Starry.Store.Workspace workspace, GenerationId expected, CancellationToken ct)
    {
        if (!store.Publish(workspace, Branch, expected, ct: ct).Published)
            throw new IOException("工作区检查点已被其他会话推进。");
    }
    public async Task<string> CheckpointAsync(CancellationToken ct)
    {
        using var lease = await WorkspaceFiles.LockAsync(LockPath, ct).ConfigureAwait(false);
        await DeferredRefsFork.BeforeAccess(Root, null, ct).ConfigureAwait(false);
        return RunWithUnreadableExclusion(ct, () =>
        {
            using var workspace = Connect(ct);
            var expected = store.Head(Branch);
            var checkpoint = workspace.Checkpoint(ct);
            Publish(workspace, expected, ct);
            return checkpoint.Id.Value;
        });
    }
    public async Task RestoreAsync(string id, CancellationToken ct)
    {
        using var lease = await WorkspaceFiles.LockAsync(LockPath, ct).ConfigureAwait(false);
        await DeferredRefsFork.BeforeAccess(Root, null, ct).ConfigureAwait(false);
        RunWithUnreadableExclusion(ct, () =>
        {
            using var workspace = Connect(ct);
            var expected = store.Head(Branch);
            var previous = LastProtectionCheckpoint;
            // Store.Restore itself pins the newly captured undo before touching files. Keep that protection
            // until another restore has durably replaced it; releasing it never drops named references.
            LastProtectionCheckpoint = workspace.Restore(new(id), ct).Id.Value;
            Publish(workspace, expected, ct);
            if (previous != null && previous != LastProtectionCheckpoint) store.Unpin(new(previous));
            return 0;
        });
    }

    /// <summary>
    /// 工作区若包含无读权限的测试沙箱目录（如 AppContainer 临时目录）或短暂独占锁定文件，
    /// 仅跳过严格位于工作区内的非链接子路径后重试，不让单个不可读目录长期废掉整条检查点时间线。
    /// 持久 ACL 拒绝记入实例排除集以保持后续增量扫描；瞬时共享锁仅在本次拍照跳过，解锁后自动恢复跟踪。
    /// </summary>
    private T RunWithUnreadableExclusion<T>(CancellationToken ct, Func<T> action)
    {
        const int maxPerCallSkips = 32;
        const int maxPersistentExclusions = 64;
        var hadTransient = false;
        var skippedInCall = 0;
        transientExcluded = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return action();
                }
                catch (Exception ex) when (skippedInCall < maxPerCallSkips &&
                                           UnreadableWorkspacePaths.TryExtract(ex, Root, out var unreadable, out var isTransientLock))
                {
                    bool added;
                    if (isTransientLock)
                    {
                        added = (transientExcluded ??= new(WorkspaceFiles.Comparer)).Add(unreadable);
                        hadTransient |= added;
                    }
                    else if (excludedUnreadable.Count < maxPersistentExclusions)
                    {
                        added = excludedUnreadable.Add(unreadable);
                    }
                    else
                    {
                        added = false;
                    }
                    if (!added) throw;
                    skippedInCall++;
                    store = OpenStore();
                }
            }
        }
        finally
        {
            transientExcluded = null;
            if (hadTransient) store = OpenStore();
        }
    }
    public async Task<string> DiffAsync(string from, string to, CancellationToken ct)
    {
        using var lease = await WorkspaceFiles.LockAsync(LockPath, ct).ConfigureAwait(false);
        await DeferredRefsFork.BeforeAccess(Root, null, ct).ConfigureAwait(false);
        using var workspace = Connect(ct);
        var lines = new StringBuilder();
        foreach (var change in workspace.Diff(new(from), new(to)))
        {
            ct.ThrowIfCancellationRequested();
            lines.Append(change.Before == null ? 'A' : change.After == null ? 'D' : 'M').Append('\t').AppendLine(change.RelativePath);
        }
        return lines.ToString();
    }
    public RefsDaemonAdapter OpenDaemonAdapter(string? pipeName = null, int connectTimeoutMs = 2000) =>
        RefsDaemonAdapter.Open(StorePath, Branch, pipeName, connectTimeoutMs, Root);

    internal async Task<int> CompareShadowAsync(ShadowGitHistory shadow, string gitId, string refsId, CancellationToken ct)
    {
        var expected = new Dictionary<string, (string Mode, string Oid)>(WorkspaceFiles.Comparer);
        var bytes = await WorkspaceGit.Run(shadow.Repository, Root, ["ls-tree", "-rz", "--full-tree", WorkspaceGit.Oid(gitId)], ct);
        foreach (var record in Encoding.UTF8.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = record.IndexOf('\t');
            var parts = record[..tab].Split(' ');
            expected.Add(record[(tab + 1)..], (parts[0], WorkspaceGit.Oid(parts[2])));
        }
        // Git blob IDs cover a small framing header and the raw bytes. VisitFilesBatch uses Windows IOCP QD=64
        // cold batch reads and authenticates Store v3 payloads (flat SHA-256 < 1 MiB, Merkle root >= 1 MiB).
        int differences = 0;
        using var hash = IncrementalHash.CreateHash(gitId.Length == 64 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        void CompareBytes(TreeEntry entry, ReadOnlySpan<byte> content)
        {
            ct.ThrowIfCancellationRequested();
            var path = entry.RelativePath.Replace(Path.DirectorySeparatorChar, '/');
            if (!expected.Remove(path, out var git) || (entry.Kind != EntryKind.File) != (git.Mode == "120000"))
            { differences++; return; }
            hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {content.Length}\0")));
            hash.AppendData(content);
            if (!git.Oid.Equals(Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase)) differences++;
        }
        store.VisitFilesBatch(new(refsId), CompareBytes, entry => !entry.SnapshotOnly,
            new BatchReadOptions { QueueDepth = 64 }, verifyContents: true, ct);
        foreach (var link in store.Manifest(new(refsId)).Entries.Where(e => e.LinkTarget != null && !e.SnapshotOnly))
        {
            string target = link.InternalAbsolute ? Path.GetFullPath(link.LinkTarget!, Root) : link.LinkTarget!;
            CompareBytes(link, Encoding.UTF8.GetBytes(target));
        }
        return differences + expected.Count;
    }
}
