using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Fumo;

/// <summary>Temporary, direct commit references left in the source repository after a view is retired.</summary>
public static class KeptWorkspaceCommits
{
    public const int RetentionDays = 30;
    private const string Prefix = "refs/fumo/kept/";
    private static readonly ConcurrentDictionary<string, long> NextScan = new(WorkspaceFiles.Comparer);

    private static bool ValidTime(string text, out long seconds) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) &&
        seconds is > 0 and <= 253402300799L && text[0] != '0';

    private static bool LowerHex(string value) => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool ValidView(string value) => value.Length == 10 && LowerHex(value);
    private static bool ValidOid(string value) => value.Length is 40 or 64 && LowerHex(value) && value.Any(c => c != '0');

    private static bool Matches(string name, string oid, out long created)
    {
        created = 0;
        return name.StartsWith(Prefix, StringComparison.Ordinal) && name[Prefix.Length..].Split('/') is [var time, var view, var suffix] &&
            ValidTime(time, out created) && ValidView(view) && ValidOid(oid) && suffix == oid;
    }

    // Only the service can authorize a source repository. Never discover it from a view's .git.
    internal static async Task PruneAsync(string git, string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(git) || !Path.IsPathFullyQualified(repository)) return;
        try
        {
            git = WorkspaceFiles.Full(git);
            repository = WorkspaceFiles.Full(repository);
            if (!Directory.Exists(git) || !Directory.Exists(repository)) return;
            WorkspaceFiles.NoLinks(git);
            WorkspaceFiles.NoLinks(repository);
            // No Git process in a fresh repository. Coalesce concurrent forks and amortize
            // packed-ref / reftable enumeration across subsequent forks of the same root.
            if (!Directory.Exists(Path.Combine(git, "refs", "fumo", "kept")) && !File.Exists(Path.Combine(git, "packed-refs")) &&
                !Directory.Exists(Path.Combine(git, "reftable")) && !File.Exists(Path.Combine(git, "commondir"))) return;
            long now = Environment.TickCount64, next = now + 3_600_000;
            if (NextScan.TryGetValue(git, out long until))
            {
                if (until > now || !NextScan.TryUpdate(git, next, until)) return;
            }
            else if (!NextScan.TryAdd(git, next)) return;
            try { await PruneCoreAsync(git, repository, ct).ConfigureAwait(false); }
            catch
            {
                NextScan.TryRemove(new KeyValuePair<string, long>(git, next));
                throw;
            }
        }
        catch (Exception error) when (Recoverable(error))
        {
            // Maintenance is best effort. A raced CAS leaves the transaction for a future scan.
            ct.ThrowIfCancellationRequested();
            System.Diagnostics.Trace.TraceWarning("工作区保留引用清理已推迟（{0}）", error.GetType().Name);
        }
    }

    private static async Task PruneCoreAsync(string git, string repository, CancellationToken ct)
    {
        // WorkspaceGit strips inherited Git state, suppresses global/system config and disables hooks.
        string[] options = ["--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false",
            "-c", "maintenance.auto=false", "-c", "protocol.allow=never"];
        long cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays).ToUnixTimeSeconds();
        // A linked worktree stores these references in its common Git directory. Only a
        // caller-authorized Git directory may supply that relationship, never a doctor path.
        var common = git;
        var pointer = Path.Combine(git, "commondir");
        if (Present(pointer))
        {
            WorkspaceFiles.NoLinks(pointer);
            RequireRegularFile(pointer);
            common = WorkspaceFiles.Full(Path.Combine(git, File.ReadAllText(pointer).TrimEnd('\r', '\n')));
            WorkspaceFiles.NoLinks(common);
        }
        WorkspaceFiles.NoLinksBelow(common, Path.Combine(common, "refs", "fumo", "kept"));
        WorkspaceFiles.NoLinks(Path.Combine(common, "packed-refs"));
        var rows = await WorkspaceGit.Text(git, repository,
            [.. options, "for-each-ref", "--format=%(refname)%00%(objectname)%00%(symref)", Prefix], ct).ConfigureAwait(false);
        var expired = new List<(string Name, string Oid)>();
        using var reader = new StringReader(rows);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Split('\0') is not [var name, var oid, ""] || !Matches(name, oid, out long created) || created >= cutoff)
                continue;
            // Git may accept whitespace and trailing data after a loose OID. Retain malformed
            // files even when Git reports the expected canonical value.
            var loose = Path.Combine(common, name);
            WorkspaceFiles.NoLinksBelow(common, loose);
            if (Present(loose) && !MatchesLooseFile(new FileInfo(loose), oid)) continue;
            expired.Add((name, oid));
        }
        if (expired.Count == 0) return;

        // Batch only the old, matching targets. A missing object, blob or tag is not a kept commit.
        var input = Encoding.ASCII.GetBytes(string.Join('\n', expired.Select(item => item.Oid)) + "\n");
        var types = await WorkspaceGit.Run(git, repository, [.. options, "cat-file", "--batch-check=%(objectname) %(objecttype)"],
            ct, input: input).ConfigureAwait(false);
        using var results = new StringReader(Encoding.ASCII.GetString(types));
        var transaction = new StringBuilder();
        foreach (var (name, oid) in expired)
        {
            ct.ThrowIfCancellationRequested();
            if (results.ReadLine() != oid + " commit") continue;
            if (transaction.Length == 0) transaction.Append("start\n");
            transaction.Append("option no-deref\ndelete ").Append(name).Append(' ').Append(oid).Append('\n');
        }
        if (transaction.Length == 0) return;
        // Verify every old OID under Git's reference locks. Never follow a symbolic target,
        // even if the direct reference was swapped after enumeration.
        // An interrupted input stream must abort. Once started, allow Git to release its locks.
        transaction.Append("prepare\ncommit\n");
        ct.ThrowIfCancellationRequested();
        await WorkspaceGit.Run(git, repository, [.. options, "update-ref", "--stdin"], CancellationToken.None,
            input: Encoding.ASCII.GetBytes(transaction.ToString())).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Count matching direct references in the project's own Git and initialized shadow stores.
    /// Null means no safe source. Diagnostics never invoke Git or load its configuration.</summary>
    public static int? Count(string? dataRoot, string? projectPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot) ||
            string.IsNullOrWhiteSpace(projectPath) || !Path.IsPathFullyQualified(projectPath)) return null;
        try
        {
            var service = new WorkspaceService(dataRoot);
            var identity = service.ReadOwningIdentity(projectPath);
            var root = WorkspaceFiles.Full(identity?.ProjectPath ?? projectPath);
            if (!Directory.Exists(root) || identity != null && service.ReadOwningIdentity(root) != null) return null;
            WorkspaceFiles.NoLinks(root);
            var ordinary = CountStore(Path.Combine(root, ".git"), ct);

            // The host keys shadow storage by the original project path. Never enumerate other
            // projects or use paths from the view, the Git config, a gitfile or an alternate.
            var shadow = ShadowGitHistory.RepositoryPath(root, dataRoot);
            if (WorkspaceFiles.Within(shadow, root)) return ordinary;
            WorkspaceFiles.NoLinks(dataRoot);
            WorkspaceFiles.NoLinksBelow(dataRoot, shadow);
            var ready = Path.Combine(shadow, "fumo-ready");
            WorkspaceFiles.NoLinks(ready);
            if (!File.Exists(ready) || new FileInfo(ready).Length != 1) return ordinary;
            RequireRegularFile(ready);
            if (File.ReadAllText(ready) != "1") return ordinary;
            var privateCount = CountStore(shadow, ct);
            return privateCount is int n ? n + ordinary.GetValueOrDefault() : ordinary;
        }
        catch (Exception error) when (Recoverable(error)) { return null; }
    }

    public static string Describe(int? count) =>
        $"{(count is int n ? $"{n} 条" : "不可用")}（保留 {RetentionDays} 天）";

    private static int? CountStore(string git, CancellationToken ct)
    {
        WorkspaceFiles.NoLinks(git);
        // Do not search ancestors, follow a gitfile, or consult a view-provided commondir.
        if (!Directory.Exists(git) || !File.Exists(Path.Combine(git, "HEAD")) || !Directory.Exists(Path.Combine(git, "objects")) ||
            !Directory.Exists(Path.Combine(git, "refs")) || Path.Exists(Path.Combine(git, "commondir")) ||
            Path.Exists(Path.Combine(git, "reftable"))) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var packed = Path.Combine(git, "packed-refs");
        WorkspaceFiles.NoLinks(packed);
        if (Present(packed))
        {
            RequireRegularFile(packed);
            foreach (var row in File.ReadLines(packed))
            {
                ct.ThrowIfCancellationRequested();
                int space = row.IndexOf(' ');
                if (space is not (40 or 64)) continue;
                var name = row[(space + 1)..];
                if (Matches(name, row[..space], out _)) names.Add(name);
            }
        }
        var kept = Path.Combine(git, "refs", "fumo", "kept");
        WorkspaceFiles.NoLinksBelow(git, kept);
        if (!Present(kept)) return names.Count;
        foreach (var time in new DirectoryInfo(kept).EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (!ValidTime(time.Name, out _)) continue;
            WorkspaceFiles.NoLinks(time.FullName);
            foreach (var view in time.EnumerateDirectories())
            {
                ct.ThrowIfCancellationRequested();
                if (!ValidView(view.Name)) continue;
                WorkspaceFiles.NoLinks(view.FullName);
                foreach (var entry in view.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ValidOid(entry.Name)) continue;
                    var name = $"{Prefix}{time.Name}/{view.Name}/{entry.Name}";
                    // Loose refs shadow packed refs even when the new value no longer matches.
                    names.Remove(name);
                    WorkspaceFiles.NoLinks(entry.FullName);
                    if (MatchesLooseFile(entry, entry.Name)) names.Add(name);
                }
            }
        }
        return names.Count;
    }

    private static bool MatchesLooseFile(FileInfo file, string oid)
    {
        if (file.Length < oid.Length || file.Length > oid.Length + 2) return false;
        RequireRegularFile(file.FullName);
        var value = File.ReadAllText(file.FullName);
        return value == oid || value == oid + "\n" || value == oid + "\r\n";
    }

    // File.Exists conflates a missing namespace (zero) with access denied (unavailable).
    private static bool Present(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void RequireRegularFile(string path)
    {
        if (PlatformFs.TryGetNonRegularFileKind(path, out _, followSymlinks: false))
            throw new IOException("工作区引用不是普通文件。");
    }

    private static bool Recoverable(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidOperationException or NotSupportedException or ArgumentException or System.Security.SecurityException or
        System.ComponentModel.Win32Exception or System.Text.Json.JsonException;
}
