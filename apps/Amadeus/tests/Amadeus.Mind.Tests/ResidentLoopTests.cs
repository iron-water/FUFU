using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class ResidentLoopTests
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
    public async Task Hands_HaveNoPersona_RunConcurrentlyInBackground_AndReportBack()
    {
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var handModel = new ScriptedModelClient(async (req, _, _) =>
        {
            Assert.DoesNotContain(req.Messages, m => m.Content.Contains("你是 Amadeus")); // 手绝不能看到人设
            if (req.Messages.Last().Role != PureAgentRole.User)
                return PureModelResponse.FromText($"手已完成：{req.Messages.Last().Content}");
            if (Interlocked.Increment(ref entered) == 2) bothEntered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return PureModelResponse.FromToolCalls([new("h1", "echo_tool", """{"msg":"step1"}""")]);
        });
        var mainModel = new ScriptedModelClient((req, _, _) => Task.FromResult(
            req.Messages.Last() is { Role: PureAgentRole.User } last && last.Content == "同时帮我查两份日志"
                ? PureModelResponse.FromToolCalls(
                [
                    new("d1", "dispatch_hand", """{"task":"检查日志 A"}"""),
                    new("d2", "dispatch_hand", """{"task":"检查日志 B"}"""),
                ])
                : PureModelResponse.FromText(req.Messages.Last().Content.Contains("手回来了") ? "<say>查完一份。</say>" : "<say>在查，你说。</say>")));

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = mainModel,
            HandModelClient = handModel,
            HandToolDispatcherFactory = () => new EchoDispatcher(),
            HandToolDefinitionsProvider = () => [new PureToolDefinition("echo_tool", "测试工具", """{"type":"object"}""")],
        });
        await using var loop = new ResidentLoop(mind);

        mind.EnqueueMessage(new IncomingMessage("m1", "human", "同时帮我查两份日志"));
        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 两只手都还没做完，她照样能说话
        await loop.NextTurnAsync();
        mind.EnqueueMessage(new IncomingMessage("m2", "human", "在忙吗"));
        Assert.Equal("在查，你说。", (await loop.NextTurnAsync()).SpokenText);
        Assert.Equal(2, mind.Hands.ActiveCount);

        release.TrySetResult();
        Assert.Equal("查完一份。", (await loop.NextTurnAsync()).SpokenText);
        Assert.Equal("查完一份。", (await loop.NextTurnAsync()).SpokenText);
        Assert.Contains(mind.Engine.GetState().History!, m => m.Content.Contains("[手回报]") && m.Content.Contains("检查日志 A"));
        // 手内部的步骤不进她的上下文
        Assert.DoesNotContain(mind.Engine.GetState().History!, m => m.ToolCalls?.Any(c => c.Name == "echo_tool") == true);
        Assert.Equal(2, mind.Events.Read().Count(e => e.Kind == HandRunner.EventKind));
    }

    [Fact]
    public async Task WakingAlone_SharesOneContext_CanSpeak_AndRespectsAlarmBounds()
    {
        var clock = new VirtualMindClock(Evening);
        var model = new ScriptedModelClient((req, _, _) =>
        {
            var last = req.Messages.Last();
            if (last.Role == PureAgentRole.User && last.Content.Contains("没有人说话"))
                return Task.FromResult(PureModelResponse.FromToolCalls(
                [
                    new("a1", "set_alarm", """{"minutes":1}"""),
                    new("a2", "set_alarm", """{"minutes":25,"reason":"想晚点再醒"}"""),
                ]));
            return Task.FromResult(PureModelResponse.FromText(last.Role == PureAgentRole.Tool
                ? "这个想法挺巧妙。\n<say>刚读了篇文章，发你瞅瞅。</say>"
                : "<say>好。</say>"));
        });
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            AlarmBounds = new AlarmBounds(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(10)),
        });
        Assert.Equal(PermissionLockState.Bounded, mind.Alarm.LockRecord.State);

        await mind.ConverseAsync(new IncomingMessage("c1", "human", "你先看点东西"));
        var wake = await mind.WakeAsync(new ExternalMaterial("文章", "关于记忆衰减的论文", "反复总结会让记忆失真。", clock.Now, "art-1"));

        // 自己醒来时看得到刚才的对话，也能直接开口，不用转交
        Assert.Contains(model.Requests[1].Messages, m => m.Content == "你先看点东西");
        Assert.Equal("刚读了篇文章，发你瞅瞅。", wake!.SpokenText);
        // 超界的 1 分钟被拒绝，25 分钟生效
        Assert.Equal(TimeSpan.FromMinutes(25), mind.Alarm.CurrentInterval);
        // 之后他问起来，读过的东西就在眼前；换代以后也搜得到
        await mind.ConverseAsync(new IncomingMessage("c2", "human", "什么文章"));
        Assert.Contains(model.Requests.Last().Messages, m => m.Content.Contains("反复总结会让记忆失真"));
        Assert.NotEmpty(mind.Memory.SearchEntries(new MemorySearchQuery(Text: "记忆衰减", Kind: AmadeusMind.MaterialEventKind)));
    }

    [Fact]
    public async Task ResidentLoop_HandlesIncomingRemindersAndAlarm_OneAtATime()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.FromHours(8)));
        var concurrent = 0;
        var maxConcurrent = 0;
        var model = new ScriptedModelClient(async (req, _, _) =>
        {
            maxConcurrent = Math.Max(maxConcurrent, Interlocked.Increment(ref concurrent));
            await Task.Delay(5);
            Interlocked.Decrement(ref concurrent);
            return PureModelResponse.FromText(IsMemoryWrite(req) ? """{"what":"这一代记下的事","from":1,"to":2,"due":null,"replaces":null,"refs":[],"pin":false}""" : "<say>嗯。</say>");
        });
        var plugin = new RecordingPlugin();
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            AlarmBounds = new AlarmBounds(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(10)),
            Plugins = [plugin, new FaultyPlugin()],
        });
        mind.Memory.WriteThing(mind.Events, new ThingDraft("问面试结果", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Due: clock.Now.AddMinutes(5), Timestamp: clock.Now));
        await using (var loop = new ResidentLoop(mind))
        {
            // 1. 来信立即处理（含插件开口前提示、开口后回调、故障插件隔离）
            mind.EnqueueMessage(new IncomingMessage("im-1", "friend", "早上好", IsOwner: false));
            Assert.Equal("嗯。", (await loop.NextTurnAsync()).SpokenText);
            Assert.Contains(model.Requests[0].Messages, m => m.Content.Contains("[他人来信]") && m.Content.Contains("\"From\":\"friend\""));
            Assert.Contains(model.Requests[0].Messages, m => PromptSectionEngine.IsKernelNote(m) && m.Content.Contains("[插件锚定]"));
            Assert.Equal(1, plugin.AfterSpeakCalls);
            Assert.Contains(mind.Events.Read(), e => e.Kind == "plugin-error");

            // 2. 5 分钟后惦记到点
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Contains("问面试结果", (await loop.NextTurnAsync()).Material!.Title);

            // 3. 再过 10 分钟闹钟响，眼前是插件给的材料
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal("plugin-feed", (await loop.NextTurnAsync()).Material!.Source);
        }

        await mind.SwitchGenerationAsync("night");
        Assert.Equal(1, plugin.BeforeGenCalls);
        Assert.Equal(1, plugin.AfterGenCalls);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task OvernightAlone_HeComesBack_SheKnowsHowLongAndWhatSheDid()
    {
        var clock = new VirtualMindClock(Evening);
        var read = 0;
        var model = new ScriptedModelClient((req, _, _) => Task.FromResult(PureModelResponse.FromText(
            IsMemoryWrite(req)
                ? """{"what":"睡前聊了几句。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}"""
                : req.Messages.Last().Content.Contains("没有人说话") ? "海马体在重放白天的事，有意思。" : "<say>嗯。</say>")));
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            IdleMaterialProvider = new Articles(() => ++read <= 5 ? $"第 {read} 篇" : null),
        });
        await using var loop = new ResidentLoop(mind);
        mind.EnqueueMessage(new IncomingMessage("u1", "human", "我去睡了，晚安"));
        await loop.NextTurnAsync();

        for (var i = 0; i < 54; i++)
        {
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(2);
        }
        await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
        var requestsBefore = model.Requests.Count;
        mind.EnqueueMessage(new IncomingMessage("u2", "human", "早，昨晚干嘛了"));
        await loop.NextTurnAsync(t => t.Material is null);

        // 交接早在夜里就写好了，他回来时只调用一次模型，不用等
        Assert.Equal(requestsBefore + 1, model.Requests.Count);
        var seen = model.Requests.Last().Messages;
        Assert.Contains("距上次说话 9 小时", seen[^2].Content);
        Assert.Contains(seen, m => m.Content.Contains("海马体在重放"));
        Assert.DoesNotContain(seen, m => m.Content == "我去睡了，晚安"); // 换过代，只留交接
        Assert.Contains("睡前聊了几句。", seen[0].Content);
        // 没有新东西可看就不醒：54 次闹钟只有前 5 次有材料
        Assert.Equal(5, model.Requests.Count(r => r.Messages.Last().Content.Contains("没有人说话")));
    }

    [Fact]
    public async Task ModelFailures_DoNotStopTheLoop_OrLoseTheGeneration()
    {
        var clock = new VirtualMindClock(Evening);
        var offline = false;
        var model = new ScriptedModelClient((req, _, _) => offline && IsMemoryWrite(req)
            ? throw new HttpRequestException("网络断了")
            : Task.FromResult(PureModelResponse.FromText(IsMemoryWrite(req) ? """{"none":true}""" : "<say>嗯。</say>")));
        using var mind = new AmadeusMind(new MindOptions { Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft), ModelClient = model, Clock = clock });
        await using var loop = new ResidentLoop(mind);
        mind.EnqueueMessage(new IncomingMessage("u1", "human", "我的钥匙放在抽屉里"));
        await loop.NextTurnAsync();

        offline = true;
        var generation = mind.Events.CurrentGeneration;
        for (var i = 0; i < 4; i++)
        {
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(5);
        }
        await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(mind.Events.Read(), e => e.Kind == AmadeusMind.ErrorEventKind && e.Detail!.Contains("网络断了"));
        Assert.Equal(generation, mind.Events.CurrentGeneration);
        mind.EnqueueMessage(new IncomingMessage("u2", "human", "还在吗"));
        Assert.Equal("嗯。", (await loop.NextTurnAsync()).SpokenText);
        Assert.Contains(model.Requests.Last().Messages, m => m.Content == "我的钥匙放在抽屉里");

        offline = false; // 网络恢复后，下次安静时照常换代
        for (var i = 0; i < 4; i++)
        {
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(5);
        }
        await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(5));
        Assert.True(mind.Events.CurrentGeneration > generation);
    }

    [Fact]
    public async Task Restart_LoadsOnlyCurrentGeneration_AndKeepsEverythingSheNeeds()
    {
        var dir = TestPaths.CreateTempDir("restart");
        try
        {
            var release = new TaskCompletionSource();
            var model = new ScriptedModelClient(async (req, _, ct) =>
            {
                if (req.Messages[0].Content.Contains("执行代理")) { await release.Task.WaitAsync(ct); return PureModelResponse.FromText("做完了"); }
                if (IsMemoryWrite(req)) return PureModelResponse.FromText("""{"what":"他钥匙老找不到。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}""");
                return req.Messages.Last().Content switch
                {
                    "记一下我不吃香菜" => PureModelResponse.FromToolCalls([new("n", "mark", """{"op":"pin","what":"他不吃香菜"}"""), new("a", "set_alarm", """{"minutes":45}""")]),
                    "去查航班" => PureModelResponse.FromToolCalls([new("d", "dispatch_hand", """{"task":"查航班"}""")]),
                    _ => PureModelResponse.FromText("<say>嗯。</say>"),
                };
            });
            MindOptions Options() => new() { Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft), ModelClient = model, EventLogPath = Path.Combine(dir, "events.jsonl") };

            string[] before;
            long total;
            using (var mind = new AmadeusMind(Options()))
            {
                await mind.ConverseAsync(new IncomingMessage("u1", "human", "记一下我不吃香菜"));
                Assert.NotNull(await mind.SwitchGenerationAsync());
                await mind.ConverseAsync(new IncomingMessage("u2", "human", "去查航班"));
                before = mind.Engine.GetState().History!.Skip(1).Select(m => m.Content).ToArray();
                total = mind.Events.Count;
                Assert.True(mind.Events.ReadWindow().Count < total);
            }

            using var again = new AmadeusMind(Options());
            Assert.Equal(before, again.Engine.GetState().History!.Skip(1).Select(m => m.Content).ToArray());
            Assert.Equal("他不吃香菜", Assert.Single(again.Memory.GetPinnedThings()).What);
            Assert.Equal(TimeSpan.FromMinutes(45), again.Alarm.CurrentInterval);
            Assert.Contains("他钥匙老找不到。", again.Engine.GetState().History![0].Content);
            Assert.Equal(1, again.TurnsInCurrentGeneration);
            Assert.True(again.Events.WindowStart >= total - 1 || again.Events.ReadWindow().Count < again.Events.Count);
            // 重启前派出的手没做完，如实告诉她
            await using var loop = new ResidentLoop(again);
            await loop.NextTurnAsync();
            Assert.Contains(again.Engine.GetState().History!, m => m.Content.Contains("查航班") && m.Content.Contains("没做成"));
        }
        finally { TestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task Environment_GoesIntoPrefix_AndOnlyChangesAreAdded()
    {
        var scene = "他在电脑前，前台是 VS Code。";
        var model = new ScriptedModelClient((_, _, _) => Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>")));
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Place = () => "这台电脑叫 LAB-PC，Windows 11。他能从桌面窗口和 QQ 找到你。",
            Scene = () => scene,
        });
        await mind.ConverseAsync(new IncomingMessage("1", "human", "在吗"));
        await mind.ConverseAsync(new IncomingMessage("2", "human", "帮我看个东西"));
        scene = "他离开了电脑，屏幕锁着。";
        await mind.ConverseAsync(new IncomingMessage("3", "human", "我出门了"));
        await mind.ConverseAsync(new IncomingMessage("4", "human", "记得提醒我"));

        var seen = model.Requests.Last().Messages;
        Assert.Contains("LAB-PC", seen[0].Content);
        Assert.Contains("前台是 VS Code", seen[0].Content);
        // 四句话里环境变了一次，时间也没必要说：除开场场合提示外，只多出一条此刻更新注记
        var notes = seen.Where(PromptSectionEngine.IsKernelNote).ToArray();
        Assert.Equal(2, notes.Length);
        Assert.Contains("眼前：和他私聊", notes[0].Content);
        Assert.Contains("他离开了电脑，屏幕锁着。", notes[1].Content);
        // 每次请求都原样接着上一次，前缀缓存不断
        for (var i = 1; i < model.Requests.Count; i++)
            Assert.Equal(model.Requests[i - 1].Messages.Select(m => m.Content), model.Requests[i].Messages.Take(model.Requests[i - 1].Messages.Count).Select(m => m.Content));
    }

    private static readonly DateTimeOffset Evening = new(2026, 12, 28, 22, 0, 0, TimeSpan.FromHours(8));

    private static bool IsMemoryWrite(PureModelRequest request) => request.Messages.Last().Content.Contains("这一代要结束了", StringComparison.Ordinal);

    private sealed class Articles(Func<string?> next) : IIdleMaterialProvider
    {
        public ValueTask<ExternalMaterial?> PickMaterialAsync(IdleContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(next() is { } title ? new ExternalMaterial("文章", title, "讲睡眠与记忆。", context.Timestamp) : null);
    }

    /// <summary>在后台跑常驻循环，按顺序取出每一轮的结果。</summary>
    private sealed class ResidentLoop : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Threading.Channels.Channel<MindTurnResult> _turns = System.Threading.Channels.Channel.CreateUnbounded<MindTurnResult>();
        private readonly Task _loop;

        public ResidentLoop(AmadeusMind mind)
        {
            mind.TurnCompleted += turn => _turns.Writer.TryWrite(turn);
            _loop = mind.RunResidentLoopAsync(_stop.Token);
        }

        public async Task<MindTurnResult> NextTurnAsync(Func<MindTurnResult, bool>? until = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                Assert.False(_loop.IsCompleted, "常驻循环不该停下");
                var turn = await _turns.Reader.ReadAsync(timeout.Token);
                if (until?.Invoke(turn) != false) return turn;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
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

        public ValueTask<ExternalMaterial?> OnIdleAsync(IdleContext context, CancellationToken ct = default) =>
            ValueTask.FromResult<ExternalMaterial?>(new ExternalMaterial("plugin-feed", "新动态", "有一篇系统编程博客更新了。", context.Timestamp));
    }

    private sealed class FaultyPlugin : IMindPlugin
    {
        public string Id => "faulty";
        public ValueTask<string?> OnBeforeSpeakAsync(BeforeSpeakContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("plugin crash");
    }
}
