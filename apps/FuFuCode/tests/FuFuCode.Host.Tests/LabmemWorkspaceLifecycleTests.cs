using Fumo;
using Fumo.Kernel;
using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Daemon;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class LabmemWorkspaceLifecycleTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var temp = Directory.CreateTempSubdirectory("lab-life-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            var data = Path.Combine(temp, "data");
            var file = Path.Combine(source, "base");
            File.WriteAllText(file, "old");
            File.WriteAllText(Path.Combine(source, "delete-me"), "delete");
            ConfigureCheck(source);
            await Git(source, "init", "--quiet", "--template=", "--initial-branch=main");
            await Git(source, "add", "--", ".fumo/workspace.json", "base", "delete-me");
            await Git(source, "commit", "--quiet", "-m", "fixture");
            var seed = await Git(source, "rev-parse", "HEAD");
            var index = File.ReadAllBytes(Path.Combine(source, ".git", "index"));
            var logical = LabmemWorkspace.Open(data, source, "logical");
            checks.Equal(CheckpointBackends.Refs, logical.Backend, "Starry is the only team backend");
            checks.Throws<InvalidDataException>(() => LabmemWorkspace.Open(data, source, "missing", initialize: false),
                "resume never recreates a missing team from the source");
            using (var parent = logical.ForkLogical("parent"))
            {
                checks.Check(!Directory.Exists(parent.Root) && !Directory.Exists(Path.Combine(source, ".git", "worktrees")),
                    "no user worktree registration or private checkout");
                File.WriteAllText(Path.Combine(await parent.GetExecutionRootAsync(), "base"), "child");
                parent.Checkpoint();
                checks.Check(logical.PublishRetained(parent, logical.Head).Published, "team CAS retains the logical state");
            }
            var restarted = LabmemWorkspace.Open(data, source, "logical", initialize: false);
            using (var resumed = restarted.Resume("parent"))
            {
                checks.Equal(restarted.Head, resumed.Current, "logical binding and head survive restart");
                resumed.Destroy();
            }
            checks.Check(File.ReadAllText(file) == "old" && index.SequenceEqual(File.ReadAllBytes(Path.Combine(source, ".git", "index"))) &&
                await Git(source, "rev-parse", "HEAD") == seed, "private checkpoints/publications never touch checkout, HEAD or index");

            Directory.CreateDirectory(Path.Combine(source, ".git", "info"));
            File.WriteAllText(Path.Combine(source, ".git", "info", "exclude"), "/private.tmp\n");
            var root = LabmemWorkspace.Open(data, source, "export");
            using var member = root.ForkLogical("writer");
            checks.Throws<IOException>(() => root.RetireStorage(), "live member directory prevents storage deletion");
            var initial = root.Head;
            string? older = null;
            if (root.Backend == CheckpointBackends.Refs)
            {
                File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "base"), "published-before-export");
                older = member.Checkpoint();
                checks.Check(root.PublishRetained(member, initial).Published && root.Head == older,
                    "first published checkpoint starts as a protected branch tip");
                // Stand well outside Store's normal KeepLast window, without a board or child pin.
                File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "base"), "intermediate");
                for (var i = 0; i < 33; i++) { File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "base"), $"intermediate-{i}"); member.Checkpoint(); }
            }
            File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "base"), "parent");
            var child = root.Child("child", member.Checkpoint());
            using (var view = child.ForkLogical("worker"))
            {
                File.WriteAllText(Path.Combine(await view.GetExecutionRootAsync(), "base"), "sealed");
                view.Checkpoint();
                checks.Check(child.Publish(view, child.Head).Published && !member.RefreshFrom(child.Head).HasConflicts,
                    "nested merge uses the parent checkpoint instead of the original team baseline");
                view.Destroy();
            }
            child.RetireChild();
            File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "new file.txt"), "new");
            File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "private.tmp"), "do not export");
            File.Delete(Path.Combine(await member.GetExecutionRootAsync(), "delete-me"));
            member.Checkpoint();
            checks.Check(root.PublishRetained(member, root.Head).Published, "publish seals an exportable team revision");
            File.WriteAllText(Path.Combine(await member.GetExecutionRootAsync(), "base"), "not published");
            var generation = root.Head;
            var stray = Path.Combine(source, "parallel");
            File.WriteAllText(stray, "user");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "untracked user changes block export");
            await Git(source, "add", "--", "parallel");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "staged user changes block export");
            checks.Check(await Git(source, "rev-parse", "HEAD") == seed && await Git(source, "diff", "--cached", "--name-only") == "parallel",
                "rejected export leaves the user index untouched");
            await Git(source, "restore", "--staged", "--", "parallel");
            File.Delete(stray);
            File.WriteAllText(file, "unstaged");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "unstaged user changes block export");
            File.WriteAllText(file, "old");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, initial), "stale team generation rejected");
            var reopened = LabmemWorkspace.Open(data, source, "export", initialize: false);
            if (older != null)
            {
                reopened.ReleaseExportedPublications(generation); // failed export, no durable matching binding
                reopened.CollectGarbage();
                var historical = reopened.Child("history", older);
                using (var inspect = historical.ForkLogical("inspect"))
                {
                    // Reading with a command slot would independently retain the old generation after the board unpins it.
                    using var reader = new StreamReader(inspect.Project.Store.OpenRead(new(inspect.Current), "base"));
                    checks.Equal("published-before-export", reader.ReadToEnd(),
                        "an older published tree survives restart, failed export and GC past KeepLast");
                    inspect.Destroy();
                }
                historical.RetireChild();
                checks.Check(reopened.TryPinReference("keep-after-export", older), "the board independently references that same published tip");
            }
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "Git export requires clean evidence");
            await VerifyAsync(root, generation);
            var commit = await root.ExportAsync(source, generation);
            checks.Check((await Git(source, "log", "-1", "--format=%B")).Contains("StateId: " + root.Project.Store.GetStateId(new(generation)).Value),
                "the export includes the checked immutable StateId");
            checks.Check(await Git(source, "rev-parse", "HEAD") == commit && await Git(source, "rev-parse", "HEAD^") == seed &&
                await Git(source, "status", "--porcelain") == "" && File.ReadAllText(file) == "sealed" &&
                File.ReadAllText(Path.Combine(source, "new file.txt")) == "new" && !File.Exists(Path.Combine(source, "delete-me")),
                "export fast-forwards exactly the published change set, not live edits");
            checks.Check(!Path.Exists(Path.Combine(source, "private.tmp")), "destination's private excludes survive export");
            await checks.ThrowsAsync<InvalidOperationException>(() => root.ExportAsync(source, generation), "no duplicate export commit");
            await checks.ThrowsAsync<InvalidOperationException>(() => restarted.ExportAsync(source, restarted.Head), "drifted user HEAD rejected");

            if (older != null)
            {
                var unmerged = reopened.Child("unmerged", generation);
                using (var draft = unmerged.ForkLogical("draft"))
                {
                    var nestedPath = Path.Combine(await draft.GetExecutionRootAsync(), "base");
                    File.WriteAllText(nestedPath, "nested sealed");
                    var sealedDraft = draft.Checkpoint();
                    File.WriteAllText(nestedPath, "nested unpublished");
                    reopened.ReleaseExportedPublications(generation);
                    reopened.ReleaseExportedPublications(generation); // a retry must not release a different owner
                    reopened.CollectGarbage();
                    var stillPinned = reopened.Child("board-pinned", older);
                    checks.Equal(older, stillPinned.Head, "successful export releases no board-owned reference");
                    stillPinned.RetireChild();
                    reopened.ReleaseReference("keep-after-export", older);
                    reopened.CollectGarbage();
                    checks.Throws<InvalidOperationException>(() => reopened.Child("expired", older),
                        "once exported and unpinned the older tip is eligible for ordinary Store expiration");
                    checks.Check(reopened.Head == generation && unmerged.Head == generation && draft.Current == sealedDraft &&
                        File.ReadAllText(nestedPath) == "nested unpublished" && File.ReadAllText(Path.Combine(await member.GetExecutionRootAsync(), "base")) == "not published",
                        "export cleanup preserves both branches, nested checkpoints and unsealed working files");
                    draft.Destroy();
                }
                unmerged.RetireChild();
            }
            using (var created = root.ForkLogical("transient")) checks.Check(created.IsLogical, "logical lease");
            {
                // Do not accidentally pin the orphan with an idle execution slot.
                var tools = new ProductionToolDispatcher(root.MemberRoot("transient")) { LogicalLeaseFactory = () => root.Resume("transient") };
                var edit = await tools.DispatchAsync(new("orphan", "write_file", """{"path":"orphan","content":"retained"}"""));
                checks.Check(edit.Success, "orphan generation created by logical write");
            }
            using var transient = root.Resume("transient");
            var orphan = transient.Checkpoint();
            checks.Check(root.TryPinReference("first", orphan) && root.TryPinReference("second", orphan), "board pins use independent owners");
            transient.Destroy();
            root.ReleaseReference("first", orphan);
            root.CollectGarbage();
            var retained = root.Child("retained", orphan);
            checks.Equal(orphan, retained.Head, "second board pin preserves the retired generation");
            retained.RetireChild();
            root.ReleaseReference("second", orphan);
            root.CollectGarbage();
            if (root.Backend == CheckpointBackends.Refs)
                checks.Check(!root.TryPinReference("gone", orphan), "last release allows Store garbage collection");
            member.Destroy();
            root.RetireStorage();
            restarted.RetireStorage();
            checks.Throws<InvalidDataException>(() => LabmemWorkspace.Open(data, source, "export", initialize: false),
                "retirement drops private storage instead of recreating a checkout");
            checks.Equal(commit, await Git(source, "rev-parse", "HEAD"), "retirement does not touch the real repository");
        }
        finally { Starry.Trees.DeleteDirectory(temp); }
    }

    private static void ConfigureCheck(string source)
    {
        var settings = Directory.CreateDirectory(Path.Combine(source, ".fumo"));
        File.WriteAllText(Path.Combine(settings.FullName, "workspace.json"), """{"check":"exit 0","slotCapacity":6}""");
    }

    private static async Task VerifyAsync(WorkspaceBranch root, string generation)
    {
        var check = await root.Project.CheckAsync(new(generation), new(generation), requireClean: true);
        if (!check.CleanSlot || check.Before != check.After || check.ExitCode != 0) throw new InvalidDataException("Invalid clean check");
    }

    public static async Task InterruptedExportAsync()
    {
        var temp = Directory.CreateTempSubdirectory("lab-retry-").FullName;
        try { await InterruptedExportAsync(new Checks(), temp); }
        finally { Starry.Trees.DeleteDirectory(temp); }
    }

    private static async Task InterruptedExportAsync(Checks checks, string temp)
    {
        const string suffix = "store";
        var source = Directory.CreateDirectory(Path.Combine(temp, "git-" + suffix)).FullName;
        var data = Path.Combine(temp, "data-" + suffix);
        var file = Path.Combine(source, "base");
        File.WriteAllText(file, "seed");
        ConfigureCheck(source);
        await Git(source, "init", "--quiet", "--template=", "--initial-branch=main");
        await Git(source, "add", ".fumo/workspace.json", "base");
        await Git(source, "commit", "--quiet", "-m", "fixture");
        var seed = await Git(source, "rev-parse", "HEAD");
        WorkspaceBranch Open(bool initialize = false) => LabmemWorkspace.Open(data, source, "retry",
            initialize: initialize);
        var root = Open(initialize: true);
        var binding = Directory.GetFiles(data, "*.export.json", SearchOption.AllDirectories).Single();
        var location = binding[..^("." + root.Branch + ".export.json").Length];
        var journal = Path.Combine(location, root.Branch + ".export-intent.json");
        var legacy = JsonNode.Parse(File.ReadAllText(binding))!.AsObject();
        legacy.Remove("attempt");
        File.WriteAllText(binding, legacy.ToJsonString());
        using var member = root.ForkLogical("writer");
        var memberRoot = await member.GetExecutionRootAsync();
        string Publish(string content)
        {
            File.WriteAllText(Path.Combine(memberRoot, "base"), content);
            member.Checkpoint();
            checks.Check(root.PublishRetained(member, root.Head).Published, "publish interrupted export fixture");
            return root.Head;
        }
        async Task<string> BlockFastForward(string previous, string generation)
        {
            await VerifyAsync(root, generation);
            // A foreign index lock stops native merge, not our private index or read-only status.
            var indexLock = Path.Combine(source, ".git", "index.lock");
            var before = File.ReadAllText(binding);
            File.WriteAllText(indexLock, "other writer");
            try
            {
                await checks.ThrowsAsync<IOException>(() => root.ExportAsync(source, generation), "Git refuses the final fast-forward");
                checks.Check(File.ReadAllText(indexLock) == "other writer" && File.ReadAllText(binding) == before &&
                    await Git(source, "rev-parse", "HEAD") == previous, "failed merge preserves foreign lock, HEAD and binding");
            }
            finally { File.Delete(indexLock); }
            var intent = JsonNode.Parse(File.ReadAllText(journal))!["intent"]!;
            checks.Check((string?)intent["previous"]!["target"]!["commit"] == previous && (string?)intent["generation"] == generation &&
                (string?)intent["branch"] == root.Branch && !File.Exists(Path.Combine(location, "export-" + (string?)intent["attempt"] + ".index")),
                "durable prepared intent identifies this team, exact baseline and sealed generation after scratch disposal");
            return intent["commit"]!.GetValue<string>();
        }

        File.WriteAllText(Path.Combine(memberRoot, "omit"), "private");
        var first = Publish("one");
        var info = Directory.CreateDirectory(Path.Combine(source, ".git", "info")).FullName;
        await BlockFastForward(seed, first);
        File.WriteAllText(Path.Combine(info, "exclude"), "/omit\n");
        var previous = await Open().ExportAsync(source, first);
        checks.Check(!File.Exists(journal) && await Git(source, "rev-parse", "HEAD^") == seed && !File.Exists(Path.Combine(source, "omit")),
            "legacy binding and clean old HEAD retry re-evaluate destination excludes");

        var second = Publish("two");
        var commit = await BlockFastForward(previous, second);
        var pending = File.ReadAllText(journal);
        var before = File.ReadAllText(binding);

        {
            // Even the same parent, tree and message are not the prepared commit.
            var tree = await Git(source, "rev-parse", commit + "^{tree}");
            var other = await Git(source, "commit-tree", tree, "-p", previous, "-m", "Labmem: export " + second);
            await Git(source, "merge", "--ff-only", other);
            await checks.ThrowsAsync<InvalidOperationException>(() => Open().ExportAsync(source, second), "unrelated direct successor rejected");
            checks.Equal(other, await Git(source, "rev-parse", "HEAD"), "refused recovery leaves unrelated commit alone");
            await Git(source, "branch", "-m", "unrelated");
            await Git(source, "switch", "-c", "main", previous);
        }

        // Reproduce process loss immediately after fast-forward, before any binding replacement.
        await Git(source, "merge", "--ff-only", commit);
        var reopened = Open();
        reopened.ReleaseExportedPublications(second);
        checks.Check(File.ReadAllText(binding) == before && File.ReadAllText(journal) == pending,
            "reopen and retention do not treat intent as an exported binding");
        await Git(source, "switch", "-c", "other");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, second), "same commit on another branch rejected");
        await Git(source, "switch", "main");
        File.WriteAllText(file, "user edit");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, second), "dirty prepared HEAD rejected");
        checks.Check(File.ReadAllText(file) == "user edit" && File.ReadAllText(binding) == before && File.ReadAllText(journal) == pending,
            "failed reconciliation preserves edits, old binding and evidence");
        File.WriteAllText(file, "two");
        await checks.ThrowsAsync<InvalidOperationException>(() => reopened.ExportAsync(source, first), "stale requested generation cannot replay");
        var wrong = JsonNode.Parse(before)!;
        wrong["target"]!["dirty"] = new JsonArray("different initial edits");
        File.WriteAllText(binding, wrong.ToJsonString());
        await checks.ThrowsAsync<InvalidDataException>(() => reopened.ExportAsync(source, second), "intent cannot borrow a different old binding");
        File.WriteAllText(binding, before);
        var corrupt = JsonNode.Parse(pending)!;
        corrupt["intent"]!["attempt"] = "../other";
        File.WriteAllText(journal, corrupt.ToJsonString());
        await checks.ThrowsAsync<InvalidDataException>(() => reopened.ExportAsync(source, second), "invalid scratch identity rejected");
        File.WriteAllText(journal, pending);

        var decoy = Directory.CreateDirectory(Path.Combine(location + ".views", "export-" + Guid.NewGuid().ToString("N"))).FullName;
        var foreign = location + "." + Guid.NewGuid().ToString("N") + ".index";
        File.WriteAllText(foreign, "not our index");
        checks.Equal(commit, await reopened.ExportAsync(source, second), "explicit retry returns the exact already-applied commit");
        checks.Check(await Git(source, "rev-parse", "HEAD") == commit && await Git(source, "rev-parse", "HEAD^") == previous &&
            !File.Exists(journal) && (string?)JsonNode.Parse(File.ReadAllText(binding))!["generation"] == second &&
            Directory.Exists(decoy) && File.ReadAllText(foreign) == "not our index", "rebind is durable and never sweeps lookalike scratch paths");
        File.WriteAllText(journal, pending); // crash after replacing the binding but before deleting the intent
        checks.Equal(commit, await Open().ExportAsync(source, second), "post-binding cleanup can be replayed once");
        await checks.ThrowsAsync<InvalidOperationException>(() => Open().ExportAsync(source, second), "completed export is not duplicated");
        member.Destroy();

        Directory.Delete(decoy);
        File.Delete(foreign);
        root.RetireStorage();
    }
}
