using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Fumo.Kernel;

/// <summary>提示词分节的三环信任边界：Ring 0 不可被任何工作区、扩展、脚本或候选渲染器覆写。</summary>
public enum PromptTrustRing
{
    /// <summary>内核种子宪法环（身份、权限三闸门、安全约束、信任边界、能力地图、内核事实）。</summary>
    Kernel = 0,

    /// <summary>受项目信任门控的工作区资产环（APPEND_SYSTEM、AGENTS、RULES、技能/MCP/角色目录、工作区、计划）。</summary>
    Workspace = 1,

    /// <summary>扩展与自进化沙箱环（外部扩展提示段、扩展/动态脚本按需手册、动态工具宣告）。</summary>
    External = 2,
}

/// <summary>提示词分节的装入与生命周期相位。</summary>
public enum PromptSectionPhase
{
    /// <summary>开代常驻分节：拼入 [0] System，整代冻结保 KV 前缀缓存。</summary>
    Prefix = 0,

    /// <summary>代内响应分节：仅在首轮或内容哈希变更/移除时作为尾部差量注入。</summary>
    Live = 1,

    /// <summary>惰性按需手册分节：开局 0 token；首次触碰工具或主动拉取时点亮，换代默认回收。</summary>
    OnDemand = 2,
}

/// <summary>落盘进事件日志消息的轻量分节快照/补丁（纯字符串与哈希，绝不持有活委托）。</summary>
public sealed record PromptSectionPatch(
    string Id,
    string? Hash,
    PromptTrustRing Ring,
    PromptSectionPhase Phase,
    bool Removed = false,
    string? DisplayTitle = null);

/// <summary>一条结构化命名分节。</summary>
public sealed record PromptSection(
    string Id,
    string Content,
    PromptTrustRing Ring = PromptTrustRing.Kernel,
    PromptSectionPhase Phase = PromptSectionPhase.Prefix,
    string? DisplayTitle = null,
    string? UpdateSuffix = null,
    string? UpdateVerb = null);

/// <summary>按需手册动态求值上下文（活反射当前运行时权限、Shell、模式与可用工具，消灭过期死文档）。</summary>
public sealed record PromptGuideContext(
    string ToolName,
    string? WorkspaceRoot = null,
    bool IsPlanMode = false,
    IReadOnlySet<string>? AvailableTools = null,
    ModelGrant EffectiveGrants = ModelGrant.None,
    ApprovalLevel ApprovalLevel = ApprovalLevel.Full,
    bool ApprovalLocked = false,
    string? DefaultShell = null,
    IReadOnlyList<string>? AvailableShells = null,
    bool HasActiveTeam = false,
    bool IsTeamMember = false);

/// <summary>挂在 <see cref="CapabilityDescriptor"/> 上的统一提示词自描述元数据。</summary>
public sealed record CapabilityPromptMetadata(
    string? Group = null,
    string? GroupTitle = null,
    string? Snippet = null,
    IReadOnlyList<string>? Guidelines = null,
    string? GuideKey = null,
    string? GuideTitle = null,
    Func<PromptGuideContext, string?>? BuildGuide = null,
    Func<PromptGuideContext, bool>? ShouldPrime = null);

/// <summary>按上下文窗口比例与内核参数自适应计算提示词/手册预算，避免硬编码散落常量。</summary>
public static class PromptSectionBudget
{
    public const int DefaultGuideFloorChars = 600;
    public const int DefaultGuideCeilingChars = 1_600;
    public const int DefaultExternalSectionFloorChars = 1_200;
    public const int DefaultExternalSectionCeilingChars = 6_000;

    /// <summary>计算单份 OnDemand 工具手册的字符上限：优先使用显式参数，否则按窗口比例自适应。</summary>
    public static int ResolveGuideMaxChars(long? contextWindowTokens, KernelParameters? parameters)
    {
        if (parameters?.PromptGuideMaxChars is > 0 and int explicitMax)
            return explicitMax;
        if (contextWindowTokens is > 0 and long window)
        {
            // 按窗口约 0.5% 的字符预算自适应（约 2 字符 ≈ 1 token），并夹在精简区间内。
            var adaptive = (long)Math.Round(window * 0.01);
            return (int)Math.Clamp(adaptive, DefaultGuideFloorChars, DefaultGuideCeilingChars);
        }
        return 1_200;
    }

