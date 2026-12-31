using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Fumo.Acp;

/// <summary>外部 CLI / ACP 代理单回合的诚实终态分类。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExternalAgentTurnStatus>))]
public enum ExternalAgentTurnStatus
{
    Completed,
    Cancelled,
    Failed,
    AuthRequired,
    QuotaExhausted,
    SoftDenied,
    HostShutdown,
}

/// <summary>外部代理的权限执行粒度，供 UI / 账单如实标注（绝不冒充 FUMO 内核逐工具锁）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExternalAgentApprovalGranularity>))]
public enum ExternalAgentApprovalGranularity
{
    CliSandbox,
    InteractiveApproval,
    Unverified,
}

/// <summary>外部后端声明的能力位。默认不具备逻辑工作区能力。</summary>
public sealed record ExternalAgentCapabilities(
    bool SupportsLiveSteer = false,
    bool SupportsInteractiveApproval = false,
    bool SupportsSessionResume = false,
    bool SupportsModelSwitch = false,
    bool SupportsMcpInjection = false,
    bool SupportsLogicalWorkspace = false,
    bool ReportsTokenUsage = false,
    ExternalAgentApprovalGranularity ApprovalGranularity = ExternalAgentApprovalGranularity.CliSandbox);

/// <summary>按会话注入给外部代理的 stdio MCP 服务描述（不改写用户全局配置）。</summary>
public sealed record ExternalMcpServerSpec(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Env = null);

/// <summary>外部代理上报的用量快照；缺失字段保持 null，严禁补零。</summary>
public sealed record ExternalAgentUsage(
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedTokens = null,
    long? TotalTokens = null)
{
    public long? EffectiveTotal =>
        TotalTokens ?? (InputTokens is { } input && OutputTokens is { } output
            ? input + output + (CachedTokens ?? 0)
            : null);
}

/// <summary>单次外部代理回合请求。</summary>
public sealed record ExternalAgentTurnRequest(
    string Prompt,
    string WorkingDirectory,
    string? ExternalSessionId = null,
    string? Model = null,
    string? Effort = null,
    string? Mode = null,
    IReadOnlyList<string>? AdditionalDirs = null,
    IReadOnlyList<ExternalMcpServerSpec>? McpServers = null,
    string? SystemPromptAppend = null,
    bool Sandbox = true,
    TimeSpan? Timeout = null,
    string? JsonSchema = null)
{
    /// <summary>When present, the adapter must close any process using this working directory before returning.</summary>
    public IReadOnlyDictionary<string, string>? SlotEnvironment { get; init; }
}

/// <summary>外部代理探测到的认证方式描述（仅元数据，绝不含凭据）。</summary>
public sealed record ExternalAgentAuthMethod(string Id, string Name, string? Description = null);

/// <summary>外部代理回合结果。</summary>
public sealed record ExternalAgentTurnResult(
    ExternalAgentTurnStatus Status,
    string? ExternalSessionId,
    string Text,
    string? Error = null,
    string? StopReason = null,
    ExternalAgentUsage? Usage = null,
    IReadOnlyList<string>? SoftDeniedTools = null,
    IReadOnlyList<ExternalAgentAuthMethod>? AuthMethods = null);

/// <summary>外部代理双向审批选项。</summary>
public sealed record ExternalAgentPermissionOption(string OptionId, string Name, string? Kind = null);

/// <summary>外部代理发起的工具审批请求。</summary>
public sealed record ExternalAgentPermissionRequest(
    string SessionId,
    string? ToolCallId,
    string Title,
    string? Kind,
    string? RawInputJson,
    IReadOnlyList<ExternalAgentPermissionOption> Options);

/// <summary>宿主对外部代理审批请求的决定（绝不默认静默放行危险操作）。</summary>
public sealed record ExternalAgentPermissionDecision(bool Allow, string? OptionId = null)
{
    public static ExternalAgentPermissionDecision Deny { get; } = new(false);
}

/// <summary>外部代理运行期事件流。</summary>
public abstract record ExternalAgentEvent
{
    public sealed record SessionReady(string SessionId, string? CurrentModel = null, string? CurrentMode = null) : ExternalAgentEvent;
    public sealed record TextDelta(string Text) : ExternalAgentEvent;
    public sealed record ThinkingDelta(string Text) : ExternalAgentEvent;
    public sealed record ToolCallUpdated(string ToolCallId, string Title, string Status, string? Output = null) : ExternalAgentEvent;
    public sealed record UsageUpdated(ExternalAgentUsage Usage) : ExternalAgentEvent;
    public sealed record ModeChanged(string Mode) : ExternalAgentEvent;
    public sealed record ModelChanged(string Model) : ExternalAgentEvent;
    public sealed record Diagnostic(string Message) : ExternalAgentEvent;
    public sealed record Completed(ExternalAgentTurnResult Result) : ExternalAgentEvent;
}

/// <summary>外部代理探测结果。</summary>
public sealed record ExternalAgentProbeResult(
    bool IsAvailable,
    string? ExecutablePath,
    string? Version,
    string? Diagnostic = null);

/// <summary>所有外部 CLI / ACP 代理后端的统一契约（取代远古 CliChatSession）。</summary>
public interface IExternalAgentAdapter : IAsyncDisposable
{
    string BackendId { get; }
    string DisplayName { get; }
    ExternalAgentCapabilities Capabilities { get; }

    Task<ExternalAgentProbeResult> ProbeAsync(CancellationToken cancellationToken = default);

