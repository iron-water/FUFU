using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class MemoryAndGenerationTests
{
    private static bool IsMemoryWritePrompt(PureModelRequest req) =>
        req.Messages.LastOrDefault()?.Content.Contains("这一代要结束了", StringComparison.Ordinal) == true;

    [Fact]
    public async Task MarkTool_SupportsPinDueDoneLetGo_AndSurvivesRestartWithoutObservationRollback()
    {
        var dir = TestPaths.CreateTempDir("mark-tool");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.FromHours(8)));
            var callStep = 0;

            var model = new ScriptedModelClient((req, _, _) =>
            {
                callStep++;
                if (callStep == 1)
                {
                    return Task.FromResult(PureModelResponse.FromToolCalls(
                    [
                        new("c1", "mark", """{"op":"pin","what":"他不吃香菜"}"""),
                        new("c2", "mark", """{"op":"note","what":"明天晚上问面试结果","due":"2026-12-29T18:00:00+08:00"}"""),
                        new("c3", "mark", """{"op":"pin","what":"他养了一只猫"}"""),
                        new("c4", "mark", """{"op":"note","what":"买咖啡豆","due":"2026-12-29T10:00:00+08:00"}"""),
                        new("c5", "mark", """{"op":"note","what":"临时测试项"}"""),
                        new("c6", "mark", """{"op":"pin","what":"他喜欢半夜写代码"}"""),
                    ]));
                }
                if (callStep == 2)
                {
                    // 根据上一步返回的 #编号 标记完成、放下和改期
                    var toolMsgs = req.Messages.Where(m => m.Role == PureAgentRole.Tool).Select(m => m.Content).ToArray();
                    long ExtractId(int idx)
                    {
                        var text = toolMsgs[idx];
                        var hash = text.IndexOf('#');
                        var end = hash + 1;
                        while (end < text.Length && char.IsDigit(text[end])) end++;
                        return long.Parse(text[(hash + 1)..end]);
                    }
                    var idInterview = ExtractId(1);
                    var idCoffee = ExtractId(3);
                    var idTemp = ExtractId(4);
                    return Task.FromResult(PureModelResponse.FromToolCalls(
                    [
                        new("c7", "mark", $"{{\"id\":{idCoffee},\"op\":\"done\"}}"),
                        new("c8", "mark", $"{{\"id\":{idTemp},\"op\":\"let_go\"}}"),
                        new("c9", "mark", $"{{\"id\":{idInterview},\"op\":\"due\",\"due\":\"2026-12-29T19:00:00+08:00\"}}"),
                    ]));
                }
                return Task.FromResult(new PureModelResponse("记住了。\n<say>好，我知道了。</say>", [], Usage: new PureUsage(8000, 1000, 9000)));
            });

            using (var mind = new AmadeusMind(new MindOptions
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = model,
                EventLogPath = logPath,
                Clock = clock,
            }))
            {
                var turn = await mind.ConverseAsync(new IncomingMessage("m1", "human", "我不吃香菜，明天记得问我面试结果。"));
                Assert.Equal("好，我知道了。", turn.SpokenText);
                Assert.DoesNotContain(mind.Events.Read(), e => e.Kind == "renderer-rollback");

                Assert.Equal(3, mind.Memory.GetPinnedThings().Count);
                Assert.Contains(mind.Memory.GetPinnedThings(), t => t.What == "他不吃香菜");
                var dueSoon = mind.Memory.GetDueThingsWithin(clock.Now, TimeSpan.FromHours(24));
                Assert.Single(dueSoon);
                Assert.Contains("面试结果", dueSoon[0].What);
            }

            // 重启后从事件日志完整重建记忆，并立刻激活渲染器且保留当前代历史
            var model2 = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(PureModelResponse.FromText("<say>重启后也记得。</say>")));
            using (var reopened = new AmadeusMind(new MindOptions
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = model2,
                EventLogPath = logPath,
                Clock = clock,
            }))
            {
                Assert.Equal(3, reopened.Memory.GetPinnedThings().Count);
                await reopened.ConverseAsync(new IncomingMessage("m2", "human", "还记得吗？"));
                var prefix = model2.Requests[0].Messages[0].Content;
                Assert.Contains("他不吃香菜", prefix);
                Assert.Contains("（私聊）", prefix);
                Assert.Contains("明天晚上问面试结果", prefix);
                Assert.DoesNotContain("临时测试项", prefix);
                Assert.DoesNotContain(reopened.Events.Read(), e => e.Kind == "renderer-rollback");
            }
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task GenerationSwitch_CleanVsForced_AndRecent3GenerationsThings()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8)));
        var switchNo = 0;

        var model = new ScriptedModelClient((req, _, _) =>
        {
            if (IsMemoryWritePrompt(req))
            {
                switchNo++;
                return Task.FromResult(PureModelResponse.FromText(
                    $$$"""{"what":"第{{{switchNo}}}代总结：聊了话题{{{switchNo}}}。","from":1,"to":999,"due":null,"replaces":null,"refs":[],"pin":false}"""));
            }
            var last = req.Messages.LastOrDefault()?.Content ?? "";
            return Task.FromResult(PureModelResponse.FromText($"<say>收到：{last}</say>"));
        });

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            GenerationPolicy = new GenerationTriggerPolicy(
                QuietDuration: TimeSpan.FromMinutes(30),
                MaxTurnsPerGeneration: 40,
                ForcedKeepRecentTurns: 3,
                MaxPrefixHandovers: 3),
        });

        // 连续经历 4 次自然换代（每代写下 1 件事）
        for (var g = 1; g <= 4; g++)
        {
            await mind.ConverseAsync(new IncomingMessage($"u-{g}", "human", $"第{g}代的消息"));
            clock.Advance(TimeSpan.FromMinutes(5));
            var written = await mind.SwitchGenerationAsync($"planned-{g}", keepRecentTurns: false);
            Assert.NotNull(written);
            Assert.Single(written!);
            Assert.Contains($"第{g}代总结", written[0].What);
            var history = mind.Engine.GetState().History!;
            Assert.Single(history);
            Assert.Equal(PureAgentRole.System, history[0].Role);
        }

        // 前缀里只放最近 3 代的事（2, 3, 4），第 1 代已退出前缀但留在不可变日志与 MemoryStore 中
        Assert.Equal(4, mind.Memory.ThingCount);
        var currentPrefix = mind.Engine.GetState().History![0].Content;
        Assert.DoesNotContain("第1代总结", currentPrefix);
        Assert.Contains("第2代总结", currentPrefix);
        Assert.Contains("第3代总结", currentPrefix);
        Assert.Contains("第4代总结", currentPrefix);

        // 聊 5 轮后触发「被迫换代」：应保留最近 3 轮原文，不含第 1、2 轮
        for (var i = 1; i <= 5; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await mind.ConverseAsync(new IncomingMessage($"mid-{i}", "human", $"中途聊天-{i}"));
        }
        await mind.SwitchGenerationAsync("forced-mid-chat", keepRecentTurns: true);
        var forcedHistory = mind.Engine.GetState().History!;
        var userTexts = forcedHistory
            .Where(m => m.Role == PureAgentRole.User && !PromptSectionEngine.IsKernelNote(m))
            .Select(m => m.Content)
            .ToArray();
        Assert.Equal(["中途聊天-3", "中途聊天-4", "中途聊天-5"], userTexts);
    }

    [Fact]
    public async Task QuietTimeoutAndMaxTurns_AutomaticallySwitchGeneration()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.FromHours(8)));
        var model = new ScriptedModelClient((req, _, _) =>
        {
            if (IsMemoryWritePrompt(req))
                return Task.FromResult(PureModelResponse.FromText("""{"what":"自动换代记下的事","from":1,"to":2,"due":null,"replaces":null,"refs":[],"pin":false}"""));
            return Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>"));
        });

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            GenerationPolicy = new GenerationTriggerPolicy(
                QuietDuration: TimeSpan.FromMinutes(30),
                MaxTurnsPerGeneration: 2,
                ForcedKeepRecentTurns: 3),
        });

        Assert.Equal(1, mind.Events.CurrentGeneration);
        await mind.ConverseAsync(new IncomingMessage("t1", "human", "第一轮"));
        Assert.Equal(1, mind.Events.CurrentGeneration);

        clock.Advance(TimeSpan.FromMinutes(2));
        await mind.ConverseAsync(new IncomingMessage("t2", "human", "第二轮"));
        Assert.Equal(2, mind.Events.CurrentGeneration);
        Assert.Contains(mind.Engine.GetState().History!, m => m.Role == PureAgentRole.User && m.Content == "第二轮");

        clock.Advance(TimeSpan.FromMinutes(1));
        await mind.ConverseAsync(new IncomingMessage("t3", "human", "第三轮"));
        Assert.Equal(2, mind.Events.CurrentGeneration);

        clock.Advance(TimeSpan.FromMinutes(35));
        await mind.ConverseAsync(new IncomingMessage("t4", "human", "好久不见"));
        Assert.Equal(3, mind.Events.CurrentGeneration);
        var lastReq = model.Requests.Last();
        Assert.Contains(lastReq.Messages, m => PromptSectionEngine.IsKernelNote(m) && m.Content.Contains("距上次说话 35 分钟"));
        Assert.DoesNotContain(lastReq.Messages, m => m.Role == PureAgentRole.User && m.Content == "第三轮");
    }
}
