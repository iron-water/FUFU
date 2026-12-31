using System.Globalization;
using System.Text;
using System.Text.Json;
using FuFuCode.Extensions.Sdk;
using Fumo.Extensions;
using Fumo.Kernel;

namespace FuFuCode.Extensions.Sound;

public sealed record SoundPlayHistoryEntry(
    DateTimeOffset At,
    string TimbreId,
    string Label,
    string Status,
    string? Reason);

/// <summary>
/// 模型提示音工具（<c>sound</c>）：
/// 支持 <c>action="list"</c> 动态浏览内置与用户自定义音色库，以及 <c>action="play"</c> 按当前语境自由挑选音色播报。
/// 严格服从人类总静音开关、跨进程防刷屏冷却，不改写顶层工具声明以保护前缀缓存。
/// </summary>
public sealed class SoundTools : ICapabilityProvider
{
    public const string ExtensionOrigin = "tool.sound";
    public const string SoundToolName = "sound";
    public const int DefaultCooldownMs = 1500;

    private const string SoundToolDescription =
        "列出或播放提示音。action=\"list\" 查看全部内置与用户自定义音色及语义标签；action=\"play\" 按当前语境自由挑选 timbre 播放提醒。";

    private const string SoundToolSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"play\"],\"description\":\"list 查看可用音色与语义标签；play 播放指定音色（传 timbre 时默认 play，省略默认 list）\"}," +
        "\"timbre\":{\"type\":\"string\",\"description\":\"音色 ID 或中文名（如 chime / chord / glass / ping / alert 或自定义音色名）\"}," +
        "\"reason\":{\"type\":\"string\",\"description\":\"可选简短播报原因（用于界面卡片展示，如“构建与全量测试通过”）\"}" +
        "}}";

    private readonly string? _dataRoot;
    private readonly int _cooldownMs;
    private readonly Func<string, bool, SoundPlayResult>? _customPlayer;
    private readonly Func<bool>? _muteCheck;
    private readonly Func<long>? _clockUtcMs;
    private readonly Lock _historyGate = new();
    private SoundPlayHistoryEntry? _lastPlay;
    private int _playedCount;

    public SoundTools(
        string? dataRoot,
        int cooldownMs = DefaultCooldownMs,
        Func<string, bool, SoundPlayResult>? player = null,
        Func<bool>? isMuted = null,
        Func<long>? clockUtcMs = null)
    {
        _dataRoot = dataRoot;
        _cooldownMs = Math.Max(0, cooldownMs);
        _customPlayer = player;
        _muteCheck = isMuted;
        _clockUtcMs = clockUtcMs;
    }

    public SoundPlayHistoryEntry? LastPlay
    {
        get { lock (_historyGate) return _lastPlay; }
    }

    public int PlayedCount
    {
        get { lock (_historyGate) return _playedCount; }
    }

    public IEnumerable<Capability> Capabilities => [BuildCapability()];

    private Capability BuildCapability()
    {
        var prompt = new CapabilityPromptMetadata(
            Group: "ext:sound",
            GroupTitle: "音效与提示音扩展",
            GuideKey: "ext.sound",
            GuideTitle: "音效与提示音（sound）",
            BuildGuide: _ => BuildOnDemandGuide());
        return ExtensionToolScopeExtensions.Tool(
            SoundToolName,
            SoundToolDescription,
            SoundToolSchema,
            ExecuteAsync,
            effects: ToolEffect.Unknown,
            origin: ExtensionOrigin,
            prompt: prompt);
    }

