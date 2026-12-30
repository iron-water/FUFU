using System.Globalization;
using System.Text;
using Fumo.Kernel;

namespace Fumo;

// Only the recorded root repository is a Git repository from the importer's perspective.
// The view contributes a checked list of tips and a private snapshot of object data.
internal static partial class StarryObjectImport
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const string ImportRefPrefix = "refs/fumo/import/";
    private const string ImportStagePrefix = "fumo-import-";
    private const string OwnershipTokenPrefix = "fumo-import:";
    private sealed record Tips(string Head, string[] All, bool HasBranches);

    internal static async Task<string> ImportForkAsync(WorkspaceRecord source, string from, string protectionRef, CancellationToken ct) =>
        await ImportForkAsync(source, from, protectionRef, null, null, ct);

    internal static async Task<string> ImportForkAsync(WorkspaceRecord source, string from, string protectionRef,
        Action<string>? prepared, Action? notCreated, CancellationToken ct)
    {
        CheckRef(protectionRef, ImportRefPrefix);
        if (!Guid.TryParseExact(protectionRef.AsSpan(ImportRefPrefix.Length), "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("分叉保护引用必须使用唯一的导入事务 ID。");
        var import = new Import(source, id.ToString("N"), ct);
        var tips = import.ReadTips();
        string commit = from == "HEAD" ? tips.Head : Oid(from, import.Width);
        await import.TransferAsync(tips, commit, protectionRef, prepared, notCreated);
        return commit;
    }

    internal static async Task KeepAsync(WorkspaceRecord source, CancellationToken ct)
    {
        var import = new Import(source, null, ct);
        var tips = import.ReadTips();
        await import.TransferAsync(tips, null, null);
    }

    internal static string OwnershipToken(string ownershipId) => OwnershipTokenPrefix + ownershipId + "\n";

    // A source Git path, its commondir target, and its object directory must never resolve to a
    // pool view: Git would then load view-owned config or alternate data during import/recovery.
    internal static (string Git, string Repository, string Common, string Objects) ValidateTrustedGit(
        string gitPath, string repositoryPath, string forbiddenRoot, bool requireExisting)
    {
        if (string.IsNullOrWhiteSpace(gitPath) || string.IsNullOrWhiteSpace(repositoryPath) ||
            !Path.IsPathFullyQualified(gitPath) || !Path.IsPathFullyQualified(repositoryPath))
            throw new IOException("缺少独立可信的根仓库，不能导入视图对象。");
        string git = WorkspaceFiles.Full(gitPath);
        string repository = WorkspaceFiles.Full(repositoryPath);
        string forbidden = WorkspaceFiles.Full(forbiddenRoot);
        string realForbidden = PlatformFs.ResolveRealPath(forbidden);
        bool InViews(string path) => WorkspaceFiles.Within(path, forbidden) ||
            WorkspaceFiles.Within(PlatformFs.ResolveRealPath(path), realForbidden) ||
            WorkspaceFiles.Within(PlatformFs.ResolveRealPath(path), forbidden);
        WorkspaceFiles.NoLinks(git);
        WorkspaceFiles.NoLinks(repository);
        if (InViews(git))
            throw new IOException("根仓库 Git 路径不能指向工作区池视图，拒绝加载视图配置。");
        string common = git;
        string marker = Path.Combine(git, "commondir");
        if (File.Exists(marker) || PlatformFs.TryReadLinkTarget(marker) is not null)
        {
            WorkspaceFiles.NoLinks(marker);
            string? kind = null;
            if (PlatformFs.IsSymlinkOrReparsePoint(marker) || PlatformFs.TryGetNonRegularFileKind(marker, out kind, followSymlinks: false))
                throw new IOException("根仓库 commondir 不是普通文件。" + (kind is null ? "" : " " + kind));
            var info = new FileInfo(marker);
            if (info.Length is < 1 or > 8192) throw new IOException("根仓库 commondir 长度异常。");
            string text;
            try { text = File.ReadAllText(marker, Utf8).TrimEnd('\r', '\n'); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { throw new IOException("根仓库 commondir 无法读取。", error); }
            if (text.Length == 0 || text.IndexOfAny(['\0', '\r', '\n']) >= 0)
                throw new IOException("根仓库 commondir 无效。");
            common = WorkspaceFiles.Full(Path.Combine(git, text));
            if (InViews(common))
                throw new IOException("根仓库 commondir 不能指向工作区池视图。");
            WorkspaceFiles.NoLinks(common);
        }
        string objects = Path.Combine(common, "objects");
        if (InViews(objects))
            throw new IOException("根仓库对象目录不能指向工作区池视图。");
        WorkspaceFiles.NoLinks(objects);
        WorkspaceFiles.NoLinksBelow(common, objects);
        if (requireExisting && (!Directory.Exists(git) || !Directory.Exists(repository) ||
            !Directory.Exists(common) || !Directory.Exists(objects)))
            throw new IOException("缺少独立可信的根仓库，不能导入视图对象。");
        return (git, repository, common, objects);
    }

    internal static void CleanupOwnedImportArtifacts(string common, string objects, string importId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(objects) || !WorkspaceFiles.Within(objects, common)) return;
        WorkspaceFiles.NoLinksBelow(common, objects);
        string stage = Path.Combine(objects, ImportStagePrefix + importId);
        if (Directory.Exists(stage) && !PlatformFs.IsSymlinkOrReparsePoint(stage) &&
            !PlatformFs.TryGetNonRegularFileKind(stage, out _, followSymlinks: false))
        {
            WorkspaceFiles.NoLinksBelow(objects, stage);
            WorkspaceFiles.DeleteTree(stage);
        }
        string pack = Path.Combine(objects, "pack");
        if (!Directory.Exists(pack) || PlatformFs.IsSymlinkOrReparsePoint(pack) ||
            PlatformFs.TryGetNonRegularFileKind(pack, out _, followSymlinks: false)) return;
        WorkspaceFiles.NoLinksBelow(objects, pack);
        byte[] token = Encoding.ASCII.GetBytes(OwnershipToken(importId));
        foreach (string file in Directory.EnumerateFiles(pack, "*.keep", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            if (!name.StartsWith("pack-", StringComparison.Ordinal) || !name.EndsWith(".keep", StringComparison.Ordinal)) continue;
            string id = name[5..^5];
            if (id.Length is not (40 or 64) || !id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) continue;
            if (PlatformFs.IsSymlinkOrReparsePoint(file) || PlatformFs.TryGetNonRegularFileKind(file, out _, followSymlinks: false)) continue;
            var info = new FileInfo(file);
            if (info.Length != token.Length) continue;
            if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(token)) continue;
            File.Delete(file);
        }
    }

    internal static bool TryDeleteOwnedKeep(string keepPath, string ownershipId)
    {
        if (!File.Exists(keepPath) || PlatformFs.IsSymlinkOrReparsePoint(keepPath) ||
            PlatformFs.TryGetNonRegularFileKind(keepPath, out _, followSymlinks: false)) return false;
        byte[] token = Encoding.ASCII.GetBytes(OwnershipToken(ownershipId));
        var info = new FileInfo(keepPath);
        if (info.Length != token.Length || !File.ReadAllBytes(keepPath).AsSpan().SequenceEqual(token)) return false;
        File.Delete(keepPath);
        return true;
    }

    internal static bool TryDeleteOwnedStage(string stagePath, string ownershipId)
    {
        string expected = ImportStagePrefix + ownershipId;
        if (!WorkspaceFiles.Comparer.Equals(Path.GetFileName(WorkspaceFiles.Full(stagePath)), expected)) return false;
        if (!Directory.Exists(stagePath) || PlatformFs.IsSymlinkOrReparsePoint(stagePath) ||
            PlatformFs.TryGetNonRegularFileKind(stagePath, out _, followSymlinks: false)) return false;
        WorkspaceFiles.DeleteTree(stagePath);
        return true;
    }

    internal static async Task ReleaseImportRefAsync(string git, string repository, string common,
        string importRef, string expectedOid, CancellationToken ct)
    {
        if (!importRef.StartsWith(ImportRefPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(importRef.AsSpan(ImportRefPrefix.Length), "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("无效的导入保护引用。");
        string oid = WorkspaceGit.Oid(expectedOid).ToLowerInvariant();
        WorkspaceFiles.NoLinksBelow(common, Path.Combine(common, importRef));
        string? current = await TryReadDirectRefAsync(git, repository, importRef, ct).ConfigureAwait(false);
        if (current == null) return;
        if (!string.Equals(current, oid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("导入保护引用当前对象 ID 与原事务不一致，拒绝删除：" + importRef);
        string transaction = "start\noption no-deref\ndelete " + importRef + " " + oid + "\nprepare\ncommit\n";
        await WorkspaceGit.Run(git, repository, ["--no-replace-objects", "update-ref", "--stdin"], ct,
            input: Encoding.ASCII.GetBytes(transaction)).ConfigureAwait(false);
    }

    private static async Task<string?> TryReadDirectRefAsync(string git, string repository, string reference, CancellationToken ct)
    {
        string output = await WorkspaceGit.Text(git, repository,
            ["--no-replace-objects", "for-each-ref", "--format=%(refname)%00%(objectname)%00%(symref)", reference], ct).ConfigureAwait(false);
        foreach (string raw in output.Split('\n'))
        {
            string row = raw.TrimEnd('\r');
            if (row.Length == 0) continue;
            string[] parts = row.Split('\0');
            if (parts.Length != 3 || parts[0] != reference) continue;
            if (parts[2].Length != 0) throw new InvalidDataException("导入保护引用不是直接引用，拒绝删除：" + reference);
            return parts[1];
        }
        return null;
    }

    private static string Oid(string value, int width) => value.Length == width && value.All(char.IsAsciiHexDigit) && value.Any(c => c != '0')
        ? value.ToLowerInvariant() : throw new InvalidDataException("无效的 Git 对象 ID，保留原工作区。");

    private static void CheckRef(string name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length > 4096 ||
            name.Contains("..", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal) ||
            name.Any(c => char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\' or '"' or '<' or '>' or '|') ||
            name.Split('/').Any(p => p.Length == 0 || p.StartsWith('.') || p.EndsWith('.') || p.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Git 引用名无效或不属于指定的命名空间。");
    }

    private sealed partial class Import
    {
        private readonly WorkspaceRecord source;
        private readonly CancellationToken ct;
        private readonly string view, git, common, objects, viewId, baseCommit, sourceGit, repository, ownershipId;
        internal readonly int Width;

        internal Import(WorkspaceRecord record, string? importId, CancellationToken token)
        {
            source = record;
            ct = token;
            ct.ThrowIfCancellationRequested();
            view = WorkspaceFiles.Full(source.Identity.ViewRoot);
            viewId = Path.GetFileName(view).ToLowerInvariant();
            if (!WorkspaceFiles.ShortId(viewId) || string.IsNullOrEmpty(Path.GetDirectoryName(view)))
                throw new IOException("缺少独立可信的根仓库，不能导入视图对象。");
            string views = Path.GetDirectoryName(view)!;
            WorkspaceFiles.Direct(view, views);
            ownershipId = importId ?? Guid.NewGuid().ToString("N");
            var layout = ValidateTrustedGit(source.SourceGit, source.Repository, views, requireExisting: true);
            sourceGit = layout.Git;
            repository = layout.Repository;
            if (WorkspaceFiles.Within(repository, views))
                throw new IOException("根仓库工作树不能指向工作区池视图。");
            common = layout.Common;
            objects = layout.Objects;
            Width = WorkspaceGit.Oid(source.Identity.BaseCommit ?? "").Length;
            baseCommit = Oid(source.Identity.BaseCommit!, Width);
            git = Path.Combine(view, ".git");
        }

        private string ReadLine(string path, int limit = 8192)
        {
            using var file = OpenViewFile(view, path);
            if (file.Length < 1 || file.Length > limit) throw new InvalidDataException("Git 元数据长度异常。");
            byte[] bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            string value = Utf8.GetString(bytes);
            if (value.EndsWith('\n')) value = value[..^1];
            if (value.EndsWith('\r')) value = value[..^1];
            if (value.IndexOfAny(['\0', '\n', '\r']) >= 0) throw new InvalidDataException("Git 元数据含有额外记录。");
            return value;
        }

        // ReadLine() can allocate an arbitrarily large string on a corrupt packed-refs file.
        private static IEnumerable<string> RefLines(StreamReader reader)
        {
            var line = new StringBuilder();
            int c;
            while ((c = reader.Read()) != -1)
            {
                if (c == '\n')
                {
                    yield return line.ToString().TrimEnd('\r');
                    line.Clear();
                    continue;
                }
                if (line.Length >= 8192) throw new InvalidDataException("packed-refs 行长度超限。");
                line.Append((char)c);
            }
            if (line.Length != 0) yield return line.ToString();
        }

        internal Tips ReadTips()
        {
            ct.ThrowIfCancellationRequested();
            RequireDirectory(view);
            RequireDirectory(git);
            RequireDirectory(Path.Combine(git, "refs"));
            RequireDirectory(Path.Combine(git, "objects"));
            if (Present(Path.Combine(git, "commondir")) || Present(Path.Combine(git, "reftable")) ||
                Present(Path.Combine(git, "HEAD.lock")) || Present(Path.Combine(git, "packed-refs.lock")))
                throw new IOException("视图不是独立的文件引用库，或存在进行中的引用更新。");
            // Never pass this path to Git. Compare the single entry to the trusted spelling,
            // without resolving or probing any path supplied by the view.
            string alternate = ReadLine(Path.Combine(git, "objects", "info", "alternates"), 65536);
            if (!WorkspaceFiles.Comparer.Equals(alternate.Replace(Path.DirectorySeparatorChar, '/'), objects.Replace(Path.DirectorySeparatorChar, '/')))
                throw new InvalidDataException("视图 alternates 必须且只能直接指向根仓库对象目录。");

            var heads = new Dictionary<string, string>(StringComparer.Ordinal);
            var packed = Path.Combine(git, "packed-refs");
            if (Present(packed))
            {
                using var file = OpenViewFile(view, packed);
                using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
                foreach (string row in RefLines(reader))
                {
                    ct.ThrowIfCancellationRequested();
                    if (row.StartsWith('#')) continue;
                    if (row.StartsWith('^')) { _ = Oid(row[1..], Width); continue; }
                    if (row.Length <= Width || row[Width] != ' ') throw new InvalidDataException("视图 packed-refs 已损坏。");
                    string id = Oid(row[..Width], Width), name = row[(Width + 1)..];
                    CheckRef(name, "refs/");
                    if (name.StartsWith("refs/heads/", StringComparison.Ordinal) && !heads.TryAdd(name, id))
                        throw new InvalidDataException("视图中存在重复的分支记录。");
                }
            }
            string branchRoot = Path.Combine(git, "refs", "heads");
            if (Present(branchRoot)) ReadBranches(branchRoot, "refs/heads/", heads);
            string head = ReadLine(Path.Combine(git, "HEAD"));
            if (head.StartsWith("ref: ", StringComparison.Ordinal))
            {
                string name = head[5..];
                CheckRef(name, "refs/heads/");
                if (!heads.TryGetValue(name, out head!)) throw new InvalidDataException("视图 HEAD 没有对应的本地分支。");
            }
            else head = Oid(head, Width);
            return new(head, heads.Values.Append(head).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), heads.Count != 0);
        }

        private void ReadBranches(string path, string prefix, Dictionary<string, string> heads)
        {
            var pending = new Stack<(string Path, string Prefix)>();
            pending.Push((path, prefix));
            while (pending.TryPop(out var parent))
            {
                foreach (var item in Children(parent.Path))
                {
                    string name = parent.Prefix + item.Name;
                    CheckRef(name, "refs/heads/");
                    if (item is DirectoryInfo) pending.Push((item.FullName, name + "/"));
                    else heads[name] = Oid(ReadLine(item.FullName), Width); // loose refs override packed refs
                }
            }
        }

        private void Recheck(Tips before)
        {
            Tips after = ReadTips();
            if (after.Head != before.Head || before.HasBranches != after.HasBranches || !after.All.SequenceEqual(before.All))
                throw new IOException("导入期间视图 HEAD 或分支发生变化，保留原工作区并重试。");
        }

        internal async Task TransferAsync(Tips before, string? fork, string? protectionRef,
            Action<string>? prepared = null, Action? notCreated = null)
        {
            string[] tips = fork == null ? before.All : [fork];
            // A detached, untouched view contributes no new commits. Its trusted base
            // already has a pool pin. A local branch must be considered independently.
            bool unchanged = (fork ?? before.Head) == baseCommit && (fork != null || !before.HasBranches);
            await CopyLfsAsync();
            if (unchanged && fork == null) { Recheck(before); return; }
            string? stage = null, keep = null;
            try
            {
                if (!unchanged)
                {
                    stage = Path.Combine(objects, ImportStagePrefix + ownershipId);
                    Directory.CreateDirectory(stage);
                    keep = await ImportObjectsAsync(stage, tips, ownershipId);
                }
                var refs = new Dictionary<string, string>(StringComparer.Ordinal);
                if (fork != null) refs.Add(protectionRef!, fork);
                else
                {
                    string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                    foreach (string id in await UnprotectedAsync(stage!, tips))
                        refs.Add($"refs/fumo/kept/{timestamp}/{viewId}/{id}", id);
                }
                Recheck(before);
                if (fork != null)
                {
                    if (await RefExistsAsync(protectionRef!)) throw new IOException("导入保护引用已存在，拒绝覆盖或删除：" + protectionRef);
                    prepared?.Invoke(fork);
                    try { await ProtectAsync(refs); }
                    catch
                    {
                        notCreated?.Invoke();
                        throw;
                    }
                }
                else if (refs.Count != 0) await ProtectAsync(refs);
            }
            finally
            {
                try { if (keep != null) TryDeleteOwnedKeep(keep, ownershipId); }
                finally { if (stage != null) TryDeleteOwnedStage(stage, ownershipId); }
            }
            if (fork == null) Recheck(before);
        }

        private async Task<bool> RefExistsAsync(string reference)
        {
            string output = await GitTextAsync(["for-each-ref", "--format=%(refname)", reference]);
            foreach (string raw in output.Split('\n'))
                if (raw.TrimEnd('\r') == reference) return true;
            return false;
        }
    }
}
