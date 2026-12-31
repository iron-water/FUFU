using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 覆盖 Labmem 7 项长程动态协作升级的端到端回归：
/// 1) 人类动态权限覆写（活会话生效 + Shift+Tab 模式持久化 + CLI --override + 模型禁用）；
/// 2) 非根 failed 成员可恢复（send / 人类直聊复活，canceled/ended 仍终态）；
/// 3) team sync（fork 分支拉取最新团队提交）；
/// 4) 人类侧聊回合来源隔离（不覆盖上级交付结果、不劫持 wait-all、被动告知上级）；
/// 5) 失败唤醒、事实板标签事件唤醒（含冷却）、团队内周期 Cron 心跳；
/// 6) 单成员 team retire（退役并回收 fork，保留账单与事实板引用）；
/// 7) TokenBudget 硬护栏（阻断自主派发、不阻断人类/状态/策略，清除预算后恢复）。
/// </summary>
internal static class LabmemUpgradesTests
{
    public static async Task RunAsync()
    {
        await RunCoreUpgradesAsync();
        await RunLongHorizonUpgradesAsync();
    }

    public static async Task RunCoreUpgradesAsync()
    {
        var checks = new Checks();
        await HumanOverrideAndModeSyncAsync(checks);
        await FailedRecoveryAndHumanSideChatAsync(checks);
        await ForkSyncAndSingleMemberRetireAsync(checks);
    }

    public static async Task RunLongHorizonUpgradesAsync()
    {
        var checks = new Checks();
        await EventWakeupsCronHeartbeatAndTokenBudgetAsync(checks);
        await MidTurnToolsLiveTokensAndCompactListAsync(checks);
        await MultiLevelPeerAndModelProfilesAsync(checks);
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(15, token);
    }

