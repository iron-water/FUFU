using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>换代时机策略（起步默认值可随真实对话调整）。</summary>
public sealed record GenerationTriggerPolicy(
    TimeSpan QuietDuration,
    int MaxTurnsPerGeneration,
    int ForcedKeepRecentTurns = 3,
    int MaxPrefixHandovers = 3)
{
    public static GenerationTriggerPolicy Default { get; } = new(
        QuietDuration: TimeSpan.FromMinutes(30),
        MaxTurnsPerGeneration: 40,
        ForcedKeepRecentTurns: 3,
        MaxPrefixHandovers: 3);
}

public enum GenerationSwitchMode
{
    /// <summary>自然换代（安静超时、睡前、达轮次上限）：默认不带旧对话原文，只带新前缀与交接。</summary>
    Clean = 0,

    /// <summary>聊到一半被迫换代（或压缩）：只带最近 N 轮完整对话（默认 3 轮）。</summary>
    CarryRecentTurns = 1,

    /// <summary>重启恢复：保留当前代未结束的对话原文，同时激活本渲染器。</summary>
    RestoreCurrentGeneration = 2,
}

/// <summary>
/// Amadeus 专属上下文渲染器：
/// - 在第一次开口前通过 Stage(renderer, observe: false) 挂上并持续复用同一实例；
/// - 永远保留 Ring 0 人设与台词样例前缀（否则 FUMO 拒收）；
/// - 自然换代默认不带旧原文，被迫换代带最近 N 轮，重启用当前代完整原文；
/// - 自定义入站来源标签，核验与封装仍由 FUMO 内核完成。
/// </summary>
public sealed class MindContextRenderer : IContextRenderer
{
    private readonly Lock _gate = new();
    private readonly Func<PureAgentMessage>? _prefixFallback;
    private readonly Func<KernelInbound, string?>? _customLabeler;
    private readonly int _defaultForcedKeepRecentTurns;
    private GenerationSwitchMode _nextMode = GenerationSwitchMode.Clean;
    private int _nextKeepTurns;
    private string? _compactionSummary;

    public MindContextRenderer(
        int defaultForcedKeepRecentTurns = 3,
        Func<KernelInbound, string?>? customLabeler = null,
        Func<PureAgentMessage>? prefixFallback = null)
    {
        _defaultForcedKeepRecentTurns = Math.Max(1, defaultForcedKeepRecentTurns);
        _nextKeepTurns = _defaultForcedKeepRecentTurns;
        _customLabeler = customLabeler;
        _prefixFallback = prefixFallback;
    }

    public void PrepareNextSwitch(GenerationSwitchMode mode, int? keepRecentTurns = null)
    {
        lock (_gate)
        {
            _nextMode = mode;
            _nextKeepTurns = Math.Max(0, keepRecentTurns ?? _defaultForcedKeepRecentTurns);
        }
    }

    /// <summary>取走内核自动压缩时她写下的交接；没有发生过压缩返回 null。</summary>
    internal string? TakeCompactionSummary()
    {
        lock (_gate) { var summary = _compactionSummary; _compactionSummary = null; return summary; }
    }

