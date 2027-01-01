using Fumo.Kernel;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// M3（Track C）游牧主体内核原语回归测试（Participant ≠ Channel）：
/// 1) DetachMind 剥离源房间 [0] System 与 SectionPatches，仅携带完整配对的对话思维，原房间事件日志完整留存并追加 participant-departed；
/// 2) AdoptMind 开启新 "adopt" 代，装配目标房间系统前缀 + 携带思维 + 迁入注记，严禁把目标房间旧历史硬灌进活跃上下文窗口（旧历史仍可通过 Events/recall 按需读回）；
/// 3) 跨房间迁徙绝不携带源房间权限，目标房间权限锁与审批底线纹丝不动；
/// 4) ParticipantMindSnapshot 与 KernelEvent.AdoptedFrom 可无损 JSON 序列化往返。
/// </summary>
internal static class ParticipantMindTests
{
    public static Task RunAsync(Checks checks)
    {
        TestDetachAndAdoptSemantics(checks);
        TestPermissionsNeverLeakAcrossAdoption(checks);
        TestSnapshotAndJsonlRoundTrip(checks);
        return Task.CompletedTask;
    }

    private static void TestDetachAndAdoptSemantics(Checks checks)
    {
        var sourceHost = new KernelHost("chan-A", @"C:\repoA");
        var sourceEngine = new PureCSharpAgentEngine { Host = sourceHost };
        sourceEngine.RestoreHistory([
            new PureAgentMessage(PureAgentRole.System, "PROJECT-A-SYSTEM-PREFIX")
            {
                SectionPatches = [new PromptSectionPatch("project", "h1", PromptTrustRing.Workspace, PromptSectionPhase.Prefix)]
            },
            new PureAgentMessage(PureAgentRole.User, "研究一下缓存淘汰算法")
            {
                SectionPatches = [new PromptSectionPatch("guide:file_read", "h2", PromptTrustRing.Workspace, PromptSectionPhase.OnDemand)]
            },
            new PureAgentMessage(PureAgentRole.Assistant, "已分析完 LRU 边界条件", ToolCalls: [new PureToolCall("tc1", "read_file", "{}")]),
            new PureAgentMessage(PureAgentRole.Tool, "cache.cs content", ToolCallId: "tc1"),
            new PureAgentMessage(PureAgentRole.Assistant, "结论：需要改用双队列分代淘汰。")
        ]);

        var srcEventsBefore = sourceEngine.Events.Count;
        var mind = sourceEngine.DetachMind("part-1", handle: "architect", goal: "完成架构评审", channelId: "chan-A");

        checks.Equal("part-1", mind.ParticipantId, "快照记录正确的主体 ID");
        checks.Equal("architect", mind.Handle, "快照记录正确的 Handle");
        checks.Equal("chan-A", mind.Source?.ChannelId, "快照记录来源房间锚点");
        checks.Equal(4, mind.ContextView.Count, "DetachMind 剥离源房间 [0] System，保留 4 条完整配对消息");
        checks.Check(mind.ContextView.All(m => m.Role != PureAgentRole.System && m.SectionPatches is null),
            "携带视图不含源系统前缀与旧工作区 SectionPatches");
        checks.Check(sourceEngine.Events.Count > srcEventsBefore &&
                     sourceEngine.Events.Read().Last().Kind == "participant-departed",
            "源房间日志完整保留历史并记录 participant-departed");

        // 目标房间 B 已有 2 条旧历史（绝不能硬灌进迁入主体上下文！）
        var destHost = new KernelHost("chan-B", @"C:\repoB");
        var destEngine = new PureCSharpAgentEngine { Host = destHost };
        destEngine.RestoreHistory([
            new PureAgentMessage(PureAgentRole.System, "PROJECT-B-SYSTEM-PREFIX"),
            new PureAgentMessage(PureAgentRole.User, "TARGET-ROOM-OLD-HISTORY-SECRET"),
            new PureAgentMessage(PureAgentRole.Assistant, "old reply in B")
        ]);

        var adoptEvent = destEngine.AdoptMind(mind, new PureAgentMessage(PureAgentRole.System, "PROJECT-B-FRESH-PREFIX"));

        checks.Equal("generation", adoptEvent.Kind, "AdoptMind 开启新代");
        checks.Equal("adopt", adoptEvent.Detail, "新代原因为 adopt");
        checks.Equal("chan-A", adoptEvent.AdoptedFrom?.ChannelId, "新代记录 AdoptedFrom 溯源");

        var adoptedHistory = destEngine.GetState().History ?? [];
        checks.Equal("PROJECT-B-FRESH-PREFIX", adoptedHistory[0].Content, "目标房间使用自己的新鲜系统前缀");
        checks.Check(adoptedHistory.Any(m => m.Content.Contains("双队列分代淘汰", StringComparison.Ordinal)),
            "迁入后完整保留主体携带的思维上下文");
        checks.Check(!adoptedHistory.Any(m => m.Content.Contains("TARGET-ROOM-OLD-HISTORY-SECRET", StringComparison.Ordinal)),
            "目标房间迁入前旧历史严禁硬灌入迁入主体活跃上下文窗口");
        checks.Check(adoptedHistory[^1].Origin == PureAgentMessage.OriginKernelNote &&
                     adoptedHistory[^1].Content.Contains("[主体迁入]", StringComparison.Ordinal),
            "尾部注入单条 [主体迁入] 内核注记提示按需 recall");

        // 目标房间旧历史依然完好躺在 Events 日志里可供 recall！
        var allDestEvents = destEngine.Events.ReadFull();
        checks.Check(allDestEvents.Any(e => e.Message?.Content == "TARGET-ROOM-OLD-HISTORY-SECRET"),
            "目标房间旧历史完整留存在 KernelEventLog 中供按需 recall");
        checks.Check(allDestEvents.Any(e => e.Kind == "participant-arrived" && e.Detail == "part-1"),
            "目标房间日志记录 participant-arrived");
    }

