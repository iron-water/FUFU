using global::Fumo;
using global::Fumo.Coding;
using global::Fumo.Kernel;
using Starry.Store;
using System.Security.Cryptography;
using System.Text.Json;
using static global::Fumo.ObservationVerdict;

namespace FuFuCode.Fumo.Tests;

internal static class ObservationReplayTests
{
    // Parse never binds, repairs or appends to a supplied history. SnapshotStore.Open can create
    // locks and resume work, so stage only the immutable generations and format in a private copy.
    public static int Report(string[] args)
    {
        if (args.Length is not (2 or 5)) throw new ArgumentException("Expected events [store candidate target]");
        using var input = File.OpenRead(args[1]);
        var events = KernelEventLog.Parse(input, after: -1);
        if (args.Length == 2) { Print(events, null); return 0; }
        if (!File.Exists(Path.Combine(args[2], "format"))) throw new InvalidDataException("Missing offline store format.");
        var scratch = Directory.CreateTempSubdirectory("observe-");
        try
        {
            Copy(new FileInfo(Path.Combine(args[2], "format")), scratch);
            Copy(new DirectoryInfo(Path.Combine(args[2], "generations")), scratch);
            var replay = new ObservationReplay(SnapshotStore.Open(scratch.FullName), new(args[3]), new(args[4]));
            Print(events, replay);
            return replay.Base is null ? 2 : 0;
        }
        finally { DeleteFixture(scratch); }

        static void Copy(FileSystemInfo item, DirectoryInfo destination)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Links are not valid replay input.");
            if (item is FileInfo file) { file.CopyTo(Path.Combine(destination.FullName, item.Name)); return; }
            var folder = destination.CreateSubdirectory(item.Name);
            foreach (var child in ((DirectoryInfo)item).EnumerateFileSystemInfos()) Copy(child, folder);
        }
    }

    private static void Print(IEnumerable<KernelEvent> events, ObservationReplay? replay)
    {
        var steps = ObservationReplay.ReadSteps(events, replay);
        // No prompts, paths, query strings, content, member identities or IDs in the report.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Steps = steps.Select(s => new { s.Sequence, s.Tool, Items = s.Evaluations?.Select(e => new
            {
                Kind = e.Observation.Kind.ToString(), Tier = e.Observation.Tier.ToString(), Verdict = e.Verdict.ToString()
            }) }),
            Uninstrumented = steps.Count(s => s.Evaluations is null),
            Empty = steps.Count(s => s.Evaluations is { Count: 0 }),
            Rates = ObservationReplay.Summarize(steps)
        }));
    }

    public static async Task RunAsync(Checks checks)
    {
        var home = Directory.CreateTempSubdirectory("obs-");
        try
        {
            var source = home.CreateSubdirectory("source").FullName;
            var file = Path.Combine(source, "lib.cs");
            File.WriteAllText(file, "top\nfirst()\nkeep\nlast()\nend\n");
            File.WriteAllText(Path.Combine(source, "plain.txt"), "old");
            File.WriteAllText(Path.Combine(source, "delete.cs"), "deleted()\n");
            var storage = Path.Combine(home.FullName, "store");
            var branch = WorkspaceBranch.Open(storage, source, "telemetry");
            string root;
            using (var lease = branch.ForkLogical("author")) root = lease.Root;
            var tools = new ProductionToolDispatcher(root) { LogicalLeaseFactory = () => branch.Resume("author") };
            var logPath = Path.Combine(home.FullName, "events.jsonl");
            var log = new KernelEventLog();
            log.Bind(logPath);
            var bus = new CapabilityBus(() => tools.Capabilities, new("test", root))
            {
                WorkspaceEvents = log, Observe = e => log.Append(e)
            };
            var id = 0;
            async Task<PureToolResult> Call(string name, object args, bool success = true)
            {
                var call = new PureToolCall((++id).ToString(), name, JsonSerializer.Serialize(args));
                var result = await bus.DispatchAsync(call);
                if (result.Success != success) throw new CheckFailed(name + " " + result.Content);
                log.Append(new("result", Call: call, Result: result));
                return result;
            }
            var first = await Call("read_file", new { files = new[] { "lib.cs", "lib.cs:2-3", "missing.cs" } });
            checks.Check(first.Observed is [{ Kind: ObservationKind.File },
                { Kind: ObservationKind.FileRange, StartLine: 2, EndLine: 3 }, { Kind: ObservationKind.Absent }]
                && first.Observed.All(o => o.Generation == branch.Head && o.Tier == ObservationTier.Critical),
                "batch reads retain exact ranges and absent paths");
            checks.Check(first.StateAfter == branch.Head && first.Observed![0].Digest == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))),
                "whole file digest and generation captured before writes");
            var absent = await Call("read_file", new { path = "fourth.cs" }, false);
            var edit = await Call("edit_file", new { path = "lib.cs", edits = new[] {
                new { old_string = "top", new_string = "extra\ntop" }, new { old_string = "last()", new_string = "own()" } } });
            checks.Check(edit.Observed is [{ StartLine: 1, EndLine: 1 }, { StartLine: 4, EndLine: 4 }]
                && edit.StateAfter != branch.Head && edit.Observed[1].Generation == branch.Head,
                "sequential matches rewind earlier edits to original coordinates");
            var shifted = await Call("read_file", new { path = "lib.cs", start_line = 3, end_line = 4 });
            var changed = await Call("read_file", new { path = "lib.cs:6" });
            var complete = await Call("grep_search", new { pattern = "first\\(|fourth\\(", type = "cs" });
            var truncated = await Call("grep_search", new { pattern = "\\(", max_matches = 1 });
            checks.Check(complete.Observed is [{ Tier: ObservationTier.Critical, Hits: [{ Path: "lib.cs", Line: 3 }] }]
                && truncated.Observed is [{ Tier: ObservationTier.Exploratory, Hits.Count: 1 }], "search page tracks actual visible hits and truncation");
            var unchanged = await Call("grep_search", new { path = "lib.cs", pattern = "first()", literal = true, ignore_case = true });
            var deleted = await Call("grep_search", new { pattern = "deleted", output_mode = "count" });
            var filtered = await Call("grep_search", new { pattern = "fourth", glob = "*.txt" });
            var list = await Call("list_dir", new { path = "." });
            var glob = await Call("glob_files", new { pattern = "**/*.txt" });
            checks.Check(list.Observed is [{ Tier: ObservationTier.Exploratory, Digest.Length: 64 }]
                && glob.Observed is [{ Tier: ObservationTier.Exploratory, Digest.Length: 64 }], "directory and glob lists carry digests");
            var written = await Call("write_file", new { files = new[] {
                new { path = "mine.cs", content = "created" }, new { path = "plain.txt", content = "my change" } } });
            checks.Check(written.Observed is [{ Kind: ObservationKind.Absent }, { Kind: ObservationKind.File, Digest.Length: 64 }]
                && !Path.Exists(root), "write uses pre-image and no checkout");

            var storeRoot = Directory.EnumerateDirectories(storage).Single(dir => File.Exists(Path.Combine(dir, "format")));
            var store = SnapshotStore.Open(storeRoot);
            var candidate = new GenerationId(written.StateAfter!);
            var basis = new GenerationId(branch.Head);
            var ownOnly = new ObservationReplay(store, candidate, basis);
            checks.Check(ownOnly.Evaluate(first.Observed!).All(e => e.Verdict == Unchanged), "candidate changes alone never invalidate reads");
            async Task<GenerationId> Peer(string member, object args)
            {
                string peerRoot;
                using (var lease = branch.ForkLogical(member)) peerRoot = lease.Root;
                var other = new ProductionToolDispatcher(peerRoot) { LogicalLeaseFactory = () => branch.Resume(member) };
                var sent = await other.DispatchAsync(new(member, "write_file", JsonSerializer.Serialize(args)));
                if (!sent.Success) throw new CheckFailed(sent.Content);
                return new(sent.StateAfter!);
            }
            var target = await Peer("other", new { files = new[] {
                new { path = "lib.cs", content = "peer\ntop\nfirst()\nkeep\nlast()\nmodified\n" },
                new { path = "fourth.cs", content = "fourth()\n" }, new { path = "delete.cs", content = "gone\n" } } });
            var replay = new ObservationReplay(store, candidate, target);
            ObservationVerdict Judge(PureToolResult result) => replay.Evaluate(result.Observed!.Single());
            checks.Check(replay.Base == basis && Judge(shifted) == Unchanged && Judge(changed) == Changed,
                "DiffFile maps reader to common base and ignores offset-only drift");
            checks.Check(replay.Evaluate(edit.Observed!).All(e => e.Verdict == Unchanged), "edits on disjoint lines survive");
            checks.Check(Judge(absent) == Changed && replay.Evaluate(first.Observed![0]) == Changed, "new path and whole-file change invalidate reads");
            checks.Check(Judge(unchanged) == Unchanged && replay.SearchedVersions == 2, "single-file query rescans exactly two changed versions");
            checks.Check(Judge(filtered) == Unchanged && replay.SearchedVersions == 2, "glob excludes all changed paths before opening streams");
            checks.Check(Judge(complete) == Changed && Judge(deleted) == Changed, "new matching files and removed hits invalidate queries");
            checks.Check(Judge(list) == Changed && Judge(glob) == Unchanged, "only matching list entries invalidate directory observations");
            checks.Check(replay.Evaluate(shifted.Observed![0] with { Generation = "" }) == Unknown &&
                replay.Evaluate(Observation.WholeTree(branch.Head)) == RequiresCheck, "unknown snapshot and whole-tree check stay out of rate denominator");
            var inside = await Peer("inside", new { path = "lib.cs", content = "top\nfirst()\nnew\nkeep\nlast()\nend\n" });
            checks.Equal(Changed, new ObservationReplay(store, candidate, inside).Evaluate(shifted.Observed[0]),
                "insertion inside the observed range invalidates it");
            await PhysicalAsync(checks, source, log);
            log.Append(new("result", Call: new("legacy", "read_file", "{}"), Result: new("legacy", true, "old log")));
            var compact = log.Read().First(e => e.Kind == "result");
            checks.Check(compact.Result is { Content.Length: 0, Observed.Count: 3 } && compact.Result.StateAfter == branch.Head,
                "memory slimming preserves observations");
            using var stream = File.OpenRead(logPath);
            var history = KernelEventLog.Parse(stream);
            var steps = ObservationReplay.ReadSteps(history, replay);
            checks.Check(history.First(e => e.Kind == "executed").Result?.Observed?.Count == 3 &&
                steps.Count == history.Count(e => e.Kind == "result") && steps.Count(s => s.Evaluations is null) == 1,
                "disk replay deduplicates markers and labels legacy results");
            var summary = ObservationReplay.Summarize(steps);
            checks.Check(summary.Any(s => s.Tool == "grep_search" && s.Tier == "Critical" && s.Rate == 0.5) &&
                summary.Any(s => s.Tool == "run_command" && s.RequiresCheck == 1 && s.Rate is null), "per-tool denominators exclude unavailable steps");
            Console.WriteLine("SYNTHETIC " + JsonSerializer.Serialize(summary));
            if (Environment.GetEnvironmentVariable("FUMO_OBSERVATION_FIXTURE") is { Length: > 0 } output)
            {
                var destination = Directory.CreateDirectory(output);
                File.Copy(logPath, Path.Combine(destination.FullName, "events.jsonl"));
                File.WriteAllLines(Path.Combine(destination.FullName, "heads.txt"), [candidate.Value, target.Value]);
                Directory.Move(storeRoot, Path.Combine(destination.FullName, "store"));
            }
        }
        finally { DeleteFixture(home); }
    }

    private static void DeleteFixture(DirectoryInfo home)
    {
        foreach (var file in home.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        home.Delete(true);
    }

    private static async Task PhysicalAsync(Checks checks, string root, KernelEventLog log)
    {
        var tools = new ProductionToolDispatcher(root);
        var read = await tools.DispatchAsync(new("physical", "read_file", """{"path":"lib.cs:-2"}"""));
        checks.Check(read.Observed is [{ StartLine: 4, EndLine: 5, Digest.Length: 64 }], "physical tail selector uses actual line numbers");
        var edit = await tools.DispatchAsync(new("regex", "edit_file", """{"path":"lib.cs","old_string":"[a-z]+\\(\\)","regex":true,"replace_all":true,"new_string":"test()"}"""));
        checks.Check(edit.Observed is [{ StartLine: 2, EndLine: 2 }, { StartLine: 4, EndLine: 4 }], "physical replace_all keeps disjoint line ranges");
        var write = await tools.DispatchAsync(new("write", "write_file", """{"files":[{"path":"created.cs","content":"a"},{"path":"plain.txt","content":"b"}]}"""));
        checks.Check(write.Observed is [{ Kind: ObservationKind.Absent }, { Kind: ObservationKind.File, Digest.Length: 64 }], "physical write captures pre-image");
        var grep = await tools.DispatchAsync(new("query", "grep_search", """{"pattern":"test","max_matches":1}"""));
        checks.Check(grep.Observed is [{ Tier: ObservationTier.Exploratory, Hits.Count: 1 }], "physical search uses same paging tier");
        var coding = new CodingToolDispatcher(root, (request, _) => Task.FromResult(new PureToolResult(request.Id, true, "ok")));
        var call = new PureToolCall("command", "run_command", """{"command":"fixture"}""");
        var bus = new CapabilityBus(() => coding.Capabilities.Select(capability => capability with
        {
            Execute = async (c, token) =>
            {
                log.Append(new("before", Call: c) { Checkpoint = "before" });
                var output = await capability.Execute(c, token);
                log.Append(new("checkpoint", Call: c) { Checkpoint = "after" });
                return output;
            }
        }), new("physical", root)) { WorkspaceEvents = log, Observe = e => log.Append(e) };
        var command = await bus.DispatchAsync(call);
        checks.Check(command is { StateAfter: "after", Observed: [{ Generation: "before", Kind: ObservationKind.WholeTree }] },
            "physical command binds only its own checkpoint pair");
        log.Append(new("result", Call: call, Result: command));
    }
}
