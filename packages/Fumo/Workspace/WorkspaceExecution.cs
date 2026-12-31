using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Starry.Store;

namespace Fumo;

/// <summary>A command or CLI turn owns a slot independently of the short logical editing handle.</summary>
public sealed class WorkspaceExecution : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<WorkspaceExecution, byte> Live = new();
    private readonly ProjectStore project;
    private readonly string branch;
    private readonly SlotLease slot;
    private readonly Lock gate = new();
    private bool disposed;
    private bool following;
    private GenerationId basis;
    private readonly WorkspacePaths paths;
    private readonly WorkspacePaths declared;
    public string Root => slot.Root;
    public string LogicalRoot { get; }
    public string Before { get; }
    public IReadOnlyDictionary<string, string> Ports => new Dictionary<string, string>
    {
        ["FUMO_PORT_START"] = slot.PortStart.ToString(CultureInfo.InvariantCulture),
        ["FUMO_PORT_END"] = slot.PortEnd.ToString(CultureInfo.InvariantCulture)
    };
    public string Redact(string value) => paths.ToLogical(value);
    internal int PathOverlap => Root.Length * 3 + 16;
    internal string MapInput(string value) => paths.ToPhysical(declared.ToPhysical(value));

    private WorkspaceExecution(ProjectStore project, string branch, string root, GenerationId from, SlotLease slot)
    {
        this.project = project;
        this.branch = branch;
        this.slot = slot;
        basis = from;
        Before = from.Value;
        LogicalRoot = root;
        paths = new(ProductionToolDispatcher.LogicalRoot, Root);
        declared = new(root, Root);
        Live.TryAdd(this, 0);
    }
    internal static async ValueTask<WorkspaceExecution> BorrowAsync(ProjectStore project, string branch, string root,
        GenerationId from, CancellationToken ct)
    {
        var key = project.KeyFor(from);
        var slot = await project.Slots.BorrowAsync(from, key, ProjectStore.Cleaning(project.Configuration), branch, false, ct)
            .ConfigureAwait(false);
        try { return new(project, branch, root, from, slot); }
        catch { await slot.DisposeAsync().ConfigureAwait(false); throw; }
    }
    internal static IReadOnlyDictionary<string, string> EnvironmentFor(SlotLease lease, IReadOnlyDictionary<string, string>? source = null)
    {
        Dictionary<string, string> env = new(WorkspaceFiles.Comparer);
        if (source != null) foreach (var item in source) env[item.Key] = item.Value;
        else foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        env["FUMO_PORT_START"] = lease.PortStart.ToString(CultureInfo.InvariantCulture);
        env["FUMO_PORT_END"] = lease.PortEnd.ToString(CultureInfo.InvariantCulture);
        return env;
    }
    internal IReadOnlyDictionary<string, string> EnvironmentWithPorts(IReadOnlyDictionary<string, string>? source) =>
        EnvironmentFor(slot, source);

    // Independent session refs may use the same declared project root.
    internal static bool Active(ProjectStore project, string branch, bool foregroundOnly = false) =>
        Live.Keys.Any(e => e.project == project && e.branch == branch && (!foregroundOnly || !Volatile.Read(ref e.following)));
    public static bool ForegroundActive(string root) => Live.Keys.Any(e => !Volatile.Read(ref e.following) &&
        WorkspaceFiles.Comparer.Equals(root, e.LogicalRoot));
    public void FollowChanges()
    {
        lock (gate)
        {
            if (disposed) return;
            Volatile.Write(ref following, true);
            Push(project.Store.Head(branch));
        }
    }
    internal static void Follow(string root, GenerationId next, WorkspaceExecution? except = null, string? branch = null)
    {
        foreach (var item in Live.Keys)
        {
            if (item == except || !WorkspaceFiles.Comparer.Equals(root, item.LogicalRoot) ||
                (except?.branch ?? branch) is { } expected && item.branch != expected) continue;
            lock (item.gate)
                if (item.following && !item.disposed && item.project.Store.Head(item.branch) == next) item.Push(next);
        }
    }
    private void Push(GenerationId next)
    {
        if (basis == next) return;
        try
        {
            // Do not overwrite local edits made by a detached command. Merge them at capture time.
            if (slot.Current != basis) return;
            slot.Follow(next);
            basis = next;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        { System.Diagnostics.Trace.TraceWarning("Background slot update deferred: " + e.GetType().Name); }
    }
    public string Capture()
    {
        GenerationId current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            current = CaptureLocked();
        }
        Follow(LogicalRoot, current, this);
        return current.Value;
    }
    private GenerationId CaptureLocked()
    {
        var store = project.Store;
        var captured = slot.Capture(CancellationToken.None);
        while (true)
        {
            var current = store.Head(branch);
            if (captured == basis || captured == current) return current;
            var next = captured;
            if (current != basis)
            {
                var result = store.Compose(current, [captured]);
                if (result.Status != ComposeStatus.Composed || result.Head is not { } combined)
                {
                    var pin = new RefName("recovery/" + captured.Value);
                    store.TryUpdateRef(pin, null, captured);
                    throw new IOException($"命令更改与后续编辑冲突，已保留 {pin.Value}。");
                }
                next = combined;
            }
            if (!store.TryUpdateRef(new(branch), current, next)) continue;
            basis = captured;
            return next;
        }
    }
    public async ValueTask DisposeAsync()
    {
        GenerationId after;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        try { after = CaptureLocked(); }
        finally
        {
            try { await slot.DisposeAsync().ConfigureAwait(false); }
            finally { Live.TryRemove(this, out _); }
        }
        Follow(LogicalRoot, after, this);
    }
}

/// <summary>Map only complete root prefixes, including mixed slash, escaped JSON and file URI spellings.</summary>
internal sealed class WorkspacePaths(string logical, string physical)
{
    private readonly Regex input = Pattern(logical);
    private readonly Regex output = Pattern(physical);
    private static Regex Pattern(string root)
    {
        static string Literal(string value) => string.Join(@"[\\/]+", value.Replace('\\', '/').Split('/').Select(Regex.Escape));
        var uri = new Uri(root).AbsoluteUri;
        return new Regex("(?<uri>" + Literal(uri) + ")|" + Literal(root),
            RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(2));
    }
    private static string Map(Regex pattern, string target, string text) => pattern.Replace(text, match =>
    {
        if (match.Groups["uri"].Success) return new Uri(target).AbsoluteUri;
        if (match.Value.Contains("\\\\", StringComparison.Ordinal)) return target.Replace("\\", "\\\\");
        return match.Value.Contains('/') ? target.Replace('\\', '/') : target;
    });
    internal string ToPhysical(string value) => Map(input, physical, value);
    internal string ToLogical(string value) => Map(output, logical, value);
}