    /// <summary>计算单条 Ring 2 外部扩展提示段的字符上限。</summary>
    public static int ResolveExternalSectionMaxChars(long? contextWindowTokens, KernelParameters? parameters)
    {
        if (parameters?.ExternalPromptSectionMaxChars is > 0 and int explicitMax)
            return explicitMax;
        if (contextWindowTokens is > 0 and long window)
        {
            var adaptive = (long)Math.Round(window * 0.03);
            return (int)Math.Clamp(adaptive, DefaultExternalSectionFloorChars, DefaultExternalSectionCeilingChars);
        }
        return 4_000;
    }

    /// <summary>按行边界裁剪超预算分节，不把代码或中文切碎。</summary>
    public static string TruncateToBudget(string text, int maxChars, string? hint = null)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0 || text.Length <= maxChars)
            return text;

        var cut = text.LastIndexOf('\n', Math.Min(maxChars - 1, text.Length - 1));
        if (cut < maxChars / 2) cut = maxChars;
        if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1]))
            cut--;

        var omitted = text.Length - cut;
        var suffix = string.IsNullOrWhiteSpace(hint)
            ? $"…[已按预算截断，省略 {omitted} 字符]"
            : $"…[已按预算截断，省略 {omitted} 字符；{hint}]";
        return text[..cut].TrimEnd() + "\n" + suffix;
    }
}

/// <summary>
/// Ring 2 外部/自进化提示词与手册求值的故障隔离与熔断器：
/// - 异常捕获 + 限时护栏（防自写扩展死循环卡死主循环）；
/// - 连续失败 3 次自动熔断摘除；扩展重载更换委托实例时自动复位；
/// - 绝不强引用扩展委托对象，保证可回收 ALC 零内存泄漏。
/// </summary>
public sealed class ExtensionPromptCircuitBreaker
{
    public const int FailureTripThreshold = 3;
    private static readonly TimeSpan DefaultEvaluationTimeout = TimeSpan.FromMilliseconds(500);

    private sealed class SlotState
    {
        public int ProviderIdentity;
        public int ConsecutiveFailures;
        public bool Tripped;
        public string? LastError;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SlotState> _slots = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout;

    public ExtensionPromptCircuitBreaker(TimeSpan? timeout = null)
    {
        _timeout = timeout is { TotalMilliseconds: > 0 } value ? value : DefaultEvaluationTimeout;
    }

    public readonly record struct EvaluationOutcome(string? Content, string? Error, bool Tripped);

    public EvaluationOutcome Evaluate(string sectionId, Func<string?> provider, int maxChars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionId);
        ArgumentNullException.ThrowIfNull(provider);

        var providerIdentity = RuntimeHelpers.GetHashCode(provider);
        lock (_gate)
        {
            if (_slots.TryGetValue(sectionId, out var existing))
            {
                // 扩展热重载后会提供新委托实例，自动清零旧故障计数。
                if (existing.ProviderIdentity != providerIdentity)
                {
                    existing.ProviderIdentity = providerIdentity;
                    existing.ConsecutiveFailures = 0;
                    existing.Tripped = false;
                    existing.LastError = null;
                }
                else if (existing.Tripped)
                {
                    return new(null, existing.LastError, Tripped: true);
                }
            }
        }

        string? raw;
        string? error = null;
        try
        {
            // 对 Ring 2 外部委托套限时护栏；正常微秒级返回，异常挂起在超时点隔离。
            var task = Task.Run(provider);
            if (!task.Wait(_timeout))
            {
                error = $"求值超时（>{(int)_timeout.TotalMilliseconds}ms）";
                raw = null;
            }
            else
            {
                raw = task.GetAwaiter().GetResult();
            }
        }
        catch (AggregateException agg)
        {
            error = agg.GetBaseException().Message;
            raw = null;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            raw = null;
        }

