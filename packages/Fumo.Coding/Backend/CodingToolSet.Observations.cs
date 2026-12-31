using Fumo.Kernel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fumo.Coding;

public abstract partial class CodingToolSet
{
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    // Hash from the still-open, authorized handle for a partial read. A failure to collect
    // telemetry must not change the tool's success or its text.
    private static async Task<string> StreamDigestAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            stream.Position = 0;
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "";
        }
    }

    // AppliedEditStep is expressed in the intermediate buffer *at that step*. Rewind the
    // preceding operations, including earlier requests against the same path, to the read version.
    private static void ObserveEdits(List<Observation> observations, string path, string digest,
        List<AppliedEditStep> previous, List<AppliedEditStep> changes)
    {
        var delta = 0;
        foreach (var step in changes)
        {
            if (!step.Changed) continue;
            var start = step.WorkStartLine - delta;
            var end = step.WorkEndLine - delta;
            delta += step.LineDelta;
            for (var i = previous.Count - 1; i >= 0; i--)
            {
                var prior = previous[i];
                var last = prior.WorkEndLine + prior.LineDelta;
                if (start > last) start -= prior.LineDelta;
                else if (start >= prior.WorkStartLine) start = prior.WorkStartLine;
                if (end > last) end -= prior.LineDelta;
                else if (end >= prior.WorkStartLine) end = prior.WorkEndLine;
            }
            if (observations.Count > 0 && observations[^1] is { } lastRange &&
                lastRange.Path == path && lastRange.StartLine == start && lastRange.EndLine == end) continue;
            observations.Add(new(ObservationKind.FileRange, ObservationTier.Critical, path, "", digest, start, end));
        }
    }

    internal PureToolResult ObserveAbsent(PureToolResult result, string target) => !IsWithinWorkspace(target) ? result :
        result with { Observed = [new(ObservationKind.Absent, ObservationTier.Critical, Relative(target), "", "")] };

    internal PureToolResult ObserveRead(PureToolResult result, string target, string digest,
        List<(int Start, int End)>? ranges)
    {
        if (!result.Success || !IsWithinWorkspace(target)) return result;
        var path = Relative(target);
        Observation file = new(ObservationKind.File, ObservationTier.Critical, path, "", digest);
        if (ranges is not { Count: > 0 }) return result with { Observed = [file] };
        return result with { Observed = ranges.Select(range => file with
        {
            Kind = ObservationKind.FileRange, StartLine = range.Start, EndLine = range.End
        }).ToArray() };
    }

    internal PureToolResult ObserveDirectory(PureToolResult result, string target,
        IEnumerable<string> paths, string? query = null)
    {
        if (!IsWithinWorkspace(target)) return result;
        var digest = Digest(Encoding.UTF8.GetBytes(string.Join('\0', paths.Order(StringComparer.Ordinal))));
        return result with { Observed = [new(ObservationKind.Directory, ObservationTier.Exploratory,
            Relative(target), "", digest, Query: query)] };
    }

    internal PureToolResult ObserveList(PureToolResult result, string target, List<string> lines, bool hasMore) =>
        ObserveDirectory(result, target, lines.Take(lines.Count - (hasMore ? 1 : 0)).Select(line => line[7..]));

    internal PureToolResult ObserveGlob(PureToolResult result, string target, List<string> paths,
        IReadOnlyList<string> patterns, bool includeIgnored) => ObserveDirectory(result, target, paths,
            JsonSerializer.Serialize(new { pattern = patterns, include_ignored = includeIgnored }));

    internal PureToolResult ObserveSearch(PureToolResult result, PureToolCall call, string target,
        GrepSearchPage page, bool singleFile)
    {
        if (!result.Success || !IsWithinWorkspace(target)) return result;
        // ParseGrepRequest has already validated the allowed fields. Keep path only in Path,
        // so replay never resolves absolute paths or reads a file named in a log argument.
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var args = new Dictionary<string, JsonElement>();
        foreach (var item in doc.RootElement.EnumerateObject())
            if (item.Name is not ("path" or "file_path" or "filePath")) args[item.Name] = item.Value;
        var tier = page.Complete ? ObservationTier.Critical : ObservationTier.Exploratory;
        var query = new Observation(ObservationKind.Query, tier, Relative(target), "",
            Digest(Encoding.UTF8.GetBytes(result.Content)), Query: JsonSerializer.Serialize(args))
        {
            SingleFile = singleFile,
            Hits = page.Hits.AsReadOnly()
        };
        return result with { Observed = [query] };
    }
}