    private string BuildOnDemandGuide()
    {
        var timbres = SoundLibrary.ListTimbres(_dataRoot, includeOff: false);
        var customDir = string.IsNullOrWhiteSpace(_dataRoot)
            ? "<dataRoot>/sounds"
            : SoundLibrary.DefaultCustomSoundsDirectory(_dataRoot);
        var sb = new StringBuilder(512);
        sb.AppendLine("可按当前任务语境与紧急度自由挑选音色提醒用户（无需每轮都响，建议在重要里程碑、需要关注或回合收尾时使用；若本轮主动播过音，FUI 回合结束会自动跳过默认完成音避免重响）：");
        foreach (var t in timbres)
        {
            if (!t.Playable) continue;
            var tagText = t.Tags.Count > 0 ? $" [{string.Join(", ", t.Tags)}]" : "";
            var customMark = t.Source == SoundPresetSource.Builtin ? "" : " (自定义)";
            sb.Append("- `").Append(t.Id).Append("` (").Append(t.Label).Append(')').Append(customMark).Append(tagText)
              .Append(": ").AppendLine(t.Description);
        }
        sb.Append("用户可随时将 `.wav` 或 `.json` 配方放入 `").Append(customDir).Append("` 扩充音色，调 `sound(action=\"list\")` 可实时查看最新清单。");
        return sb.ToString().TrimEnd();
    }

    private Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? action = null;
        string? timbre = null;
        string? reason = null;

        try
        {
            var rawArgs = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
            using var doc = JsonDocument.Parse(rawArgs);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Task.FromResult(new PureToolResult(call.Id, false, "参数错误：需要 JSON 对象。"));
            var root = doc.RootElement;
            action = ReadString(root, "action");
            timbre = ReadString(root, "timbre") ?? ReadString(root, "sound") ?? ReadString(root, "id");
            reason = ReadString(root, "reason") ?? ReadString(root, "message");
        }
        catch (JsonException ex)
        {
            return Task.FromResult(new PureToolResult(call.Id, false, $"参数不是合法 JSON：{ex.Message}"));
        }

        var resolvedAction = string.IsNullOrWhiteSpace(action)
            ? (string.IsNullOrWhiteSpace(timbre) ? "list" : "play")
            : action.Trim().ToLowerInvariant();

