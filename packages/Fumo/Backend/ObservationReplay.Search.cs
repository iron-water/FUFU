using Fumo.Coding;
using Fumo.Kernel;
using Starry;
using Starry.Store;
using System.Text;
using static Fumo.ObservationVerdict;

namespace Fumo;

public sealed partial class ObservationReplay
{
    private readonly Dictionary<(GenerationId Generation, string Directory), IgnoreStack> rules = [];

    private ObservationVerdict Search(GenerationId common, string scope, Observation observation)
    {
        if (observation.Query is not { } json || CodingToolSet.ParseReplayGrep(json, out var request) is not null)
            return Unknown;
        foreach (var (path, change) in changes)
        {
            ct.ThrowIfCancellationRequested();
            if (change.Before?.Kind != EntryKind.File && change.After?.Kind != EntryKind.File) continue;
            string relative;
            if (observation.SingleFile)
            {
                if (!CodingToolSet.PathComparer.Equals(path, scope)) continue;
                relative = Path.GetFileName(path);
                if (!request.Filter.Accept(relative) && !request.Filter.Accept(path)) continue;
            }
            else
            {
                if (Under(scope, path) is not { } local || !request.Filter.Accept(local)) continue;
                relative = local;
            }
            IEnumerable<string> Hits(GenerationId version, TreeEntry? entry)
            {
                if (entry?.Kind != EntryKind.File || entry.Length > request.Page.ScanOptions().FileLimit ||
                    (!observation.SingleFile && !Included(version, path, relative, request.IncludeIgnored))) return [];
                return MatchingLines(version, entry.RelativePath, request.Matcher);
            }
            if (!Hits(common, change.Before).SequenceEqual(Hits(target, change.After), StringComparer.Ordinal)) return Changed;
        }
        // A rule edit may expose files whose contents have not changed. Do not scan the tree or
        // certify a negative answer in that case.
        return UnknownIgnoreChange(scope, request.IncludeIgnored || observation.SingleFile) ? Unknown : Unchanged;
    }

    private bool UnknownIgnoreChange(string scope, bool skip) => !skip && changes.Keys.Any(path =>
        Path.GetFileName(path).Equals(".gitignore", CodingToolSet.PathComparison) &&
        (Under(scope, path) is not null || Under(path[..^10].TrimEnd('/'), scope) is not null));

    // Replay ignores against the immutable versions, never the process's current .gitignore.
    private bool Included(GenerationId version, string path, string relative, bool includeIgnored)
    {
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
            if (segments[i].Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                (!includeIgnored && CodingToolSet.ExcludedDirectories.Contains(segments[i]))) return false;
        if (includeIgnored) return true;
        var stack = IgnoreStack.None;
        var directory = "";
        while (true)
        {
            if (!rules.TryGetValue((version, directory), out var layer))
            {
                layer = stack;
                try
                {
                    var name = (directory + ".gitignore").Replace('/', Path.DirectorySeparatorChar);
                    using var stream = store.OpenRead(version, name);
                    using var reader = new StreamReader(stream, Encoding.UTF8, true);
                    var lines = new List<string>();
                    while (reader.ReadLine() is { } line) lines.Add(line);
                    layer = stack.With("/" + directory, GitIgnoreRules.Parse(lines));
                }
                catch (FileNotFoundException) { }
                rules.Add((version, directory), layer);
            }
            stack = layer;
            var slash = path.IndexOf('/', directory.Length);
            if (slash < 0) return !stack.IsIgnored("/" + path);
            directory = path[..(slash + 1)];
            if (directory.Length > path.Length - relative.Length && stack.IsIgnored("/" + directory)) return false;
        }
    }

    // Compare the full ordered matching lines, including duplicates. An unrelated insertion
    // above a match does not change the search conclusion. Stop at the first mismatch.
    private IEnumerable<string> MatchingLines(GenerationId version, string path, GrepMatcher matcher)
    {
        using var stream = store.OpenRead(version, path);
        SearchedVersions++;
        if (stream.Length == 0 || GrepMatcher.IsBinary(stream)) yield break;
        stream.Position = 0;
        using var reader = new StreamReader(stream, GrepMatcher.StrictUtf8, true);
        if (!matcher.Multiline)
        {
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (matcher.TryFind(line, 0, out _, out _) != matcher.Invert) yield return line;
            }
            yield break;
        }
        var text = GrepMatcher.NormalizeNewlines(reader.ReadToEnd());
        var starts = GrepMatcher.LineStarts(text);
        foreach (var (at, length) in matcher.Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            var first = GrepMatcher.LineOf(starts, at);
            var last = GrepMatcher.LineOf(starts, at + Math.Max(length - 1, 0));
            for (var number = first; number <= last; number++) yield return GrepMatcher.LineText(text, starts, number);
        }
    }
}
