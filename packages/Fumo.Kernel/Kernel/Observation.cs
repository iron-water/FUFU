namespace Fumo.Kernel;

public enum ObservationKind { File, FileRange, Absent, Directory, Query, WholeTree }
public enum ObservationTier { Exploratory, Critical }

/// <summary>One displayed search hit. Aggregate output records the visible count with no line number.</summary>
public sealed record ObservationHit(string Path, int? Line, int Count = 1);

/// <summary>Workspace-relative, slash-separated paths. Lines are one-based and inclusive.
/// An empty Generation denotes an unversioned physical read. Never substitute the conversation generation.</summary>
public sealed record Observation(ObservationKind Kind, ObservationTier Tier, string Path, string Generation,
    string Digest, int? StartLine = null, int? EndLine = null, string? Query = null)
{
    public IReadOnlyList<ObservationHit>? Hits { get; init; }
    public bool SingleFile { get; init; }

    public static Observation WholeTree(string generation) =>
        new(ObservationKind.WholeTree, ObservationTier.Exploratory, ".", generation, "");
}

public sealed partial class KernelEventLog
{
    // The timeline owns snapshot creation. Only use markers from *this* invocation. A failed or
    // per-round checkpoint must not stamp a write with a previous call's state.
    internal PureToolResult BindObservationState(PureToolResult result, PureToolCall call, int first,
        string? current, bool writes)
    {
        string? before = writes ? null : current, after = before;
        if (writes)
        {
            lock (_gate)
            {
                for (var i = _events.Count - 1; i >= 0 && _events[i].Sequence > first; i--)
                {
                    var marker = _events[i];
                    if (marker.Call?.Id != call.Id || marker.Call.Name != call.Name) continue;
                    if (marker.Kind == "checkpoint") after = marker.Checkpoint;
                    if (marker.Kind == "before") { before = marker.Checkpoint; break; }
                }
            }
        }
        return result with
        {
            StateAfter = after,
            Observed = before is null ? result.Observed : Array.AsReadOnly(result.Observed!
                .Select(o => o.Generation.Length == 0 ? o with { Generation = before } : o).ToArray())
        };
    }
}
