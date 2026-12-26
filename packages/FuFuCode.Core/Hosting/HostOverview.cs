using Fumo.Kernel;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Hosting;

/// <summary>当前连到 FumoHost 的一个客户端连接（用于总控 CLI 观察各端在线情况）。</summary>
public sealed record HostClientPresence(string Client, IReadOnlyList<string> Sessions);

/// <summary>活会话所属的 Labmem 团队成员身份摘要。</summary>
public sealed record HostSessionTeamRef(
    string TeamId,
    string MemberId,
    string MemberName,
    string State,
    bool IsRoot);

/// <summary>
/// 单个活会话的只读富快照（仅从宿主内存状态投影，不加载会话、不触盘、不调模型）。
/// </summary>
public sealed record HostLiveSessionOverview(
    string Id,
    string Epoch,
    string ProjectId,
    string ProjectPath,
    string? Name,
    string? Title,
    string Backend,
    string? ParentSessionId,
    SessionActivity Activity,
    string? Phase,
    SessionOutcome? LastOutcome,
    bool Busy,
    bool PreviousRunInterrupted,
    IReadOnlyList<string> Clients,
    int Subscribers,
    int BrowserSubscribers,
    string? Model,
    string? ThinkingLevel,
    string? ExecutionMode,
    string? PlanSnippet,
    string? BlockedWaitingFor,
    int QueueCount,
    IReadOnlyList<HostBackgroundCommand> BackgroundCommands,
    int PendingApprovals,
    int PendingDialogs,
    long? ContextTokens,
    long? ContextWindow,
    double? CompactionThreshold,
    UsageTotals? Usage,
    IReadOnlyList<HostSessionTeamRef> Teams);

/// <summary>Labmem 团队成员在总控视图中的精简进度条目。</summary>
public sealed record HostTeamMemberOverview(
    string Id,
    string Name,
    string State,
    string ActivityLabel,
    string? RawActivity,
    string? Model,
    string? Effort,
    string Workspace,
    long Tokens,
    int UnknownTokenMessages,
    string? WaitingFor,
    string? WaitCall,
    string? ActiveTurnOrigin,
    bool HumanIntervened,
    bool IsRoot);

/// <summary>Labmem 团队在总控视图中的精简状态汇总。</summary>
public sealed record HostTeamOverview(
    string Id,
    string Goal,
    string StateLabel,
    string? DoneWhen,
    string KeepAlive,
    bool Headless,
    DateTimeOffset Updated,
    int ActiveSlots,
    int TotalMembers,
    int PendingActions,
    int Failures,
    int Conflicts,
    long Tokens,
    int UnknownTokenMessages,
    long? TokenBudget,
    double WallSeconds,
    IReadOnlyList<HostTeamMemberOverview> Members);

/// <summary>
/// FumoHost 全量只读总览（供 <c>fufucode top</c> 等超级总控入口单次或实时轮询）。
/// </summary>
public sealed record HostOverview(
    string Epoch,
    int Pid,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CapturedAtUtc,
    bool IsElevated,
    string? FocusedSessionId,
    string? ActiveProject,
    IReadOnlyList<HostClientPresence> ConnectedClients,
    IReadOnlyList<HostLiveSessionOverview> Sessions,
    IReadOnlyList<HostTeamOverview> Teams,
    HostPendingApprovalsSnapshot Pending,
    HostResourceSnapshot Resources,
    HostBrowserRelayStatus BrowserRelay);
