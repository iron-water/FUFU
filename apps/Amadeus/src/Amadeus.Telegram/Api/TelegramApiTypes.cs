using System.Text.Json;

namespace Amadeus.Telegram;

/// <summary>
/// Telegram 官方与自托管 Bot API 常量与强类型模型。
/// </summary>
public static class TelegramConstants
{
    public const string DefaultApiBaseUrl = "https://api.telegram.org";
    public const long GroupAnonymousBotId = 1_087_968_824L;
    public const long TelegramServiceChatId = 777_000L;
    public const long ChannelBotId = 136_817_688L;

    public const int MaxTextUtf16Units = 4096;
    public const int MaxCaptionUtf16Units = 1024;
    public const int MaxRichMarkdownChars = 32_768;
    public const int MaxEntitiesPerMessage = 100;
    public const int MaxCallbackDataUtf8Bytes = 64;
    public const int MaxMediaGroupItems = 10;
    public const long MaxCloudDownloadBytes = 20L * 1024 * 1024;
    public const long MaxUploadBytes = 50L * 1024 * 1024;
    public const long MaxPhotoUploadBytes = 10L * 1024 * 1024;
    public const long MaxStickerUploadBytes = 512L * 1024;
    public const int MaxPhotoDimensionSum = 10_000;
    public const double MaxPhotoAspectRatio = 20.0;
    public const int MaxForkGetMessagesBatch = 50;

    public static readonly IReadOnlyList<string> DefaultAllowedUpdates =
    [
        "message",
        "edited_message",
        "channel_post",
        "edited_channel_post",
        "callback_query",
        "inline_query",
        "chosen_inline_result",
        "message_reaction",
        "message_reaction_count",
        "chat_member",
        "my_chat_member",
        "chat_join_request",
        "business_message",
        "edited_business_message",
        "deleted_business_messages",
        "guest_message",
    ];
}

public enum TelegramErrorKind
{
    Api,
    Http,
    NonJson,
    Timeout,
    Ssl,
}

/// <summary>
/// 脱敏后的 Telegram API 异常：绝不包含令牌、请求 URL 或原始网络异常栈。
/// </summary>
public sealed class TelegramApiException : Exception
{
    public int Code { get; }
    public string Description { get; }
    public double? RetryAfterSeconds { get; }
    public TelegramErrorKind Kind { get; }
    public bool NeverSent { get; }

    public TelegramApiException(
        int code,
        string description,
        double? retryAfterSeconds = null,
        TelegramErrorKind kind = TelegramErrorKind.Api,
        bool neverSent = false)
        : base($"Telegram API error ({kind}, code {code}): {TelegramRedactor.Shared.Redact(description)}")
    {
        Code = code;
        Description = TelegramRedactor.Shared.Redact(description);
        RetryAfterSeconds = retryAfterSeconds;
        Kind = kind;
        NeverSent = neverSent;
    }

    public bool IsRateLimited => Code == 429;
    public bool IsAuthFatal => Kind == TelegramErrorKind.Api && Code is 401 or 404 && !IsMethodNotFound;
    public bool IsConflict => Kind == TelegramErrorKind.Api && Code == 409;
    public bool IsLoggedOut => Kind == TelegramErrorKind.Api && Code == 400 &&
                               Description.Contains("logged out", StringComparison.OrdinalIgnoreCase);

