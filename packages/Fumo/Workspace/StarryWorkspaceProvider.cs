using System.Diagnostics;
using System.Text.Json;
using Starry;

namespace Fumo;

internal sealed record WorkspaceBase(string Key, string Commit, string Git, string Repository, string Objects, string? DerivedFrom,
    string AutoCrlf, string Eol, string[] Dependencies, DateTimeOffset CreatedUtc, DateTimeOffset UsedUtc, long Bytes, int Clones = 0, double CloneSeconds = 0, int Rotations = 0,
    string? CheckoutKey = null);

public sealed class StarryWorkspaceProvider : IWorkspaceForkProvider
{
    public string Name => "starry";

    public async Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild b, CancellationToken ct)
    {
        WorkspaceFiles.Direct(b.ViewRoot, b.Pool.Views);
        var checkout = await StarryCheckout.Capture(b, ct);
        if (!b.Pool.Support.Supported)
        {
            // The service owns this reserved view and retires partial checkouts on failure.
            await checkout.Materialize(b.ViewRoot, ct);
            await WorkspaceDependencies.Inject(b, b.ViewRoot, b.ViewRoot, ct);
            return new(Path.Combine(b.ViewRoot, ".git"));
        }

        var common = checkout.Common;
        var hashes = b.Dependencies.Select(d => d.Hash).ToArray();
        var key = WorkspaceFiles.Hash(JsonSerializer.Serialize(new { git = WorkspaceFiles.Key(common), b.Commit, checkout.Key, hashes }));
        var item = Path.Combine(b.Pool.Bases, key[..10]); var meta = Path.Combine(item, "entry.json"); var tree = Path.Combine(item, "tree");
        WorkspaceBase entry;
        if (File.Exists(meta)) { entry = WorkspaceFiles.Read<WorkspaceBase>(meta); if (entry.Key != key) throw new IOException("基线短 ID 冲突。"); }
        else
        {
            var scratch = b.Pool.Stage(); var work = Path.Combine(scratch, "tree");
            WorkspaceFiles.Save(Path.Combine(scratch, "pin.json"), new PendingPin(common, b.Request.Repository, b.Commit));
            await WorkspaceCache.PinAsync(b.Pool, common, b.Request.Repository, b.Commit, ct);
            try
            {
                var relatives = WorkspaceCache.Bases(b.Pool).Where(e => WorkspaceFiles.Comparer.Equals(e.Git, common)
                    && e.CheckoutKey == checkout.Key && e.Dependencies.SequenceEqual(hashes)).OrderByDescending(e => e.UsedUtc);
                WorkspaceBase? parent = null;
                foreach (var e in relatives)
                {
                    if (!Directory.Exists(e.Objects)) continue; parent ??= e;
                    try { await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository, ["merge-base", "--is-ancestor", e.Commit, b.Commit], ct); parent = e; break; }
                    catch (WorkspaceGitException error) when (error.Code == 1) { /* Not an ancestor; keep the most recent reachable fallback. */ }
                }
                if (parent is null)
                {
                    await checkout.Materialize(work, ct);
                    await WorkspaceDependencies.Inject(b, work, tree, ct);
                }
                else
                {
                    var basis = WorkspaceCache.Tree(b.Pool, parent);
                    bool saturated = WorkspaceFiles.Clone(basis, work, b.Pool, ct, new(basis, tree));
                    await checkout.Materialize(work, ct, derived: true);
                    WorkspaceCache.CountClone(b.Pool, parent, saturated);
                }
                entry = new(key, b.Commit, common, b.Request.Repository, checkout.Objects, parent?.Commit,
                    checkout.AutoCrlf, checkout.Eol, hashes, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    WorkspaceCache.Size(work), CheckoutKey: checkout.Key);
                WorkspaceFiles.Save(Path.Combine(scratch, "entry.json"), entry); Directory.Move(scratch, item);
            }
            catch { await WorkspaceCache.UnpinIfUnused(b.Pool, common, b.Request.Repository, b.Commit); throw; }
            finally { b.Pool.Retire(scratch, b.Pool.Staging); }
        }
        var start = Stopwatch.GetTimestamp();
        var warm = Directory.EnumerateDirectories(b.Pool.Warm, key[..10] + "-*").FirstOrDefault();
        bool overflow = false;
        if (warm is null) overflow = WorkspaceFiles.Clone(tree, b.ViewRoot, b.Pool, ct);
        else { Directory.Move(warm, b.ViewRoot); Trees.RebaseLinksAfterMove(b.ViewRoot, warm, ct); }
        entry = entry with { UsedUtc = DateTimeOffset.UtcNow, CloneSeconds = warm is null ? Stopwatch.GetElapsedTime(start).TotalSeconds : entry.CloneSeconds };
        checkout.ConfigureView(b.ViewRoot);
        WorkspaceCache.CountClone(b.Pool, entry, overflow);
        int k = Math.Min(b.Pool.Options.WarmCount, b.Request.Concurrency);
        if (k > 0 && entry.Clones > 0 && entry.CloneSeconds > 3) WorkspaceCache.Refill(b.Pool, key, k);
        return new(Path.Combine(b.ViewRoot, ".git"), key);
    }

    internal static async Task Checkout(WorkspaceBuild b, string work, CancellationToken ct) =>
        await (await StarryCheckout.Capture(b, ct)).Materialize(work, ct);

    public Task RemoveAsync(WorkspacePool pool, WorkspaceRecord r, CancellationToken ct) { pool.Retire(r.Identity.ViewRoot, pool.Views); return Task.CompletedTask; }
}
internal sealed record PendingPin(string Git, string Repository, string Commit);
