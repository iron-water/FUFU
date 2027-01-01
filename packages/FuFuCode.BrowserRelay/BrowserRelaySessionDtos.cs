using FuFuCode.App.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.BrowserRelay;

/// <summary>
/// 浏览器网关与远程客户端共享的强类型线协议 DTO（替代匿名对象，保证字段名与前端 protocol.ts 单一真源一致）。
/// </summary>
public sealed record SessionDirectoryDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("access")] string Access,
    [property: JsonPropertyName("alias")] string? Alias,
    [property: JsonPropertyName("displayName")] string DisplayName);

public sealed record WorkspaceSectionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record WorkspaceSessionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("backendName")] string BackendName,
    [property: JsonPropertyName("lastOpenedUtc")] DateTimeOffset LastOpenedUtc,
    [property: JsonPropertyName("archived")] bool Archived,
    [property: JsonPropertyName("pinned")] bool Pinned,
    [property: JsonPropertyName("established")] bool Established,
    [property: JsonPropertyName("activity")] string Activity,
    [property: JsonPropertyName("isActiveHostSession")] bool IsActiveHostSession,
    [property: JsonPropertyName("pendingApprovals")] int PendingApprovals,
    [property: JsonPropertyName("parentSessionId")] string? ParentSessionId,
    [property: JsonPropertyName("forkEntryId")] string? ForkEntryId,
    [property: JsonPropertyName("additionalDirectories")] IReadOnlyList<SessionDirectoryDto> AdditionalDirectories);

public sealed record WorkspaceProjectDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sessions")] IReadOnlyList<WorkspaceSessionDto> Sessions);

public sealed record WorkspaceTreeDto(
    [property: JsonPropertyName("activeSessionId")] string? ActiveSessionId,
    [property: JsonPropertyName("activeProjectPath")] string? ActiveProjectPath,
    [property: JsonPropertyName("sections")] IReadOnlyList<WorkspaceSectionDto> Sections,
    [property: JsonPropertyName("projects")] IReadOnlyList<WorkspaceProjectDto> Projects);

public sealed record PastSessionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("projectName")] string ProjectName,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("modified")] long Modified);

public sealed record RegisteredProjectDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string Name);

public sealed record SessionDirectoriesDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("primaryRoot")] string PrimaryRoot,
    [property: JsonPropertyName("additionalDirectories")] IReadOnlyList<SessionDirectoryDto> AdditionalDirectories);

public sealed record DequeueLastResultDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonPropertyName("wasSteering"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? WasSteering = null,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);

public sealed record ModelOptionDto(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("current")] bool Current);

public sealed record ModelsResponseDto(
    [property: JsonPropertyName("currentModel")] string? CurrentModel,
    [property: JsonPropertyName("currentThinking")] string CurrentThinking,
    [property: JsonPropertyName("thinkingLevels")] IReadOnlyList<string> ThinkingLevels,
    [property: JsonPropertyName("models")] IReadOnlyList<ModelOptionDto> Models);

public sealed record CompactResultDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("summary")] string? Summary);

public sealed record UiResponseResultDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("approved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Approved = null,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);

public sealed record PendingUiRequestDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("rawId")] string RawId,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("allowSession")] bool AllowSession,
    [property: JsonPropertyName("receivedAtUtc")] DateTimeOffset ReceivedAtUtc,
    [property: JsonPropertyName("payload")] JsonElement Payload);

public sealed record GitChangeFileDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("oldPath")] string? OldPath,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("indexStatus")] string? IndexStatus,
    [property: JsonPropertyName("worktreeStatus")] string? WorktreeStatus,
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("isBinary")] bool? IsBinary,
    [property: JsonPropertyName("addedLines")] int? AddedLines,
    [property: JsonPropertyName("removedLines")] int? RemovedLines);

public sealed record GitChangesResponseDto(
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("projectPath")] string ProjectPath,
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("files")] IReadOnlyList<GitChangeFileDto> Files);

