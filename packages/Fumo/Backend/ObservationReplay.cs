using Fumo.Coding;
using Fumo.Kernel;
using Starry;
using Starry.Store;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Fumo.ObservationVerdict;

namespace Fumo;

public enum ObservationVerdict { Unchanged, Changed, Unknown, RequiresCheck }
public sealed record ObservationEvaluation(Observation Observation, ObservationVerdict Verdict);

/// <summary>One comparison per proposal/target pair. This class reads only snapshots and never
/// executes a command, writes events or decides whether a candidate should be advanced.</summary>
public sealed partial class ObservationReplay
{
    private readonly SnapshotStore store;
    private readonly GenerationId target;
    private readonly CancellationToken ct;
    private readonly Dictionary<string, TreeChange> changes = new(CodingToolSet.PathComparer);
    private readonly Dictionary<(GenerationId From, GenerationId To, string Path), Dictionary<int, int>?> maps = [];
    public GenerationId? Base { get; }
    public int SearchedVersions { get; private set; }

    public ObservationReplay(SnapshotStore store, GenerationId candidate, GenerationId target, CancellationToken ct = default)
    {
        this.store = store;
        this.target = target;
        this.ct = ct;
        try
        {
            var common = store.FindMergeBase(candidate, target, ct);
            var delta = store.DiffLogicalDelta(common, target, ct: ct);
            foreach (var change in delta.Changes)
            {
                if (change is { Before: { } left, After: { } right } && left.Kind == right.Kind &&
                    left.Sha256 == right.Sha256 && left.LinkTarget == right.LinkTarget &&
                    left.RelativePath == right.RelativePath) continue;
                changes[Normalize(change.RelativePath)] = change;
            }
            Base = common;
        }
        catch (Exception ex) when (Unavailable(ex)) { } // Unknown ancestry is not a clean delta.
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException
        or JsonException or RegexMatchTimeoutException or KeyNotFoundException;

    private static string Normalize(string path) => path.Replace('\\', '/');

    public IReadOnlyList<ObservationEvaluation> Evaluate(IEnumerable<Observation> observations) =>
        observations.Select(item => new ObservationEvaluation(item, Evaluate(item))).ToArray();

    public ObservationVerdict Evaluate(Observation observation)
    {
        ct.ThrowIfCancellationRequested();
        if (observation.Kind == ObservationKind.WholeTree) return RequiresCheck;
        if (Base is not { } common || string.IsNullOrWhiteSpace(observation.Path)) return Unknown;
        var path = Normalize(observation.Path);
        try
        {
            if (observation.Kind == ObservationKind.Query) return Search(common, path, observation);
            if (observation.Kind == ObservationKind.Directory) return DirectoryChanged(common, path, observation);
            if (observation.Kind is not (ObservationKind.File or ObservationKind.FileRange or ObservationKind.Absent))
                return Unknown;
            if (!changes.TryGetValue(path, out var change)) return Unchanged;
            if (observation.Kind == ObservationKind.Absent) return change.After is null ? Unchanged : Changed;
            if (change.After is not { Kind: EntryKind.File } after) return Changed;
            if (!string.IsNullOrEmpty(observation.Digest) &&
                string.Equals(after.Sha256, observation.Digest, StringComparison.OrdinalIgnoreCase)) return Unchanged;
            if (observation.Kind == ObservationKind.File || change.Before?.Kind != EntryKind.File) return Changed;
            return RangeChanged(common, change, observation);
        }
        catch (Exception ex) when (Unavailable(ex)) { return Unknown; }
    }

    private Dictionary<int, int>? Map(GenerationId from, GenerationId to, string path)
    {
        var key = (from, to, path);
        if (maps.TryGetValue(key, out var found)) return found;
        var diff = store.DiffFile(from, to, path, new() { IncludeEqual = true }, ct);
        return maps[key] = diff.Status != FileDiffStatus.Ok ? null : diff.Lines
            .Where(line => line.Change == FileDiffChange.Equal)
            .ToDictionary(line => line.FromLine!.Value, line => line.ToLine!.Value);
    }

    private ObservationVerdict RangeChanged(GenerationId common, TreeChange change, Observation observation)
    {
        if (observation.StartLine is not int first || observation.EndLine is not int last || first < 1 ||
            first > last || last > 50_000 || !Guid.TryParseExact(observation.Generation, "N", out _)) return Unknown;
        var read = new GenerationId(observation.Generation);
        var path = change.RelativePath;
        var toTarget = Map(common, target, path);
        if (toTarget is null) return Unknown;
        var toBase = read == common ? null : Map(read, common, path);
        if (read != common && toBase is null) return Unknown;
        int? priorBase = null, priorTarget = null;
        for (var i = first; i <= last; i++)
        {
            var original = i;
            // Lines introduced only on the candidate side have no common-line dependency.
            if (toBase is not null && !toBase.TryGetValue(i, out original)) continue;
            if (!toTarget.TryGetValue(original, out var current)) return Changed;
            // A gap inside an observed run is an insertion. A shift above it is harmless.
            if (original == priorBase + 1 && current != priorTarget + 1) return Changed;
            (priorBase, priorTarget) = (original, current);
        }
        return Unchanged;
    }

    private static string? Under(string scope, string path)
    {
        if (scope is "." or "") return path;
        return path.StartsWith(scope + "/", CodingToolSet.PathComparison) ? path[(scope.Length + 1)..] : null;
    }

    private ObservationVerdict DirectoryChanged(GenerationId common, string scope, Observation observation)
    {
        CandidateFilter? filter = null;
        var ignored = false;
        if (observation.Query is { } json)
        {
            using var doc = JsonDocument.Parse(json);
            var patterns = doc.RootElement.GetProperty("pattern").Deserialize<string[]>();
            if (patterns is not { Length: > 0 } || !CodingToolSet.TryBuildGlobCandidateFilter(patterns, out filter, out _)) return Unknown;
            ignored = doc.RootElement.TryGetProperty("include_ignored", out var flag) && flag.GetBoolean();
        }
        foreach (var (path, change) in changes)
        {
            ct.ThrowIfCancellationRequested();
            if (CodingToolSet.PathComparer.Equals(path, scope)) return Changed;
            if (Under(scope, path) is not { } relative) continue;
            if (filter is null)
            {
                if (!relative.Contains('/') && (change.Before?.Kind != change.After?.Kind ||
                    change.Before?.RelativePath != change.After?.RelativePath)) return Changed;
                continue;
            }
            if (!filter.Accept(relative)) continue;
            var wasListed = change.Before?.Kind == EntryKind.File && Included(common, path, relative, ignored);
            var isListed = change.After?.Kind == EntryKind.File && Included(target, path, relative, ignored);
            if (wasListed != isListed || (isListed && change.Before?.RelativePath != change.After?.RelativePath)) return Changed;
        }
        return UnknownIgnoreChange(scope, ignored || filter is null) ? Unknown : Unchanged;
    }
}
