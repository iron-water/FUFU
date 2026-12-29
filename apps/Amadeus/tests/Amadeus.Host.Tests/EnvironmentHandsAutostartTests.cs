using System.Text.Json;
using Amadeus.Host.Autostart;
using Amadeus.Host.Hands;
using Amadeus.Host.Sensing;
using Amadeus.Mind;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Host.Tests;

public sealed class EnvironmentHandsAutostartTests
{
    [Fact]
    public async Task UnchangedIdleBucket_EmitsZeroExtraSceneLinesAcrossTenTurns_AndNeverExposesWindowTitle()
    {
        var current = new SceneSnapshot(IsLocked: false, IdleDuration: TimeSpan.FromSeconds(10), ForegroundProcessName: "Code.exe");
        var scene = new WindowsScene("他", () => current);
        var model = new ScriptedModelClient((_, _, _) =>
            Task.FromResult(PureModelResponse.FromText("<say>嗯。</say>")));

        using var mind = new AmadeusMind(new MindOptions
        {
            Persona = PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft),
            ModelClient = model,
            Scene = scene.GetSceneText,
        });

        // 连续 10 轮：无操作时间从 10s 变到 4m50s，仍在「在电脑前」同一档位，前台程序名不变
        for (var i = 1; i <= 10; i++)
        {
            current = new SceneSnapshot(false, TimeSpan.FromSeconds(i * 25), "Code.exe");
            await mind.ConverseAsync(new IncomingMessage($"t-{i}", "human", $"第{i}句"));
        }

        // 前缀里只有进程名「Code」（无路径、无扩展名、无窗口标题），连续十轮里 0 条新增环境注记
        var lastMessages = model.Requests[^1].Messages;
        Assert.Contains("前台是 Code。", lastMessages[0].Content);
        var extraSceneNotes = lastMessages
            .Skip(1)
            .Where(m => PromptSectionEngine.IsKernelNote(m) && (m.Content.Contains("电脑前") || m.Content.Contains("离开") || m.Content.Contains("锁着")))
            .ToArray();
        Assert.Empty(extraSceneNotes);

        // 跨档位到 6 分钟（离开了一会儿）与 65 分钟（离开很久了），才各补一条环境更新
        current = new SceneSnapshot(false, TimeSpan.FromMinutes(6), "Code.exe");
        await mind.ConverseAsync(new IncomingMessage("t-11", "human", "去倒杯水"));
        Assert.Contains(model.Requests[^1].Messages.Skip(1), m => PromptSectionEngine.IsKernelNote(m) && m.Content.Contains("离开了一会儿"));

        current = new SceneSnapshot(true, TimeSpan.FromMinutes(65), "SecretChatWindow");
        await mind.ConverseAsync(new IncomingMessage("t-12", "human", "回来了"));
        var lockedNote = model.Requests[^1].Messages.Last(PromptSectionEngine.IsKernelNote).Content;
        Assert.Contains("离开很久了，屏幕锁着。", lockedNote);
        Assert.DoesNotContain("SecretChatWindow", lockedNote);

