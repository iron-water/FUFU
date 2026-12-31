using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class LabmemIntegrationTests
{
    public static async Task ParallelMembersAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmem-parallel");
        var root = await fixture.CreateSessionAsync(client);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Hold = gate.Task;
        var checks = new Checks();
        TeamSnapshot team;
        try
        {
            // Neither response can finish before both requests arrive. Serial execution must time out here.
            var summon = client.TeamAsync(new("summon", MemberId: root.Id, Goal: "parallel review", Blocking: false,
                Tasks: [new("inspect-alpha", "alpha", "ro"), new("inspect-beta", "beta", "rw")]));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (fixture.Model.Requests.Count < 2)
            {
                if (summon.IsFaulted) await summon;
                await Task.Delay(25, deadline.Token);
            }
            team = (await summon.WaitAsync(deadline.Token)).Teams.Single();
            var children = team.Members.Where(m => m.OperatorId == root.Id).ToArray();
            checks.Equal(2, children.Select(m => m.Id).Distinct().Count(), "two distinct child identities");
            checks.Check(team.Members.Any(m => m.Id == root.Id), "origin appears in topology");
            var live = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null);
            checks.Check(children.All(m => live.Sessions.Any(s => s.Id == m.Id && s.Busy)), "two busy sessions coexist in SessionHub");
            checks.Check(!team.Edges.Any(e => children.Any(m => m.Id == e.From) && children.Any(m => m.Id == e.To)),
                "sibling connectivity defaults off");
            foreach (var prompt in new[] { "inspect-alpha", "inspect-beta" })
                checks.Equal(1, fixture.Model.Requests.Count(r => r.Contains(prompt, StringComparison.Ordinal)), "independent context for " + prompt);
            var reader = fixture.Model.Requests.Single(r => r.Contains("inspect-alpha", StringComparison.Ordinal));
            using var request = JsonDocument.Parse(reader);
            var tools = request.RootElement.GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToArray();
            checks.Check(tools.Contains("read_file") && !tools.Contains("write_file") && !tools.Contains("run_command"),
                "ro excludes editing and shell execution");
        }
        finally { gate.TrySetResult(); }

        var settled = await WaitAsync(client, team.Id);
        checks.Equal(2, settled.Members.Count(m => m.OperatorId == root.Id && m.Result?.Contains("Hello world") == true),
            "both independent results are available");
        var bill = (await client.TeamAsync(new("bill", team.Id))).Teams.Single().Bill;
        checks.Check(bill.ActiveSeconds > 0 && bill.WallSeconds > 0 && bill.Tokens > 0, "bill reflects completed model turns");
    }

    public static async Task BoardAndRoutingAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var checks = new Checks();
        string id, child, entryId;
        await using (var client = await fixture.ConnectAsync("labmem-board"))
        {
            var root = await fixture.CreateSessionAsync(client);
            var unrelated = await fixture.CreateSessionAsync(client);
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "review",
                Tasks: [new("first-turn", "reviewer")]))).Teams.Single();
            id = team.Id;
            child = team.Members.Single(m => m.OperatorId == root.Id).Id;
            await WaitAsync(client, id);
            var before = fixture.Model.StreamingRequests;
            await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("send", id, unrelated.Id, Body: "forbidden")),
                "a valid session outside the team is not a recipient");
            await client.TeamAsync(new("post", id, Title: "contract", Body: "summary-741", Tags: ["api"], Refs: ["src/api.cs"]));
            var headers = (await client.TeamAsync(new("board_list", id))).Teams.Single().Board;
            entryId = headers.Single(e => e.Title == "contract").Id;
            checks.Equal(before, fixture.Model.StreamingRequests, "board and rejected delivery did not wake a model");
            await client.TeamAsync(new("send", id, child, Body: "second-turn"));
            await WaitAsync(client, id);
            checks.Check(fixture.Model.Requests.Any(r => r.Contains("first-turn", StringComparison.Ordinal) &&
                r.Contains("second-turn", StringComparison.Ordinal)), "followup reuses member history");
            var (reader, lease) = await fixture.Runtime.Hub.AcquireAsync(child, default);
            using (lease)
            {
                var events = ((NativeCSharpChatSession)reader.Session.Chat).KernelEvents.Read();
                var reminder = events.Single(e => e.Inbound?.Id == $"board:{id}:1");
                checks.Check(reminder.Inbound is { Delivery: InboundDelivery.Passive } &&
                    reminder.Inbound.Body.Contains("共享事实板有 1 条新内容", StringComparison.Ordinal) &&
                    reminder.Inbound.Body.Contains(entryId, StringComparison.Ordinal) &&
                    reminder.Inbound.Body.Contains("contract", StringComparison.Ordinal) &&
                    reminder.Inbound.Body.Contains("board(action=\"read\"", StringComparison.Ordinal) &&
                    events.Count(e => e.ConsumedInboundId == reminder.Inbound.Id) == 1 &&
                    fixture.Model.Requests.All(r => !r.Contains("summary-741", StringComparison.Ordinal)),
                    "next natural turn gets one passive count with entry id/title hint, not board body");
                // Event-driven pre-call priming: child team member receives guide:labmem before any msg/board call.
                checks.Check(fixture.Model.Requests.Any(r =>
                        r.Contains("first-turn", StringComparison.Ordinal) &&
                        r.Contains("guide:labmem", StringComparison.Ordinal) &&
                        r.Contains("ReplyRequested", StringComparison.Ordinal)),
                    "spawned team member receives pre-primed guide:labmem on first turn before calling msg/board");
            }

            // Graceful routing for model reply/send with inReplyTo on ordinary teammate send vs pending ask.
            await fixture.Runtime.Hub.Teams.ExecuteAsync(
                new("send", id, child, Body: "from-root-to-child"), root.Id, default);
            await WaitAsync(client, id);
            var childLive = fixture.Runtime.Hub.FindLive(child)!;
            var childEvents = ((NativeCSharpChatSession)childLive.Session.Chat).KernelEvents.Read();
            var receivedSendId = childEvents
                .Last(e => e.Inbound is { Delivery: InboundDelivery.Followup, ReplyRequested: false } &&
                           e.Inbound.From == root.Id &&
                           e.Inbound.Body.Contains("from-root-to-child", StringComparison.Ordinal))
                .Inbound!.Id;
            // 1) Teammate calling msg(reply, inReplyTo=<non-ask send id>) smoothly routes as send with Refs preserved.
            var downgraded = await fixture.Runtime.Hub.Teams.ExecuteAsync(
                new("reply", id, Body: "graceful-reply-to-send", InReplyTo: receivedSendId), child, default);
            checks.Check(downgraded.Message?.Contains("非 ask 提问", StringComparison.Ordinal) == true &&
                         downgraded.Message.Contains("已自动按普通 send 送达", StringComparison.Ordinal),
                "model msg(reply) targeting a received non-ask teammate send degrades cleanly to send: " + downgraded.Message);
            await WaitAsync(client, id);

            // 2) Teammate calling msg(send, inReplyTo=<non-ask ref>) succeeds and folds into Refs.
            var sendWithRef = await fixture.Runtime.Hub.Teams.ExecuteAsync(
                new("send", id, root.Id, Body: "send-with-ref", InReplyTo: receivedSendId), child, default);
            checks.Check(!string.IsNullOrWhiteSpace(sendWithRef.Message),
                "model msg(send) with non-ask inReplyTo folds into refs and delivers cleanly");
            await WaitAsync(client, id);

            // 3) Teammate calling msg(send, inReplyTo=<pending ask id>) is rejected with clear action="reply" hint.
            fixture.Model.ToolCalls.Enqueue(("msg", $$$"""{"action":"ask","memberId":"{{{root.Id}}}","body":"need-answer","blocking":false}"""));
            await client.TeamAsync(new("send", id, child, Body: "ask-root-now"));
            await WaitAsync(client, id);
            var askNotice = fixture.Runtime.Hub.Teams.List().Single(t => t.Id == id).Inbox.Single(n => n.Delivery == "ask" && n.To == root.Id);
            var wrongSendErr = await checks.CapturesAsync<ArgumentException>(() =>
                fixture.Runtime.Hub.Teams.ExecuteAsync(new("send", id, child, Body: "wrong-verb", InReplyTo: askNotice.Id), root.Id, default));
            checks.Check(wrongSendErr is not null && wrongSendErr.Message.Contains("action=\"reply\"", StringComparison.Ordinal),
                "model msg(send) targeting a pending ask rejects with explicit action=\"reply\" guidance: " + wrongSendErr?.Message);
            // Resolve the pending ask cleanly before restart.
            await fixture.Runtime.Hub.Teams.ExecuteAsync(new("reply", id, child, Body: "proper-answer", InReplyTo: askNotice.Id), root.Id, default);
            await WaitAsync(client, id);
        }

        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("labmem-reopened");
        checks.Check((await reopened.TeamAsync(new("list"))).Teams.Any(t => t.Id == id), "team reappears after restart");
        var snapshot = (await reopened.TeamAsync(new("status", id))).Teams.Single();
        checks.Check(snapshot.Members.Any(m => m.Id == child), "member identity survives restart");
        var entry = (await reopened.TeamAsync(new("read", id, Id: entryId))).Entry;
        checks.Check(entry is { Body: "summary-741", Tags: ["api"], Refs: ["src/api.cs"] }, "full board entry survives replay");
        var missingEntryErr = await checks.CapturesAsync<HostRequestException>(() => reopened.TeamAsync(new("read", id, Id: "nonexistent-entry")));
        checks.Check(missingEntryErr is not null &&
                     missingEntryErr.Message.Contains("事实板条目不存在", StringComparison.Ordinal) &&
                     !missingEntryErr.Message.Contains("Sequence contains", StringComparison.Ordinal),
            "board(read) missing id returns clean not-found error instead of LINQ Single crash: " + missingEntryErr?.Message);
        var subscription = await reopened.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(child));
        checks.Check(subscription.Snapshot is { Timeline.Count: > 0 } restored && restored.Session.Id == child,
            "member can be followed as a persistent kernel session");
        var stopAll = await reopened.TeamAsync(new("stop", id));
        checks.Check(stopAll.Teams.Single().Members.Single(m => m.Id == child).State is "canceled" or "ended",
            "team(stop) omitting memberId stops active direct subordinates cleanly");
        var stopAgain = await reopened.TeamAsync(new("stop", id));
        checks.Check(stopAgain.Message?.Contains("没有运行中的下属成员", StringComparison.Ordinal) == true,
            "team(stop) omitting memberId reports friendly status when no active subordinates remain");
    }

    public static async Task RootReplyPolicyAndAttachAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmem-policy");
        var agentsDir = Directory.CreateDirectory(Path.Combine(fixture.ProjectDirectory, ".fumo", "agents")).FullName;
        File.WriteAllText(Path.Combine(agentsDir, "reader.md"), """
            ---
            name: reader
            description: custom restricted reader
            workspace: ro
            tools:
              - read_file
            ---
            Read files and collaborate cleanly.
            """);

        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var unrelated = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var checks = new Checks();

        // 1. Custom role with `tools: [read_file]` still keeps Labmem & Kernel meta tools.
        fixture.Model.ToolCalls.Enqueue(("team", """{"action":"summon","goal":"qa","tasks":[{"prompt":"ask root","template":"reader"}]}"""));
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "start team"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        TeamSnapshot? team = null;
        while (true)
        {
            await Task.Delay(25, cts.Token);
            team = (await client.TeamAsync(new("list"))).Teams.FirstOrDefault();
            var s = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, cts.Token);
            if (team is { Members.Length: >= 2 } &&
                !team.Members.Any(m => m.OperatorId != null && m.State == "running") &&
                !s.Sessions.Any(x => x.Id == root.Id && x.Busy))
                break;
        }
        team = await WaitAsync(client, team!.Id);
        // 确保根会话已完成 summon 后的总结轮次，避免抢占下一阶段入队的子成员 mock 工具调用。
        while ((await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, cts.Token)).Sessions.Any(s => s.Id == root.Id && s.Busy))
            await Task.Delay(25, cts.Token);
        var childId = team.Members.Single(m => m.OperatorId == root.Id).Id;
        var readerReq = fixture.Model.Requests.LastOrDefault(r =>
            r.Contains("ask root", StringComparison.Ordinal) &&
            r.Contains("Read files and collaborate cleanly.", StringComparison.Ordinal)) ??
            throw new InvalidOperationException("reader request missing " + team.Members.Single(m => m.Id == childId));
        using (var reqDoc = JsonDocument.Parse(readerReq))
        {
            var toolNames = reqDoc.RootElement.GetProperty("tools").EnumerateArray()
                .Where(t => t.TryGetProperty("function", out _))
                .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToHashSet();
            checks.Check(toolNames.Contains("read_file") && toolNames.Contains("team") && toolNames.Contains("msg") &&
                toolNames.Contains("board") && toolNames.Contains("kernel") && !toolNames.Contains("write_file"),
                "custom role tools allowlist retains Labmem and kernel meta capabilities");
        }

        // 2. Child asks root, root immediately replies via `team(reply)`, child resumes cleanly.
        fixture.Model.ToolCalls.Enqueue(("msg", $$$"""{"action":"ask","memberId":"{{{root.Id}}}","body":"confirm-step"}"""));
        await client.TeamAsync(new("send", team.Id, childId, Body: "ask parent"));
        TeamNotice? question = null;
        while (question is null)
        {
            await Task.Delay(25, cts.Token);
            var snap = (await client.TeamAsync(new("status", team.Id))).Teams.Single();
            if (snap.Members.Single(m => m.Id == childId).State == "suspended")
                question = snap.Inbox.FirstOrDefault(n => n.Delivery == "ask" && n.From == childId);
        }
        // msg(ask) automatically wakes root with the question inbound; wait until that wake turn settles.
        while ((await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, cts.Token)).Sessions.Any(s => s.Id == root.Id && s.Busy))
            await Task.Delay(25, cts.Token);
        fixture.Model.ToolCalls.Enqueue(("team", $$$"""{"action":"reply","teamId":"{{{team.Id}}}","inReplyTo":"{{{question.Id}}}","body":"root-approved"}"""));
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "answer child question"));
        var settled = await WaitAsync(client, team.Id);
        while ((await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, cts.Token)).Sessions.Any(s => s.Id == root.Id && s.Busy))
            await Task.Delay(25, cts.Token);
        checks.Check(!settled.Inbox.Any(n => n.Id == question.Id) &&
            fixture.Model.Requests.Any(r => r.Contains("root-approved", StringComparison.Ordinal)),
            "root answers child ask immediately via team(reply)");

        // 3. Reloaded root keeps TeamId and exposes msg & board alongside team.
        await fixture.RestartAsync();
        await using var reopened = await fixture.ConnectAsync("labmem-policy-reopen");
        var beforeReloadedReqCount = fixture.Model.Requests.Count;
        await reopened.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root.Id, "after restart"));
        string? rootAfterReload = null;
        while ((rootAfterReload = fixture.Model.Requests.Skip(beforeReloadedReqCount)
            .FirstOrDefault(r => r.Contains("after restart", StringComparison.Ordinal))) is null)
            await Task.Delay(25, cts.Token);
        using (var doc = JsonDocument.Parse(rootAfterReload))
        {
            var names = doc.RootElement.GetProperty("tools").EnumerateArray()
                .Where(t => t.TryGetProperty("function", out _))
                .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToHashSet();
            checks.Check(names.Contains("team") && names.Contains("msg") && names.Contains("board"),
                "root retains full team/msg/board capabilities after daemon reload");
        }

        // 4. PolicyAsync tightening & AttachAsync onto stricter Rules policy do not crash on reload.
        var policyRes = await reopened.TeamAsync(new("policy", team.Id, childId, Policy: new TeamPolicy(Approval: ApprovalLevel.Rules)));
        checks.Equal(ApprovalLevel.Rules, policyRes.Policy?.Approval, "policy tightens idle child to Rules");
        await reopened.TeamAsync(new("send", team.Id, childId, Body: "ping after policy"));
        await WaitAsync(reopened, team.Id);
        checks.Check(fixture.Model.Requests.Any(r => r.Contains("ping after policy", StringComparison.Ordinal)),
            "reloaded member with tightened Rules approval executes without UnauthorizedAccessException");

        var attachedRes = await reopened.TeamAsync(new("attach", team.Id, unrelated.Id,
            Policy: new TeamPolicy(Approval: ApprovalLevel.Rules)));
        checks.Equal(ApprovalLevel.Rules, attachedRes.Policy?.Approval, "attach tightens incoming full session cleanly");
        await reopened.TeamAsync(new("send", team.Id, unrelated.Id, Body: "ping attached"));
        await WaitAsync(reopened, team.Id);
        checks.Check(fixture.Model.Requests.Any(r => r.Contains("ping attached", StringComparison.Ordinal)),
            "attached session wakes cleanly under stricter Rules floor");

        // 5. Partial batch SummonAsync failure rolls back uncommitted sessions & forks.
        var memberCountBefore = (await reopened.TeamAsync(new("status", team.Id))).Teams.Single().Members.Length;
        await checks.ThrowsAsync<HostRequestException>(() => reopened.TeamAsync(new("summon", MemberId: root.Id,
            Goal: "bad-batch", Tasks: [new("ok-part", Workspace: "rw"), new("bad-part", Template: "nonexistent")])),
            "invalid task template aborts batch summon cleanly");
        var memberCountAfter = (await reopened.TeamAsync(new("status", team.Id))).Teams.Single().Members.Length;
        checks.Equal(memberCountBefore, memberCountAfter, "failed batch leaves zero orphan members");
    }

    public static async Task StopAskFailureAndNestedProposalAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("labmem-stop-fork");
        File.WriteAllText(Path.Combine(fixture.ProjectDirectory, "base.txt"), "base-content");
        var root = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
        var checks = new Checks();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // 1. StopAsync on an idle target wakes a suspended ask caller instead of deadlocking.
        var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "stop-ask",
            Tasks: [new("asker", "asker", "ro"), new("helper", "helper", "ro")]))).Teams.Single();
        await WaitAsync(client, team.Id);
        var asker = team.Members.Single(m => m.Name == "asker").Id;
        var helper = team.Members.Single(m => m.Name == "helper").Id;
        await client.TeamAsync(new("connect", team.Id, asker, OtherId: helper));
        fixture.Model.ToolCalls.Enqueue(("msg", $$$"""{"action":"ask","memberId":"{{{helper}}}","body":"help-me"}"""));
        await client.TeamAsync(new("send", team.Id, asker, Body: "go ask helper"));
        while ((await client.TeamAsync(new("status", team.Id))).Teams.Single().Members.Single(m => m.Id == asker).State != "suspended")
            await Task.Delay(25, cts.Token);
        await client.TeamAsync(new("stop", team.Id, helper));
        while ((await client.TeamAsync(new("status", team.Id))).Teams.Single().Members.Single(m => m.Id == asker).State != "idle")
            await Task.Delay(25, cts.Token);
        checks.Check(fixture.Model.Requests.Any(r => r.Contains("canceled", StringComparison.Ordinal)),
            "stopping idle ask target wakes asking caller with cancellation reply");

        // 2. Nested fork inherits parent fork checkpoint & publishes back cleanly.
        var parentForkSnap = (await client.TeamAsync(new("summon", team.Id, MemberId: root.Id,
            Tasks: [new("parent-fork", "parentFork", "rw")]))).Teams.Single();
        var parentFork = parentForkSnap.Members.Single(m => m.Name == "parentFork").Id;
        await WaitAsync(client, team.Id);

        fixture.Model.ToolCalls.Enqueue(("write_file", """{"path":"from-a.txt","content":"alpha-edit"}"""));
        await client.TeamAsync(new("send", team.Id, parentFork, Body: "create from-a"));
        await WaitAsync(client, team.Id);

        fixture.Model.ToolCalls.Enqueue(("team", """{"action":"summon","goal":"nested","workspace":"rw","tasks":[{"prompt":"nested child","name":"nestedFork","workspace":"rw"}]}"""));
        await client.TeamAsync(new("send", team.Id, parentFork, Body: "spawn nestedFork"));
        TeamSnapshot afterNested;
        string? nestedFork = null;
        while (true)
        {
            await Task.Delay(25, cts.Token);
            afterNested = (await client.TeamAsync(new("status", team.Id))).Teams.Single();
            nestedFork = afterNested.Members.FirstOrDefault(m => m.Name == "nestedFork")?.Id;
            if (nestedFork != null && !afterNested.Members.Any(m => m.OperatorId != null && m.State is "running" or "suspended"))
                break;
        }

        var beforeReadCount = fixture.Model.Requests.Count;
        fixture.Model.ToolCalls.Enqueue(("read_file", """{"path":"from-a.txt"}"""));
        await client.TeamAsync(new("send", team.Id, nestedFork!, Body: "read inherited"));
        await WaitAsync(client, team.Id);
        checks.Check(fixture.Model.Requests.Skip(beforeReadCount).Any(r => r.Contains("alpha-edit", StringComparison.Ordinal)),
            "nested fork starts from parent fork checkpoint instead of clean team head");

        fixture.Model.ToolCalls.Enqueue(("write_file", """{"path":"from-b.txt","content":"beta-edit"}"""));
        await client.TeamAsync(new("send", team.Id, nestedFork!, Body: "write nested edit"));
        await WaitAsync(client, team.Id);

        var proposal = await client.TeamAsync(new("propose", team.Id, nestedFork!));
        var pub = await LabmemProposalTests.ApproveAsync(client, proposal, nestedFork!);
        checks.Check(pub.Message?.Contains("已推进 scope-") == true, "nested proposal advances the parent scope");

        var beforeParentReadCount = fixture.Model.Requests.Count;
        fixture.Model.ToolCalls.Enqueue(("read_file", """{"path":"from-b.txt"}"""));
        await client.TeamAsync(new("send", team.Id, parentFork, Body: "verify published beta"));
        await WaitAsync(client, team.Id);
        checks.Check(fixture.Model.Requests.Skip(beforeParentReadCount).Any(r => r.Contains("beta-edit", StringComparison.Ordinal)) &&
            !File.Exists(Path.Combine(fixture.ProjectDirectory, "from-a.txt")) &&
            !File.Exists(Path.Combine(fixture.ProjectDirectory, "from-b.txt")),
            "parent fork observes nested child publish while user project tree remains isolated");
    }

    private static async Task<TeamSnapshot> WaitAsync(FumoHostClient client, string id)
    {
        var snapshot = (await client.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
        if (snapshot.Members.Any(m => m.OperatorId is not null && m.State is not ("idle" or "ended" or "canceled")))
            throw new InvalidOperationException("Unexpected member state after wait: " + string.Join(", ", snapshot.Members.Select(m => m.State)));
        return snapshot;
    }
}
