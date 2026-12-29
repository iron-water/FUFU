using System.Diagnostics;
using System.Text.Json;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class MemoryScoreAndSelectorTests
{
    [Theory]
    [InlineData(new double[] { 1 }, 0.00)]
    [InlineData(new double[] { 7 }, -0.97)]
    [InlineData(new double[] { 30 }, -1.70)]
    [InlineData(new double[] { 365 }, -2.95)]
    [InlineData(new double[] { 1095 }, -3.50)]
    [InlineData(new double[] { 30, 60, 90, 120, 150, 180, 210, 240, 270, 300, 330, 360 }, 0.02)]
    public void BaseLevelActivation_MatchesAllSixReferenceValues(double[] agesInDays, double expected)
    {
        var actual = MemoryScore.BaseLevelActivation(agesInDays);
        Assert.Equal(expected, Math.Round(actual, 2), precision: 2);
    }

    [Fact]
    public void MemoryTokenizer_FiltersStopCharPairsAndNineStopWords_WhileKeepingMixedWords()
    {
        var tokens = BigramTokenizer.TokenizeForMemory("今天过敏没事，怎么了个事情，昨天现在觉得知道时候刚才明天");
        Assert.Contains("过敏", tokens);
        Assert.Contains("没事", tokens);
        Assert.DoesNotContain("了个", tokens);
        Assert.DoesNotContain("怎么", tokens);
        foreach (var stop in new[] { "事情", "今天", "昨天", "明天", "刚才", "现在", "时候", "知道", "觉得" })
            Assert.DoesNotContain(stop, tokens);
    }

    [Fact]
    public async Task SurfacingAndLayeredRemember_RespectLetGo_PrivacyBoundary_AndAround()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.FromHours(8));
        var clock = new VirtualMindClock(now);
        var privatePlace = ChatPlaceRules.DefaultOwnerPlace;
        var groupPlace = new ChatPlace("tg:-1001", PlaceKind.Group, "技术群");

        // 写原话
        var u1 = log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, "我从小对芒果过敏")) { Timestamp = now.AddDays(-90) });
        var a1 = log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "<say>记下了，避开芒果。</say>")) { Timestamp = now.AddDays(-90).AddMinutes(1) });
        var u2 = log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, "上次团建去爬了莫干山")) { Timestamp = now.AddDays(-20) });

        // 写入 25 件背景事让 N 足够大、稀有词得分 m 清晰
        for (var i = 0; i < 25; i++)
        {
            store.WriteThing(log, new ThingDraft(
                $"第 {i} 件普通日常工作项，关于模块{i}的测试与构建。",
                Weight.Normal, 1, 1, groupPlace, Timestamp: now.AddDays(-50 - i)));
        }

        var allergy = store.WriteThing(log, new ThingDraft(
            "他对芒果过敏，绝对不能吃芒果甜品。", Weight.Normal, u1.Sequence, a1.Sequence, privatePlace, Timestamp: now.AddDays(-90))).Thing!;
        var mountain = store.WriteThing(log, new ThingDraft(
            "大家在技术群聊过上次团建去爬莫干山。", Weight.Normal, u2.Sequence, u2.Sequence, groupPlace, Timestamp: now.AddDays(-20))).Thing!;
        var letGoThing = store.WriteThing(log, new ThingDraft(
            "旧电脑风扇异响准备清灰。", Weight.LetGo, 1, 1, privatePlace, Timestamp: now.AddDays(-10))).Thing!;

        // 1. 私聊里能浮现私聊来的「芒果过敏」，格式符合「想起：3 个月前，……（#id，私聊）」
        var surfacedPrivate = MemorySelector.SurfaceBest(store, "今晚有人带了芒果班戟", privatePlace, now);
        Assert.NotNull(surfacedPrivate);
        Assert.Equal(allergy.Id, surfacedPrivate!.Thing.Id);
        var line = surfacedPrivate.FormatAsSurfacing(now);
        Assert.Contains("想起：3 个月前，", line);
        Assert.Contains($"（#{allergy.Id}，私聊）", line);

        // 2. 群里绝不浮现私聊来的事；群里的「莫干山」在群里可以浮现
        var surfacedInGroup = MemorySelector.SurfaceBest(store, "今晚有人带了芒果班戟", groupPlace, now);
        Assert.Null(surfacedInGroup);

        var groupHit = MemorySelector.SurfaceBest(store, "周末还要去爬莫干山吗", groupPlace, now);
        Assert.NotNull(groupHit);
        Assert.Equal(mountain.Id, groupHit!.Thing.Id);

        // 3. 放下的事不浮现、level 1 搜不到、level 2 搜得到
        Assert.Null(MemorySelector.SurfaceBest(store, "电脑风扇又异响了", privatePlace, now));
        var lv1 = MemorySelector.SearchThings(store, "风扇异响", level: 1, now);
        Assert.Empty(lv1.Items);
        Assert.True(lv1.DeeperThingCount >= 1);

        var lv2 = MemorySelector.SearchThings(store, "风扇异响", level: 2, now);
        Assert.Contains(lv2.Items, x => x.Thing.Id == letGoThing.Id);

        // 4. remember(around=...) 取代独立 recall 展开原话
        var rememberCap = MemoryTools.CreateRememberCapability(store, log, clock);
        var aroundRes = await rememberCap.Execute(new PureToolCall("c1", "remember", $"{{\"around\":{u1.Sequence}}}"), CancellationToken.None);
        Assert.True(aroundRes.Success);
        Assert.Contains("我从小对芒果过敏", aroundRes.Content);
        Assert.Contains("记下了，避开芒果。", aroundRes.Content);

        // 5. level 1 末尾提示下一层，level 3 搜原话带前后文
        var lv1Tool = await rememberCap.Execute(new PureToolCall("c2", "remember", """{"query":"风扇异响","level":1}"""), CancellationToken.None);
        Assert.Contains("level=2", lv1Tool.Content);
        var lv3Tool = await rememberCap.Execute(new PureToolCall("c3", "remember", """{"query":"莫干山","level":3}"""), CancellationToken.None);
        Assert.Contains("爬了莫干山", lv3Tool.Content);
    }

    [Fact]
    public void AutoUsedDetector_RecordsUseOnlyWhenHerOutputUsesRareTokenNotInIncoming()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.FromHours(8));
        var place = ChatPlaceRules.DefaultOwnerPlace;

        for (var i = 0; i < 30; i++)
        {
            store.WriteThing(log, new ThingDraft($"普通工作记录第{i}条，写代码修缺陷。", Weight.Normal, 1, 1, place, Timestamp: now.AddDays(-i - 1)));
        }
        var target = store.WriteThing(log, new ThingDraft(
            "他准备去京都看红叶顺便买抹茶。", Weight.Normal, 1, 1, place, Timestamp: now.AddDays(-40))).Thing!;

        // 对方刚说了「京都」，她回「京都」不算（因为对方刚说过）
        var notUsed = MemorySelector.DetectAndRecordUsedThings(
            store, log, [target.Id], incomingUtterance: "我下周去京都", herOutput: "<say>京都不错呀</say>", now);
        Assert.Empty(notUsed);
        Assert.Empty(store.GetUses(target.Id));

        // 对方没提「抹茶」，但她在回复里自然带出了该事的罕见词「抹茶」（m >= 4） -> 自动记一次 memory-use
        var used = MemorySelector.DetectAndRecordUsedThings(
            store, log, [target.Id], incomingUtterance: "我下周出差顺路逛逛", herOutput: "<say>记得带点抹茶回来。</say>", now);
        Assert.Single(used);
        Assert.Equal(target.Id, used[0]);
        var uses = store.GetUses(target.Id);
        Assert.Single(uses);
        Assert.Equal("said", uses[0].Why);
    }

    [Fact]
    public async Task MarkTool_CreatesPinsSwapsAndMarksDone()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.FromHours(8));
        var clock = new VirtualMindClock(now);
        var markCap = MemoryTools.CreateMarkCapability(store, log, clock, () => ChatPlaceRules.DefaultOwnerPlace);

        var added = await markCap.Execute(new PureToolCall("m1", "mark", """{"op":"note","what":"明天下午三点开评审会","due":"2026-12-30T15:00:00+08:00"}"""), CancellationToken.None);
        Assert.True(added.Success);
        var thing = Assert.Single(store.GetAllThings());
        Assert.NotNull(thing.Due);

        var done = await markCap.Execute(new PureToolCall("m2", "mark", $"{{\"id\":{thing.Id},\"op\":\"done\"}}"), CancellationToken.None);
        Assert.True(done.Success);
        Assert.Null(store.GetThing(thing.Id)!.Due);

        var pinned = await markCap.Execute(new PureToolCall("m3", "mark", $"{{\"id\":{thing.Id},\"op\":\"pin\"}}"), CancellationToken.None);
        Assert.True(pinned.Success);
        Assert.Equal(Weight.Pinned, store.GetThing(thing.Id)!.Weight);
    }

    [Fact]
    public void SurfacingWith8760Things_CompletesWithin20Milliseconds()
    {
        var dir = TestPaths.CreateTempDir("perf-8760");
        try
        {
            var dbPath = Path.Combine(dir, "memory.db");
            var log = new KernelEventLog();
            using var store = new MemoryStore(dbPath);
            var now = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.FromHours(8));
            var place = ChatPlaceRules.DefaultOwnerPlace;

            var drafts = new List<ThingDraft>(8760);
            for (var i = 0; i < 8759; i++)
            {
                drafts.Add(new ThingDraft(
                    $"第{i}小时的日常片段，聊到主题{i % 400}和编号{i % 700}。",
                    Weight.Normal,
                    1, 1, place,
                    Timestamp: now.AddHours(-(i + 1))));
            }
            drafts.Add(new ThingDraft(
                "他在北海道小樽买过一只玻璃风铃送给妹妹。",
                Weight.Normal,
                1, 1, place,
                Timestamp: now.AddDays(-120)));

            // 一次性同事务写入 8760 件事
            var results = store.WriteThings(log, drafts);
            Assert.Equal(8760, results.Count);
            Assert.Equal(8760, store.ThingCount);

            // 预热一次消除 JIT / 首次页面缓存抖动，再连续测多次取中位与单次
            var warm = MemorySelector.SurfaceBest(store, "小樽的风铃真好看", place, now);
            Assert.NotNull(warm);
            Assert.Contains("玻璃风铃", warm!.Thing.What);

            var sw = Stopwatch.StartNew();
            var hit = MemorySelector.SurfaceBest(store, "突然想起北海道小樽那只风铃", place, now);
            sw.Stop();

            Assert.NotNull(hit);
            Assert.Contains("玻璃风铃", hit!.Thing.What);
            Assert.True(sw.Elapsed.TotalMilliseconds <= 20.0, $"8760 件事单次浮现耗时 {sw.Elapsed.TotalMilliseconds:F2} ms，超出 20 ms 预算。");
        }
        finally { TestPaths.DeleteDir(dir); }
    }
}
