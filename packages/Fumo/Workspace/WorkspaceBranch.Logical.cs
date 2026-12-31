using Starry.Store;

namespace Fumo;

public abstract partial class WorkspaceBranch
{
    // A short lease serializes logical tool calls. A command borrows a separate execution lease and
    // releases this handle before launching so detached processes never block reads or later edits.
    internal sealed class LogicalLease : Lease
    {
        private readonly FileStream reservation;
        private readonly LogicalWorkspace session;
        private readonly string start;
        private string basis;
        private WorkspaceExecution? batch;
        public override ProjectStore Project { get; }
        public override string Root { get; }
        public override string Base => basis;
        public override string Current => session.Head.Value;
        public override bool IsLogical => reservation.CanRead;
        internal override LogicalWorkspace? Logical => IsLogical ? session : null;
        internal override SnapshotStore BackingStore => Project.Store;
        internal override WorkspaceExecution? Execution => batch;
        internal static string Prefix(string branch) => "view/" + WorkspaceFiles.Hash(branch) + "/";
        // The project store and branch already scope the member ID. Absolute lock paths
        // change on project relocation and must not be part of a durable state reference.
        internal static string Name(string root, string branch) =>
            Prefix(branch) + WorkspaceFiles.Hash(Path.GetFileName(WorkspaceFiles.Key(root)));

        private LogicalLease(ProjectStore project, string root, FileStream handle, LogicalWorkspace session, string start, string basis)
        {
            Project = project;
            Root = root;
            reservation = handle;
            this.session = session;
            this.start = start;
            this.basis = basis;
        }

        internal static LogicalLease Open(ProjectStore project, string root, string branch, GenerationId? create, CancellationToken ct,
            string? logicalRoot = null)
        {
            ct.ThrowIfCancellationRequested();
            var store = project.Store;
            var source = Name(root, branch);
            var start = source + "/base";
            var file = root + ".lease";
            WorkspaceFiles.NoLinks(file);
            if (Path.Exists(root)) throw new IOException("逻辑工作区的占位路径已被占用。");
            var handle = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None);
            try
            {
                if (create is { } generation)
                {
                    if (!store.TryUpdateRef(new(start), null, generation, ct)) throw new IOException("成员工作区已存在。");
                    try
                    {
                        if (!store.TryUpdateRef(new(source), null, generation, ct)) throw new IOException("成员状态已存在。");
                    }
                    catch { store.TryUpdateRef(new(start), generation, null); throw; }
                }
                if (!store.TryHead(start, out var initial) || !store.TryHead(source, out _))
                    throw new InvalidDataException("成员工作区绑定已丢失。");
                return new(project, logicalRoot ?? root, handle, store.OpenLogicalWorkspace(source), start, initial.Value);
            }
            catch { handle.Dispose(); throw; }
        }

        public override void SetCurrent(string generation, CancellationToken ct = default)
        {
            CheckOpen();
            var next = new GenerationId(generation);
            if (!Project.Store.TryUpdateRef(new(session.Branch), session.Head, next, ct)) throw new IOException("成员状态已推进。");
            session.Refresh();
            batch?.FollowChanges();
            WorkspaceExecution.Follow(Root, next, branch: session.Branch);
        }
        public override void MarkAccepted(string generation)
        {
            CheckOpen();
            if (!Project.Store.TryUpdateRef(new(start), new(basis), new(generation))) throw new IOException("成员起点已推进。");
            basis = generation;
        }
        public override Merge RefreshFrom(string newer, CancellationToken ct = default)
        {
            CheckOpen();
            var merged = Project.Store.Compose(session.Head, [new(newer)], ct);
            var plan = Conflicts(merged);
            if (merged.Head is { } head && !plan.HasConflicts) SetCurrent(head.Value, ct);
            return plan;
        }
        public override ValueTask<WorkspaceExecution> BorrowAsync(CancellationToken ct = default)
        {
            CheckOpen();
            return WorkspaceExecution.BorrowAsync(Project, session.Branch, Root, session.Head, ct);
        }
        public override string Checkpoint(CancellationToken ct = default)
        {
            CheckOpen();
            ct.ThrowIfCancellationRequested();
            batch?.Capture();
            return session.Refresh().Value;
        }
        private void CheckOpen() => ObjectDisposedException.ThrowIf(!reservation.CanRead, this);
        public override void Destroy()
        {
            CheckOpen();
            CloseBatch();
            if (WorkspaceExecution.Active(Project, session.Branch)) throw new IOException("成员仍有运行中的命令。");
            if (!Project.Store.TryUpdateRef(new(session.Branch), session.Refresh(), null) ||
                !Project.Store.TryUpdateRef(new(start), new(basis), null)) throw new IOException("成员状态发生变化，停止回收。");
            Dispose();
        }
        private void CloseBatch()
        {
            var running = Interlocked.Exchange(ref batch, null);
            running?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        public override void Dispose()
        {
            if (!reservation.CanRead) return;
            try { CloseBatch(); }
            finally { session.Dispose(); reservation.Dispose(); }
        }
        public override async Task EnsureMaterializedAsync(string path, CancellationToken ct = default) =>
            _ = await GetExecutionRootAsync(ct).ConfigureAwait(false);
        public override async ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
        {
            CheckOpen();
            batch ??= await BorrowAsync(ct).ConfigureAwait(false);
            return batch.Root;
        }
    }
}
