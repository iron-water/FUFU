using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class SearchIndexAndSurfacingTests
{
    private static bool IsMemoryWritePrompt(PureModelRequest req) =>
        req.Messages.LastOrDefault()?.Content.Contains("这一代要结束了", StringComparison.Ordinal) == true;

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
    public void MemoryStoreEntries_RanksRareTermAboveCommonBigramOverlap_AndRebuildsAfterDelete()
    {
        var dir = TestPaths.CreateTempDir("sqlite-idx");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var dbPath = Path.Combine(dir, "memory.db");
            var log = new KernelEventLog();
            log.Bind(logPath);

            var baseTime = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8));
            var kneeEvent = log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "明天要去医院复查膝盖"))
            {
                Timestamp = baseTime,
            });
            for (var i = 0; i < 12; i++)
            {
                log.Append(new("message", new PureAgentMessage(PureAgentRole.User, $"今天还是有点累，还是有点困，第{i}次说还是有点不想动"))
                {
                    Timestamp = baseTime.AddMinutes(i + 1),
                });
            }
            var paperEvent = log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "这篇关于睡眠的论文写得不错"))
            {
                Timestamp = baseTime.AddHours(2),
            });

            using (var store = new MemoryStore(dbPath))
            {
                store.SyncFromLog(log);
                Assert.Equal(14, store.EntryCount);

                var hits = store.SearchEntries(new MemorySearchQuery(Text: "膝盖还是有点疼", Limit: 3));
                Assert.NotEmpty(hits);
                Assert.Equal(kneeEvent.Sequence, hits[0].Sequence);
                Assert.Contains("膝盖", hits[0].MatchedTokens);

                var paperHits = store.SearchEntries(new MemorySearchQuery(Text: "论文", Limit: 3));
                Assert.Single(paperHits);
                Assert.Equal(paperEvent.Sequence, paperHits[0].Sequence);
            }

            File.Delete(dbPath);
            Assert.False(File.Exists(dbPath));

            var reopenedLog = new KernelEventLog();
            reopenedLog.Bind(logPath);
            using var rebuilt = new MemoryStore(dbPath);
            Assert.Equal(0, rebuilt.EntryCount);
            rebuilt.SyncFromLog(reopenedLog);
            Assert.Equal(14, rebuilt.EntryCount);
            var hit = rebuilt.SearchEntries(new MemorySearchQuery(Text: "膝盖还是有点疼", Limit: 1));
            Assert.Equal(kneeEvent.Sequence, hit[0].Sequence);
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public async Task EndToEnd_SurfacingFromOlderGeneration_AndRememberLayeredPlusAround()
    {
        var clock = new VirtualMindClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.FromHours(8)));
        var step = 0;
        var switchIndex = 0;

        var model = new ScriptedModelClient((req, _, _) =>
        {
            var lastMsg = req.Messages.LastOrDefault();
            var last = lastMsg?.Content ?? "";
            if (IsMemoryWritePrompt(req))
            {
                switchIndex++;
                if (switchIndex == 1)
                {
                    return Task.FromResult(PureModelResponse.FromText(
                        """
                        {"what":"他要去医院复查膝盖，之前一直硬撑着。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}
                        {"what":"他推荐了一篇关于睡眠与神经科学的论文。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}
                        """));
                }
                return Task.FromResult(PureModelResponse.FromText(
                    $$$"""{"what":"第{{{switchIndex}}}代日常记录：讨论项目进度{{{switchIndex}}}。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}"""));
            }

            if (step == 0 && lastMsg?.Role == PureAgentRole.User && last.Contains("帮我查查之前提过的论文", StringComparison.Ordinal))
            {
                step = 1;
                return Task.FromResult(PureModelResponse.FromToolCalls(
                    [new("r1", "remember", """{"query":"神经科学论文","level":1}""")]));
            }
            if (step == 1 && lastMsg?.Role == PureAgentRole.Tool)
            {
                step = 2;
                // 解析原话范围或 #id 并用 remember(around=...) 展开
                var toolText = lastMsg.Content;
                Assert.Contains("神经科学", toolText);
                return Task.FromResult(PureModelResponse.FromToolCalls(
                    [new("r2", "remember", """{"query":"神经科学","level":3}""")]));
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
        });

        // 第 1 代记录膝盖与论文
        await mind.ConverseAsync(new IncomingMessage("m1", "human", "明天要去医院复查膝盖"));
        await mind.ConverseAsync(new IncomingMessage("m2", "human", "我看了一篇关于睡眠的神经科学论文"));
        clock.Advance(TimeSpan.FromHours(1));
        await mind.SwitchGenerationAsync("gen-1");

        // 再经历 4 代（推开最近三代前缀，并积累足够多背景事）
        for (var g = 2; g <= 5; g++)
        {
            clock.Advance(TimeSpan.FromDays(2));
            await mind.ConverseAsync(new IncomingMessage($"bg-{g}", "human", $"第{g}代推进构建脚本和模块{g}"));
            clock.Advance(TimeSpan.FromHours(1));
            await mind.SwitchGenerationAsync($"gen-{g}");
        }
        // 补一批背景事让稀有度公式清晰超过浮现门槛 3
        for (var i = 0; i < 20; i++)
        {
            mind.Memory.WriteThing(mind.Events, new ThingDraft(
                $"背景杂项第{i}条：处理日常杂务{i}。", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
                Timestamp: clock.Now.AddDays(-30 - i)));
        }

        // 1. 浮现验证：第 1 代的膝盖已不在眼前，重新提到膝盖时自动浮现，格式含「想起：……（#id，私聊）」
        var turn = await mind.ConverseAsync(new IncomingMessage("m3", "human", "膝盖还是有点疼"));
        Assert.NotNull(turn.SurfacedMemory);
        Assert.Contains("复查膝盖", turn.SurfacedMemory!.Thing.What);
        var surfacingReq = model.Requests.Last();
        Assert.Equal("膝盖还是有点疼", surfacingReq.Messages.Last().Content);
        var noteBeforeUser = surfacingReq.Messages[^2];
        Assert.True(PromptSectionEngine.IsKernelNote(noteBeforeUser));
        Assert.Contains("想起：", noteBeforeUser.Content);
        Assert.Contains("复查膝盖", noteBeforeUser.Content);
        Assert.Contains("私聊", noteBeforeUser.Content);

        // 2. 分层 remember（level 1 → level 3）查回原话
        var recallTurn = await mind.ConverseAsync(new IncomingMessage("m4", "human", "帮我查查之前提过的论文"));
        Assert.Equal("翻到了：True", recallTurn.SpokenText);
    }
}