public sealed record GitDiffLineDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")] string Text);

public sealed record GitDiffHunkDto(
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("oldStart")] int OldStart,
    [property: JsonPropertyName("oldLines")] int OldLines,
    [property: JsonPropertyName("newStart")] int NewStart,
    [property: JsonPropertyName("newLines")] int NewLines,
    [property: JsonPropertyName("lines")] IReadOnlyList<GitDiffLineDto> Lines);

public sealed record GitDiffResponseDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("oldPath")] string? OldPath,
    [property: JsonPropertyName("isBinary")] bool? IsBinary,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("hunks")] IReadOnlyList<GitDiffHunkDto> Hunks);

public sealed record SessionUsageDto(
    [property: JsonPropertyName("input")] long? Input,
    [property: JsonPropertyName("output")] long? Output,
    [property: JsonPropertyName("assistantMessages")] int AssistantMessages);

public sealed record SessionSummaryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("projectPath")] string ProjectPath,
    [property: JsonPropertyName("projectName")] string ProjectName,
    [property: JsonPropertyName("additionalDirectories")] IReadOnlyList<SessionDirectoryDto> AdditionalDirectories,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("backendName")] string BackendName,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("thinkingLevel")] string ThinkingLevel,
    [property: JsonPropertyName("executionMode")] string ExecutionMode,
    [property: JsonPropertyName("canSendImages")] bool CanSendImages,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("activity")] string Activity,
    [property: JsonPropertyName("canSend")] bool CanSend,
    [property: JsonPropertyName("canStop")] bool CanStop,
    [property: JsonPropertyName("queuedCount")] int QueuedCount,
    [property: JsonPropertyName("queuedTexts")] IReadOnlyList<string> QueuedTexts,
    [property: JsonPropertyName("planSnippet")] string? PlanSnippet,
    [property: JsonPropertyName("usage")] SessionUsageDto Usage);

