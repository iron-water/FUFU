using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class SearchIndexAndSurfacingTests
{
    [Fact]
    public void BigramTokenizer_HandlesTwoCharChineseWordsAndMixedAscii()
    {
        var tokens = BigramTokenizer.Tokenize("昨晚读了关于SQLite和睡眠的论文");
        Assert.True(tokens.ContainsKey("论文"));
        Assert.True(tokens.ContainsKey("睡眠"));
        Assert.True(tokens.ContainsKey("sqlite"));
        Assert.True(tokens.ContainsKey("昨晚"));
    }

    [Fact]
    public void SearchIndex_RanksRareTermAboveCommonBigramOverlap_AndRebuildsAfterDelete()
    {
        var dir = TestPaths.CreateTempDir("sqlite-idx");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var dbPath = Path.Combine(dir, "memory-index.db");
            var log = new KernelEventLog();
            log.Bind(logPath);

            var baseTime = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8));
            // 放入一条含罕见词「膝盖」的关键往事
            var kneeEvent = log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "明天要去医院复查膝盖"))
            {
                Timestamp = baseTime,
            });
            // 放入 12 条含高频词「还是」「有点」「今天」的干扰记录
            for (var i = 0; i < 12; i++)
            {
                log.Append(new("message", new PureAgentMessage(PureAgentRole.User, $"今天还是有点累，还是有点困，第{i}次说还是有点不想动"))
                {
                    Timestamp = baseTime.AddMinutes(i + 1),
                });
            }
            // 放入两字词「论文」「睡眠」
            var paperEvent = log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "这篇关于睡眠的论文写得不错"))
            {
                Timestamp = baseTime.AddHours(2),
            });

            using (var index = new MemorySearchIndex(dbPath))
            {
                var count = index.SyncFromLog(log);
                Assert.Equal(14, count);

                // 「膝盖还是有点疼」与干扰项重合「还是/是有/有点」3 个高频词，
                // 与目标只重合「膝盖」1 个罕见词；按罕见度排序必须排第 1！
                var hits = index.Search(new MemorySearchQuery(Text: "膝盖还是有点疼", Limit: 3));
                Assert.NotEmpty(hits);
                Assert.Equal(kneeEvent.Sequence, hits[0].Sequence);
                Assert.Contains("膝盖", hits[0].MatchedTokens);

                // 两字词精确命中
                var paperHits = index.Search(new MemorySearchQuery(Text: "论文", Limit: 3));
                Assert.Single(paperHits);
                Assert.Equal(paperEvent.Sequence, paperHits[0].Sequence);
            }

            // 删掉 SQLite 文件后重启，可以从日志完整重建出完全一致的索引
            File.Delete(dbPath);
            Assert.False(File.Exists(dbPath));

            var reopenedLog = new KernelEventLog();
            reopenedLog.Bind(logPath);
            using (var rebuilt = new MemorySearchIndex(dbPath))
            {
                Assert.Equal(0, rebuilt.EntryCount);
                rebuilt.SyncFromLog(reopenedLog);
                Assert.Equal(14, rebuilt.EntryCount);

                var hit = rebuilt.SurfaceBest("膝盖还是有点疼");
                Assert.NotNull(hit);
                Assert.Equal(kneeEvent.Sequence, hit!.Sequence);
                Assert.Contains("12月28日 他说过“明天要去医院复查膝盖”", hit.FormatAsSurfacing());
                Assert.Contains($"（#{kneeEvent.Sequence}）", hit.FormatAsSurfacing());
            }
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task Surfacing_PrefersOriginalWords_AndSkipsWhatIsAlreadyInView()
    {
        // 一份什么都提到一点的长交接，不能盖过他的原话
        var log = new KernelEventLog();
        var knee = log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "膝盖还是有点疼，明天去医院复查")));
        log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "显卡驱动又崩了要重装")));
        log.Append(new("message", new PureAgentMessage(PureAgentRole.Assistant, "他又在硬撑膝盖。")));
        for (var i = 0; i < 20; i++) log.Append(new("message", new PureAgentMessage(PureAgentRole.User, $"今天中午吃了面条 {i}")));
        log.Append(new(HandoverStore.EventKind, Detail: "他膝盖不太舒服，显卡也不舒服，今天中午吃了面条，下雨没带伞，猫把水杯打翻了，快递三天没到，跑步跑了五公里。"));
        using var index = new MemorySearchIndex();
        index.SyncFromLog(log);
        Assert.Equal(knee.Sequence, index.SurfaceBest("我膝盖不太舒服，去医院看看")!.Sequence);
        Assert.Contains("你想过“他又在硬撑膝盖。”", index.SurfaceBest("你觉得我在硬撑吗")!.FormatAsSurfacing());

        // 重启后上一代的原话还在眼前，不必再“想起”一次
        var dir = TestPaths.CreateTempDir("visible");
        try
        {
            var model = new ScriptedModelClient((_, _, _) => Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>")));
            MindOptions Options() => new() { Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft), ModelClient = model, EventLogPath = Path.Combine(dir, "events.jsonl") };
            using (var mind = new AmadeusMind(Options()))
                foreach (var text in new[] { "膝盖还是有点疼", "想吃火锅", "驱动又崩了", "下雨没带伞" })
                    await mind.ConverseAsync(new IncomingMessage(text, "human", text));
            using var again = new AmadeusMind(Options());
            Assert.Null((await again.ConverseAsync(new IncomingMessage("later", "human", "膝盖好点了"))).SurfacedMemory);
        }
        finally { TestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task EndToEnd_SurfacingAndActiveRememberPlusRecall()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8)));
        var step = 0;

        var model = new ScriptedModelClient((req, _, _) =>
        {
            var lastMsg = req.Messages.LastOrDefault();
            var last = lastMsg?.Content ?? "";
            if (lastMsg?.Role == PureAgentRole.User && last.Contains("写一份简短交接", StringComparison.Ordinal))
                return Task.FromResult(PureModelResponse.FromText("聊了些日常。"));

            if (step == 0 && lastMsg?.Role == PureAgentRole.User && last.Contains("帮我查查之前提过的论文", StringComparison.Ordinal))
            {
                step = 1;
                return Task.FromResult(PureModelResponse.FromToolCalls(
                    [new("r1", "remember", """{"query":"论文"}""")]));
            }
            if (step == 1 && lastMsg?.Role == PureAgentRole.Tool)
            {
                step = 2;
                // 解析 remember 返回中「神经科学论文」那一行的 #序号并调用 recall 展开前后文
                var toolText = lastMsg.Content;
                var line = toolText.Split('\n').First(l => l.Contains("神经科学论文", StringComparison.Ordinal));
                var hashIdx = line.IndexOf('#');
                var seqEnd = hashIdx + 1;
                while (seqEnd < line.Length && char.IsDigit(line[seqEnd])) seqEnd++;
                var seq = int.Parse(line[(hashIdx + 1)..seqEnd]);
                return Task.FromResult(PureModelResponse.FromToolCalls(
                    [new("r2", "recall", $"{{\"from\":{Math.Max(1, seq - 1)},\"to\":{seq + 1}}}")]));
            }
            if (step == 2 && lastMsg?.Role == PureAgentRole.Tool)
            {
                step = 3;
                var recalled = lastMsg.Content;
                return Task.FromResult(PureModelResponse.FromText($"<say>翻到了：{recalled.Contains("神经科学论文")}</say>"));
            }

            return Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>"));
        });

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Clock = clock,
            SurfacingMinScore = 0.5,
            SurfacingMinRarity = 0.5,
        });

        // 第 1 代记录关键往事 + 干扰句
        await mind.ConverseAsync(new IncomingMessage("m1", "human", "明天要去医院复查膝盖"));
        await mind.ConverseAsync(new IncomingMessage("m2", "human", "我看了一篇关于睡眠的神经科学论文"));
        for (var i = 0; i < 6; i++)
            await mind.ConverseAsync(new IncomingMessage($"noise-{i}", "human", $"今天还是有点累，还是有点困 {i}"));

        // 换代到第 2 代（清空旧对话原文）
        clock.Advance(TimeSpan.FromHours(1));
        await mind.SwitchGenerationAsync("next-day", keepRecentTurns: false);

        // 1. 浮现验证：说话时自动把最相关的往事放进 OriginKernelNote，且用户原话保持干净
        var turn = await mind.ConverseAsync(new IncomingMessage("m3", "human", "膝盖还是有点疼"));
        Assert.NotNull(turn.SurfacedMemory);
        Assert.Contains("复查膝盖", turn.SurfacedMemory!.Content);
        var surfacingReq = model.Requests.Last();
        var userMsg = surfacingReq.Messages.Last();
        Assert.Equal("膝盖还是有点疼", userMsg.Content);
        var noteBeforeUser = surfacingReq.Messages[^2];
        Assert.True(PromptSectionEngine.IsKernelNote(noteBeforeUser));
        Assert.Contains("想起：", noteBeforeUser.Content);
        Assert.Contains("复查膝盖", noteBeforeUser.Content);

        // 2. 回想验证：remember 找到序号 -> recall 展开原文
        var recallTurn = await mind.ConverseAsync(new IncomingMessage("m4", "human", "帮我查查之前提过的论文"));
        Assert.Equal("翻到了：True", recallTurn.SpokenText);
    }
}
