namespace Fumo.Kernel;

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