    Task<ExternalAgentTurnResult> RunTurnAsync(
        ExternalAgentTurnRequest request,
        Action<ExternalAgentEvent>? onEvent = null,
        Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? onPermission = null,
        CancellationToken cancellationToken = default);

    Task CancelAsync(string? externalSessionId, CancellationToken cancellationToken = default);

    Task<bool> SwitchModelAsync(string externalSessionId, string model, string? effort = null, CancellationToken cancellationToken = default);

    Task CloseSessionAsync(string externalSessionId, CancellationToken cancellationToken = default);
}

/// <summary>外部代理后端扩展向宿主服务表（Collection 槽）登记的适配器工厂。</summary>
public interface IExternalAgentAdapterFactory
{
    string BackendId { get; }
    string DisplayName { get; }
    IExternalAgentAdapter Create();
}

/// <summary>
/// 外部代理错误诚实分类器：区分认证失效、配额耗尽（429/RESOURCE_EXHAUSTED）、
/// 无头模式静默软拒绝（退出码仍可能为 0）与普通瞬态网络故障（503 No capacity/EOF/TLS 超时）。
/// 绝不执行账号切换，也不吞掉真实错误。
/// </summary>
public static partial class ExternalAgentErrorClassifier
{
    public static ExternalAgentTurnStatus ClassifyFailure(string? message, int? jsonRpcCode = null)
    {
        if (jsonRpcCode == -32000) return ExternalAgentTurnStatus.AuthRequired;
        var text = message ?? "";
        if (string.IsNullOrWhiteSpace(text)) return ExternalAgentTurnStatus.Failed;
        if (AuthRegex().IsMatch(text)) return ExternalAgentTurnStatus.AuthRequired;
        if (StrongQuotaRegex().IsMatch(text)) return ExternalAgentTurnStatus.QuotaExhausted;
        if (!TransientRegex().IsMatch(text) && WeakQuotaRegex().IsMatch(text))
            return ExternalAgentTurnStatus.QuotaExhausted;
        if (SoftDenyRegex().IsMatch(text)) return ExternalAgentTurnStatus.SoftDenied;
        return ExternalAgentTurnStatus.Failed;
    }

    public static IReadOnlyList<string> ExtractSoftDeniedTools(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return [];
        var tools = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in SoftDenyToolRegex().Matches(stderr))
        {
            var candidate = match.Groups[1].Value.Trim();
            if (candidate.Length > 0 && seen.Add(candidate)) tools.Add(candidate);
        }
        return tools;
    }

    public static string BuildUserMessage(ExternalAgentTurnStatus status, string? detail, string? loginHint = null) => status switch
    {
        ExternalAgentTurnStatus.AuthRequired =>
            string.IsNullOrWhiteSpace(loginHint)
                ? $"外部代理需要认证（请先在终端完成登录）：{detail}".TrimEnd('：')
                : $"外部代理需要认证（请先运行 `{loginHint}` 完成登录）：{detail}".TrimEnd('：'),
        ExternalAgentTurnStatus.QuotaExhausted =>
            $"外部代理返回配额/限流拒绝（429 / RESOURCE_EXHAUSTED）：{detail}".TrimEnd('：'),
        ExternalAgentTurnStatus.SoftDenied =>
            $"外部代理在无头模式下软拒绝了未预授权的工具（退出码可能仍为 0）：{detail}".TrimEnd('：'),
        ExternalAgentTurnStatus.HostShutdown =>
            "宿主关闭中断了外部代理回合，重启后可续接原会话。",
        ExternalAgentTurnStatus.Cancelled =>
            string.IsNullOrWhiteSpace(detail) ? "已取消。" : detail,
        _ => string.IsNullOrWhiteSpace(detail) ? "外部代理执行失败。" : detail,
    };

    [GeneratedRegex(@"authentication\s+required|not\s+(?:logged|signed)\s+in|unauthenticated|login\s+required|please\s+(?:log|sign)\s+in|invalid_grant", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRegex();

    [GeneratedRegex(@"\bRESOURCE_EXHAUSTED\b|resource\s+has\s+been\s+exhausted|\bcode\s+429\b|\b429\s+too\s+many\s+requests\b", RegexOptions.IgnoreCase)]
    private static partial Regex StrongQuotaRegex();

    [GeneratedRegex(@"\bquota\b[^.]{0,48}\b(?:exhaust\w*|exceed\w*|insufficient|reached)\b|\b(?:exhaust\w*|exceed\w*)\b[^.]{0,48}\bquota\b", RegexOptions.IgnoreCase)]
    private static partial Regex WeakQuotaRegex();

    [GeneratedRegex(@"no\s+capacity\s+available|\bUNAVAILABLE\b|stream\s+reading\s+error|TLS\s+handshake\s+timeout|forcibly\s+closed\s+by\s+the\s+remote\s+host|\bEOF\b", RegexOptions.IgnoreCase)]
    private static partial Regex TransientRegex();

    [GeneratedRegex(@"soft[- ]den(?:y|ied)|permission\s+(?:denied|required).*not\s+approved|tool\s+['""]?[\w.:-]+['""]?\s+was\s+(?:auto-)?denied|requires?\s+approval\s+in\s+(?:non-interactive|headless)", RegexOptions.IgnoreCase)]
    private static partial Regex SoftDenyRegex();

    [GeneratedRegex(@"(?:soft[- ]denied|permission\s+denied\s+for\s+tool|tool\s+denied)\s*[:：]?\s*['""]?([A-Za-z0-9_.:/-]+)['""]?", RegexOptions.IgnoreCase)]
    private static partial Regex SoftDenyToolRegex();
}
