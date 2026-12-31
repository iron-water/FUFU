using Fumo.Kernel;
namespace Fumo;

/// <summary>A durable, isolated collaboration branch. No caller needs a Store type to reopen a shadow branch.</summary>
public abstract partial class WorkspaceBranch
{
    public sealed record Merge(IReadOnlyList<string> Conflicts)
    {
        public bool HasConflicts => Conflicts.Count != 0;
    }
    public sealed record Publication(bool Published, string Head, Merge? Plan = null, string? WorkspaceUpdateError = null);

    public abstract class Lease : IDisposable
    {
        public virtual ProjectStore Project => throw new NotSupportedException();
        public virtual void SetCurrent(string generation, CancellationToken ct = default) => throw new NotSupportedException();
        public virtual void MarkAccepted(string generation) => throw new NotSupportedException();
        public virtual ValueTask<WorkspaceExecution> BorrowAsync(CancellationToken ct = default) => throw new NotSupportedException();
        internal virtual WorkspaceExecution? Execution => null;
        public abstract string Root { get; }
        public abstract string Base { get; }
        public abstract string Current { get; }
        public virtual bool IsLogical => false;
        internal virtual Starry.Store.LogicalWorkspace? Logical => null;
        internal virtual Starry.Store.SnapshotStore? BackingStore => null;
        public abstract string Checkpoint(CancellationToken ct = default);
        public abstract Merge RefreshFrom(string newer, CancellationToken ct = default);
        public abstract void Destroy();
        public abstract void Dispose();
        public abstract Task EnsureMaterializedAsync(string path, CancellationToken ct = default);
        public abstract ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default);
    }

    internal string Location { get; }
    private readonly string views;
    public string Branch { get; }
    public abstract string Backend { get; }
    public abstract string Head { get; }

    private readonly int keyLength;
    private protected WorkspaceBranch(string location, string branch, int keyLength = 64)
    {
        Location = location;
        Branch = branch;
        this.keyLength = keyLength;
        views = Path.Combine(location + ".views", WorkspaceFiles.Hash(branch)[..keyLength]);
        WorkspaceFiles.NoLinks(views);
        Directory.CreateDirectory(views);
    }

    // Keep the same names as the original Store-only adapter, including the path case fold on Windows.
    private static string Key(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return WorkspaceFiles.Hash(id);
    }

    public static WorkspaceBranch Open(string storage, string project, string teamId, CancellationToken ct = default,
        bool initialize = true, bool storeAvailable = true)
    {
        ct.ThrowIfCancellationRequested();
        var source = WorkspaceFiles.Full(project);
        var parent = WorkspaceFiles.Full(storage);
        if (WorkspaceFiles.Within(parent, source) || WorkspaceFiles.Within(source, parent))
            throw new IOException("工作区存储与源项目不能重叠。");
        WorkspaceFiles.NoLinks(parent);
        var branch = "team-" + Key(teamId);
        var storePath = CheckpointBackends.StorePathFor(source, parent);
        if (storeAvailable)
        {
            if (!initialize && !File.Exists(Path.Combine(storePath, "format"))) throw new InvalidDataException("项目库不存在。");
            var projectStore = ProjectStore.Open(source, parent, ct);
            using var guard = WorkspaceFiles.LockAsync(storePath + ".team.lock", ct).GetAwaiter().GetResult();
            var workspace = new StoreBranch(projectStore, branch);
            if (!projectStore.Store.TryHead(branch, out _))
            {
                if (!initialize) throw new InvalidDataException("团队状态不存在。");
                var git = TryGitTarget(source, ct);
                var generation = projectStore.Collect(ct);
                if (!projectStore.Store.TryUpdateRef(new(branch), null, generation, ct)) throw new IOException("团队引用已建立。");
                if (git != null) workspace.BindExport(git, generation.Value);
            }
            return workspace;
        }
        var location = Path.Combine(parent, Key(Key(WorkspaceFiles.Key(source)) + branch));
        WorkspaceFiles.NoLinks(location);
        using var creation = initialize ? WorkspaceFiles.LockAsync(location + ".init.lock", ct).GetAwaiter().GetResult() : null;
        var refs = File.Exists(Path.Combine(location, "format"));
        var shadow = File.Exists(Path.Combine(location, "shadow-format"));
        if (refs && shadow) throw new InvalidDataException("工作区存储格式不唯一。");
        var fresh = !refs && !shadow;
        if (fresh && (!initialize || Path.Exists(location) || Directory.Exists(location + ".views")))
            throw new InvalidDataException("团队工作区存储已丢失或不完整，拒绝重新建立基线。");
        if (fresh)
        {
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
            WorkspaceFiles.NoLinks(source);
        }
        // An absent optional component can change the choice only before the first capture. Never mask
        // cancellation, damaged metadata, policy violations or a failed snapshot by taking a second baseline.
        var target = fresh ? TryGitTarget(source, ct) : null;
        if (refs) throw new NotSupportedException("不能使用影子 Git 打开已有的分代工作区。");
        var result = ShadowBranch.OpenShadow(location, branch, fresh ? source : null, ct);
        if (target != null) result.BindExport(target, result.Head);
        return result;
    }

    private string ChildName(string id) => "child-" + Key(Branch + Key(id));
    public WorkspaceBranch Child(string id, string checkpoint) => OpenBranch(ChildName(id), checkpoint);
    public WorkspaceBranch OpenChild(string id) => OpenBranch(ChildName(id), null);
    internal abstract WorkspaceBranch OpenBranch(string name, string? checkpoint);
    public void RetireChild()
    {
        if (!Branch.StartsWith("child-", StringComparison.Ordinal)) throw new InvalidOperationException("不得回收根分支。");
        RemoveReference(Branch, Head);
    }

    public string MemberRoot(string memberId)
    {
        var path = Path.Combine(views, Key(memberId)[..keyLength]);
        WorkspaceFiles.NoLinks(path);
        return path;
    }
    public Lease Fork(string memberId, bool deferred = false, CancellationToken ct = default) =>
        Create(MemberRoot(memberId), Head, deferred, ct);
    public virtual bool SupportsLogicalFork => false;
    public virtual Lease ForkLogical(string memberId, CancellationToken ct = default) =>
        throw new NotSupportedException("当前工作区后端不支持逻辑租约。");
    public virtual RefsDaemonAdapter OpenDaemonAdapter(string? pipeName = null, int connectTimeoutMs = 2000) =>
        throw new NotSupportedException("当前工作区后端不支持 Starry.Daemon 适配器。");
    internal abstract Lease Create(string root, string generation, bool deferred, CancellationToken ct);
    public abstract Lease Resume(string memberId);
    public Publication Publish(Lease member, string expected, CancellationToken ct = default)
    {
        if (!WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(member.Root), views))
            throw new ArgumentException("Foreign team workspace.", nameof(member));
        return Advance(member, expected, ct);
    }
    internal abstract Publication Advance(Lease member, string expected, CancellationToken ct);
    public abstract Merge PlanMerge(string ours, string theirs);

    // A branch per owner, not a global Pin bit: releasing one reference cannot unpin another.
    private string Reference(string entryId, string generation) => $"board-{Branch}-{Key(entryId)}-{generation}";
    internal abstract bool ValidId(string generation);
    internal abstract void AddReference(string name, string generation);
    internal abstract void RemoveReference(string name, string generation);
    public bool TryPinReference(string entryId, string generation)
    {
        if (!ValidId(generation)) return false;
        try { AddReference(Reference(entryId, generation), generation); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (KeyNotFoundException) { return false; }
    }
    public void ReleaseReference(string entryId, string generation)
    {
        if (ValidId(generation)) RemoveReference(Reference(entryId, generation), generation);
    }
    public abstract void CollectGarbage(CancellationToken ct = default);
    internal virtual void VerifyRetired() { }

    /// <summary>Only after durable team deletion, with all member sessions unloaded and views retired.</summary>
    public void RetireStorage()
    {
        if (!Branch.StartsWith("team-", StringComparison.Ordinal)) throw new InvalidOperationException("不能从子分支删除存储。");
        if (Backend == CheckpointBackends.Refs)
        {
            using var teamLock = WorkspaceFiles.LockAsync(Location + ".team.lock", default).GetAwaiter().GetResult();
            VerifyRetired();
            RemoveReference(Branch, Head);
            foreach (var item in Project.Store.ListBranches().Where(b => b.Name.StartsWith("published-" + Branch + "-", StringComparison.Ordinal) ||
                b.Name.StartsWith("export-" + Branch + "-", StringComparison.Ordinal))) RemoveReference(item.Name, item.Head.Value);
            File.Delete(ExportFile);
            return;
        }
        using var guard = WorkspaceFiles.LockAsync(Location + ".init.lock", default).GetAwaiter().GetResult();
        WorkspaceFiles.NoLinks(Location);
        var parent = Location + ".views";
        WorkspaceFiles.NoLinks(parent);
        _ = Head; // verify the binding before deleting a private store
        VerifyRetired();
        foreach (var branch in Directory.EnumerateDirectories(parent))
        {
            WorkspaceFiles.NoLinks(branch);
            if (Path.GetFileName(branch).Length != keyLength || !Path.GetFileName(branch).All(char.IsAsciiHexDigit) ||
                Directory.EnumerateDirectories(branch).Any() || Directory.EnumerateFiles(branch).Any(file => !file.EndsWith(".lease", StringComparison.Ordinal)))
                throw new IOException("仍有未释放或未识别的成员目录，保留工作区。");
        }
        if (Directory.EnumerateFiles(parent).Any(path => !path.EndsWith(".lease", StringComparison.Ordinal)))
            throw new IOException("工作区仍有未识别的视图文件，保留工作区。");
        WorkspaceFiles.DeleteTree(parent);
        WorkspaceFiles.DeleteTree(Location);
        File.Delete(ExportFile);
    }
}
