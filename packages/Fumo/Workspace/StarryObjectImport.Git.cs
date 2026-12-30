using System.Diagnostics;
using System.Text;

namespace Fumo;

internal static partial class StarryObjectImport
{
    private sealed partial class Import
    {
        private static MemoryStream Lines(IEnumerable<string> values) => new(Utf8.GetBytes(string.Join('\n', values) + "\n"), false);

        // All subprocesses run at the trusted repository, even for an external shadow gitdir.
        // The only additional object source Git may search is our sanitized private snapshot.
        private async Task GitAsync(string[] args, Stream? input, Stream output, string? snapshot = null,
            bool atomic = false)
        {
            ct.ThrowIfCancellationRequested();
            string gitDir = WorkspaceFiles.Within(sourceGit, repository)
                ? Path.GetRelativePath(repository, sourceGit) : sourceGit;
            var start = WorkspaceGit.StartInfo(null, repository,
                ["--git-dir=" + gitDir, "--work-tree=" + repository, "--no-replace-objects",
                 "-c", "core.fsmonitor=false", "-c", "maintenance.auto=false", "-c", "protocol.allow=never",
                 "-c", "safe.directory=" + sourceGit, .. args], true);
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            if (snapshot != null)
            {
                // Git accepts C-quoted entries. In particular ':' on Unix and ';' on Windows
                // in a project directory must not inject another alternate.
                string quoted = snapshot.Replace(Path.DirectorySeparatorChar, '/').Replace("\\", "\\\\").Replace("\"", "\\\"");
                start.Environment["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = '"' + quoted + '"';
            }
            using var process = Process.Start(start) ?? throw new IOException("无法启动 git。");
            // Once update-ref has started, let its transaction complete or abort normally.
            // Killing it between prepare and commit can leave lock files and an ambiguous result.
            using var stop = (atomic ? CancellationToken.None : ct).Register(Kill);
            void Kill()
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
            async Task Feed()
            {
                using var stdin = process.StandardInput.BaseStream;
                try { if (input != null) await input.CopyToAsync(stdin); }
                catch (IOException) when (process.HasExited) { }
            }
            async Task ReadOutput()
            {
                try { await process.StandardOutput.BaseStream.CopyToAsync(output); }
                catch { Kill(); throw; }
            }
            async Task<string> ReadErrors()
            {
                var buffer = new char[4096];
                var result = new StringBuilder();
                int n;
                while ((n = await process.StandardError.ReadAsync(buffer)) != 0)
                    result.Append(buffer, 0, Math.Min(n, 16384 - result.Length));
                return result.ToString().Trim();
            }
            var stderr = ReadErrors();
            try { await Task.WhenAll(Feed(), ReadOutput(), stderr, process.WaitForExitAsync()); }
            finally { if (!atomic) ct.ThrowIfCancellationRequested(); }
            if (process.ExitCode != 0) throw new WorkspaceGitException(process.ExitCode, await stderr);
        }

        private async Task<string> GitTextAsync(string[] args, Stream? input = null, string? snapshot = null)
        {
            using var bytes = new MemoryStream();
            await GitAsync(args, input, bytes, snapshot);
            return Utf8.GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length)).TrimEnd('\n', '\r');
        }

        private async Task RequireCommitsAsync(string[] tips, string? snapshot = null)
        {
            using var lines = Lines(tips);
            string types = await GitTextAsync(["cat-file", "--batch-check=%(objecttype)"], lines, snapshot);
            var rows = types.Split('\n');
            if (rows.Length != tips.Length || rows.Any(row => row.TrimEnd('\r') != "commit"))
                throw new InvalidDataException("视图分支或指定提交缺失，或指向非提交对象。保留原工作区。");
        }

