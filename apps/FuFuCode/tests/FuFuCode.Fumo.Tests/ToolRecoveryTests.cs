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
}
