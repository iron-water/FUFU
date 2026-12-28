using System.Text.Json;
using Fumo;
using FuFuCode.Core;
using FuFuReFS;

namespace FuFuCode.Cli;

/// <summary>One-shot maintenance command adapter. Returns 0; parameter errors throw ArgumentException.</summary>
public static class CliMaintenanceCommands
{
    public static Task<int> RunDiagnosticsAsync(AppDataLayout layout,
        IReadOnlyList<string> arguments, bool json, TextWriter output,
        CancellationToken cancellationToken = default) =>
        RunDiagnosticsAsync(layout, arguments, json, output, defaultTargetPath: null, cancellationToken);

    public static async Task<int> RunDiagnosticsAsync(AppDataLayout layout,
        IReadOnlyList<string> arguments, bool json, TextWriter output,
        string? defaultTargetPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(output);
        if (arguments.Count < 1)
            throw new ArgumentException("Usage: diag export [<path>] | diag audit-security [<path>] [--max-entries N] [--max-depth N] [--max-sd-bytes N] [--max-stream-bytes N].", nameof(arguments));

        return arguments[0].ToLowerInvariant() switch
        {
            "export" => await RunExportAsync(layout, arguments, json, output, cancellationToken).ConfigureAwait(false),
            "audit-security" => await RunAuditSecurityAsync(arguments, json, output, defaultTargetPath, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException("Usage: diag export [<path>] | diag audit-security [<path>] [--max-entries N] [--max-depth N] [--max-sd-bytes N] [--max-stream-bytes N].", nameof(arguments)),
        };
    }

    private static async Task<int> RunExportAsync(AppDataLayout layout,
        IReadOnlyList<string> arguments, bool json, TextWriter output,
        CancellationToken cancellationToken)
    {
        if (arguments.Count > 2)
            throw new ArgumentException("Usage: diag export [<path>].", nameof(arguments));
        layout.EnsureCreated();
        var path = arguments.Count == 2 ? ResolveExportPath(arguments[1])
            : Path.Combine(layout.ExportsDirectory, "diagnostics-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var logRoot = Path.TrimEndingDirectorySeparator(layout.LogsDirectory);
        if (path.Equals(logRoot, comparison) || path.StartsWith(logRoot + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException("Export destination must be outside the source logs directory.", nameof(arguments));
        if (File.Exists(path) || Directory.Exists(path))
            throw new ArgumentException("Export destination already exists.", nameof(arguments));
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new ArgumentException("Export destination directory does not exist.", nameof(arguments));
        var created = false;
        int records;
        try
        {
            await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 8192, FileOptions.Asynchronous);
            created = true;
            records = await DiagnosticExport.WriteJsonLinesAsync(layout, destination, cancellationToken);
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
        if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { path, records }));
        else await output.WriteLineAsync($"Exported {records} diagnostic records to {path}.");
        return 0;
    }

    private static async Task<int> RunAuditSecurityAsync(IReadOnlyList<string> arguments, bool json,
        TextWriter output, string? defaultTargetPath, CancellationToken cancellationToken)
    {
        const string usage = "Usage: diag audit-security [<path>] [--max-entries N] [--max-depth N] [--max-sd-bytes N] [--max-stream-bytes N].";
        string? target = null;
        int? maxEntries = null, maxDepth = null, maxSdBytes = null, maxStreamBytes = null;

        static int ParseInt(string flag, string raw, int min)
        {
            if (!int.TryParse(raw, out var value) || value < min)
                throw new ArgumentException($"Invalid value for {flag}: '{raw}' (expected integer >= {min}).");
            return value;
        }

        for (var i = 1; i < arguments.Count; i++)
        {
            var token = arguments[i];
            var eq = token.IndexOf('=');
            var flag = eq > 0 && token.StartsWith("--", StringComparison.Ordinal) ? token[..eq] : token;
            string NextValue()
            {
                if (eq > 0 && token.StartsWith("--", StringComparison.Ordinal))
                    return token[(eq + 1)..];
                if (++i >= arguments.Count) throw new ArgumentException($"Missing value for {flag}. {usage}");
                return arguments[i];
            }

            switch (flag.ToLowerInvariant())
            {
                case "--max-entries":
                    maxEntries = ParseInt(flag, NextValue(), 1);
                    break;
                case "--max-depth":
                    maxDepth = ParseInt(flag, NextValue(), 0);
                    break;
                case "--max-sd-bytes":
                    maxSdBytes = ParseInt(flag, NextValue(), 1);
                    break;
                case "--max-stream-bytes":
                    maxStreamBytes = ParseInt(flag, NextValue(), 1);
                    break;
                default:
                    if (token.StartsWith('-')) throw new ArgumentException($"Unknown option '{token}'. {usage}");
                    if (target is not null) throw new ArgumentException(usage);
                    target = token;
                    break;
            }
        }

        var resolvedTarget = Path.GetFullPath(string.IsNullOrWhiteSpace(target)
            ? (defaultTargetPath ?? Environment.CurrentDirectory)
            : target);
        var report = RefsSecurityAudit.Audit(resolvedTarget, maxEntries, maxDepth, maxSdBytes, maxStreamBytes, cancellationToken);

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                root = report.Root,
                complete = report.Complete,
                clean = report.Clean,
                truncated = report.Truncated,
                incompleteReason = report.IncompleteReason,
                files = report.Files,
                directories = report.Directories,
                links = report.Links,
                entriesWithNamedStreams = report.EntriesWithNamedStreams,
                namedStreams = report.NamedStreams,
                nullDaclEntries = report.NullDaclEntries,
                emptyDaclEntries = report.EmptyDaclEntries,
                aclFailures = report.AclFailures,
                streamFailures = report.StreamFailures,
                enumerationFailures = report.EnumerationFailures,
                entries = report.Entries.Select(e => new
                {
                    relativePath = e.RelativePath,
                    isDirectory = e.IsDirectory,
                    isLink = e.IsLink,
                    complete = e.Complete,
                    aclStatus = e.AclStatus.ToString(),
                    streamsStatus = e.StreamsStatus.ToString(),
                    owner = e.Owner,
                    group = e.Group,
                    daclPresent = e.DaclPresent,
                    daclProtected = e.DaclProtected,
                    daclAceCount = e.DaclAceCount,
                    daclSha256 = e.DaclSha256,
                    namedStreams = e.NamedStreams.Select(s => new { name = s.Name, size = s.Size }).ToArray(),
                    aclFailure = e.AclFailure is { } af ? new { status = af.Status.ToString(), errorCode = af.ErrorCode, message = af.Message } : null,
                    streamsFailure = e.StreamsFailure is { } sf ? new { status = sf.Status.ToString(), errorCode = sf.ErrorCode, message = sf.Message } : null,
                    enumerationFailure = e.EnumerationFailure is { } ef ? new { status = ef.Status.ToString(), errorCode = ef.ErrorCode, message = ef.Message } : null,
                }).ToArray()
            }));
            return 0;
        }

        await output.WriteLineAsync($"Security audit: {report.Root}");
        await output.WriteLineAsync(
            $"Status: complete={report.Complete}, clean={report.Clean}, truncated={report.Truncated}");
        await output.WriteLineAsync(
            $"Counts: files={report.Files}, dirs={report.Directories}, links={report.Links}, " +
            $"namedStreams={report.NamedStreams} (entries={report.EntriesWithNamedStreams}), " +
            $"nullDacl={report.NullDaclEntries}, emptyDacl={report.EmptyDaclEntries}, " +
            $"aclFailures={report.AclFailures}, streamFailures={report.StreamFailures}, enumFailures={report.EnumerationFailures}");
        if (!string.IsNullOrEmpty(report.IncompleteReason))
            await output.WriteLineAsync($"Incomplete: {report.IncompleteReason}");

        var findings = report.Entries.Where(e =>
            !e.Complete || e.HasNamedStreams || e.IsLink || e.DaclPresent is false || (e.DaclPresent is true && e.DaclAceCount == 0)).ToArray();
        const int maxShown = 50;
        foreach (var entry in findings.Take(maxShown))
        {
            var label = string.IsNullOrEmpty(entry.RelativePath) ? "." : entry.RelativePath;
            var details = new List<string>();
            if (entry.IsLink) details.Add("link(not-followed)");
            if (entry.AclStatus != SecurityAuditStatus.Ok) details.Add($"acl={entry.AclStatus}");
            if (entry.StreamsStatus != SecurityAuditStatus.Ok) details.Add($"streams={entry.StreamsStatus}");
            if (entry.EnumerationFailure is { } ef) details.Add($"enum={ef.Status}");
            if (entry.DaclPresent is false) details.Add("null-dacl");
            else if (entry.DaclPresent is true && entry.DaclAceCount == 0) details.Add("empty-dacl");
            if (entry.HasNamedStreams)
                details.Add("ads=" + string.Join(',', entry.NamedStreams.Select(s => $"{s.Name}({s.Size}B)")));
            await output.WriteLineAsync($"  - {label}: {string.Join("; ", details)}");
        }
        if (findings.Length > maxShown)
            await output.WriteLineAsync($"  ... and {findings.Length - maxShown} more findings (use --json for full entries).");
        return 0;
    }

    private static string ResolveExportPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(path);
    }
}
