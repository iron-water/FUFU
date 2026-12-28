using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Amadeus.Telegram;

/// <summary>
/// 零 SDK Telegram Bot API 客户端：
/// - 独立代理 SocketsHttpHandler（不污染进程环境变量）；
/// - 按方法分级超时（普通 10s / 动作 3.5s / 下载 30s / 上传 120s / 长轮询 pollTimeout+10s）；
/// - 严格非幂等重试门禁（send/forward/copy/create/add/refund 仅在 429 或 ECONNREFUSED/ENOTFOUND/EAI_AGAIN 重试）；
/// - 流式 multipart 上传与带字节上限的流式下载（防 --local 目录穿越与 OOM）；
/// - 内置 PollWatch（干涸检测）与 PollGuard（连续 3 次 400 Logged out 自停信号）。
/// </summary>
public sealed partial class TelegramBotClient : IDisposable
{
    private const int MaxApiResponseBytes = 8 * 1024 * 1024;
    private const int LoggedOutStrikeLimit = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [GeneratedRegex(@"^(send|forward|copy|create|add|refund)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonIdempotentMethodRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex MethodNameRegex();

    private readonly TelegramOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TelegramMetrics _metrics;
    private readonly TelegramLog _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private int _loggedOutStrikes;
    private int _draftIdCounter;
    private bool _disposed;

    public TelegramMetrics Metrics => _metrics;
    public event Action? FatalLoggedOutDetected;

    public TelegramBotClient(
        TelegramOptions options,
        HttpClient? httpClient = null,
        TelegramMetrics? metrics = null,
        TelegramLog? log = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? now = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _metrics = metrics ?? new TelegramMetrics(_now);
        _log = log ?? new TelegramLog();
        _delay = delay ?? ((span, ct) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, ct));

        if (!string.IsNullOrWhiteSpace(options.ApiBaseUrl))
            TelegramRedactor.Shared.RegisterSecret(options.ApiBaseUrl);
        if (!string.IsNullOrWhiteSpace(options.ProxyUrl))
            TelegramRedactor.Shared.RegisterSecret(options.ProxyUrl);

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            };
            if (!string.IsNullOrWhiteSpace(options.ProxyUrl))
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(options.ProxyUrl);
            }
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
    }

    public string ApiRoot => _options.ApiBaseUrl.TrimEnd('/');

    public int NextDraftId()
    {
        var next = Interlocked.Increment(ref _draftIdCounter) & int.MaxValue;
        return next == 0 ? Interlocked.Increment(ref _draftIdCounter) & int.MaxValue : next;
    }

    public async Task<TelegramBotIdentity> GetMeAsync(CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getMe", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var r = doc.RootElement.GetProperty("result");
        return new TelegramBotIdentity(
            Id: r.GetProperty("id").GetInt64(),
            Username: TryGetString(r, "username") ?? string.Empty,
            FirstName: TryGetString(r, "first_name") ?? string.Empty,
            CanReadAllGroupMessages: TryGetBool(r, "can_read_all_group_messages"));
    }

    public async Task<TelegramWebhookInfo> GetWebhookInfoAsync(CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getWebhookInfo", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var r = doc.RootElement.GetProperty("result");
        return new TelegramWebhookInfo(
            Url: TryGetString(r, "url"),
            PendingUpdateCount: TryGetInt32(r, "pending_update_count") ?? 0);
    }

    public async Task DeleteWebhookAsync(bool dropPendingUpdates = false, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("deleteWebhook", new { drop_pending_updates = dropPendingUpdates }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JsonElement>> GetUpdatesAsync(
        long offset,
        int? timeoutSeconds = null,
        IReadOnlyList<string>? allowedUpdates = null,
        CancellationToken ct = default)
    {
        var pollSec = Math.Clamp(timeoutSeconds ?? _options.PollTimeoutSeconds, 0, 50);
        var httpTimeout = pollSec == 0 ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(pollSec + 10);
        object body = offset > 0
            ? new
            {
                offset,
                timeout = pollSec,
                limit = 100,
                allowed_updates = allowedUpdates ?? _options.AllowedUpdates,
            }
            : new
            {
                timeout = pollSec,
                limit = 100,
                allowed_updates = allowedUpdates ?? _options.AllowedUpdates,
            };

        try
        {
            using var doc = await InvokeJsonOnceAsync("getUpdates", body, httpTimeout, ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _loggedOutStrikes, 0);
            var arr = doc.RootElement.GetProperty("result");
            if (arr.ValueKind != JsonValueKind.Array)
                throw new TelegramApiException(502, "getUpdates result was not an array", kind: TelegramErrorKind.NonJson);

            var list = new List<JsonElement>(arr.GetArrayLength());
            foreach (var item in arr.EnumerateArray())
                list.Add(item.Clone());

            if (_metrics.RecordPollSuccess(list.Count))
                _log.Warn("telegram_poll", "dry_spell", new Dictionary<string, object?> { ["category"] = "dry_spell" });
            return list;
        }
        catch (TelegramApiException ex)
        {
            _metrics.RecordPollError();
            if (ex.IsLoggedOut)
            {
                var strikes = Interlocked.Increment(ref _loggedOutStrikes);
                _log.Error("telegram_poll", "logged_out", new Dictionary<string, object?> { ["category"] = "logged_out", ["strikes"] = strikes });
                if (strikes >= LoggedOutStrikeLimit)
                    FatalLoggedOutDetected?.Invoke();
            }
            throw;
        }
    }

    public async Task SetMyCommandsAsync(
        IReadOnlyList<TelegramBotCommand> commands,
        TelegramCommandScope? scope = null,
        string? languageCode = null,
        bool isEphemeral = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var payload = new Dictionary<string, object?>
        {
            ["commands"] = commands.Select(c =>
            {
                var item = new Dictionary<string, object?>
                {
                    ["command"] = c.Command,
                    ["description"] = c.Description,
                };
                if (isEphemeral && scope?.Kind is not TelegramCommandScopeKind.AllPrivateChats)
                    item["is_ephemeral"] = true;
                return item;
            }).ToArray(),
        };
        if (scope is not null)
        {
            payload["scope"] = scope.Kind switch
            {
                TelegramCommandScopeKind.AllPrivateChats => new { type = "all_private_chats" },
                TelegramCommandScopeKind.AllGroupChats => new { type = "all_group_chats" },
                TelegramCommandScopeKind.AllChatAdministrators => new { type = "all_chat_administrators" },
                TelegramCommandScopeKind.Chat when scope.ChatId is { } id => new { type = "chat", chat_id = id },
                _ => throw new ArgumentException("Invalid command scope.", nameof(scope)),
            };
        }
        if (!string.IsNullOrWhiteSpace(languageCode))
            payload["language_code"] = languageCode;

        using var doc = await InvokeJsonAsync("setMyCommands", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task SetChatMenuButtonAsync(string webAppUrl, string text, long? chatId = null, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(webAppUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Telegram web_app menu button requires an https:// URL.", nameof(webAppUrl));

        var payload = new Dictionary<string, object?>
        {
            ["menu_button"] = new { type = "web_app", text, web_app = new { url = webAppUrl } },
        };
        if (chatId.HasValue) payload["chat_id"] = chatId.Value;
        using var doc = await InvokeJsonAsync("setChatMenuButton", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task<TelegramSendResult> SendMessageAsync(
        long chatId,
        string text,
        IReadOnlyList<TelegramEntity>? entities = null,
        string? parseMode = null,
        long? replyToMessageId = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        TelegramInlineKeyboardMarkup? replyMarkup = null,
        bool? disableLinkPreview = null,
        string? businessConnectionId = null,
        long? ephemeralReceiverUserId = null,
        long? ephemeralReplyMessageId = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
        };
        if (entities is { Count: > 0 }) payload["entities"] = SerializeEntities(entities);
        else if (!string.IsNullOrEmpty(parseMode)) payload["parse_mode"] = parseMode;

        // 仅真实话题消息才附带 message_thread_id，修复 Diana 非话题回复串误路由 bug
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;
        if (!string.IsNullOrEmpty(businessConnectionId)) payload["business_connection_id"] = businessConnectionId;
        if (ephemeralReceiverUserId.HasValue)
            payload["ephemeral_message_parameters"] = new { receiver_user_id = ephemeralReceiverUserId.Value };

        if (ephemeralReplyMessageId.HasValue)
            payload["reply_parameters"] = new { ephemeral_message_id = ephemeralReplyMessageId.Value };
        else if (replyToMessageId is > 0)
            payload["reply_parameters"] = new { message_id = replyToMessageId.Value, allow_sending_without_reply = true };

        var noPreview = disableLinkPreview ?? _options.DisableLinkPreview;
        if (noPreview) payload["link_preview_options"] = new { is_disabled = true };
        if (replyMarkup is not null) payload["reply_markup"] = SerializeKeyboard(replyMarkup);

        using var doc = await InvokeJsonAsync("sendMessage", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return ParseSendResult(doc.RootElement.GetProperty("result"), chatId);
    }

    public async Task<TelegramSendResult> SendRichMessageAsync(
        long chatId,
        string markdown,
        bool skipEntityDetection = true,
        long? replyToMessageId = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        long? ephemeralReceiverUserId = null,
        long? ephemeralReplyMessageId = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["rich_message"] = new { markdown, skip_entity_detection = skipEntityDetection },
        };
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;
        if (ephemeralReceiverUserId.HasValue)
            payload["ephemeral_message_parameters"] = new { receiver_user_id = ephemeralReceiverUserId.Value };
        if (ephemeralReplyMessageId.HasValue)
            payload["reply_parameters"] = new { ephemeral_message_id = ephemeralReplyMessageId.Value };
        else if (replyToMessageId is > 0)
            payload["reply_parameters"] = new { message_id = replyToMessageId.Value, allow_sending_without_reply = true };

        using var doc = await InvokeJsonAsync("sendRichMessage", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return ParseSendResult(doc.RootElement.GetProperty("result"), chatId);
    }

    public async Task SendMessageDraftAsync(
        long chatId,
        int draftId,
        string text,
        string? parseMode = null,
        IReadOnlyList<TelegramEntity>? entities = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["draft_id"] = draftId,
            ["text"] = text,
        };
        if (entities is { Count: > 0 }) payload["entities"] = SerializeEntities(entities);
        else if (!string.IsNullOrEmpty(parseMode)) payload["parse_mode"] = parseMode;
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;

        using var doc = await InvokeJsonOnceAsync("sendMessageDraft", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task<TelegramSendResult?> EditMessageTextAsync(
        long chatId,
        long messageId,
        string text,
        IReadOnlyList<TelegramEntity>? entities = null,
        string? parseMode = null,
        TelegramInlineKeyboardMarkup? replyMarkup = null,
        bool? disableLinkPreview = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["text"] = text,
        };
        if (entities is { Count: > 0 }) payload["entities"] = SerializeEntities(entities);
        else if (!string.IsNullOrEmpty(parseMode)) payload["parse_mode"] = parseMode;
        if (disableLinkPreview.HasValue) payload["link_preview_options"] = new { is_disabled = disableLinkPreview.Value };
        if (replyMarkup is not null) payload["reply_markup"] = SerializeKeyboard(replyMarkup);

        using var doc = await InvokeJsonAsync("editMessageText", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var r = doc.RootElement.GetProperty("result");
        return r.ValueKind == JsonValueKind.Object ? ParseSendResult(r, chatId) : null;
    }

    public async Task EditMessageReplyMarkupAsync(
        long chatId,
        long messageId,
        TelegramInlineKeyboardMarkup? replyMarkup,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["reply_markup"] = replyMarkup is null ? new { inline_keyboard = Array.Empty<object>() } : SerializeKeyboard(replyMarkup),
        };
        using var doc = await InvokeJsonAsync("editMessageReplyMarkup", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task EditEphemeralMessageTextAsync(
        long chatId,
        long receiverUserId,
        long ephemeralMessageId,
        string text,
        string? richMarkdown = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["receiver_user_id"] = receiverUserId,
            ["ephemeral_message_id"] = ephemeralMessageId,
        };
        if (!string.IsNullOrEmpty(richMarkdown))
            payload["rich_message"] = new { markdown = richMarkdown, skip_entity_detection = true };
        else
            payload["text"] = text;

        using var doc = await InvokeJsonAsync("editEphemeralMessageText", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task DeleteMessageAsync(long chatId, long messageId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("deleteMessage", new { chat_id = chatId, message_id = messageId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task<TelegramSendResult> ForwardMessageAsync(
        long toChatId,
        long fromChatId,
        long messageId,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        // Telegram forwardMessage 不支持 reply_parameters；如需回复关联请由上层先发引导消息（MaiBot 经验）
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = toChatId,
            ["from_chat_id"] = fromChatId,
            ["message_id"] = messageId,
        };
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;

        using var doc = await InvokeJsonAsync("forwardMessage", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return ParseSendResult(doc.RootElement.GetProperty("result"), toChatId);
    }

    public async Task<TelegramSendResult> SendStickerByIdAsync(
        long chatId,
        string stickerFileIdOrUrl,
        long? replyToMessageId = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["sticker"] = stickerFileIdOrUrl,
        };
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;
        if (replyToMessageId is > 0)
            payload["reply_parameters"] = new { message_id = replyToMessageId.Value, allow_sending_without_reply = true };

        using var doc = await InvokeJsonAsync("sendSticker", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return ParseSendResult(doc.RootElement.GetProperty("result"), chatId);
    }

    public async Task<TelegramSendResult> SendSingleUploadAsync(
        long chatId,
        TelegramUploadMedia media,
        long? replyToMessageId = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        if (media.ByteLength is { } len && len > _options.MaxUploadBytes)
            throw new TelegramApiException(413, "Upload exceeds configured limit", kind: TelegramErrorKind.Api);

        var (method, fieldName) = media.Kind switch
        {
            "photo" => ("sendPhoto", "photo"),
            "animation" => ("sendAnimation", "animation"),
            "sticker" => ("sendSticker", "sticker"),
            "video" => ("sendVideo", "video"),
            "audio" => ("sendAudio", "audio"),
            "voice" => ("sendVoice", "voice"),
            _ => ("sendDocument", "document"),
        };

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
        if (isTopicMessage && messageThreadId is > 0)
            form.Add(new StringContent(messageThreadId.Value.ToString(CultureInfo.InvariantCulture)), "message_thread_id");
        if (replyToMessageId is > 0)
            form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = replyToMessageId.Value, allow_sending_without_reply = true })), "reply_parameters");
        if (media.HasSpoiler && method is "sendPhoto" or "sendVideo" or "sendAnimation")
            form.Add(new StringContent("true"), "has_spoiler");
        if (!string.IsNullOrEmpty(media.Caption) && method is not "sendSticker")
        {
            form.Add(new StringContent(media.Caption), "caption");
            if (media.CaptionEntities is { Count: > 0 })
                form.Add(new StringContent(JsonSerializer.Serialize(SerializeEntities(media.CaptionEntities), JsonOptions)), "caption_entities");
        }
        if (media.DurationSeconds is > 0 && method is "sendVideo" or "sendAudio" or "sendVoice" or "sendAnimation")
            form.Add(new StringContent(media.DurationSeconds.Value.ToString(CultureInfo.InvariantCulture)), "duration");
        if (media.Width is > 0 && method is "sendVideo" or "sendAnimation")
            form.Add(new StringContent(media.Width.Value.ToString(CultureInfo.InvariantCulture)), "width");
        if (media.Height is > 0 && method is "sendVideo" or "sendAnimation")
            form.Add(new StringContent(media.Height.Value.ToString(CultureInfo.InvariantCulture)), "height");

        var stream = media.OpenStream();
        try
        {
            var streamContent = new StreamContent(stream);
            if (!string.IsNullOrWhiteSpace(media.ContentType))
                streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse(media.ContentType);
            form.Add(streamContent, fieldName, SanitizeFileName(media.FileName));

            using var doc = await InvokeMultipartAsync(method, form, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            return ParseSendResult(doc.RootElement.GetProperty("result"), chatId);
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<TelegramSendResult>> SendMediaGroupAsync(
        long chatId,
        IReadOnlyList<TelegramUploadMedia> items,
        long? replyToMessageId = null,
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        if (items.Count is < 2 or > TelegramConstants.MaxMediaGroupItems)
            throw new ArgumentException("sendMediaGroup requires 2..10 items.", nameof(items));

        var opened = new List<Stream>(items.Count);
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
            if (isTopicMessage && messageThreadId is > 0)
                form.Add(new StringContent(messageThreadId.Value.ToString(CultureInfo.InvariantCulture)), "message_thread_id");
            if (replyToMessageId is > 0)
                form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = replyToMessageId.Value, allow_sending_without_reply = true })), "reply_parameters");

            var mediaDescriptors = new List<Dictionary<string, object?>>(items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var attachName = $"file{i}";
                var descriptor = new Dictionary<string, object?>
                {
                    ["type"] = item.Kind == "document" ? "document" : item.Kind == "video" ? "video" : "photo",
                    ["media"] = $"attach://{attachName}",
                };
                if (item.HasSpoiler && descriptor["type"] is "photo" or "video")
                    descriptor["has_spoiler"] = true;
                // Telegram 相册只在第 0 项放 caption 与 caption_entities
                if (i == 0 && !string.IsNullOrEmpty(item.Caption))
                {
                    descriptor["caption"] = item.Caption;
                    if (item.CaptionEntities is { Count: > 0 })
                        descriptor["caption_entities"] = SerializeEntities(item.CaptionEntities);
                }
                mediaDescriptors.Add(descriptor);

                var stream = item.OpenStream();
                opened.Add(stream);
                var sc = new StreamContent(stream);
                if (!string.IsNullOrWhiteSpace(item.ContentType))
                    sc.Headers.ContentType = MediaTypeHeaderValue.Parse(item.ContentType);
                form.Add(sc, attachName, SanitizeFileName(item.FileName));
            }

            form.Add(new StringContent(JsonSerializer.Serialize(mediaDescriptors, JsonOptions)), "media");
            using var doc = await InvokeMultipartAsync("sendMediaGroup", form, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            var arr = doc.RootElement.GetProperty("result");
            if (arr.ValueKind != JsonValueKind.Array)
                throw new TelegramApiException(502, "sendMediaGroup result was not an array", kind: TelegramErrorKind.NonJson);

            var results = new List<TelegramSendResult>(arr.GetArrayLength());
            foreach (var elem in arr.EnumerateArray())
                results.Add(ParseSendResult(elem, chatId));
            return results;
        }
        finally
        {
            foreach (var s in opened) await s.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task SendChatActionAsync(
        long chatId,
        string action = "typing",
        long? messageThreadId = null,
        bool isTopicMessage = false,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId, ["action"] = action };
        if (isTopicMessage && messageThreadId is > 0) payload["message_thread_id"] = messageThreadId.Value;
        using var doc = await InvokeJsonOnceAsync("sendChatAction", payload, TimeSpan.FromMilliseconds(3500), ct).ConfigureAwait(false);
    }

    public async Task SetMessageReactionAsync(
        long chatId,
        long messageId,
        IReadOnlyList<TelegramReactionItem> reactions,
        bool isBig = false,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId,
            ["reaction"] = reactions.Select(r => r.Type switch
            {
                "custom_emoji" => (object)new { type = "custom_emoji", custom_emoji_id = r.CustomEmojiId },
                "paid" => new { type = "paid" },
                _ => new { type = "emoji", emoji = r.Emoji },
            }).ToArray(),
        };
        if (isBig) payload["is_big"] = true;
        using var doc = await InvokeJsonAsync("setMessageReaction", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task AnswerCallbackQueryAsync(
        string callbackQueryId,
        string? text = null,
        bool showAlert = false,
        int cacheTime = 0,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["callback_query_id"] = callbackQueryId };
        if (!string.IsNullOrEmpty(text)) payload["text"] = text;
        if (showAlert) payload["show_alert"] = true;
        if (cacheTime > 0) payload["cache_time"] = cacheTime;
        using var doc = await InvokeJsonAsync("answerCallbackQuery", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task AnswerGuestQueryAsync(
        string guestQueryId,
        object result,
        CancellationToken ct = default)
    {
        var payload = new { guest_query_id = guestQueryId, result };
        using var doc = await InvokeJsonAsync("answerGuestQuery", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task<TelegramFileInfo> GetFileAsync(string fileId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getFile", new { file_id = fileId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var r = doc.RootElement.GetProperty("result");
        return new TelegramFileInfo(
            FileId: TryGetString(r, "file_id") ?? fileId,
            FileUniqueId: TryGetString(r, "file_unique_id") ?? string.Empty,
            FileSize: TryGetInt64(r, "file_size"),
            FilePath: TryGetString(r, "file_path"));
    }

    /// <summary>流式下载文件：拒绝绝对路径/.. 越界（防 --local 模式任意文件读取），校验 Content-Length 与累计字节。</summary>
    public async Task<byte[]> DownloadFileAsync(string filePath, long? maxBytes = null, CancellationToken ct = default)
    {
        if (!IsSafeTelegramFilePath(filePath))
            throw new TelegramApiException(400, "Invalid Telegram file_path", kind: TelegramErrorKind.Api);

        var cap = maxBytes ?? _options.MaxDownloadBytes;
        var token = _options.ResolveToken();
        var url = $"{ApiRoot}/file/bot{token}/{filePath.TrimStart('/')}";

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new TelegramApiException((int)response.StatusCode, "file download failed", kind: TelegramErrorKind.Http);

            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > cap)
                throw new TelegramApiException(413, "file exceeds size limit", kind: TelegramErrorKind.Api);

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > cap)
                    throw new TelegramApiException(413, "file exceeds size limit", kind: TelegramErrorKind.Api);
                buffer.Write(chunk, 0, read);
            }
            if (total == 0)
                throw new TelegramApiException(502, "downloaded empty file", kind: TelegramErrorKind.Http);
            return buffer.ToArray();
        }
        catch (TelegramApiException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "file download timeout", kind: TelegramErrorKind.Timeout);
        }
        catch (Exception ex) when (IsSslError(ex))
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "file download tls error", kind: TelegramErrorKind.Ssl);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "file download network error", kind: TelegramErrorKind.Http);
        }
    }

    public async Task<IReadOnlyList<TelegramStickerSetItem>> GetStickerSetAsync(string setName, int maxItems = 120, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getStickerSet", new { name = setName }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var stickers = doc.RootElement.GetProperty("result").GetProperty("stickers");
        var list = new List<TelegramStickerSetItem>();
        foreach (var s in stickers.EnumerateArray())
        {
            if (list.Count >= maxItems) break;
            list.Add(new TelegramStickerSetItem(
                FileId: TryGetString(s, "file_id") ?? string.Empty,
                FileUniqueId: TryGetString(s, "file_unique_id") ?? string.Empty,
                Emoji: TryGetString(s, "emoji"),
                IsAnimated: TryGetBool(s, "is_animated"),
                IsVideo: TryGetBool(s, "is_video"),
                SetName: setName));
        }
        return list;
    }

    public async Task<TelegramChatInfo> GetChatAsync(long chatId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getChat", new { chat_id = chatId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var r = doc.RootElement.GetProperty("result");
        string? photoBig = null, photoSmall = null;
        if (r.TryGetProperty("photo", out var p) && p.ValueKind == JsonValueKind.Object)
        {
            photoBig = TryGetString(p, "big_file_id");
            photoSmall = TryGetString(p, "small_file_id");
        }

        string? availKind = null;
        List<string>? availList = null;
        if (r.TryGetProperty("available_reactions", out var ar) && ar.ValueKind == JsonValueKind.Array)
        {
            availKind = ar.GetArrayLength() == 0 ? "none" : "some";
            availList = [];
            foreach (var item in ar.EnumerateArray())
            {
                if (TryGetString(item, "type") == "emoji" && TryGetString(item, "emoji") is { } em)
                    availList.Add(TelegramReactions.StripModifiers(em));
            }
        }
        else if (TryGetString(r, "type") is "private")
        {
            availKind = "all";
        }

        return new TelegramChatInfo(
            Id: r.GetProperty("id").GetInt64(),
            Type: TryGetString(r, "type") ?? string.Empty,
            Title: TryGetString(r, "title"),
            Username: TryGetString(r, "username"),
            IsForum: TryGetBool(r, "is_forum"),
            MemberCount: null,
            PhotoBigFileId: photoBig,
            PhotoSmallFileId: photoSmall,
            AccentColorId: TryGetInt32(r, "accent_color_id"),
            BackgroundCustomEmojiId: TryGetString(r, "background_custom_emoji_id"),
            AvailableReactionsKind: availKind,
            AvailableReactions: availList,
            PermissionsJson: r.TryGetProperty("permissions", out var perms) ? perms.GetRawText() : null);
    }

    public async Task<int> GetChatMemberCountAsync(long chatId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getChatMemberCount", new { chat_id = chatId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return doc.RootElement.GetProperty("result").GetInt32();
    }

    public async Task<TelegramChatMemberInfo> GetChatMemberAsync(long chatId, long userId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getChatMember", new { chat_id = chatId, user_id = userId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return ParseChatMember(doc.RootElement.GetProperty("result"));
    }

    public async Task<IReadOnlyList<TelegramChatMemberInfo>> GetChatAdministratorsAsync(long chatId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("getChatAdministrators", new { chat_id = chatId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var arr = doc.RootElement.GetProperty("result");
        var list = new List<TelegramChatMemberInfo>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
            list.Add(ParseChatMember(item));
        return list;
    }

    /// <summary>获取当前头像字节（优先 getChat.photo.big_file_id，避免 getUserProfilePhotos[0] 陈旧 bug）。</summary>
    public async Task<byte[]?> FetchCurrentAvatarBytesAsync(long chatOrUserId, long maxBytes = 4 * 1024 * 1024, CancellationToken ct = default)
    {
        var chat = await GetChatAsync(chatOrUserId, ct).ConfigureAwait(false);
        var fileId = chat.PhotoBigFileId ?? chat.PhotoSmallFileId;
        if (string.IsNullOrEmpty(fileId)) return null;
        var file = await GetFileAsync(fileId, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(file.FilePath)) return null;
        return await DownloadFileAsync(file.FilePath, maxBytes, ct).ConfigureAwait(false);
    }

    /// <summary>自托管 Bot API Fork 扩展：批量拉取历史消息（上限 50，云端自动优雅降级返回空数组）。</summary>
    public async Task<IReadOnlyList<JsonElement>> GetMessagesForkAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken ct = default)
    {
        if (!_options.EnableSelfHostedForkApi || !_options.IsCustomApiRoot || messageIds.Count == 0)
            return [];
        var ids = messageIds.Take(TelegramConstants.MaxForkGetMessagesBatch).ToArray();
        try
        {
            using var doc = await InvokeJsonOnceAsync("getMessages", new { chat_id = chatId, message_ids = ids }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];
            return arr.EnumerateArray().Select(x => x.Clone()).ToArray();
        }
        catch (TelegramApiException ex) when (ex.IsMethodNotFound || ex.Code == 400)
        {
            return [];
        }
    }

    /// <summary>自托管 Bot API Fork 扩展：获取 emoji_status_custom_emoji_id（云端返回 null）。</summary>
    public async Task<TelegramUserInfo?> GetUserInfoForkAsync(long userId, CancellationToken ct = default)
    {
        if (!_options.EnableSelfHostedForkApi || !_options.IsCustomApiRoot)
            return null;
        try
        {
            using var doc = await InvokeJsonOnceAsync("getUserInfo", new { user_id = userId }, TimeSpan.FromMilliseconds(2500), ct).ConfigureAwait(false);
            var r = doc.RootElement.GetProperty("result");
            var name = string.Join(" ", new[] { TryGetString(r, "first_name"), TryGetString(r, "last_name") }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new TelegramUserInfo(userId, TryGetString(r, "username"), string.IsNullOrEmpty(name) ? null : name, TryGetString(r, "emoji_status_custom_emoji_id"));
        }
        catch (TelegramApiException)
        {
            return null;
        }
    }

    // 群管助手（源自 Diana）：创建独立邀请链接（绝不用 exportChatInviteLink 吊销主链接）
    public async Task<string> CreateChatInviteLinkAsync(long chatId, string? name = null, int? expireDateUnix = null, int? memberLimit = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId };
        if (!string.IsNullOrWhiteSpace(name)) payload["name"] = name;
        if (expireDateUnix.HasValue) payload["expire_date"] = expireDateUnix.Value;
        if (memberLimit.HasValue) payload["member_limit"] = memberLimit.Value;
        using var doc = await InvokeJsonAsync("createChatInviteLink", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return doc.RootElement.GetProperty("result").GetProperty("invite_link").GetString() ?? string.Empty;
    }

    public async Task RestrictChatMemberAsync(long chatId, long userId, object permissions, long? untilDateUnix = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId, ["user_id"] = userId, ["permissions"] = permissions };
        if (untilDateUnix.HasValue) payload["until_date"] = untilDateUnix.Value;
        using var doc = await InvokeJsonAsync("restrictChatMember", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task BanChatMemberAsync(long chatId, long userId, long? untilDateUnix = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId, ["user_id"] = userId };
        if (untilDateUnix.HasValue) payload["until_date"] = untilDateUnix.Value;
        using var doc = await InvokeJsonAsync("banChatMember", payload, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task UnbanChatMemberAsync(long chatId, long userId, bool onlyIfBanned = true, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("unbanChatMember", new { chat_id = chatId, user_id = userId, only_if_banned = onlyIfBanned }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task SetChatPermissionsAsync(long chatId, JsonElement permissions, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("setChatPermissions", new { chat_id = chatId, permissions }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task ApproveChatJoinRequestAsync(long chatId, long userId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("approveChatJoinRequest", new { chat_id = chatId, user_id = userId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    public async Task DeclineChatJoinRequestAsync(long chatId, long userId, CancellationToken ct = default)
    {
        using var doc = await InvokeJsonAsync("declineChatJoinRequest", new { chat_id = chatId, user_id = userId }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    /// <summary>通用原始方法调用（带方法名白名单校验与完整重试/脱敏门禁）。</summary>
    public async Task<JsonDocument> InvokeJsonAsync(string method, object body, TimeSpan timeout, CancellationToken ct = default)
    {
        var nonIdempotent = NonIdempotentMethodRegex().IsMatch(method);
        var maxRetries = _options.MaxOutboundRetries;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await InvokeJsonOnceAsync(method, body, timeout, ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex) when (attempt < maxRetries && ShouldRetry(ex, nonIdempotent))
            {
                var wait = ComputeRetryDelay(ex, attempt);
                if (ex.IsRateLimited) _metrics.RecordRateLimited();
                if (wait is null) throw;
                await _delay(wait.Value, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonDocument> InvokeJsonOnceAsync(string method, object body, TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!MethodNameRegex().IsMatch(method))
            throw new ArgumentException("Invalid Telegram Bot API method name.", nameof(method));

        var token = _options.ResolveToken();
        var url = $"{ApiRoot}/bot{token}/{method}";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(body, options: JsonOptions),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return await ParseBoundedResponseAsync(response, deadline.Token).ConfigureAwait(false);
        }
        catch (TelegramApiException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "request timeout", kind: TelegramErrorKind.Timeout, neverSent: false);
        }
        catch (Exception ex) when (IsSslError(ex))
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "tls error", kind: TelegramErrorKind.Ssl, neverSent: false);
        }
        catch (HttpRequestException ex)
        {
            _metrics.RecordNetworkError();
            var neverSent = IsNeverSentSocketError(ex);
            throw new TelegramApiException(0, "network error", kind: TelegramErrorKind.Http, neverSent: neverSent);
        }
        catch (IOException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "io error", kind: TelegramErrorKind.Http, neverSent: false);
        }
    }

    private async Task<JsonDocument> InvokeMultipartAsync(string method, MultipartFormDataContent form, TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var token = _options.ResolveToken();
        var url = $"{ApiRoot}/bot{token}/{method}";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        // 上传通常非幂等，且流已消耗；仅单次发出，绝不盲目重试导致重复图片/文件
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return await ParseBoundedResponseAsync(response, deadline.Token).ConfigureAwait(false);
        }
        catch (TelegramApiException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "upload timeout", kind: TelegramErrorKind.Timeout, neverSent: false);
        }
        catch (Exception ex) when (IsSslError(ex))
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "upload tls error", kind: TelegramErrorKind.Ssl, neverSent: false);
        }
        catch (HttpRequestException ex)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "upload network error", kind: TelegramErrorKind.Http, neverSent: IsNeverSentSocketError(ex));
        }
        catch (IOException)
        {
            _metrics.RecordNetworkError();
            throw new TelegramApiException(0, "upload io error", kind: TelegramErrorKind.Http, neverSent: false);
        }
    }

    private static async Task<JsonDocument> ParseBoundedResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var bytes = await ReadBoundedBytesAsync(response.Content, MaxApiResponseBytes, ct).ConfigureAwait(false);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new TelegramApiException((int)response.StatusCode, "non-json response", kind: TelegramErrorKind.NonJson);
        }

        if (response.IsSuccessStatusCode &&
            doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("ok", out var ok) &&
            ok.ValueKind == JsonValueKind.True)
        {
            return doc;
        }

        using (doc)
        {
            var code = TryGetInt32(doc.RootElement, "error_code") is { } ec and >= 100 and <= 599
                ? ec
                : (int)response.StatusCode;
            var desc = TryGetString(doc.RootElement, "description") ?? "telegram request failed";
            double? retryAfter = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("parameters", out var p) &&
                p.ValueKind == JsonValueKind.Object &&
                p.TryGetProperty("retry_after", out var ra) &&
                ra.ValueKind == JsonValueKind.Number &&
                ra.TryGetDouble(out var raSec) &&
                double.IsFinite(raSec) && raSec >= 0)
            {
                retryAfter = Math.Min(raSec, 86_400);
            }
            throw new TelegramApiException(code, desc, retryAfter, TelegramErrorKind.Api);
        }
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } cl && cl > maxBytes)
            throw new TelegramApiException(502, "api response exceeded byte limit", kind: TelegramErrorKind.NonJson);

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new TelegramApiException(502, "api response exceeded byte limit", kind: TelegramErrorKind.NonJson);
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    private bool ShouldRetry(TelegramApiException ex, bool nonIdempotent)
    {
        if (ex.IsPermanentSendError || ex.IsAuthFatal || ex.IsConflict || ex.IsLoggedOut ||
            ex.IsEntityParseError || ex.IsMessageNotModified || ex.IsVoiceForbidden || ex.IsReactionInvalid)
            return false;

        if (ex.IsRateLimited)
            return ex.RetryAfterSeconds is null || ex.RetryAfterSeconds.Value <= _options.MaxOutboundRetryAfterSeconds;

        // 非幂等操作绝不在超时或断流后重试，只在可证明未发出时重试（quote-bot 经验）
        if (nonIdempotent)
            return ex.NeverSent;

        return ex.IsTransportTransient;
    }

    private TimeSpan? ComputeRetryDelay(TelegramApiException ex, int attempt)
    {
        if (ex.IsRateLimited)
        {
            var sec = ex.RetryAfterSeconds ?? 1.0;
            if (sec > _options.MaxOutboundRetryAfterSeconds) return null;
            return TimeSpan.FromSeconds(sec);
        }
        var exp = Math.Min(8.0, Math.Pow(2, attempt));
        return TimeSpan.FromSeconds(exp);
    }

    public static bool IsSafeTelegramFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (filePath.StartsWith('/') || filePath.StartsWith('\\') || filePath.Contains('\\') || filePath.Contains(':'))
            return false;
        foreach (var ch in filePath)
        {
            if (char.IsControl(ch)) return false;
        }
        var segments = filePath.Split('/');
        return segments.All(seg => seg.Length > 0 && seg is not "." and not "..");
    }

    private static bool IsNeverSentSocketError(HttpRequestException ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SocketException sock && sock.SocketErrorCode is
                SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.TryAgain)
                return true;
        }
        return false;
    }

    private static bool IsSslError(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException) return true;
        }
        return false;
    }

    private static object[] SerializeEntities(IReadOnlyList<TelegramEntity> entities) =>
        entities.Select(e =>
        {
            var dict = new Dictionary<string, object?>
            {
                ["type"] = e.Type,
                ["offset"] = e.Offset,
                ["length"] = e.Length,
            };
            if (!string.IsNullOrEmpty(e.Url)) dict["url"] = e.Url;
            if (e.UserId.HasValue) dict["user"] = new { id = e.UserId.Value };
            if (!string.IsNullOrEmpty(e.Language)) dict["language"] = e.Language;
            if (!string.IsNullOrEmpty(e.CustomEmojiId)) dict["custom_emoji_id"] = e.CustomEmojiId;
            return (object)dict;
        }).ToArray();

    private static object SerializeKeyboard(TelegramInlineKeyboardMarkup markup) => new
    {
        inline_keyboard = markup.Rows.Select(row => row.Select(btn =>
        {
            if (btn.CallbackData is not null &&
                System.Text.Encoding.UTF8.GetByteCount(btn.CallbackData) > TelegramConstants.MaxCallbackDataUtf8Bytes)
                throw new ArgumentException("Telegram callback_data exceeds 64 UTF-8 bytes.");

            var dict = new Dictionary<string, object?> { ["text"] = btn.Text };
            if (btn.CallbackData is not null) dict["callback_data"] = btn.CallbackData;
            else if (btn.Url is not null) dict["url"] = btn.Url;
            else if (btn.WebAppUrl is not null) dict["web_app"] = new { url = btn.WebAppUrl };
            if (!string.IsNullOrEmpty(btn.Style)) dict["style"] = btn.Style;
            return (object)dict;
        }).ToArray()).ToArray(),
    };

    private static TelegramSendResult ParseSendResult(JsonElement result, long fallbackChatId)
    {
        var chatId = result.TryGetProperty("chat", out var chat) && TryGetInt64(chat, "id") is { } cid ? cid : fallbackChatId;
        var messageId = TryGetInt64(result, "message_id") ?? 0;
        var date = TryGetInt64(result, "date") ?? 0;
        return new TelegramSendResult(chatId, messageId, date, result.Clone());
    }

    private static TelegramChatMemberInfo ParseChatMember(JsonElement elem)
    {
        var status = TryGetString(elem, "status") ?? string.Empty;
        var user = elem.GetProperty("user");
        var name = string.Join(" ", new[] { TryGetString(user, "first_name"), TryGetString(user, "last_name") }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var isMember = status is "creator" or "administrator" or "member" ||
                       (status == "restricted" && TryGetBool(elem, "is_member"));
        return new TelegramChatMemberInfo(
            UserId: user.GetProperty("id").GetInt64(),
            Status: status,
            IsMember: isMember,
            CanPromoteMembers: status == "creator" || TryGetBool(elem, "can_promote_members"),
            CanSendMessages: elem.TryGetProperty("can_send_messages", out var csm) && csm.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? csm.GetBoolean()
                : null,
            UntilDate: TryGetInt64(elem, "until_date"),
            CustomTitle: TryGetString(elem, "custom_title"),
            Tag: TryGetString(elem, "tag"),
            Username: TryGetString(user, "username"),
            DisplayName: string.IsNullOrEmpty(name) ? null : name,
            IsBot: TryGetBool(user, "is_bot"));
    }

    private static string SanitizeFileName(string name)
    {
        var cleaned = new string(name.Where(c => !char.IsControl(c) && c is not ('/' or '\\' or '"')).ToArray()).Trim();
        if (cleaned.Length == 0) return "file.bin";
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static bool TryGetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int? TryGetInt32(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
            ? v
            : null;

    private static long? TryGetInt64(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
            ? v
            : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }
}
