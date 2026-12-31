using Fumo.Kernel;

namespace FuFuCode.Core;

public sealed partial class PersistentSessionManager
{
    // Launching through SessionHub must continue to acquire the same identity, policy, scheduler and
    // billing hooks as a normal member. This ambient value is consumed only by the creation it wraps.
    private readonly AsyncLocal<NativeFork?> _pendingFork = new();

    public sealed class NativeFork
    {
        internal string ProjectId { get; }
        internal string Parent { get; }
        internal IReadOnlyList<KernelEvent> Prefix { get; }
        public long Through => Prefix[^1].Sequence;
        internal NativeFork(string projectId, string parent, IReadOnlyList<KernelEvent> prefix) =>
            (ProjectId, Parent, Prefix) = (projectId, parent, prefix);
    }

    public static NativeFork SealTrajectory(PersistentSession source, WorkspaceTrial point)
    {
        if (source.Chat is not Backend.NativeCSharpChatSession { KernelEvents: KernelEventLog log } chat ||
            chat.WorkspaceTimeline?.CheckpointHistory is not { } history)
            throw new NotSupportedException("未启用原生轨迹。");
        var prefix = log.ReadRange(1, point.Sequence);
        if (prefix.LastOrDefault() is not { Kind: "try-point" } cursor || cursor.Sequence != point.Sequence ||
            cursor.Checkpoint != point.Generation || history.Project.Store.GetStateId(new(point.Generation)).Value != point.StateId)
            throw new InvalidDataException("探索起点与宿主见证的工作区状态不匹配。");
        return new(source.Project.Id, source.Session.Id, prefix);
    }

    public async Task<T> ForkNativeAsync<T>(NativeFork fork, Func<Task<T>> create)
    {
        var prior = _pendingFork.Value;
        _pendingFork.Value = fork;
        try { return await create().ConfigureAwait(false); }
        finally { _pendingFork.Value = prior; }
    }

    private void SeedTrajectory(ProjectRecord project, SessionRecord child, NativeFork fork, CancellationToken ct)
    {
        if (project.Id != fork.ProjectId || child.ProjectId != project.Id || fork.Parent == child.Id)
            throw new InvalidOperationException("不能跨项目或原地复制轨迹。");
        var file = NativeSessionFactory.SessionFilePath(_layout, project.Id, child.Id);
        var log = new KernelEventLog { CurrentGenerationOnly = true };
        log.Bind(file);
        if (log.Count != 0) throw new InvalidOperationException("目标会话已有事件。");
        foreach (var e in fork.Prefix)
        {
            ct.ThrowIfCancellationRequested();
            // Preserve source sequence numbers, checkpoint reachability and observations. Do not
            // duplicate an active approval, inbound queue, authority, provider bill or suspension.
            var inherit = e.Kind is "message" or "generation" or "result" or "executed" or "before" or "checkpoint"
                or "baseline" or "restored" or "try-selected" or "resumed" or "round-checkpoint";
            var row = inherit ? e with
            {
                Carry = null, Frame = null, Agent = null, Inbound = null, ConsumedInboundId = null, Selection = null,
                Message = e.Message is { } message ? message with { Usage = null } : null,
                View = e.View?.Select(m => m with { Usage = null }).ToArray(),
                Usage = null, Cost = null, Payload = null
            } : new KernelEvent("fork-source", Detail: e.Kind, ExternalEffects: e.ExternalEffects)
            {
                Generation = e.Generation, Timestamp = e.Timestamp, Checkpoint = e.Checkpoint
            };
            log.Append(row with { Inherited = true });
        }
        var current = new ContextRenderer().Render(fork.Prefix);
        var complete = NativeHistoryGroups.Enumerate(current).TakeWhile(g => g.Complete).LastOrDefault();
        // A fork taken inside workspace(try) must not ask the child to repeat its parent's pending call.
        var view = current.Take(complete.End).Where(m => m.Role != PureAgentRole.System)
            .Select(message => message with { Usage = null }).ToArray();
        log.Append(new("generation", Detail: "fork")
        {
            Generation = log.CurrentGeneration + 1, Checkpoint = fork.Prefix[^1].Checkpoint, View = view,
            Refs = [fork.Through]
        });
        log.Append(new("fork", Detail: $"{fork.Parent}:{fork.Through}") { Refs = [fork.Through] });
        _metadata.UpdateSessionFile(child.Id, file);
    }
}
