using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo.Kernel;
using Fumo.Kernel.Inference;
using Fumo.Protocols;
using Fumo.Scripting;
using System.Collections.Concurrent;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// M1（Track A）无状态子推理通道与并发预算树回归测试：
/// 1) 两消息 KV 缓存共享布局（Views+Schema 在 Message[1]、Task 在 Message[2]）且不污染主会话历史；
/// 2) 原子分片预留 + Prompt Cache 读折扣结算 + 深度/次数/Token 三维上限与耗尽保留 PartialOutputs；
/// 3) 子路由安全守卫（子 effort 严格 &lt;= 父 effort + 允许模型白名单）；
/// 4) JSON Schema 校验与限次自愈重试；
/// 5) 保序有界并发 MapAsync；
/// 6) SessionRoutedStatelessInference 按 CapabilityBus.CurrentAgentId 隔离路由；
/// 7) Fumo.Scripting 经 IAsyncScriptServices 在 JS/Lua 沙箱内实现 Code wraps LLM。
/// </summary>
internal static class StatelessInferenceTests
{
    private sealed class RecordingClient(Func<PureModelRequest, int, PureModelResponse> responder) : IPureModelClient
    {
        private int _calls;
        public ConcurrentQueue<PureModelRequest> Requests { get; } = new();
        public int CallCount => Volatile.Read(ref _calls);

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var idx = Interlocked.Increment(ref _calls);
            Requests.Enqueue(request);
            return Task.FromResult(responder(request, idx));
        }
    }

    public static async Task RunAsync(Checks checks)
    {
        await TestTwoMessageCachePrefixAndZeroHistoryPollutionAsync(checks);
        await TestBudgetCacheDiscountAndLimitsAsync(checks);
        await TestChildEffortAndModelGuardAsync(checks);
        await TestSchemaValidationAndRepairAsync(checks);
        await TestOrderedBoundedMapAsync(checks);
        await TestSessionRoutedInferenceAsync(checks);
        await TestScriptingCodeWrapsLlmAsync(checks);
        await TestAnthropicCacheBreakpointAndNetworkGateAsync(checks);
        await TestEnhancedSchemaValidationAsync(checks);
        await TestLuaThreadSwitchBudgetAndScriptCatalogContractAsync(checks);
        await TestNativeSessionFactoryModelOverrideAndLockGuardAsync(checks);
    }

    private static async Task TestTwoMessageCachePrefixAndZeroHistoryPollutionAsync(Checks checks)
    {
        var client = new RecordingClient((req, _) =>
            new PureModelResponse("answer:" + req.Messages[^1].Content, [], "stop",
                new PureUsage(InputTokens: 1000, OutputTokens: 50, TotalTokens: 1050, CacheReadTokens: 800)));

        var engine = new PureCSharpAgentEngine(modelClient: client);
        engine.RestoreHistory([new PureAgentMessage(PureAgentRole.User, "main conversation secret")]);
        var historyBefore = engine.GetState().MessageCount;

        var sharedViews = new[] { new InferenceView("huge.log", "line1\nERROR: boom\nline3") };
        var budget = new InferenceBudget(new InferenceBudgetSpec(MaxCalls: 4, MaxBillableTokens: 10_000));
        var inf = engine.CreateStatelessInference(rootEffortProvider: () => "high");

        var r1 = await inf.InferAsync(new StatelessInferenceRequest("Question A", sharedViews, Budget: budget, ReasoningEffort: "low"));
        var r2 = await inf.InferAsync(new StatelessInferenceRequest("Question B", sharedViews, Budget: budget, ReasoningEffort: "low"));

        checks.Check(r1.Success && r1.Text == "answer:Question A", "首帧无状态推理返回正确文本");
        checks.Check(r2.Success && r2.Text == "answer:Question B", "次帧无状态推理返回正确文本");
        checks.Equal(historyBefore, engine.GetState().MessageCount, "无状态推理绝不污染主会话 _history");

        var recorded = client.Requests.ToArray();
        checks.Equal(2, recorded.Length, "发出 2 次无状态模型请求");
        checks.Equal(3, recorded[0].Messages.Count, "两消息缓存布局：System + Views/Contract + Task");
        checks.Equal(recorded[0].Messages[0].Content, recorded[1].Messages[0].Content, "兄弟帧 System 前缀逐字节一致");
        checks.Equal(recorded[0].Messages[1].Content, recorded[1].Messages[1].Content, "兄弟帧 Views 前缀逐字节一致（共享 KV Cache）");
        checks.Check(!recorded[0].Messages.Any(m => m.Content.Contains("main conversation secret", StringComparison.Ordinal)),
            "无状态帧绝不泄漏主会话历史");

        // 用量按 inference-usage 事件记入事件日志且被 CountBillableUsageAfter 计入
        var (billable, unknown) = engine.Events.CountBillableUsageAfter(0);
        checks.Equal(2100L, billable, "inference-usage 被纳入会话总账单口径");
        checks.Equal(0, unknown, "完整 usage 不记为未知消息");

        // 预算账本按 Prompt Cache 折扣结算：每次 (1000 - 800) + 50 = 250 tokens，两次共 500
        checks.Equal(500L, budget.TokensUsed, "InferenceBudget 结算剔除 CacheReadTokens（2x250=500）");
        checks.Equal(0L, budget.TokensReserved, "完成后在途预留全部归零");
    }

    private static async Task TestBudgetCacheDiscountAndLimitsAsync(Checks checks)
    {
        var budget = new InferenceBudget(new InferenceBudgetSpec(MaxCalls: 2, MaxBillableTokens: 500, MaxDepth: 1, MaxOutputTranche: 200));

        // 深度超限
        var depthDenied = budget.TryReserve(depth: 2, estimatedInputTokens: 10);
        checks.Check(!depthDenied.Admitted && depthDenied.DenialReason == "depth-limit", "超出 MaxDepth 拒绝预留");

        // 正常预留 + 退还
        var r1 = budget.TryReserve(depth: 0, estimatedInputTokens: 50);
        checks.Check(r1.Admitted && r1.ReservedTokens > 50, "首笔预留成功且含输出分片");
        budget.RefundReservation(r1);
        checks.Equal(0L, budget.TokensReserved, "退还预留后 TokensReserved 归零");
        checks.Equal(1, budget.CallsUsed, "退还输出预留后已消耗调用次数保持记账");

        // 再消耗 1 次达到 MaxCalls
        var r2 = budget.TryReserve(depth: 1, estimatedInputTokens: 50);
        checks.Check(r2.Admitted, "第二次在 MaxCalls 与 MaxDepth 内预留成功");
        budget.Settle(r2, new PureUsage(InputTokens: 100, OutputTokens: 20, TotalTokens: 120, CacheReadTokens: 80));
        checks.Equal(40L, budget.TokensUsed, "Cache 命中 80 后仅扣 40 billable tokens");

        var r3 = budget.TryReserve(depth: 0, estimatedInputTokens: 10);
        checks.Check(!r3.Admitted && r3.DenialReason == "call-limit", "耗尽 MaxCalls 后触发 call-limit");

        // 经 Runner 触发预算耗尽
        var client = new RecordingClient((_, _) => PureModelResponse.FromText("unused"));
        var runner = new StatelessInferenceRunner(() => client, () => "m1");
        var exhausted = await runner.InferAsync(new StatelessInferenceRequest("t", Budget: budget));
        checks.Check(!exhausted.Success && exhausted.BudgetExhausted && exhausted.ExhaustedDimension == "call-limit",
            "Runner 预算耗尽返回显式 BudgetExhausted 与维度");
        checks.Equal(0, client.CallCount, "预算耗尽前拦下请求，不发多余模型调用");
    }

    private static async Task TestChildEffortAndModelGuardAsync(Checks checks)
    {
        var client = new RecordingClient((req, _) => PureModelResponse.FromText($"{req.ModelId}:{req.ReasoningEffort}"));
        var runner = new StatelessInferenceRunner(
            () => client,
            () => "gpt-main",
            () => "medium",
            isModelAllowed: m => m is "gpt-main" or "gpt-mini");

        var tooHigh = await runner.InferAsync(new StatelessInferenceRequest("t", ReasoningEffort: "high"));
        checks.Check(!tooHigh.Success && tooHigh.Error!.Contains("不得高于", StringComparison.Ordinal),
            "禁止子推理 effort 高于父会话 effort");

        var badModel = await runner.InferAsync(new StatelessInferenceRequest("t", ModelId: "forbidden-model"));
        checks.Check(!badModel.Success && badModel.Error!.Contains("不允许", StringComparison.Ordinal) || badModel.Error!.Contains("不在", StringComparison.Ordinal),
            "禁止路由到白名单外模型");

        var okDown = await runner.InferAsync(new StatelessInferenceRequest("t", ModelId: "gpt-mini", ReasoningEffort: "low"));
        checks.Check(okDown.Success && okDown.Text == "gpt-mini:low", "允许降档子模型与更低 effort");
        checks.Equal(1, client.CallCount, "被拒请求不会触达模型客户端");
    }

    private static async Task TestSchemaValidationAndRepairAsync(Checks checks)
    {
        var client = new RecordingClient((_, attempt) => attempt == 1
            ? new PureModelResponse("not json at all", [], "stop", new PureUsage(100, 10, 110))
            : new PureModelResponse("```json\n{\"count\": 3, \"items\": [\"a\",\"b\",\"c\"]}\n```", [], "stop", new PureUsage(140, 20, 160)));

        var schema = """{"type":"object","properties":{"count":{"type":"integer"},"items":{"type":"array","items":{"type":"string"}}},"required":["count","items"]}""";
        var runner = new StatelessInferenceRunner(() => client, () => "m1");
        var res = await runner.InferAsync(new StatelessInferenceRequest("extract", OutputJsonSchema: schema, MaxSchemaRepairAttempts: 1));

        checks.Check(res.Success, "首轮非法 JSON 经限次自愈重问后通过 Schema 校验");
        checks.Equal(2, res.Attempts, "准确记录重试次数为 2");
        checks.Equal(270L, res.Usage?.TotalTokens, "合并两次尝试的总用量");
        using var doc = JsonDocument.Parse(res.Text!);
        checks.Equal(3, doc.RootElement.GetProperty("count").GetInt32(), "返回规范化 JSON 内容");

        // 重试仍失败时保留 PartialOutputs
        var badClient = new RecordingClient((_, _) => PureModelResponse.FromText("{\"wrong\":true}"));
        var badRunner = new StatelessInferenceRunner(() => badClient, () => "m1");
        var failed = await badRunner.InferAsync(new StatelessInferenceRequest("extract", OutputJsonSchema: schema, MaxSchemaRepairAttempts: 1));
        checks.Check(!failed.Success && failed.PartialOutputs is { Count: 2 }, "校验彻底失败时保留原始 PartialOutputs 证据");
    }

    private static async Task TestOrderedBoundedMapAsync(Checks checks)
    {
        var inFlight = 0;
        var peak = 0;
        var client = new RecordingClient((req, _) =>
        {
            var cur = Interlocked.Increment(ref inFlight);
            int prev;
            do { prev = Volatile.Read(ref peak); } while (cur > prev && Interlocked.CompareExchange(ref peak, cur, prev) != prev);
            Thread.Sleep(25);
            Interlocked.Decrement(ref inFlight);
            return PureModelResponse.FromText("ok-" + req.Messages[^1].Content);
        });

        var runner = new StatelessInferenceRunner(() => client, () => "m1");
        var budget = new InferenceBudget(new InferenceBudgetSpec(MaxCalls: 10, MaxBillableTokens: 50_000));
        var reqs = Enumerable.Range(0, 6).Select(i => new StatelessInferenceRequest($"item-{i}", Budget: budget)).ToArray();

        var results = await runner.MapAsync(reqs, maxConcurrency: 2);
        checks.Equal(6, results.Count, "MapAsync 返回与输入等长的结果列表");
        for (var i = 0; i < 6; i++)
            checks.Equal($"ok-item-{i}", results[i].Text, $"MapAsync 严格保序索引 {i}");
        checks.Check(peak <= 2, $"MapAsync 并发受控在 maxConcurrency=2 以内（实际峰值={peak}）");
    }

    private static async Task TestSessionRoutedInferenceAsync(Checks checks)
    {
        string? currentAgent = null;
        var router = new SessionRoutedStatelessInference(() => currentAgent);
        var runnerA = new StatelessInferenceRunner(() => new RecordingClient((_, _) => PureModelResponse.FromText("from-A")), () => "mA");
        var runnerB = new StatelessInferenceRunner(() => new RecordingClient((_, _) => PureModelResponse.FromText("from-B")), () => "mB");

        using (router.Register("session-A", runnerA))
        using (router.Register("session-B", runnerB))
        {
            currentAgent = "session-A";
            checks.Equal("from-A", (await router.InferAsync(new StatelessInferenceRequest("q"))).Text, "按会话 A 精准路由");
            currentAgent = "session-B";
            checks.Equal("from-B", (await router.InferAsync(new StatelessInferenceRequest("q"))).Text, "按会话 B 精准路由");
        }

        currentAgent = "session-A";
        var threw = false;
        try { _ = await router.InferAsync(new StatelessInferenceRequest("q")); }
        catch (InvalidOperationException) { threw = true; }
        checks.Check(threw, "会话释放注销后拒绝残留路由");
    }

    private sealed class AsyncScriptHost(IStatelessInference inference) : IAsyncScriptServices
    {
        public string? Read(string name) => null;
        public void Emit(string topic, string json) { }
        public async Task<string> InferAsync(string task, string? contextJson, string? schemaJson, CancellationToken ct)
        {
            var views = string.IsNullOrEmpty(contextJson) ? null : new[] { new InferenceView("script-slice", contextJson) };
            var res = await inference.InferAsync(new StatelessInferenceRequest(task, views, schemaJson), ct).ConfigureAwait(false);
            return res.Success ? (res.Text ?? "") : throw new InvalidOperationException(res.Error ?? "infer failed");
        }
    }

    private static async Task TestScriptingCodeWrapsLlmAsync(Checks checks)
    {
        var client = new RecordingClient((req, _) =>
        {
            var task = req.Messages[^1].Content;
            var hit = req.Messages.Any(m => m.Content.Contains("FATAL", StringComparison.Ordinal));
            return PureModelResponse.FromText(hit ? "{\"severity\":\"critical\"}" : "{\"severity\":\"ok\"}");
        });
        var runner = new StatelessInferenceRunner(() => client, () => "m-mini");
        var services = new AsyncScriptHost(runner);
        var runtime = new ScriptRuntime();

        // JS 沙箱循环切分数据并在命中 critical 时早停（Code wraps LLM！）
        var jsTool = new ScriptTool(
            "rlm_js_probe",
            "JS 控制流编排子推理并早停",
            JsonDocument.Parse("{}").RootElement,
            "js",
            """
            const chunks = args.chunks;
            const schema = JSON.stringify({type:"object",properties:{severity:{type:"string"}},required:["severity"]});
            let calls = 0;
            for (let i = 0; i < chunks.length; i++) {
              calls++;
              const r = JSON.parse(infer("classify", chunks[i], schema));
              if (r.severity === "critical") {
                return { foundAt: i, calls: calls, severity: r.severity };
              }
            }
            return { foundAt: -1, calls: calls };
            """);

        var jsOut = await runtime.RunAsync(jsTool, """{"chunks":["info ok","FATAL crash","info tail"]}""", services, CancellationToken.None);
        using (var doc = JsonDocument.Parse(jsOut))
        {
            checks.Equal(1, doc.RootElement.GetProperty("foundAt").GetInt32(), "JS 脚本沙箱编排子推理命中第 2 片");
            checks.Equal(2, doc.RootElement.GetProperty("calls").GetInt32(), "JS 脚本命中后早停，跳过第 3 片子推理");
        }

        // Lua 沙箱同样支持 infer(...)
        var luaTool = new ScriptTool(
            "rlm_lua_probe",
            "Lua 控制流调用子推理",
            JsonDocument.Parse("{}").RootElement,
            "lua",
            """
            local raw = infer("classify", args.slice, '{"type":"object","required":["severity"]}')
            return raw
            """);
        var luaOut = await runtime.RunAsync(luaTool, """{"slice":"FATAL lua"}""", services, CancellationToken.None);
        using (var doc = JsonDocument.Parse(luaOut))
        {
            checks.Equal("critical", doc.RootElement.GetProperty("severity").GetString(), "Lua 沙箱直接反调 infer 返回结构化 JSON");
        }
    }

    private sealed class CaptureAnthropicHandler : System.Net.Http.HttpMessageHandler
    {
        public string? CapturedBody { get; private set; }
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(
                    """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":2}}""",
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private static async Task TestAnthropicCacheBreakpointAndNetworkGateAsync(Checks checks)
    {
        var captured = new List<PureModelRequest>();
        var client = new RecordingClient((req, _) =>
        {
            captured.Add(req);
            return PureModelResponse.FromText("ok");
        });
        var runner = new StatelessInferenceRunner(() => client, () => "claude-sonnet-4-6");
        var res = await runner.InferAsync(new StatelessInferenceRequest(
            "summarize",
            [new InferenceView("doc", "large stable prefix content")]));
        checks.Check(res.Success, "带视图的无状态推理成功");
        checks.Check(captured.Count == 1 && captured[0].Messages[1].CacheBreakpoint, "Message[1]（Views+Schema）标记 CacheBreakpoint=true");
        checks.Check(!captured[0].Messages[2].CacheBreakpoint, "Message[2]（Task）不标记 CacheBreakpoint");

        using var handler = new CaptureAnthropicHandler();
        using var http = new System.Net.Http.HttpClient(handler);
        var anthropic = new AnthropicMessagesModelClient("https://api.anthropic.com", "sk-test", "claude-sonnet-4-6", http);
        _ = await anthropic.GenerateAsync(captured[0]);
        checks.Check(!string.IsNullOrWhiteSpace(handler.CapturedBody), "Anthropic 客户端成功序列化请求体");
        using var bodyDoc = JsonDocument.Parse(handler.CapturedBody!);
        var firstTurnContent = bodyDoc.RootElement.GetProperty("messages")[0].GetProperty("content");
        checks.Equal(2, firstTurnContent.GetArrayLength(), "Anthropic 合并同角色用户消息为 2 个内容块");
        checks.Check(firstTurnContent[0].TryGetProperty("cache_control", out var cc) &&
                     cc.GetProperty("type").GetString() == "ephemeral",
            "Anthropic 为 Views+Schema 块写入显式 block-level cache_control=ephemeral 断点");
        checks.Check(!firstTurnContent[1].TryGetProperty("cache_control", out _),
            "Anthropic 不在易变的 Task 块重复写入块级 cache_control");

        // 禁网策略（缺少 ToolEffect.Network）必须拦截无状态子推理
        var offlineClient = new RecordingClient((_, _) => PureModelResponse.FromText("should-not-run"));
        var offlineHost = new KernelHost("offline-test", Path.GetTempPath(), Allowed: ToolEffect.Read);
        var offlineEngine = new PureCSharpAgentEngine(modelClient: offlineClient) { Host = offlineHost };
        var denied = await offlineEngine.StatelessInference.InferAsync(new StatelessInferenceRequest("ping"));
        checks.Check(!denied.Success && denied.Error is not null && denied.Error.Contains("Network", StringComparison.Ordinal),
            "缺少 ToolEffect.Network 权限时拒绝无状态子推理");
        checks.Equal(0, offlineClient.CallCount, "被 ToolEffect.Network 门控拒绝时绝不触达模型客户端");
    }

    private static async Task TestEnhancedSchemaValidationAsync(Checks checks)
    {
        var schemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["tag", "score", "note", "kind"],
          "properties": {
            "tag": { "type": "string", "minLength": 2, "maxLength": 8 },
            "score": { "type": "number", "minimum": 0, "maximum": 100 },
            "note": { "type": ["string", "null"] },
            "kind": { "enum": [1, {"a": 1, "b": 2}] },
            "items": { "type": "array", "minItems": 1, "items": { "oneOf": [{"type":"integer"}, {"type":"string"}] } }
          }
        }
        """;
        async Task<bool> CheckOutputAsync(string raw)
        {
            var c = new RecordingClient((_, _) => PureModelResponse.FromText(raw));
            var r = new StatelessInferenceRunner(() => c, () => "m-schema");
            var res = await r.InferAsync(new StatelessInferenceRequest(
                "validate", OutputJsonSchema: schemaJson, MaxSchemaRepairAttempts: 0));
            return res.Success;
        }

        checks.Check(await CheckOutputAsync("""{"tag":"ok","score":99.5,"note":null,"kind":1.0,"items":[1,"x"]}"""),
            "增强 Schema 支持联合类型、enum 数值等价（1.0==1）、范围与 oneOf");
        checks.Check(await CheckOutputAsync("""{"tag":"ok","score":0,"note":"hi","kind":{"b":2,"a":1}}"""),
            "增强 Schema 支持对象 enum 键序无关语义等价");
        checks.Check(!await CheckOutputAsync("""{"tag":"ok","score":10,"note":null,"kind":1,"extra":true}"""),
            "additionalProperties=false 拒绝未声明字段");
        checks.Check(!await CheckOutputAsync("""{"tag":"a","score":10,"note":null,"kind":1}"""),
            "minLength 拒绝过短字符串");
        checks.Check(!await CheckOutputAsync("""{"tag":"ok","score":101,"note":null,"kind":1}"""),
            "maximum 拒绝越界数值");
        checks.Check(!await CheckOutputAsync("""{"tag":"ok","score":10,"note":123,"kind":1}"""),
            "联合类型 [string, null] 拒绝数值");
    }

    private sealed class YieldingThreadSwitchScriptHost : IAsyncScriptServices
    {
        public string? Read(string name) => null;
        public void Emit(string topic, string json) { }
        public async Task<string> InferAsync(string task, string? contextJson, string? schemaJson, CancellationToken ct)
        {
            await Task.Delay(5, ct).ConfigureAwait(false);
            return """{"ok":true}""";
        }
    }

    private static async Task TestLuaThreadSwitchBudgetAndScriptCatalogContractAsync(Checks checks)
    {
        // 1) Lua 跨 await 切线程后不误触发 8 MiB 内存预算错误
        var runtime = new ScriptRuntime(new ScriptLimits(Statements: 10_000, Depth: 32, AllocatedBytes: 8_388_608));
        var luaMultiHop = new ScriptTool(
            "lua_hops", "多次跨线程 infer", JsonDocument.Parse("{}").RootElement, "lua",
            """
            local n = 0
            for i = 1, 5 do
              local r = infer("hop-" .. i, "ctx")
              if r ~= nil then n = n + 1 end
            end
            return n
            """);
        var hopsOut = await runtime.RunAsync(luaMultiHop, "{}", new YieldingThreadSwitchScriptHost(), CancellationToken.None);
        checks.Equal("5", hopsOut, "Lua 跨 await 切线程 5 次 infer 不因线程漂移误爆内存预算");

        // 2) ScriptCatalog 显式 requires: ["inference"] 契约门控
        var tempRoot = Path.Combine(Path.GetTempPath(), "fumo-script-inf-" + Guid.NewGuid().ToString("N")[..8]);
        var projDir = Directory.CreateDirectory(Path.Combine(tempRoot, "proj")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(tempRoot, "data")).FullName;
        try
        {
            var log = new KernelEventLog();
            var perms = new KernelPermissions(ApprovalLevel.Full);
            var authority = new ModelAuthority(() => ModelGrant.SessionScripts, ModelGrant.All);
            var client = new RecordingClient((req, _) => PureModelResponse.FromText("""{"verdict":"pass"}"""));
            var runner = new StatelessInferenceRunner(() => client, () => "m-script");

            await using var catalog = new ScriptCatalog(projDir, dataDir, authority, log, () => perms)
            {
                StatelessInferenceProvider = () => runner,
            };
            var toolCap = catalog.Tool();

            // 未声明 requires/optional: ["inference"] 的脚本禁止调用 infer
            var undeclaredRes = await toolCap.Execute(new PureToolCall("s1", "script", JsonSerializer.Serialize(new
            {
                action = "test",
                tool = new
                {
                    name = "no_inf_decl",
                    description = "未声明 inference 的脚本",
                    language = "js",
                    source = "return infer('hi');"
                }
            })), CancellationToken.None);
            checks.Check(!undeclaredRes.Success, "未在 requires/optional 中声明 inference 时脚本无法调用 infer(...)");

            // 显式声明 requires: ["inference"] 的脚本在 test + mount + call 链路中畅通无阻
            var declaredTool = new
            {
                name = "with_inf_decl",
                description = "显式声明 inference 的脚本",
                language = "js",
                requires = new[] { "inference" },
                source = "return infer('classify', args.text, '{\"type\":\"object\",\"required\":[\"verdict\"]}');"
            };
            var mountRes = await toolCap.Execute(new PureToolCall("s2", "script", JsonSerializer.Serialize(new
            {
                action = "mount",
                tool = declaredTool,
                sample = new { text = "sample-line" }
            })), CancellationToken.None);
            checks.Check(mountRes.Success, "显式声明 requires:['inference'] 的脚本成功通过试跑并挂载：" + mountRes.Content);

            var callRes = await toolCap.Execute(new PureToolCall("s3", "script", JsonSerializer.Serialize(new
            {
                action = "call",
                name = "with_inf_decl",
                arguments = new { text = "real-input" }
            })), CancellationToken.None);
            checks.Check(callRes.Success && callRes.Content.Contains("pass", StringComparison.Ordinal),
                "挂载后的 inference 脚本成功经 script(call) 反调无状态推理：" + callRes.Content);
            checks.Check(client.CallCount >= 2, "test 与 call 各触发一次真实无状态子推理");

            // 未配置 StatelessInferenceProvider 时 requires:["inference"] 显式拒绝
            await using var noProviderCatalog = new ScriptCatalog(projDir, dataDir, authority, new KernelEventLog(), () => perms);
            var missingRes = await noProviderCatalog.Tool().Execute(new PureToolCall("s4", "script", JsonSerializer.Serialize(new
            {
                action = "test",
                tool = declaredTool,
                sample = new { text = "x" }
            })), CancellationToken.None);
            checks.Check(!missingRes.Success && missingRes.Content.Contains("inference", StringComparison.OrdinalIgnoreCase),
                "会话未提供无状态推理通道时，requires:['inference'] 明确拒绝");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task TestNativeSessionFactoryModelOverrideAndLockGuardAsync(Checks checks)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fumo-nsf-inf-" + Guid.NewGuid().ToString("N")[..8]);
        var projDir = Directory.CreateDirectory(Path.Combine(tempRoot, "proj")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(tempRoot, "data")).FullName;
        try
        {
            var settings = new AppSettingsStore(new AppDataLayout(dataDir));
            settings.Update(s => s with
            {
                Endpoint = new CompatibleEndpoint("test", "http://127.0.0.1:9999/v1", "root-model", "TEST_KEY", Api: "openai-completions")
            });
            var client = new RecordingClient((req, _) => PureModelResponse.FromText("ok:" + req.ModelId));

            // 1) AllowModelOverride = false 禁止子推理切换模型
            var hostNoOverride = new KernelHost("s-no-override", projDir)
            {
                Dispatch = DispatchPolicy.Default with { AllowModelOverride = false },
            };
            await using (var chat1 = (NativeCSharpChatSession)NativeSessionFactory.CreateBound(
                settings, "s-no-override", projDir, null,
                host: hostNoOverride, modelClientOverride: client))
            {
                var inf1 = chat1.StatelessInference!;
                var sameRes = await inf1.InferAsync(new StatelessInferenceRequest("same", ModelId: "root-model"));
                checks.Check(sameRes.Success, "AllowModelOverride=false 时允许同模型无状态子推理");

                var otherRes = await inf1.InferAsync(new StatelessInferenceRequest("other", ModelId: "other-model"));
                checks.Check(!otherRes.Success && otherRes.Error?.Contains("不在当前会话允许", StringComparison.Ordinal) == true,
                    "AllowModelOverride=false 时拒绝跨模型无状态子推理：" + otherRes.Error);
            }

            // 2) AgentPolicyField.DefaultModel 锁定时禁止子推理切换模型
            var lockedAgent = new AgentIdentity("s-locked-model")
            {
                Permissions = new AgentPermissions
                {
                    Locks = new AgentPolicyLocks { Fields = AgentPolicyField.DefaultModel },
                }
            };
            var hostLocked = new KernelHost("s-locked-model", projDir) { Agent = lockedAgent };
            await using (var chat2 = (NativeCSharpChatSession)NativeSessionFactory.CreateBound(
                settings, "s-locked-model", projDir, null,
                host: hostLocked, modelClientOverride: client))
            {
                var inf2 = chat2.StatelessInference!;
                var sameRes = await inf2.InferAsync(new StatelessInferenceRequest("same", ModelId: "root-model"));
                checks.Check(sameRes.Success, "DefaultModel 锁定时允许同模型无状态子推理");

                var otherRes = await inf2.InferAsync(new StatelessInferenceRequest("other", ModelId: "other-model"));
                checks.Check(!otherRes.Success, "DefaultModel 锁定时拒绝跨模型无状态子推理：" + otherRes.Error);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
