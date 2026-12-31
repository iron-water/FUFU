using System.Collections.Concurrent;
using Fumo.Coding;
using Fumo.Kernel;
using Starry;

namespace Fumo;

/// <summary>Team-wide rules come from the project at initial capture, never from a member's writable view.</summary>
internal sealed class WorkspaceEntryPolicy
{
    private static readonly HashSet<string> Outputs = new(WorkspaceFiles.Comparer)
        { "bin", "obj", "target", "node_modules", "__pycache__", ".gradle", ".next" };
    private static readonly HashSet<string> Templates = new(WorkspaceFiles.Comparer)
        { ".env.example", ".env.sample", ".env.template" };
    private static readonly string[] Seeds = [".env", ".env.local"];
    // Only relative ignore layers and path classifications survive reopening. Neither seed bytes
    // nor a redirectable path to the seed source belong in store metadata.
    private sealed record Rules(Dictionary<string, string[]> Layers, string[] Files, WorkspaceConfiguration Configuration, string[] Shared);
    internal string Location { get; }
    internal WorkspaceConfiguration Configuration { get; }
    private readonly GitIgnoreRules track, derived, exclude;
    private readonly HashSet<string> seeds, shared;
    private readonly string project;
    private readonly string metadata;
    private readonly ConcurrentDictionary<string, string[]> layers;
    private readonly HashSet<string> files;
    private readonly ConcurrentDictionary<string, IgnoreStack> cache = new(WorkspaceFiles.Comparer);
    private bool capturing;

    internal WorkspaceEntryPolicy(string project, string location, bool fresh, WorkspaceDependencyKey[]? dependencies)
    {
        this.project = project;
        metadata = Path.Combine(location, "labmem-policy.json");
        capturing = fresh;
        Location = location;
        if (fresh) WorkspaceFiles.NoLinksBelow(project, Path.Combine(project, ".fumo", "workspace.json"));
        // Materialized provider views may receive shared dependencies from an uncommitted
        // project configuration. Preserve the host's exact paths in the sealed policy.
        var rules = fresh ? new Rules([], [], WorkspaceConfiguration.Load(project),
            (dependencies ?? []).SelectMany(d => d.Share).ToArray()) : WorkspaceFiles.Read<Rules>(metadata);
        shared = new(rules.Shared, WorkspaceFiles.Comparer);
        Configuration = rules.Configuration;
        track = GitIgnoreRules.Parse(Configuration.Track ?? []);
        derived = GitIgnoreRules.Parse(Configuration.Derived ?? []);
        exclude = GitIgnoreRules.Parse(Configuration.Exclude ?? []);
        seeds = new(Configuration.Seeds ?? Seeds, WorkspaceFiles.Comparer);
        foreach (var name in seeds) WorkspaceConfiguration.ValidatePath(name);
        layers = new(rules.Layers, WorkspaceFiles.Comparer);
        files = new(rules.Files, WorkspaceFiles.Comparer);
    }

    internal void Seal()
    {
        _ = ForPath(".gitignore");
        WorkspaceFiles.Save(metadata, new Rules(new(layers, WorkspaceFiles.Comparer), [.. files], Configuration, [.. shared]));
        capturing = false;
    }

    private IgnoreStack Load(string directory)
    {
        var inherited = directory.Length == 0 ? IgnoreStack.None : ForPath(directory);
        if (capturing)
        {
            var file = Path.Combine(project, directory, ".gitignore");
            try { _ = File.GetAttributes(file); }
            catch (FileNotFoundException) { return inherited; }
            WorkspaceFiles.NoLinksBelow(project, file);
            if (PlatformFs.TryGetNonRegularFileKind(file, out _, followSymlinks: false))
                throw new IOException("忽略规则必须是普通文件。");
            layers[directory] = File.ReadAllLines(file);
        }
        if (!layers.TryGetValue(directory, out var lines)) return inherited;
        return inherited.With(directory.Length == 0 ? "" : directory + "/", GitIgnoreRules.Parse(lines));
    }

    private IgnoreStack ForPath(string path)
    {
        var slash = path.LastIndexOf('/');
        return cache.GetOrAdd(slash < 0 ? "" : path[..slash], Load);
    }

    // The current Starry callback has no entry kind. Resolve directory-only rules against the
    // initial project when they differ, and conservatively prune new output trees on every fork.
    private bool IsIgnored(string path)
    {
        var rules = ForPath(path);
        if (rules.IsEmpty) return false;
        var directory = rules.IsIgnored(path, isDirectory: true);
        var file = rules.IsIgnored(path, isDirectory: false);
        if (directory == file) return directory;
        if (capturing && File.Exists(Path.Combine(project, path))) files.Add(path);
        return files.Contains(path) ? file : directory;
    }

    private static bool IsPrivate(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        WorkspaceFiles.Comparer.Equals(name, ".vs") || WorkspaceFiles.Comparer.Equals(name, ".idea") ||
        name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) && !Templates.Contains(name);

    private static bool Matches(GitIgnoreRules rules, string path) =>
        rules.Match(path, true) == true || rules.Match(path, false) == true;

    internal EntryPolicy Classify(string relative)
    {
        var path = relative.Replace(Path.DirectorySeparatorChar, '/');
        var name = Path.GetFileName(path);
        if (IsPrivate(name) || seeds.Contains(path) || Matches(exclude, path)) return EntryPolicy.Exclude;
        if (shared.Contains(path)) return EntryPolicy.Derived;
        if (Matches(track, path)) return EntryPolicy.Track;
        return Outputs.Contains(name) || Matches(derived, path) || IsIgnored(path) ||
            Configuration.Dependencies?.Any(d => d.Share.Contains(path, WorkspaceFiles.Comparer)) == true
            ? EntryPolicy.Derived : EntryPolicy.Track;
    }

    internal string SeedIdentity() => WorkspaceFiles.Hash(string.Join('\n', SeedFiles(default).Order(StringComparer.Ordinal)
        .Select(name => name + "\0" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(project, name)))))));

    private IEnumerable<string> SeedFiles(CancellationToken ct)
    {
        foreach (var name in seeds)
        {
            ct.ThrowIfCancellationRequested();
            if (!ForPath(name).IsIgnored(name, isDirectory: false)) continue;
            var source = Path.Combine(project, name);
            if (!File.Exists(source)) continue;
            WorkspaceFiles.NoLinks(project);
            WorkspaceFiles.NoLinksBelow(project, source);
            if (PlatformFs.TryGetNonRegularFileKind(source, out _, followSymlinks: false))
                throw new IOException("工作区种子必须是普通文件。");
            yield return name;
        }
    }

    internal void InjectSeeds(string root, CancellationToken ct)
    {
        // A deleted source seed must not leave a previous borrower's private copy behind.
        WorkspaceFiles.NoLinks(root);
        foreach (var name in seeds)
        {
            var file = Path.Combine(root, name);
            WorkspaceFiles.NoLinksBelow(root, file);
            if (File.Exists(file)) File.Delete(file);
        }
        foreach (var name in SeedFiles(ct))
        {
            var source = Path.Combine(project, name);
            WorkspaceFiles.NoLinks(root);
            var destination = Path.Combine(root, name);
            WorkspaceFiles.NoLinksBelow(root, destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = File.OpenRead(source);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var output = new FileStream(destination, options);
            input.CopyTo(output);
        }
    }
}
