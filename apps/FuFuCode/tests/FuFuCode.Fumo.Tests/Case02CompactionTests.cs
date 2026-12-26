using global::Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 压缩覆盖边界回归（任务 02，B 语义）：
/// - 摘要输入逐条截断 content 6000 / arguments 800，并显式标记 “truncated N chars”；
/// - 截断后能计入预算的完整工具组视为已摘要并允许删除；
/// - 累计预算不足时，其后未渲染组原样保留；尾组始终逐字保留；
/// - 空摘要/摘要异常不删除；无任何组可覆盖时返回 false，overflow 不循环；
/// - tool_call/tool_result 配对不被破坏。
/// 集成锚点：在 Program.cs 的 LongHorizonTests 调用后加入
///   await CompactionCoverageTests.RunAsync(checks);
/// </summary>
internal static class Case02CompactionTests
{
    private static readonly MethodInfo CompactMethod = typeof(PureCSharpAgentEngine)
        .GetMethod("CompactIfNeededAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("CompactIfNeededAsync 缺失，压缩实现已改名");
    private static readonly FieldInfo HistoryField = typeof(PureCSharpAgentEngine)
        .GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_history 字段缺失");
    private static readonly FieldInfo ResolvedField = typeof(PureCSharpAgentEngine)
        .GetField("_contextResolved", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_contextResolved 字段缺失");
    private static readonly FieldInfo ContextTokensField = typeof(PureCSharpAgentEngine)
        .GetField("_resolvedContextTokens", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_resolvedContextTokens 字段缺失");
    private static readonly FieldInfo DeferredField = typeof(PureCSharpAgentEngine)
        .GetField("_compactionDeferred", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_compactionDeferred 字段缺失");

    private const int SmallContext = 1_000; // 摘要预算 = Clamp(750, 30_000, 240_000) = 30_000 字符。
    private const int SummaryContentChars = 6_000;

    public static async Task RunAsync(Checks checks)
    {
        await CoveredPrefixOnlyAsync(checks);
        await TruncatedOversizedGroupIsCoveredAsync(checks);
        await NoSummaryMeansNoDeletionAsync(checks);
        await CountStableButCharsShrinkAsync(checks);
        await OverflowRecoveryUsesCompactedProgressAsync(checks);
        await NoProgressOverflowDoesNotLoopAsync(checks);
        await PrefixForkCacheReuseAndFallbacksAsync(checks);
        await OversizedFirstPromptDoesNotDropLaterCorrectionsOrInvertOrderAsync(checks);
        await LocalizedP0ToP2CompactionSuiteAsync(checks);
    }

    private static async Task CoveredPrefixOnlyAsync(Checks checks)
    {
        var client = new CapturingClient(() => "## 1. 用户目标\n继续");
        var engine = newEngine(client);
        engine.RestoreHistory(BuildHistory(40, 7_000));
        var before = History(engine).Count;

        var changed = await CompactAsync(engine);

        checks.Check(changed, "预算不足时前缀部分可压缩");
        checks.Equal(1, client.Requests.Count, "只发起一次摘要请求");
        var transcript = client.Requests[0].Messages
            .Last(message => message.Role == PureAgentRole.User).Content;
        var covered = Markers(transcript);
        checks.Check(covered.Count > 0, "摘要请求包含至少一个完整工具组");
        var maxCovered = covered.Max();
        var next = maxCovered + 1;
        var coveredText = ToolContent(maxCovered, 7_000);
        checks.Check(coveredText.Length > SummaryContentChars, "测试组自身超过单条截断上限");
        var omitted = coveredText.Length - SummaryContentChars;
        checks.Check(transcript.Contains($"[truncated {omitted} chars]", StringComparison.Ordinal),
            "摘要转录显式标记截断字符数");
        checks.Check(!transcript.Contains($"|END-{maxCovered}", StringComparison.Ordinal),
            "被截断的尾部未进入摘要");

        var live = History(engine);
        checks.Check(live.Count < before, "已摘要前缀被替换为摘要，未摘要后缀保留");
        checks.Check(!live.Any(message => Content(message).Contains($"MARKER-{maxCovered}-", StringComparison.Ordinal)),
            "最后一个已摘要组被移除");
        checks.Check(live.Any(message => Content(message).Contains($"MARKER-{next}-", StringComparison.Ordinal)),
            "累计预算耗尽后的第一个组保留");
        checks.Check(live.Any(message => Content(message) == ToolContent(next, 7_000)),
            "预算耗尽后的组逐字保留");
        checks.Check(live.Any(message => Content(message) == ToolContent(39, 7_000)),
            "最新尾组逐字保留，不截断");
        checks.Check(live.Any(message => Content(message).Contains("[上下文摘要", StringComparison.Ordinal)),
            "压缩后历史包含摘要消息");
        AssertToolPairing(live, checks);
    }

    private static async Task TruncatedOversizedGroupIsCoveredAsync(Checks checks)
    {
        var client = new CapturingClient(() => "## 1. 用户目标\n继续");
        var engine = newEngine(client);
        var big = "BIG-HEAD-" + new string('b', 200_000) + "|BIG-END";
        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "pinned constraint"),
            new(PureAgentRole.Assistant, "", ToolCalls: new[]
            {
                new PureToolCall("big", "read_file", "{\"path\":\"big.cs\"}"),
            }),
            new(PureAgentRole.Tool, big, ToolCallId: "big"),
        };
        // 总条数必须高于 keepRecent+1，超大组才会进入预算评估；尾组保持短小且逐字保留。
        for (var i = 0; i < 3; i++)
        {
            var id = $"tail-{i}";
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
            {
                new PureToolCall(id, "read_file", $"{{\"path\":\"tail{i}.cs\"}}"),
            }));
            history.Add(new PureAgentMessage(PureAgentRole.Tool, $"TAIL-END-{i}", ToolCallId: id));
        }
        engine.RestoreHistory(history);
        var beforeChars = Chars(History(engine));

        var changed = await CompactAsync(engine);

        checks.Check(changed, "超大工具组截断后计入预算并可压缩");
        checks.Equal(1, client.Requests.Count, "超大组只发起一次摘要请求");
        var transcript = client.Requests[0].Messages
            .Last(message => message.Role == PureAgentRole.User).Content;
        checks.Check(transcript.Contains("BIG-HEAD", StringComparison.Ordinal),
            "超大组头部进入摘要");
        var omitted = big.Length - SummaryContentChars;
        checks.Check(transcript.Contains($"[truncated {omitted} chars]", StringComparison.Ordinal),
            "超大组显式标记省略字符数");
        checks.Check(!transcript.Contains("|BIG-END", StringComparison.Ordinal),
            "超大组尾部未进入摘要");

        var live = History(engine);
        checks.Check(!live.Any(message => Content(message).Contains("BIG-HEAD", StringComparison.Ordinal)),
            "超大组已摘要后从历史移除");
        checks.Check(live.Any(message => Content(message) == "TAIL-END-0"),
            "最新尾组逐字保留");
        checks.Check(live.Any(message => Content(message) == "pinned constraint"),
            "pinned 用户约束保留");
        checks.Check(Chars(live) < beforeChars, "超大组压缩后字符量缩小");
        AssertToolPairing(live, checks);
    }