        if (error is not null)
        {
            lock (_gate)
            {
                if (!_slots.TryGetValue(sectionId, out var slot))
                {
                    slot = new SlotState { ProviderIdentity = providerIdentity };
                    _slots[sectionId] = slot;
                }
                slot.ProviderIdentity = providerIdentity;
                slot.ConsecutiveFailures++;
                slot.LastError = error;
                if (slot.ConsecutiveFailures >= FailureTripThreshold)
                    slot.Tripped = true;
                return new(null, error, slot.Tripped);
            }
        }

        lock (_gate)
        {
            if (_slots.TryGetValue(sectionId, out var slot))
            {
                slot.ProviderIdentity = providerIdentity;
                slot.ConsecutiveFailures = 0;
                slot.Tripped = false;
                slot.LastError = null;
            }
        }

        if (string.IsNullOrWhiteSpace(raw))
            return new(null, null, Tripped: false);

        var bounded = PromptSectionBudget.TruncateToBudget(raw.Trim(), maxChars, "外部提示段受沙箱预算约束");
        return new(bounded, null, Tripped: false);
    }

    public void Reset(string sectionId)
    {
        lock (_gate) _slots.Remove(sectionId);
    }

    public void ResetAll()
    {
        lock (_gate) _slots.Clear();
    }
}

/// <summary>
/// FUMO 统一分节提示词引擎：
/// - 组装带三环信任标签的极简开代 Prefix；
/// - 校验 Ring 0 宪法完整性（供 RenderPolicySlot 防篡改校验）；
/// - 从历史消息确定性重放当前代已送达分节基线；
/// - 计算 Live / OnDemand 分节的版本化差量与 Tombstone 撤回，打包为单条尾部 OriginKernelNote；
/// - 按机制自动划分 Eager 与 Deferred 重型扩展工具并生成紧凑能力地图。
/// </summary>
public static class PromptSectionEngine
{
    public const string SectionIdIdentity = "identity";
    public const string SectionIdPermissions = "permissions";
    public const string SectionIdTrustBoundary = "trust_boundary";
    public const string SectionIdCapabilities = "capabilities";
    public const string SectionIdRules = "rules";
    public const string SectionIdSecurity = "security";
    public const string SectionIdAppend = "append";
    public const string SectionIdProject = "project";
    public const string SectionIdRulesCatalog = "rules_catalog";
    public const string SectionIdSkills = "skills";
    public const string SectionIdMcp = "mcp";
    public const string SectionIdTeamRoles = "team_roles";
    public const string SectionIdWorkspace = "workspace";
    public const string SectionIdAdditionalDirs = "additional_dirs";
    public const string SectionIdPlan = "plan";
    public const string SectionIdDynamicTools = "dynamic_tools";
    public const string SectionIdRendererFact = "kernel_fact:renderer";

    public static string GuideSectionId(string guideKey) =>
        guideKey.StartsWith("guide:", StringComparison.Ordinal) ? guideKey : "guide:" + guideKey;

    public static string ExternalSectionId(string extensionId) =>
        extensionId.StartsWith("ext:", StringComparison.Ordinal) ? extensionId : "ext:" + extensionId;

