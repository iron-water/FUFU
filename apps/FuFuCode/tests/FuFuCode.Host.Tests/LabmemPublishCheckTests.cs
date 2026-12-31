using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmemPublishCheckTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("forged", CapabilityNames.Team,
            """{"action":"publish","memberId":"member","verifiedGeneration":"claimed"}"""), CapabilityNames.Team),
            "a model cannot claim the human verification field");

        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmem-publish-check");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var marker = Path.Combine(fixture.Root, "condition-must-not-run");
        const string criterion = "核对交付报告";
        var doneWhen = $"{criterion}\necho unexpected > \"{marker}\"";
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "publication", DoneWhen: doneWhen,
            Tasks: [new("prepare a candidate", "writer", "rw")]))).Teams.Single();
        var writer = team.Members.Single(m => m.OperatorId == root.Id).Id;
        await client.TeamAsync(new("wait", team.Id, writer));
        var journal = Directory.EnumerateFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl",
            SearchOption.AllDirectories).Single();
        TeamEvent[] Events() => File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<TeamEvent>(line)!).ToArray();
        string Generation() => Events().Last(e => e.Kind == "checkpoint" && e.Notice?.To == writer).Notice!.Refs![1];
        async Task<string> Edit(string value)
        {
            fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = "candidate.txt", content = value })));
            await client.TeamAsync(new("send", team.Id, writer, Body: "change candidate to " + value));
            await client.TeamAsync(new("wait", team.Id, writer));
            return Generation();
        }

        var policy = await client.TeamAsync(new("policy", team.Id, writer, Policy: new(RequirePublishCheck: true)));
        checks.Check(policy.Policy?.RequirePublishCheck == true, "human can opt into publication checks");
        var additional = await client.TeamAsync(new("summon", MemberId: root.Id, DoneWhen: "only this batch",
            Tasks: [new("read only", "reviewer", "none")]));
        var reviewer = additional.CreatedMemberIds!.Single();
        checks.Check(additional.Teams.Single().DoneWhen == doneWhen &&
            additional.Teams.Single().Members.Single(m => m.Id == reviewer).BatchDoneWhen == "only this batch" &&
            additional.Teams.Single().Members.Single(m => m.Id == writer).BatchDoneWhen == null,
            "a later summon can add a criterion only to its own batch");
        await client.TeamAsync(new("wait", team.Id, reviewer, TimeoutSeconds: int.MaxValue));
        var first = await Edit("first");
        var proposal = new TeamCommand("propose", team.Id, writer);
        var submitted = await client.TeamAsync(proposal);
        var waiting = submitted.Teams.Single();
        var prompt = waiting.Inbox.Single(n => n.Delivery == "proposal_check");
        checks.Check(prompt is { From: "host", To: "human", Refs: [_, _, var generation, var target] } &&
            generation == first && target == writer && prompt.Body.Contains(first) && prompt.Body.Contains(criterion) &&
            !prompt.Body.Contains('\n') && prompt.Body.Contains("echo unexpected") && waiting.Bill.PublishChecks == 1,
            "pending review binds member, generation and quoted multiline criteria");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(proposal), "request is not approval");
        var confirm = waiting.ProposalConfirmation(prompt)!;
        await checks.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Runtime.Hub.Teams.ExecuteAsync(
            confirm, writer, default), "members cannot self-approve");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(confirm with { VerifiedGeneration = first[..8] }),
            "a generation prefix is not approval");
        var current = await Edit("second");
        checks.Check(current != first && (await client.TeamAsync(new("status", team.Id))).Teams.Single().Inbox.Any(n => n.Id == prompt.Id),
            "further WIP cannot replace the frozen proposal");
        await fixture.RestartAsync();
        await using var resumed = await fixture.ConnectAsync("labmem-proposal-replay");
        var replayed = (await resumed.TeamAsync(new("status", team.Id))).Teams.Single();
        checks.Check(replayed.Inbox.Single(n => n.Delivery == "proposal_check").Id == prompt.Id && replayed.Bill.PublishChecks == 1,
            "approval survives journal replay");
        var approved = await resumed.TeamAsync(confirm);
        var workspace = LabmemWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, team.Id, initialize: false);
        checks.Check(workspace.Head == first && approved.Teams.Single().Bill is { VerifiedPublications: 1, Publications: 1 } &&
            !approved.Teams.Single().Inbox.Any(n => n.Delivery == "proposal_check"), "only the sealed version advances");
        using (var view = workspace.Resume(fixture.Runtime.Hub.Teams.Binding(writer)!.ForkKey!))
            checks.Equal(current, view.Current, "new WIP survives the earlier promotion");
        var events = Events();
        checks.Check(events.Single(e => e.Kind == "proposal_check").Seq < events.Single(e => e.Kind == "advance_intent").Seq &&
            events.Single(e => e.Kind == "advance_intent").Seq < events.Single(e => e.Kind == "advance").Seq,
            "host journals approval, intent and actual CAS in order");
        await checks.ThrowsAsync<HostRequestException>(() => resumed.TeamAsync(confirm), "cannot replay a consumed approval");
        var next = (await resumed.TeamAsync(proposal)).Teams.Single();
        var second = next.ProposalConfirmation(next.Inbox.Single(n => n.Delivery == "proposal_check"))!;
        using (var competitor = workspace.ForkLogical("parallel-writer"))
        {
            File.WriteAllText(Path.Combine(await competitor.GetExecutionRootAsync(), "candidate.txt"), "parallel");
            competitor.Checkpoint();
            checks.Check(workspace.Project.Store.TryUpdateRef(new(workspace.Branch), new(first), new(competitor.Current)), "competing CAS");
            competitor.Destroy();
        }
        var advanced = workspace.Head;
        var conflict = await resumed.TeamAsync(second);
        checks.Check(conflict.Message?.Contains("冲突") == true && conflict.Message.Contains("parallel") &&
            conflict.Message.Contains("second") && workspace.Head == advanced && conflict.Teams.Single().Bill.Conflicts == 1,
            "stale approval cannot overwrite either version; both sides are sent to the writer");
        workspace.CollectGarbage();
        using var preserved = workspace.Resume(fixture.Runtime.Hub.Teams.Binding(writer)!.ForkKey!);
        checks.Check(preserved.Current == current && File.ReadAllText(Path.Combine(await preserved.GetExecutionRootAsync(), "candidate.txt")) == "second",
            "a failed proposal retains the original view");
        checks.Check(!File.Exists(marker) && !File.Exists(Path.Combine(fixture.ProjectDirectory, "candidate.txt")),
            "doneWhen is never executed and publishing never changes the user checkout");
    }
}