    public bool IsMethodNotFound =>
        Kind == TelegramErrorKind.Api && (Code == 404 || Code == 400) &&
        (Description.Contains("unknown method", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("unsupported method", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("method not found", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("method is not available", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("method is not supported", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("not implemented", StringComparison.OrdinalIgnoreCase));

    public bool IsRichUnsupported =>
        Kind == TelegramErrorKind.Api && Code is 400 or 404 &&
        !Description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) &&
        !Description.Contains("user not found", StringComparison.OrdinalIgnoreCase) &&
        !Description.Contains("message to be replied", StringComparison.OrdinalIgnoreCase) &&
        !Description.Contains("reply message not found", StringComparison.OrdinalIgnoreCase) &&
        (IsMethodNotFound ||
         Description.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
         (Code == 404 && Description.Contains("not found", StringComparison.OrdinalIgnoreCase)));

    public bool IsEntityParseError =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        (Description.Contains("can't parse", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("entit", StringComparison.OrdinalIgnoreCase));

    public bool IsVoiceForbidden =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        Description.Contains("voice_messages_forbidden", StringComparison.OrdinalIgnoreCase);

    public bool IsMessageNotModified =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        Description.Contains("message is not modified", StringComparison.OrdinalIgnoreCase);

    public bool IsReactionInvalid =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        Description.Contains("reaction_invalid", StringComparison.OrdinalIgnoreCase);

    public bool IsMessageToReactNotFound =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        StripBadRequestPrefix(Description).Equals("message to react not found", StringComparison.OrdinalIgnoreCase);

    public bool IsRemoteUrlFetchFailure =>
        Kind == TelegramErrorKind.Api && Code == 400 &&
        (Description.Contains("failed to get http url content", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("wrong type of the web page content", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("wrong file identifier/http url specified", StringComparison.OrdinalIgnoreCase));

    /// <summary>永久不可恢复的投递拒绝（不要无谓重试 3 次，修复 Diana bug）。</summary>
    public bool IsPermanentSendError =>
        Kind == TelegramErrorKind.Api &&
        (Code == 403 ||
         Description.Contains("bot was blocked by the user", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("user is deactivated", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("bot was kicked", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("chat write forbidden", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("not enough rights", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("peer_id_invalid", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("channel_private", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("message is too long", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("file too big", StringComparison.OrdinalIgnoreCase) ||
         Description.Contains("request entity too large", StringComparison.OrdinalIgnoreCase));

    public bool IsBenignError =>
        Code == 403 ||
        IsMessageNotModified ||
        Description.Contains("bot was blocked by the user", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("user is deactivated", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("bot was kicked", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("not enough rights", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("message to be replied not found", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("query is too old", StringComparison.OrdinalIgnoreCase) ||
        Description.Contains("message_id_invalid", StringComparison.OrdinalIgnoreCase);

    public bool IsTransportTransient =>
        Kind is TelegramErrorKind.Http or TelegramErrorKind.NonJson or TelegramErrorKind.Timeout or TelegramErrorKind.Ssl ||
        Code is 408 or 429 ||
        Code >= 500;

    public string Category =>
        IsLoggedOut ? "logged_out" :
        IsAuthFatal ? "auth" :
        IsConflict ? "conflict" :
        IsRateLimited ? "rate_limit" :
        Kind == TelegramErrorKind.Timeout ? "timeout" :
        Kind == TelegramErrorKind.Ssl ? "ssl" :
        Kind == TelegramErrorKind.Http ? "network" :
        IsPermanentSendError ? "permanent" :
        IsRichUnsupported ? "unsupported" :
        IsEntityParseError ? "parse" :
        "error";

    private static string StripBadRequestPrefix(string text)
    {
        const string prefix = "Bad Request:";
        var trimmed = text.Trim();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..].Trim()
            : trimmed;
    }
}

public sealed record TelegramBotIdentity(
    long Id,
    string Username,
    string FirstName,
    bool CanReadAllGroupMessages);

public sealed record TelegramFileInfo(
    string FileId,
    string FileUniqueId,
    long? FileSize,
    string? FilePath);

public sealed record TelegramBotCommand(string Command, string Description);

public enum TelegramCommandScopeKind
{
    AllPrivateChats,
    AllGroupChats,
    AllChatAdministrators,
    Chat,
}

public sealed record TelegramCommandScope(TelegramCommandScopeKind Kind, long? ChatId = null);

public sealed record TelegramEntity(
    string Type,
    int Offset,
    int Length,
    string? Url = null,
    long? UserId = null,
    string? Language = null,
    string? CustomEmojiId = null);

public sealed record TelegramInlineButton(
    string Text,
    string? CallbackData = null,
    string? Url = null,
    string? WebAppUrl = null,
    string? Style = null);

public sealed record TelegramInlineKeyboardMarkup(
    IReadOnlyList<IReadOnlyList<TelegramInlineButton>> Rows);

public sealed record TelegramChatMemberInfo(
    long UserId,
    string Status,
    bool IsMember,
    bool CanPromoteMembers,
    bool? CanSendMessages,
    long? UntilDate,
    string? CustomTitle,
    string? Tag,
    string? Username,
    string? DisplayName,
    bool IsBot);

public sealed record TelegramChatInfo(
    long Id,
    string Type,
    string? Title,
    string? Username,
    bool IsForum,
    int? MemberCount,
    string? PhotoBigFileId,
    string? PhotoSmallFileId,
    int? AccentColorId,
    string? BackgroundCustomEmojiId,
    string? AvailableReactionsKind,
    IReadOnlyList<string>? AvailableReactions,
    string? PermissionsJson);

public sealed record TelegramReactionItem(string Type, string? Emoji = null, string? CustomEmojiId = null);

public sealed record TelegramSendResult(
    long ChatId,
    long MessageId,
    long Date,
    JsonElement RawMessage);

public sealed record TelegramWebhookInfo(string? Url, int PendingUpdateCount);

public sealed record TelegramUserInfo(long Id, string? Username, string? DisplayName, string? EmojiStatusCustomEmojiId);

public sealed record TelegramStickerSetItem(
    string FileId,
    string FileUniqueId,
    string? Emoji,
    bool IsAnimated,
    bool IsVideo,
    string? SetName);

public sealed record TelegramUploadMedia(
    string Kind,
    string FileName,
    Func<Stream> OpenStream,
    long? ByteLength = null,
    string? ContentType = null,
    bool HasSpoiler = false,
    string? Caption = null,
    IReadOnlyList<TelegramEntity>? CaptionEntities = null,
    int? Width = null,
    int? Height = null,
    int? DurationSeconds = null);