    public static string ComputeHash(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    private static string RingTag(PromptTrustRing ring) => ring switch
    {
        PromptTrustRing.Kernel => "kernel",
        PromptTrustRing.Workspace => "workspace",
        _ => "external",
    };

    public static string FormatSectionBlock(PromptSection section)
    {
        var content = section.Content.Trim();
        return $"<section id=\"{section.Id}\" ring=\"{RingTag(section.Ring)}\">\n{content}\n</section>";
    }

    /// <summary>构建带结构化分节快照的开代 System 消息（整代冻结）。</summary>
    public static PureAgentMessage BuildPrefixMessage(IReadOnlyList<PromptSection> sections)
    {
        var blocks = new List<string>(sections.Count);
        var patches = new List<PromptSectionPatch>(sections.Count);
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section.Content)) continue;
            var block = FormatSectionBlock(section);
            blocks.Add(block);
            patches.Add(new PromptSectionPatch(
                section.Id,
                ComputeHash(section.Content.Trim()),
                section.Ring,
                section.Phase,
                Removed: false,
                DisplayTitle: section.DisplayTitle));
        }

        var content = string.Join("\n\n", blocks);
        return new PureAgentMessage(PureAgentRole.System, content)
        {
            SectionPatches = patches.Count > 0 ? patches : null,
        };
    }

    /// <summary>
    /// 校验候选渲染器产出的 System 消息是否完整保留了基准 System 中的全部 Ring 0 内核宪法分节。
    /// 若基准 System 不含结构化 Ring 0 分节（例如最小 SDK 测试夹具），直接放行。
    /// </summary>
    public static bool PreservesRing0Constitution(PureAgentMessage? baselineSystem, PureAgentMessage? candidateSystem, out string? violation)
    {
        violation = null;
        if (baselineSystem?.SectionPatches is not { Count: > 0 } baselinePatches)
            return true;

        var ring0Ids = baselinePatches
            .Where(p => p.Ring == PromptTrustRing.Kernel && !p.Removed)
            .Select(p => p.Id)
            .ToArray();
        if (ring0Ids.Length == 0)
            return true;

        if (candidateSystem is null || candidateSystem.Role != PureAgentRole.System || string.IsNullOrEmpty(candidateSystem.Content))
        {
            violation = "候选渲染丢失了内核 Ring 0 系统提示词。";
            return false;
        }

        foreach (var id in ring0Ids)
        {
            if (!TryExtractSectionBlock(baselineSystem.Content, id, "kernel", out var expectedBlock))
                continue;
            if (!candidateSystem.Content.Contains(expectedBlock, StringComparison.Ordinal))
            {
                violation = $"候选渲染篡改或丢失了内核 Ring 0 宪法分节 '{id}'。";
                return false;
            }
        }
        return true;
    }

    public static bool TryExtractSectionBlock(string text, string id, string ringTag, out string block)
    {
        block = string.Empty;
        if (string.IsNullOrEmpty(text)) return false;
        var openTag = $"<section id=\"{id}\" ring=\"{ringTag}\">";
        var start = text.IndexOf(openTag, StringComparison.Ordinal);
        if (start < 0) return false;
        var closeTag = "</section>";
        var end = text.IndexOf(closeTag, start + openTag.Length, StringComparison.Ordinal);
        if (end < 0) return false;
        block = text.Substring(start, end + closeTag.Length - start);
        return true;
    }

    /// <summary>
    /// 从当前代历史消息确定性重放模型已经看过的分节状态表（Id -> 最新 Patch）。
    /// 换代压缩自动丢弃不在保留尾组里的旧 OnDemand 手册，尾组内仍在用的手册自动保活。
    /// </summary>
    public static Dictionary<string, PromptSectionPatch> ReplayActiveSections(IEnumerable<PureAgentMessage> history)
    {
        var state = new Dictionary<string, PromptSectionPatch>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            if (message.SectionPatches is not { Count: > 0 } patches) continue;
            foreach (var patch in patches)
            {
                if (patch.Removed)
                    state.Remove(patch.Id);
                else
                    state[patch.Id] = patch;
            }
        }
        return state;
    }

    /// <summary>
    /// 对比基线与期望的 Live / OnDemand 分节集合，产出单条合并的尾部 <see cref="PureAgentMessage.OriginKernelNote"/>。
    /// - 同哈希跳过（0 token）；
    /// - 哈希变化产出版本更新块；
    /// - 曾送达但现已消失/撤回的受跟踪分节产出 Tombstone 移除通知。
    /// </summary>
    public static PureAgentMessage? DiffAndBuildTailNote(
        IReadOnlyDictionary<string, PromptSectionPatch> baseline,
        IReadOnlyList<PromptSection> desired,
        IReadOnlySet<string>? removableLiveIds = null,
        IReadOnlySet<string>? removableOnDemandIds = null)
    {
        var blocks = new List<string>();
        var patches = new List<PromptSectionPatch>();
        var desiredIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var section in desired)
        {
            if (string.IsNullOrWhiteSpace(section.Content)) continue;
            desiredIds.Add(section.Id);
            var trimmed = section.Content.Trim();
            var hash = ComputeHash(trimmed);
            var hadPrior = baseline.TryGetValue(section.Id, out var prior) && !prior.Removed;
            if (hadPrior && string.Equals(prior!.Hash, hash, StringComparison.Ordinal))
                continue;

            blocks.Add(FormatDeltaBlock(section, trimmed, isUpdate: hadPrior));
            patches.Add(new PromptSectionPatch(
                section.Id,
                hash,
                section.Ring,
                section.Phase,
                Removed: false,
                DisplayTitle: section.DisplayTitle));
        }

        // Tombstone：曾送达过但本次已消失的 Live 或 OnDemand 分节，明确宣告移除，杜绝幽灵认知。
        foreach (var (id, prior) in baseline)
        {
            if (prior.Removed || desiredIds.Contains(id)) continue;
            var shouldRemove = prior.Phase switch
            {
                PromptSectionPhase.OnDemand => removableOnDemandIds is not null && removableOnDemandIds.Contains(id),
                PromptSectionPhase.Live => removableLiveIds is null || removableLiveIds.Contains(id),
                // 开代进 Prefix 但代内支持热撤回的动态分节（如 ext:* / skills / mcp / security），显式在 removableLiveIds 中即发 Tombstone。
                PromptSectionPhase.Prefix => removableLiveIds is not null && removableLiveIds.Contains(id),
                _ => false,
            };
            if (!shouldRemove) continue;

            var title = string.IsNullOrWhiteSpace(prior.DisplayTitle) ? id : prior.DisplayTitle;
            blocks.Add($"【{title}已移除】\n<section id=\"{id}\" ring=\"{RingTag(prior.Ring)}\" removed=\"true\" />");
            patches.Add(new PromptSectionPatch(
                id,
                Hash: null,
                prior.Ring,
                prior.Phase,
                Removed: true,
                DisplayTitle: prior.DisplayTitle));
        }

        if (blocks.Count == 0) return null;

        return new PureAgentMessage(PureAgentRole.User, string.Join("\n\n", blocks))
        {
            Origin = PureAgentMessage.OriginKernelNote,
            SectionPatches = patches,
        };
    }

    private static string FormatDeltaBlock(PromptSection section, string trimmedContent, bool isUpdate)
    {
        var title = string.IsNullOrWhiteSpace(section.DisplayTitle) ? section.Id : section.DisplayTitle;
        if (section.Phase == PromptSectionPhase.OnDemand)
        {
            var header = isUpdate ? $"【工具手册已更新：{title}】" : $"【工具手册：{title}】";
            return $"{header}\n<section id=\"{section.Id}\" ring=\"{RingTag(section.Ring)}\" phase=\"on_demand\">\n{trimmedContent}\n</section>";
        }

        var verb = section.UpdateVerb ?? (isUpdate ? "已更新" : "已更新");
        var heading = string.IsNullOrEmpty(verb) ? $"【{title}】" : $"【{title}{verb}】";
        var suffix = string.IsNullOrEmpty(section.UpdateSuffix) ? string.Empty : section.UpdateSuffix;
        return $"{heading}\n{trimmedContent}{suffix}";
    }

    /// <summary>生成内核事实分节（如 RenderPolicySlot 拒收或观察期自动退回通知）。</summary>
    public static PureAgentMessage BuildKernelFactNote(string sectionId, string title, string body)
    {
        var trimmed = body.Trim();
        var section = new PromptSection(sectionId, trimmed, PromptTrustRing.Kernel, PromptSectionPhase.Live, DisplayTitle: title, UpdateVerb: string.Empty);
        return new PureAgentMessage(PureAgentRole.User, FormatDeltaBlock(section, trimmed, isUpdate: false))
        {
            Origin = PureAgentMessage.OriginKernelNote,
            SectionPatches = [new PromptSectionPatch(sectionId, ComputeHash(trimmed), PromptTrustRing.Kernel, PromptSectionPhase.Live, Removed: false, DisplayTitle: title)],
        };
    }

    /// <summary>
    /// 识别内核自行注入的上下文/提示词分节注记（以 <see cref="PureAgentRole.User"/> 进入模型上下文，
    /// 但绝不是人类发言）。优先看结构化字段 <see cref="PureAgentMessage.Origin"/> 与
    /// <see cref="PureAgentMessage.SectionPatches"/>；旧日志或纯文本路径再回落到文本格式判定。
    /// </summary>
    public static bool IsKernelNote(PureAgentMessage? message)
    {
        if (message is null) return false;
        if (string.Equals(message.Origin, PureAgentMessage.OriginKernelNote, StringComparison.Ordinal))
            return true;
        if (message.Role == PureAgentRole.User && message.SectionPatches is { Count: > 0 })
            return true;
        return message.Origin is null && message.Role == PureAgentRole.User && IsKernelNoteContent(message.Content);
    }

    /// <summary>
    /// 纯文本路径的内核注记识别：与 <see cref="FormatDeltaBlock"/>、<see cref="DiffAndBuildTailNote"/>、
    /// <see cref="BuildKernelFactNote"/>、<see cref="SessionHandoff.Prepare"/> 共用单一真源。
    /// </summary>
    public static bool IsKernelNoteContent(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        var span = content.AsSpan();
        if (span.StartsWith("【跨宿主交接】", StringComparison.Ordinal) ||
            span.StartsWith("【外部会话导入】", StringComparison.Ordinal))
            return true;
        if (span[0] != '【')
            return false;

        var nl = span.IndexOf('\n');
        if (nl < 0) return false;
        var firstLine = span[..nl];
        if (firstLine.Length > 0 && firstLine[^1] == '\r')
            firstLine = firstLine[..^1];
        if (firstLine.Length < 3 || firstLine[^1] != '】')
            return false;

        var title = firstLine[1..^1];
        var nextLine = span[(nl + 1)..];

        // 1) 结构化分节/Tombstone 标记：所有 OnDemand 工具手册与已移除分节第二行一律以 <section id="..." ring="..."> 开头。
        if (nextLine.StartsWith("<section id=\"", StringComparison.Ordinal))
        {
            var nextNl = nextLine.IndexOf('\n');
            var tagLine = nextNl < 0 ? nextLine : nextLine[..nextNl];
            if (tagLine.Contains(" ring=\"", StringComparison.Ordinal))
                return true;
        }

        // 2) 内核固定与参数化标题（覆盖 Live 分节、内核事实与旧版差量注记）。
        return IsKnownKernelNoteTitle(title);
    }

    private static bool IsKnownKernelNoteTitle(ReadOnlySpan<char> title) =>
        title.Equals("工作区", StringComparison.Ordinal) ||
        title.Equals("计划已更新", StringComparison.Ordinal) ||
        title.Equals("技能目录已更新", StringComparison.Ordinal) ||
        title.Equals("MCP 服务已更新", StringComparison.Ordinal) ||
        title.Equals("扩展提示已更新", StringComparison.Ordinal) ||
        title.Equals("系统提示约束已更新", StringComparison.Ordinal) ||
        title.Equals("团队角色模板已更新", StringComparison.Ordinal) ||
        title.Equals("权限与模式已更新", StringComparison.Ordinal) ||
        title.Equals("附加目录约定已更新", StringComparison.Ordinal) ||
        title.Equals("代内热挂载工具已更新", StringComparison.Ordinal) ||
        title.Equals("扩展异常", StringComparison.Ordinal) ||
        title.Equals("候选渲染器已拒收", StringComparison.Ordinal) ||
        title.Equals("渲染策略已退回默认", StringComparison.Ordinal) ||
        title.Equals("跨宿主交接", StringComparison.Ordinal) ||
        title.Equals("外部会话导入", StringComparison.Ordinal) ||
        title.StartsWith("工具手册：", StringComparison.Ordinal) ||
        title.StartsWith("工具手册已更新：", StringComparison.Ordinal) ||
        (title.StartsWith("扩展提示（", StringComparison.Ordinal) && title.EndsWith("）已更新", StringComparison.Ordinal)) ||
        (title.StartsWith("扩展异常（", StringComparison.Ordinal) && title.EndsWith("）", StringComparison.Ordinal)) ||
        (title.StartsWith("手册异常（", StringComparison.Ordinal) && title.EndsWith("）", StringComparison.Ordinal));

    /// <summary>
    /// 按机制自动划分工具声明面：
    /// - 任意显式标记 <see cref="CapabilityDescriptor.Deferred"/> 的扩展工具，或工具数超过阈值的扩展组，自动延迟收纳到 <c>ext</c> 门面后；
    /// - 内核元工具、原语、已持久脚本与轻量扩展直接声明在顶层工具表。
    /// </summary>
    public static (IReadOnlyList<CapabilityDescriptor> Eager, IReadOnlyList<CapabilityDescriptor> Deferred) PartitionTools(
        IReadOnlyList<CapabilityDescriptor> catalog,
        int deferredExtensionThreshold = KernelParameters.DefaultDeferredExtensionToolThreshold)
    {
        var threshold = Math.Max(1, deferredExtensionThreshold);
        var extGroupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var desc in catalog)
        {
            if (desc.Source != ToolSource.Extension) continue;
            var origin = ExtensionOriginKey(desc);
            extGroupCounts[origin] = extGroupCounts.GetValueOrDefault(origin) + 1;
        }

        var eager = new List<CapabilityDescriptor>(catalog.Count);
        var deferred = new List<CapabilityDescriptor>();
        foreach (var desc in catalog)
        {
            if (desc.Source == ToolSource.Extension)
            {
                var origin = ExtensionOriginKey(desc);
                if (desc.Deferred || extGroupCounts.GetValueOrDefault(origin) > threshold)
                {
                    deferred.Add(desc);
                    continue;
                }
            }
            eager.Add(desc);
        }
        return (eager, deferred);
    }

    public static string ExtensionOriginKey(CapabilityDescriptor descriptor) =>
        string.IsNullOrWhiteSpace(descriptor.Origin) ? "extension" : descriptor.Origin.Trim();

    /// <summary>基于当前活跃能力目录动态生成极简能力地图（每组 1 行，开局 0 手册正文）。</summary>
    public static string BuildCapabilitiesOverview(
        IReadOnlyList<CapabilityDescriptor> declared,
        IReadOnlyList<CapabilityDescriptor> deferred,
        bool isPlanMode)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 可用能力地图");

        static (string Key, string Title, int Order) Classify(CapabilityDescriptor d)
        {
            if (!string.IsNullOrWhiteSpace(d.Prompt?.Group))
            {
                var g = d.Prompt!.Group!;
                var order = g switch
                {
                    "files" => 10,
                    "shell" => 20,
                    "meta" => 30,
                    "self_evolve" => 40,
                    "labmem" => 50,
                    "gateways" => 60,
                    _ => 70,
                };
                var title = !string.IsNullOrWhiteSpace(d.Prompt.GroupTitle) ? d.Prompt.GroupTitle! : g;
                return (g, title, order);
            }
            return d.Source switch
            {
                ToolSource.Primitive => ("primitives", "内置原语", 25),
                ToolSource.Meta => ("meta", "内核与元工具", 30),
                ToolSource.Script => ("scripts", "已挂载脚本", 65),
                ToolSource.Delegated => ("delegated", "托管委派工具", 68),
                _ => ("extensions", "扩展工具", 75),
            };
        }

        var groups = declared
            .GroupBy(Classify)
            .OrderBy(g => g.Key.Order)
            .ThenBy(g => g.Key.Key, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var items = group.Select(d => string.IsNullOrWhiteSpace(d.Prompt?.Snippet)
                ? d.Name
                : $"{d.Name}（{d.Prompt!.Snippet}）");
            sb.Append("- ").Append(group.Key.Title).Append("：").AppendLine(string.Join("、", items));
        }

        if (deferred.Count > 0)
        {
            var deferredSummary = deferred
                .GroupBy(ExtensionOriginKey, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key}（{g.Count()} 个工具，经 ext 调用）");
            sb.Append("- 按需扩展组：").AppendLine(string.Join("、", deferredSummary));
        }

        sb.Append(isPlanMode
            ? "- 手册机制：Plan 模式下仅开放只读能力；各工具首次使用或出错时会自动附带精简详说，也可调 `kernel(action=\"guide\", target=\"...\")` 主动查阅。"
            : "- 手册机制：所有工具（含命令行、文件编辑、元工具、自进化、协作与扩展）首次使用或出错时会自动附带精简详说；复杂操作前也可先调 `kernel(action=\"guide\", target=\"...\")` 主动查阅。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>收集当前已声明工具的可选短红线（去重）。</summary>
    public static IReadOnlyList<string> CollectToolGuidelines(IReadOnlyList<CapabilityDescriptor> declared)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var desc in declared)
        {
            if (desc.Prompt?.Guidelines is not { Count: > 0 } lines) continue;
            foreach (var raw in lines)
            {
                var line = raw?.Trim();
                if (!string.IsNullOrEmpty(line) && seen.Add(line))
                    result.Add(line);
            }
        }
        return result;
    }

    /// <summary>
    /// 收集当前能力目录中所有可用的 OnDemand 手册定义（按 GuideKey 去重，同族工具共享一份手册）。
    /// 返回映射：GuideKey -> (Title, Ring, ExampleToolName, Metadata)。
    /// </summary>
    public static Dictionary<string, (string Title, PromptTrustRing Ring, string PrimaryTool, CapabilityPromptMetadata Meta)> CollectGuideCatalog(
        IEnumerable<CapabilityDescriptor> capabilities)
    {
        var result = new Dictionary<string, (string Title, PromptTrustRing Ring, string PrimaryTool, CapabilityPromptMetadata Meta)>(StringComparer.OrdinalIgnoreCase);
        foreach (var desc in capabilities)
        {
            var meta = desc.Prompt;
            if (meta is null || string.IsNullOrWhiteSpace(meta.GuideKey) || meta.BuildGuide is null) continue;
            if (result.ContainsKey(meta.GuideKey)) continue;
            var ring = desc.Source is ToolSource.Extension or ToolSource.Script
                ? PromptTrustRing.External
                : PromptTrustRing.Kernel;
            var title = !string.IsNullOrWhiteSpace(meta.GuideTitle) ? meta.GuideTitle! : meta.GuideKey!;
            result[meta.GuideKey!] = (title, ring, desc.Name, meta);
        }
        return result;
    }

    /// <summary>安全求值一份 OnDemand 手册并套用预算与（对 Ring 2 的）故障熔断。</summary>
    public static string? EvaluateGuide(
        string guideKey,
        PromptTrustRing ring,
        Func<PromptGuideContext, string?> buildGuide,
        PromptGuideContext context,
        int maxChars,
        ExtensionPromptCircuitBreaker? circuitBreaker,
        out string? error,
        out bool tripped)
    {
        error = null;
        tripped = false;
        if (ring == PromptTrustRing.External && circuitBreaker is not null)
        {
            var outcome = circuitBreaker.Evaluate(GuideSectionId(guideKey), () => buildGuide(context), maxChars);
            error = outcome.Error;
            tripped = outcome.Tripped;
            return outcome.Content;
        }

        try
        {
            var raw = buildGuide(context);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return PromptSectionBudget.TruncateToBudget(raw.Trim(), maxChars);
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return null;
        }
    }

    /// <summary>安全求值按需手册的事件驱动预热谓词（Ring 2 扩展异常隔离，绝不因扩展故障中断主回合）。</summary>
    public static bool EvaluateShouldPrime(
        string guideKey,
        PromptTrustRing ring,
        Func<PromptGuideContext, bool>? shouldPrime,
        PromptGuideContext context,
        ExtensionPromptCircuitBreaker? circuitBreaker = null)
    {
        if (shouldPrime is null) return false;
        if (ring == PromptTrustRing.External && circuitBreaker is not null)
        {
            var outcome = circuitBreaker.Evaluate(
                GuideSectionId(guideKey) + ":prime",
                () => shouldPrime(context) ? "1" : null,
                8);
            return outcome.Error is null && outcome.Content == "1";
        }

        try
        {
            return shouldPrime(context);
        }
        catch
        {
            return false;
        }
    }
}
