using System.Text.Json;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class MemoryAndGenerationTests
{
    [Fact]
    public async Task Notes_SupportIncrementalAddDoneDropLater_AndSurviveRestartWithoutObservationRollback()
    {
        var dir = TestPaths.CreateTempDir("notes");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.FromHours(8)));
            var callStep = 0;

            var model = new ScriptedModelClient((req, _, _) =>
            {
                callStep++;
                // 连续记 6 件事 + 改期/完成/放下，验证 observe:false 绝不撤掉渲染器
                if (callStep == 1)
                {
                    return Task.FromResult(PureModelResponse.FromToolCalls(
                    [
                        new("c1", "note", """{"action":"add","what":"他不吃香菜"}"""),
                        new("c2", "note", """{"action":"add","what":"周四晚上问面试结果","when":"2026-12-31T20:00:00+08:00"}"""),
                        new("c3", "note", """{"action":"add","what":"他养了一只猫"}"""),
                        new("c4", "note", """{"action":"add","what":"买咖啡豆","when":"明天"}"""),
                        new("c5", "note", """{"action":"add","what":"临时测试项"}"""),
                        new("c6", "note", """{"action":"add","what":"他喜欢半夜写代码"}"""),
                    ]));
                }
                if (callStep == 2)
                {
                    return Task.FromResult(PureModelResponse.FromToolCalls(
                    [
                        new("c7", "note", """{"action":"done","id":"n4"}"""),
                        new("c8", "note", """{"action":"drop","id":"n5"}"""),
                        new("c9", "note", """{"action":"later","id":"n2","when":"2027-01-01T21:00:00+08:00"}"""),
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
                var turn = await mind.ConverseAsync(new IncomingMessage("m1", "human", "我不吃香菜，周四晚上记得问我面试结果。"));
                Assert.Equal("好，我知道了。", turn.SpokenText);
                Assert.DoesNotContain(mind.Events.Read(), e => e.Kind == "renderer-rollback");

                Assert.Equal(3, mind.Notes.AlwaysRemember.Count);
                Assert.Contains(mind.Notes.AlwaysRemember, n => n.What == "他不吃香菜");
                var reminder = Assert.Single(mind.Notes.PendingReminders);
                Assert.Equal("n2", reminder.Id);
                Assert.Equal("2027-01-01T21:00:00+08:00", reminder.When);
                Assert.Equal(NoteStates.Done, mind.Notes.Find("n4")!.State);
                Assert.Equal(NoteStates.Dropped, mind.Notes.Find("n5")!.State);
            }

            // 重启后从事件日志完整重建笔记，并立刻激活渲染器且保留当前代历史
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
                Assert.Equal(3, reopened.Notes.AlwaysRemember.Count);
                Assert.Single(reopened.Notes.PendingReminders);
                Assert.Equal(NoteStates.Done, reopened.Notes.Find("n4")!.State);

                await reopened.ConverseAsync(new IncomingMessage("m2", "human", "还记得吗？"));
                var prefix = model2.Requests[0].Messages[0].Content;
                Assert.Contains("他不吃香菜", prefix);
                Assert.Contains("周四晚上问面试结果", prefix);
                Assert.DoesNotContain("临时测试项", prefix);
                Assert.DoesNotContain("买咖啡豆", prefix);
                Assert.DoesNotContain(reopened.Events.Read(), e => e.Kind == "renderer-rollback");
            }
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task GenerationSwitch_CleanVsForced_AndRecent3ImmutableHandovers()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8)));
        var handoverSeq = 0;

        var model = new ScriptedModelClient((req, _, _) =>
        {
            var last = req.Messages.LastOrDefault()?.Content ?? "";
            if (last.Contains("写一份简短交接", StringComparison.Ordinal))
            {
                handoverSeq++;
                return Task.FromResult(PureModelResponse.FromText($"交接摘要第{handoverSeq}份：这一代聊了话题{handoverSeq}。"));
            }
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

        // 连续经历 4 次自然换代（产生 4 份不可变交接）
        for (var g = 1; g <= 4; g++)
        {
            await mind.ConverseAsync(new IncomingMessage($"u-{g}", "human", $"第{g}代的消息"));
            clock.Advance(TimeSpan.FromMinutes(5));
            var ho = await mind.SwitchGenerationAsync($"planned-{g}", keepRecentTurns: false);
            Assert.NotNull(ho);
            Assert.Contains($"交接摘要第{g}份", ho!.Text);
            // 自然换代不带旧对话原文，视图只剩 [System] 前缀
            var history = mind.Engine.GetState().History!;
            Assert.Single(history);
            Assert.Equal(PureAgentRole.System, history[0].Role);
        }

        // 前缀里只放最近 3 份交接（2, 3, 4），第 1 份已退出视野但留在不可变日志里
        var allHandovers = HandoverStore.ReadAll(mind.Events);
        Assert.Equal(4, allHandovers.Count);
        var currentPrefix = mind.Engine.GetState().History![0].Content;
        Assert.DoesNotContain("交接摘要第1份", currentPrefix);
        Assert.Contains("交接摘要第2份", currentPrefix);
        Assert.Contains("交接摘要第3份", currentPrefix);
        Assert.Contains("交接摘要第4份", currentPrefix);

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
            var last = req.Messages.LastOrDefault()?.Content ?? "";
            if (last.Contains("写一份简短交接", StringComparison.Ordinal))
                return Task.FromResult(PureModelResponse.FromText("自动换代交接"));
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

        // 达到 MaxTurnsPerGeneration=2 自动换代
        clock.Advance(TimeSpan.FromMinutes(2));
        await mind.ConverseAsync(new IncomingMessage("t2", "human", "第二轮"));
        Assert.Equal(2, mind.Events.CurrentGeneration);
        // 还聊着就被轮数逼着换代：刚说过的话还在眼前
        Assert.Contains(mind.Engine.GetState().History!, m => m.Role == PureAgentRole.User && m.Content == "第二轮");

        // 再聊一轮，然后安静 35 分钟 -> 下一轮前先自动换代到第 3 代
        clock.Advance(TimeSpan.FromMinutes(1));
        await mind.ConverseAsync(new IncomingMessage("t3", "human", "第三轮"));
        Assert.Equal(2, mind.Events.CurrentGeneration);

        clock.Advance(TimeSpan.FromMinutes(35));
        await mind.ConverseAsync(new IncomingMessage("t4", "human", "好久不见"));
        Assert.Equal(3, mind.Events.CurrentGeneration);
        var lastReq = model.Requests.Last();
        // 时间戳注记里应包含距上次间隔，且不包含上一代原文「第三轮」
        Assert.Contains(lastReq.Messages, m => PromptSectionEngine.IsKernelNote(m) && m.Content.Contains("距上次说话 35 分钟"));
        Assert.DoesNotContain(lastReq.Messages, m => m.Role == PureAgentRole.User && m.Content == "第三轮");
    }
}
