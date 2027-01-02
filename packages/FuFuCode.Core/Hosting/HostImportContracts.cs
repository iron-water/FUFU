using System.Text.Json.Serialization;

namespace FuFuCode.Core.Hosting;

/// <summary>已注册外部 Agent 会话导入源的本机探测状态。</summary>
public sealed record HostImportSourceInfo(
    string Id,
    string DisplayName,
    string Badge,
    bool Available,
    IReadOnlyList<string> DetectedRoots,
    int EstimatedSessions,
    string Description,
    IReadOnlyList<string>? Aliases = null);

/// <summary>扫描外部会话候选的参数（仅读磁盘，零修改）。</summary>
public sealed record HostImportScanArgs(
    IReadOnlyList<string>? Sources = null,
    IReadOnlyList<string>? FromPaths = null,
    string? ScopePath = null,
    bool AllProjects = false,
    string? Query = null,
    bool IncludeSubagents = false,
    bool IncludeUnchanged = true);

/// <summary>单条外部会话候选的轻量元数据与同步状态。</summary>
public sealed record HostImportCandidate(
    string SourceId,
    string SourceDisplayName,
    string SourceBadge,
    string ExternalId,
    string BranchId,
    string SourcePath,
    string? Title,
    string? OriginalWorkspace,
    string? ResolvedWorkspace,
    string? FoldedFrom,
    string? SourceModel,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? UpdatedUtc,
    int MessageCountEstimate,
    long SizeBytes,
    bool IsSubagent,
    /// <summary>同步状态：new / unchanged / updatable / diverged。</summary>
    string SyncStatus,
    string? ExistingSessionId,
    string? ExistingSessionName,
    string SourceFingerprint);

/// <summary>扫描结果快照。</summary>
public sealed record HostImportScanResult(
    IReadOnlyList<HostImportCandidate> Candidates,
    IReadOnlyList<HostImportSourceInfo> Sources,
    IReadOnlyList<string> Warnings);

/// <summary>单条外部会话的只读预览参数。</summary>
public sealed record HostImportPreviewArgs(
    string SourceId,
    string SourcePath,
    string? ExternalId = null,
    string? BranchId = null);

/// <summary>预览消息摘要项。</summary>
public sealed record HostImportPreviewMessage(
    string Role,
    string Preview,
    int ToolCallCount,
    int ImageCount,
    bool HasThinking,
    DateTimeOffset? Timestamp);

/// <summary>单条外部会话的只读预览结果（不落盘）。</summary>
public sealed record HostImportPreviewResult(
    HostImportCandidate Candidate,
    int TotalMessages,
    int UserMessages,
    int AssistantMessages,
    int ToolCalls,
    int Images,
    int ThinkingBlocks,
    string? SourceModel,
    IReadOnlyList<HostImportPreviewMessage> HeadMessages,
    IReadOnlyList<HostImportPreviewMessage> TailMessages,
    IReadOnlyList<string> Warnings);

/// <summary>执行批量/定向导入的参数。</summary>
public sealed record HostImportRunArgs(
    IReadOnlyList<string>? Sources = null,
    IReadOnlyList<string>? FromPaths = null,
    IReadOnlyList<string>? SelectedIds = null,
    string? ScopePath = null,
    string? ProjectPath = null,
    bool AllProjects = false,
    /// <summary>保真档位：standard（默认双层保真）/ transcript-only（轻量纯对话）。</summary>
    string Mode = "standard",
    /// <summary>冲突策略：skip（默认幂等跳过）/ update（原地刷新未续聊副本）/ duplicate（另存新副本）。</summary>
    string OnConflict = "skip",
    bool IncludeSubagents = false,
    bool DryRun = false);

/// <summary>单条外部会话导入结果。</summary>
public sealed record HostImportEntryResult(
    string SourceId,
    string SourceBadge,
    string SourcePath,
    string ExternalId,
    string BranchId,
    string? SessionId,
    string? SessionName,
    string? ProjectPath,
    string? OriginalWorkspace,
    int MessageCount,
    int ToolCallCount,
    int ImageCount,
    long Bytes,
    /// <summary>结局：imported / updated / skipped / failed。</summary>
    string Status,
    string? Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Warnings = null);

/// <summary>整批导入结果报告。</summary>
public sealed record HostImportRunResult(
    bool DryRun,
    string Mode,
    string OnConflict,
    int Imported,
    int Updated,
    int Skipped,
    int Failed,
    long TotalBytes,
    IReadOnlyList<HostImportEntryResult> Entries);