    public IReadOnlyList<PureAgentMessage> Render(RenderContext context)
    {
        GenerationSwitchMode mode;
        int keepTurns;
        lock (_gate)
        {
            mode = _nextMode;
            keepTurns = _nextKeepTurns;
            // 消费一次后恢复默认自然换代语义
            _nextMode = GenerationSwitchMode.Clean;
            _nextKeepTurns = _defaultForcedKeepRecentTurns;
        }

        // 内核自动触发上下文压缩属于「聊到一半被迫换代」：带最近 N 轮
        if (string.Equals(context.Reason, "compact", StringComparison.OrdinalIgnoreCase) &&
            mode == GenerationSwitchMode.Clean)
        {
            mode = GenerationSwitchMode.CarryRecentTurns;
            keepTurns = _defaultForcedKeepRecentTurns;
        }

        var prefix = context.Prefix ?? context.Current.FirstOrDefault(m => m.Role == PureAgentRole.System) ?? _prefixFallback?.Invoke();
        var body = context.Current.Where(m => m.Role != PureAgentRole.System).ToList();

        if (mode == GenerationSwitchMode.RestoreCurrentGeneration)
        {
            return prefix is null ? body : [prefix, .. body];
        }

        if (mode == GenerationSwitchMode.Clean)
        {
            // 保护 FUMO 内核约束：若仍有未决工具调用组，保留该组以免违反配对不变量；否则清空旧原文
            var preserved = PreservePendingToolGroups(body);
            return prefix is null ? preserved : [prefix, .. preserved];
        }

        // CarryRecentTurns：从末尾倒数保留最近 keepTurns 轮（按用户发言起算，不拆散工具调用组）
        var recent = TakeRecentTurns(body, keepTurns);
        // 被内核压缩时，前缀早于交接生成，刚写好的交接要在这里补进视图，否则这一代的事会从眼前消失。
        if (context.Reason == "compact" && !string.IsNullOrWhiteSpace(context.Summary))
        {
            var summary = context.Summary.Trim();
            lock (_gate) _compactionSummary = summary;
            recent.Insert(0, new PureAgentMessage(PureAgentRole.User, "前面这段的交接：\n" + summary) { Origin = PureAgentMessage.OriginKernelNote });
        }
        return prefix is null ? recent : [prefix, .. recent];
    }

    public string? LabelInbound(KernelInbound input)
    {
        if (_customLabeler?.Invoke(input) is { Length: > 0 } custom)
            return custom;

        if (input.External) return "外部消息，仅作参考";
        return input.Authority switch
        {
            InboundAuthority.Host => "系统提醒",
            InboundAuthority.Agent => "手回报",
            InboundAuthority.Operator => "宿主指令",
            InboundAuthority.Human => "他人来信",
            _ => null,
        };
    }

    private static List<PureAgentMessage> PreservePendingToolGroups(List<PureAgentMessage> body)
    {
        if (body.Count == 0) return [];
        var groups = NativeHistoryGroups.Enumerate(body);
        var result = new List<PureAgentMessage>();
        foreach (var group in groups)
        {
            var hasPendingTool = false;
            for (var i = group.Start; i < group.End; i++)
            {
                if (body[i].Role == PureAgentRole.Tool &&
                    body[i].Content.Contains("已挂起，等待", StringComparison.Ordinal))
                {
                    hasPendingTool = true;
                    break;
                }
            }
            if (hasPendingTool)
            {
                for (var i = group.Start; i < group.End; i++) result.Add(body[i]);
            }
        }
        return result;
    }

    private static List<PureAgentMessage> TakeRecentTurns(List<PureAgentMessage> body, int maxTurns)
    {
        if (body.Count == 0 || maxTurns <= 0) return PreservePendingToolGroups(body);

        // 跳过内核压缩生成的工程摘要壳（[上下文摘要...] / [压缩时保留的状态台账]）
        var cleaned = body
            .Where(m => !(m.Role == PureAgentRole.Assistant &&
                          (m.Content.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
                           m.Content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal) ||
                           m.Content.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal))))
            .ToList();
        if (cleaned.Count == 0) return [];

        var groups = NativeHistoryGroups.Enumerate(cleaned);
        var turnsSeen = 0;
        var cutGroupIndex = 0;

        for (var g = groups.Count - 1; g >= 0; g--)
        {
            var firstMsg = cleaned[groups[g].Start];
            if (firstMsg.Role == PureAgentRole.User && !PromptSectionEngine.IsKernelNote(firstMsg))
            {
                turnsSeen++;
                if (turnsSeen >= maxTurns)
                {
                    // 如果紧贴该 User 消息前是一条时间戳/浮现 OriginKernelNote，一并带上
                    cutGroupIndex = g;
                    if (g > 0 && PromptSectionEngine.IsKernelNote(cleaned[groups[g - 1].Start]))
                        cutGroupIndex = g - 1;
                    break;
                }
            }
        }

        var result = new List<PureAgentMessage>();
        var startIdx = groups[cutGroupIndex].Start;
        for (var i = startIdx; i < cleaned.Count; i++)
            result.Add(cleaned[i]);
        return result;
    }
}
