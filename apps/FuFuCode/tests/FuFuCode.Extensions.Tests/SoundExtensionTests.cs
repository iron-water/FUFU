using System.Text;
using System.Text.Json;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.Sdk;
using FuFuCode.Extensions.Sound;
using Fumo.Extensions;
using Fumo.Kernel;

namespace FuFuCode.Extensions.Tests;

/// <summary>
/// 音效与提示音扩展（tool.sound）及共享声音库回归测试：
/// 覆盖内置与用户自定义（.wav / .json 合成配方 / catalog.json / 伴随 .json）热加载、
/// 损坏 WAV 与越界防护、总静音服从、防刷屏冷却、跨进程指纹去重、OnDemand 动态手册与 ExtensionRuntime 启停。
/// </summary>
internal static class SoundExtensionTests
{
    public static async Task RunAsync(Checks checks)
    {
        var previousSuppress = SoundLibrary.SuppressPlaybackForTests;
        SoundLibrary.SuppressPlaybackForTests = true;
        try
        {
            TestBuiltinAndCustomDiscovery(checks);
            TestCrossProcessGateAndMute(checks);
            await TestSoundToolExecutionAsync(checks);
            await TestExtensionRuntimeLifecycleAsync(checks);
        }
        finally
        {
            SoundLibrary.SuppressPlaybackForTests = previousSuppress;
            SoundLibrary.InvalidateCache();
        }
    }

    private static void TestBuiltinAndCustomDiscovery(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-sound-lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 1) Builtin catalog + note frequency parser + WAV header
            var builtins = SoundLibrary.ListTimbres(root, includeOff: false);
            checks.Equal(8, builtins.Count, "默认内置 8 种音色");
            checks.Check(builtins.All(b => b.Source == SoundPresetSource.Builtin && b.Playable), "所有内置音色均标记可播放");
            checks.Check(SoundLibrary.TryParseNoteFrequency("A4", out var a4) && Math.Abs(a4 - 440.0) < 0.05, "音名 A4 等于 440Hz");
            checks.Check(SoundLibrary.TryParseNoteFrequency("C5", out var c5) && Math.Abs(c5 - 523.25) < 0.1, "音名 C5 解析正确");
            checks.Check(!SoundLibrary.TryParseNoteFrequency("Z9", out _), "非法音名被拒绝");

            // 2) Hot-reload custom .wav + sidecar .json + custom .json recipe + corrupt .wav rejection
            var soundsDir = SoundLibrary.DefaultCustomSoundsDirectory(root);
            Directory.CreateDirectory(soundsDir);

