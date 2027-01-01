using Fumo;
using Fumo.Kernel;
namespace FuFuCode.Core.Hosting;

// Caller identity and authority are resolved by the daemon, never deserialized from tool arguments.
public sealed record TeamCommand(string Action, string? TeamId = null, string? MemberId = null,
    string? Goal = null, string? Body = null, string? Title = null, string? Id = null,
    string? InReplyTo = null, string? OtherId = null, string[]? Refs = null, string[]? Tags = null,
    string[]? Supersedes = null, TeamTask[]? Tasks = null, string? DoneWhen = null,
    string? Workspace = null, bool Blocking = true, int? TimeoutSeconds = null, TeamPolicy? Policy = null,
    string? VerifiedGeneration = null)
{
    // Host-only; keep the public positional constructor/deconstruction contract intact.
    public string[]? Steps { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckOnly { get; init; }
    public string? Summary { get; init; }
    public string? Ref { get; init; }
    /// <summary>仅 model 动作使用：目标模型标识。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
    /// <summary>仅 model 动作使用：目标推理强度。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; init; }
    /// <summary>可选模型档位别名（如 strong / fast），从 DispatchPolicy.ModelProfiles 解析。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Tier { get; init; }
    /// <summary>仅 wait 动作使用：direct（默认，仅直属下属）或 subtree（整棵后代子树）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }
    /// <summary>仅 summon 动作使用：subordinate（默认，树状下属）或 peer（平级协作者）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Relation { get; init; }
}
// Null leaves a field unchanged. An empty list means no tools. Only humans may change transferability, replace locks or reset to the prefill.
public sealed record TeamPolicy(Fumo.Kernel.ApprovalLevel? Approval = null, Fumo.Kernel.ToolEffect? Effects = null,
    Fumo.Kernel.AgentGrants? Grants = null, Fumo.Kernel.AgentEdges? Edges = null, Fumo.Kernel.MemberWorkspaceFlags? Workspaces = null,
    bool? Enabled = null, bool? AllowAttach = null, bool? RequirePublishCheck = null,
    int? MaxDepth = null, int? MaxConcurrency = null, int? MaxBatchSize = null, IReadOnlyList<string>? Tools = null,
    bool? AllowMcp = null, bool? AllowSkills = null, bool? AllowScripts = null, bool? AllowExtensions = null,
    bool Reset = false, Fumo.Kernel.ModelGrant? ModelGrants = null, bool? AllowModelOverride = null,
    Fumo.Kernel.AgentPolicyLocks? Locks = null, Fumo.Kernel.AgentPolicyField Restore = Fumo.Kernel.AgentPolicyField.None,
    string? DefaultModel = null, string? DefaultEffort = null, IReadOnlyList<string>? AllowedModels = null,
    int? MaxTurnsCeiling = null, Fumo.Kernel.AgentGrants? Transferable = null, Fumo.Kernel.AgentPolicyLocks? NonTransferable = null)
{
    /// <summary>仅人类可用：显式越过上级与初始上限、不可传递项与锁，动态放开或收紧任意成员权限。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Override { get; init; }
    /// <summary>仅人类配合 Override 使用：调整成员的工作区级别（none / ro / rw）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Workspace { get; init; }
    /// <summary>仅人类可用：团队自主调度 token 预算上限（大于 0 生效，小于等于 0 清除）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? TokenBudget { get; init; }
    /// <summary>单成员汇报方式覆写（pull / passive / followup）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportDelivery { get; init; }
    /// <summary>单成员空闲时是否允许被下属汇报唤醒（false 表示免打扰被动投递）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? IdleWake { get; init; }
}
public sealed record TeamTask(string Prompt, string? Name = null, string? Workspace = null, string? Template = null,
    string? OutputSchema = null, Fumo.Kernel.MemberSchemaMode? SchemaMode = null, string? Model = null, string? Effort = null)
{
    /// <summary>可选执行后端标识（null 或 "fumo" 表示默认原生内核）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }
    /// <summary>成员关系：subordinate（默认下属）或 peer（平级协作者，全额对等权限且不绑死发起者默认 wait）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Relation { get; init; }
    /// <summary>可选模型档位别名（如 strong / fast），从 DispatchPolicy.ModelProfiles 解析。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Tier { get; init; }
    /// <summary>单成员完成汇报方式覆写（pull / passive / followup）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportDelivery { get; init; }
    /// <summary>该成员空闲时是否允许被其下属汇报唤醒（peer/协调者默认 false 免打扰）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? IdleWake { get; init; }
}
public sealed record TeamMember(string Id, string Name, string Goal, string State, string? OperatorId,
    string Workspace, string? Result = null, long Tokens = 0, string? WaitingFor = null,
    Fumo.Kernel.AgentIdentity? Identity = null, string? ForkKey = null, string? Project = null,
    string[]? Tools = null, string[]? Excluded = null, string? WaitCall = null, TeamPolicy? PolicyCeiling = null,
    TeamPolicy? PolicyPrefill = null, TeamPolicy? Policy = null,
    int BoardCursor = 0, bool IsScribe = false, string? OutputSchema = null,
    Fumo.Kernel.MemberSchemaMode SchemaMode = Fumo.Kernel.MemberSchemaMode.Permissive, string? OutputWarning = null,
    Fumo.BoardSubscription? BoardSubscription = null, long SettledThrough = 0, DateTimeOffset? WaitDeadline = null)
{
    public string? TargetRef { get; init; }
    public bool HasUnproposedChanges { get; init; }
    // Assigned by the host only. The immutable fork cursor is also the billing floor after a restart.
    public string? ExplorationId { get; init; }
    public long? ExplorationTokens { get; init; }
    public long? ExplorationStart { get; init; }
    // Volatile, human-client projection only. Never persisted as a turn fact or used for scheduling.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Activity { get; init; }
    // Usage is scoped to the membership, not to the (possibly much older) conversation.
    public long UsageThrough { get; init; }
    // Later and nested summons may add criteria, but never replace the team's original condition.
    public string? BatchDoneWhen { get; init; }
    public int UnknownTokenMessages { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long ResultRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long ResultSeenRevision { get; init; }
    /// <summary>标记该成员已被人类显式 override 放宽/调整，避免后续自动投影被较窄的上级重新压回。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HumanOverridden { get; init; }
    /// <summary>当前运行回合来源："human" 表示人类对空闲专项成员的直接侧聊，不覆盖上级交付结果也不劫持 wait。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveTurnOrigin { get; init; }
    /// <summary>当前上级任务回合中人类是否曾实时插话介入。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HumanIntervened { get; init; }
    /// <summary>成员当前使用的模型标识（供协调者、UI 与故障切换可见）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
    /// <summary>成员当前使用的推理强度。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; init; }
    /// <summary>执行后端标识（null 或 "fumo" 表示原生 FUMO 内核；其他值表示外部 CLI / ACP 代理后端）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }
    /// <summary>外部代理会话 ID（用于跨回合与宿主重启后恢复原对话）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalSessionId { get; init; }
    /// <summary>外部代理权限粒度标记（如 "CliSandbox"），供 UI 如实展示。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ApprovalGranularity { get; init; }
    /// <summary>当前挂起 wait 的范围：null / "direct"（仅直属）或 "subtree"（整棵后代子树）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitScope { get; init; }
    /// <summary>成员与派发者的关系：null / "subordinate"（下属）或 "peer"（平级协作者）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Relation { get; init; }
    /// <summary>单成员完成汇报方式覆写（pull / passive / followup）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportDelivery { get; init; }
    /// <summary>该成员空闲时是否允许被下属汇报唤醒（null 表示沿用角色/全局默认）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? IdleWake { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPeer => string.Equals(Relation, "peer", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore]
    public string TokenDisplay => TeamBill.FormatTokens(Tokens, UnknownTokenMessages);
}
public sealed record TeamEdge(string From, string To, string Kind, DateTimeOffset? Expires = null);
public sealed record TeamNotice(string Id, string From, string To, string Body, string Delivery,
    DateTimeOffset Time, string? InReplyTo = null, string[]? Refs = null, string? ReceiptId = null)
{
    // A provider tool-call ID is scoped to a model batch. Never reuse it as a journal delivery key.
    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveryId => ReceiptId ?? Id;
    // A host-checked external command names the root it acts through, never a human identity.
    // Absent in legacy events; a sender label alone is not evidence of operator authority.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalOperatorRoot { get; init; }
}
public sealed record BoardEntry(string Id, string Author, DateTimeOffset Time, string Title, string? Body,
    string[]? Refs = null, string[]? Tags = null, string[]? Supersedes = null);
public sealed record TeamBill(double WallSeconds, double ActiveSeconds, double EffectiveParallelism,
    long Tokens, int Messages, int Questions, int Failures, int Cancellations, double WaitSeconds,
    double CriticalSeconds = 0, double HumanWaitSeconds = 0, int HumanMessages = 0, int InboxItems = 0,
    int Publications = 0, int Exports = 0, int Conflicts = 0, int Deadlocks = 0, int PublicationFailures = 0)
{
    public double LossSeconds => Math.Max(0, WallSeconds - CriticalSeconds);
    // Advisory only: a script cannot settle a member, approve a publication or modify the workspace.
    public bool? CompletionMet { get; init; }
    public int PublishChecks { get; init; }
    public int VerifiedPublications { get; init; }
    public int UnknownTokenMessages { get; init; }
    public double? TokensPerPublication => Publications == 0 || UnknownTokenMessages != 0 ? null : (double)Tokens / Publications;
    [System.Text.Json.Serialization.JsonIgnore]
    public string TokenDisplay => FormatTokens(Tokens, UnknownTokenMessages);
    internal static string FormatTokens(long known, int missing) =>
        missing == 0 ? $"{known:N0}" : known == 0 ? "?" : $"≥{known:N0}";
}
public sealed record TeamSnapshot(string Id, string Goal, DateTimeOffset Updated, TeamMember[] Members,
    TeamEdge[] Edges, TeamNotice[] Inbox, BoardEntry[] Board, TeamBill Bill, string? DoneWhen = null,
    bool Headless = false, string KeepAlive = "auto")
{
    /// <summary>团队级自主派发 token 硬预算上限（null 表示仅按宿主全局预算控制）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? TokenBudget { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RunsWithoutWindow => KeepAlive == "finish" || KeepAlive == "auto" && Headless;
    public int ActiveSlots => Members.Count(m => m.State == "running");

    // A UI confirmation must address the exact host request shown to the human. Display text,
    // list positions, and the currently selected member are never used to construct authority.
    public TeamCommand? ProposalConfirmation(TeamNotice? notice)
    {
        if (notice is not { From: "host", To: "human", Delivery: "proposal_check", Refs: [_, _, var generation, var target] } ||
            string.IsNullOrWhiteSpace(notice.Id) || string.IsNullOrWhiteSpace(generation) ||
            !Members.Any(m => m.Id == target && m.Workspace == "rw") || !Inbox.Contains(notice)) return null;
        return new("approve_proposal", Id, target, Id: notice.Id, VerifiedGeneration: generation);
    }
}
// A command receipt, not a property of the team: concurrent batches may have identical task names.
public sealed record TeamResult(TeamSnapshot[] Teams, string? Message = null, BoardEntry? Entry = null, TeamPolicy? Policy = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? CreatedMemberIds = null)
{
    /// <summary>客户端本地标记：本帧是否仅由瞬态活动微帧合成（收件箱/通知中心可直接跳过重扫）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsActivityOnly { get; init; }
}

/// <summary>团队订阅模式：Alerts 仅推送人工待办与目录变更（零活动抖动），Full 推送完整拓扑与瞬态活动微帧。</summary>
public enum TeamWatchMode
{
    Full,
    Alerts
}

public sealed record HostTeamSubscribeArgs(string? Mode = null);

/// <summary>单团队增量推送帧：仅携带发生持久变化的团队与已删除团队 ID，不再每次重推全部历史团队。</summary>
public sealed record TeamDeltaPayload(TeamSnapshot[] Upserted, string[] Removed, bool AlertsOnly = false);

/// <summary>单成员瞬态活动微帧：仅几十字节，不触发整队快照序列化。</summary>
public sealed record TeamActivityTick(string TeamId, string MemberId, string? Activity, long? MemberTokens = null, long? TeamTokens = null);

public sealed record TeamActivityPayload(TeamActivityTick[] Updates);

/// <summary>外部操作者（MCP / team.external）允许动作的单一事实源。</summary>
public static class TeamExternalContract
{
    public static readonly string[] AllowedActions =
    [
        "list", "status", "observe", "bill", "board_list", "read",
        "wait", "read_result", "summon", "attach", "send", "steer", "stop"
    ];

    private static readonly HashSet<string> AllowedSet = new(AllowedActions, StringComparer.Ordinal);

    public static bool IsAllowedAction(string? action) =>
        !string.IsNullOrEmpty(action) && AllowedSet.Contains(action);
}
