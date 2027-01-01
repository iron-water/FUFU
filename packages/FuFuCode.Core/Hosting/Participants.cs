using System.Text.Json.Serialization;
using Fumo.Kernel;

namespace FuFuCode.Core.Hosting;

/// <summary>游牧思考主体当前驻留的房间位置（工作区 + 会话 + 可选团队）。</summary>
public sealed record ParticipantResidence(
    string ProjectPath,
    string SessionId,
    string? TeamId = null);

/// <summary>跨项目常驻思考主体元数据（Residence 为 null 表示 parked 休眠态，思维快照保活于磁盘）。</summary>
public sealed record ParticipantRecord(
    string Id,
    string Handle,
    string? ParentId = null,
    ParticipantResidence? Residence = null,
    string? MindSnapshotFile = null,
    string[]? Subscriptions = null,
    string? ModelId = null,
    string? ReasoningEffort = null,
    string? Goal = null,
    DateTimeOffset CreatedAtUtc = default,
    DateTimeOffset UpdatedAtUtc = default)
{
    [JsonIgnore]
    public bool IsParked => Residence is null;
}

/// <summary>主体跨房间/跨项目迁徙结果（显式回报目标房间重算后的审批档位与锁状态）。</summary>
public sealed record ParticipantMoveResult(
    ParticipantRecord Participant,
    string? PreviousSessionId,
    string TargetSessionId,
    string TargetProjectPath,
    ApprovalLevel EffectiveTargetApproval,
    bool TargetApprovalLocked);
