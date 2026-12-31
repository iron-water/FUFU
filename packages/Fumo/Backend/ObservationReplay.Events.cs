using Fumo.Kernel;

namespace Fumo;

public sealed record ObservationStep(long Sequence, string Tool, string? StateAfter,
    IReadOnlyList<ObservationEvaluation>? Evaluations);

public sealed record ObservationRate(string Tool, string Kind, string Tier, int Changed, int Unchanged,
    int Unknown, int RequiresCheck)
{
    public double? Rate => Changed + Unchanged == 0 ? null : (double)Changed / (Changed + Unchanged);
}

public sealed partial class ObservationReplay
{
    /// <summary>Pair compact execution markers with their final outcomes, including interrupted
    /// batches with only an executed marker. Never reconstruct observations from untrusted arguments.</summary>
    public static IReadOnlyList<ObservationStep> ReadSteps(IEnumerable<KernelEvent> events, ObservationReplay? replay = null)
    {
        var rows = new List<KernelEvent>();
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in events)
        {
            if (entry.Kind == "turn-started" || entry is { Kind: "message", Message.Role: PureAgentRole.Assistant })
                pending.Clear();
            if (entry.Kind is not ("executed" or "resumed" or "result") || entry.Result is null) continue;
            var tool = entry.Call?.Name;
            if (entry.Result.Observed is null && tool is not ("read_file" or "edit_file" or "write_file" or
                "list_dir" or "glob_files" or "grep_search" or "run_command" or "external_cli")) continue;
            var id = entry.Call?.Id ?? entry.Result.Id;
            if (entry.Kind == "executed") pending[id] = rows.Count;
            else if (pending.Remove(id, out var index))
            {
                if (entry.Result.Observed is not null || rows[index].Result?.Observed is null) rows[index] = entry;
                continue;
            }
            rows.Add(entry);
        }
        return rows.OrderBy(r => r.Sequence).Select(r => new ObservationStep(r.Sequence, r.Call?.Name ?? "unknown",
            r.Result!.StateAfter, r.Result.Observed?.Select(o => new ObservationEvaluation(o,
                replay?.Evaluate(o) ?? (o.Kind == ObservationKind.WholeTree
                    ? ObservationVerdict.RequiresCheck : ObservationVerdict.Unknown))).ToArray())).ToArray();
    }

    /// <summary>Denominator excludes uninstrumented steps, unavailable snapshots and host checks.</summary>
    public static IReadOnlyList<ObservationRate> Summarize(IEnumerable<ObservationStep> steps) =>
        steps.SelectMany(step => (step.Evaluations ?? []).Select(e => (step.Tool, e.Observation.Kind,
            e.Observation.Tier, e.Verdict)))
            .GroupBy(e => (e.Tool, e.Kind, e.Tier))
            .OrderBy(g => g.Key.Tool, StringComparer.Ordinal).ThenBy(g => g.Key.Kind).ThenBy(g => g.Key.Tier)
            .Select(g => new ObservationRate(g.Key.Tool, g.Key.Kind.ToString(), g.Key.Tier.ToString(),
                g.Count(e => e.Verdict == ObservationVerdict.Changed),
                g.Count(e => e.Verdict == ObservationVerdict.Unchanged),
                g.Count(e => e.Verdict == ObservationVerdict.Unknown),
                g.Count(e => e.Verdict == ObservationVerdict.RequiresCheck))).ToArray();
}
