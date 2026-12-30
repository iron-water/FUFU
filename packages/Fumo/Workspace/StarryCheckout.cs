using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Fumo;

// Read source settings once per fork. Only the selected data below may cross the boundary
// into a managed repository. In particular no remote, include, hook or custom filter command
// does; standard git-lfs filter values cross only through the exact whitelist in IsStandardLfs.
internal sealed class StarryCheckout
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly WorkspaceBuild build;
    private readonly byte[] config;
    private readonly bool requiresTrust;
    private const string ViewAttributes = "info/starry-attributes";
    private readonly byte[]? globalAttributes;
    private readonly byte[]? shallow, attributes, exclude, sparsePatterns;
    internal string Common { get; }
    internal string Objects { get; }
    internal string Key { get; }
    internal string AutoCrlf { get; }
    internal string Eol { get; }

    private StarryCheckout(WorkspaceBuild b, string[] paths, Dictionary<string, string> settings,
        bool requiresTrust, byte[]? globalAttributes)
    {
        build = b;
        this.requiresTrust = requiresTrust;
        this.globalAttributes = globalAttributes;
        Common = paths[0];
        Objects = paths[1];
        if (!Directory.Exists(Objects)) throw new IOException("找不到来源对象库：" + Objects);
        shallow = ReadOptional(paths[2]);
        attributes = ReadOptional(paths[3]);
        exclude = ReadOptional(paths[4]);
        sparsePatterns = ReadOptional(paths[5]);
        AutoCrlf = settings.GetValueOrDefault("core.autocrlf", "");
        Eol = settings.GetValueOrDefault("core.eol", "");
        config = Utf8.GetBytes(ViewConfig(settings));
        // Hash even source-only filter settings. A change must not reuse the old smudged
        // bytes through either the exact match or a parent baseline with an unchanged blob.
        Key = WorkspaceFiles.Hash(JsonSerializer.Serialize(new
        {
            version = 3, config = Digest(config), settings = settings.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            globalAttributes = Digest(globalAttributes),
            shallow = Digest(shallow), attributes = Digest(attributes), exclude = Digest(exclude), sparse = Digest(sparsePatterns)
        }));
    }

    private static string? Digest(byte[]? bytes) => bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes));

    private byte[]? ReadOptional(string path)
    {
        // Shared metadata resolves below Common, sparse patterns below the individual Git dir.
        if (!File.Exists(path) && !Directory.Exists(path)) return null;
        WorkspaceFiles.NoLinksBelow(WorkspaceFiles.Within(path, Common) ? Common : build.GitDirectory, path);
        if (PlatformFs.TryGetNonRegularFileKind(path, out var kind)) throw new IOException("Git 元数据不能为特殊文件：" + kind);
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static async Task<StarryCheckout> Capture(WorkspaceBuild b, CancellationToken ct)
    {
        // Ask Git to resolve linked worktrees and external chat repositories. A path containing
        // LF cannot be represented by a single entry in objects/info/alternates.
        var location = WorkspaceGit.Text(b.GitDirectory, b.Request.Repository,
            ["rev-parse", "--path-format=absolute", "--git-common-dir", "--git-path", "objects", "--git-path", "shallow",
                "--git-path", "info/attributes", "--git-path", "info/exclude", "--git-path", "info/sparse-checkout"], ct);
        var lookup = WorkspaceGit.Run(b.GitDirectory, b.Request.Repository,
            ["config", "--includes", "--show-scope", "-z", "--get-regexp",
                @"^(core\.(autocrlf|eol|safecrlf|symlinks|filemode|ignorecase|precomposeunicode|checkroundtripencoding|attributesfile|sparsecheckout|sparsecheckoutcone)|user\.(name|email)|filter\..*\.(clean|process|smudge|required)|lfs\.(storage|fetchinclude|fetchexclude))$"],
            ct, userConfig: true, missingOk: true, useIdentity: false);
        await Task.WhenAll(location, lookup);
        var paths = (await location).Split('\n');
        if (paths.Length != 6) throw new InvalidDataException("Git 未返回完整的仓库元数据路径。");
        for (int i = 0; i < paths.Length; ++i)
        {
            var path = paths[i].TrimEnd('\r');
            if (!Path.IsPathFullyQualified(path) || path.Contains('\r')) throw new InvalidDataException("来源仓库路径无效。");
            paths[i] = WorkspaceFiles.Full(path);
        }
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        var localCommands = new HashSet<string>(StringComparer.Ordinal);
        bool localAttributes = false;
        // --show-scope -z emits scope NUL key LF value NUL, in increasing precedence.
        // Includes retain the scope of the file which included them. Keep the winning scope.
        var fields = Utf8.GetString(await lookup).Split('\0');
        if (fields.Length % 2 != 1 || fields[^1].Length != 0) throw new InvalidDataException("无法识别 Git 配置来源。");
        for (int i = 0; i < fields.Length - 1; i += 2)
        {
            string scope = fields[i], pair = fields[i + 1];
            int lf = pair.IndexOf('\n');
            string name = lf < 0 ? pair : pair[..lf];
            string value = lf < 0 ? "true" : pair[(lf + 1)..];
            settings[name] = value;
            bool local = scope is not ("system" or "global");
            if (name == "core.attributesfile") localAttributes = local;
            if (local && IsCustomFilter(name, value)) localCommands.Add(name);
            else localCommands.Remove(name);
        }
        bool requiresTrust = localCommands.Count != 0;
        if (requiresTrust) RequireTrust(b);
        var global = await ReadAttributesFile(b, settings.GetValueOrDefault("core.attributesfile"), localAttributes, ct);
        return new StarryCheckout(b, paths, settings, requiresTrust, global);
    }

    private static bool IsCustomFilter(string key, string command)
    {
        if (!key.StartsWith("filter.", StringComparison.Ordinal) || key.EndsWith(".required", StringComparison.Ordinal)
            || command.Length == 0) return false;
        // Exact argv spellings installed by git-lfs. Never trust a command by prefix.
        return !IsStandardLfs(key, command);
    }

    private static bool IsStandardLfs(string key, string command) => (key, command) switch
    {
        ("filter.lfs.process", "git-lfs filter-process" or "git-lfs filter-process --skip") => true,
        ("filter.lfs.smudge", "git-lfs smudge -- %f" or "git-lfs smudge --skip -- %f" or "git-lfs smudge %f") => true,
        ("filter.lfs.clean", "git-lfs clean -- %f" or "git-lfs clean %f") => true,
        _ => false
    };

    private static void RequireTrust(WorkspaceBuild b)
    {
        if (b.Request.Trusted?.Invoke() != true)
            throw new UnauthorizedAccessException("仓库本地自定义 Git 过滤器需要先信任来源项目。");
    }

    private static async Task<byte[]?> ReadAttributesFile(WorkspaceBuild b, string? path, bool local, CancellationToken ct)
    {
        if (path == null)
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(xdg)) xdg = Path.Combine(home, ".config");
            if (!Path.IsPathFullyQualified(xdg)) return null;
            path = Path.Combine(xdg, "git", "attributes");
            if (!File.Exists(path)) return null;
        }
        // Let the installed Git resolve its own home and installation-prefix syntax. A
        // relative attributesFile must still refer to the source when --work-tree changes.
        if (path.StartsWith('~') || path.StartsWith("%(prefix)", StringComparison.Ordinal))
        {
            var value = await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository,
                ["config", "--includes", "--path", "-z", "--get", "core.attributesFile"], ct,
                userConfig: true, useIdentity: false);
            path = Utf8.GetString(value).TrimEnd('\0');
        }
        if (path is "" or "/dev/null" || OperatingSystem.IsWindows() && path.Equals("NUL", StringComparison.OrdinalIgnoreCase)) return [];
        var root = Path.GetFullPath(b.Request.Repository);
        var file = Path.GetFullPath(path, root);
        // An untrusted repository cannot nominate an arbitrary host file for copying into the view.
        if (local && b.Request.Trusted?.Invoke() != true)
        {
            WorkspaceFiles.NoLinksBelow(root, file);
            if (WorkspaceFiles.Within(file, b.GitDirectory)) throw new UnauthorizedAccessException("属性文件不能指向私有 Git 元数据。");
        }
        if (PlatformFs.TryGetNonRegularFileKind(file, out var kind)) throw new IOException("Git 属性不能为特殊文件：" + kind);
        try { return await File.ReadAllBytesAsync(file, ct); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    private string ViewConfig(Dictionary<string, string> settings)
    {
        // This is a new files-backend repository, even if the source uses linked worktrees
        // or reftable. Write the local config in one operation, without invoking git per key.
        var text = new StringBuilder("[core]\n");
        bool sha256 = build.Commit.Length == 64;
        text.Append("\trepositoryformatversion = ").Append(sha256 ? '1' : '0').Append('\n');
        text.Append("\tbare = false\n\tlongpaths = true\n\tfsmonitor = false\n\tsplitIndex = false\n");
        text.Append("\thooksPath = ").Append(OperatingSystem.IsWindows() ? "NUL" : "/dev/null").Append('\n');
        if (globalAttributes != null) text.Append("\tattributesFile = .git/").Append(ViewAttributes).Append('\n');
        if (build.Pool.Support.Supported && !OperatingSystem.IsWindows())
            text.Append("\tcheckStat = minimal\n\ttrustctime = false\n");
        foreach (var name in new[] { "autocrlf", "eol", "safecrlf", "symlinks", "filemode", "ignorecase",
            "precomposeunicode", "checkroundtripencoding", "sparsecheckout", "sparsecheckoutcone" })
            Copy("core", name);
        text.Append("[index]\n\tsparse = false\n");
        if (sha256) text.Append("[extensions]\n\tobjectformat = sha256\n");
        if (settings.ContainsKey("user.name") || settings.ContainsKey("user.email"))
        {
            text.Append("[user]\n");
            Copy("user", "name");
            Copy("user", "email");
        }
        // A view is a new repository, so a repository-local `git lfs install --local` would
        // otherwise be lost when the view itself runs git add/diff/publish. Sync only the
        // exact whitelisted standard git-lfs driver values; arbitrary or custom filter
        // commands never cross into the view config.
        bool lfs = false;
        foreach (var (name, key) in new[] { ("clean", "filter.lfs.clean"), ("smudge", "filter.lfs.smudge"), ("process", "filter.lfs.process") })
        {
            if (!settings.TryGetValue(key, out var value) || !IsStandardLfs(key, value)) continue;
            if (!lfs) { text.Append("[filter \"lfs\"]\n"); lfs = true; }
            Append(name, value);
        }
        if (lfs && settings.TryGetValue("filter.lfs.required", out var required) &&
            required.ToLowerInvariant() is "true" or "false" or "yes" or "no" or "on" or "off" or "1" or "0")
            Append("required", required);
        return text.ToString();

        void Copy(string section, string name)
        {
            if (settings.TryGetValue(section + "." + name, out var value)) Append(name, value);
        }
        void Append(string name, string value)
        {
            if (value.Contains('\r')) throw new InvalidDataException("无效的 Git 配置值：" + name);
            text.Append('\t').Append(name).Append(" = \"").Append(value.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\n", "\\n").Replace("\t", "\\t").Replace("\b", "\\b")).Append("\"\n");
        }
    }

    internal void ConfigureView(string work)
    {
        WorkspaceFiles.NoLinks(work);
        var git = Path.Combine(work, ".git");
        WorkspaceFiles.NoLinksBelow(work, git);
        foreach (string dir in new[] { "objects/info", "objects/pack", "refs/heads", "refs/tags", "info" })
        {
            var path = Path.Combine(git, dir);
            WorkspaceFiles.NoLinksBelow(work, path);
            Directory.CreateDirectory(path);
        }
        Write("config", config);
        Write("objects/info/alternates", Utf8.GetBytes(Objects.Replace(Path.DirectorySeparatorChar, '/') + "\n"));
        Write("shallow", shallow);
        Write("info/attributes", attributes);
        Write(ViewAttributes, globalAttributes);
        Write("info/exclude", exclude);
        Write("info/sparse-checkout", sparsePatterns);
        Write("HEAD", Utf8.GetBytes(WorkspaceGit.Oid(build.Commit) + "\n"));

        void Write(string relative, byte[]? data)
        {
            var path = Path.Combine(git, relative);
            if (data == null) { File.Delete(path); return; }
            // Replace the directory entry even on warm views. Never write through an existing link.
            var temp = path + "." + WorkspaceFiles.Id();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(data);
            File.Move(temp, path, true); // The enclosing view/stage transaction owns cleanup on failure.
        }
    }

    internal async Task Materialize(string work, CancellationToken ct, bool derived = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!derived && Path.Exists(work)) throw new IOException("工作区检出目录已存在：" + work);
        WorkspaceFiles.NoLinks(work);
        Directory.CreateDirectory(work);
        var git = Path.Combine(work, ".git");
        var index = Path.Combine(git, "index");
        WorkspaceFiles.NoLinksBelow(work, index);
        WorkspaceFiles.NoLinksBelow(work, index + ".lock");
        if (derived && !File.Exists(index)) throw new InvalidDataException("基线缺少独立索引。");
        if (derived && build.Dependencies.Length != 0)
        {
            // --reset may replace untracked paths. Never let it write into an injected share,
            // including a read-only junction carried over from the previous baseline.
            var shares = build.Dependencies.SelectMany(d => d.Share);
            var occupied = await WorkspaceGit.Run(build.GitDirectory, build.Request.Repository,
                ["--literal-pathspecs", "ls-tree", "-z", "--name-only", WorkspaceGit.Oid(build.Commit), "--", .. shares], ct);
            if (occupied.Length != 0) throw new IOException("共享目录与受版本控制的内容冲突。");
        }
        ConfigureView(work);
        if (requiresTrust) RequireTrust(build);
        // Use exactly the bytes included in CheckoutKey, at Git's global attributes priority.
        string[] attributesOption = globalAttributes == null ? [] : ["-c", "core.attributesFile=" + Path.Combine(git, ViewAttributes)];
        // Git LFS needs a real directory, not NUL. Keep this hooks directory fresh, empty
        // and scoped to this checkout; it is never written into the view's config.
        var hooks = Path.Combine(git, "starry-hooks-" + WorkspaceFiles.Id());
        WorkspaceFiles.NoLinksBelow(work, hooks);
        if (Path.Exists(hooks)) throw new IOException("检出钩子目录已存在：" + hooks);
        Directory.CreateDirectory(hooks);
        try
        {
            if (Directory.EnumerateFileSystemEntries(hooks).Any())
                throw new IOException("检出钩子目录不为空：" + hooks);
            string[] options = ["--no-replace-objects", .. attributesOption,
                "-c", "core.splitIndex=false", "-c", "index.sparse=false",
                "-c", "core.hooksPath=" + Path.GetFullPath(hooks).Replace('\\', '/'),
                "-c", "submodule.recurse=false", "-c", "index.skipHash=false"];
            // Give Git the trusted source's attributes, filters (including LFS) and promisor
            // remotes. Only the target tree and its own index receive checkout writes. A derived
            // tree starts with the cloned parent index so read-tree removes obsolete tracked files.
            await WorkspaceGit.Run(build.GitDirectory, work,
                [.. options, "read-tree", "--reset", "-u", WorkspaceGit.Oid(build.Commit)],
                ct, index, userConfig: true, useIdentity: false);

            // A missing promisor blob can leave an entry in the index even when read-tree returns
            // success. Check every expected file, allowing only Git's deliberate skip-worktree
            // omissions. Use the same trusted repository and options so sparseCheckout is
            // inherited from the source instead of loading the view's own config.
            byte[] missing = await WorkspaceGit.Run(build.GitDirectory, work,
                [.. options, "ls-files", "-z", "--deleted"],
                ct, index, userConfig: true, useIdentity: false);
            if (missing.Length != 0) throw new InvalidDataException("检出不完整，工作区缺少受控文件。");
        }
        finally
        {
            if (Directory.Exists(hooks))
            {
                WorkspaceFiles.NoLinksBelow(work, hooks);
                WorkspaceFiles.DeleteTree(hooks);
            }
        }
    }
}
