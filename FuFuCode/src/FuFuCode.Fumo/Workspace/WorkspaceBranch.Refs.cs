#if FUFUREFS_STORE
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuCode.Core.Backend;

public abstract partial class WorkspaceBranch
{
    // Keep optional Store types out of the factory signature and the daemon's metadata.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WorkspaceBranch OpenStore(string location, string branch, string? source, CancellationToken ct)
    {
        HashSet<string>? excluded = null;
        SnapshotStore OpenWithPolicy() => SnapshotStore.Open(location, new()
        {
            PolicyVersion = "labmen-1",
            Policy = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                             (excluded != null && excluded.Contains(path))
                ? EntryPolicy.Exclude : EntryPolicy.Track
        });
        var store = OpenWithPolicy();
        if (source != null)
        {
            // Only a fresh, exclusively reserved location reaches this path. Do not strand a format
            // marker with no head after cancellation; existing stores are never repaired this way.
            // 源仓库可能残留无读权限的测试沙箱目录或独占锁定文件（如 AppContainer 临时目录）；
            // 仅在捕获到源内严格非链接子路径的访问/共享拒绝时跳过该路径重试建基，不放宽符号链接防线。
            const int maxExcludedUnreadable = 32;
            while (true)
            {
                try
                {
                    store.Initialize(branch, source, ct);
                    break;
                }
                catch (Exception ex) when ((excluded?.Count ?? 0) < maxExcludedUnreadable &&
                                           TryExtractUnreadableSourceChild(ex, source, out var unreadable) &&
                                           (excluded ??= new HashSet<string>(WorkspaceFiles.Comparer)).Add(unreadable))
                {
                    WorkspaceFiles.DeleteTree(location);
                    store = OpenWithPolicy();
                }
                catch
                {
                    WorkspaceFiles.DeleteTree(location);
                    throw;
                }
            }
        }
        else if (!store.TryHead(branch, out _)) throw new InvalidDataException("团队工作区分支已丢失。");
        // CreateProcessW limits the working directory even with long-path IO enabled. Keep the
        // storage ID intact, and use the shadow adapter's 128-bit view keys for new Windows teams.
        // Reopened teams (including all nested branches) retain their original directory layout.
        var shortRoot = Path.Combine(location + ".views", WorkspaceFiles.Hash(branch)[..32]);
        var shortKeys = source != null ? OperatingSystem.IsWindows() : Directory.Exists(shortRoot);
        if (shortKeys && Directory.Exists(Path.Combine(location + ".views", WorkspaceFiles.Hash(branch))))
            throw new InvalidDataException("工作区视图布局不唯一。");
        return new StoreBranch(store, branch, shortKeys ? 32 : 64);
    }

