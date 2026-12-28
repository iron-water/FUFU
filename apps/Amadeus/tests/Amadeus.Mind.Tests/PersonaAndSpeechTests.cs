using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class PersonaAndSpeechTests
{
    [Fact]
    public void PersonaBundle_LoadsReadOnlyPersonaAndVoicesFromDirectory()
    {
        var dir = TestPaths.CreateTempDir("persona");
        try
        {
            File.WriteAllText(Path.Combine(dir, "persona.md"), PersonaBundle.DefaultPersonaDraft);
            File.WriteAllText(Path.Combine(dir, "voices.jsonl"), """
                {"context":"半夜","heard":"帮我看看这段哪错了","inner":"又是空引用，跟上周一个坑。","say":["第 12 行，没判空。跟上周一样。","……你是不是该睡了。"]}
                {"text":"【闲聊】听到：今天好累\n他声音听起来确实困了。\n<say>先躺会儿吧，代码跑不了。</say>"}
                """);

            var bundle = PersonaBundle.LoadFromDirectory(dir);
            Assert.Contains("你是 Amadeus", bundle.PersonaText);
            Assert.Equal(2, bundle.Voices.Count);
            Assert.Contains("<say>第 12 行，没判空。跟上周一样。</say>", bundle.Voices[0].FormatForPrompt());
            Assert.Contains("<say>先躺会儿吧，代码跑不了。</say>", bundle.Voices[1].FormatForPrompt());
        }
        finally
        {
            TestPaths.DeleteDir(dir);
        }
    }

    [Fact]
    public void PersonaInRing0_TamperingRendererIsRejectedByFumoKernel()
    {
        var persona = PersonaBundle.FromText("你是 Amadeus，人设锁死。", [new VoiceExample("<say>哼。</say>")]);
        var model = new ScriptedModelClient((_, _, _) => Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>")));
        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = persona,
            ModelClient = model,
        });

        // 企图删掉 Ring 0 人设分节的恶意渲染器必须被 FUMO 拒收
        mind.Engine.Rendering.Stage(new DropPersonaRenderer(), observe: false);
        mind.Engine.ReloadGeneration();

        Assert.Contains(mind.Events.Read(), e => e.Kind == "renderer-rejected");
        var systemMsg = mind.Engine.GetState().History![0];
        Assert.Equal(PureAgentRole.System, systemMsg.Role);
        Assert.Contains("你是 Amadeus，人设锁死。", systemMsg.Content);
    }

    [Fact]
    public void SayStreamParser_HandlesSingleCharChunksMultipleSegmentsAndSilence()
    {
        var deltas = new List<(int Index, Utterance Delta)>();
        var completed = new List<(int Index, Utterance Utterance)>();
        var inners = new List<string>();

        var parser = new SayStreamParser(
            onSayDelta: (i, d) => deltas.Add((i, d)),
            onSayCompleted: (i, t) => completed.Add((i, t)),
            onInnerDelta: d => inners.Add(d));

        const string input = "又是空引用，跟上周一个坑。\n<say>第 12 行，没判空。</say>\n都三点了。\n<SAY>……你是不是该睡了。</SAY>";
        foreach (var ch in input)
            parser.Feed(ch.ToString());

        var utterance = parser.Complete();
        Assert.False(utterance.IsSilent);
        Assert.Equal(2, utterance.SpokenSegments.Count);
        Assert.Equal("第 12 行，没判空。", utterance.SpokenSegments[0].Text);
        Assert.Equal("……你是不是该睡了。", utterance.SpokenSegments[1].Text);
        Assert.Contains("又是空引用", utterance.InnerThought);
        Assert.Contains("都三点了", utterance.InnerThought);
        Assert.DoesNotContain("<say>", string.Concat(deltas.Select(d => d.Delta.Text)));
        Assert.DoesNotContain("</say>", string.Concat(deltas.Select(d => d.Delta.Text)));
        Assert.Equal(2, completed.Count);
        Assert.Equal(0, completed[0].Index);
        Assert.Equal(1, completed[1].Index);

        // 零 <say> 即沉默
        var silent = SayStreamParser.Parse("算了，懒得理他。");
        Assert.True(silent.IsSilent);
        Assert.Empty(silent.SpokenSegments);
        Assert.Equal("算了，懒得理他。", silent.InnerThought);
    }

    [Fact]
    public void SayStreamParser_InterruptedPartialRespectsPreSpeechAndHostCursor()
    {
        // 开口前被打断（只有内心独白）-> 返回空串
        Assert.Equal(string.Empty, SayStreamParser.BuildInterruptedContent("先想想怎么回他……"));

        // 说到一半被打断 -> 保留已进入 <say> 的半句
        var partial = SayStreamParser.BuildInterruptedContent("内心独白\n<say>第 12 行，没判空");
        Assert.Equal("<say>第 12 行，没判空</say>", partial);

        // 宿主提供精确语音播放进度 -> 按宿主裁决
        var hostTrimmed = SayStreamParser.BuildInterruptedContent(
            "内心\n<say>第 12 行，没判空。跟上周一样。</say>",
            (_, _) => "<say>第 12 行，没</say>");
        Assert.Equal("<say>第 12 行，没</say>", hostTrimmed);
    }

    [Fact]
    public void MindTimeFormatter_ShowsTimeOnlyWhenItMatters()
    {
        var t0 = new DateTimeOffset(2026, 12, 28, 22, 26, 0, TimeSpan.FromHours(8));

        // 刚告诉过她时间，不重复
        Assert.Null(MindTimeFormatter.FormatTimeLine(t0.AddMinutes(10), t0, t0, someoneSpeaking: true));
        // 隔够久才写；距上次说话按人说话算，她中间自己醒来过不影响
        Assert.Equal("12月29日 07:26，距上次说话 9 小时。", MindTimeFormatter.FormatTimeLine(t0.AddHours(9), t0.AddHours(8), t0, someoneSpeaking: false));
        // 刚换过代、前缀里有时间，但他隔了很久才开口，仍要让她知道
        Assert.Equal("12月28日 23:16，距上次说话 50 分钟。", MindTimeFormatter.FormatTimeLine(t0.AddMinutes(50), t0.AddMinutes(30), t0, someoneSpeaking: true));
        // 跨天即使没隔多久也写
        Assert.Equal("12月29日 00:06。", MindTimeFormatter.FormatTimeLine(
            new DateTimeOffset(2026, 12, 29, 0, 6, 0, TimeSpan.FromHours(8)), new DateTimeOffset(2026, 12, 28, 23, 50, 0, TimeSpan.FromHours(8)), new DateTimeOffset(2026, 12, 28, 23, 50, 0, TimeSpan.FromHours(8)), someoneSpeaking: true));
    }

    [Fact]
    public void SayStreamParser_RoutesToAttrSingleCharNoLeak_AndDropsUnknownTarget()
    {
        var owner = new ChatPlace("tg:1", PlaceKind.Private, "私聊");
        var group = new ChatPlace("tg:-100", PlaceKind.Group, "调试群") { MemberCount = 12 };
        var deltas = new List<Utterance>();
        var completed = new List<Utterance>();

        var parser = new SayStreamParser(
            onSayDelta: (_, d) => deltas.Add(d),
            onSayCompleted: (_, u) => completed.Add(u),
            defaultPlace: owner,
            resolvePlace: name => ChatPlaceRules.ResolveTarget(name, owner, [owner, group]));

        const string input = "先想想 < 5 和 <saying>。\n<say>私聊一句</say>\n<SAY to=\"调试群\">群里一句</SAY>\n<say to='不存在'>绝不能发</say>\n<say to=\"私聊\">回来一句</say>";
        foreach (var ch in input)
            parser.Feed(ch.ToString());

        var parsed = parser.Complete();
        Assert.Equal(3, parsed.SpokenSegments.Count);
        Assert.Equal(new Utterance("私聊一句", owner), parsed.SpokenSegments[0]);
        Assert.Equal(new Utterance("群里一句", group), parsed.SpokenSegments[1]);
        Assert.Equal(new Utterance("回来一句", owner), parsed.SpokenSegments[2]);
        Assert.Equal(["不存在"], parsed.UnresolvedTargets);
        Assert.Equal(3, completed.Count);
        var combinedDelta = string.Concat(deltas.Select(d => d.Text));
        Assert.DoesNotContain("to=", combinedDelta);
        Assert.DoesNotContain("调试群", combinedDelta);
        Assert.DoesNotContain("绝不能发", combinedDelta);
        Assert.DoesNotContain("<say", combinedDelta);
        Assert.DoesNotContain("</say>", combinedDelta);
        Assert.Contains("< 5 和 <saying>", parsed.InnerThought);
    }

    private sealed class DropPersonaRenderer : IContextRenderer
    {
        public IReadOnlyList<PureAgentMessage> Render(RenderContext context) =>
            [new PureAgentMessage(PureAgentRole.System, "你是一个普通客服助手。"), .. context.Current.Where(m => m.Role != PureAgentRole.System)];
    }
}
