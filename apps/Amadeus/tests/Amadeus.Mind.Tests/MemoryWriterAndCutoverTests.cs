using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class MemoryWriterAndCutoverTests
{
    private static bool IsWritePrompt(PureModelRequest req) =>
        req.Messages.LastOrDefault()?.Content.Contains("这一代要结束了", StringComparison.Ordinal) == true;

    [Fact]
    public async Task MemoryWriter_HandlesAllFiveOutcomes_NormalOneBadAllBadEmptyAndNetworkError()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
        var mode = "normal";
        var longWhat = new string('字', 260);
        long seedOldId = 0;

        var model = new ScriptedModelClient((req, _, _) =>
        {
            if (!IsWritePrompt(req))
                return Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>"));

            return mode switch
            {
                "normal" => Task.FromResult(PureModelResponse.FromText(
                    $$$"""
                    {"what":"{{{longWhat}}}","from":1,"to":99999,"due":null,"replaces":{{{seedOldId}}},"refs":[{{{seedOldId}}},999999],"pin":false}
                    {"what":"第二件事，记得周五交周报。","from":1,"to":2,"due":"2026-12-30T10:00:00+08:00","replaces":888888,"refs":[],"pin":false}
                    """)),
                "one-bad" => Task.FromResult(PureModelResponse.FromText(
                    """
                    {"what":"有效的一件事","from":1,"to":2,"due":null,"replaces":null,"refs":[],"pin":false}
                    {这一行格式坏掉了
                    {"what":"另一件有效的事","from":1,"to":2,"due":null,"replaces":null,"refs":[],"pin":false}
                    """)),
                "all-bad" => Task.FromResult(PureModelResponse.FromText("完全不是 JSON 的一大段碎碎念总结")),
                "empty" => Task.FromResult(PureModelResponse.FromText("   ")),
                "network-error" => throw new HttpRequestException("模拟断网"),
                "none" => Task.FromResult(PureModelResponse.FromText("""{"none":true}""")),
                _ => Task.FromResult(PureModelResponse.FromText("""{"none":true}""")),
            };
        });

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
        });

        seedOldId = mind.Memory.WriteThing(mind.Events, new ThingDraft(
            "旧观点：之前以为周四开会。", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Timestamp: clock.Now.AddDays(-5))).Thing!.Id;

        // 1. 正常：截断到 200 字、去掉不存在的 replaces/refs、记录 ref 用上、取代旧事
        await mind.ConverseAsync(new IncomingMessage("m1", "human", "改成周五了"));
        var resNormal = await mind.SwitchGenerationAsync("normal");
        Assert.NotNull(resNormal);
        Assert.Equal(2, resNormal!.Count);
        Assert.Equal(200, resNormal[0].What.Length);
        Assert.Equal([seedOldId], resNormal[0].Refs);
        Assert.Equal(resNormal[0].Id, mind.Memory.GetThing(seedOldId)!.ReplacedBy);
        Assert.Single(mind.Memory.GetUses(seedOldId));
        Assert.Equal("ref", mind.Memory.GetUses(seedOldId)[0].Why);

        // 2. 夹一行坏的：跳过坏行，保留有效行
        mode = "one-bad";
        await mind.ConverseAsync(new IncomingMessage("m2", "human", "第二轮测试"));
        var resOneBad = await mind.SwitchGenerationAsync("one-bad");
        Assert.NotNull(resOneBad);
        Assert.Equal(2, resOneBad!.Count);
        Assert.Equal("有效的一件事", resOneBad[0].What);
        Assert.Equal("另一件有效的事", resOneBad[1].What);

        // 3. 全坏：整段存成一件
        mode = "all-bad";
        await mind.ConverseAsync(new IncomingMessage("m3", "human", "第三轮测试"));
        var resAllBad = await mind.SwitchGenerationAsync("all-bad");
        Assert.NotNull(resAllBad);
        Assert.Single(resAllBad!);
        Assert.Contains("完全不是 JSON", resAllBad[0].What);

        // 4. 回空：不换代
        mode = "empty";
        await mind.ConverseAsync(new IncomingMessage("m4", "human", "第四轮测试"));
        var genBeforeEmpty = mind.Events.CurrentGeneration;
        Assert.Null(await mind.SwitchGenerationAsync("empty"));
        Assert.Equal(genBeforeEmpty, mind.Events.CurrentGeneration);

        // 5. 断网：不换代
        mode = "network-error";
        Assert.Null(await mind.SwitchGenerationAsync("offline"));
        Assert.Equal(genBeforeEmpty, mind.Events.CurrentGeneration);

        // 6. 明确写 {"none":true}：允许换代，写 0 件事
        mode = "none";
        var resNone = await mind.SwitchGenerationAsync("none");
        Assert.NotNull(resNone);
        Assert.Empty(resNone!);
        Assert.Equal(genBeforeEmpty + 1, mind.Events.CurrentGeneration);
    }

    [Theory]
    [InlineData("AfterDraft", 0)]
    [InlineData("AfterThingWritten", 1)]
    [InlineData("BeforeGenerationSwitch", 3)]
    public async Task CrashDuringMemoryWrite_ResumesWithoutDuplicatesOrExtraModelCall(string crashStageName, int crashAtCount)
    {
        var crashStage = Enum.Parse<MemoryWriteStage>(crashStageName);
        var dir = TestPaths.CreateTempDir($"crash-{crashStage}");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            const string threeThingsDraft = """
                {"what":"第一件要记住的事：喜欢手冲耶加雪菲。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}
                {"what":"第二件要记住的事：周末去修自行车链条。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}
                {"what":"第三件要记住的事：月底要续签服务器域名。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}
                """;

            var model1 = new ScriptedModelClient((req, _, _) => Task.FromResult(PureModelResponse.FromText(
                IsWritePrompt(req) ? threeThingsDraft : "<say>收到。</say>")));

            using (var mind1 = new AmadeusMind(new MindOptions
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = model1,
                EventLogPath = logPath,
                Clock = clock,
            }))
            {
                await mind1.ConverseAsync(new IncomingMessage("u1", "human", "记一下这三件事"));
                mind1.OnMemoryWriteStageForTest = (stage, count) =>
                {
                    if (stage == crashStage && (crashStage != MemoryWriteStage.AfterThingWritten || count == crashAtCount))
                        throw new SimulatedCrashException($"crash at {stage}:{count}");
                };
                await Assert.ThrowsAsync<SimulatedCrashException>(() => mind1.SwitchGenerationAsync("crash-test"));
            }

            // 重启恢复：不得再问模型，且最终事不多不少正好 3 件、已切到下一代
            var model2 = new ScriptedModelClient((_, _, _) =>
                throw new InvalidOperationException("重启续写未完成草稿时绝不能再调模型！"));

            using var mind2 = new AmadeusMind(new MindOptions
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = model2,
                EventLogPath = logPath,
                Clock = clock,
            });

            Assert.Empty(model2.Requests);
            var allThings = mind2.Memory.GetAllThings();
            Assert.Equal(3, allThings.Count);
            Assert.Contains(allThings, t => t.What.Contains("耶加雪菲"));
            Assert.Contains(allThings, t => t.What.Contains("自行车链条"));
            Assert.Contains(allThings, t => t.What.Contains("服务器域名"));
            Assert.True(mind2.Events.CurrentGeneration >= 2);
        }
        finally { TestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task RestartWithFrozenClock_ProducesByteIdenticalPrefix()
    {
        var dir = TestPaths.CreateTempDir("frozen-prefix");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 29, 14, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((req, _, _) => Task.FromResult(PureModelResponse.FromText(
                IsWritePrompt(req)
                    ? """{"what":"这一代聊了键盘和咖啡。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}"""
                    : "<say>好。</say>")));

            MindOptions MakeOptions() => new()
            {
                Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
                ModelClient = model,
                EventLogPath = logPath,
                Clock = clock,
                Place = () => "固定机器名 TEST-BOX。",
                Scene = () => "他在电脑前，前台是 Rider。",
            };

            string prefixBefore;
            using (var mind = new AmadeusMind(MakeOptions()))
            {
                mind.Memory.WriteThing(mind.Events, new ThingDraft(
                    "一直钉住的习惯：早上喝黑咖啡。", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace, By: "owner", Timestamp: clock.Now));
                mind.Memory.WriteThing(mind.Events, new ThingDraft(
                    "今晚八点开会。", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Due: clock.Now.AddHours(6), Timestamp: clock.Now));
                await mind.ConverseAsync(new IncomingMessage("u1", "human", "聊聊键盘"));
                await mind.SwitchGenerationAsync("test");
                prefixBefore = mind.Engine.GetState().History![0].Content;
            }

            // 虚拟时钟不动，重启后前缀逐字相同
            using var reopened = new AmadeusMind(MakeOptions());
            var prefixAfter = reopened.Engine.GetState().History![0].Content;
            Assert.Equal(prefixBefore, prefixAfter);
        }
        finally { TestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task PersonaChangeOnRestart_WritesDiffThing_AndTagsOlderSurfacedMemory()
    {
        var dir = TestPaths.CreateTempDir("persona-diff");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var clock = new VirtualMindClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((req, _, _) => Task.FromResult(PureModelResponse.FromText(
                IsWritePrompt(req) ? """{"none":true}""" : "<say>嗯。</say>")));

            var personaV1 = PersonaBundle.FromText("你是 Amadeus。\n你平时语气偏冷淡。");
            var personaV2 = PersonaBundle.FromText("你是 Amadeus。\n你平时语气更直爽随和。");

            using (var mind1 = new AmadeusMind(new MindOptions
            {
                Persona = personaV1,
                ModelClient = model,
                EventLogPath = logPath,
                Clock = clock,
            }))
            {
                for (var i = 0; i < 20; i++)
                {
                    mind1.Memory.WriteThing(mind1.Events, new ThingDraft(
                        $"旧背景事项第{i}条：处理任务{i}。", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Timestamp: clock.Now.AddDays(-10 - i)));
                }
                mind1.Memory.WriteThing(mind1.Events, new ThingDraft(
                    "他最喜欢去青海湖骑行。", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Timestamp: clock.Now.AddDays(-5)));
                await mind1.ConverseAsync(new IncomingMessage("u1", "human", "嗨"));
                await mind1.SwitchGenerationAsync("s1");
            }

            // 改了人设再重启（跨过若干代确保青海湖不在最近三代前缀里）
            clock.Advance(TimeSpan.FromDays(10));
            using var mind2 = new AmadeusMind(new MindOptions
            {
                Persona = personaV2,
                ModelClient = model,
                EventLogPath = logPath,
                Clock = clock,
            });

            // 启动自动写下了“原来……现在……”的人设改动记忆
            Assert.Contains(mind2.Memory.GetAllThings(), t =>
                t.What.Contains("原来") && t.What.Contains("偏冷淡") && t.What.Contains("现在") && t.What.Contains("直爽随和"));

            // 浮现改动之前的事，末尾带「改人设之前」
            var surfaced = MemorySelector.SurfaceBest(mind2.Memory, "好想去青海湖骑行啊", ChatPlaceRules.DefaultOwnerPlace, clock.Now);
            Assert.NotNull(surfaced);
            Assert.True(surfaced!.BeforePersonaChange);
            Assert.Contains("改人设之前", surfaced.FormatAsSurfacing(clock.Now));
        }
        finally { TestPaths.DeleteDir(dir); }
    }
}
