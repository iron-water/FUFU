namespace Fumo.Kernel;

/// <summary>思维载体迁出前的来源房间锚点，仅作可追溯元数据，不携带任何源工作区权限或锁。</summary>
public sealed record ParticipantMindSource(
    string ChannelId,
    long Sequence,
    string? Workspace = null);

/// <summary>
/// 与具体工作房间解耦的可序列化思考主体思维快照（Participant ≠ Channel）：
/// 仅携带完整对话思维视图、目标/计划摘要与模型偏好；严禁携带源项目的权限锁、提权记录或目录授权。
/// </summary>
public sealed record ParticipantMindSnapshot(
    string ParticipantId,
    string? Handle,
    IReadOnlyList<PureAgentMessage> ContextView,
    string? Goal = null,
    string? PlanSnippet = null,
    string? ModelId = null,
    string? ReasoningEffort = null,
    ParticipantMindSource? Source = null,
    DateTimeOffset? CapturedAtUtc = null);
