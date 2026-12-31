namespace Fumo.Kernel;

/// <summary>主工作区热切换的持久化边界记录：原工作区检查点独立保留在原 Starry 库，新工作区开启独立轨迹段。</summary>
public sealed record WorkspaceSwitchRecord(string From, string To, bool KeepOldAsAdditional = false);

/// <summary>AI 或权限通道发起主工作区热切换的请求载荷。</summary>
public sealed record WorkspaceSwitchRequest(string PathOrAlias, bool KeepOldAsAdditional = false, bool HumanApproved = false);

/// <summary>宿主校验/受理主工作区热切换后的返回结果。</summary>
public sealed record WorkspaceSwitchOutcome(
    bool Success,
    string Message,
    string? PreviousWorkspace = null,
    string? NewWorkspace = null,
    bool PendingHandoff = false);

/// <summary>回合内工具请求热切换主工作区后的交接描述符（回合安全让出后由宿主完成重载并续跑）。</summary>
public sealed record WorkspaceSwitchHandoff(string TargetPath, bool KeepOldAsAdditional = false, string? PreviousPath = null);

/// <summary>The generation row contains both the replacement view and this durable cut in the trajectory.</summary>
public sealed record WorkspaceRewind(long TargetSequence, string StateId, string Reason,
    IReadOnlyList<string> ExternalEffects);

/// <summary>Only the host supplies the source cursor, generation and identity. Tasks are untrusted instructions.</summary>
public sealed record WorkspaceTrial(long Sequence, string Generation, string StateId, IReadOnlyList<string> Tasks,
    long? Tokens, string? BatchId, string? Winner);

public sealed record WorkspaceTrialResult(string Summary, string BatchId, string? Candidate = null,
    IReadOnlyList<Observation>? Observed = null);

public sealed partial class KernelEventLog
{
    public const string WorkspaceSwitchEventKind = "workspace-switch";

    /// <summary>仅保留属于目标工作区根路径的事件段（未发生过主工作区切换的日志直接原样返回，保持全兼容）。</summary>
    public static IReadOnlyList<KernelEvent> EventsForWorkspace(IEnumerable<KernelEvent> events, string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var list = events as IReadOnlyList<KernelEvent> ?? events.ToArray();
        if (list.Count == 0) return [];
        WorkspaceSwitchRecord? firstSwitch = null;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].WorkspaceSwitch is { } sw)
            {
                firstSwitch = sw;
                break;
            }
        }
        if (firstSwitch is null) return list;
        var target = PlatformFs.TrimEndSeparators(Path.GetFullPath(workspaceRoot));
        var active = PlatformFs.TrimEndSeparators(Path.GetFullPath(firstSwitch.From));
        var filtered = new List<KernelEvent>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (entry.WorkspaceSwitch is { } sw)
            {
                active = PlatformFs.TrimEndSeparators(Path.GetFullPath(sw.To));
                continue;
            }
            if (PlatformFs.PathComparer.Equals(active, target))
                filtered.Add(entry);
        }
        return filtered;
    }

    /// <summary>返回指定工作区在当前事件日志中的最近检查点；切到新项目时返回 null，避免误查旧项目 Starry 库。</summary>
    public string? LatestCheckpointForWorkspace(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        lock (_gate)
        {
            if (!_hasWorkspaceSwitch)
                return _events.LastOrDefault()?.Checkpoint;
        }
        var scoped = EventsForWorkspace(Read(), workspaceRoot);
        for (var i = scoped.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(scoped[i].Checkpoint))
                return scoped[i].Checkpoint;
        }
        return null;
    }

    // Process cuts in journal order. This also works on a suffix (e.g. observations since a proposal)
    // when the destination of a cut lies before the first entry supplied by the caller.
    public static IReadOnlyList<KernelEvent> ActiveTrajectory(IEnumerable<KernelEvent> events)
    {
        List<KernelEvent> active = [];
        foreach (var entry in events)
        {
            if (entry.Rewind is { } cut)
            {
                if (cut.TargetSequence < 1 || cut.TargetSequence >= entry.Sequence)
                    throw new InvalidDataException("回退事件的目标序号无效。");
                while (active.Count != 0 && active[^1].Sequence > cut.TargetSequence)
                    active.RemoveAt(active.Count - 1);
            }
            active.Add(entry);
        }
        return active;
    }

    public static IReadOnlyList<Observation> ActiveObservations(IEnumerable<KernelEvent> events)
    {
        List<Observation> observations = [];
        HashSet<Observation> unique = new(ObservationComparer.Instance);
        foreach (var entry in ActiveTrajectory(events))
            if (entry.Result?.Observed is { } basis)
                foreach (var observation in basis)
                    if (unique.Add(observation)) observations.Add(observation);
        return observations;
    }

    // The executed marker, ordered result and resumed result can hold separately deserialized copies.
    private sealed class ObservationComparer : IEqualityComparer<Observation>
    {
        internal static readonly ObservationComparer Instance = new();
        public bool Equals(Observation? x, Observation? y) => ReferenceEquals(x, y) ||
            x != null && y != null && x with { Hits = null } == y with { Hits = null } &&
            (x.Hits ?? []).SequenceEqual(y.Hits ?? []);
        public int GetHashCode(Observation value) => (value with { Hits = null }).GetHashCode();
    }

    public static string[] ExternalEffectsAfter(IEnumerable<KernelEvent> events, long sequence) => events
        .Where(e => e.Sequence > sequence && e.ExternalEffects)
        .Select(e => $"#{e.Sequence} {e.Call?.Name ?? e.Kind} {e.Call?.Id} ({e.Kind})".TrimEnd())
        .ToArray();
}