        private async Task<string?> ImportObjectsAsync(string stage, string[] tips, string ownershipId)
        {
            string snapshot = Path.Combine(stage, "objects");
            Directory.CreateDirectory(snapshot);
            using var input = Lines(tips);
            using var list = new FileStream(Path.Combine(stage, "ids"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            // Ask Git what is missing before reading any view objects. Each pass adds a
            // frontier of missing objects. A tip already pinned for a descendant therefore
            // requires no copy at all, even when the view has a large unrelated history.
            // Positive IDs come from stdin. --not applies to --all, not stdin. The root's
            // shallow file, never a view-supplied boundary, controls the revision walk.
            while (true)
            {
                input.Position = 0;
                list.SetLength(0);
                await GitAsync(["rev-list", "--objects", "--no-object-names", "--missing=print", "--stdin", "--not", "--all"],
                    input, list, snapshot);
                list.Position = 0;
                var missing = new HashSet<string>(StringComparer.Ordinal);
                using (var reader = new StreamReader(list, Utf8, leaveOpen: true))
                {
                    while (reader.ReadLine() is { } row)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (row.StartsWith('?')) missing.Add(Oid(row[1..], Width));
                        else _ = Oid(row, Width);
                    }
                }
                if (missing.Count == 0) break;
                await SnapshotMissingAsync(snapshot, missing);
            }
            if (list.Length == 0)
            {
                await RequireCommitsAsync(tips);
                return null;
            }
            await RequireCommitsAsync(tips, snapshot);
            list.Position = 0;
            string pack = Path.Combine(stage, "transfer.pack");
            using (var output = new FileStream(pack, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await GitAsync(["pack-objects", "--stdout", "--no-reuse-object", "--window=0", "--threads=1", "--quiet"], list, output, snapshot);

            // Validate a non-thin pack *without* access to the snapshot. Git must be able
            // to resolve all referenced objects using this pack and the trusted root alone.
            string packId = Oid(await GitTextAsync(["index-pack", "--strict", "--no-rev-index", "--threads=1", pack]), Width);
            string dir = Path.Combine(objects, "pack");
            Directory.CreateDirectory(dir);
            string destination = Path.Combine(dir, "pack-" + packId);
            string keep = destination + ".keep";
            ct.ThrowIfCancellationRequested();
            // The pack is invisible until its index appears. Never steal or remove a keep
            // owned by a concurrent writer. Stage and destination are on the root's volume.
            byte[] ownershipToken = Encoding.ASCII.GetBytes(OwnershipToken(ownershipId));
            using (var keepFile = new FileStream(keep, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                keepFile.Write(ownershipToken);
            try
            {
                if (!File.Exists(destination + ".pack")) File.Move(pack, destination + ".pack");
                if (!File.Exists(destination + ".idx")) File.Move(Path.ChangeExtension(pack, ".idx"), destination + ".idx");
                await RequireCommitsAsync(tips);
                return keep;
            }
            catch { TryDeleteOwnedKeep(keep, ownershipId); throw; }
        }

        private async Task<string[]> UnprotectedAsync(string stage, string[] tips)
        {
            // A live child lease or cache pin can disappear as soon as its owner exits. It
            // cannot substitute for an independent kept ref. Another view's kept commit
            // might be a descendant expiring tomorrow. Only our own retry can reuse it.
            using var input = Lines(tips);
            using var remaining = new FileStream(Path.Combine(stage, "unprotected"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await GitAsync(["rev-list", "--stdin", "--not", "--exclude=refs/fumo/*", "--all",
                $"--glob=refs/fumo/kept/*/{viewId}/*"], input, remaining);
            remaining.Position = 0;
            using var reader = new StreamReader(remaining, Utf8);
            var needed = new HashSet<string>(tips, StringComparer.Ordinal);
            var results = new List<string>();
            while (reader.ReadLine() is { } row)
            {
                ct.ThrowIfCancellationRequested();
                if (needed.Remove(row)) results.Add(row);
            }
            return results.ToArray();
        }

        private async Task ProtectAsync(Dictionary<string, string> refs)
        {
            foreach (string name in refs.Keys) WorkspaceFiles.NoLinksBelow(common, Path.Combine(common, name));
            // Import IDs belong to a single transaction. Even an equal pre-existing value
            // is a collision. The caller may only release a reference it actually created.
            using var input = Lines(refs.Select(pair => $"create {pair.Key} {pair.Value}"));
            await GitAsync(["update-ref", "--no-deref", "--stdin"], input, Stream.Null, atomic: true);
        }
    }
}
