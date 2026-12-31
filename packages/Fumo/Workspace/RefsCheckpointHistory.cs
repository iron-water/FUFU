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
    public ProjectStore Project { get; }
    private SnapshotStore store => Project.Store;
    public Func<WorkspaceBranch.Lease>? LogicalLeaseFactory { get; }
    public string Root { get; }
    public string StorePath { get; }
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Fork |
        (LogicalLeaseFactory == null ? 0 : WorkspaceCaps.Restore);
    private const string Chat = "chat";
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
        this.workspaces = workspaces ?? new WorkspaceService(dataRoot);
        var view = this.workspaces.Lookup(Root);
        var source = view?.HistoryStoreKey != null ? view.Repository : Root;
        if (ShadowGitHistory.DiagnoseRoot(source, dataRoot) is { } reason) throw new ArgumentException(reason);
        WorkspaceFiles.NoLinks(Root);
        StorePath = view?.HistoryStoreKey != null ? SharedStore(dataRoot, view) : StorePathFor(Root, dataRoot);
        if (requiredCheckpoint != null && !File.Exists(Path.Combine(StorePath, "format")))
            throw new InvalidDataException("此会话没有对应的 Starry 历史库。旧版检查点保留在原库，请用原版本访问。");
        limits ??= ShadowCheckpointLimits.Unlimited;
        limits.Validate();
        this.limits = limits;
        if (!WorkspaceFiles.Comparer.Equals(StorePath, StorePathFor(source, dataRoot))) throw new InvalidDataException("项目库绑定不匹配。");
        Project = ProjectStore.Open(source, dataRoot, limits, default);
        if (view?.HistoryStoreKey != null)
        {
            Branch = WorkspaceBranch.LogicalLease.Name(Root, Chat);
            LogicalLeaseFactory = () => WorkspaceBranch.LogicalLease.Open(Project, Root, Chat, null, default);
            _ = store.Head(Branch);
        }
        if (requiredCheckpoint != null) _ = store.GetCommitMetadata(new GenerationId(requiredCheckpoint));
    }

    public RefsCheckpointHistory(Func<WorkspaceBranch.Lease> factory, WorkspaceService workspaces)
    {
        using var lease = factory();
        Project = lease.Project;
        StorePath = Project.Store.Root;
        Root = lease.Root;
        Branch = lease.Logical!.Branch;
        LogicalLeaseFactory = factory;
        this.workspaces = workspaces;
        limits = ShadowCheckpointLimits.Unlimited;
    }

    public async Task<IWorkspaceView> ForkAsync(WorkspaceRequest request, string checkpoint, CancellationToken ct)
    {
        var pool = workspaces.Pool;
        var id = new GenerationId(checkpoint);
        string view = Path.Combine(pool.Views, WorkspaceFiles.Id());
        var meta = WorkspaceService.Metadata(view);
        var identity = new WorkspaceIdentity(Project.ProjectRoot, request.ProjectId, checkpoint, null, view);
        var record = new WorkspaceRecord(identity, "chat", "snapshot", Project.ProjectRoot, StorePath, new(Path.Combine(view, ".git")), [], true)
            { HistoryStoreKey = Path.GetFileName(StorePath) };
        using var reservation = await pool.Enter(ct).ConfigureAwait(false);
        if (Path.Exists(view) || Path.Exists(meta)) throw new IOException("分叉名称已存在。");
        using var fork = WorkspaceBranch.LogicalLease.Open(Project, view, Chat, id, ct);
        try { WorkspaceFiles.Save(meta, record); return new WorkspaceView(workspaces, record); }
        catch { fork.Destroy(); throw; }
    }

    internal static Task RemoveForkAsync(WorkspacePool pool, WorkspaceRecord record)
    {
        var path = SharedStore(pool.DataRoot, record);
        if (!WorkspaceFiles.Comparer.Equals(path, StorePathFor(record.Repository, pool.DataRoot))) throw new InvalidDataException("分叉绑定无效。");
        using var lease = WorkspaceBranch.LogicalLease.Open(ProjectStore.Open(record.Repository, pool.DataRoot),
            record.Identity.ViewRoot, Chat, null, default);
        lease.Destroy();
        return Task.CompletedTask;
    }

    internal static void MoveStore(string before, string after, string data)
    {
        var old = StorePathFor(before, data);
        if (!Directory.Exists(old)) return;
        var next = StorePathFor(after, data);
        WorkspaceFiles.NoLinks(old);
        WorkspaceFiles.NoLinks(next);
        using var lease = new FileStream(old + ".user.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SnapshotStore.Open(old).ForgetWorkspace(before);
        ProjectStore.Forget(old);
        Directory.Move(old, next);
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
    public Task<string> CheckpointAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(LogicalLeaseFactory == null ? Project.Collect(limits, ct).Value : store.Head(Branch).Value);
    }

    public Task RestoreAsync(string id, CancellationToken ct)
    {
        if (LogicalLeaseFactory == null) throw new NotSupportedException("用户目录仅采集状态。请在分叉会话中还原。");
        using var lease = LogicalLeaseFactory();
        var prior = lease.Current;
        PinReference("undo", prior);
        lease.SetCurrent(id, ct);
        if (LastProtectionCheckpoint is { } previous && previous != prior) ReleaseReference("undo", previous);
        LastProtectionCheckpoint = prior;
        return Task.CompletedTask;
    }

    public Task<string> DiffAsync(string from, string to, CancellationToken ct)
    {
        var lines = new StringBuilder();
        foreach (var change in store.Manifest(new(from)).Compare(store.Manifest(new(to))))
        {
            ct.ThrowIfCancellationRequested();
            lines.Append(change.Before == null ? 'A' : change.After == null ? 'D' : 'M').Append('\t').AppendLine(change.RelativePath);
        }
        return Task.FromResult(lines.ToString());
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