    private static Task<HostSessionInfo> CreateAsync(Fixture fixture, FumoHostClient client, CancellationToken token) =>
        client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token);

    private static KernelEventLog LogOf(Fixture fixture, string id) =>
        (KernelEventLog)((NativeCSharpChatSession)fixture.Runtime.Hub.FindLive(id)!.Session.Chat).KernelEvents;

    private static async Task HumanOverrideAndModeSyncAsync(Checks checks)
    {
        // CLI --override & model rejection checks.
        var cliOverride = CliTeamCommands.Parse(["policy", "t1", "m1", "--override"], """{"approval":"Full","workspace":"shared_rw"}""");
        checks.Check(cliOverride is { Action: "policy", TeamId: "t1", MemberId: "m1", Policy: { Override: true, Approval: ApprovalLevel.Full, Workspace: "shared_rw" } },
            "CLI --override marks TeamPolicy.Override=true and forwards workspace");
        checks.Throws<ArgumentException>(() => CliTeamCommands.Parse(["policy", "t1", "m1", "--override"], """{"override":true}"""),
            "CLI rejects an empty override-only policy patch");
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("c1", CapabilityNames.Team,
                """{"action":"policy","memberId":"m1","policy":{"override":true,"approval":"Full"}}"""), CapabilityNames.Team),
            "model TeamTools.Parse strictly rejects policy.override");
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("c2", CapabilityNames.Team,
                """{"action":"policy","memberId":"m1","policy":{"workspace":"shared_rw"}}"""), CapabilityNames.Team),
            "model TeamTools.Parse strictly rejects policy.workspace");
        checks.Throws<ArgumentException>(() => TeamTools.Parse(new("c3", CapabilityNames.Team,
                """{"action":"policy","memberId":"m1","policy":{"tokenBudget":1000}}"""), CapabilityNames.Team),
            "model TeamTools.Parse strictly rejects policy.tokenBudget");

        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await using var client = await fixture.ConnectAsync("override-test");
        var hub = fixture.Runtime.Hub;
        var root = (await CreateAsync(fixture, client, token)).Id;

        // Summon a read-only child with strict ApprovalLevel.Human.
        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "override-goal",
            Tasks: [new("read only work", "reader", "shared_ro")]), token)).Teams.Single();
        var teamId = team.Id;
        var child = team.Members.Single(m => m.Name == "reader").Id;
        await client.TeamAsync(new("wait", teamId, child), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // First tighten child via normal human policy to ApprovalLevel.Human with lock.
        await client.TeamAsync(new("policy", teamId, child,
            Policy: new TeamPolicy(Approval: ApprovalLevel.Human, Locks: new AgentPolicyLocks(AgentPolicyField.Approval, Effects: ToolEffect.All))), token);
        var tightened = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == child);
        checks.Equal(ApprovalLevel.Human, tightened.Policy?.Approval, "child starts tightened at Human approval");
        checks.Equal("shared_ro", tightened.Workspace, "child starts in shared_ro workspace");

        // Model cannot apply override via TeamRuntime either.
        await checks.ThrowsAsync<UnauthorizedAccessException>(() =>
            hub.Teams.ExecuteAsync(new("policy", teamId, child,
                Policy: new TeamPolicy(Approval: ApprovalLevel.Full, Effects: ToolEffect.All) { Override = true, Workspace = "shared_rw" }), root, token),
            "AI operator cannot bypass ceilings via Override=true");

        // Start a running turn on child and verify human Override=true widens it LIVE without requiring idle!
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold.Task;
        try
        {
            await client.TeamAsync(new("send", teamId, child, Body: "running while human widens"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var runningChild = hub.FindLive(child)!;
            var nativeChild = (NativeCSharpChatSession)runningChild.Session.Chat;

            var widenedResult = await client.TeamAsync(new("policy", teamId, child,
                Policy: new TeamPolicy(Approval: ApprovalLevel.Full, Effects: ToolEffect.All, Grants: AgentGrants.All)
                {
                    Override = true,
                    Workspace = "shared_rw",
                }), token);
            var widened = widenedResult.Teams.Single().Members.Single(m => m.Id == child);
            checks.Check(widened is { Workspace: "shared_rw", HumanOverridden: true } &&
                widened.Policy is { Approval: ApprovalLevel.Full, Effects: ToolEffect.All },
                "human Override=true widens workspace, approval, and effects LIVE while member is running");
            checks.Equal(ApprovalLevel.Full, nativeChild.Host!.Permissions.Minimum, "live KernelPermissions minimum lowered immediately");
            checks.Equal(ToolEffect.All, nativeChild.Host.EffectiveAllowed, "live KernelHost.EffectiveAllowed reflects widened effects immediately");
            checks.Equal("full", runningChild.State.ExecutionMode, "live HubSession execution mode synced to full");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold.TrySetResult();
        }
        await client.TeamAsync(new("wait", teamId, child), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // Now verify human Shift+Tab (HubSession.SetModeAsync) tightens back to manual AND persists across unload/reload!
        await client.RequestAsync<HostSessionState>(HostProtocol.Ops.SetMode, new HostTextArgs(child, "manual"), token);
        var afterMode = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == child);
        checks.Equal(ApprovalLevel.Human, afterMode.Policy?.Approval, "HubSession.SetModeAsync(manual) persists Human approval into Labmem journal");

        // Unload child and reopen: mode must remain manual; then SetModeAsync(full) widens past old minimum!
        await hub.UnloadIfIdleAsync(child);
        await client.RequestAsync<HostSessionState>(HostProtocol.Ops.SetMode, new HostTextArgs(child, "full"), token);
        var afterFullMode = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == child);
        checks.Equal(ApprovalLevel.Full, afterFullMode.Policy?.Approval, "HubSession.SetModeAsync(full) widens approval override persistently across reload");
    }

    private static async Task FailedRecoveryAndHumanSideChatAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await using var client = await fixture.ConnectAsync("recovery-sidechat");
        var hub = fixture.Runtime.Hub;
        var root = (await CreateAsync(fixture, client, token)).Id;

        fixture.Model.Chunks = ["OPERATOR_DELIVERABLE"];
        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "sidechat-goal",
            Tasks: [new("produce deliverable", "specialist", "shared_ro")]), token)).Teams.Single();
        var teamId = team.Id;
        var specialist = team.Members.Single(m => m.Name == "specialist").Id;
        await client.TeamAsync(new("wait", teamId, specialist), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var initial = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == specialist);
        checks.Equal("OPERATOR_DELIVERABLE", initial.Result, "operator deliverable recorded");
        var initialRevision = initial.ResultRevision;

        // Human chats directly with the idle specialist while root checks wait-all!
        var sideHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Chunks = ["HUMAN_SIDE_CHAT_REPLY"];
        fixture.Model.Hold = sideHold.Task;
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(specialist, "human side question"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);

            // Root calling wait (without explicit memberId) must NOT block on the specialist's human side-chat!
            var waitResult = await hub.Teams.ExecuteAsync(new("wait", teamId, TimeoutSeconds: 5), root, token);
            checks.Check(waitResult.Message != "suspended", "operator wait-all is not hijacked by human direct side-chat");
        }
        finally
        {
            fixture.Model.Hold = null;
            sideHold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);
        await UntilAsync(() => hub.Teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == specialist).State == "idle", token);

        var afterSide = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == specialist);
        checks.Equal("OPERATOR_DELIVERABLE", afterSide.Result, "human direct side-chat preserves the specialist's operator deliverable");
        checks.Equal(initialRevision, afterSide.ResultRevision, "human direct side-chat does not clobber ResultRevision");
        await UntilAsync(() => LogOf(fixture, root).Read().Any(e =>
            e.Inbound is { Authority: InboundAuthority.Host, Delivery: InboundDelivery.Passive } i &&
            i.Body.Contains("侧聊", StringComparison.Ordinal)), token);
        checks.Check(true, "operator receives lightweight passive Host summary of human side-chat");

        // Now force the non-root specialist to enter "failed" state (strict JSON schema violation) and verify recovery!
        fixture.Model.Chunks = ["NOT_JSON"];
        var strictTeam = (await client.TeamAsync(new("summon", TeamId: teamId, MemberId: root, Goal: "strict-fail",
            Tasks: [new("return json", "strict-worker", "shared_ro",
                OutputSchema: """{"type":"object","required":["ok"],"properties":{"ok":{"type":"boolean"}}}""",
                SchemaMode: MemberSchemaMode.Strict)]), token)).Teams.Single();
        var worker = strictTeam.Members.Single(m => m.Name == "strict-worker").Id;
        await client.TeamAsync(new("wait", teamId, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var failedWorker = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == worker);
        checks.Equal("failed", failedWorker.State, "strict schema violation puts non-root worker into failed state");

        // Recover the failed non-root worker via team send!
        fixture.Model.Chunks = ["""{"ok":true}"""];
        await client.TeamAsync(new("send", teamId, worker, Body: "retry with valid json"), token);
        await client.TeamAsync(new("wait", teamId, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var revived = (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == worker);
        checks.Equal("idle", revived.State, "failed non-root member recovers cleanly to idle via team send");
        checks.Equal("""{"ok":true}""", revived.Result, "recovered member delivers valid new result");
    }

    private static async Task ForkSyncAndSingleMemberRetireAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        // Initialize a real git repo in fixture.ProjectDirectory so fork/publish/sync/retire run end-to-end.
        await GitAsync(fixture.ProjectDirectory, "init", "-q");
        await GitAsync(fixture.ProjectDirectory, "config", "user.email", "test@example.com");
        await GitAsync(fixture.ProjectDirectory, "config", "user.name", "Test");
        await File.WriteAllTextAsync(Path.Combine(fixture.ProjectDirectory, "base.txt"), "v0\n", token);
        await GitAsync(fixture.ProjectDirectory, "add", "base.txt");
        await GitAsync(fixture.ProjectDirectory, "commit", "-qm", "init");

        await using var client = await fixture.ConnectAsync("sync-retire");
        var hub = fixture.Runtime.Hub;
        var root = (await CreateAsync(fixture, client, token)).Id;

        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "fork-sync-retire",
            Tasks: [new("worker a", "fork-a", "fork"), new("worker b", "fork-b", "fork")]), token)).Teams.Single();
        var teamId = team.Id;
        var forkA = team.Members.Single(m => m.Name == "fork-a").Id;
        var forkB = team.Members.Single(m => m.Name == "fork-b").Id;
        await client.TeamAsync(new("wait", teamId), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // Worker A modifies a new file in its fork workspace and publishes it to the team branch.
        var project = LabmemWorkspace.Open(fixture.Layout.Root, fixture.ProjectDirectory, teamId, initialize: false);
        using (var writer = project.Resume(hub.Teams.Binding(forkA)!.ForkKey!))
            await File.WriteAllTextAsync(Path.Combine(await writer.GetExecutionRootAsync(token), "from_a.txt"), "hello-from-a\n", token);
        await client.TeamAsync(new("send", teamId, forkA, Body: "seal checkpoint"), token);
        await client.TeamAsync(new("wait", teamId, forkA), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var pub = await client.TeamAsync(new("publish", teamId, forkA), token);
        checks.Check(pub.Message?.Contains("已发布到分支", StringComparison.Ordinal) == true, $"forkA published cleanly: {pub.Message}");
        using (var peer = project.Resume(hub.Teams.Binding(forkB)!.ForkKey!))
            checks.Check(!File.Exists(Path.Combine(await peer.GetExecutionRootAsync(token), "from_a.txt")), "forkB is isolated before sync");

        // Sync forkB from team branch (via CLI command contract + daemon execution).
        checks.Equal(new TeamCommand("sync", teamId, forkB), CliTeamCommands.Parse(["sync", teamId, forkB]), "CLI parses team sync");
        var syncRes = await client.TeamAsync(new("sync", teamId, forkB), token);
        checks.Check(syncRes.Message?.Contains("已将分支", StringComparison.Ordinal) == true, $"forkB synced cleanly: {syncRes.Message}");
        using var synced = project.Resume(hub.Teams.Binding(forkB)!.ForkKey!);
        var dirB = await synced.GetExecutionRootAsync(token);
        checks.Check(File.Exists(Path.Combine(dirB, "from_a.txt")) &&
            (await File.ReadAllTextAsync(Path.Combine(dirB, "from_a.txt"), token)).Contains("hello-from-a", StringComparison.Ordinal),
            "forkB receives forkA's published file after team sync");

        synced.Dispose();
        var noopSync = await client.TeamAsync(new("sync", teamId, forkB), token);
        checks.Check(noopSync.Message?.Contains("无需同步", StringComparison.Ordinal) == true, "re-syncing an up-to-date fork is a clean no-op");

        // Retire forkA individually; verify bill/tokens retained, forkA becomes ended & unloaded, forkB stays active, root cannot retire.
        var billBefore = (await client.TeamAsync(new("bill", teamId), token)).Teams.Single().Bill.Tokens;
        checks.Equal(new TeamCommand("retire", teamId, forkA), CliTeamCommands.Parse(["retire", teamId, forkA]), "CLI parses team retire");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("retire", teamId, root), token),
            "cannot retire root member");

        var retireRes = await client.TeamAsync(new("retire", teamId, forkA), token);
        checks.Check(retireRes.Message?.Contains("已退役", StringComparison.Ordinal) == true, $"single-member retire succeeds: {retireRes.Message}");
        var afterRetire = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        checks.Equal("ended", afterRetire.Members.Single(m => m.Id == forkA).State, "retired member enters ended state");
        checks.Equal("idle", afterRetire.Members.Single(m => m.Id == forkB).State, "active sibling stays idle and unaffected");
        checks.Equal(billBefore, afterRetire.Bill.Tokens, "single-member retire preserves team Bill.Tokens");
        checks.Check(hub.FindLive(forkA) == null, "retired member live HubSession is unloaded");
        await checks.ThrowsAsync<HostRequestException>(() => client.TeamAsync(new("send", teamId, forkA, Body: "ping"), token),
            "retired member cannot receive new turns");
    }

    private static async Task EventWakeupsCronHeartbeatAndTokenBudgetAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var hub = fixture.Runtime.Hub;
        hub.Manager.SetProjectTrustDecision(fixture.ProjectDirectory, ProjectTrustDecision.Trust);

        // Enable WakeOnFailure and BoardWakeTags with 60s cooldown.
        hub.Manager.Settings.Update(s => s with
        {
            TeamReports = new TeamReportSettings
            {
                WakeOnFailure = true,
                BoardWakeTags = ["blocker"],
                BoardWakeCooldownSeconds = 60,
            }
        });

        await using var client = await fixture.ConnectAsync("events-budget");
        var root = (await CreateAsync(fixture, client, token)).Id;
        var team = (await client.TeamAsync(new("summon", MemberId: root, Goal: "event-wakeups",
            Tasks: [new("worker", "w1", "shared_ro")]), token)).Teams.Single();
        var teamId = team.Id;
        var worker = team.Members.Single(m => m.Name == "w1").Id;
        await client.TeamAsync(new("wait", teamId, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // Make team headless-capable ("finish") so cron heartbeat & event wakeups also work without interactive subscribers.
        await client.TeamAsync(new("lifetime", teamId, Body: "finish"), token);

        // 1. Board tag wakeup (with cooldown): worker posts a "blocker" entry -> idle root wakes once!
        var reqBeforeBoard = fixture.Model.Requests.Count;
        await hub.Teams.ExecuteAsync(new("post", teamId, Title: "API blocked", Body: "Need decision", Tags: ["blocker"]), worker, token);
        await client.TeamAsync(new("wait", teamId, root), token);
        await UntilAsync(() => fixture.Model.Requests.Count > reqBeforeBoard && !hub.AnyBusy, token);
        checks.Check(fixture.Model.Requests.Skip(reqBeforeBoard).Any(r => r.Contains("API blocked", StringComparison.Ordinal)),
            "matching board tag wakes idle coordinator with entry context");

        // Second blocker post within cooldown does NOT double-wake!
        var reqAfterFirstBoard = fixture.Model.Requests.Count;
        await hub.Teams.ExecuteAsync(new("post", teamId, Title: "Second blocker", Body: "Within cooldown", Tags: ["blocker"]), worker, token);
        await Task.Delay(120, token);
        checks.Equal(reqAfterFirstBoard, fixture.Model.Requests.Count, "board tag wakeup honors cooldown anti-storm guard");

        // 2. WakeOnFailure: child failing wakes idle operator!
        var reqBeforeFail = fixture.Model.Requests.Count;
        fixture.Model.Chunks = ["BAD_SCHEMA"];
        var strictTeam = (await client.TeamAsync(new("summon", TeamId: teamId, MemberId: root, Goal: "fail-wake",
            Tasks: [new("fail now", "fail-child", "shared_ro",
                OutputSchema: """{"type":"object","required":["n"],"properties":{"n":{"type":"integer"}}}""",
                SchemaMode: MemberSchemaMode.Strict)]), token)).Teams.Single();
        var failChild = strictTeam.Members.Single(m => m.Name == "fail-child").Id;
        await client.TeamAsync(new("wait", teamId, failChild), token);
        await client.TeamAsync(new("wait", teamId, root), token);
        await UntilAsync(() => fixture.Model.Requests.Count >= reqBeforeFail + 2 && !hub.AnyBusy, token);
        checks.Check(fixture.Model.Requests.Skip(reqBeforeFail + 1).Any(r => r.Contains("BAD_SCHEMA", StringComparison.Ordinal) || r.Contains("输出", StringComparison.Ordinal)),
            "WakeOnFailure wakes idle operator when non-root child settles as failed");
        fixture.Model.Chunks = ["Hello world"];

        // 3. In-team recurring Cron heartbeat (TargetTeamId + RepeatSeconds + RemainingRuns=2).
        var scheduleStore = new InMemoryScheduleStore();
        await using var provider = await fixture.Runtime.Extensions.Services.ProvideAsync<IScheduleStore>(scheduleStore);
        var reqBeforeCron = fixture.Model.Requests.Count;
        scheduleStore.Save([
            new ScheduledTaskItem("hb-1", root, DateTimeOffset.UtcNow.AddSeconds(-1), "CRON_HEARTBEAT_CHECK", AutoRun: true)
            {
                TargetTeamId = teamId,
                RepeatSeconds = 1,
                RemainingRuns = 2,
            }
        ]);
        await UntilAsync(() => scheduleStore.Tasks.Single(t => t.Id == "hb-1").State == "accepted", token);
        // accepted 只表示心跳已排队，投递线程可能还没钉住根会话。
        await client.TeamAsync(new("wait", teamId, root), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        checks.Equal(1, hub.Teams.List().Length, "in-team cron heartbeat never creates a duplicate team");
        checks.Equal(2, fixture.Model.Requests.Skip(reqBeforeCron).Count(r => r.Contains("CRON_HEARTBEAT_CHECK", StringComparison.Ordinal)),
            "recurring in-team cron heartbeat executes exact RemainingRuns=2 ticks");

        // 4. Hard TokenBudget enforcement: set team TokenBudget below current bill tokens -> blocks autonomous dispatch, allows human & policy!
        var billTokens = (await client.TeamAsync(new("bill", teamId), token)).Teams.Single().Bill.Tokens;
        var cap = Math.Max(1, billTokens);
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { TokenBudget = cap }), token);
        var budgeted = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        checks.Equal(cap, budgeted.TokenBudget, "human policy sets team TokenBudget");

        await checks.ThrowsAsync<InvalidOperationException>(() =>
            hub.Teams.ExecuteAsync(new("send", teamId, worker, Body: "autonomous send over budget"), root, token),
            "autonomous agent send is blocked when team TokenBudget is exceeded");
        await checks.ThrowsAsync<InvalidOperationException>(() =>
            hub.Teams.ExecuteAsync(new("summon", TeamId: teamId, Goal: "over budget summon", Tasks: [new("x", "w2", "shared_ro")]), root, token),
            "autonomous agent summon is blocked when team TokenBudget is exceeded");

        var withNotice = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        checks.Equal(1, withNotice.Inbox.Count(n => n.Delivery == "budget"),
            "exceeding TokenBudget records one deduplicated Host budget notice in Inbox");

        // Human direct chat and policy clear are never blocked by TokenBudget!
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "human chat over budget"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { TokenBudget = 0 }), token);
        var cleared = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        checks.Equal((long?)null, cleared.TokenBudget, "policy tokenBudget<=0 clears team budget");
        await hub.Teams.ExecuteAsync(new("send", teamId, worker, Body: "autonomous send resumed"), root, token);
        await client.TeamAsync(new("wait", teamId, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        checks.Equal("idle", (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == worker).State,
            "clearing TokenBudget restores autonomous dispatch cleanly");
    }

    private static async Task MidTurnToolsLiveTokensAndCompactListAsync(Checks checks)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = cts.Token;
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("mid-turn-tools-live-tokens");
        var hub = fixture.Runtime.Hub;

        // 1. Fresh root session calls team(summon) inside Turn 1 -> msg & board appear immediately on the next request in the SAME turn!
        var root = (await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token)).Id;
        var reqStart = fixture.Model.Requests.Count;
        fixture.Model.ToolCalls.Enqueue(("team", """{"action":"summon","goal":"mid-turn board","tasks":[{"prompt":"quick check","name":"scout","workspace":"shared_ro"}]}"""));
        fixture.Model.ToolCalls.Enqueue(("board", """{"action":"post","title":"Contract G1","body":"frozen in turn 1","tags":["g1"]}"""));
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "summon then post on board in turn 1"), token);
        await UntilAsync(() => hub.Teams.List().Length == 1 && !hub.AnyBusy, token);

        var teamId = hub.Teams.List().Single().Id;
        await client.TeamAsync(new("wait", teamId, root), token);
        await client.TeamAsync(new("wait", teamId), token);
        var team = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        checks.Equal(1, team.Board.Length, "fresh root session can post to Labmem board within Turn 1 right after team(summon)");
        checks.Equal("Contract G1", team.Board[0].Title, "mid-turn board post persisted with title");
        var turnRequests = fixture.Model.Requests.Skip(reqStart).ToArray();
        checks.Check(turnRequests.Any(r => r.Contains("\"name\":\"board\"", StringComparison.Ordinal) &&
            r.Contains("\"name\":\"msg\"", StringComparison.Ordinal)),
            "mid-turn frame refresh exposes board and msg schemas on the next model call in Turn 1");

        // 2. Live in-flight tokens are projected on running members and enforced by TokenBudget BEFORE turn settles!
        var worker = team.Members.Single(m => m.OperatorId == root).Id;
        var settledWorkerTokens = team.Members.Single(m => m.Id == worker).Tokens;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ToolCalls.Enqueue(("team", """{"action":"status"}"""));
        // FakeModelServer 的工具回复直接结束，只有随后的文本流触发 FirstChunkSent 和 Hold。
        // 发送前布置暂停，避免两次请求在第一次轮询前就全部结束。
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold.Task;
        try
        {
            await client.TeamAsync(new("send", team.Id, worker, Body: "multi-step live token burn"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var runningStatus = (await client.TeamAsync(new("status", team.Id), token)).Teams.Single();
            var runningWorker = runningStatus.Members.Single(m => m.Id == worker);
            checks.Check(runningWorker.State == "running" && runningWorker.Tokens > settledWorkerTokens && runningStatus.Bill.Tokens > team.Bill.Tokens,
                "running member and team bill expose live in-flight tokens before settlement");

            // Set TokenBudget below live bill (but above settled bill!) -> mid-flight budget guard blocks new autonomous summon!
            var midFlightBudget = team.Bill.Tokens + 1;
            await client.TeamAsync(new("policy", team.Id, root, Policy: new TeamPolicy { TokenBudget = midFlightBudget }), token);
            await checks.ThrowsAsync<InvalidOperationException>(() =>
                hub.Teams.ExecuteAsync(new("summon", TeamId: team.Id, Goal: "over live budget", Tasks: [new("x", "extra", "shared_ro")]), root, token),
                "TokenBudget guard enforces live in-flight tokens before running turns settle");
            await client.TeamAsync(new("policy", team.Id, root, Policy: new TeamPolicy { TokenBudget = 0 }), token);
        }
        finally
        {
            fixture.Model.Hold = null;
            hold.TrySetResult();
        }
        await client.TeamAsync(new("wait", team.Id, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // 3. Compact list/watch view omits Identity/PolicyPrefill and trims oversized Inbox result bodies while status preserves full data.
        var bigResult = new string('R', 2000);
        fixture.Model.Chunks = [bigResult];
        await client.TeamAsync(new("send", team.Id, worker, Body: "produce large report"), token);
        await client.TeamAsync(new("wait", team.Id, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        fixture.Model.Chunks = ["Hello world"];

        var listView = (await client.TeamAsync(new("list"), token)).Teams.Single();
        var statusView = (await client.TeamAsync(new("status", team.Id), token)).Teams.Single();
        checks.Check(listView.Members.All(m => m.Identity == null && m.PolicyPrefill == null),
            "compact list view omits Identity and PolicyPrefill to avoid payload bloat");
        checks.Check(statusView.Members.Any(m => m.Identity != null && m.PolicyPrefill != null),
            "detailed status view preserves Identity and PolicyPrefill");
        var latestResultNotice = listView.Inbox.Last(n => n.Delivery == "result");
        checks.Check(latestResultNotice.Body.Length <= 405 && latestResultNotice.Body.EndsWith('…'),
            "stored Inbox result notices are trimmed instead of duplicating multi-KB Member.Result");
        checks.Check(statusView.Members.Single(m => m.Id == worker).Result == bigResult,
            "full Member.Result remains intact in status / read_result");

        // 4. Human direct message to idle/failed root immediately marks root as running (RefreshState before HumanInputAccepted).
        var rootHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Hold = rootHold.Task;
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "human turn on root"), token);
            var rootLive = (await client.TeamAsync(new("status", team.Id), token)).Teams.Single().Members.Single(m => m.Id == root);
            checks.Equal("running", rootLive.State, "human message immediately transitions root member state to running");
        }
        finally
        {
            fixture.Model.Hold = null;
            rootHold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);

        // 5. Failed turn preserves settled failure diagnostics in Member.Result and parent inbox report (not empty string).
        fixture.Model.ErrorStatuses.Enqueue(400);
        await client.TeamAsync(new("send", team.Id, worker, Body: "trigger model error"), token);
        await client.TeamAsync(new("wait", team.Id, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var failedStatus = (await client.TeamAsync(new("status", team.Id), token)).Teams.Single();
        var failedWorker = failedStatus.Members.Single(m => m.Id == worker);
        checks.Equal("failed", failedWorker.State, "model 400 error settles worker into failed state");
        checks.Check(!string.IsNullOrWhiteSpace(failedWorker.Result) &&
                     failedWorker.Result.Contains("injected failure", StringComparison.Ordinal),
            "failed member preserves diagnostic detail in Member.Result instead of blank string");
        var failedNotice = failedStatus.Inbox.Last(n => n.Delivery == "result" && n.From == worker);
        checks.Check(failedNotice.Body.Contains("injected failure", StringComparison.Ordinal),
            "parent inbox failure report carries the actual error detail");

        // 6. Member Model/Effort visibility + hot model failover (`team model`) preserves full history on failed/idle members.
        fixture.Model.ModelsJsonOverride = """{"data":[{"id":"main-chat-model"},{"id":"backup-fast-model"}]}""";
        checks.Equal("main-chat-model", failedWorker.Model, "TeamMember exposes active model id");

        var parsedModelOptions = CliOptions.Parse(["team", "model", team.Id, worker, "--model", "backup-fast-model", "--effort", "high", "--json"]);
        checks.Check(parsedModelOptions.ModelOverride is null,
            "CliOptions leaves --model intact for 'team model' instead of swallowing it globally");
        var parsedModelCli = CliTeamCommands.Parse(parsedModelOptions.Arguments);
        checks.Check(parsedModelCli is { Action: "model", Model: "backup-fast-model", Effort: "high" },
            "CLI parses full 'team model' command with --model and --effort through CliOptions");
        var parsedInlineModelCli = CliTeamCommands.Parse(
            CliOptions.Parse(["team", "model", team.Id, worker, "--model=backup-fast-model", "--effort=xhigh"]).Arguments);
        checks.Check(parsedInlineModelCli is { Action: "model", Model: "backup-fast-model", Effort: "xhigh" },
            "CLI parses inline --model= and --effort= forms for 'team model'");
        checks.Throws<ArgumentException>(() =>
            CliTeamCommands.Parse(CliOptions.Parse(["team", "model", team.Id, worker, "--model", "a", "--model", "b"]).Arguments),
            "CLI rejects duplicate --model flags on 'team model'");

        // Operator cannot switch its own model via team(model).
        await checks.ThrowsAsync<UnauthorizedAccessException>(() =>
            hub.Teams.ExecuteAsync(new("model", team.Id, root) { Model = "backup-fast-model" }, root, token),
            "AI operator cannot switch its own model via team(model)");

        // Operator switches failed worker from dead/old model to backup-fast-model while preserving context!
        var switched = await hub.Teams.ExecuteAsync(
            new("model", team.Id, worker) { Model = "backup-fast-model", Effort = "high" }, root, token);
        var switchedWorker = switched.Teams.Single().Members.Single(m => m.Id == worker);
        checks.Equal("backup-fast-model", switchedWorker.Model, "team(model) updates subordinate Model in team snapshot");
        checks.Equal("high", switchedWorker.Effort, "team(model) updates subordinate Effort in team snapshot");

        // Send follow-up turn to the switched failed worker -> clears stale Failed Result while running and resumes on backup-fast-model!
        var reqCountBefore = fixture.Model.Requests.Count;
        var resumeHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = resumeHold.Task;
        try
        {
            await client.TeamAsync(new("send", team.Id, worker, Body: "continue on backup channel"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var runningAgain = (await client.TeamAsync(new("status", team.Id), token)).Teams.Single()
                .Members.Single(m => m.Id == worker);
            checks.Equal("running", runningAgain.State, "failed worker transitions cleanly to running on recovery send");
            checks.Check(string.IsNullOrEmpty(runningAgain.Result),
                "resuming a failed member immediately clears stale failure Result while running");
        }
        finally
        {
            fixture.Model.Hold = null;
            resumeHold.TrySetResult();
        }
        await client.TeamAsync(new("wait", team.Id, worker), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        var lastReq = fixture.Model.Requests.Skip(reqCountBefore).Last();
        checks.Check(lastReq.Contains("\"model\":\"backup-fast-model\"", StringComparison.Ordinal),
            "revived worker actually calls the switched backup model");
        checks.Check(lastReq.Contains("produce large report", StringComparison.Ordinal),
            "hot model failover preserves the subordinate's prior conversation context");

        // 7. Busy operator immediately receives passive_in_turn failure alert when a subordinate fails mid-turn.
        var busyHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = busyHold.Task;
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "root busy while child fails"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            fixture.Model.ErrorStatuses.Enqueue(400);
            await client.TeamAsync(new("send", team.Id, worker, Body: "fail while operator busy"), token);
            await UntilAsync(() => LogOf(fixture, root).Read().Any(e =>
                e.Inbound is { Delivery: InboundDelivery.Passive, SafePoint: true } i &&
                i.From == worker && i.Body.Contains("执行失败", StringComparison.Ordinal) &&
                i.Body.Contains("injected failure", StringComparison.Ordinal)), token);
            checks.Check(true, "busy operator immediately receives passive_in_turn failure alert with error detail");
        }
        finally
        {
            fixture.Model.Hold = null;
            busyHold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);

        // 8. Model/Effort persisted on settlement survives session unload / host restart (never drops back to null).
        await fixture.RestartAsync();
        await using var afterRestartClient = await fixture.ConnectAsync("labmem-upgrades-post-restart");
        var afterRestartTeam = (await afterRestartClient.TeamAsync(new("status", team.Id), token)).Teams.Single();
        var afterRestartRoot = afterRestartTeam.Members.Single(m => m.Id == root);
        var afterRestartWorker = afterRestartTeam.Members.Single(m => m.Id == worker);
        checks.Equal("main-chat-model", afterRestartRoot.Model, "root Model persists across host restart even before live session reload");
        checks.Equal("backup-fast-model", afterRestartWorker.Model, "worker Model persists across host restart even before live session reload");
        checks.Equal("high", afterRestartWorker.Effort, "worker Effort persists across host restart even before live session reload");
    }

    private static async Task MultiLevelPeerAndModelProfilesAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        // 配置 ModelProfiles（strong / fast）与事实板唤醒标签，验证 Turn 1 提示词自动注入、@tier 解析、peer 优选 strong 与非根唤醒。
        new Fumo.Security.SecurityPolicyStore(fixture.Layout.Root).Update(s => s with
        {
            Dispatch = s.Dispatch with
            {
                ModelProfiles = new Dictionary<string, DispatchModelProfile>(StringComparer.OrdinalIgnoreCase)
                {
                    ["strong"] = new("strong-architect-model", "xhigh", "核心架构与平级协作者"),
                    ["fast"] = new("fast-worker-model", "max", "并行调研与轻量分片"),
                },
            },
        });
        fixture.Model.ModelsJsonOverride = """{"data":[{"id":"main-chat-model"},{"id":"strong-architect-model"},{"id":"fast-worker-model"}]}""";
        var hub = fixture.Runtime.Hub;
        hub.Manager.Settings.Update(s => s with
        {
            TeamReports = new TeamReportSettings
            {
                BoardWakeTags = ["urgent"],
                BoardWakeCooldownSeconds = 60,
            },
        });
        await using var client = await fixture.ConnectAsync("multilevel-peer-test");
        var root = (await CreateAsync(fixture, client, token)).Id;

        // 1. Turn 1 prompt section automatically renders configured @strong / @fast profiles via HostRuntime.ResolveDispatch.
        await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "check turn-1 profiles"), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        var rootTurn1 = fixture.Model.Requests.Last();
        checks.Check(rootTurn1.Contains("@strong", StringComparison.Ordinal) &&
                     rootTurn1.Contains("strong-architect-model", StringComparison.Ordinal) &&
                     rootTurn1.Contains("@fast", StringComparison.Ordinal) &&
                     rootTurn1.Contains("fast-worker-model", StringComparison.Ordinal),
            "Turn 1 prompt automatically injects Dispatch.ModelProfiles via HostRuntime.ResolveDispatch");

        // 2. Multi-level hierarchy (root -> mid -> leafA & leafB) + tier/@profile model resolution.
        var team = (await hub.Teams.ExecuteAsync(new("summon", Goal: "root-goal",
            Tasks:
            [
                new("manage sub-workers", Name: "mid", Workspace: "shared_rw") { Tier = "fast" },
                new("peer architect review", Name: "peer-arch", Workspace: "shared_rw") { Relation = "peer" },
            ]), root, token)).Teams.Single();
        var teamId = team.Id;
        var mid = team.Members.Single(m => m.Name == "mid").Id;
        var peerArch = team.Members.Single(m => m.Name == "peer-arch").Id;
        await client.TeamAsync(new("lifetime", teamId, Body: "finish"), token);
        await client.TeamAsync(new("wait", teamId, mid), token);
        await client.TeamAsync(new("wait", teamId, peerArch), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        var afterFirst = (await client.TeamAsync(new("status", teamId), token)).Teams.Single();
        var midSnap = afterFirst.Members.Single(m => m.Id == mid);
        var peerSnap = afterFirst.Members.Single(m => m.Id == peerArch);
        checks.Equal("fast-worker-model", midSnap.Model, "tasks[].tier resolves fast profile model");
        checks.Equal("max", midSnap.Effort, "tasks[].tier resolves fast profile effort");
        checks.Check(peerSnap.IsPeer && peerSnap.IdleWake == false && peerSnap.Model == "strong-architect-model" && peerSnap.Effort == "xhigh",
            "relation=peer sets IsPeer, defaults IdleWake=false, and auto-prefers configured @strong tier");
        checks.Check(afterFirst.Edges.Any(e => e.Kind == "peer" && (e.From == root && e.To == peerArch || e.From == peerArch && e.To == root)),
            "relation=peer materializes initiator<->peer edge");

        // Initiator model cannot unilaterally stop or retire a peer, whereas human retains supreme authority.
        await checks.ThrowsAsync<UnauthorizedAccessException>(() =>
            hub.Teams.ExecuteAsync(new("stop", teamId, peerArch), root, token),
            "initiator model cannot unilaterally stop a peer");
        await checks.ThrowsAsync<UnauthorizedAccessException>(() =>
            hub.Teams.ExecuteAsync(new("retire", teamId, peerArch), root, token),
            "initiator model cannot unilaterally retire a peer");

        // Default team(wait) without memberId does NOT block on an active peer.
        var peerHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = peerHold.Task;
        try
        {
            await client.TeamAsync(new("send", teamId, peerArch, Body: "peer busy work"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var waitPeerSkipped = await hub.Teams.ExecuteAsync(new("wait", teamId), root, token);
            checks.Check(waitPeerSkipped.Message != "suspended",
                "default wait without memberId does not block on a running peer collaborator");
        }
        finally
        {
            fixture.Model.Hold = null;
            peerHold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);

        // Summon 2 grandchildren (leafA, leafB) under mid using @fast alias syntax.
        fixture.Model.Chunks = ["grandchild-secret-deliverable"];
        var withLeaves = (await hub.Teams.ExecuteAsync(new("summon", teamId, Goal: "sub-work",
            Tasks:
            [
                new("leaf A work", Name: "leafA", Workspace: "shared_rw", Model: "@fast"),
                new("leaf B work", Name: "leafB", Workspace: "shared_rw", Model: "@fast"),
            ]), mid, token)).Teams.Single();
        var leafA = withLeaves.Members.Single(m => m.Name == "leafA").Id;
        var leafB = withLeaves.Members.Single(m => m.Name == "leafB").Id;
        await client.TeamAsync(new("wait", teamId, leafA), token);
        await client.TeamAsync(new("wait", teamId, leafB), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // 3. Ancestor (root) can read grandchild Result, send directly to grandchild, and connect two grandchildren!
        var rootView = (await hub.Teams.ExecuteAsync(new("read_result", teamId, leafA), root, token)).Teams.Single();
        checks.Check(rootView.Members.Single(m => m.Id == leafA).Result?.Contains("grandchild-secret-deliverable", StringComparison.Ordinal) == true,
            "root ancestor can read grandchild Result directly across multiple levels");
        await hub.Teams.ExecuteAsync(new("connect", teamId, leafA, OtherId: leafB), root, token);
        checks.Check((await client.TeamAsync(new("status", teamId), token)).Teams.Single().Edges
                .Any(e => e.Kind == "introduction" && (e.From == leafA && e.To == leafB || e.From == leafB && e.To == leafA)),
            "root ancestor can connect two grandchildren directly");
        await hub.Teams.ExecuteAsync(new("send", teamId, leafA, Body: "direct guidance from root"), root, token);
        await client.TeamAsync(new("wait", teamId, leafA), token);
        await UntilAsync(() => !hub.AnyBusy, token);

        // 4. wait(scope: "subtree") via real K1 tool call waits for unsettled grandchild even when direct child mid is already idle!
        var leafHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = leafHold.Task;
        try
        {
            await hub.Teams.ExecuteAsync(new("send", teamId, leafB, Body: "grandchild still working"), mid, token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var directWait = await hub.Teams.ExecuteAsync(new("wait", teamId) { Scope = "direct" }, root, token);
            checks.Check(directWait.Message != "suspended", "wait(scope=direct) returns immediately when direct child mid is idle");
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","scope":"subtree"}"""));
            fixture.Model.Hold = null;
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait on whole subtree"), token);
            await UntilAsync(() => hub.Teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == root) is
                { State: "suspended", WaitScope: "subtree", WaitCall: not null } && !hub.FindLive(root)!.State.Busy, token);
            checks.Check(true, "wait(scope=subtree) suspends root while grandchild leafB is running");
            // While root is suspended in wait, verify team(model) can switch a suspended member's model via tier!
            var switched = await client.TeamAsync(new("model", teamId, root) { Tier = "strong" }, token);
            checks.Equal("strong-architect-model", switched.Teams.Single().Members.Single(m => m.Id == root).Model,
                "team(model) supports switching model via tier even while member is suspended");
        }
        finally
        {
            fixture.Model.Hold = null;
            leafHold.TrySetResult();
        }
        await client.TeamAsync(new("wait", teamId, leafB), token);
        await client.TeamAsync(new("wait", teamId, root), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        checks.Equal("idle", (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == root).State,
            "root resumes cleanly after subtree grandchild settles");

        // 5. Non-root board wake: posting a board entry with tag "urgent" wakes idle peer collaborator (not just root!).
        var beforePeerReqCount = fixture.Model.Requests.Count;
        await hub.Teams.ExecuteAsync(new("post", teamId, Title: "紧急接口变更", Body: "需要平级架构师同步复核", Tags: ["urgent"]), mid, token);
        await client.TeamAsync(new("wait", teamId, peerArch), token);
        await client.TeamAsync(new("wait", teamId, root), token);
        await UntilAsync(() => fixture.Model.Requests.Count > beforePeerReqCount && !hub.AnyBusy, token);
        checks.Check(LogOf(fixture, peerArch).Read().Any(e => e.Inbound?.Body.Contains("紧急接口变更", StringComparison.Ordinal) == true),
            "board wake tags wake idle peer collaborator in addition to root");

        // 6. Active compact watch view ALWAYS truncates Member.Result to <= 1501 chars (L2 fix).
        var longHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Chunks = [new string('Z', 4000)];
        await client.TeamAsync(new("send", teamId, leafA, Body: "produce huge result"), token);
        await client.TeamAsync(new("wait", teamId, leafA), token);
        await UntilAsync(() => !hub.AnyBusy, token);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = longHold.Task;
        try
        {
            await client.TeamAsync(new("send", teamId, leafB, Body: "keep team active"), token);
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var compactWatch = hub.Teams.CaptureTeamWatch().Snapshot.Teams.Single(t => t.Id == teamId);
            var compactLeafA = compactWatch.Members.Single(m => m.Id == leafA);
            checks.Check(compactLeafA.Result is { Length: <= 1501 },
                $"compact watch truncates Member.Result even while team is active (len={compactLeafA.Result?.Length})");
        }
        finally
        {
            fixture.Model.Hold = null;
            longHold.TrySetResult();
        }
        await UntilAsync(() => !hub.AnyBusy, token);

        // 7. Human CAN retire peer cleanly.
        await client.TeamAsync(new("retire", teamId, peerArch), token);
        checks.Equal("ended", (await client.TeamAsync(new("status", teamId), token)).Teams.Single().Members.Single(m => m.Id == peerArch).State,
            "human retains supreme authority to retire a peer");
    }

    private static async Task GitAsync(string workingDirectory, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {await proc.StandardError.ReadToEndAsync()}");
    }
}
