using Fumo;
using Fumo.Kernel;
using Starry.Store;
using System.Text.RegularExpressions;

namespace FuFuCode.Daemon;

public sealed record BasisSource(string MemberId, string ProposalId, IReadOnlyList<Observation> Observed);
public sealed record StateProposal(string ProposalId, string MemberId, string TargetRef, string HeadGeneration,
    IReadOnlyList<BasisSource> Basis, int Returned = 0, string? Summary = null);
public sealed record AdvanceOutcome(bool Advanced, string? NewHeadGeneration, string? NewStateId,
    IReadOnlyList<string> Conflicts, IReadOnlyList<BasisSource> BrokenCritical,
    IReadOnlyList<BasisSource> BrokenExploratory, IReadOnlyList<string> CheckInputsTouched, Evidence? CheckEvidence);

// The journal holds sealed proposals, never model-supplied observations. Only the latest unforwarded
// contributions need to be in the replay projection. The advance events retain their provenance.
internal sealed record SealedProposal(StateProposal Proposal, string Base, long Through, string[] Includes,
    bool RequireApproval, string? Expected = null, string? ApprovalId = null);
internal sealed record Contribution(string ProposalId, string Head, IReadOnlyList<BasisSource> Basis);
internal sealed record StateDelivery(string Head, bool FromTarget, string[] Notices, string? ReviewFor = null);
internal sealed record ProposalTrack(string MemberId)
{
    public long Through { get; init; }
    public SealedProposal? Pending { get; init; }
    public Contribution[] Included { get; init; } = [];
    public StateDelivery[] Deliveries { get; init; } = [];
    public string[] AwaitingReview { get; init; } = [];
    public string? Unproposed { get; init; }
    public int Returns { get; init; }
    public long FirstOrder { get; init; }
    public DateTimeOffset? ReservedUntil { get; init; }
}

internal static class ProposalAdvance
{
    internal static bool Passed(Evidence? check) => check is { ExitCode: 0 } && check.Before == check.After;

    // The target supplies both the command and the list of protected inputs. A newly introduced
    // file has no Before entry. A rename away from a protected location counts as removal.
    internal static string[] Touched(SnapshotStore store, GenerationId target, GenerationId head,
        string[]? checkInputs, CancellationToken ct)
    {
        if (checkInputs is not { Length: > 0 }) return [];
        var patterns = checkInputs.Select(InputPattern).ToArray();
        return store.DiffLogicalDelta(target, head, ct: ct).Changes
            .Where(c => c.Before is not null && c.Before.Kind != Starry.EntryKind.Directory)
            .Select(c => c.Before!.RelativePath.Replace('\\', '/')).Where(path => patterns.Any(p => p.IsMatch(path)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static Regex InputPattern(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var pattern = value.Replace('\\', '/');
        var anchored = pattern.Contains('/');
        if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        pattern = pattern.TrimStart('/');
        if (pattern.EndsWith('/')) pattern += "**";
        var expression = Regex.Escape(pattern).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return new((anchored ? "^" : "^(?:.*/)?") + expression + "\\z",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
            (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None));
    }

    internal static (BasisSource[] Critical, BasisSource[] Exploratory) Changed(SnapshotStore store,
        GenerationId candidate, GenerationId target, IReadOnlyList<BasisSource> basis, CancellationToken ct)
    {
        if (target == candidate || basis.Count == 0) return ([], []);
        var replay = new ObservationReplay(store, candidate, target, ct);
        if (replay.Base is null) throw new InvalidDataException("BaseUnknown：依据谱系缺失，宿主未推进目标引用。");
        List<BasisSource> critical = [], exploratory = [];
        foreach (var source in basis)
        {
            var affected = replay.Evaluate(source.Observed)
                .Where(e => e.Verdict is ObservationVerdict.Changed or ObservationVerdict.Unknown)
                .Select(e => e.Observation).GroupBy(o => o.Tier);
            foreach (var group in affected)
                (group.Key == ObservationTier.Critical ? critical : exploratory).Add(source with { Observed = group.ToArray() });
        }
        return (critical.ToArray(), exploratory.ToArray());
    }

    internal static StateComposeResult Compose(SnapshotStore store, GenerationId target,
        IReadOnlyList<GenerationId> candidates, CancellationToken ct)
    {
        var result = store.Compose(target, candidates, ct);
        if (result.Status == ComposeStatus.BaseUnknown)
            throw new InvalidDataException("BaseUnknown：宿主无法确定唯一的合并起点，已保留候选。");
        return result;
    }

    // No ref writes until the caller has verified the frozen basis, authority and current head.
    internal static async Task<AdvanceOutcome> InspectAsync(ProjectStore project, GenerationId target,
        IReadOnlyList<StateProposal> proposals, CancellationToken ct)
    {
        var store = project.Store;
        var heads = proposals.Select(p => new GenerationId(p.HeadGeneration)).ToArray();
        var result = Compose(store, target, heads, ct);
        if (result.Head is not { } next)
            return new(false, null, null, result.Conflicts.Select(c => c.Path).Distinct().ToArray(), [], [], [], null);
        var config = project.ConfigurationAt(target);
        var inputs = Touched(store, target, next, config.CheckInputs, ct);
        Evidence? evidence = null;
        if (!string.IsNullOrWhiteSpace(config.Check))
        {
            evidence = project.FindCheckEvidence(target, next, ct: ct) ??
                await project.CheckAsync(target, next, ct: ct).ConfigureAwait(false);
            if (project.Slots.IsFlaky(evidence.Before))
                throw new InvalidOperationException("同一状态的 check 结果不稳定，禁止推进。");
            if (!Passed(evidence)) return new(false, next.Value, result.State!.Value.Value, [], [], [], inputs, evidence);
        }
        List<BasisSource> critical = [], exploratory = [];
        for (var i = 0; i < heads.Length; i++)
        {
            // Replay only other people's edits. This includes the other proposals in a successful batch.
            var others = target;
            if (heads.Length > 1)
            {
                var rest = Compose(store, target, heads.Where((_, j) => j != i).ToArray(), ct);
                if (rest.Head is not { } independent)
                    return new(false, null, null, rest.Conflicts.Select(c => c.Path).ToArray(), [], [], [], evidence);
                others = independent;
            }
            var changed = Changed(store, heads[i], others, proposals[i].Basis, ct);
            critical.AddRange(changed.Critical);
            exploratory.AddRange(changed.Exploratory);
        }
        return new(false, next.Value, result.State!.Value.Value, [], critical, exploratory, inputs, evidence);
    }
}