        return resolvedAction switch
        {
            "list" or "catalog" or "ls" => Task.FromResult(HandleList(call.Id)),
            "play" or "ring" or "chime" => Task.FromResult(HandlePlay(call.Id, timbre, reason)),
            _ => Task.FromResult(new PureToolResult(call.Id, false,
                $"未知 action：'{resolvedAction}'（可选：\"list\" 或 \"play\"）。"))
        };
    }

    private PureToolResult HandleList(string callId)
    {
        var timbres = SoundLibrary.ListTimbres(_dataRoot, includeOff: false);
        var muted = IsMuted();
        var customDir = string.IsNullOrWhiteSpace(_dataRoot)
            ? null
            : SoundLibrary.DefaultCustomSoundsDirectory(_dataRoot);
        var payload = new
        {
            status = "ok",
            muted,
            supported = _customPlayer is not null || SoundLibrary.IsSupported,
            soundsDirectory = customDir,
            customHowTo = "将 .wav 音频或 .json 合成配方放入 soundsDirectory 即可热加载，支持同名 .json 或 catalog.json 补充 label/description/tags。",
            count = timbres.Count,
            customCount = timbres.Count(t => t.Source != SoundPresetSource.Builtin),
            timbres = timbres.Select(t => new
            {
                id = t.Id,
                label = t.Label,
                description = t.Description,
                tags = t.Tags,
                source = t.Source switch
                {
                    SoundPresetSource.Builtin => "builtin",
                    SoundPresetSource.CustomWav => "custom_wav",
                    SoundPresetSource.CustomRecipe => "custom_recipe",
                    SoundPresetSource.CustomExternal => "custom_external",
                    _ => "unknown"
                },
                playable = _customPlayer is not null ? (t.Playable || t.Source == SoundPresetSource.Builtin) : t.Playable,
                unavailableReason = t.UnavailableReason
            }).ToArray()
        };
        return new PureToolResult(callId, true, JsonSerializer.Serialize(payload));
    }

    private PureToolResult HandlePlay(string callId, string? requestedTimbre, string? reason)
    {
        if (string.IsNullOrWhiteSpace(requestedTimbre))
        {
            var ids = string.Join(", ", SoundLibrary.ListTimbres(_dataRoot, includeOff: false).Select(t => t.Id));
            return new PureToolResult(callId, false, $"缺少 timbre 参数。请指定音色 ID（可选：{ids}），或先调用 action=\"list\" 查看说明。");
        }

        if (!SoundLibrary.TryResolveTimbre(requestedTimbre, out var resolved, _dataRoot, allowOff: true))
        {
            var ids = string.Join(", ", SoundLibrary.ListTimbres(_dataRoot, includeOff: false).Select(t => t.Id));
            return new PureToolResult(callId, false, $"未找到音色 '{requestedTimbre}'。可用音色：{ids}（调用 action=\"list\" 查看详情）。");
        }

        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (resolved.Id == SoundLibrary.OffId)
        {
            RecordPlay(resolved.Id, resolved.Label, "muted", cleanReason);
            return new PureToolResult(callId, true, JsonSerializer.Serialize(new
            {
                status = "muted",
                played = false,
                timbre = resolved.Id,
                label = resolved.Label,
                reason = cleanReason,
                detail = "已按要求静音（off）。"
            }));
        }

        if (IsMuted())
        {
            RecordPlay(resolved.Id, resolved.Label, "muted", cleanReason);
            return new PureToolResult(callId, true, JsonSerializer.Serialize(new
            {
                status = "muted",
                played = false,
                timbre = resolved.Id,
                label = resolved.Label,
                reason = cleanReason,
                detail = "用户已关闭提示音总开关或环境变量静音，未发声。"
            }));
        }

        if (_customPlayer is null && !resolved.Playable)
        {
            RecordPlay(resolved.Id, resolved.Label, "unavailable", cleanReason);
            return new PureToolResult(callId, false, JsonSerializer.Serialize(new
            {
                status = "unavailable",
                played = false,
                timbre = resolved.Id,
                label = resolved.Label,
                detail = resolved.UnavailableReason ?? "当前环境不支持播放此音色。"
            }));
        }

        var nowMs = _clockUtcMs?.Invoke();
        if (!SoundPlaybackGate.TryAcquireSlot(
                _dataRoot,
                channelKey: "model:sound",
                channelCooldownMs: _cooldownMs,
                isModelPlay: true,
                timbreId: resolved.Id,
                nowUtcMs: nowMs))
        {
            RecordPlay(resolved.Id, resolved.Label, "throttled", cleanReason);
            return new PureToolResult(callId, true, JsonSerializer.Serialize(new
            {
                status = "throttled",
                played = false,
                timbre = resolved.Id,
                label = resolved.Label,
                reason = cleanReason,
                detail = $"处于防刷屏冷却期内（{_cooldownMs}ms），本次跳过播放。"
            }));
        }

        var playResult = _customPlayer is not null
            ? _customPlayer(resolved.Id, false)
            : SoundLibrary.PlayDetailed(resolved.Id, _dataRoot, synchronous: false);

        RecordPlay(resolved.Id, resolved.Label, playResult.Status, cleanReason);
        if (!playResult.Played)
        {
            return new PureToolResult(callId, false, JsonSerializer.Serialize(new
            {
                status = playResult.Status,
                played = false,
                timbre = resolved.Id,
                label = resolved.Label,
                detail = playResult.Detail ?? "音频播放失败。"
            }));
        }

        return new PureToolResult(callId, true, JsonSerializer.Serialize(new
        {
            status = "played",
            played = true,
            timbre = resolved.Id,
            label = resolved.Label,
            source = resolved.Source switch
            {
                SoundPresetSource.Builtin => "builtin",
                SoundPresetSource.CustomWav => "custom_wav",
                SoundPresetSource.CustomRecipe => "custom_recipe",
                SoundPresetSource.CustomExternal => "custom_external",
                _ => "unknown"
            },
            reason = cleanReason
        }));
    }

    private bool IsMuted() =>
        _muteCheck is not null
            ? _muteCheck()
            : SoundPlaybackGate.IsMasterSoundMuted(_dataRoot);

    private void RecordPlay(string timbreId, string label, string status, string? reason)
    {
        lock (_historyGate)
        {
            _lastPlay = new SoundPlayHistoryEntry(DateTimeOffset.Now, timbreId, label, status, reason);
            if (string.Equals(status, "played", StringComparison.Ordinal))
                _playedCount++;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;
}

/// <summary>音效与提示音扩展入口（tool.sound）。</summary>
public sealed class SoundExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataRoot = scope.Context.DataRoot;
        var tools = new SoundTools(dataRoot);
        scope.AddTools(tools);
        scope.AddPanel(new ExtensionPanel(
            PanelId: "sound",
            Title: "音效与提示音",
            BuildSnapshot: () => BuildSnapshot(dataRoot, tools),
            Sidebar: new SidebarPanelOptions(ShowInSidebar: false, Order: 92)));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(string dataRoot, SoundTools tools)
    {
        var all = SoundLibrary.ListTimbres(dataRoot, includeOff: false);
        var builtinCount = all.Count(t => t.Source == SoundPresetSource.Builtin);
        var custom = all.Where(t => t.Source != SoundPresetSource.Builtin).ToArray();
        var muted = SoundPlaybackGate.IsMasterSoundMuted(dataRoot);
        var customDir = SoundLibrary.DefaultCustomSoundsDirectory(dataRoot);

        var state = !SoundLibrary.IsSupported
            ? "当前平台无音频播放器"
            : muted
                ? "已静音（服从总提示音开关）"
                : "已就绪";

        var metrics = new List<ExtensionPanelMetric>
        {
            new("状态", state),
            new("内置音色", builtinCount.ToString(CultureInfo.InvariantCulture)),
            new("自定义音色", custom.Length.ToString(CultureInfo.InvariantCulture)),
            new("本进程播报", tools.PlayedCount.ToString(CultureInfo.InvariantCulture)),
            new("音色目录", customDir)
        };

        var rows = new List<string>
        {
            "自定义方式：将 .wav 或 .json 合成配方放入音色目录即可热识别，无需重启或重编。",
        };
        if (custom.Length > 0)
        {
            var preview = string.Join(" · ", custom.Take(8).Select(t =>
                t.Playable ? $"{t.Label}({t.Id})" : $"{t.Label}({t.Id}·不可用)"));
            if (custom.Length > 8) preview += $" 等 {custom.Length} 种";
            rows.Add("自定义音色：" + preview);
        }
        else
        {
            rows.Add("自定义音色：暂无（可点「初始化目录」生成示例配方）。");
        }

        if (tools.LastPlay is { } last)
        {
            var reasonPart = string.IsNullOrWhiteSpace(last.Reason) ? "" : $" · {last.Reason}";
            rows.Add($"最近播报：[{last.At:HH:mm:ss}] {last.Label} ({last.TimbreId}) · {last.Status}{reasonPart}");
        }

        var actions = new List<ExtensionPanelAction>
        {
            new("rescan", "刷新音色目录", _ =>
            {
                SoundLibrary.InvalidateCache();
                var refreshed = SoundLibrary.ListTimbres(dataRoot, includeOff: false);
                var c = refreshed.Count(t => t.Source != SoundPresetSource.Builtin);
                return ValueTask.FromResult($"已刷新音色库：内置 {refreshed.Count - c} 种，自定义 {c} 种。");
            }),
            new("init-dir", "初始化自定义目录与示例配方", _ =>
            {
                var dir = SoundLibrary.EnsureCustomSoundsDirectoryWithExample(dataRoot);
                SoundLibrary.InvalidateCache();
                return ValueTask.FromResult($"已就绪：{dir}（已生成 example-recipe.json.sample，改名为 .json 即可生效）。");
            }),
            new("audition", "试听默认风铃", _ =>
            {
                if (SoundPlaybackGate.IsMasterSoundMuted(dataRoot))
                    return ValueTask.FromResult("当前处于总静音状态（notificationSound=false 或环境变量静音）。");
                var r = SoundLibrary.PlayDetailed(SoundLibrary.DefaultCompleteId, dataRoot, synchronous: false);
                return ValueTask.FromResult(r.Played ? $"已播放：{r.Label} ({r.TimbreId})" : $"播放失败：{r.Detail}");
            })
        };

        return new ExtensionPanelSnapshot(
            "音效与提示音",
            metrics,
            rows,
            actions,
            Badge: all.Count.ToString(CultureInfo.InvariantCulture));
    }
}