    private static bool TryExtractUnreadableSourceChild(Exception ex, string source, out string relative)
    {
        relative = string.Empty;
        if (!IsAccessOrSharingError(ex)) return false;
        var root = WorkspaceFiles.Full(source);
        foreach (var candidate in EnumerateErrorPathCandidates(ex))
        {
            string full;
            try { full = WorkspaceFiles.Full(candidate); }
            catch { continue; }
            if (!WorkspaceFiles.Within(full, root) || WorkspaceFiles.Comparer.Equals(root, full))
                continue;
            try
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            catch (Exception attrEx) when (attrEx is IOException or UnauthorizedAccessException)
            {
                // 属性读取同样拒绝访问时放行跳过（FuFuReFS 已在权限判定前先拦截 reparse point）。
            }
            var rel = Path.GetRelativePath(root, full).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(rel) || rel == "." || rel.StartsWith("..", StringComparison.Ordinal))
                continue;
            relative = rel;
            return true;
        }
        return false;
    }

    private static bool IsAccessOrSharingError(Exception ex)
    {
        if (ex.Message.Contains("must not pass through links", StringComparison.OrdinalIgnoreCase))
            return false;
        if (ex is UnauthorizedAccessException) return true;
        if (ex is not IOException) return false;
        if (ex.InnerException is UnauthorizedAccessException) return true;
        if (ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 or 32 or 33 }) return true;
        return (ex.HResult & 0xFFFF) is 5 or 32 or 33;
    }

    private static IEnumerable<string> EnumerateErrorPathCandidates(Exception ex)
    {
        if (ExtractPathFromMessage(ex.InnerException?.Message) is { } innerPath) yield return innerPath;
        if (ExtractPathFromMessage(ex.Message) is { } directPath) yield return directPath;
    }

    private static string? ExtractPathFromMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var trimmed = message.Trim();
        var firstQuote = trimmed.IndexOf('\'');
        if (firstQuote >= 0)
        {
            var secondQuote = trimmed.IndexOf('\'', firstQuote + 1);
            if (secondQuote > firstQuote + 1)
                trimmed = trimmed[(firstQuote + 1)..secondQuote].Trim();
        }
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            trimmed = trimmed[4..];
        return Path.IsPathFullyQualified(trimmed) ? trimmed : null;
    }

    public WarmPool CreateWarmPool() => this is StoreBranch branch ? branch.CreatePool() :
        throw new NotSupportedException("影子 Git 不提供 Store 预热池。");

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IConflictWatch CreateStoreWatch(TimeSpan? rescanInterval)
    {
        var options = new ConflictWatchOptions { Ignore = path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase) };
        if (rescanInterval is { } interval) options = options with { RescanInterval = interval };
        return new StoreWatch(ConflictWatch.Open(options));
    }

    private sealed class StoreWatch(ConflictWatch watch) : IConflictWatch
    {
        public void Add(string root, string memberId) => watch.Add(root, memberId);
        public void Remove(string root) => watch.Remove(root);
        public void Resolve(string relativePath) => watch.Resolve(relativePath);
        public void Dispose() => watch.Dispose();
        public WatchPoll Poll(CancellationToken ct)
        {
            var poll = watch.Poll(ct);
            // Pending can gain participants without another fresh conflict for this path. Never
            // publish a raw fallback reason: filesystem exceptions may contain absolute root paths.
            return new(watch.Pending.Select(c => new PathConflict(c.RelativePath,
                c.Changes.Select(x => x.Workspace).Distinct(StringComparer.Ordinal).ToArray())).ToArray(),
                poll.Fallbacks.Select(f => new WatchFallback(f.Workspace, f.Recovered)).ToArray());
        }
    }

    private sealed partial class StoreBranch(SnapshotStore store, string branch, int viewKeyLength)
        : WorkspaceBranch(store.Root, branch, viewKeyLength)
    {
#if FUFUREFS_LOGICAL
        private SnapshotStore Store => store;
#endif
        internal WarmPool CreatePool() => new(store, Branch);
        public override string Backend => CheckpointBackends.Refs;
        public override string Head => store.Head(Branch).Value;
        internal override WorkspaceBranch OpenBranch(string name, string? checkpoint)
        {
            if (checkpoint != null) AddReference(name, checkpoint);
            else if (!store.TryHead(name, out _)) throw new InvalidDataException("嵌套工作区分支已丢失。");
            return new StoreBranch(store, name, keyLength);
        }

        internal override Lease Create(string root, string generation, bool deferred, CancellationToken ct)
        {
            var id = new GenerationId(generation);
#if FUFUREFS_LOGICAL
            // A member may already exist without a directory. Reserve its name across both fork
            // kinds; export staging lives outside views and never names a member.
            using var reservation = WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(root), views) ? AcquireLogical(root) : null;
            if (reservation != null && (store.TryHead(LogicalBranchName(root), out _) || store.TryHead(LogicalBaseName(root), out _)))
                throw new IOException("成员已有逻辑工作区绑定。");
#endif
#if FUFUREFS_DEFERRED
            if (deferred)
                return new StoreLease(store, store.ForkDeferred(id, root, new() { InitialPaths = [".gitignore", "AGENTS.md", ".fumo"] }, ct));
#endif
            return new StoreLease(store, store.Fork(id, root, ct));
        }
        public override Lease Resume(string memberId)
        {
#if FUFUREFS_LOGICAL
            if (ResumeLogical(memberId) is { } logical) return logical;
#endif
            return new StoreLease(store, store.OpenWorkspace(MemberRoot(memberId)));
        }

        private static Merge Conflicts(MergePlan plan) => new(plan.Changes.Where(c => c.Strategy == MergeStrategy.Conflict)
            .Select(c => c.RelativePath).ToArray());
        public override Merge PlanMerge(string ours, string theirs) => Conflicts(store.PlanMerge(new(ours), new(theirs), new()));
        internal override Publication Advance(Lease member, string expected, CancellationToken ct)
        {
#if FUFUREFS_LOGICAL
            if (member is LogicalLease logical) return logical.Publish(expected, ct);
#endif
            var result = store.Publish(((StoreLease)member).Workspace, Branch, new(expected), new MergeRules(), ct);
            return new(result.Published, result.Head.Value, result.Plan == null ? null : Conflicts(result.Plan), result.WorkspaceUpdateError);
        }
        internal override bool ValidId(string generation) => Guid.TryParseExact(generation, "N", out var id) && id.ToString("N") == generation;
        internal override void AddReference(string name, string generation)
        {
            if (!store.TryHead(name, out var current)) store.CreateBranch(name, new(generation));
            else if (current.Value != generation) throw new InvalidDataException("工作区引用的版本不匹配。");
        }
        internal override void RemoveReference(string name, string generation)
        {
            if (store.TryHead(name, out _) && !store.DeleteBranch(name, new(generation)))
                throw new IOException("工作区引用已改变，未释放。");
        }
        public override void CollectGarbage(CancellationToken ct = default) => store.CollectGarbage(new() { KeepLast = 32 }, ct);
        internal override IEnumerable<string> ChangedPaths(string from, string to, CancellationToken ct)
        {
            foreach (var change in store.Manifest(new(from)).Compare(store.Manifest(new(to))))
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

    internal sealed class StoreLease(SnapshotStore store, Workspace workspace) : Lease
    {
        internal Workspace Workspace { get; } = workspace;
        public override string Root => Workspace.Root;
        public override string Base => Workspace.Base.Value;
        public override string Current => Workspace.Current.Value;
        public override string Checkpoint(CancellationToken ct = default) => Workspace.Checkpoint(ct).Id.Value;
        public override Merge RefreshFrom(string newer, CancellationToken ct = default)
        {
            var target = new GenerationId(newer);
            var common = store.FindMergeBase(Workspace.Current, target, ct);
            if (common == Workspace.Base)
            {
                var result = Workspace.RefreshFrom(target, ct);
                // Refresh seals its own undo before applying. Once the binding is durable the undo is
                // already an ancestor; retain it under the ordinary policy rather than a permanent pin.
                store.Unpin(result.Previous);
                return new(result.Conflicts);
            }

            // A nested fork may have started *after* edits in the parent. RefreshFrom compares against
            // Workspace.Base, not that later fork point. Plan against the DAG instead, on a throwaway
            // branch: a child editing an inherited parent edit is not by itself a conflict.
            Workspace.Checkpoint(ct);
            if (common == target) return new([]);
            var name = "import-" + Guid.NewGuid().ToString("N");
            store.CreateBranch(name, target);
            try
            {
                var merge = store.Publish(Workspace, name, target, new MergeRules(), ct);
                if (!merge.Published)
                    return new(merge.Plan!.Changes.Where(c => c.Strategy == MergeStrategy.Conflict).Select(c => c.RelativePath).ToArray());
                if (Workspace.InspectChanges(ct).Changes.Count != 0) throw new IOException("合并期间上级工作区已改变。");
                var undo = Workspace.Restore(merge.Head, ct);
                store.Unpin(undo.Id);
                return new([]);
            }
            finally { store.DeleteBranch(name, store.Head(name)); }
        }
        public override void Destroy()
        {
            var destroyed = false;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Workspace.Destroy();
                        destroyed = true;
                        return;
                    }
                    catch (Exception ex) when (attempt < 5 &&
                        (ex is UnauthorizedAccessException || (ex is IOException and not DirectoryNotFoundException and not FileNotFoundException)) &&
                        Directory.Exists(Root))
                    {
                        Thread.Sleep(25 * (attempt + 1));
                    }
                }
            }
            finally
            {
                if (!destroyed) Dispose();
            }
        }
        public override void Dispose() => Workspace.Dispose();
#if FUFUREFS_DEFERRED
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) => Workspace.EnsureMaterializedAsync(path, ct);
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) => Workspace.GetExecutionRootAsync(ct);
#else
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return new(Root); }
#endif
    }
}
#endif