    private static void TestPermissionsNeverLeakAcrossAdoption(Checks checks)
    {
        var sourceHost = new KernelHost("chan-A", @"C:\repoA", ToolEffect.All)
        {
            Permissions = new KernelPermissions(ApprovalLevel.Full, locked: false),
            GrantCeiling = ModelGrant.All,
        };
        var sourceEngine = new PureCSharpAgentEngine { Host = sourceHost, Mode = PermissionMode.BypassPermissions };
        sourceEngine.RestoreHistory([new PureAgentMessage(PureAgentRole.User, "full-access work in A")]);
        var mind = sourceEngine.DetachMind("part-sec", "sec", channelId: "chan-A");

        var destHost = new KernelHost("chan-B", @"C:\repoB", ToolEffect.Read)
        {
            Permissions = new KernelPermissions(ApprovalLevel.Human, locked: true),
            GrantCeiling = ModelGrant.None,
        };
        var destEngine = new PureCSharpAgentEngine { Host = destHost, Mode = PermissionMode.Plan };
        destEngine.AdoptMind(mind);

        checks.Equal(ApprovalLevel.Human, destEngine.Host!.Permissions.Level, "迁入不放宽目标房间审批级别");
        checks.Check(destEngine.Host.Permissions.Locked, "目标房间锁定状态不被迁入改写");
        checks.Equal(ToolEffect.Read, destEngine.Host.Allowed, "目标房间效应上限不被源房间穿透");
        checks.Equal(PermissionMode.Plan, destEngine.Mode, "目标房间 Plan 模式不被源房间覆写");
    }

    private static void TestSnapshotAndJsonlRoundTrip(Checks checks)
    {
        var tempDir = TestTemp.Create("participant-mind-rt");
        try
        {
            var logPath = Path.Combine(tempDir, "dest.jsonl");
            var log = new KernelEventLog();
            log.Bind(logPath);
            var engine = new PureCSharpAgentEngine { Events = log, Host = new KernelHost("dest", tempDir) };
            var snapshot = new ParticipantMindSnapshot(
                "p-rt", "nomad",
                [new PureAgentMessage(PureAgentRole.User, "carry me"), new PureAgentMessage(PureAgentRole.Assistant, "carried")],
                Goal: "finish migration",
                Source: new ParticipantMindSource("src-1", 7, @"C:\origin"),
                CapturedAtUtc: DateTimeOffset.UtcNow);

            var serialized = JsonSerializer.Serialize(snapshot);
            var roundTripped = JsonSerializer.Deserialize<ParticipantMindSnapshot>(serialized)!;
            checks.Equal("p-rt", roundTripped.ParticipantId, "ParticipantMindSnapshot JSON 往返一致");
            checks.Equal(2, roundTripped.ContextView.Count, "携带视图 JSON 往返一致");

            engine.AdoptMind(roundTripped);

            var reloaded = new KernelEventLog();
            reloaded.Bind(logPath);
            var adoptRow = reloaded.ReadFull().Last(e => e.Kind == "generation" && e.Detail == "adopt");
            checks.Equal("src-1", adoptRow.AdoptedFrom?.ChannelId, "KernelEvent.AdoptedFrom 经 JSONL 持久化重放不丢失");
            checks.Equal(7L, adoptRow.AdoptedFrom?.Sequence, "AdoptedFrom.Sequence 持久化一致");
        }
        finally
        {
            TestTemp.Delete(tempDir);
        }
    }
}