public sealed record ChatBlockDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonPropertyName("toolCallId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolCallId = null,
    [property: JsonPropertyName("toolName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolName = null,
    [property: JsonPropertyName("inputJson"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InputJson = null,
    [property: JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Status = null,
    [property: JsonPropertyName("statusText"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StatusText = null,
    [property: JsonPropertyName("output"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Output = null,
    [property: JsonPropertyName("isError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsError = null,
    [property: JsonPropertyName("durationMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DurationMs = null)
{
    public static ChatBlockDto From(MessageBlock block, bool includeToolDetails = true) => block switch
    {
        TextBlock t => new ChatBlockDto("text", Text: t.Text),
        ThinkingBlock th => new ChatBlockDto("thinking", Text: th.Text),
        ToolCallBlock tc => new ChatBlockDto(
            "toolCall",
            ToolCallId: tc.ToolCallId,
            ToolName: tc.ToolName,
            // 工具原参（尤其 ask_user）和输出可能重复交互正文与答复。
            InputJson: includeToolDetails ? tc.InputJson : null,
            Status: tc.Status.ToString(),
            StatusText: includeToolDetails ? tc.StatusText : null,
            Output: includeToolDetails ? tc.Output : null,
            IsError: tc.IsErrorOutput,
            DurationMs: tc.DurationMs),
        _ => new ChatBlockDto("unknown")
    };
}

public sealed record ChatMessageDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("isComplete")] bool IsComplete,
    [property: JsonPropertyName("blocks")] IReadOnlyList<ChatBlockDto> Blocks)
{
    public static ChatMessageDto From(ChatMessage message, bool includeToolDetails = true) => new(
        message.Id,
        message.Role == MessageRole.User ? "user" : "assistant",
        message.Model,
        message.IsComplete,
        message.Blocks.Select(block => ChatBlockDto.From(block, includeToolDetails)).ToArray());
}

public sealed record SessionSnapshotDto(
    [property: JsonPropertyName("epoch")] string Epoch,
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("session")] SessionSummaryDto Session,
    [property: JsonPropertyName("hasEarlier")] bool HasEarlier,
    [property: JsonPropertyName("totalMessages")] int TotalMessages,
    [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessageDto> Messages,
    [property: JsonPropertyName("pendingUi")] IReadOnlyList<PendingUiRequestDto> PendingUi);

public sealed record SessionEntriesPageDto(
    [property: JsonPropertyName("epoch")] string Epoch,
    [property: JsonPropertyName("hasEarlier")] bool HasEarlier,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessageDto> Messages);

public sealed record EmptyEventPayloadDto
{
    public static EmptyEventPayloadDto Instance { get; } = new();
}

public sealed record WorkspaceTreeChangedEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("projectPath")] string ProjectPath);

public sealed record SessionStatusEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("activity")] string Activity,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("thinkingLevel")] string? ThinkingLevel,
    [property: JsonPropertyName("executionMode")] string? ExecutionMode,
    [property: JsonPropertyName("canSend")] bool CanSend,
    [property: JsonPropertyName("canStop")] bool CanStop,
    [property: JsonPropertyName("queuedCount")] int QueuedCount,
    [property: JsonPropertyName("queuedTexts")] IReadOnlyList<string> QueuedTexts,
    [property: JsonPropertyName("additionalDirectories")] IReadOnlyList<SessionDirectoryDto> AdditionalDirectories);

public sealed record UiRequestEventDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("rawId")] string RawId,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("allowSession")] bool AllowSession,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("toolName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolName = null,
    [property: JsonPropertyName("summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary = null);

public sealed record GlobalUiRequestEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("projectName")] string ProjectName,
    [property: JsonPropertyName("approvalId")] string ApprovalId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("allowSession")] bool AllowSession);

public sealed record UiRequestClosedEventDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("accepted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Accepted = null,
    [property: JsonPropertyName("approved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Approved = null,
    [property: JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null,
    [property: JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null);

public sealed record GlobalUiRequestClosedEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("approvalId")] string ApprovalId);

public sealed record MessageStartedEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("model")] string? Model);

public sealed record BlockStartedEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("toolCallId")] string? ToolCallId,
    [property: JsonPropertyName("toolName")] string? ToolName);

public sealed record TextDeltaEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("delta")] string Delta);

public sealed record ThinkingDeltaEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("delta")] string Delta);

public sealed record ToolDeltaEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("toolCallId")] string ToolCallId,
    [property: JsonPropertyName("jsonFragment")] string JsonFragment);

public sealed record ToolStatusEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("toolCallId")] string ToolCallId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("statusText")] string? StatusText,
    [property: JsonPropertyName("durationMs")] long? DurationMs);

public sealed record BlockFinishedEventDto(
    [property: JsonPropertyName("messageId")] string MessageId,
    [property: JsonPropertyName("contentIndex")] int ContentIndex,
    [property: JsonPropertyName("block")] ChatBlockDto Block);

public sealed record MessageFinishedEventDto(
    [property: JsonPropertyName("message")] ChatMessageDto Message,
    [property: JsonPropertyName("usage")] UsageInfo? Usage);

public sealed record GlobalSessionActivityEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("activity")] string Activity);

public sealed record QueueChangedEventDto(
    [property: JsonPropertyName("queuedCount")] int QueuedCount,
    [property: JsonPropertyName("queuedTexts")] IReadOnlyList<string> QueuedTexts,
    [property: JsonPropertyName("steering")] IReadOnlyList<bool>? Steering);

public sealed record QueueClearedEventDto(
    [property: JsonPropertyName("clearedTexts")] IReadOnlyList<string> ClearedTexts);

public sealed record TurnSettledEventDto(
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("summary")] string? Summary);

public sealed record GlobalTurnSettledEventDto(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("projectId")] string ProjectId,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("summary")] string? Summary);

public sealed record SessionErrorEventDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("message")] string Message);

internal sealed record PathSecurityProbeDto(
    [property: JsonPropertyName("path")] string Path);