    private static async Task NoSummaryMeansNoDeletionAsync(Checks checks)
    {
        var empty = new CapturingClient(() => "   ");
        var emptyEngine = newEngine(empty);
        emptyEngine.RestoreHistory(BuildHistory(12, 7_000));
        var beforeEmpty = History(emptyEngine).Count;
        checks.Check(!await CompactAsync(emptyEngine), "空摘要返回未压缩");
        checks.Equal(beforeEmpty, History(emptyEngine).Count, "空摘要不删除任何消息");
        checks.Check(!History(emptyEngine).Any(message =>
                Content(message).Contains("[上下文", StringComparison.Ordinal)),
            "空摘要不伪造摘要占位");

        var failing = new CapturingClient(() => throw new InvalidOperationException("summary down"));
        var failingEngine = newEngine(failing);
        failingEngine.RestoreHistory(BuildHistory(12, 7_000));
        var beforeFailure = History(failingEngine).Count;
        checks.Check(!await CompactAsync(failingEngine), "摘要失败返回未压缩");
        checks.Equal(beforeFailure, History(failingEngine).Count, "摘要失败保留全部历史以便重试");
        checks.Check(!History(failingEngine).Any(message =>
                Content(message).Contains("[上下文已压缩", StringComparison.Ordinal)),
            "摘要失败不写入“已压缩”伪状态");
    }

    private static async Task CountStableButCharsShrinkAsync(Checks checks)
    {
        var client = new CapturingClient(() => "## 1. 用户目标\n继续");
        var engine = newEngine(client);
        engine.RestoreHistory(BuildCountStableHistory());
        var live = History(engine);
        var beforeCount = live.Count;
        var beforeChars = Chars(live);

        var changed = await CompactAsync(engine);

        checks.Check(changed, "有效压缩不以消息条数变化为前提");
        checks.Equal(beforeCount, live.Count, "摘要+台账替换 2 条消息可使消息条数不变");
        checks.Check(Chars(live) < beforeChars, "压缩后字符量确实缩小");
        checks.Check(!live.Any(message => Content(message).Contains("COVERED-BIG", StringComparison.Ordinal)),
            "被摘要的大工具结果已移除");
        checks.Check(live.Any(message => Content(message).Contains("保留的尾组", StringComparison.Ordinal)),
            "最近完整组仍保留");
        AssertToolPairing(live, checks);
    }

