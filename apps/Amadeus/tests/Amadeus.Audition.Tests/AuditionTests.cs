using System.Security.Cryptography;
using Amadeus.Mind;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Audition.Tests;

public sealed class AuditionTests
{
    private sealed class FakeAuditionModel(Func<PureModelRequest, Task<PureModelResponse>> handler) : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = [];
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return handler(request);
        }
    }

    [Fact]
    public async Task Audition_BlindsAllModelNames_OneOptionPerModelPerScene_AndMarksFailures()
    {
        var dir = CreateTempDir("audition-blind");
        try
        {
            var persona = PersonaBundle.FromText(
                "你是 Amadeus，独特暗号 PERSONA_ANCHOR_99。",
                [new VoiceExample("<say>台词样例 VOICE_ANCHOR_88。</say>")]);

            var scenes = new AuditionScene[]
            {
                new("s1", "半夜三点", "帮我看看这行代码"),
                new("s2", "下班路上", "今天好累"),
            };

            var models = new AuditionModelSpec[]
            {
                new() { Name = "Claude-Opus-SecretName", Model = "claude-opus-secret-id", KeyEnv = "K1" },
                new() { Name = "Gemini-Pro-SecretName", Model = "gemini-pro-secret-id", KeyEnv = "K2" },
                new() { Name = "Broken-Model-SecretName", Model = "broken-model-secret-id", KeyEnv = "K3" },
            };

            var clients = new Dictionary<string, FakeAuditionModel>
            {
                ["Claude-Opus-SecretName"] = new(_ => Task.FromResult(PureModelResponse.FromText("思考中\n<say>先看报错堆栈。</say>"))),
                ["Gemini-Pro-SecretName"] = new(_ => Task.FromResult(PureModelResponse.FromText("<say>发我看看哪一行。</say>"))),
                ["Broken-Model-SecretName"] = new(_ => throw new HttpRequestException("simulated timeout")),
            };

            var runner = new AuditionRunner(spec => clients[spec.EffectiveName]);
            var output = await runner.RunAsync(persona, scenes, models, dir, shuffleSeed: 12345);

            var html = File.ReadAllText(output.HtmlPath);
            var keyJson = File.ReadAllText(output.KeyPath);

            // 1. 页面源码里绝不出现任何模型名或模型 ID
            foreach (var m in models)
            {
                Assert.DoesNotContain(m.Name!, html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(m.Model, html, StringComparison.OrdinalIgnoreCase);
            }

            // 2. 同一场景每个模型恰好一份
            Assert.Equal(2, output.Scenes.Count);
            foreach (var scene in output.Scenes)
            {
                Assert.Equal(3, scene.Options.Count);
                Assert.Equal(3, scene.Options.Select(o => o.BlindGroupId).Distinct().Count());
                // 失败的模型标记为“没答上来”，其余模型正常答出
                Assert.Single(scene.Options, o => o.Failed && o.SpokenText == AuditionRunner.FailedDisplayText);
                Assert.Equal(2, scene.Options.Count(o => !o.Failed));
            }

            // 3. 提示词使用真正的 PersonaPromptBuilder.BuildPrefix（含人设与台词样例）
            var req = clients["Claude-Opus-SecretName"].Requests[0];
            Assert.Equal(PureAgentRole.System, req.Messages[0].Role);
            Assert.Contains("PERSONA_ANCHOR_99", req.Messages[0].Content);
            Assert.Contains("VOICE_ANCHOR_88", req.Messages[0].Content);

            // 4. 对应关系独立存在 key.json 里
            Assert.Contains("Claude-Opus-SecretName", keyJson);
            Assert.Contains("Broken-Model-SecretName", keyJson);
        }
        finally { DeleteDir(dir); }
    }

    [Fact]
    public async Task AuditionWithAfterLog_DoesNotMutateLog_AndProducesBlindFreshVsAfterPairs()
    {
        var dir = CreateTempDir("audition-after");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var outDir = Path.Combine(dir, "out");
            var persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft);

            // 先用 AmadeusMind 跑几轮并写入记忆事，生成真实 events.jsonl
            var seedModel = new FakeAuditionModel(req => Task.FromResult(PureModelResponse.FromText(
                req.Messages.Last().Content.Contains("这一代要结束了", StringComparison.Ordinal)
                    ? """{"what":"长聊里反复提到过喜欢手冲埃塞俄比亚豆子。","from":1,"to":5,"due":null,"replaces":null,"refs":[],"pin":false}"""
                    : "<say>记下了。</say>")));

            using (var mind = new AmadeusMind(new MindOptions
            {
                Persona = persona,
                ModelClient = seedModel,
                EventLogPath = logPath,
            }))
            {
                mind.Memory.WriteThing(mind.Events, new ThingDraft(
                    "主人钉住的事实：他每天喝手冲咖啡。", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace, By: "owner"));
                await mind.ConverseAsync(new IncomingMessage("u1", "human", "我最近很喜欢埃塞俄比亚豆子"));
                await mind.SwitchGenerationAsync("long-run-gen1");
                await mind.ConverseAsync(new IncomingMessage("u2", "human", "聊到第 2 代了"));
            }

            // 记录运行前日志字节哈希，确认 --after 绝不回写日志
            var logBytesBefore = File.ReadAllBytes(logPath);
            var hashBefore = Convert.ToHexString(SHA256.HashData(logBytesBefore));

            var probeClient = new FakeAuditionModel(req =>
            {
                var hasLongRunMemory = req.Messages[0].Content.Contains("埃塞俄比亚豆子", StringComparison.Ordinal);
                return Task.FromResult(PureModelResponse.FromText(
                    hasLongRunMemory ? "<say>带着长聊记忆的回答</say>" : "<say>刚醒来的回答</say>"));
            });

            var runner = new AuditionRunner(_ => probeClient);
            var scenes = new AuditionScene[]
            {
                new("long-1", "周末上午", "今天喝什么？"),
            };
            var models = new AuditionModelSpec[]
            {
                new() { Name = "SingleModel-Alpha", Model = "model-alpha", KeyEnv = "K" },
            };

            var output = await runner.RunAsync(persona, scenes, models, outDir, afterLogPath: logPath, shuffleSeed: 7);

            // 1. 原日志文件一字节未动
            var logBytesAfter = File.ReadAllBytes(logPath);
            Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(logBytesAfter)));

            // 2. 每个场景产出 2 份盲测回答（一份 fresh，一份 after），且 after 真的带上了日志最后一代的前缀与历史
            var scene = Assert.Single(output.Scenes);
            Assert.Equal(2, scene.Options.Count);
            Assert.Contains(scene.Options, o => o.SpokenText == "刚醒来的回答");
            Assert.Contains(scene.Options, o => o.SpokenText == "带着长聊记忆的回答");
            Assert.Contains(probeClient.Requests, r => r.Messages.Any(m => m.Content == "聊到第 2 代了"));
            Assert.Contains(probeClient.Requests, r => r.Messages.All(m => m.Content != "聊到第 2 代了"));

            // 3. 页面源码里绝不泄露模型名或 fresh/after 来源标签
            var html = File.ReadAllText(output.HtmlPath);
            Assert.DoesNotContain("SingleModel-Alpha", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("model-alpha", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"fresh\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"after\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("长聊之后", html, StringComparison.Ordinal);

            // 4. key.json 完整记录 fresh 与 after 对照
            Assert.True(output.Key.HasAfterLog);
            Assert.Contains(output.Key.Groups, g => g.Source == "fresh");
            Assert.Contains(output.Key.Groups, g => g.Source == "after");
        }
        finally { DeleteDir(dir); }
    }

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"amadeus-audition-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
