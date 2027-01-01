using System.Text.Json;
using Fumo.Kernel;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// Labmem 收敛小升级（吸收 Autolith 精华而不引入平行 ParticipantRegistry）全链路回归测试：
/// 1) TeamStore 中部删员（>=4 成员触发 TeamChanges.Removed 下标前移）+ Compact + 重放后 _membership、账单 DetachedTokens 与 _summoned 完整一致；
/// 2) team detach：
///    - 拒绝脱离根会话；拒绝脱离仍有 HasUnproposedChanges 的 rw 成员；
///    - 脱离中间协调成员 lead 时不杀其直属下属 worker，将其安全向上改挂至 root（OperatorId / OperatorChain / operator 边同步收缩且权限严格单调不放宽），并保留 lead 的历史账单与完整对话历史；
///    - 脱离后的独立会话可无缝执行 session.handover 或重新 team attach 到其他团队；
/// 3) session.handover（原房间留档跨项目交接）：
///    - 拒绝交接仍在 Labmem 团队内的成员（要求先 team detach）；
///    - 源会话历史、文件与检查点完好留在项目 A 并写入 participant-departed；
///    - 目标项目 B 严格重算 locks.json（Human 范围锁绝不被项目 A 的 Full 突破）、清空目标房间前任临时会话提权、不硬灌目标房间既有旧历史（保留供按需 recall）、独立本地化图片资产（耐受源会话资产删除）；
///    - 预检挡掉项目不匹配的目标会话且不误写源会话 participant-departed；
///    - 经真实 WebSocket RPC（RemoteHostClient.HandoverSessionAsync）端到端打通。
/// </summary>
internal static class LabmemHandoverTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("LabmemHandoverTests failed: " + message);
    }

    public static async Task RunAsync()
    {
        TestTeamStoreMiddleDetachAndCompaction();
        TestCliAndToolContracts();
        await TestDetachReparentAndCrossProjectHandoverAsync();
    }

    private static void TestTeamStoreMiddleDetachAndCompaction()
    {
        var root = Fixture.NewRoot("labmem-store-detach");
        try
        {
            var start = DateTimeOffset.UnixEpoch;
            var rootId = new AgentIdentity("m0", "t-detach");
            var m1Id = rootId.Delegate("m1", "t-detach", "lead");
            var m2Id = m1Id.Delegate("m2", "t-detach", "worker");
            var m3Id = rootId.Delegate("m3", "t-detach", "worker");
            var m4Id = rootId.Delegate("m4", "t-detach", "worker");

            var initial = new TeamSnapshot(
                "t-detach", "detach-store-test", start,
                [
                    new("m0", "Root", "goal", "idle", null, "rw", Tokens: 100, Identity: rootId),
                    new("m1", "Lead", "lead", "idle", "m0", "ro", Tokens: 250, Identity: m1Id),
                    new("m2", "Child", "child", "idle", "m1", "ro", Tokens: 75, Identity: m2Id),
                    new("m3", "Sib1", "sib1", "idle", "m0", "ro", Tokens: 50, Identity: m3Id),
                    new("m4", "Sib2", "sib2", "idle", "m0", "ro", Tokens: 25, Identity: m4Id),
                ],
                [new("m0", "m1", "operator"), new("m1", "m2", "operator"), new("m0", "m3", "operator"), new("m0", "m4", "operator")],
                [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));

            using (var store = new TeamStore(root))
            {
                store.Append("t-detach", "summon", initial);
                Assert(store.Get("t-detach")!.Bill.Tokens == 500, "初始团队账单合计 500 tokens");
                Assert(store.WasSummoned("t-detach", "m1"), "初始 m1 标记为 summoned");

                // 模拟从 5 成员数组中部移除 m1（触发 TeamChanges.Removed 差量前移），同时把 m2 改挂到 m0
                var cur = store.Get("t-detach")!;
                var m2Updated = cur.Members[2] with
                {
                    OperatorId = "m0",
                    Identity = cur.Members[2].Identity! with { OperatorChain = Array.AsReadOnly(["m0"]) },
                };
                var afterDetach = cur with
                {
                    Updated = start.AddSeconds(5),
                    Members = [cur.Members[0], m2Updated, cur.Members[3], cur.Members[4]],
                    Edges = [new("m0", "m2", "operator"), new("m0", "m3", "operator"), new("m0", "m4", "operator")],
                };
                var committed = store.Append("t-detach", "detach", afterDetach);
                Assert(committed.Bill.Tokens == 500, $"detach m1 后账单仍保留 m1 的 250 历史 tokens（实际={committed.Bill.Tokens}）");
                Assert(store.ForMember("m1") is null && store.Binding("m1") is null, "m1 已从 TeamStore._membership 彻底解绑");
                Assert(!store.WasSummoned("t-detach", "m1"), "m1 已从 _summoned 清除");
                Assert(store.Binding("m2")?.OperatorId == "m0", "中部删除后移位成员 m2 的 _membership 索引准确无误");
                Assert(store.Binding("m3")?.Id == "m3" && store.Binding("m4")?.Id == "m4", "移位成员 m3/m4 的 _membership 索引全部准确");

                Assert(store.Compact("t-detach"), "支持压缩带 DetachedTokens 的团队日志");
            }

            // 重开 TeamStore 验证压缩检查点与索引重放 100% 一致
            using (var reopened = new TeamStore(root))
            {
                var snap = reopened.Get("t-detach")!;
                Assert(snap.Bill.Tokens == 500, $"压缩并重启后团队账单仍完整保留 500 tokens（实际={snap.Bill.Tokens}）");
                Assert(reopened.ForMember("m1") is null, "重启后 m1 仍为自由未绑定状态");
                Assert(reopened.Binding("m2")?.OperatorId == "m0", "重启后 m2 改挂关系完整保留");
                Assert(reopened.Binding("m4")?.Id == "m4", "重启后尾成员 m4 绑定完整保留");
            }
        }
        finally
        {
            HostTestScratch.TryDelete(root);
        }
    }

    private static void TestCliAndToolContracts()
    {
        var cliCmd = CliTeamCommands.Parse(["detach", "team-1", "mem-2"]);
        Assert(cliCmd.Action == "detach" && cliCmd.TeamId == "team-1" && cliCmd.MemberId == "mem-2",
            "CLI `team detach <team> <member>` 解析为 detach 命令");

        var toolCmd = TeamTools.Parse(
            new PureToolCall("c1", CapabilityNames.Team, """{"action":"detach","member_id":"mem-2"}"""),
            CapabilityNames.Team);
        Assert(toolCmd.Action == "detach" && toolCmd.MemberId == "mem-2",
            "TeamTools 支持 action=detach 与 member_id 别名");
        Assert(!TeamExternalContract.IsAllowedAction("detach"),
            "外部操作者契约默认不暴露 detach");
    }

    private static async Task TestDetachReparentAndCrossProjectHandoverAsync()
    {
        var root = Fixture.NewRoot("labmem-handover");
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var projectA = Directory.CreateDirectory(Path.Combine(root, "project-a")).FullName;
            var projectB = Directory.CreateDirectory(Path.Combine(root, "project-b")).FullName;
            var projectUntrusted = Directory.CreateDirectory(Path.Combine(root, "project-untrusted")).FullName;
            // 在未信任项目放一个受保护的 .fumo/mcp.json 以触发 ProjectTrust 检查
            Directory.CreateDirectory(Path.Combine(projectUntrusted, ".fumo"));
            File.WriteAllText(Path.Combine(projectUntrusted, ".fumo", "mcp.json"), """{"mcpServers":{}}""");

            var layout = new AppDataLayout(dataRoot);
            layout.EnsureCreated();

            // 在项目 B 的 .fumo/locks.json 中把 session.approval 范围锁死为仅允许 Human
            var lockStoreB = new PermissionLockStore(dataRoot, projectB);
            var boundedHuman = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["enum"] = new[] { "Human" } });
            var lockRes = lockStoreB.SetProject(CapabilityRegistry.SessionApproval,
                new LockSpec(PermissionLockState.Bounded, Bound: boundedHuman, SetBy: "human"));
            Assert(lockRes.Success, "写入项目 B Human 范围锁成功：" + lockRes.Message);

            await using var host = await HostRuntime.StartAsync(new HostRuntimeOptions(layout)
            {
                Port = 0,
                ExtensionRoots = [],
                SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = false,
            });

            var hub = host.Hub;
            var teams = hub.Teams;

            // 1. 在项目 A 建立根会话、中间协调会话 lead（ro）、以及子会话 worker（ro），并组装 3 层 Labmem 团队
            var rootSession = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "root-A", Trust: true), CancellationToken.None, focus: false);
            var leadSession = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "lead-A", Trust: true), CancellationToken.None, focus: false);
            var workerSession = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "worker-A", Trust: true), CancellationToken.None, focus: false);
            var dirtySession = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "dirty-A", Trust: true), CancellationToken.None, focus: false);

            // 给 lead 会话写入带图片附件的真实对话上下文
            const string samplePngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+pS8kAAAAASUVORK5CYII=";
            string? sourceAssetPath;
            using (var acquiredLead = await AcquireAsync(hub, leadSession.Id))
            {
                var nativeLead = (NativeCSharpChatSession)acquiredLead.Session.Session.Chat;
                Assert(nativeLead.CurrentApprovalLevel == ApprovalLevel.Full, "项目 A 会话初始审批为 Full");
                var leadSessionFile = NativeSessionFactory.SessionFilePath(layout, leadSession.ProjectId, leadSession.Id);
                sourceAssetPath = SessionImageStore.Save(leadSessionFile, samplePngBase64, "image/png");
                Assert(!string.IsNullOrWhiteSpace(sourceAssetPath) && File.Exists(sourceAssetPath), "源会话图片已写入 .assets/");
                nativeLead.RestoreHistory([
                    new PureAgentMessage(PureAgentRole.User, "请分析 Project A 的核心架构瓶颈")
                    {
                        Images = [new PureImageAttachment("image/png", "", FilePath: sourceAssetPath)]
                    },
                    new PureAgentMessage(PureAgentRole.Assistant, "LABMEM-LEAD-INSIGHT: 序列化热路径需切零拷贝，同时保留工作区单调边界。")
                ]);
            }

            // 创建 1 支团队：直接通过 TeamRuntime 接入 lead（挂在 root 下）与 worker（挂在 lead 下）
            // 先创建团队种子（经普通 attach 需已有团队：构造最小团队或直接用 TeamStore? 用 TeamRuntime 公共路径最真实！）
            // 这里通过 TeamRuntime.ExecuteAsync 先在 rootSession 创建单成员团队，或直接在同一项目 attach：
            var seedTeamId = "team-detach-e2e";
            await SeedThreeLevelTeamAsync(host, layout, seedTeamId, projectA, rootSession.Id, leadSession.Id, workerSession.Id, dirtySession.Id);

            // 2. 防御校验：拒绝脱离根会话；拒绝脱离未提交改动成员 dirtySession；拒绝在脱离前直接交接团队成员
            await AssertThrowsAsync<InvalidOperationException>(
                () => teams.ExecuteAsync(new TeamCommand("detach", seedTeamId, rootSession.Id), null, CancellationToken.None),
                "拒绝 detach 团队根会话");

            await AssertThrowsAsync<InvalidOperationException>(
                () => teams.ExecuteAsync(new TeamCommand("detach", seedTeamId, dirtySession.Id), null, CancellationToken.None),
                "拒绝 detach 仍有 HasUnproposedChanges 的 rw 成员");

            await AssertThrowsAsync<InvalidOperationException>(
                () => hub.HandoverSessionAsync(new HostHandoverSessionArgs(leadSession.Id, projectB, Trust: true), CancellationToken.None),
                "拒绝在未 detach 时直接跨项目 handover 团队成员");

            // 3. 安全 detach 中间父节点 leadSession：不杀下属 workerSession，将其向上改挂至 rootSession，并保留历史账单！
            var detachResult = await teams.ExecuteAsync(new TeamCommand("detach", seedTeamId, leadSession.Id), null, CancellationToken.None);
            Assert(detachResult.Message?.Contains("向上改挂", StringComparison.Ordinal) == true,
                "detach 返回摘要明确说明直属下属已向上改挂：" + detachResult.Message);

            var teamAfterDetach = detachResult.Teams.Single();
            Assert(teamAfterDetach.Members.All(m => m.Id != leadSession.Id), "lead 已离开 team.Members");
            Assert(teams.FindTeamForMember(leadSession.Id) is null, "TeamRuntime.FindTeamForMember(lead) 为 null，已成为自由普通会话");
            Assert(teamAfterDetach.Bill.Tokens == 420, $"团队账单完整保留 lead 的 300 + 其余成员 120 = 420 tokens（实际={teamAfterDetach.Bill.Tokens}）");

            var reparentedWorker = teamAfterDetach.Members.Single(m => m.Id == workerSession.Id);
            Assert(reparentedWorker.OperatorId == rootSession.Id, "worker 的 OperatorId 已安全改挂至 rootSession");
            Assert(reparentedWorker.Identity?.OperatorChain.SequenceEqual([rootSession.Id]) == true,
                "worker 的 OperatorChain 收缩为 [rootSession]，满足 MemberIdentity/IssuerOf 不变量");
            Assert(reparentedWorker.Identity?.Permissions.Grants == AgentGrants.None,
                "worker 的权限天花板严格单调保持不变（绝未因向上改挂而放宽）");
            Assert(teamAfterDetach.Edges.Any(e => e.Kind == "operator" && e.From == rootSession.Id && e.To == workerSession.Id),
                "operator 边已重写为 root -> worker");
            Assert(!teamAfterDetach.Edges.Any(e => e.From == leadSession.Id || e.To == leadSession.Id),
                "已清理所有指向已离队成员 lead 的旧边");
            Assert(teamAfterDetach.Inbox.Any(n => n.To == rootSession.Id && n.Delivery == "passive" && n.Body.Contains(leadSession.Id, StringComparison.Ordinal)),
                "新上级 root 收到直属下属改挂的被动告知");

            // 验证 detach 后的 lead 会话作为普通自由会话重新打开时完整保留对话历史
            using (var acquiredFreed = await AcquireAsync(hub, leadSession.Id))
            {
                var nativeFreed = (NativeCSharpChatSession)acquiredFreed.Session.Session.Chat;
                Assert(nativeFreed.Host?.Agent?.TeamId is null, "detach 后重新装载的会话不再携带旧 TeamId");
                Assert(nativeFreed.GetHistoryMessages().Any(m => m.Content.Contains("LABMEM-LEAD-INSIGHT", StringComparison.Ordinal)),
                    "detach 后独立会话完整保留原对话历史");
            }

            // 4. 在项目 B 准备带旧历史 + 旧临时会话提权的目标会话 B
            var sessionB = await hub.CreateAsync(new HostCreateArgs(projectB, Name: "room-B", Trust: true), CancellationToken.None, focus: false);
            using (var acquiredB = await AcquireAsync(hub, sessionB.Id))
            {
                var nativeB = (NativeCSharpChatSession)acquiredB.Session.Session.Chat;
                Assert(nativeB.CurrentApprovalLevel == ApprovalLevel.Human,
                    $"项目 B 会话受 locks.json 约束为 Human（实际={nativeB.CurrentApprovalLevel}）");
                nativeB.RestoreHistory([
                    new PureAgentMessage(PureAgentRole.User, "PROJECT-B-PREEXISTING-SECRET"),
                    new PureAgentMessage(PureAgentRole.Assistant, "existing reply in B")
                ]);
                var priorElev = new SessionElevationTracker((KernelEventLog)nativeB.KernelEvents);
                priorElev.AppendHumanElevation("fumo.model-grant.parameters", "grant", JsonSerializer.SerializeToElement(true));
                Assert(priorElev.GetElevatedModelGrants().HasFlag(ModelGrant.Parameters),
                    "迁入前房间 B 存在前任临时提权 ModelGrant.Parameters");
            }

            // 5. 防御预检：未信任项目拒绝交接；目标会话与项目不匹配时拒绝交接且绝不在源会话误写 participant-departed
            await AssertThrowsAsync<InvalidOperationException>(
                () => hub.HandoverSessionAsync(new HostHandoverSessionArgs(leadSession.Id, projectUntrusted, Trust: false), CancellationToken.None),
                "未信任目标项目且 Trust=false 时返回 project-trust-required");

            await AssertThrowsAsync<InvalidOperationException>(
                () => hub.HandoverSessionAsync(new HostHandoverSessionArgs(leadSession.Id, projectB, TargetSessionId: rootSession.Id, Trust: true), CancellationToken.None),
                "拒绝将项目 A 的会话 ID 冒充项目 B 目标会话");

            using (var checkSrc = await AcquireAsync(hub, leadSession.Id))
            {
                var nativeSrc = (NativeCSharpChatSession)checkSrc.Session.Session.Chat;
                Assert(!nativeSrc.KernelEvents.ReadFull().Any(e => e.Kind == "participant-departed"),
                    "预检失败绝不污染源会话日志（未写入 participant-departed）");
            }

            // 6. 经真实 WebSocket RPC（RemoteHostClient.HandoverSessionAsync）把刚 detach 的 lead 跨项目留档交接至项目 B 的已有会话 B！
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "test-handover-client") { StartHost = false });
            var handoverRes = await client.HandoverSessionAsync(new HostHandoverSessionArgs(
                SourceSessionId: leadSession.Id,
                TargetProjectPath: projectB,
                TargetSessionId: sessionB.Id,
                Goal: "将零拷贝分析落地到项目 B",
                Trust: true));

            Assert(handoverRes.SourceSessionId == leadSession.Id, "Handover 回执返回正确源会话 ID");
            Assert(handoverRes.TargetSession.Id == sessionB.Id && !handoverRes.CreatedTargetSession, "Handover 复用了既有目标会话 B");
            Assert(handoverRes.EffectiveTargetApproval == ApprovalLevel.Human,
                $"跨项目交接后项目 B 严格执行 Human 锁（实际={handoverRes.EffectiveTargetApproval}），项目 A 的 Full 绝不偷渡");

            // 核对源会话 A 完整留档在原项目并写入 participant-departed
            using (var acquiredA = await AcquireAsync(hub, leadSession.Id))
            {
                var nativeA = (NativeCSharpChatSession)acquiredA.Session.Session.Chat;
                var eventsA = nativeA.KernelEvents.ReadFull();
                Assert(eventsA.Any(e => e.Message?.Content.Contains("LABMEM-LEAD-INSIGHT", StringComparison.Ordinal) == true),
                    "原房间留档：源会话 A 历史完好保留在项目 A");
                Assert(eventsA.Any(e => e.Kind == "participant-departed" && e.Detail == leadSession.Id),
                    "源会话 A 记录了 participant-departed 审计事件");
            }

            // 删除源会话的图片目录，验证目标会话 B 的图片资产已独立外部化
            var srcAssetDir = Path.GetDirectoryName(sourceAssetPath!)!;
            if (Directory.Exists(srcAssetDir)) Directory.Delete(srcAssetDir, recursive: true);

            // 核对目标会话 B：携带 A 洞察 + 不硬灌 B 旧历史 + 清空旧提权 + 图片仍可读 + 旧历史供 recall
            using (var acquiredB = await AcquireAsync(hub, sessionB.Id))
            {
                var nativeB = (NativeCSharpChatSession)acquiredB.Session.Session.Chat;
                var liveViewB = nativeB.GetActiveContextView();
                Assert(liveViewB.Any(m => m.Content.Contains("LABMEM-LEAD-INSIGHT", StringComparison.Ordinal)),
                    "目标会话 B 活跃上下文保留了从项目 A 交接的思考洞察");
                Assert(!liveViewB.Any(m => m.Content.Contains("PROJECT-B-PREEXISTING-SECRET", StringComparison.Ordinal)),
                    "目标会话 B 既有旧历史不硬灌进活跃上下文窗口");
                Assert(liveViewB[^1].Origin == PureAgentMessage.OriginKernelNote &&
                       liveViewB[^1].Content.Contains("将零拷贝分析落地到项目 B", StringComparison.Ordinal),
                    "目标会话 B 尾部注入含目标的交接注记");

                var postElev = new SessionElevationTracker((KernelEventLog)nativeB.KernelEvents);
                Assert(!postElev.GetElevatedModelGrants().HasFlag(ModelGrant.Parameters),
                    "交接迁入后自动清空目标房间前任临时会话提权");

                var imgInB = liveViewB.SelectMany(m => m.Images ?? []).FirstOrDefault();
                Assert(imgInB is not null && !string.IsNullOrWhiteSpace(imgInB.FilePath) && File.Exists(imgInB.FilePath),
                    "图片资产已独立落地到目标会话 B 的 .assets/ 目录");
                Assert(string.Equals(SessionImageStore.Resolve(imgInB!), samplePngBase64, StringComparison.Ordinal),
                    "源会话 .assets/ 删除后，目标会话 B 图片内容依然完整可读");

                var roomTranscriptB = nativeB.GetHistoryMessages();
                Assert(roomTranscriptB.Any(m => m.Content == "PROJECT-B-PREEXISTING-SECRET"),
                    "目标房间 B 既有旧历史完整保留于转录与事件日志供按需 recall");
            }

            // 7. 自动创建目标新会话的留档交接（TargetSessionId = null）
            var freshHandover = await client.HandoverSessionAsync(new HostHandoverSessionArgs(
                SourceSessionId: leadSession.Id,
                TargetProjectPath: projectB,
                Name: "B-fresh-handover",
                Trust: true));
            Assert(freshHandover.CreatedTargetSession && freshHandover.TargetSession.Id != sessionB.Id && freshHandover.TargetSession.Name == "B-fresh-handover",
                "TargetSessionId 为空时自动在项目 B 创建独立新会话并完成交接");
            Assert(freshHandover.EffectiveTargetApproval == ApprovalLevel.Human,
                "新建目标会话同样强制执行项目 B 的 Human 范围锁");

            // 8. 验证 detach 后的自由会话也可立即重新 team attach 回团队（形成 attach <-> detach 对称闭环）
            var reattachRes = await teams.ExecuteAsync(
                new TeamCommand("attach", seedTeamId, leadSession.Id, Workspace: "ro"),
                null,
                CancellationToken.None);
            Assert(reattachRes.Teams.Single().Members.Any(m => m.Id == leadSession.Id),
                "detach 释放为自由会话后可再次平滑 team attach 回团队");
        }
        finally
        {
            HostTestScratch.TryDelete(root);
        }
    }

    private static async Task SeedThreeLevelTeamAsync(
        HostRuntime host,
        AppDataLayout layout,
        string teamId,
        string projectPath,
        string rootId,
        string leadId,
        string workerId,
        string dirtyId)
    {
        var rootIdentity = new AgentIdentity(rootId, teamId);
        var leadIdentity = rootIdentity.Delegate(leadId, teamId, "lead", new AgentPermissions
        {
            Dispatch = DispatchPolicy.Default with { AllowedWorkspaces = MemberWorkspaceFlags.None | MemberWorkspaceFlags.Ro }
        });
        var workerIdentity = leadIdentity.Delegate(workerId, teamId, "worker", new AgentPermissions
        {
            Grants = AgentGrants.None,
            Dispatch = DispatchPolicy.Default with { AllowedWorkspaces = MemberWorkspaceFlags.None | MemberWorkspaceFlags.Ro }
        });
        var dirtyIdentity = rootIdentity.Delegate(dirtyId, teamId, "editor");

        var now = DateTimeOffset.UtcNow;
        var snap = new TeamSnapshot(
            teamId,
            "三层协作测试",
            now,
            [
                new(rootId, "Root", "主目标", "idle", null, "rw", Tokens: 50, Identity: rootIdentity, Project: projectPath),
                new(leadId, "Lead", "中间协调", "idle", rootId, "ro", Tokens: 300, Identity: leadIdentity, Project: projectPath),
                new(workerId, "Worker", "底层只读调研", "idle", leadId, "ro", Tokens: 40, Identity: workerIdentity, Project: projectPath),
                new(dirtyId, "DirtyEditor", "未提交修改者", "idle", rootId, "rw", Tokens: 30, Identity: dirtyIdentity, Project: projectPath)
                {
                    HasUnproposedChanges = true,
                },
            ],
            [
                new(rootId, leadId, "operator"),
                new(leadId, workerId, "operator"),
                new(rootId, dirtyId, "operator"),
            ],
            [],
            [],
            new(0, 0, 0, 0, 0, 0, 0, 0, 0));

        // 通过 TeamRuntime 内部的 TeamStore 写入种子并卸掉内存中的旧自由会话，使后续按真实团队成员语义加载。
        var storeField = typeof(TeamRuntime).GetField("_store", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var store = (TeamStore)storeField.GetValue(host.Hub.Teams)!;
        await host.Hub.RebindIdleAsync([rootId, leadId, workerId, dirtyId], false, _ =>
        {
            store.Append(teamId, "summon", snap);
            return new TeamResult([]);
        }, CancellationToken.None);
    }

    private static async Task<AcquiredSession> AcquireAsync(SessionHub hub, string sessionId)
    {
        var (session, pin) = await hub.AcquireAsync(sessionId, CancellationToken.None);
        return new AcquiredSession(session, pin);
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name} ({message}), but call succeeded.");
    }

    private sealed class AcquiredSession(HubSession session, IDisposable pin) : IDisposable
    {
        public HubSession Session { get; } = session;
        public void Dispose() => pin.Dispose();
    }
}
