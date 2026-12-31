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
    private sealed record Rules(Dictionary<string, string[]> Layers, string[] Files, string[] Unreadable);
    private readonly string project;
    private readonly string metadata;
    private readonly Dictionary<string, string[]> layers;
    private readonly HashSet<string> files;
    private readonly ConcurrentDictionary<string, IgnoreStack> cache = new(WorkspaceFiles.Comparer);
    private bool capturing;
    internal HashSet<string> Unreadable { get; }

    internal WorkspaceEntryPolicy(string project, string location, bool fresh)
    {
        this.project = project;
        metadata = Path.Combine(location, "labmem-policy.json");
        capturing = fresh;
        var rules = fresh ? new Rules([], [], []) : WorkspaceFiles.Read<Rules>(metadata);
        layers = new(rules.Layers, WorkspaceFiles.Comparer);
        files = new(rules.Files, WorkspaceFiles.Comparer);
        Unreadable = new(rules.Unreadable, WorkspaceFiles.Comparer);
    }

    internal void Seal()
    {
        _ = ForPath(".gitignore");
        WorkspaceFiles.Save(metadata, new Rules(layers, [.. files], [.. Unreadable]));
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

    internal static bool IgnoreForWatch(string relative)
    {
        var name = Path.GetFileName(relative);
        return IsPrivate(name) || Outputs.Contains(name);
    }

    internal EntryPolicy Classify(string relative)
    {
        var path = relative.Replace(Path.DirectorySeparatorChar, '/');
        var name = Path.GetFileName(path);
        if (IsPrivate(name) || Unreadable.Contains(path)) return EntryPolicy.Exclude;
        return Outputs.Contains(name) || IsIgnored(path) ? EntryPolicy.Derived : EntryPolicy.Track;
    }

    internal void InjectSeeds(string root, CancellationToken ct)
    {
        foreach (var name in Seeds)
        {
            ct.ThrowIfCancellationRequested();
            if (!ForPath(name).IsIgnored(name, isDirectory: false)) continue;
            var source = Path.Combine(project, name);
            if (!File.Exists(source)) continue;
            WorkspaceFiles.NoLinks(project);
            WorkspaceFiles.NoLinksBelow(project, source);
            if (PlatformFs.TryGetNonRegularFileKind(source, out _, followSymlinks: false))
                throw new IOException("工作区种子必须是普通文件。");
            WorkspaceFiles.NoLinks(root);
            var destination = Path.Combine(root, name);
            WorkspaceFiles.NoLinksBelow(root, destination);
            using var input = File.OpenRead(source);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var output = new FileStream(destination, options);
            input.CopyTo(output);
        }
    }
}
