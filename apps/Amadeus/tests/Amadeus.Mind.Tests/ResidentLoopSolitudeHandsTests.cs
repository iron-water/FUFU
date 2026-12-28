using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class ResidentLoopSolitudeHandsTests
{
    [Fact]
    public async Task Interrupt_CutsStreamingSpeechPersistsSpokenPartialAndContinues()
    {
        var sink = new RecordingOutputSink
        {
            InterruptResolver = (_, streamedSpoken) => "<say>已经说出</say>",
        };
        var enteredStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round = 0;

        var model = new ScriptedModelClient(async (req, cb, ct) =>
        {
            var n = Interlocked.Increment(ref round);
            if (n == 1)
            {
                cb?.OnTextDelta?.Invoke("内心：组织语言\n<say>已经说出");
                cb?.OnTextDelta?.Invoke("还没来得及播完的尾巴");
                enteredStream.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return PureModelResponse.FromText("<say>行，先按你刚才打断的说。</say>");
        });

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            OutputSink = sink,
        });

        var turnTask = mind.ConverseAsync(new IncomingMessage("u1", "human", "给我讲讲这个原理"));
        await enteredStream.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 人类中途插话：立即走 InboundDelivery.Interrupt 打断
        mind.EnqueueMessage(new IncomingMessage("u2", "human", "停一下，先回答另一个问题", Delivery: InboundDelivery.Interrupt));
        var result = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.WasInterrupted);
        Assert.Equal("行，先按你刚才打断的说。", result.SpokenText);
        Assert.Equal(2, model.Requests.Count);
        // 第二轮模型看到：她刚才说出口的半句（Interrupted=true）+ 用户的插话原话
        var secondReq = model.Requests[1].Messages;
        Assert.Contains(secondReq, m => m is { Role: PureAgentRole.Assistant, Content: "<say>已经说出</say>", Interrupted: true });
        Assert.Equal("停一下，先回答另一个问题", secondReq.Last().Content);
    }

    [Fact]
    public async Task Hands_HaveNoPersona_RunConcurrently_AndKeepMultiStepToolsOutOfConversation()
    {
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeHands = 0;
        var maxObservedParallel = 0;

        var handModel = new ScriptedModelClient(async (req, _, _) =>
        {
            // 手绝不能看到人设
            Assert.DoesNotContain(req.Messages, m => m.Content.Contains("你是 Amadeus"));

            if (req.Messages.Last().Role == PureAgentRole.User)
            {
                var cur = Interlocked.Increment(ref activeHands);
                int prev;
                do { prev = maxObservedParallel; } while (cur > prev && Interlocked.CompareExchange(ref maxObservedParallel, cur, prev) != prev);
                if (cur >= 2) bothEntered.TrySetResult();
                await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                try
                {
                    return PureModelResponse.FromToolCalls([new("h1", "echo_tool", """{"msg":"step1"}""")]);
                }
                finally
                {
                    Interlocked.Decrement(ref activeHands);
                }
            }
            return PureModelResponse.FromText($"手已完成：{req.Messages.Last().Content}");
        });

        var mainCall = 0;
        var mainModel = new ScriptedModelClient((req, _, _) =>
        {
            if (++mainCall == 1)
            {
                return Task.FromResult(PureModelResponse.FromToolCalls(
                [
                    new("d1", "dispatch_hand", """{"task":"检查日志 A"}"""),
                    new("d2", "dispatch_hand", """{"task":"检查日志 B"}"""),
                ]));
            }
            return Task.FromResult(PureModelResponse.FromText("<say>两件事都查完了。</say>"));
        });

        var echoDef = new PureToolDefinition("echo_tool", "测试工具", """{"type":"object"}""");
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = mainModel,
            HandModelClient = handModel,
            HandToolDispatcherFactory = () => new EchoDispatcher(),
            HandToolDefinitionsProvider = () => [echoDef],
            MaxConcurrentHands = 4,
        });

        var turn = await mind.ConverseAsync(new IncomingMessage("m1", "human", "同时帮我查两份日志"));
        Assert.Equal("两件事都查完了。", turn.SpokenText);
        Assert.True(maxObservedParallel >= 2, $"预期至少 2 只手并行执行，实际峰值={maxObservedParallel}");

        // 主对话历史中不含手内部的 echo_tool 中间步骤
        Assert.DoesNotContain(mind.Engine.GetState().History!, m => m.ToolCalls?.Any(c => c.Name == "echo_tool") == true);
        Assert.Equal(2, mind.Events.Read().Count(e => e.Kind == HandRunner.EventKind));
    }

    [Fact]
    public async Task Solitude_UsesSmallContext_LogsActivity_RespectsAlarmBounds_AndHandsSpeechToConversation()
    {
        var dir = TestPaths.CreateTempDir("solitude");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 22, 0, 0, TimeSpan.FromHours(8)));

            var mainModel = new ScriptedModelClient((req, _, _) =>
            {
                var last = req.Messages.LastOrDefault()?.Content ?? "";
                if (last.Contains("独处时看了", StringComparison.Ordinal))
                    return Task.FromResult(PureModelResponse.FromText("<say>下午看了篇有意思的文章，发你瞅瞅。</say>"));
                return Task.FromResult(PureModelResponse.FromText("<say>好。</say>"));
            });

            var solitudeCall = 0;
            var solitudeModel = new ScriptedModelClient((req, _, _) =>
            {
                solitudeCall++;
                // 独处用小上下文：不得包含主对话里的历史台词
                Assert.DoesNotContain(req.Messages, m => m.Content.Contains("主对话私有闲聊句子"));
                if (solitudeCall == 1)
                {
                    // 先测试超界闹钟被 Bounded 锁拒绝，再设置合法闹钟 25 分钟
                    return Task.FromResult(PureModelResponse.FromToolCalls(
                    [
                        new("a1", "set_alarm", """{"minutes":1}"""),
                        new("a2", "set_alarm", """{"minutes":25,"reason":"想晚点再醒"}"""),
                    ]));
                }
                return Task.FromResult(PureModelResponse.FromText("文章里这个想法挺巧妙。\n<say>下午读了篇文章想分享给你</say>"));
            });

            using var mind = new AmadeusMind(new MindOptions
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = mainModel,
                SolitudeModelClient = solitudeModel,
                EventLogPath = logPath,
                Clock = clock,
                AlarmBounds = new AlarmBounds(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(10)),
            });

            Assert.Equal(PermissionLockState.Bounded, mind.Alarm.LockRecord.State);

            // 先有一段主对话
            await mind.ConverseAsync(new IncomingMessage("c1", "human", "主对话私有闲聊句子"));
            clock.Advance(TimeSpan.FromHours(9));

            var article = new ExternalMaterial("article", "关于记忆衰减的论文", "反复总结会让记忆失真。", clock.Now, "art-1");
            var (solResult, convResult) = await mind.RunSolitudeOnceAsync(explicitMaterial: article);

            // 超界 set_alarm(1) 被拒绝，合法 set_alarm(25) 生效
            Assert.Equal(TimeSpan.FromMinutes(25), solResult.NextAlarmInterval);
            Assert.Equal(TimeSpan.FromMinutes(25), mind.Alarm.CurrentInterval);
            // 独处有话想说 -> 已转交对话通道
            Assert.NotNull(solResult.MessageToHuman);
            Assert.NotNull(convResult);
            Assert.Equal("下午看了篇有意思的文章，发你瞅瞅。", convResult!.SpokenText);
            // 独处结果写入主日志并可被搜索索引找到
            Assert.Contains(mind.Events.Read(), e => e.Kind == SolitudeRunner.EventKind && e.Detail!.Contains("关于记忆衰减的论文"));
            Assert.NotEmpty(mind.SearchIndex.Search(new MemorySearchQuery(Text: "记忆衰减", Kind: SolitudeRunner.EventKind)));
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task ResidentLoop_PrioritizesIncomingMessagesDueRemindersAndAlarm_WithSingleConsciousnessAndPlugins()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.FromHours(8)));
        var concurrencyCount = 0;
        var maxConcurrency = 0;

        var model = new ScriptedModelClient(async (req, _, _) =>
        {
            var c = Interlocked.Increment(ref concurrencyCount);
            if (c > maxConcurrency) maxConcurrency = c;
            await Task.Delay(5);
            Interlocked.Decrement(ref concurrencyCount);
            var last = req.Messages.LastOrDefault()?.Content ?? "";
            if (last.Contains("写一份简短交接", StringComparison.Ordinal))
                return PureModelResponse.FromText("交接记录");
            return PureModelResponse.FromText("<say>嗯。</say>");
        });

        var plugin = new RecordingPlugin();
        var faultyPlugin = new FaultyPlugin();

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            AlarmBounds = new AlarmBounds(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(10)),
            Plugins = [plugin, faultyPlugin],
        });

        // 预设一条 5 分钟后到期的惦记
        mind.Notes.Add(mind.Events, "问面试结果", when: clock.Now.AddMinutes(5).ToString("O"), now: clock.Now);

        var firstConversation = new TaskCompletionSource<MindTurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reminderSolitude = new TaskCompletionSource<SolitudeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var alarmSolitude = new TaskCompletionSource<SolitudeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var solitudeCount = 0;

        mind.TurnCompleted += t => firstConversation.TrySetResult(t);
        mind.SolitudeCompleted += s =>
        {
            var n = Interlocked.Increment(ref solitudeCount);
            if (n == 1) reminderSolitude.TrySetResult(s);
            else if (n == 2) alarmSolitude.TrySetResult(s);
        };

        using var cts = new CancellationTokenSource();
        var loopTask = mind.RunResidentLoopAsync(cts.Token);
        try
        {
            // 1. 来信立即唤醒对话（含插件开口前锚定、开口后回调、故障插件隔离）
            mind.EnqueueMessage(new IncomingMessage("im-1", "friend", "早上好", InboundAuthority.Human, IsPrimaryHuman: false));
            var conv = await firstConversation.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("嗯。", conv.SpokenText);
            // 非主人类来信经 LabelInbound 封装为「他人来信」
            Assert.Contains(model.Requests[0].Messages, m => m.Content.Contains("[他人来信]") && m.Content.Contains("\"From\":\"friend\""));
            // 开口前插件锚定进入 OriginKernelNote
            Assert.Contains(model.Requests[0].Messages, m => PromptSectionEngine.IsKernelNote(m) && m.Content.Contains("[插件锚定]"));
            Assert.Equal(1, plugin.AfterSpeakCalls);
            Assert.Contains(mind.Events.Read(), e => e.Kind == "plugin-error");

            // 2. 等待主循环进入空闲等待后推进 5 分钟 -> 到期的惦记触发独处
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(5));
            var remSol = await reminderSolitude.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("reminder", remSol.Material.Source);
            Assert.Contains("问面试结果", remSol.Material.Content);

            // 3. 等待主循环回到空闲等待后再推进 10 分钟 -> 闹钟触发独处（由插件 OnSolitudeAsync 提供兴趣材料）
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(10));
            var almSol = await alarmSolitude.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("plugin-feed", almSol.Material.Source);
        }
        finally
        {
            cts.Cancel();
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }

        // 换代前后插件钩子验证
        await mind.SwitchGenerationAsync("night", keepRecentTurns: false);
        Assert.Equal(1, plugin.BeforeGenCalls);
        Assert.Equal(1, plugin.AfterGenCalls);
        // 单一意识不变量：对话与独处从未并发
        Assert.Equal(1, maxConcurrency);
    }

    private sealed class EchoDispatcher : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, $"echo:{call.ArgumentsJson}"));
    }

    private sealed class RecordingPlugin : IMindPlugin
    {
        public string Id => "recording";
        public int BeforeGenCalls { get; private set; }
        public int AfterGenCalls { get; private set; }
        public int AfterSpeakCalls { get; private set; }

        public ValueTask OnBeforeGenerationSwitchAsync(GenerationSwitchContext context, CancellationToken ct = default)
        {
            BeforeGenCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnAfterGenerationSwitchAsync(GenerationSwitchContext context, CancellationToken ct = default)
        {
            AfterGenCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> OnBeforeSpeakAsync(BeforeSpeakContext context, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>("[插件锚定] 保持自然语气");

        public ValueTask OnAfterSpeakAsync(AfterSpeakContext context, CancellationToken ct = default)
        {
            AfterSpeakCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<ExternalMaterial?> OnSolitudeAsync(SolitudeHookContext context, CancellationToken ct = default) =>
            ValueTask.FromResult<ExternalMaterial?>(new ExternalMaterial("plugin-feed", "新动态", "有一篇系统编程博客更新了。", context.Timestamp));
    }

    private sealed class FaultyPlugin : IMindPlugin
    {
        public string Id => "faulty";
        public ValueTask<string?> OnBeforeSpeakAsync(BeforeSpeakContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("plugin crash");
    }
}