    private static async Task OverflowRecoveryUsesCompactedProgressAsync(Checks checks)
    {
        var client = new OverflowThenSucceedClient();
        var engine = new PureCSharpAgentEngine(modelClient: client);
        // 模拟“本轮已压缩过”的状态，让第一次模型请求直接走真实 overflow 恢复分支。
        ResolvedField.SetValue(engine, true);
        ContextTokensField.SetValue(engine, (long?)SmallContext);
        DeferredField.SetValue(engine, true);
        engine.RestoreHistory(BuildCountStableHistory());
        var beforeChars = Chars(History(engine));

        var result = await engine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "继续") },
            Array.Empty<string>(), "test-model"));

        checks.Equal(PureAgentTurnStatus.Completed, result.Status,
            "overflow 恢复后同一回合并未判死");
        checks.Equal(1, client.SummaryCalls, "overflow 恢复只压缩一次");
        checks.Check(Chars(History(engine)) < beforeChars, "恢复入口消费了真实压缩进展");
        checks.Check(!History(engine).Any(message =>
                Content(message).Contains("COVERED-BIG", StringComparison.Ordinal)),
            "恢复后未摘要尾组仍在、已摘要大结果已移除");
    }

    private static async Task NoProgressOverflowDoesNotLoopAsync(Checks checks)
    {
        var client = new AlwaysOverflowClient();
        var engine = new PureCSharpAgentEngine(modelClient: client);
        ResolvedField.SetValue(engine, true);
        ContextTokensField.SetValue(engine, (long?)SmallContext);
        DeferredField.SetValue(engine, true);
        engine.RestoreHistory(BuildNoProgressHistory());

        var result = await engine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "继续") },
            Array.Empty<string>(), "test-model"));

        checks.Equal(PureAgentTurnStatus.Failed, result.Status,
            "无压缩进展时 overflow 不循环，回合失败收束");
        checks.Equal(1, client.ModelCalls, "模型请求只发一次，不反复摘要重试");
        checks.Equal(0, client.SummaryCalls, "无可完整渲染的整组时不调用摘要模型");
        checks.Check(History(engine).Any(message =>
                message.Role == PureAgentRole.Assistant && message.ToolCalls is { Count: 50 }),
            "无进展后超大工具组仍完整保留");
        checks.Check(History(engine).Any(message =>
                Content(message) == "TAIL-NOPROGRESS"), "无进展后尾组仍逐字保留");
    }

    private static async Task PrefixForkCacheReuseAndFallbacksAsync(Checks checks)
    {
        var toolDefs = new[]
        {
            new PureToolDefinition("read_file", "Read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""")
        };

        // 1) 主机制：有活跃代帧时走前缀复用（Cache-Safe Prefix Fork），流式、单次消化全部早先组，
        //    严格锁定 System / Tools / Model / ReasoningEffort / NativeWebSearch 与完整历史前缀。
        var streamingClient = new StreamingCapturingClient(() => "## 1. 用户目标\n前缀复用摘要成功");
        var streamEngine = new PureCSharpAgentEngine(modelClient: streamingClient)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(100_000),
        };
        var lastPromptField = typeof(PureCSharpAgentEngine)
            .GetField("_lastPromptTokens", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 先跑一轮真实回合建立 GenerationFrame，再塞入 40 组大历史模拟长会话。
        await streamEngine.RunTurnAsync(new PureModelRequest(
            new[]
            {
                new PureAgentMessage(PureAgentRole.System, "稳定系统前缀"),
                new PureAgentMessage(PureAgentRole.User, "坚持只用标准库"),
            },
            new[] { "read_file" },
            "gpt-6.3-astra",
            toolDefs,
            ReasoningEffort: "max",
            NativeWebSearch: true));
        var liveHistory = History(streamEngine);
        for (var i = 0; i < 40; i++)
        {
            var id = $"pf-{i}";
            liveHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
            {
                new PureToolCall(id, "read_file", $"{{\"path\":\"pf{i}.cs\"}}"),
            }));
            liveHistory.Add(new PureAgentMessage(PureAgentRole.Tool, ToolContent(i, 7_000), ToolCallId: id));
        }
        var expectedPrefix = liveHistory.ToArray();
        lastPromptField.SetValue(streamEngine, 237_500L);
        streamingClient.ResetCounts();

        var forked = await streamEngine.CompactNowDetailedAsync("gpt-6.3-astra", aggressive: false);
        checks.Check(forked.Compacted, "前缀复用模式单次完成大历史压缩");
        checks.Equal(1, streamingClient.StreamingCalls, "前缀复用压缩仅发起 1 次流式请求，无多轮重跑");
        checks.Equal(0, streamingClient.NonStreamingCalls, "流式客户端不回退阻塞式 GenerateAsync");
        var req = streamingClient.Requests[0];
        checks.Equal("gpt-6.3-astra", req.ModelId, "前缀复用锁定当前代模型");
        checks.Equal("max", req.ReasoningEffort, "前缀复用锁定当前代推理档以保 KV 缓存");
        checks.Equal(true, req.NativeWebSearch, "前缀复用保持 NativeWebSearch 一致");
        checks.Check(req.ToolNames.SequenceEqual(["read_file"], StringComparer.Ordinal) &&
                     req.ToolDefinitions is { Count: 1 } && req.ToolDefinitions[0].Name == "read_file",
            "前缀复用保持工具声明逐字节一致以命中前缀缓存");
        checks.Equal(expectedPrefix.Length + 1, req.Messages.Count, "前缀复用仅在完整历史末尾追加 1 条压缩指令");
        checks.Check(req.Messages.Take(expectedPrefix.Length).SequenceEqual(expectedPrefix),
            "前缀复用逐条保留完整历史前缀不截尾切片");
        checks.Check(req.Messages[^1].Role == PureAgentRole.User &&
                     req.Messages[^1].Content.Contains("[系统内部指令：上下文压缩]", StringComparison.Ordinal),
            "前缀复用在末尾追加明确压缩指令");
        checks.Equal(0L, (long)lastPromptField.GetValue(streamEngine)!, "压缩成功后清零陈旧 _lastPromptTokens");
        checks.Check(forked.AfterChars < forked.BeforeChars / 4, "单次前缀复用压缩即可消化整段早先大历史");
        AssertToolPairing(History(streamEngine), checks);

        // 2) 前缀复用遇上游 context_length_exceeded 时自动退回截断转录兜底并成功。
        var overflowFallbackClient = new FallbackOnFirstClient(
            () => throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                "maximum context length exceeded", 400, "context_length_exceeded"),
            () => "## 1. 用户目标\n超窗后截断转录摘要成功");
        var overflowEngine = new PureCSharpAgentEngine(modelClient: overflowFallbackClient)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(100_000),
        };
        await overflowEngine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.System, "系统"), new PureAgentMessage(PureAgentRole.User, "初始任务") },
            new[] { "read_file" }, "gpt-6.3-astra", toolDefs, ReasoningEffort: "high"));
        foreach (var msg in BuildHistory(16, 7_000).Skip(2)) History(overflowEngine).Add(msg);
        overflowFallbackClient.ArmFallback();
        var overflowRes = await overflowEngine.CompactNowDetailedAsync("gpt-6.3-astra");
        checks.Check(overflowRes.Compacted && overflowFallbackClient.CompactCalls == 2,
            "前缀复用超窗时自动降级到截断转录兜底并完成压缩");
        checks.Check(overflowFallbackClient.LastCompactRequest!.ToolNames.Count == 0 &&
                     overflowFallbackClient.LastCompactRequest.Messages[0].Content.Contains("上下文压缩器", StringComparison.Ordinal),
            "超窗兜底请求剥离工具并走截断转录通道");
        AssertToolPairing(History(overflowEngine), checks);

        // 3) 前缀复用若模型无视约束返回 tool_calls，自动降级到无工具转录通道避免误用残缺文本。
        var toolFallbackClient = new FallbackOnFirstClient(
            () => PureModelResponse.FromToolCalls([new PureToolCall("bad", "read_file", "{\"path\":\"a.cs\"}")]),
            () => "## 1. 用户目标\n无工具兜底摘要成功");
        var toolFallbackEngine = new PureCSharpAgentEngine(modelClient: toolFallbackClient)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(100_000),
        };
        await toolFallbackEngine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.System, "系统"), new PureAgentMessage(PureAgentRole.User, "初始任务") },
            new[] { "read_file" }, "gpt-6.3-astra", toolDefs));
        foreach (var msg in BuildHistory(16, 7_000).Skip(2)) History(toolFallbackEngine).Add(msg);
        toolFallbackClient.ArmFallback();
        var toolFallbackRes = await toolFallbackEngine.CompactNowDetailedAsync("gpt-6.3-astra");
        checks.Check(toolFallbackRes.Compacted && toolFallbackClient.CompactCalls == 2 &&
                     toolFallbackClient.LastCompactRequest!.ToolNames.Count == 0,
            "前缀复用误返回工具调用时自动降级到无工具转录通道完成压缩");
        AssertToolPairing(History(toolFallbackEngine), checks);

        // 4) 模型故障（如 502）如实报错、保留原历史，不伪造摘要也不给普通/force 加假回退。
        var failClient = new CapturingClient(() => throw new ModelClientException(
            ModelClientErrorKind.ServerError, "502 unexpected EOF", 502));
        var failEngine = newEngine(failClient);
        failEngine.RestoreHistory(BuildHistory(16, 7_000));
        var beforeFailCount = History(failEngine).Count;
        var failedNormal = await failEngine.CompactNowDetailedAsync("gpt-6.3-astra", aggressive: false);
        var failedAggressive = await failEngine.CompactNowDetailedAsync("gpt-6.3-astra", aggressive: true);
        checks.Check(!failedNormal.Compacted && !failedAggressive.Compacted,
            "模型 502 时无论普通或 aggressive 压缩都不篡改历史、不伪造确定性摘要");
        checks.Equal(beforeFailCount, History(failEngine).Count, "摘要失败保留完整历史以便重试");
        checks.Check(!string.IsNullOrWhiteSpace(failedNormal.FailureReason) &&
                     failedNormal.FailureReason!.Contains("502", StringComparison.Ordinal) &&
                     !failedNormal.FailureReason.Contains("/compact force", StringComparison.Ordinal),
            "摘要失败如实返回上游错误原因，不引导奇怪的假回退参数");
    }

    private static async Task OversizedFirstPromptDoesNotDropLaterCorrectionsOrInvertOrderAsync(Checks checks)
    {
        // 复现真实事故：首轮消息携带 >8000 字符的文档附件预览且限定为“只做文档与取证”，
        // 后续用户多次纠偏要求“直接写代码、严禁停下来测试取证”。
        // 压缩后必须：
        // 1. 保留所有后续纠偏指令（不被首条 8322 字符吃光预算）；
        // 2. 所有压缩前缀里的 pinned User 指令排在 [上下文摘要] 之前（严禁倒置在摘要后让模型误判为最新指令）；
        // 3. 多轮连续压缩幂等，不会反复叠加截断标记，也不会丢掉最新纠偏或首轮锚点；
        // 4. kept 中已保留的最新用户消息不被重复钉选，也不挤占 pinned 预算。
        var client = new CapturingClient(() => "## 1. 用户目标与硬约束\n直接实现代码，旧的只做文档范围已废止。");
        var engine = newEngine(client);
        var oversizedFirst = "整理为markdown放入文档，只要数据取证。\n\n[文档附件：plan.pdf]\n" + new string('P', 8_500);
        const string correction1 = "我说的是直接让你照着这个开始干活，不要在文本里转圈";
        const string correction2 = "直接全部做完。严禁停下来测试取证";

        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, oversizedFirst),
            new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("t0", "read_file", "{\"path\":\"a.cs\"}")]),
            new(PureAgentRole.Tool, new string('x', 4_000), ToolCallId: "t0"),
            new(PureAgentRole.User, correction1),
            new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("t1", "edit_file", "{\"path\":\"b.cs\"}")]),
            new(PureAgentRole.Tool, new string('y', 4_000), ToolCallId: "t1"),
            new(PureAgentRole.User, correction2),
        };
        for (var i = 0; i < 6; i++)
        {
            var id = $"work-{i}";
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall(id, "edit_file", $"{{\"path\":\"engine_{i}.h\"}}"),
            ]));
            history.Add(new PureAgentMessage(PureAgentRole.Tool, $"WORK-OUT-{i}-" + new string('z', 2_000), ToolCallId: id));
        }

        engine.RestoreHistory(history);
        checks.Check(await CompactAsync(engine), "含超大首轮消息与多轮纠偏的长历史成功压缩");

        var live = History(engine);
        var summaryIdx = live.FindIndex(m => m.Role == PureAgentRole.Assistant &&
                                             m.Content.Contains("[上下文摘要", StringComparison.Ordinal));
        var ledgerIdx = live.FindIndex(m => m.Role == PureAgentRole.Assistant &&
                                            m.Content.Contains("[压缩时保留的状态台账]", StringComparison.Ordinal));
        var firstIdx = live.FindIndex(m => m.Role == PureAgentRole.User &&
                                           m.Content.StartsWith("整理为markdown放入文档", StringComparison.Ordinal));
        var corr1Idx = live.FindIndex(m => m.Role == PureAgentRole.User && m.Content == correction1);
        var corr2Idx = live.FindIndex(m => m.Role == PureAgentRole.User && m.Content == correction2);

        checks.Check(firstIdx == 1 && corr1Idx == 2 && corr2Idx == 3 && summaryIdx == 4 && ledgerIdx == 5,
            "历史用户指令按真实时间顺序置于 [上下文摘要] 与台账之前，绝不倒置在摘要之后");
        checks.Check(live[firstIdx].Content.Length <= 1_500 &&
                     live[firstIdx].Content.Contains("早先指令已截断", StringComparison.Ordinal),
            "超大首轮指令按锚点上限截断并显式标明省略量");
        checks.Check(!live.Skip(summaryIdx).Any(m => m.Role == PureAgentRole.User &&
                                                     m.Content.StartsWith("整理为markdown放入文档", StringComparison.Ordinal)),
            "早先首轮指令绝不倒置出现在 [上下文摘要] 之后");
        var ledgerText = live[ledgerIdx].Content;
        checks.Check(ledgerText.Contains("[早先首轮]", StringComparison.Ordinal) &&
                     ledgerText.Contains("[最新指令]", StringComparison.Ordinal) &&
                     ledgerText.Contains("以最新一条为准", StringComparison.Ordinal),
            "台账附带精简演进索引并显式标明最新指令优先规则");
        AssertToolPairing(live, checks);

        // 连续第二轮压缩：已截断的首轮锚点必须保持幂等（不重复追加截断标记），且最新纠偏与新增指令按顺序保留。
        const string correction3 = "继续把阶段 4 单页访存写完";
        live.Add(new PureAgentMessage(PureAgentRole.User, correction3));
        engine.Events.Append(new KernelEvent("message", Message: live[^1]));
        for (var i = 6; i < 14; i++)
        {
            var id = $"work-{i}";
            live.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall(id, "edit_file", $"{{\"path\":\"engine_{i}.h\"}}"),
            ]));
            live.Add(new PureAgentMessage(PureAgentRole.Tool, $"WORK-OUT-{i}-" + new string('w', 2_000), ToolCallId: id));
        }

        checks.Check(await CompactAsync(engine), "连续第二轮压缩成功");
        var live2 = History(engine);
        var summaryIdx2 = live2.FindIndex(m => m.Role == PureAgentRole.Assistant &&
                                               m.Content.Contains("[上下文摘要", StringComparison.Ordinal));
        var first2 = live2.First(m => m.Role == PureAgentRole.User &&
                                      m.Content.StartsWith("整理为markdown放入文档", StringComparison.Ordinal));
        checks.Check(Regex.Matches(first2.Content, "早先指令已截断").Count == 1,
            "多轮压缩下已截断的首轮锚点保持幂等，不叠加多重截断标记");
        var corr2Idx2 = live2.FindIndex(m => m.Role == PureAgentRole.User && m.Content == correction2);
        var corr3Idx2 = live2.FindIndex(m => m.Role == PureAgentRole.User && m.Content == correction3);
        checks.Check(corr2Idx2 > 0 && corr3Idx2 > corr2Idx2 && corr3Idx2 < summaryIdx2,
            "多轮压缩后最新纠偏指令均按时间顺序保留在摘要之前");
        AssertToolPairing(live2, checks);

        // 若最新一条用户指令就在 kept 尾部中，不应在摘要之前或台账中重复出现。
        var keptUserEngine = newEngine(new CapturingClient(() => "## 1. 用户目标\n继续"));
        var keptHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "旧任务一"),
        };
        for (var i = 0; i < 6; i++)
        {
            var id = $"k-{i}";
            keptHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall(id, "read_file", $"{{\"path\":\"k{i}.cs\"}}"),
            ]));
            keptHistory.Add(new PureAgentMessage(PureAgentRole.Tool, new string('q', 2_500), ToolCallId: id));
        }
        const string latestInKept = "刚发出的当前回合最新指令";
        keptHistory.Add(new PureAgentMessage(PureAgentRole.User, latestInKept));
        keptUserEngine.RestoreHistory(keptHistory);
        checks.Check(await CompactAsync(keptUserEngine), "尾部含最新 User 指令的历史成功压缩");
        var keptLive = History(keptUserEngine);
        var keptSummaryIdx = keptLive.FindIndex(m => m.Content.Contains("[上下文摘要", StringComparison.Ordinal));
        var keptLedger = keptLive.First(m => m.Content.Contains("[压缩时保留的状态台账]", StringComparison.Ordinal)).Content;
        checks.Equal(1, keptLive.Count(m => m.Content.Contains(latestInKept, StringComparison.Ordinal)),
            "已在 kept 中的最新用户指令不重复钉选或重复写入台账");
        checks.Check(keptLive.FindIndex(m => m.Role == PureAgentRole.User && m.Content == latestInKept) > keptSummaryIdx,
            "仍在 kept 中的最新用户指令保持在摘要之后的真实时间位置");
        checks.Check(keptLive.FindIndex(m => m.Role == PureAgentRole.User && m.Content == "旧任务一") < keptSummaryIdx &&
                     keptLedger.Contains("旧任务一", StringComparison.Ordinal),
            "早先被压缩的用户指令位于摘要之前且收入台账演进索引");
    }

    private static async Task LocalizedP0ToP2CompactionSuiteAsync(Checks checks)
    {
        // 1) P0: 有效触发阈值三约束（大/小窗口均保留输出余量）+ 批量 files[] 与 skill 推拉台账。
        var thresholdEngine = new PureCSharpAgentEngine(modelClient: new CapturingClient(() => "## 1. 用户目标\n继续"))
        {
            CompactionThreshold = 0.95,
        };
        checks.Equal(28_672L, thresholdEngine.ComputeEffectiveTriggerTokens(32_768),
            "P0: 32k 窗口下即便高比例阈值仍硬兜住 4096 输出余量");
        checks.Equal(170_000L, new PureCSharpAgentEngine().ComputeEffectiveTriggerTokens(200_000),
            "P0: 200k 窗口默认 0.85 比例正常生效");

        var batchClient = new CapturingClient(() => "## 1. 用户目标\n完成批量改造");
        var batchEngine = newEngine(batchClient);
        var batchHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "改引擎和证明"),
            new(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall("b1", "edit_file", """{"files":[{"path":"tools/aot/aot_dynjit.h"},{"path":"tools/aot/aot_runtime.h"}]}"""),
                new PureToolCall("b2", "read_file", """{"files":["native/x64/Engine.cs","README.md"]}"""),
                new PureToolCall("b3", "skill", """{"name":"workers-profiling"}"""),
            ]),
            new(PureAgentRole.Tool, new string('e', 3_000), ToolCallId: "b1"),
            new(PureAgentRole.Tool, new string('r', 3_000), ToolCallId: "b2"),
            new(PureAgentRole.Tool, "skill body", ToolCallId: "b3"),
        };
        for (var i = 0; i < 4; i++)
        {
            var id = $"t-{i}";
            batchHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall(id, "read_file", $"{{\"path\":\"tail_{i}.cs\"}}")]));
            batchHistory.Add(new PureAgentMessage(PureAgentRole.Tool, $"tail-{i}", ToolCallId: id));
        }
        batchEngine.RestoreHistory(batchHistory);
        checks.Check(await CompactAsync(batchEngine), "P0: 含批量工具调用的历史压缩成功");
        var batchLedger = History(batchEngine).First(m => m.Content.Contains("[压缩时保留的状态台账]", StringComparison.Ordinal)).Content;
        checks.Check(batchLedger.Contains("tools/aot/aot_dynjit.h", StringComparison.Ordinal) &&
                     batchLedger.Contains("tools/aot/aot_runtime.h", StringComparison.Ordinal),
            "P0: 台账完整识别批量 edit_file.files[]，不再误报已改文件无");
        checks.Check(batchLedger.Contains("已读文件（按需 read_file 拉取）：", StringComparison.Ordinal) &&
                     batchLedger.Contains("native/x64/Engine.cs", StringComparison.Ordinal),
            "P0: 台账区分写/读文件并识别批量 read_file.files[]");
        checks.Check(batchLedger.Contains("已激活技能（按需 skill 拉取）：workers-profiling", StringComparison.Ordinal),
            "P0: 台账记录已激活技能拉式索引");

        // 2) P0: 并行工具尾窗口按组数（而非原始条数）计算，10 路并行工具 = 1 组不会挤掉前一组。
        var parEngine = new PureCSharpAgentEngine(modelClient: new CapturingClient(() => "## 1. 用户目标\n继续"));
        ResolvedField.SetValue(parEngine, true);
        ContextTokensField.SetValue(parEngine, (long?)200_000);
        var parHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "并行读"),
            new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("old", "read_file", "{\"path\":\"old.cs\"}")]),
            new(PureAgentRole.Tool, new string('o', 50_000), ToolCallId: "old"),
            new(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall("prev", "read_file", "{\"path\":\"prev.cs\"}")]),
            new(PureAgentRole.Tool, "PREV-KEEP-ME", ToolCallId: "prev"),
        };
        var tenCalls = Enumerable.Range(0, 10).Select(i => new PureToolCall($"p{i}", "read_file", $"{{\"path\":\"p{i}.cs\"}}")).ToArray();
        parHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: tenCalls));
        foreach (var c in tenCalls) parHistory.Add(new PureAgentMessage(PureAgentRole.Tool, $"short-{c.Id}", ToolCallId: c.Id));
        parEngine.RestoreHistory(parHistory);
        checks.Check(await CompactAsync(parEngine), "P0: 含 10 路并行工具的历史成功压缩");
        checks.Check(History(parEngine).Any(m => m.Content == "PREV-KEEP-ME"),
            "P0: 10 路并行工具作为 1 组保留，不再挤掉预算内的前一组上下文");
        AssertToolPairing(History(parEngine), checks);

        // 3) P1: 严格前缀不破坏的 L1 确定性旧工具结果裁剪（零 LLM 摘要调用，带 recall 序列号拉式锚点）。
        var l1Client = new UsageReportingClient(fixedInputTokens: null);
        var l1Engine = new PureCSharpAgentEngine(modelClient: l1Client)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(200_000),
        };
        var l1History = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "分析大日志后继续改代码"),
        };
        for (var i = 0; i < 12; i++)
        {
            var id = $"big-tool-{i}";
            var call = new PureToolCall(id, "run_command", $"{{\"command\":\"dotnet test #{i}\"}}");
            var asst = new PureAgentMessage(PureAgentRole.Assistant, $"执行第 {i} 步测试", ToolCalls: [call]);
            var tool = new PureAgentMessage(PureAgentRole.Tool, $"ExitCode: 0\n" + new string('L', 30_000), ToolCallId: id) { ToolExitCode = 0 };
            l1History.Add(asst);
            l1History.Add(tool);
        }
        l1History.Add(new PureAgentMessage(PureAgentRole.Assistant, "近期推理保持完整"));
        l1Engine.RestoreHistory(l1History);
        // 写入对应 result 事件以便验证 recall 序列号绑定。
        for (var i = 0; i < 12; i++)
        {
            var asst = l1History[2 + i * 2];
            l1Engine.Events.Append(new KernelEvent("result", Call: asst.ToolCalls![0], Result: new PureToolResult($"big-tool-{i}", true, "ok"))
            {
                BatchId = asst.EntryId,
            });
        }
        var l1Result = await l1Engine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "继续下一步")],
            Array.Empty<string>(), "big-model"));
        checks.Equal(PureAgentTurnStatus.Completed, l1Result.Status, "P1: L1 裁剪后主回合正常完成");
        checks.Equal(0, l1Client.SummaryCalls, "P1: 旧工具结果占比足够大时直接由 L1 裁剪换代，0 次 LLM 摘要调用");
        var l1Live = History(l1Engine);
        checks.Check(l1Live.Any(m => m.Role == PureAgentRole.Tool &&
                                     m.Content.StartsWith("[早先工具输出已折叠：run_command(", StringComparison.Ordinal) &&
                                     m.Content.Contains("recall from=", StringComparison.Ordinal)),
            "P1: L1 被折叠旧工具结果生成带 recall 序列号的拉式占位");
        checks.Check(l1Live.Any(m => m.Role == PureAgentRole.Assistant && m.Content == "执行第 0 步测试"),
            "P1: L1 保留完整对话与推理链不丢失");
        AssertToolPairing(l1Live, checks);

        // 4) P2: 摘要瞬时 502 自动重试恢复 + 自动压缩连续失败熔断器 + 换小窗口模型前预压 + 回合末预压。
        using var noDelay = ModelRetryPolicy.UseDelayOverrideForTesting((_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        var flakySummary = new FlakySummarizerClient(failuresBeforeSuccess: 1);
        var flakyEngine = newEngine(flakySummary);
        flakyEngine.RestoreHistory(BuildHistory(12, 7_000));
        checks.Check(await CompactAsync(flakyEngine), "P2: 摘要偶发 502 后自动重试成功");
        checks.Equal(2, flakySummary.Calls, "P2: 502 失败 1 次后重试第 2 次成功");

        // 回合末预压：本轮返回 usage 达触发线 92% 以上且前部有大量可裁旧工具输出 -> 回合末顺手用 L1 压回安全区。
        var postTurnClient = new UsageReportingClient(fixedInputTokens: 162_000); // trigger=170k, 92%=156.4k
        var postTurnEngine = new PureCSharpAgentEngine(modelClient: postTurnClient)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(200_000),
        };
        var ptHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "首轮任务"),
        };
        for (var i = 0; i < 6; i++)
        {
            var id = $"pt-{i}";
            ptHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall(id, "read_file", $"{{\"path\":\"f{i}.cs\"}}")]));
            ptHistory.Add(new PureAgentMessage(PureAgentRole.Tool, new string('d', 25_000), ToolCallId: id));
        }
        postTurnEngine.RestoreHistory(ptHistory);
        // 先压低首轮前估算（让 PrepareRequestAsync 不触发，等到本轮模型返回 162k usage 触发回合末预压）。
        var postRes = await postTurnEngine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "收尾")],
            Array.Empty<string>(), "big-model"));
        checks.Equal(PureAgentTurnStatus.Completed, postRes.Status, "P2: 回合末预压不影响正常 Completed 终态");
        checks.Check(History(postTurnEngine).Any(m => m.Role == PureAgentRole.Tool &&
                                                      m.Content.StartsWith("[早先工具输出已折叠：", StringComparison.Ordinal)),
            "P2: 回合末自然边界触发 L1 预压缩清理早先大工具输出");
        checks.Equal(0, postTurnClient.SummaryCalls, "P2: 回合末 L1 足够释放空间时不发 LLM 摘要请求");

        // 换小窗口模型前主动预压：850k 历史切到 16k 模型 -> 发首个新模型请求前先完成压缩。
        var switchClient = new CapturingClient(() => "## 1. 用户目标\n切小模型续跑");
        var switchEngine = new PureCSharpAgentEngine(modelClient: switchClient)
        {
            ContextLengthResolver = (m, _) => Task.FromResult<long?>(m == "small-16k" ? 16_000 : 200_000),
        };
        var swHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "在大模型上先做调研"),
        };
        for (var i = 0; i < 10; i++)
        {
            var id = $"sw-{i}";
            swHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, new string('a', 4_000), ToolCalls: [new PureToolCall(id, "read_file", $"{{\"path\":\"s{i}.cs\"}}")]));
            swHistory.Add(new PureAgentMessage(PureAgentRole.Tool, new string('b', 4_000), ToolCallId: id));
        }
        switchEngine.RestoreHistory(swHistory);
        var swRes = await switchEngine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.User, "现在换小模型继续")],
            Array.Empty<string>(), "small-16k"));
        checks.Equal(PureAgentTurnStatus.Completed, swRes.Status, "P2: 切到小窗口模型前预压并正常完成回合");
        checks.Check(History(switchEngine).Any(m => m.Content.Contains("[上下文摘要", StringComparison.Ordinal)),
            "P2: 切到小窗口模型时先压缩再发新模型请求");

        // 5) P0: 异步摘要期间尾部新增消息在提交时被保留，不会静默丢失。
        var casHistory = BuildHistory(12, 7_000);
        PureCSharpAgentEngine? casEngineRef = null;
        var casClient = new CallbackClient(() =>
        {
            // 模拟异步摘要期间外部向尾部追加一条新 steer 消息
            History(casEngineRef!).Add(new PureAgentMessage(PureAgentRole.User, "异步摘要中途插话"));
            return "## 1. 用户目标\n继续";
        });
        casEngineRef = newEngine(casClient);
        casEngineRef.RestoreHistory(casHistory);
        checks.Check(await CompactAsync(casEngineRef), "P0-CAS: 覆盖前缀未变时允许提交");
        checks.Check(History(casEngineRef).Any(m => m.Role == PureAgentRole.User && m.Content == "异步摘要中途插话"),
            "P0-CAS: 异步摘要期间追加到尾部的新消息完整保留不丢失");

        // 6) P0-自愈：即使上一代旧压缩已把纠偏指令从 View 抹掉，下一轮压缩也能从不可变事件日志自动恢复完整指令演变时间线。
        var healEngine = newEngine(new CapturingClient(() => "## 1. 用户目标\n直接修改源码并跑测试"));
        var lostTurn1 = new PureAgentMessage(PureAgentRole.User, "首轮：整理 PDF 文档与证据清单");
        var lostTurn2 = new PureAgentMessage(PureAgentRole.User, "纠偏：不要再搞文档了，直接动手改代码跑真机测试");
        healEngine.Events.Append(new KernelEvent("generation", Detail: "start") { View = Array.Empty<PureAgentMessage>() });
        healEngine.Events.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.System, "系统")));
        healEngine.Events.Append(new KernelEvent("message", Message: lostTurn1));
        healEngine.Events.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "已整理文档")));
        healEngine.Events.Append(new KernelEvent("message", Message: lostTurn2));
        // 模拟旧版有 bug 的 gen=6 压缩：View 里仅剩首轮旧任务，Turn 2 已被抹掉。
        var corruptedView = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.Assistant, "[上下文摘要：旧代]\n完成了文档整理"),
            lostTurn1,
        };
        for (var i = 0; i < 6; i++)
        {
            var id = $"hl-{i}";
            corruptedView.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [new PureToolCall(id, "read_file", $"{{\"path\":\"h{i}.cs\"}}")]));
            corruptedView.Add(new PureAgentMessage(PureAgentRole.Tool, new string('h', 4_000), ToolCallId: id));
        }
        History(healEngine).AddRange(corruptedView);
        checks.Check(await CompactAsync(healEngine), "P0-自愈: 受损旧历史再次压缩成功");
        var healLedger = History(healEngine).First(m => m.Content.Contains("[压缩时保留的状态台账]", StringComparison.Ordinal)).Content;
        checks.Check(healLedger.Contains("纠偏：不要再搞文档了，直接动手改代码跑真机测试", StringComparison.Ordinal) &&
                     healLedger.Contains("[最新指令]", StringComparison.Ordinal),
            "P0-自愈: 从不可变事件日志自动找回被前代旧压缩抹掉的纠偏指令并标为最新指令");

        // 7) P2-熔断器：自动压缩连续失败 3 次后熔断，第 4 次不再重复调摘要模型；显式 /compact 不受熔断阻拦。
        var alwaysFail = new AlwaysFailSummarizerClient();
        var breakerEngine = new PureCSharpAgentEngine(modelClient: alwaysFail)
        {
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(16_000),
        };
        var brHistory = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "连续任务"),
        };
        for (var i = 0; i < 10; i++)
        {
            brHistory.Add(new PureAgentMessage(PureAgentRole.Assistant, new string('x', 4_000)));
            brHistory.Add(new PureAgentMessage(PureAgentRole.User, $"追问 {i}"));
        }
        breakerEngine.RestoreHistory(brHistory);
        var prepareMethod = typeof(PureCSharpAgentEngine).GetMethod("PrepareRequestAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var attempt = 0; attempt < 4; attempt++)
            await ((Task)prepareMethod.Invoke(breakerEngine, new object?[] { "small-model", CancellationToken.None })!).ConfigureAwait(false);
        checks.Equal(3, alwaysFail.Calls, "P2-熔断: 自动压缩连续失败 3 次后熔断，第 4 次跳过摘要调用");
        var manualOutcome = await breakerEngine.CompactNowDetailedAsync("small-model");
        checks.Check(!manualOutcome.Compacted && alwaysFail.Calls == 4,
            "P2-熔断: 显式 /compact 不受自动压缩熔断阻拦");
    }

    private sealed class AlwaysFailSummarizerClient : IPureModelClient
    {
        public int Calls { get; private set; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("permanent test failure");
        }
    }

    private sealed class UsageReportingClient(long? fixedInputTokens) : IPureModelClient
    {
        public int SummaryCalls { get; private set; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Messages.Any(m => m.Role == PureAgentRole.System && m.Content.Contains("上下文压缩器", StringComparison.Ordinal)) ||
                (request.Messages.Count > 0 && request.Messages[^1].Content.Contains("[系统内部指令：上下文压缩]", StringComparison.Ordinal)))
            {
                SummaryCalls++;
                return Task.FromResult(PureModelResponse.FromText("## 1. 用户目标\n摘要"));
            }
            var inputTokens = fixedInputTokens ?? request.Messages.Sum(m => (long)NativeHistoryGroups.SizeOf(m)) / 2;
            return Task.FromResult(new PureModelResponse("完成", Array.Empty<PureToolCall>(),
                Usage: new PureUsage(inputTokens, 200, inputTokens + 200)));
        }
    }

    private sealed class FlakySummarizerClient(int failuresBeforeSuccess) : IPureModelClient
    {
        public int Calls { get; private set; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls <= failuresBeforeSuccess)
                throw new ModelClientException(ModelClientErrorKind.ServerError, "502 temporary gateway error", 502);
            return Task.FromResult(PureModelResponse.FromText("## 1. 用户目标\n重试成功"));
        }
    }

    private sealed class CallbackClient(Func<string> reply) : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(PureModelResponse.FromText(reply()));
    }

    private static PureCSharpAgentEngine newEngine(IPureModelClient client)
    {
        var engine = new PureCSharpAgentEngine(modelClient: client);
        ResolvedField.SetValue(engine, true);
        ContextTokensField.SetValue(engine, (long?)SmallContext);
        return engine;
    }

    private static async Task<bool> CompactAsync(PureCSharpAgentEngine engine)
    {
        var task = (Task<bool>)CompactMethod.Invoke(engine, new object?[]
        {
            History(engine), "test-model", CancellationToken.None, true, false,
        })!;
        return await task.ConfigureAwait(false);
    }

    private static List<PureAgentMessage> History(PureCSharpAgentEngine engine) =>
        (List<PureAgentMessage>)HistoryField.GetValue(engine)!;

    private static long Chars(List<PureAgentMessage> history) =>
        history.Sum(NativeHistoryGroups.SizeOf);

    private static string ToolContent(int index, int chars) =>
        $"MARKER-{index}-{new string('x', chars)}|END-{index}";

    private static List<PureAgentMessage> BuildHistory(int groups, int contentChars)
    {
        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "系统"),
            new(PureAgentRole.User, "坚持只用标准库"),
        };
        for (var i = 0; i < groups; i++)
        {
            var id = $"call-{i}";
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
            {
                new PureToolCall(id, "read_file", $"{{\"path\":\"f{i}.cs\"}}"),
            }));
            history.Add(new PureAgentMessage(PureAgentRole.Tool,
                ToolContent(i, contentChars), ToolCallId: id));
        }
        return history;
    }

    /// <summary>
    /// 覆盖 2 条消息（1 组大工具调用），插入摘要 + 台账也是 2 条：
    /// 条数不变但字符量显著缩小；总条数须高于 keepRecent+1 才会进入压缩。
    /// </summary>
    private static List<PureAgentMessage> BuildCountStableHistory()
    {
        var history = new List<PureAgentMessage> { new(PureAgentRole.System, "系统") };
        history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
        {
            new PureToolCall("covered", "read_file", "{\"path\":\"big.cs\"}"),
        }));
        history.Add(new PureAgentMessage(PureAgentRole.Tool,
            "COVERED-BIG-" + new string('t', 2_000), ToolCallId: "covered"));
        for (var i = 0; i < 4; i++)
        {
            var id = $"tail-{i}";
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
            {
                new PureToolCall(id, "read_file", $"{{\"path\":\"tail{i}.cs\"}}"),
            }));
            history.Add(new PureAgentMessage(PureAgentRole.Tool,
                $"保留的尾组-{i}", ToolCallId: id));
        }
        return history;
    }

    /// <summary>单个工具组的渲染成本超过 30k 摘要预算：50 个 800 字符参数。</summary>
    private static List<PureAgentMessage> BuildNoProgressHistory()
    {
        var history = new List<PureAgentMessage> { new(PureAgentRole.System, "系统") };
        var arguments = "{\"path\":\"" + new string('p', 780) + "\"}";
        var calls = Enumerable.Range(0, 50)
            .Select(i => new PureToolCall($"huge-{i}", "read_file", arguments))
            .ToArray();
        history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: calls));
        foreach (var call in calls)
            history.Add(new PureAgentMessage(PureAgentRole.Tool, "ok", ToolCallId: call.Id));
        history.Add(new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: new[]
        {
            new PureToolCall("tail", "read_file", "{\"path\":\"tail.cs\"}"),
        }));
        history.Add(new PureAgentMessage(PureAgentRole.Tool, "TAIL-NOPROGRESS", ToolCallId: "tail"));
        return history;
    }

    private static HashSet<int> Markers(string transcript) =>
        Regex.Matches(transcript, @"MARKER-(\d+)-")
            .Select(match => int.Parse(match.Groups[1].Value))
            .ToHashSet();

    private static string Content(PureAgentMessage message) => message.Content ?? string.Empty;

    private static void AssertToolPairing(List<PureAgentMessage> history, Checks checks)
    {
        var calls = history
            .Where(message => message.Role == PureAgentRole.Assistant && message.ToolCalls is { Count: > 0 })
            .SelectMany(message => message.ToolCalls!)
            .Select(call => call.Id)
            .ToHashSet(StringComparer.Ordinal);
        var results = history
            .Where(message => message.Role == PureAgentRole.Tool && message.ToolCallId is not null)
            .Select(message => message.ToolCallId!)
            .ToList();
        checks.Check(results.All(calls.Contains), "保留的工具结果都有对应 tool_call");
        checks.Check(results.Count == calls.Count, "保留的 tool_call 与 tool_result 一一配对");
    }

    private sealed class CapturingClient : IPureModelClient
    {
        private readonly Func<string> _reply;
        public CapturingClient(Func<string> reply) => _reply = reply;
        public List<PureModelRequest> Requests { get; } = new();

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(PureModelResponse.FromText(_reply()));
        }
    }

    private sealed class AlwaysOverflowClient : IPureModelClient
    {
        public int ModelCalls { get; private set; }
        public int SummaryCalls { get; private set; }

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Messages.Any(message => message.Role == PureAgentRole.System &&
                    message.Content.Contains("上下文压缩器", StringComparison.Ordinal)))
            {
                SummaryCalls++;
                return Task.FromResult(PureModelResponse.FromText("不应被调用"));
            }
            ModelCalls++;
            throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                "maximum context length exceeded", 400, "context_length_exceeded");
        }
    }

    private sealed class OverflowThenSucceedClient : IPureModelClient
    {
        private int _calls;

        public int SummaryCalls { get; private set; }

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Messages.Any(message => message.Role == PureAgentRole.System &&
                    message.Content.Contains("上下文压缩器", StringComparison.Ordinal)))
            {
                SummaryCalls++;
                return Task.FromResult(PureModelResponse.FromText("## 1. 用户目标\n继续"));
            }
            _calls++;
            if (_calls == 1)
                throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                    "maximum context length exceeded", 400, "context_length_exceeded");
            return Task.FromResult(PureModelResponse.FromText("完成"));
        }
    }

    private sealed class StreamingCapturingClient : IPureModelClient, IStreamingModelClient
    {
        private readonly Func<string> _reply;
        public List<PureModelRequest> Requests { get; } = [];
        public int StreamingCalls { get; private set; }
        public int NonStreamingCalls { get; private set; }

        public StreamingCapturingClient(Func<string> reply) => _reply = reply;

        public void ResetCounts()
        {
            Requests.Clear();
            StreamingCalls = 0;
            NonStreamingCalls = 0;
        }

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            NonStreamingCalls++;
            Requests.Add(request);
            return Task.FromResult(PureModelResponse.FromText(_reply()));
        }

        public Task<PureModelResponse> GenerateStreamingAsync(PureModelRequest request,
            ModelStreamCallbacks? callbacks = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StreamingCalls++;
            Requests.Add(request);
            return Task.FromResult(PureModelResponse.FromText(_reply()));
        }
    }

    private sealed class FallbackOnFirstClient(Func<PureModelResponse> firstCompact, Func<string> secondCompact) : IPureModelClient
    {
        private bool _armed;
        public int CompactCalls { get; private set; }
        public PureModelRequest? LastCompactRequest { get; private set; }

        public void ArmFallback() => _armed = true;

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_armed) return Task.FromResult(PureModelResponse.FromText("首轮完成"));
            CompactCalls++;
            LastCompactRequest = request;
            return Task.FromResult(CompactCalls == 1
                ? firstCompact()
                : PureModelResponse.FromText(secondCompact()));
        }
    }
}
