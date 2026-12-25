using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Core.Extensions;

/// <summary>
/// 用户定时任务契约（automation.cron 扩展发布存储服务）。
/// </summary>
public sealed record ScheduledTaskItem(
    string Id,
    string? SessionId,
    DateTimeOffset DueAt,
    string Prompt,
    bool AutoRun,
    string State = "pending",
    string? Error = null)
{
    // 保留旧构造器与存档。未指定 Tasks 时仍为单会话；指定后只允许由宿主发起新团队，
    // SessionId 指向已有的起源会话，Prompt 即团队目标。空数组不是单会话的回退开关。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeamTask[]? Tasks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DoneWhen { get; init; }

    // 仅记录本次调集的回执，不用作下一次调集的目标或授权。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? CreatedMemberIds { get; init; }

    /// <summary>可选周期心跳间隔（秒，大于 0 时在每次派发后自动滚动到下一次到期）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RepeatSeconds { get; init; }

    /// <summary>周期任务剩余触发次数（null 表示持续重复直至手动移除）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RemainingRuns { get; init; }

    /// <summary>若指定已有团队 ID，则作为团队内心跳巡检唤醒目标协调者，而不是创建新团队。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetTeamId { get; init; }
}

/// <summary>
/// 用户定时任务存储统一接口。
/// </summary>
public interface IScheduleStore
{
    IReadOnlyList<ScheduledTaskItem> Tasks { get; }
    string? LoadError { get; }
    void Reload();
    void Save(IReadOnlyList<ScheduledTaskItem> tasks);
    bool TryClaim(string id, string state);
    void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit);
    void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit);
}
