using System.Text.Json;
using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// M3（Track C）Daemon 级跨项目游牧主体回归测试（Participant ≠ Channel）：
/// 1) 主体在项目 A 产生真实对话历史后停泊（ParkAsync），思维快照原子落盘，原会话保留历史与 participant-departed；
/// 2) 停泊绝不影响子代主体，且 @parent 路由自动跳过 parked 祖先向上冒泡；
/// 3) 重建 ParticipantRegistry 跨重启无损恢复 parked 主体与思维快照；
/// 4) MoveAsync 跨项目迁入项目 B（项目 B 存在严格 locks.json 约束 session.approval=Human + 既有旧历史）：
///    - 目标项目 B 的权限锁 100% 强制生效，项目 A 的 Full 授权绝不偷渡；
///    - 目标会话 B 既有旧历史不硬灌入迁入主体上下文，仍留在 B 的 KernelEventLog 供按需 recall；
///    - 拒绝向已有其他驻留主体的房间重复迁入；
///    - 拒绝将项目 A 的会话 ID 冒充项目 B 路径绕过权限边界。
/// </summary>
internal static class ParticipantMigrationTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ParticipantMigrationTests failed: " + message);
    }

    public static async Task RunAsync()
    {
        var root = Fixture.NewRoot("nomadic-participants");
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var projectA = Directory.CreateDirectory(Path.Combine(root, "project-a")).FullName;
            var projectB = Directory.CreateDirectory(Path.Combine(root, "project-b")).FullName;
            var layout = new AppDataLayout(dataRoot);
            layout.EnsureCreated();

            // 在项目 B 的 .fumo/locks.json 中把 session.approval 范围锁死为仅允许 Human！
            var lockStoreB = new PermissionLockStore(dataRoot, projectB);
            var boundedHuman = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["enum"] = new[] { "Human" } });
            var lockRes = lockStoreB.SetProject(CapabilityRegistry.SessionApproval,
                new LockSpec(PermissionLockState.Bounded, Bound: boundedHuman, SetBy: "human"));
            Assert(lockRes.Success, "在项目 B 写入 session.approval 仅限 Human 的范围锁成功：" + lockRes.Message);

            await using var host = await HostRuntime.StartAsync(new HostRuntimeOptions(layout)
            {
                Port = 0,
                ExtensionRoots = [],
                SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = false,
            });

            var hub = host.Hub;
            var registry = hub.Participants;

            // 1. 在项目 A 创建根会话与子会话（均为 Full 权限）
            var sessionA = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "room-A", Trust: true), CancellationToken.None, focus: false);
            var childSession = await hub.CreateAsync(new HostCreateArgs(projectA, Name: "child-room", Trust: true), CancellationToken.None, focus: false);

            // 往项目 A 的原生会话写入思维上下文
            using (var acquired = await AcquireAsync(hub, sessionA.Id))
            {
                var nativeA = (NativeCSharpChatSession)acquired.Session.Session.Chat;
                Assert(nativeA.CurrentApprovalLevel == ApprovalLevel.Full, "项目 A 初始审批档位为 Full");
                nativeA.RestoreHistory([
                    new PureAgentMessage(PureAgentRole.User, "请分析 Project A 的核心协议瓶颈"),
                    new PureAgentMessage(PureAgentRole.Assistant, "PROJECT-A-INSIGHT: 瓶颈在序列化热路径，需改零拷贝。")
                ]);
            }

            // 注册父主体与子主体
            var parentPart = registry.Register("p-architect", "architect", new ParticipantResidence(projectA, sessionA.Id), goal: "跨仓零拷贝重构");
            var childPart = registry.Register("p-worker", "worker", new ParticipantResidence(projectA, childSession.Id), parentId: "p-architect");
            Assert(!parentPart.IsParked && !childPart.IsParked, "注册后父子主体均处于驻留活跃态");
            Assert(registry.ResolveMentionTarget("@parent", "p-worker")?.Id == "p-architect", "@parent 指向活跃父主体");

            // 2. 停泊父主体（ParkAsync）
            var parked = await registry.ParkAsync("p-architect", hub);
            Assert(parked.IsParked && parked.Residence is null, "ParkAsync 后主体进入 parked 态且 Residence=null");
            Assert(!string.IsNullOrWhiteSpace(parked.MindSnapshotFile), "思维快照已原子落盘");

            // 验证源房间历史完整保留 + 记录 participant-departed
            using (var acquiredA = await AcquireAsync(hub, sessionA.Id))
            {
                var nativeA = (NativeCSharpChatSession)acquiredA.Session.Session.Chat;
                var eventsA = nativeA.KernelEvents.ReadFull();
                Assert(eventsA.Any(e => e.Message?.Content.Contains("PROJECT-A-INSIGHT", StringComparison.Ordinal) == true),
                    "源会话 A 历史完好留在原地");
                Assert(eventsA.Any(e => e.Kind == "participant-departed" && e.Detail == "p-architect"),
                    "源会话 A 记下 participant-departed");
            }

            // 验证停泊不影响子代，且 @parent 跳过已停泊父级冒泡至人类（null）
            var childAfterPark = registry.Get("p-worker");
            Assert(childAfterPark is not null && !childAfterPark.IsParked, "停泊父主体绝不影响子代驻留状态");
            Assert(registry.ResolveMentionTarget("@parent", "p-worker") is null, "@parent 自动跳过已停泊父级并冒泡至人类收件箱");

            // 3. 模拟重启：用同一 dataRoot 新开 ParticipantRegistry 验证跨重启持久恢复
            var restartedRegistry = new ParticipantRegistry(dataRoot);
            var reloadedParent = restartedRegistry.Get("p-architect");
            Assert(reloadedParent is not null && reloadedParent.IsParked, "重启后 parked 主体状态完整恢复");
            var reloadedMind = restartedRegistry.LoadParkedMind("p-architect");
            Assert(reloadedMind is not null && reloadedMind.ContextView.Any(m => m.Content.Contains("PROJECT-A-INSIGHT", StringComparison.Ordinal)),
                "重启后可无损读回停泊主体的思维快照");

            // 4. 在项目 B 预先创建一个带旧历史的目标会话 B
            var sessionB = await hub.CreateAsync(new HostCreateArgs(projectB, Name: "room-B", Trust: true), CancellationToken.None, focus: false);
            using (var acquiredB = await AcquireAsync(hub, sessionB.Id))
            {
                var nativeB = (NativeCSharpChatSession)acquiredB.Session.Session.Chat;
                Assert(nativeB.CurrentApprovalLevel == ApprovalLevel.Human,
                    $"项目 B 新建会话受 projectB/.fumo/locks.json 约束为 Human（实际={nativeB.CurrentApprovalLevel}）");
                nativeB.RestoreHistory([
                    new PureAgentMessage(PureAgentRole.User, "PROJECT-B-PREEXISTING-SECRET"),
                    new PureAgentMessage(PureAgentRole.Assistant, "existing reply in B")
                ]);
            }

            // 5. 将已停泊主体从项目 A 跨项目迁入项目 B 的已有会话 B！
            var moveResult = await registry.MoveAsync("p-architect", projectB, hub, targetSessionId: sessionB.Id, trustTargetProject: true);
            Assert(moveResult.TargetSessionId == sessionB.Id, "主体成功迁入目标会话 B");
            Assert(moveResult.EffectiveTargetApproval == ApprovalLevel.Human,
                $"迁入项目 B 后生效审批档位强制遵循项目 B 的 Human 锁（实际={moveResult.EffectiveTargetApproval}），项目 A 的 Full 绝不偷渡");
            Assert(registry.Get("p-architect")?.Residence?.SessionId == sessionB.Id, "注册表更新驻留房间为 B");

            // 核对目标会话 B 的活跃上下文：携带 A 的洞察 + 不硬灌 B 的旧历史 + B 的旧历史仍留在房间转录与事件日志供 recall
            using (var acquiredB = await AcquireAsync(hub, sessionB.Id))
            {
                var nativeB = (NativeCSharpChatSession)acquiredB.Session.Session.Chat;
                var liveViewB = nativeB.GetActiveContextView();
                Assert(liveViewB.Any(m => m.Content.Contains("PROJECT-A-INSIGHT", StringComparison.Ordinal)),
                    "迁入主体在项目 B 的活跃上下文中保留项目 A 带来的思考洞察");
                Assert(!liveViewB.Any(m => m.Content.Contains("PROJECT-B-PREEXISTING-SECRET", StringComparison.Ordinal)),
                    "目标房间 B 既有旧历史绝不硬灌进迁入主体上下文窗口");
                Assert(liveViewB[^1].Origin == PureAgentMessage.OriginKernelNote &&
                       liveViewB[^1].Content.Contains("[主体迁入]", StringComparison.Ordinal),
                    "目标房间尾部注入迁入注记");

                // 同时验证基于事件日志重新渲染（模拟重启后恢复）与内存活跃视图一致
                var renderedB = new ContextRenderer().Render(nativeB.KernelEvents.ReadFull());
                Assert(renderedB.Any(m => m.Content.Contains("PROJECT-A-INSIGHT", StringComparison.Ordinal)) &&
                       !renderedB.Any(m => m.Content.Contains("PROJECT-B-PREEXISTING-SECRET", StringComparison.Ordinal)),
                    "从 KernelEventLog.ReadFull() 重新渲染后依然保持 Participant ≠ Channel 语义");

                // 房间 B 的原始转录与全量事件日志依然完整保留既有旧历史供按需 recall
                var roomTranscriptB = nativeB.GetHistoryMessages();
                Assert(roomTranscriptB.Any(m => m.Content == "PROJECT-B-PREEXISTING-SECRET"),
                    "目标房间 B 的原始转录完整保留迁入前的历史");
                var allEventsB = nativeB.KernelEvents.ReadFull();
                Assert(allEventsB.Any(e => e.Message?.Content == "PROJECT-B-PREEXISTING-SECRET"),
                    "目标房间 B 既有旧历史仍完整保留于事件日志供按需 recall");
            }

            // 6. 防御测试：拒绝把第二个主体迁入已被 architect 占用的房间 B
            var occupiedBlocked = false;
            try
            {
                await registry.MoveAsync("p-worker", projectB, hub, targetSessionId: sessionB.Id, trustTargetProject: true);
            }
            catch (InvalidOperationException)
            {
                occupiedBlocked = true;
            }
            Assert(occupiedBlocked, "拒绝向已有驻留主体的房间迁入第二个主体");

            // 7. 防御测试：拒绝把项目 A 的会话 ID 冒充项目 B 路径绕过目标项目校验
            var mismatchBlocked = false;
            try
            {
                await registry.MoveAsync("p-architect", projectB, hub, targetSessionId: sessionA.Id, trustTargetProject: true);
            }
            catch (InvalidOperationException)
            {
                mismatchBlocked = true;
            }
            Assert(mismatchBlocked, "拒绝项目路径与目标会话所属项目不一致的跨项目迁徙");

            // 8. 活体直迁（不先 park，直接从房间 B 迁入项目 B 的新建房间）
            var liveMove = await registry.MoveAsync("p-architect", projectB, hub, targetSessionId: null, trustTargetProject: true);
            Assert(liveMove.PreviousSessionId == sessionB.Id && liveMove.TargetSessionId != sessionB.Id,
                "支持不经 park 直接活体跨房间迁徙并自动创建目标会话");
            Assert(liveMove.EffectiveTargetApproval == ApprovalLevel.Human,
                "自动创建的目标会话同样严格执行项目 B 的 Human 范围锁");
        }
        finally
        {
            HostTestScratch.TryDelete(root);
        }
    }

    private sealed class AcquiredSession(HubSession session, IDisposable pin) : IDisposable
    {
        public HubSession Session { get; } = session;
        public void Dispose() => pin.Dispose();
    }

    private static async Task<AcquiredSession> AcquireAsync(SessionHub hub, string sessionId)
    {
        var (session, pin) = await hub.AcquireAsync(sessionId, CancellationToken.None);
        return new AcquiredSession(session, pin);
    }
}
