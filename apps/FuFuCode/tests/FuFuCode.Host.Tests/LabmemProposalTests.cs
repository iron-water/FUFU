using Fumo;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;
using Starry.Store;
using System.Text.Json;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class LabmemProposalTests
{
    internal static async Task<TeamResult> ApproveAsync(FumoHostClient client, TeamResult proposal, string memberId)
    {
        var team = proposal.Teams.Single();
        var request = team.Inbox.Single(n => n.Delivery == "proposal_check" && n.Refs![3] == memberId);
        return await client.TeamAsync(new("approve_proposal", team.Id, memberId, Id: request.Id, VerifiedGeneration: request.Refs![2]));
    }

    private sealed class Scenario(Fixture fixture, FumoHostClient client, TeamSnapshot team) : IAsyncDisposable
    {
        internal readonly Fixture Fixture = fixture;
        internal readonly FumoHostClient Client = client;
        internal readonly string Id = team.Id;
        internal readonly string Root = team.Members.Single(m => m.OperatorId == null).Id;
        internal readonly string A = team.Members.Single(m => m.Name == "alice").Id;
        internal readonly string B = team.Members.Single(m => m.Name == "bob").Id;
        internal readonly WorkspaceBranch Workspace = LabmemWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, team.Id, initialize: false);
        internal TeamRuntime Host => Fixture.Runtime.Hub.Teams;
        internal TeamSnapshot Current => Host.FindTeamForMember(A)!;
        internal string Head => Workspace.Head;
        internal SnapshotStore Store => Workspace.Project.Store;
        internal string Journal => Directory.EnumerateFiles(Path.Combine(Fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
        internal TeamEvent[] Events() => File.ReadLines(Journal).Select(s => JsonSerializer.Deserialize<TeamEvent>(s)!).ToArray();
        internal WorkspaceBranch.Lease View(string id) => Workspace.Resume(Host.Binding(id)!.ForkKey!);
        internal string Read(string generation, string path)
        {
            using var stream = Store.OpenRead(new(generation), path);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }
        internal static async Task<Scenario> StartAsync(string check = "exit 0", bool git = false)
        {
            var fixture = await Fixture.CreateAsync();
            var dir = fixture.ProjectDirectory;
            Directory.CreateDirectory(Path.Combine(dir, ".fumo"));
            Directory.CreateDirectory(Path.Combine(dir, "tests"));
            File.WriteAllText(Path.Combine(dir, ".fumo", "workspace.json"), JsonSerializer.Serialize(new
            {
                check, checkShell = "pwsh", checkInputs = new[] { "tests/**/*.txt", "build.ps1" }, slotCapacity = git ? 1 : (int?)null
            }));
            File.WriteAllText(Path.Combine(dir, "lines.txt"), "first\nmiddle\nlast\n");
            File.WriteAllText(Path.Combine(dir, "api.txt"), "original-api\n");
            File.WriteAllText(Path.Combine(dir, "usage.txt"), "ExampleCall()\n");
            File.WriteAllText(Path.Combine(dir, "tests", "baseline.txt"), "existing");
            File.WriteAllText(Path.Combine(dir, "build.ps1"), "exit 0");
            if (git)
            {
                await Git(dir, "init", "--quiet", "--template=", "--initial-branch=main");
                await Git(dir, "add", "--", ".fumo/workspace.json", "lines.txt", "api.txt", "usage.txt", "tests/baseline.txt", "build.ps1");
                await Git(dir, "commit", "--quiet", "-m", "fixture");
            }
            var client = await fixture.ConnectAsync("proposal-acceptance");
            var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(dir, Trust: true, ExecutionMode: "full"));
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "test proposals",
                Tasks: [new("first", "alice", "rw"), new("second", "bob", "rw")]))).Teams.Single();
            await client.TeamAsync(new("wait", team.Id, TimeoutSeconds: 15));
            return new(fixture, client, team);
        }
        internal async Task<string> ChildAsync(string owner, string relation = "subordinate")
        {
            var request = new TeamCommand("summon", Id, Goal: "child", Tasks: [new("child", "reader", "rw") { Relation = relation }]);
            var id = (await Host.ExecuteAsync(request, owner, default)).CreatedMemberIds!.Single();
            await Client.TeamAsync(new("wait", Id, id, TimeoutSeconds: 15));
            return id;
        }
        internal async Task<PureToolResult> ToolAsync(string id, string name, object args)
        {
            Fixture.Model.ToolCalls.Enqueue((name, JsonSerializer.Serialize(args)));
            await Client.TeamAsync(new("send", Id, id, Body: "use " + name));
            await Client.TeamAsync(new("wait", Id, id, TimeoutSeconds: 15));
            var (session, pin) = await Fixture.Runtime.Hub.AcquireAsync(id, default);
            using (pin)
            {
                var events = ((NativeCSharpChatSession)session.Session.Chat).KernelEvents.ReadFull();
                var value = events.LastOrDefault(e => e.Kind == "result" && e.Call?.Name == name)?.Result;
                if (value?.Success != true) throw new InvalidOperationException($"{name} failed for {id}: {value?.Content} {Current.Members.Single(m => m.Id == id).Result}");
                return value;
            }
        }
        internal Task<PureToolResult> WriteAsync(string id, string path, string content) => ToolAsync(id, "write_file", new { path, content });
        internal Task<TeamResult> ProposeAsync(string id) => Host.ExecuteAsync(new("propose", Id) { Summary = "ready" }, id, default);
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Fixture.DisposeAsync();
        }
    }

    internal static async Task ExportAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync(git: true);
        var project = s.Workspace.Project;
        var dir = s.Fixture.ProjectDirectory;
        var seed = await Git(dir, "rev-parse", "HEAD");
        var index = File.ReadAllBytes(Path.Combine(dir, ".git", "index"));
        var initial = new GenerationId(s.Head);
        await using (await project.Slots.BorrowAsync(initial, project.KeyFor(initial))) { } // Warm the only slot.
        await s.WriteAsync(s.A, "published.txt", "ready");
        await s.ProposeAsync(s.A);
        var head = new GenerationId(s.Head);
        var state = s.Store.GetStateId(head).Value;
        var export = new TeamCommand("export", s.Id, s.A);
        var verify = export with { CheckOnly = true };
        checks.Check(project.FindCheckEvidence(head, head) is { CleanSlot: false }, "proposal has only a hot check");
        var missing = await checks.CapturesAsync<InvalidOperationException>(() => s.Host.ExecuteAsync(export, null, default));
        checks.Check(missing?.Message.Contains("--check-only") == true, "ordinary export refuses hot evidence and explains how to recheck");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => s.Host.ExecuteAsync(verify, s.Root, default), "root operator cannot request export checks");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => s.Host.ExecuteExternalAsync(verify, [s.Id], [], default), "attached external operator cannot request export checks");
        checks.Check(project.FindCheckEvidence(head, head, requireClean: true) == null, "refusals never execute the check");
        var intents = s.Events().Count(e => e.Kind == "export_intent");
        var result = await s.Client.TeamAsync(verify);
        var clean = project.FindCheckEvidence(head, head, requireClean: true);
        checks.Check(clean != null && result.Message!.Contains(state), "human check-only reports the clean root StateId");
        // Exercise both mismatches after clean evidence exists, when an accidental export could succeed.
        foreach (var (op, command) in new[]
        {
            (HostProtocol.Ops.Team, verify),
            (HostProtocol.Ops.TeamExportCheck, export),
            (HostProtocol.Ops.TeamExportCheck, verify with { Action = "status" })
        })
        {
            var rejected = await checks.CapturesAsync<HostRequestException>(() => s.Client.RequestAsync<TeamResult>(op, command));
            checks.Check(rejected?.Error.Contains("补验请求与操作不匹配") == true, $"reject mismatched {op} / {command.Action} / {command.CheckOnly}");
        }
        await s.Client.TeamAsync(verify with { MemberId = null });
        checks.Check(project.FindCheckEvidence(head, head, requireClean: true) == clean && s.Head == head.Value &&
            s.Events().Count(e => e.Kind == "export_intent") == intents && s.Events().All(e => e.Kind != "export") &&
            await Git(dir, "rev-parse", "HEAD") == seed && index.SequenceEqual(File.ReadAllBytes(Path.Combine(dir, ".git", "index"))) &&
            await Git(dir, "status", "--porcelain") == "", "repeat check reuses evidence without touching Git, export journal or team head");
        await s.Client.TeamAsync(export);
        checks.Check(await Git(dir, "rev-parse", "HEAD^") == seed && File.ReadAllText(Path.Combine(dir, "published.txt")) == "ready" &&
            (await Git(dir, "log", "-1", "--format=%B")).Contains("StateId: " + state), "separate human export commits the clean StateId");

        // A conflicting observation invalidates even a successful clean rerun for the same state.
        await using (var slot = await project.Slots.BorrowAsync(head, project.KeyFor(head)))
            slot.Record(clean!.Command, clean.Environment, 1, "failure");
        var flaky = await checks.CapturesAsync<InvalidOperationException>(() => s.Host.ExecuteAsync(verify, null, default));
        checks.Check(project.Slots.IsFlaky(new(state)) && flaky?.Message.Contains("不稳定") == true, "flaky checks cannot certify export");

        foreach (var (config, diagnostic) in new[]
        {
            ("{}", "尚未配置"),
            ("""{"check":"exit 23","checkExternal":true}""", "外部状态"),
            ("""{"check":"exit 23"}""", "退出码 23"),
            ("""{"check":"echo changed > api.txt"}""", "改变了源码")
        })
        {
            using var writer = s.Workspace.ForkLogical("config-writer");
            File.WriteAllText(Path.Combine(await writer.GetExecutionRootAsync(), ".fumo", "workspace.json"), config);
            writer.Checkpoint();
            checks.Check(s.Workspace.PublishRetained(writer, s.Head).Published, "fixture advances the root check configuration");
            writer.Destroy();
            var error = await checks.CapturesAsync<InvalidOperationException>(() => s.Host.ExecuteAsync(verify, null, default));
            checks.Check(error?.Message.Contains(diagnostic) == true, $"check-only uses the head configuration and reports {diagnostic}: {error?.Message}");
        }
        // Keep the sole slot busy until the root has moved. No timing assumptions about the shell.
        Task<TeamResult> pending;
        await using (await project.Slots.BorrowAsync(initial, project.KeyFor(initial)))
        {
            checks.Check(s.Store.TryUpdateRef(new(s.Workspace.Branch), new(s.Head), initial), "fixture selects an unchecked head");
            pending = s.Host.ExecuteAsync(verify, null, default);
            checks.Check(!pending.IsCompleted && s.Store.TryUpdateRef(new(s.Workspace.Branch), initial, head), "root advances while check is waiting");
        }
        var stale = await checks.CapturesAsync<InvalidOperationException>(() => pending);
        checks.Check(stale?.Message.Contains("重新补验") == true, "stale clean result cannot certify a different root head");
    }

    internal static async Task BuildAndWipAsync(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) return; // This fixture uses PowerShell's in-process C# compiler.
        const string compiler = "try { Add-Type -Path (Get-ChildItem *.cs).FullName -ErrorAction Stop } catch { exit 17 }";
        await using var s = await Scenario.StartAsync(compiler);
        var before = s.Head;
        await s.WriteAsync(s.A, "left.cs", "public static class SameSymbol { public const int Left = 1; }");
        await s.WriteAsync(s.B, "right.cs", "public static class SameSymbol { public const int Right = 2; }");
        string left, right;
        using (var a = s.View(s.A)) left = a.Current;
        using (var b = s.View(s.B)) right = b.Current;
        checks.Check(s.Head == before && s.Events().All(e => e.Kind is not ("advance" or "propose")) &&
            s.Workspace.Project.FindCheckEvidence(new(before), new(left)) == null &&
            s.Workspace.Project.FindCheckEvidence(new(before), new(right)) == null &&
            s.Current.Members.Count(m => m.HasUnproposedChanges) == 2 && s.Current.Inbox.Count(n => n.Delivery == "unproposed") == 2,
            "02 WIP remains pinned without running any check or proposing");
        var together = s.Store.Compose(new(before), [new(left), new(right)]);
        checks.Check(together.Status == ComposeStatus.Composed, "candidates are textually compatible");
        s.Host.ProposalBatchWindow = TimeSpan.FromSeconds(1);
        var results = await Task.WhenAll(s.ProposeAsync(s.A), s.ProposeAsync(s.B));
        checks.Check(results.Count(r => r.Message!.Contains("已推进")) == 1 && results.Count(r => r.Message!.Contains("退出码 17")) == 1 &&
            s.Events().Any(e => e.Kind == "proposal_split") && s.Head != before && s.Store.GetStateId(new(s.Head)) != together.State &&
            s.Workspace.Project.FindCheckEvidence(new(before), new(s.Head)) is { ExitCode: 0 },
            "01 real compiler rejects incompatible pair, host splits and identifies offender: " + string.Join(" / ", results.Select(r => r.Message)));
    }

    internal static async Task LinesAndQueryAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync();
        await s.ToolAsync(s.A, "read_file", new { path = "lines.txt", start_line = 1, end_line = 1 });
        await s.ToolAsync(s.B, "read_file", new { path = "lines.txt", start_line = 3, end_line = 3 });
        await s.ToolAsync(s.A, "edit_file", new { path = "lines.txt", old_string = "first", new_string = "first-alice" });
        await s.ToolAsync(s.B, "edit_file", new { path = "lines.txt", old_string = "last", new_string = "last-bob" });
        await s.ProposeAsync(s.A);
        var lines = await s.ProposeAsync(s.B);
        checks.Check(lines.Message!.Contains("已推进") && s.Read(s.Head, "lines.txt").Replace("\r", "") == "first-alice\nmiddle\nlast-bob",
            "03 disjoint ranges of one file both advance: " + lines.Message);
        var query = await s.ToolAsync(s.A, "grep_search", new { pattern = "ExampleCall", glob = "*.txt" });
        checks.Check(query.Observed?.Any(o => o.Kind == ObservationKind.Query && o.Tier == ObservationTier.Critical) == true, "full query is critical");
        await s.WriteAsync(s.A, "usage.txt", "Migrated()");
        await s.WriteAsync(s.B, "extra.txt", "ExampleCall()");
        await s.ProposeAsync(s.B);
        var expected = s.Head;
        var rejected = await s.ProposeAsync(s.A);
        checks.Check(s.Head == expected && rejected.Message!.Contains("Query") && rejected.Message.Contains("extra.txt") &&
            s.Current.Inbox.Any(n => n.To == s.A && n.Delivery == "basis_review"), "04 new caller invalidates complete search: " + rejected.Message);
        string generation;
        using (var view = s.View(s.A)) generation = view.Current;
        var evidence = s.Workspace.Project.FindCheckEvidence(new(expected), new(generation));
        checks.Check(s.Read(generation, "extra.txt") == "ExampleCall()" && evidence != null, "rejected member has the checked composition");
        await s.ProposeAsync(s.A);
        checks.Check(s.Head == generation && s.Workspace.Project.FindCheckEvidence(new(expected), new(generation))?.At == evidence!.At,
            "confirmation reuses evidence and cannot bounce on the same edit");
    }

    internal static async Task NestedAsync(Checks checks, bool retire)
    {
        await using var s = await Scenario.StartAsync();
        var child = await s.ChildAsync(s.A);
        checks.Check(s.Host.Binding(child)!.TargetRef != s.Host.Binding(s.A)!.TargetRef &&
            !Directory.Exists(s.Workspace.MemberRoot(s.Host.Binding(child)!.ForkKey!)), "subordinate owns no physical checkout");
        await s.ToolAsync(child, "read_file", new { path = "api.txt" });
        await s.WriteAsync(child, "dependent.txt", "child-change");
        var priorRoot = s.Head;
        var accepted = await s.ProposeAsync(child);
        checks.Check(accepted.Message!.Contains("已推进 scope-") && s.Head == priorRoot, "subordinate advances isolated scope only");
        if (retire) await s.Client.TeamAsync(new("retire", s.Id, child));
        await s.WriteAsync(s.B, "api.txt", "changed-api");
        await s.ProposeAsync(s.B);
        var expected = s.Head;
        var notice = await s.ProposeAsync(s.A);
        var recipient = retire ? s.A : child;
        var request = s.Current.Inbox.Single(n => n.Delivery == "basis_review");
        checks.Check(s.Head == expected && request.To == recipient && request.Body.Contains("original-api") &&
            request.Body.Contains("changed-api") && request.Body.Contains(child), $"05 exact review recipient, retired={retire}: {notice.Message}");
        using (var view = s.View(recipient)) checks.Equal("changed-api", s.Read(view.Current, "api.txt"), "review sees delivered data");
        if (!retire)
        {
            await checks.ThrowsAsync<InvalidOperationException>(() => s.ProposeAsync(s.A), "parent waits for original reader");
            await s.ProposeAsync(child);
        }
        await s.ProposeAsync(s.A);
        checks.Equal("child-change", s.Read(s.Head, "dependent.txt"), "reviewed contribution advances once");
    }

    internal static async Task ReservationAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync();
        await s.ToolAsync(s.A, "read_file", new { path = "api.txt" });
        await s.WriteAsync(s.A, "large.txt", new string('x', 4096));
        for (var i = 1; i <= 3; i++)
        {
            await s.WriteAsync(s.B, "api.txt", "v" + i);
            await s.ProposeAsync(s.B);
            var result = await s.ProposeAsync(s.A);
            checks.Check(result.Message!.Contains("复核"), $"large proposal returned {i} times: {result.Message}");
        }
        await s.WriteAsync(s.B, "four.txt", "waiting");
        var waiting = s.ProposeAsync(s.B);
        await Task.Delay(80);
        checks.Check(!waiting.IsCompleted, "small proposal waits for the reserved turn");
        var resultA = await s.ProposeAsync(s.A).WaitAsync(TimeSpan.FromSeconds(10));
        var resultB = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(resultA.Message!.Contains("已推进") && resultB.Message!.Contains("已推进") && s.Read(s.Head, "large.txt").Length == 4096 &&
            s.Read(s.Head, "four.txt") == "waiting", "06 three returns reserve one advance and release queued submissions");
    }

    internal static async Task RevertAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync();
        await s.WriteAsync(s.B, "api.txt", "temporary");
        await s.ProposeAsync(s.B);
        await s.WriteAsync(s.A, "other.txt", "independent");
        await s.WriteAsync(s.B, "api.txt", "original-api\n");
        await s.ProposeAsync(s.B);
        await s.ProposeAsync(s.A);
        checks.Check(s.Read(s.Head, "api.txt") == "original-api" && s.Read(s.Head, "other.txt") == "independent",
            "07 lineage-based composition does not resurrect reverted content");
    }

    internal static async Task DeliveryAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync();
        var peer = await s.ChildAsync(s.A, "peer");
        checks.Equal(s.Host.Binding(s.A)!.TargetRef, s.Host.Binding(peer)!.TargetRef, "peer shares its sponsor's target ref");
        await s.ToolAsync(s.A, "read_file", new { path = "api.txt" });
        await s.WriteAsync(s.B, "api.txt", "changed-during-command");
        if (OperatingSystem.IsWindows())
        {
            var signal = "fumo-test-" + Guid.NewGuid().ToString("N");
            using var completed = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
            var root = s.Workspace.MemberRoot(s.Host.Binding(s.A)!.ForkKey!);
            var command = s.ToolAsync(s.A, "run_command", new
            {
                command = $"[Threading.EventWaitHandle]::OpenExisting('{signal}').WaitOne(15000); Get-Content api.txt", shell = "pwsh"
            });
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                while (!WorkspaceExecution.ForegroundActive(root)) await Task.Delay(15, limit.Token);
                var response = await s.ProposeAsync(s.B);
                checks.Check(response.Message!.Contains("已推进") && WorkspaceExecution.ForegroundActive(root),
                    "the foreground reader retains its original command slot while a peer advances");
            }
            finally { completed.Set(); }
            var prior = await command;
            checks.Check(prior.Content.Contains("original-api") && s.Fixture.Model.Requests.Any(r =>
                    r.Contains("changed-during-command") && r.Contains("original-api")),
                "OnAfterToolBatch delivers old and new content after the foreground command ends");
            using var view = s.View(s.A);
            checks.Equal("changed-during-command", s.Read(view.Current, "api.txt"), "the notification and the next read use the same state");
        }
        else await s.ProposeAsync(s.B);
        await s.ToolAsync(s.A, "glob_files", new { pattern = "*.txt" });
        await s.WriteAsync(s.A, "own.txt", "own");
        await s.WriteAsync(s.B, "peer.txt", "peer");
        await s.ProposeAsync(s.B);
        var responseA = await s.ToolAsync(s.A, "team", new { action = "propose", summary = "finish", @ref = s.Host.Binding(s.A)!.TargetRef });
        using var parsed = JsonDocument.Parse(responseA.Content);
        var message = parsed.RootElement.GetProperty("message").GetString();
        checks.Check(message!.Contains("探索依据变化") && s.Read(s.Head, "own.txt") == "own" && s.Read(s.Head, "peer.txt") == "peer",
            "an actual model proposal reports changed exploration without blocking advancement: " + message);
    }

    internal static async Task InputsAsync(Checks checks)
    {
        await using var s = await Scenario.StartAsync();
        await s.WriteAsync(s.A, "tests/added.txt", "new");
        var added = await s.ProposeAsync(s.A);
        checks.Check(added.Message!.Contains("已推进"), "08 new check inputs do not require approval");
        await s.WriteAsync(s.A, "tests/baseline.txt", "updated");
        var head = s.Head;
        var modified = await s.ProposeAsync(s.A);
        checks.Check(modified.Teams.Single().Inbox.All(n => n.To != "human"), "submitter cannot see the private approval token");
        var notice = s.Current.Inbox.Single(n => n.Delivery == "proposal_check");
        checks.Check(notice.To == "human" && notice.Body.Contains("tests/baseline.txt") && head == s.Head, "root requires human review of changed tests");
        var command = new TeamCommand("approve_proposal", s.Id, s.A, Id: notice.Id, VerifiedGeneration: notice.Refs![2]);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => s.Host.ExecuteAsync(command, s.Root, default), "root operator cannot impersonate a human");
        await s.Host.ExecuteAsync(command, null, default);
        checks.Equal("updated", s.Read(s.Head, "tests/baseline.txt"), "approval advances exact version");
        var child = await s.ChildAsync(s.A);
        using (var view = s.View(child))
        {
            File.Delete(Path.Combine(await view.GetExecutionRootAsync(), "build.ps1"));
            view.Checkpoint();
        }
        var deleted = await s.ProposeAsync(child);
        var check = deleted.Teams.Single().Inbox.SingleOrDefault(n => n.Delivery == "proposal_check") ??
            s.Current.Inbox.Single(n => n.Delivery == "proposal_check");
        checks.Check(check.To == s.A && check.Body.Contains("build.ps1"), "deletion requires the scope owner");
        var approve = new TeamCommand("approve_proposal", s.Id, child, Id: check.Id, VerifiedGeneration: check.Refs![2]);
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => s.Host.ExecuteAsync(approve, child, default), "a child cannot self-approve");
        var advanced = await s.Host.ExecuteAsync(approve, s.A, default);
        checks.Check(advanced.Message!.Contains("已推进"), "the scope owner can approve the deletion");
    }
}