            var validWav = SoundLibrary.SynthesizeWav("ping");
            File.WriteAllBytes(Path.Combine(soundsDir, "laser_ok.wav"), validWav);
            File.WriteAllText(Path.Combine(soundsDir, "laser_ok.json"), """
                {
                  "label": "激光完成",
                  "description": "短促科幻提示，适合编译通过",
                  "tags": ["custom", "build", "scifi"]
                }
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(soundsDir, "fanfare.json"), """
                {
                  "id": "fanfare",
                  "label": "胜利号角",
                  "description": "上行 C5→E5→G5→C6 四音",
                  "tags": ["celebrate", "milestone"],
                  "durationSec": 0.45,
                  "notes": [
                    { "note": "C5", "start": 0.0, "duration": 0.12, "gain": 0.35, "wave": "bell" },
                    { "note": "E5", "start": 0.1, "duration": 0.14, "gain": 0.35, "wave": "bell" },
                    { "note": "G5", "start": 0.2, "duration": 0.16, "gain": 0.38, "wave": "bell" },
                    { "note": "C6", "start": 0.3, "duration": 0.15, "gain": 0.42, "wave": "bell" }
                  ]
                }
                """, new UTF8Encoding(false));

            // Corrupt WAV must be flagged non-playable, never crash discovery.
            File.WriteAllBytes(Path.Combine(soundsDir, "broken.wav"), Encoding.ASCII.GetBytes("NOT-A-WAVE-FILE"));

            // catalog.json referencing another wav file
            File.WriteAllBytes(Path.Combine(soundsDir, "raw_ping.wav"), validWav);
            File.WriteAllText(Path.Combine(soundsDir, "catalog.json"), """
                {
                  "sounds": [
                    { "id": "cat_bell", "file": "raw_ping.wav", "label": "清单铜铃", "description": "来自 catalog.json 的描述", "tags": ["manifest"] }
                  ]
                }
                """, new UTF8Encoding(false));

            var merged = SoundLibrary.ListTimbres(root, includeOff: false);
            checks.Check(merged.Any(t => t.Id == "laser_ok" && t.Label == "激光完成" && t.Source == SoundPresetSource.CustomWav && t.Playable),
                "自定义 .wav + 伴随 .json 热加载成功");
            checks.Check(merged.Any(t => t.Id == "fanfare" && t.Label == "胜利号角" && t.Source == SoundPresetSource.CustomRecipe && t.Playable),
                "自定义 .json 合成配方热加载成功");
            checks.Check(merged.Any(t => t.Id == "cat_bell" && t.Label == "清单铜铃" && t.Source == SoundPresetSource.CustomWav && t.Playable),
                "catalog.json 映射自定义音频元数据成功");
            var broken = merged.FirstOrDefault(t => t.Id == "broken");
            checks.Check(broken is not null && !broken.Playable && !string.IsNullOrWhiteSpace(broken.UnavailableReason),
                "损坏 WAV 诚实标记为不可播放且附带原因");

            var recipeWav = SoundLibrary.SynthesizeWav("fanfare", root);
            checks.Check(recipeWav.Length > 44 && Encoding.ASCII.GetString(recipeWav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(recipeWav, 8, 4) == "WAVE",
                "自定义 JSON 配方可合成为有效 RIFF/WAVE PCM");

            // Play custom recipe & custom wav succeed under test suppression
            var playCustom = SoundLibrary.PlayDetailed("fanfare", root);
            checks.Check(playCustom.Played && playCustom.Status == "played" && playCustom.TimbreId == "fanfare",
                "自定义配方音色播放成功");
            var playBroken = SoundLibrary.PlayDetailed("broken", root);
            checks.Check(!playBroken.Played && playBroken.Status == "unavailable",
                "损坏 WAV 播放返回 unavailable 而不静默成功");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void TestCrossProcessGateAndMute(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-sound-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Master mute reads <dataRoot>/fui/settings.json notificationSound
            checks.Check(!SoundPlaybackGate.IsMasterSoundMuted(root, new Dictionary<string, string?>()),
                "无 settings.json 时默认不静音");
            var fuiDir = Directory.CreateDirectory(Path.Combine(root, "fui")).FullName;
            File.WriteAllText(Path.Combine(fuiDir, "settings.json"), """{"notificationSound": false}""");
            checks.Check(SoundPlaybackGate.IsMasterSoundMuted(root, new Dictionary<string, string?>()),
                "notificationSound=false 时统一视为总静音");
            File.WriteAllText(Path.Combine(fuiDir, "settings.json"), """{"notificationSound": true}""");
            checks.Check(!SoundPlaybackGate.IsMasterSoundMuted(root, new Dictionary<string, string?>()),
                "notificationSound=true 时解除总静音");
            checks.Check(SoundPlaybackGate.IsMasterSoundMuted(root, new Dictionary<string, string?> { ["FUI_NOTIFICATIONS"] = "off" }),
                "FUI_NOTIFICATIONS=off 强制静音");

            // Cross-process fingerprint dedup + independent channels
            const long t0 = 10_000;
            checks.Check(SoundPlaybackGate.TryAcquireSlot(root, "fui:Attention", 1200, "labmem:t1/d1", 1500, nowUtcMs: t0),
                "首次事件指纹获取播报槽位成功");
            checks.Check(!SoundPlaybackGate.TryAcquireSlot(root, "fui:Attention", 1200, "labmem:t1/d1", 1500, nowUtcMs: t0 + 100),
                "相同事件指纹在去重窗内被拦截（多开窗口不叠响）");
            checks.Check(SoundPlaybackGate.TryAcquireSlot(root, "fui:Error", 1200, "turn:s1:Failed", 1500, nowUtcMs: t0 + 120),
                "不同事件通道与指纹可正常通过");
            checks.Check(SoundPlaybackGate.TryAcquireSlot(root, "fui:Attention", 1200, "labmem:t1/d2", 1500, nowUtcMs: t0 + 1300),
                "超过冷却窗后的新事件重新放行");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task TestSoundToolExecutionAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-sound-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var soundsDir = SoundLibrary.DefaultCustomSoundsDirectory(root);
            Directory.CreateDirectory(soundsDir);
            File.WriteAllText(Path.Combine(soundsDir, "victory.json"), """
                {
                  "id": "victory",
                  "label": "凯旋",
                  "description": "自定义凯旋音色",
                  "tags": ["custom", "win"],
                  "durationSec": 0.3,
                  "notes": [{ "note": "C6", "start": 0.0, "duration": 0.25, "gain": 0.4, "wave": "bell" }]
                }
                """, new UTF8Encoding(false));

            var played = new List<string>();
            var muted = false;
            var clock = 100_000L;
            var tools = new SoundTools(
                root,
                cooldownMs: 1500,
                player: (id, _) =>
                {
                    played.Add(id);
                    return new SoundPlayResult(true, "played", id, SoundLibrary.LabelFor(id, root));
                },
                isMuted: () => muted,
                clockUtcMs: () => clock);

            var cap = tools.Capabilities.Single();
            var issues = ToolContractValidator.Validate(cap.Descriptor);
            checks.Equal(0, issues.Count,
                "sound 工具通过 ToolContractValidator 契约守卫：" +
                string.Join(" | ", issues.Select(i => $"{i.RuleId}: {i.Message}")));

            // Dynamic OnDemand guide reflects custom timbres without mutating top-level schema
            var guide = cap.Descriptor.Prompt?.BuildGuide?.Invoke(new PromptGuideContext("sound")) ?? "";
            checks.Check(guide.Contains("`victory` (凯旋) (自定义)", StringComparison.Ordinal),
                "OnDemand 动态手册包含用户自定义音色");

            // 1) action=list
            var listRes = await cap.Execute(new PureToolCall("c1", "sound", """{"action":"list"}"""), CancellationToken.None);
            checks.Check(listRes.Success, "sound(list) 成功");
            using (var doc = JsonDocument.Parse(listRes.Content))
            {
                checks.Equal(9, doc.RootElement.GetProperty("count").GetInt32(), "list 返回 8 内置 + 1 自定义 = 9 种");
                checks.Equal(1, doc.RootElement.GetProperty("customCount").GetInt32(), "list 正确统计 customCount=1");
            }

            // 2) action=play custom timbre
            var playRes = await cap.Execute(new PureToolCall("c2", "sound", """{"action":"play","timbre":"victory","reason":"全部测试通过"}"""), CancellationToken.None);
            checks.Check(playRes.Success, "sound(play, victory) 成功");
            checks.Check(played.Count == 1 && played[0] == "victory", "触发自定义音色播放");
            checks.Check(playRes.Content.Contains("\"played\":true", StringComparison.Ordinal), "返回 played=true");

            // 3) cooldown throttle within 1500ms
            clock += 200;
            var throttledRes = await cap.Execute(new PureToolCall("c3", "sound", """{"action":"play","timbre":"chime"}"""), CancellationToken.None);
            checks.Check(throttledRes.Success, "冷却跳过返回成功态结构化说明");
            checks.Check(throttledRes.Content.Contains("\"status\":\"throttled\"", StringComparison.Ordinal), "短时间连播被防刷屏冷却拦截");
            checks.Equal(1, played.Count, "冷却期间不重复触发播放器");

            // 4) after cooldown, master mute blocks playback honestly
            clock += 2000;
            muted = true;
            var mutedRes = await cap.Execute(new PureToolCall("c4", "sound", """{"action":"play","timbre":"chord"}"""), CancellationToken.None);
            checks.Check(mutedRes.Success && mutedRes.Content.Contains("\"status\":\"muted\"", StringComparison.Ordinal),
                "总静音时返回 status=muted 且不发声");
            checks.Equal(1, played.Count, "静音期间不调用播放器");

            // 5) unknown timbre returns clean error with available ids
            muted = false;
            var invalidRes = await cap.Execute(new PureToolCall("c5", "sound", """{"action":"play","timbre":"nonexistent_xyz"}"""), CancellationToken.None);
            checks.Check(!invalidRes.Success && invalidRes.Content.Contains("victory", StringComparison.Ordinal),
                "未知音色报错并列出可用音色");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task TestExtensionRuntimeLifecycleAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-sound-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            var pkgDir = Directory.CreateDirectory(Path.Combine(extRoot, "tool.sound")).FullName;
            var manifestSrc = Path.Combine(FindRepoRoot(), "extensions", "fufucode", "sound", "manifest.json");
            File.Copy(manifestSrc, Path.Combine(pkgDir, "manifest.json"), overwrite: true);

            await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
            {
                DataRoot = dataRoot,
                Face = null,
                Roots = [extRoot],
                WatchState = false,
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tool.sound"] = () => [new SoundExtension()],
                },
            });
            await runtime.StartAsync(root);

            checks.Check(runtime.IsActive("tool.sound"), "tool.sound 默认启用并激活");
            checks.Check(runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "sound"), "激活后注册 sound 工具");
            checks.Check(runtime.ComposePrompt() is null, "tool.sound 不向静态系统提示词注入易变音色列表（保护前缀缓存）");
            var panel = runtime.Panels.For("tool.sound").FirstOrDefault(p => p.PanelId == "sound");
            checks.Check(panel is not null && !panel.IsSidebarPanel, "激活后注册 sound 扩展详情面板且不占用侧栏");

            // Panel init-dir action creates <dataRoot>/sounds/example-recipe.json.sample
            var snap = panel!.BuildSnapshot();
            var initAction = snap.Actions.FirstOrDefault(a => a.Id == "init-dir");
            checks.Check(initAction is not null, "面板提供 init-dir 动作");
            var initMsg = await initAction!.ExecuteAsync(CancellationToken.None);
            checks.Check(File.Exists(Path.Combine(SoundLibrary.DefaultCustomSoundsDirectory(dataRoot), "example-recipe.json.sample")),
                "init-dir 生成示例配方文件：" + initMsg);

            // Disable withdraws tool and panel cleanly
            await runtime.SetEnabledAsync("tool.sound", false);
            checks.Check(!runtime.IsActive("tool.sound"), "停用后退出 Active");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "sound"), "停用后自动撤回 sound 工具");
            checks.Check(runtime.Panels.For("tool.sound").Count == 0, "停用后自动撤回 sound 面板");

            // Re-enable restores tool and panel
            await runtime.SetEnabledAsync("tool.sound", true);
            checks.Check(runtime.IsActive("tool.sound"), "重新启用后恢复 Active");
            checks.Check(runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "sound"), "重新启用后恢复 sound 工具");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Fufu.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("未找到仓库根目录（Fufu.slnx）。");
    }
}