        // 采集抛异常时返回 null，不影响她说话
        var faultyScene = new WindowsScene("他", () => throw new InvalidOperationException("win32 failure"));
        Assert.Null(faultyScene.GetSceneText());
    }

    [Fact]
    public async Task FuFuCodeTool_PreservesQuotesNewlinesAndLeadingDashesViaArgumentList_AndRejectsUnconfiguredProject()
    {
        var dir = HostTestPaths.CreateTempDir("hands-fufucode");
        try
        {
            var workspace = Path.Combine(dir, "workspace");
            var projDir = Path.Combine(dir, "demo-repo");
            Directory.CreateDirectory(projDir);

            string? capturedExe = null;
            IReadOnlyList<string>? capturedArgs = null;
            var toolkit = new HostHandToolkit(
                workspace,
                new Dictionary<string, ProjectHandConfig>
                {
                    ["demo"] = new ProjectHandConfig { Path = projDir, PermissionMode = "" }, // 空模式默认 plan
                    ["writable"] = new ProjectHandConfig { Path = projDir, PermissionMode = "edit" },
                },
                runner: (exe, args, _) =>
                {
                    capturedExe = exe;
                    capturedArgs = args.ToArray();
                    return Task.FromResult(new FuFuCodeInvocationResult(0, """{"ok":true}""", string.Empty));
                });

            // 1. 带双引号、单引号、换行符与前导 -- 的任务原样经 ArgumentList 传入，并在任务前加 "--"
            const string trickyTask = "--help\n请检查 \"Foo\" 与 'Bar' 的差异";
            var callJson = JsonSerializer.Serialize(new { project = "demo", task = trickyTask });
            var okRes = await toolkit.DispatchAsync(new PureToolCall("f1", HostHandToolkit.FuFuCodeToolName, callJson));
            Assert.True(okRes.Success);
            Assert.Equal("fufucode", capturedExe);
            Assert.NotNull(capturedArgs);
            Assert.Equal(
                ["--project", Path.GetFullPath(projDir), "--permission-mode", "plan", "--json", "--", trickyTask],
                capturedArgs);

            // 2. 配置里没有的项目被明确拒绝
            var badProjJson = JsonSerializer.Serialize(new { project = "secret-repo", task = "读文件" });
            var denied = await toolkit.DispatchAsync(new PureToolCall("f2", HostHandToolkit.FuFuCodeToolName, badProjJson));
            Assert.False(denied.Success);
            Assert.Contains("不在配置清单里", denied.Content);

            // 3. 小事工具：workspace 内读写正常，run_command 被拒绝，越界路径被拒绝
            File.WriteAllText(Path.Combine(workspace, "hello.txt"), "hi workspace");
            var readOk = await toolkit.DispatchAsync(new PureToolCall("r1", "read_file", """{"path":"hello.txt"}"""));
            Assert.True(readOk.Success);
            Assert.Contains("hi workspace", readOk.Content);

            var runDenied = await toolkit.DispatchAsync(new PureToolCall("c1", "run_command", """{"command":"echo nope"}"""));
            Assert.False(runDenied.Success);
            Assert.Contains("未绑定", runDenied.Content);

            var escapeDenied = await toolkit.DispatchAsync(new PureToolCall("r2", "read_file", """{"path":"../demo-repo/x.txt"}"""));
            Assert.False(escapeDenied.Success);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public void Autostart_TogglesOffOnOffUsingInjectedRegistryStoreWithoutTouchingRealRegistry()
    {
        var dir = HostTestPaths.CreateTempDir("autostart");
        try
        {
            var layout = new HostLayout(dir);
            var fakeRegistry = new FakeRunRegistryStore();
            var fakeExe = Path.Combine(dir, "Amadeus.Host.exe");
            File.WriteAllText(fakeExe, "stub");

            // 默认关
            var initial = AmadeusAutostart.GetStatus(layout, fakeRegistry, isWindowsOverride: true);
            Assert.True(initial.Supported);
            Assert.False(initial.Enabled);

            // on -> 写入 HKCU\...\Run
            var enabled = AmadeusAutostart.Enable(fakeExe, layout, fakeRegistry, isWindowsOverride: true);
            Assert.True(enabled.Enabled);
            Assert.Equal(@"HKCU\" + AmadeusAutostart.WindowsRunKey, enabled.Location);
            Assert.Contains($"\"{Path.GetFullPath(fakeExe)}\"", enabled.Command);
            Assert.Contains($"--home \"{Path.GetFullPath(layout.RootDir)}\"", enabled.Command);

            // off -> 删除
            var disabled = AmadeusAutostart.Disable(layout, fakeRegistry, isWindowsOverride: true);
            Assert.False(disabled.Enabled);
            Assert.Null(disabled.Command);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task SleepWakeCoalescing_MergesBacklogPerPlaceIntoOneTurnEach()
    {
        var dir = HostTestPaths.CreateTempDir("sleep-wake");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var groupA = new ChatPlace("tg:-1001", PlaceKind.Group, "群A");
            var groupB = new ChatPlace("tg:-1002", PlaceKind.Group, "群B");
            var config = new HostConfig
            {
                Owner = new OwnerConfig { Name = "他", TelegramId = 42 },
                Mind = new MindModelConfig { Api = "anthropic-messages", BaseUrl = "https://example.invalid", Model = "fake-model", KeyEnv = "K" },
                Telegram = new TelegramHostConfig { TokenEnv = "T", Groups = [new(-1001, "群A"), new(-1002, "群B")] },
            };
            var ownerPlace = config.BuildOwnerPlace();
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(PureModelResponse.FromText("<say>睡醒收到了。</say>")));

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);

            // 模拟休眠期间各场合积压多条消息
            for (var i = 1; i <= 5; i++)
            {
                var p = new ChatLine($"tg:42:{i}", ownerPlace, "42", "他", true, true, $"私聊积压{i}", clock.Now.AddMinutes(i), null);
                var ga = new ChatLine($"tg:-1001:{i}", groupA, "101", "甲", false, false, $"群A积压{i}", clock.Now.AddMinutes(i), null);
                var gb = new ChatLine($"tg:-1002:{i}", groupB, "102", "乙", false, false, $"群B积压{i}", clock.Now.AddMinutes(i), null);
                inbox.ArchiveIncoming(p, i);
                inbox.ArchiveIncoming(ga, 100 + i);
                inbox.ArchiveIncoming(gb, 200 + i);
                await host.EnqueueIncomingLineAsync(p);
                await host.EnqueueIncomingLineAsync(ga);
                await host.EnqueueIncomingLineAsync(gb);
            }

            // 电脑睡醒：三个场合共 15 条消息，按场合各合成 1 轮（共 3 轮，而非 15 轮）
            clock.Advance(TimeSpan.FromHours(2));
            var turns = await host.CoalesceBacklogAfterWakeAsync();
            Assert.Equal(3, turns);
            Assert.Equal(3, model.Requests.Count);
            Assert.Equal(0, inbox.Count(unreadOnly: true));
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    private sealed class FakeRunRegistryStore : IRunRegistryStore
    {
        private readonly Dictionary<(string Key, string Name), string> _values = [];
        public string? GetValue(string subKey, string name) => _values.TryGetValue((subKey, name), out var v) ? v : null;
        public void SetValue(string subKey, string name, string value) => _values[(subKey, name)] = value;
        public void DeleteValue(string subKey, string name) => _values.Remove((subKey, name));
    }
}
