using Fumo.Kernel;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// M2（Track B）代数效应式「不停栈原地求生」（Continuation-Preserving Tool Recovery）回归测试：
/// 1) 工具内 await ToolRecovery.YieldAsync 冻结 C# async 堆状态机，同回合允许只读探查不死锁，resume_recovery 原地唤醒保留全部局部变量；
/// 2) resume_recovery 参数未通过 RecoveryOption Schema 校验时绝不销毁挂起现场，修正参数后可继续唤醒；
/// 3) 挂起期间拦截对同一资源的并发写操作，放行只读探查；
/// 4) 单次工具调用连续触发多段协程恢复（chained yield）及超出 MaxRecoveryYields 自动中止；
/// 5) 挂起诊断期间自动暂停 InvocationDeadline 超时倒计时；
/// 6) 回合结束未恢复时 AbortAllAsync 自动清算挂起协程并 100% 释放 ProcessCapacity 租约；
/// 7) KernelCapability.Definition（含 resume_recovery）通过 ToolContractValidator 零违规校验。
/// </summary>
internal static class ToolRecoveryTests
{
    private sealed class ScriptedModel(params Func<PureModelRequest, PureModelResponse>[] turns) : IPureModelClient
    {
        private int _index;
        public List<PureModelRequest> Requests { get; } = [];

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            var i = Interlocked.Increment(ref _index) - 1;
            if (i >= turns.Length)
                return Task.FromResult(PureModelResponse.FromText("done"));
            return Task.FromResult(turns[i](request));
        }
    }

    public static async Task RunAsync(Checks checks)
    {
        TestKernelSchemaLint(checks);
        await TestLiveHeapContinuationReadProbeAndWriteConflictAsync(checks);
        await TestSchemaValidationKeepsFrozenContinuationAliveAsync(checks);
        await TestChainedYieldAndMaxYieldLimitAsync(checks);
        await TestDeadlinePausedDuringRecoveryAsync(checks);
        await TestTurnEndAbortsAndReleasesCapacityPoolAsync(checks);
        await TestParkedReadBlocksWriteAndDuplicateIdDisambiguatesAsync(checks);
        await TestPlanModeAndApprovalPolicyForResumeRecoveryAsync(checks);
        await TestUncooperativeAbortAndCancelMidResumeReleaseCapacityAsync(checks);
        TestTerminalFactsRecoveryEvents(checks);
    }

    private static void TestKernelSchemaLint(Checks checks)
    {
        var desc = KernelCapability.For(new KernelEventLog()).Descriptor;
        var issues = ToolContractValidator.Validate(desc);
        checks.Equal(0, issues.Count,
            "更新后的 KernelCapability（含 resume_recovery）通过 ToolContractValidator 零违规：" +
            string.Join(" | ", issues.Select(i => $"{i.RuleId}:{i.Message}")));
    }

    private static async Task TestLiveHeapContinuationReadProbeAndWriteConflictAsync(Checks checks)
    {
        var log = new KernelEventLog();
        var workspace = Path.GetFullPath(Path.GetTempPath());
        var targetFile = Path.Combine(workspace, "m2-target.txt");
        PureCSharpAgentEngine? engineRef = null;
        var invocationCount = 0;

        var recoverableDef = new PureToolDefinition(
            "apply_patch",
            "可恢复多步写入工具",
            """{"type":"object","properties":{"path":{"type":"string","description":"目标文件路径"}},"required":["path"]}""");
        var readDef = new PureToolDefinition(
            "probe_read",
            "只读探查工具",
            """{"type":"object","properties":{"path":{"type":"string","description":"目标文件路径"}},"required":["path"]}""");
        var writeDef = new PureToolDefinition(
            "other_write",
            "冲突写入工具",
            """{"type":"object","properties":{"path":{"type":"string","description":"目标文件路径"}},"required":["path"]}""");

        var applyPatchCap = new Capability(
            new CapabilityDescriptor(recoverableDef, ToolEffect.Write, TrustTier.Kernel, PathArgument: "path")
            {
                Recoverable = true,
                MaxRecoveryYields = 3,
            },
            async (call, ct) =>
            {
                // 局部变量留在 C# async 堆状态机中，用来证明原地续跑绝未重新进入函数！
                var runNo = Interlocked.Increment(ref invocationCount);
                var accumulator = 42;
                var trace = new List<string> { $"entered#{runNo}", "phase1-done" };

                var point = new ToolRecoveryPoint(
                    RecoveryId: "rec-patch-1",
                    FaultSummary: "第 2 段补丁上下文行漂移",
                    Options:
                    [
                        new RecoveryOption(
                            "use_delta",
                            "传入修正偏移量后继续应用剩余补丁",
                            """{"type":"object","properties":{"delta":{"type":"integer"}},"required":["delta"]}"""),
                        new RecoveryOption("skip_hunk", "跳过该片段继续")
                    ],
                    Snapshot: JsonSerializer.SerializeToElement(new { hunk = 2, accumulator }));

                var decision = await ToolRecovery.YieldAsync(point, ct);
                if (decision.Abort)
                    return new PureToolResult(call.Id, false, "aborted");

                trace.Add($"resumed:{decision.OptionName}");
                using var argDoc = JsonDocument.Parse(decision.ArgumentsJson ?? "{}");
                var delta = argDoc.RootElement.GetProperty("delta").GetInt32();
                accumulator += delta;
                return new PureToolResult(call.Id, true, $"sum={accumulator};trace={string.Join(",", trace)}");
            });

        var readCap = new Capability(
            new CapabilityDescriptor(readDef, ToolEffect.Read, TrustTier.Kernel, PathArgument: "path"),
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "file-preview-ok")));

        var writeCap = new Capability(
            new CapabilityDescriptor(writeDef, ToolEffect.Write, TrustTier.Kernel, PathArgument: "path"),
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "unexpected-write")));

        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-test", workspace);
        var bus = new CapabilityBus(() => [applyPatchCap, readCap, writeCap, kernelCap], host) { Observe = e => log.Append(e) };

        var model = new ScriptedModel(
            // Turn 1: 调用可恢复工具 -> 原地挂起 rec-patch-1
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "apply_patch", JsonSerializer.Serialize(new { path = targetFile }))]),
            // Turn 2: 同回合内先用只读探查 + 故意尝试冲突写入同一路径
            req =>
            {
                var toolMsg = req.Messages.Last(m => m.Role == PureAgentRole.Tool).Content;
                checks.Check(toolMsg.Contains("rec-patch-1", StringComparison.Ordinal) && toolMsg.Contains("use_delta", StringComparison.Ordinal),
                    "挂起回执包含结构化 recovery_id 与可选重启路径");
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("c2", "probe_read", JsonSerializer.Serialize(new { path = targetFile })),
                    new PureToolCall("c3", "other_write", JsonSerializer.Serialize(new { path = targetFile }))
                ]);
            },
            // Turn 3: 核实只读成功且冲突写入被拒，随后调用 kernel(resume_recovery) 原地唤醒续跑
            req =>
            {
                var recentTools = req.Messages.Where(m => m.Role == PureAgentRole.Tool).TakeLast(2).ToArray();
                checks.Equal("file-preview-ok", recentTools[0].Content, "挂起期间放行同路径只读探查，零死锁");
                checks.Check(recentTools[1].Content.Contains("rec-patch-1", StringComparison.Ordinal) && recentTools[1].ToolIsError == true,
                    "挂起期间拦截对挂起资源的并发写冲突");
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("c4", "kernel", """{"action":"resume_recovery","id":"rec-patch-1","option":"use_delta","value":{"delta":8}}""")
                ]);
            },
            // Turn 4: 校验原地续跑返回值
            req =>
            {
                var resumedMsg = req.Messages.Last(m => m.Role == PureAgentRole.Tool).Content;
                checks.Equal("sum=50;trace=entered#1,phase1-done,resumed:use_delta", resumedMsg,
                    "C# async 状态机原地续跑：未重入函数、保留局部变量 accumulator=42 并累加 delta=8 得 50");
                return PureModelResponse.FromText("all-recovered");
            });

        var engine = engineRef = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var result = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "patch it")],
            ["apply_patch", "probe_read", "other_write", "kernel"],
            "m-test",
            [recoverableDef, readDef, writeDef, KernelCapability.Definition]));

        checks.Equal(PureAgentTurnStatus.Completed, result.Status, "单回合内完成挂起→探查→恢复→终态，不退回合");
        checks.Equal(1, invocationCount, "工具函数仅进入一次，彻底实现不停栈原地续跑");
        checks.Equal(0, engine.Recovery.ActiveCount, "恢复完成后活跃挂起表归零");
        var kinds = log.Read().Select(e => e.Kind).ToArray();
        checks.Check(kinds.Contains("recovery-yielded") && kinds.Contains("recovery-resumed"),
            "事件日志完整记录 recovery-yielded 与 recovery-resumed");
    }

    private static async Task TestSchemaValidationKeepsFrozenContinuationAliveAsync(Checks checks)
    {
        var log = new KernelEventLog();
        PureCSharpAgentEngine? engineRef = null;
        var def = new PureToolDefinition("step_tool", "校验恢复参数", """{"type":"object","properties":{}}""");
        var cap = new Capability(
            new CapabilityDescriptor(def, ToolEffect.Read) { Recoverable = true },
            async (call, ct) =>
            {
                var dec = await ToolRecovery.YieldAsync(new ToolRecoveryPoint(
                    "rec-schema",
                    "需要合法整数端口",
                    [new RecoveryOption("set_port", "指定端口", """{"type":"object","properties":{"port":{"type":"integer"}},"required":["port"]}""")]), ct);
                if (dec.Abort) return new PureToolResult(call.Id, false, "aborted");
                return new PureToolResult(call.Id, true, "port=" + dec.ArgumentsJson);
            });
        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-schema", Path.GetTempPath());
        var bus = new CapabilityBus(() => [cap, kernelCap], host);

        var model = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "step_tool", "{}")]),
            // 第一次传非法类型（字符串代替整数）-> 必须报错且不能销毁现场
            _ => PureModelResponse.FromToolCalls([
                new PureToolCall("c2", "kernel", """{"action":"resume_recovery","id":"rec-schema","option":"set_port","value":{"port":"not-int"}}""")
            ]),
            // 第二次传合法整数 -> 依然命中同一个冻结状态机
            req =>
            {
                var errMsg = req.Messages.Last(m => m.Role == PureAgentRole.Tool);
                checks.Check(errMsg.ToolIsError == true && errMsg.Content.Contains("现场仍保持冻结", StringComparison.Ordinal),
                    "非法恢复参数返回 Schema 校验错误并保持现场冻结");
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("c3", "kernel", """{"action":"resume_recovery","id":"rec-schema","option":"set_port","value":{"port":8080}}""")
                ]);
            },
            req =>
            {
                var okMsg = req.Messages.Last(m => m.Role == PureAgentRole.Tool);
                checks.Check(okMsg.ToolIsError != true && okMsg.Content.Contains("8080", StringComparison.Ordinal),
                    "修正参数后成功唤醒同一冻结协程");
                return PureModelResponse.FromText("ok");
            });

        var engine = engineRef = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "go")],
            ["step_tool", "kernel"], "m-test", [def, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn.Status, "Schema 纠偏重试后正常完结");
    }

    private static async Task TestChainedYieldAndMaxYieldLimitAsync(Checks checks)
    {
        var log = new KernelEventLog();
        PureCSharpAgentEngine? engineRef = null;
        var def = new PureToolDefinition("chain_tool", "连续两段恢复工具", """{"type":"object","properties":{}}""");
        var cap = new Capability(
            new CapabilityDescriptor(def, ToolEffect.Read) { Recoverable = true, MaxRecoveryYields = 2 },
            async (call, ct) =>
            {
                var state = "S0";
                var d1 = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-1", "阶段 1 暂停", [new RecoveryOption("go1", "继续阶段 1")]), ct);
                state += "->" + d1.OptionName;
                var d2 = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-2", "阶段 2 暂停", [new RecoveryOption("go2", "继续阶段 2")]), ct);
                state += "->" + d2.OptionName;
                // 第 3 次超出 MaxRecoveryYields=2，应直接收到 Abort=true 而不再挂起
                var d3 = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-3", "超限", [new RecoveryOption("go3", "不会到达")]), ct);
                state += d3.Abort ? "->capped" : "->unexpected";
                return new PureToolResult(call.Id, true, state);
            });
        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-chain", Path.GetTempPath());
        var bus = new CapabilityBus(() => [cap, kernelCap], host);

        var model = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "chain_tool", "{}")]),
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c2", "kernel", """{"action":"resume_recovery","id":"rec-1","option":"go1"}""")]),
            req =>
            {
                checks.Check(req.Messages.Last(m => m.Role == PureAgentRole.Tool).Content.Contains("rec-2", StringComparison.Ordinal),
                    "唤醒 rec-1 后工具继续执行并命中第二个挂起点 rec-2");
                return PureModelResponse.FromToolCalls([new PureToolCall("c3", "kernel", """{"action":"resume_recovery","id":"rec-2","option":"go2"}""")]);
            },
            req =>
            {
                checks.Equal("S0->go1->go2->capped", req.Messages.Last(m => m.Role == PureAgentRole.Tool).Content,
                    "连续两段原地恢复保持完整状态，且第 3 次超限自动返回 Abort=true 防死循环");
                return PureModelResponse.FromText("chained-ok");
            });

        var engine = engineRef = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "chain")],
            ["chain_tool", "kernel"], "m-test", [def, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn.Status, "连续恢复回合正常结束");
    }

    private static async Task TestDeadlinePausedDuringRecoveryAsync(Checks checks)
    {
        var log = new KernelEventLog();
        PureCSharpAgentEngine? engineRef = null;
        var def = new PureToolDefinition("timed_tool", "短超时可恢复工具", """{"type":"object","properties":{}}""");
        var cap = new Capability(
            new CapabilityDescriptor(def, ToolEffect.Read)
            {
                Recoverable = true,
                DefaultTimeout = _ => TimeSpan.FromMilliseconds(220),
            },
            async (call, ct) =>
            {
                var dec = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-time", "等待模型慢思考", [new RecoveryOption("ok", "继续")]), ct);
                ct.ThrowIfCancellationRequested();
                return new PureToolResult(call.Id, !dec.Abort, "survived-pause");
            });
        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-timer", Path.GetTempPath());
        var bus = new CapabilityBus(() => [cap, kernelCap], host);

        var model = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "timed_tool", "{}")]),
            _ =>
            {
                // 模型慢思考 350ms（已远超工具 220ms 超时），但因为挂起暂停了倒计时，工具不得超时！
                Thread.Sleep(350);
                return PureModelResponse.FromToolCalls([new PureToolCall("c2", "kernel", """{"action":"resume_recovery","id":"rec-time","option":"ok"}""")]);
            },
            req =>
            {
                checks.Equal("survived-pause", req.Messages.Last(m => m.Role == PureAgentRole.Tool).Content,
                    "挂起等待恢复期间 InvocationDeadline 倒计时暂停，超长思考后原地续跑不超时");
                return PureModelResponse.FromText("timer-ok");
            });

        var engine = engineRef = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "timer")],
            ["timed_tool", "kernel"], "m-test", [def, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn.Status, "暂停超时场景正常完成");
    }

    private static async Task TestTurnEndAbortsAndReleasesCapacityPoolAsync(Checks checks)
    {
        var poolName = "m2-pool-" + Guid.NewGuid().ToString("N")[..8];
        var log = new KernelEventLog();
        var abortedObserved = false;
        var def = new PureToolDefinition("pooled_tool", "带容量池的可恢复工具", """{"type":"object","properties":{}}""");
        var cap = new Capability(
            new CapabilityDescriptor(def, ToolEffect.Read)
            {
                Recoverable = true,
                Pools = [new CapacityClaim(poolName, 1)],
            },
            async (call, ct) =>
            {
                var dec = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-leak", "挂起后被模型放弃", [new RecoveryOption("ok", "继续")]), ct);
                if (dec.Abort) abortedObserved = true;
                return new PureToolResult(call.Id, false, "cleaned");
            });
        var host = new KernelHost("m2-cleanup", Path.GetTempPath());
        var bus = new CapabilityBus(() => [cap], host);

        var model = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "pooled_tool", "{}")]),
            // 模型直接给出终态回复，放弃恢复
            _ => PureModelResponse.FromText("giving up"));

        var engine = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "abandon")],
            ["pooled_tool"], "m-test", [def]));

        checks.Equal(PureAgentTurnStatus.Completed, turn.Status, "模型放弃恢复直接结束回合");
        checks.Check(abortedObserved, "回合 finally 自动向残留挂起协程发送 Abort=true 唤醒清算");
        checks.Equal(0, engine.Recovery.ActiveCount, "回合结束后挂起表已清空");

        var snap = ProcessCapacity.Snapshot().FirstOrDefault(p => p.Name == poolName);
        checks.Check(snap is not null && snap.InUse == 0 && snap.Available == 1,
            "残留挂起协程清算后 ProcessCapacity 租约 100% 释放无泄漏");
    }

    private static async Task TestParkedReadBlocksWriteAndDuplicateIdDisambiguatesAsync(Checks checks)
    {
        var log = new KernelEventLog();
        var workspace = Path.GetFullPath(Path.GetTempPath());
        var targetFile = Path.Combine(workspace, "m2-read-guard.txt");
        PureCSharpAgentEngine? engineRef = null;
        string? secondRecoveryId = null;

        var readRecoverableDef = new PureToolDefinition(
            "read_stream", "可恢复只读工具",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
        var writeDef = new PureToolDefinition(
            "mutate_file", "写入工具",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");

        var readCap = new Capability(
            new CapabilityDescriptor(readRecoverableDef, ToolEffect.Read, TrustTier.Kernel, PathArgument: "path")
            {
                Recoverable = true,
            },
            async (call, ct) =>
            {
                // 故意使用固定 RecoveryId 测试并发重复 ID 自动消歧
                var dec = await ToolRecovery.YieldAsync(
                    new ToolRecoveryPoint("dup-rec", "等待选择读取片段", [new RecoveryOption("ok", "继续")]), ct);
                return new PureToolResult(call.Id, !dec.Abort, $"read-done:{call.Id}");
            });

        var writeCap = new Capability(
            new CapabilityDescriptor(writeDef, ToolEffect.Write, TrustTier.Kernel, PathArgument: "path"),
            (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "mutated")));

        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-read-conflict", workspace);
        var bus = new CapabilityBus(() => [readCap, writeCap, kernelCap], host);

        var model = new ScriptedModel(
            // 同批发起两个并发只读恢复调用，均报相同硬编码 recovery_id="dup-rec"
            _ => PureModelResponse.FromToolCalls([
                new PureToolCall("r1", "read_stream", JsonSerializer.Serialize(new { path = targetFile })),
                new PureToolCall("r2", "read_stream", JsonSerializer.Serialize(new { path = targetFile })),
            ]),
            req =>
            {
                var activeIds = engineRef!.Recovery.ActivePoints().Select(p => p.RecoveryId).ToArray();
                checks.Equal(2, activeIds.Length, "同批重复 RecoveryId 自动消歧后均成功挂起不崩批");
                secondRecoveryId = activeIds.First(id => id != "dup-rec");
                // 尝试写入被挂起只读工具持有的文件：必须被双向拦截！
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("w1", "mutate_file", JsonSerializer.Serialize(new { path = targetFile })),
                    new PureToolCall("k1", "kernel", """{"action":"resume_recovery","id":"dup-rec","option":"ok"}"""),
                ]);
            },
            req =>
            {
                var w1Msg = req.Messages.Last(m => m.Role == PureAgentRole.Tool && m.ToolCallId == "w1");
                checks.Check(w1Msg.ToolIsError == true && w1Msg.Content.Contains("挂起恢复中的工具现场持有", StringComparison.Ordinal),
                    "挂起只读工具持有文件期间，调度器拦截对该文件的并发写操作");
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("k2", "kernel", JsonSerializer.Serialize(new { action = "resume_recovery", id = secondRecoveryId, option = "ok" })),
                ]);
            },
            req =>
            {
                var k2Msg = req.Messages.Last(m => m.Role == PureAgentRole.Tool && m.ToolCallId == "k2");
                checks.Check(k2Msg.Content.Contains("read-done:r2", StringComparison.Ordinal),
                    "自动消歧后的第二个挂起现场也正常原地恢复完成");
                return PureModelResponse.FromText("ok");
            });

        var engine = engineRef = new PureCSharpAgentEngine(bus, model) { Host = host, Bus = bus, Events = log };
        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "test read conflict & dup id")],
            ["read_stream", "mutate_file", "kernel"], "m-test",
            [readRecoverableDef, writeDef, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn.Status, "双向只读冲突保护与重复 ID 消歧回合正常结束");
    }

    private static async Task TestPlanModeAndApprovalPolicyForResumeRecoveryAsync(Checks checks)
    {
        var log = new KernelEventLog();
        var workspace = Path.GetFullPath(Path.GetTempPath());
        PureCSharpAgentEngine? engineRef = null;
        var approvalCalls = new List<string>();

        var writeDef = new PureToolDefinition("rec_write", "可恢复写入工具", """{"type":"object","properties":{}}""");
        var readDef = new PureToolDefinition("rec_read", "可恢复只读工具", """{"type":"object","properties":{}}""");

        var writeCap = new Capability(
            new CapabilityDescriptor(writeDef, ToolEffect.Write) { Recoverable = true },
            async (call, ct) =>
            {
                var dec = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-w", "写中途挂起", [new RecoveryOption("go", "继续")]), ct);
                return new PureToolResult(call.Id, !dec.Abort, dec.Abort ? "aborted-w" : "resumed-w");
            });
        var readCap = new Capability(
            new CapabilityDescriptor(readDef, ToolEffect.Read) { Recoverable = true },
            async (call, ct) =>
            {
                var dec = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-r", "读中途挂起", [new RecoveryOption("go", "继续")]), ct);
                return new PureToolResult(call.Id, !dec.Abort, dec.Abort ? "aborted-r" : "resumed-r");
            });

        var kernelCap = KernelCapability.For(log, engine: () => engineRef!);
        var host = new KernelHost("m2-policy", workspace);
        var bus = new CapabilityBus(() => [writeCap, readCap, kernelCap], host);

        // 1) 非 Plan 模式下：原写工具触发审批 1 次，resume_recovery 唤醒已审批现场免二次弹窗
        var model1 = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c1", "rec_write", "{}")]),
            _ => PureModelResponse.FromToolCalls([new PureToolCall("c2", "kernel", """{"action":"resume_recovery","id":"rec-w","option":"go"}""")]),
            _ => PureModelResponse.FromText("approved-once-ok"));

        var engine1 = engineRef = new PureCSharpAgentEngine(bus, model1)
        {
            Host = host,
            Bus = bus,
            Events = log,
            ApprovalGate = (call, _) =>
            {
                approvalCalls.Add(call.Name);
                return Task.FromResult(true);
            },
        };
        var turn1 = await engine1.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "approval check")],
            ["rec_write", "kernel"], "m-test", [writeDef, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn1.Status, "非 Plan 模式审批测试正常完成");
        checks.Equal(1, approvalCalls.Count, "原写工具触发审批 1 次，resume_recovery 唤醒原现场绝不重复弹窗：" + string.Join(",", approvalCalls));
        checks.Equal("rec_write", approvalCalls[0], "唯一触发审批的是原写工具");

        // 2) Plan 模式下：允许恢复只读挂起现场；禁止 option 唤醒写现场但放行 abort=true 释放写现场
        var log2 = new KernelEventLog();
        var kernelCap2 = KernelCapability.For(log2, engine: () => engineRef!);
        var bus2 = new CapabilityBus(() => [writeCap, readCap, kernelCap2], host);
        var model2 = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([
                new PureToolCall("p1", "rec_write", "{}"),
                new PureToolCall("p2", "rec_read", "{}"),
            ]),
            _ =>
            {
                // 中途切入 Plan 模式
                engineRef!.Mode = PermissionMode.Plan;
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("p3", "kernel", """{"action":"resume_recovery","id":"rec-r","option":"go"}"""),
                    new PureToolCall("p4", "kernel", """{"action":"resume_recovery","id":"rec-w","option":"go"}"""),
                ]);
            },
            req =>
            {
                var p3Msg = req.Messages.Last(m => m.Role == PureAgentRole.Tool && m.ToolCallId == "p3");
                var p4Msg = req.Messages.Last(m => m.Role == PureAgentRole.Tool && m.ToolCallId == "p4");
                checks.Equal("resumed-r", p3Msg.Content, "Plan 模式允许 resume_recovery 唤醒只读挂起现场");
                checks.Check(p4Msg.ToolIsError == true && p4Msg.Content.Contains("Plan 模式禁止", StringComparison.Ordinal),
                    "Plan 模式拦截对写挂起现场的恢复唤醒");
                // Plan 模式下传 abort=true 必须放行释放写现场
                return PureModelResponse.FromToolCalls([
                    new PureToolCall("p5", "kernel", """{"action":"resume_recovery","id":"rec-w","abort":true}"""),
                ]);
            },
            req =>
            {
                var p5Msg = req.Messages.Last(m => m.Role == PureAgentRole.Tool && m.ToolCallId == "p5");
                checks.Equal("aborted-w", p5Msg.Content, "Plan 模式放行 abort=true 中止并释放挂起写现场");
                return PureModelResponse.FromText("plan-policy-ok");
            });

        var engine2 = engineRef = new PureCSharpAgentEngine(bus2, model2) { Host = host, Bus = bus2, Events = log2 };
        var turn2 = await engine2.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "plan check")],
            ["rec_write", "rec_read", "kernel"], "m-test", [writeDef, readDef, KernelCapability.Definition]));
        checks.Equal(PureAgentTurnStatus.Completed, turn2.Status, "Plan 模式恢复策略测试正常完成");
    }

    private static async Task TestUncooperativeAbortAndCancelMidResumeReleaseCapacityAsync(Checks checks)
    {
        // A) 工具无视 Abort=true 死等：AbortAllAsync 宽限后触发 CTS 强制取消并释放 ProcessCapacity
        var poolA = "m2-force-" + Guid.NewGuid().ToString("N")[..8];
        var ctsObservedA = false;
        var stubbornDef = new PureToolDefinition("stubborn_tool", "忽略 Abort 的工具", """{"type":"object","properties":{}}""");
        var stubbornCap = new Capability(
            new CapabilityDescriptor(stubbornDef, ToolEffect.Read)
            {
                Recoverable = true,
                Pools = [new CapacityClaim(poolA, 1)],
            },
            async (call, ct) =>
            {
                _ = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-stubborn", "挂起", [new RecoveryOption("ok", "继续")]), ct);
                try
                {
                    // 故意忽略 decision.Abort，直到被 CTS 强杀
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    ctsObservedA = true;
                    throw;
                }
                return new PureToolResult(call.Id, true, "never");
            });
        var hostA = new KernelHost("m2-force-host", Path.GetTempPath());
        var busA = new CapabilityBus(() => [stubbornCap], hostA);
        var modelA = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("s1", "stubborn_tool", "{}")]),
            _ => PureModelResponse.FromText("abandon"));
        var engineA = new PureCSharpAgentEngine(busA, modelA) { Host = hostA, Bus = busA };
        var turnA = await engineA.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "force abort")],
            ["stubborn_tool"], "m-test", [stubbornDef]));
        checks.Equal(PureAgentTurnStatus.Completed, turnA.Status, "忽略 Abort 的工具回合正常退出");
        checks.Check(ctsObservedA, "AbortAllAsync 宽限超时后升级触发 CTS 强杀不配合协程");
        var snapA = ProcessCapacity.Snapshot().FirstOrDefault(p => p.Name == poolA);
        checks.Check(snapA is not null && snapA.InUse == 0 && snapA.Available == 1,
            "强制取消后 ProcessCapacity 租约 100% 释放无泄漏");

        // B) 恢复执行中途回合被取消：_resuming 跟踪确保 CTS 触发并排空释放 ProcessCapacity
        var poolB = "m2-cancel-" + Guid.NewGuid().ToString("N")[..8];
        var ctsObservedB = false;
        var resumedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PureCSharpAgentEngine? engineBRef = null;
        var logB = new KernelEventLog();
        var slowResumeDef = new PureToolDefinition("slow_resume", "恢复后慢执行工具", """{"type":"object","properties":{}}""");
        var slowResumeCap = new Capability(
            new CapabilityDescriptor(slowResumeDef, ToolEffect.Read)
            {
                Recoverable = true,
                Pools = [new CapacityClaim(poolB, 1)],
            },
            async (call, ct) =>
            {
                _ = await ToolRecovery.YieldAsync(new ToolRecoveryPoint("rec-slow", "挂起", [new RecoveryOption("ok", "继续")]), ct);
                resumedEntered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException)
                {
                    ctsObservedB = true;
                    throw;
                }
                return new PureToolResult(call.Id, true, "never");
            });
        var kernelCapB = KernelCapability.For(logB, engine: () => engineBRef!);
        var hostB = new KernelHost("m2-cancel-host", Path.GetTempPath());
        var busB = new CapabilityBus(() => [slowResumeCap, kernelCapB], hostB);
        var modelB = new ScriptedModel(
            _ => PureModelResponse.FromToolCalls([new PureToolCall("b1", "slow_resume", "{}")]),
            _ => PureModelResponse.FromToolCalls([new PureToolCall("b2", "kernel", """{"action":"resume_recovery","id":"rec-slow","option":"ok"}""")]));
        var engineB = engineBRef = new PureCSharpAgentEngine(busB, modelB) { Host = hostB, Bus = busB, Events = logB };
        using var turnCts = new CancellationTokenSource();
        var runTask = engineB.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "cancel mid resume")],
            ["slow_resume", "kernel"], "m-test", [slowResumeDef, KernelCapability.Definition]),
            cancellationToken: turnCts.Token);
        await resumedEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await turnCts.CancelAsync();
        var canceledOk = false;
        try
        {
            var r = await runTask;
            canceledOk = r.Status == PureAgentTurnStatus.Failed || r.ToolResults.Any(x => x.Cancelled);
        }
        catch (OperationCanceledException)
        {
            canceledOk = true;
        }
        checks.Check(canceledOk, "恢复执行中途取消回合正常终止");
        checks.Check(ctsObservedB, "取消中恢复立即联动原工具 CTS 终止挂起任务，绝不遗漏孤儿");
        var snapB = ProcessCapacity.Snapshot().FirstOrDefault(p => p.Name == poolB);
        checks.Check(snapB is not null && snapB.InUse == 0 && snapB.Available == 1,
            "恢复中途取消后 ProcessCapacity 租约 100% 释放无泄漏");
    }

    private static void TestTerminalFactsRecoveryEvents(Checks checks)
    {
        var call = new PureToolCall("ext-1", "deploy_step", "{}");
        var unresumed = TerminalFacts.From([
            new KernelEvent("turn-started"),
            new KernelEvent("dispatched", Call: call, ExternalEffects: true),
            new KernelEvent("recovery-yielded", Call: call, Detail: "rec-ext", ExternalEffects: true),
        ]);
        checks.Check(unresumed.UnownedUnknown.Contains("ext-1"),
            "TerminalFacts 将未恢复的外部副作用 recovery-yielded 识别为未决未知效应");

        var resumedOk = TerminalFacts.From([
            new KernelEvent("turn-started"),
            new KernelEvent("dispatched", Call: call, ExternalEffects: true),
            new KernelEvent("recovery-yielded", Call: call, Detail: "rec-ext", ExternalEffects: true),
            new KernelEvent("recovery-resumed", Call: call, Result: new PureToolResult("ext-1", true, "ok"), Detail: "go:rec-ext", ExternalEffects: true),
        ]);
        checks.Check(resumedOk.Completed.Contains("ext-1") && resumedOk.UnownedUnknown.Count == 0,
            "TerminalFacts 在 recovery-resumed 成功后清除未知效应并记为完成");
    }
}
