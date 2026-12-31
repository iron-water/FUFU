using Starry;
using Starry.Store;

namespace Fumo;

public abstract partial class WorkspaceBranch
{
    public virtual ProjectStore Project => throw new NotSupportedException("该后端没有项目存储。");

    private sealed class StoreBranch(ProjectStore project, string branch) : WorkspaceBranch(project.Store.Root, branch, 32)
    {
        public override ProjectStore Project => project;
        private SnapshotStore Store => project.Store;
        public override string Backend => CheckpointBackends.Refs;
        public override string Head => Store.Head(Branch).Value;
        public override RefsDaemonAdapter OpenDaemonAdapter(string? pipeName = null, int connectTimeoutMs = 2000) =>
            RefsDaemonAdapter.Open(Location, Branch, pipeName, connectTimeoutMs);
        internal override WorkspaceBranch OpenBranch(string name, string? checkpoint)
        {
            if (checkpoint != null) AddReference(name, checkpoint);
            else if (!Store.TryHead(name, out _)) throw new InvalidDataException("嵌套工作区分支已丢失。");
            return new StoreBranch(project, name);
        }
        public override bool SupportsLogicalFork => true;
        public override Lease ForkLogical(string memberId, CancellationToken ct = default) =>
            LogicalLease.Open(project, MemberRoot(memberId), Branch, new GenerationId(Head), ct);
        public override Lease Resume(string memberId) => LogicalLease.Open(project, MemberRoot(memberId), Branch, null, default);

        internal override Lease Create(string root, string generation, bool deferred, CancellationToken ct)
        {
            if (WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(root), views))
                return LogicalLease.Open(project, root, Branch, new GenerationId(generation), ct);
            // Only the host's Git export staging area requires a physical snapshot.
            return new StoreLease(Store.Fork(new GenerationId(generation), root, ct));
        }

        internal override void VerifyRetired()
        {
            if (Store.ListBranches().Any(b => b.Error != null || b.Name.StartsWith(LogicalLease.Prefix(Branch), StringComparison.Ordinal)))
                throw new IOException("仍有未释放或无法验证的成员状态。");
        }
        public override Merge PlanMerge(string ours, string theirs) => Conflicts(Store.Compose(new(ours), [new(theirs)]));
        internal override Publication Advance(Lease member, string expected, CancellationToken ct)
        {
            var reviewed = member.Current;
            var merge = Store.Compose(new(expected), [new(reviewed)], ct);
            var plan = Conflicts(merge);
            if (plan.HasConflicts || merge.Head is not { } next) return new(false, Head, plan);
            if (!Store.TryUpdateRef(new(Branch), new(expected), next, ct)) return new(false, Head);
            try { member.MarkAccepted(reviewed); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            { return new(true, next.Value, plan, error.Message); }
            return new(true, next.Value, plan);
        }
        internal override bool ValidId(string generation) => Guid.TryParseExact(generation, "N", out var id) && id.ToString("N") == generation;
        internal override void AddReference(string name, string generation)
        {
            if (!Store.TryUpdateRef(new(name), null, new(generation)) && Store.Head(name).Value != generation)
                throw new InvalidDataException("工作区引用的版本不匹配。");
        }
        internal override void RemoveReference(string name, string generation)
        {
            if (!Store.TryUpdateRef(new(name), new(generation), null) && Store.TryHead(name, out _))
                throw new IOException("工作区引用已改变，未释放。");
        }
        public override void CollectGarbage(CancellationToken ct = default) => Store.CollectGarbage(new() { KeepLast = 32 }, ct);
        internal override IEnumerable<string> ChangedPaths(string from, string to, CancellationToken ct)
        {
            foreach (var change in Store.Manifest(new(from)).Compare(Store.Manifest(new(to))))
            {
                ct.ThrowIfCancellationRequested();
                if (change.Before?.Kind is not (null or EntryKind.Directory or EntryKind.File) ||
                    change.After?.Kind is not (null or EntryKind.Directory or EntryKind.File))
                    throw new NotSupportedException("导出不支持链接变更：" + change.RelativePath);
                if (change.Before?.Kind == EntryKind.File || change.After?.Kind == EntryKind.File)
                    yield return change.RelativePath.Replace(Path.DirectorySeparatorChar, '/');
            }
        }
    }

    private static Merge Conflicts(StateComposeResult result) => result.Status == ComposeStatus.BaseUnknown
        ? throw new InvalidDataException("无法确定共同起点。") : new(result.Conflicts.Select(c => c.Path).ToArray());

    private sealed class StoreLease(Workspace workspace) : Lease
    {
        public override string Root => workspace.Root;
        public override string Base => workspace.Base.Value;
        public override string Current => workspace.Current.Value;
        public override string Checkpoint(CancellationToken ct = default) => throw new NotSupportedException();
        public override Merge RefreshFrom(string newer, CancellationToken ct = default) => throw new NotSupportedException();
        public override void Destroy() => workspace.Destroy();
        public override void Dispose() => workspace.Dispose();
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) => new(Root);
    }
}
