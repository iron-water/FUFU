using System.Globalization;
using System.Text.Json;

namespace Amadeus.Telegram;

public enum TelegramUpdateKind
{
    Ignored,
    Message,
    EditedMessage,
    ChannelPost,
    EditedChannelPost,
    BusinessMessage,
    EditedBusinessMessage,
    DeletedBusinessMessages,
    GuestMessage,
    CallbackQuery,
    InlineQuery,
    MessageReaction,
    MessageReactionCount,
    ChatMember,
    MyChatMember,
    ChatJoinRequest,
    Migration,
    Service,
}

public sealed record TelegramMediaDescriptor(
    string Kind,
    string FileUniqueId,
    string FileId,
    string? Mime,
    int? Width,
    int? Height,
    long? FileSize,
    int? DurationSeconds,
    string? FileName,
    string? StickerSet,
    string? StickerEmoji,
    bool IsAnimated,
    bool IsVideo,
    string? ThumbnailFileId,
    bool HasMediaSpoiler)
{
    public string FormatTag() => Kind switch
    {
        "sticker" => string.IsNullOrEmpty(StickerEmoji) ? "[sticker]" : $"[sticker {StickerEmoji}]",
        "photo" => "[图片]",
        "voice" => "[语音]",
        "audio" => string.IsNullOrEmpty(FileName) ? "[音频]" : $"[音频 \"{FileName.Replace('"', '\'')}\"]",
        "video" => DurationSeconds is > 0 and var d ? $"[视频 {d}s]" : "[视频]",
        "video_note" => "[圆形视频]",
        "animation" => "[动图]",
        "document" => FormatDocTag(),
        "story" => "[动态]",
        "paid_media" => "[付费媒体]",
        _ => $"[{Kind}]",
    };

    private string FormatDocTag()
    {
        var parts = new List<string> { "文件" };
        if (!string.IsNullOrEmpty(FileName)) parts.Add($"\"{FileName.Replace('"', '\'')}\"");
        if (FileSize is > 0 and var b)
            parts.Add(b < 1024 ? $"{b} B" : b < 1024 * 1024 ? $"{b / 1024} KB" : $"{b / (1024.0 * 1024.0):F1} MB");
        return "[" + string.Join(" ", parts) + "]";
    }
}

public sealed record TelegramForwardOrigin(
    string Type,
    long? SenderId,
    string? DisplayName,
    string? Username,
    string? AuthorSignature,
    long? DateUnix);

public sealed record TelegramReplySnapshot(
    string? ExternalKey,
    long? MessageId,
    long? SourceChatId,
    long? SenderId,
    string? DisplayName,
    string? Username,
    string? Text,
    TelegramMediaDescriptor? Media,
    bool IsForumTopicRootSuppressed);

public sealed record TelegramNormalizedEvent
{
    public required long UpdateId { get; init; }
    public required TelegramUpdateKind Kind { get; init; }
    public required long ChatId { get; init; }
    public required string ChatType { get; init; }
    public string? ChatTitle { get; init; }
    public bool IsForum { get; init; }
    public bool IsTopicMessage { get; init; }
    public long? ThreadId { get; init; }
    public long MessageId { get; init; }
    public long DateUnix { get; init; }
    public long? EditDateUnix { get; init; }

    public long? SenderId { get; init; }
    public string? SenderDisplayName { get; init; }
    /// <summary>仅非 sender_chat 且非 bot 的真实人类用户名，用于鉴权匹配（Diana）。</summary>
    public string? SenderUsername { get; init; }
    /// <summary>仅用于展示 @mention，绝不参与鉴权（Diana）。</summary>
    public string? SenderDisplayUsername { get; init; }
    public string? SenderTag { get; init; }
    public string? SenderChatJson { get; init; }
    public bool HasSenderChat { get; init; }
    public bool IsAnonymousAdmin { get; init; }
    public bool IsBot { get; init; }
    public bool IsAutomaticForward { get; init; }

    public string? Text { get; init; }
    public string? Caption { get; init; }
    public string? RichMessageJson { get; init; }
    public IReadOnlyList<TelegramEntity> Entities { get; init; } = [];
    public TelegramMediaDescriptor? Media { get; init; }
    public string? MediaGroupId { get; init; }
    public bool ShowCaptionAboveMedia { get; init; }
    public string? ViaBotUsername { get; init; }

    public TelegramReplySnapshot? Reply { get; init; }
    public string? QuoteText { get; init; }
    public string? QuoteJson { get; init; }
    public TelegramForwardOrigin? ForwardOrigin { get; init; }

    public string? BusinessConnectionId { get; init; }
    public long? EphemeralMessageId { get; init; }
    public string? CallbackQueryId { get; init; }
    public string? CallbackData { get; init; }
    public string? GuestQueryId { get; init; }
    public string? InlineQueryId { get; init; }
    public string? InlineQueryText { get; init; }

    public string? ServiceSummary { get; init; }
    public string? TopicEventName { get; init; }
    public string? TopicEventIconCustomEmojiId { get; init; }
    public bool TopicEventClearedIcon { get; init; }
    public long? MigratedFromChatId { get; init; }
    public long? MigratedToChatId { get; init; }

    public IReadOnlyList<TelegramReactionItem> NewReactions { get; init; } = [];
    public IReadOnlyList<TelegramReactionItem> OldReactions { get; init; } = [];
    public string? ChatMemberStatusChangeJson { get; init; }
    public bool IsChatMemberJoin { get; init; }
    public bool IsBotSelfMuted { get; init; }
    public bool IsBotRemovedFromChat { get; init; }
    public long? JoinRequestUserId { get; init; }

    public bool IsPrivate => string.Equals(ChatType, "private", StringComparison.Ordinal);
    public bool IsGroupLike => ChatType is "group" or "supergroup" or "forum";
    public string CanonicalMessageKey => $"{ChatId}:{MessageId}";
    public string CanonicalPlaceKey => IsTopicMessage && ThreadId is > 0 and var tid ? $"{ChatId}:{tid}" : ChatId.ToString(CultureInfo.InvariantCulture);
    public string? EffectiveText => !string.IsNullOrEmpty(Text) ? Text : Caption;
}

/// <summary>
/// 全量 Telegram Update 归一化器（汇集 7 个项目全部 TG 踩坑经验）：
/// - is_private 严格判 chat.type == "private"（修复 kmua 匿名管理员误判）；
/// - sender_chat 优先于 from.is_bot（修复 GroupAnonymousBot 1087968824 被当 bot 丢弃）；
/// - forum topic 严格判 is_topic_message，General (thread_id=1) 归一化为 null，并忽略指向建话题消息的伪回复；
/// - video/animation/video_note 必须在 document 之前判别（Telegram 会给 animation 附带兼容 document）；
/// - 支持 quote.rich_texts[]（Bot API 10.5）与 quote.position 反查 text_link（AstrBot）；
/// - 支持 external_reply 隔离前缀 external:&lt;chatId&gt;:&lt;msgId&gt;（Diana）；
/// - 支持 4 种 forward_origin + 隐藏用户确定性负合成 ID（quote-bot）。
/// </summary>
public static class TelegramNormalizer
{
    public static TelegramNormalizedEvent Normalize(JsonElement update)
    {
        var updateId = TryInt64(update, "update_id") ?? 0;

        if (update.TryGetProperty("callback_query", out var cq) && cq.ValueKind == JsonValueKind.Object)
            return NormalizeCallbackQuery(updateId, cq);

        if (update.TryGetProperty("inline_query", out var iq) && iq.ValueKind == JsonValueKind.Object)
            return NormalizeInlineQuery(updateId, iq);

        if (update.TryGetProperty("message_reaction", out var mr) && mr.ValueKind == JsonValueKind.Object)
            return NormalizeReaction(updateId, mr, isCount: false);

        if (update.TryGetProperty("message_reaction_count", out var mrc) && mrc.ValueKind == JsonValueKind.Object)
            return NormalizeReaction(updateId, mrc, isCount: true);

        if (update.TryGetProperty("chat_member", out var cm) && cm.ValueKind == JsonValueKind.Object)
            return NormalizeChatMember(updateId, cm, isMyChatMember: false);

        if (update.TryGetProperty("my_chat_member", out var mcm) && mcm.ValueKind == JsonValueKind.Object)
            return NormalizeChatMember(updateId, mcm, isMyChatMember: true);

        if (update.TryGetProperty("chat_join_request", out var cjr) && cjr.ValueKind == JsonValueKind.Object)
            return NormalizeJoinRequest(updateId, cjr);

        if (update.TryGetProperty("deleted_business_messages", out var dbm) && dbm.ValueKind == JsonValueKind.Object)
        {
            var chat = dbm.GetProperty("chat");
            return new TelegramNormalizedEvent
            {
                UpdateId = updateId,
                Kind = TelegramUpdateKind.DeletedBusinessMessages,
                ChatId = chat.GetProperty("id").GetInt64(),
                ChatType = TryString(chat, "type") ?? "private",
                BusinessConnectionId = TryString(dbm, "business_connection_id"),
            };
        }

        if (update.TryGetProperty("guest_message", out var gm) && gm.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, gm, TelegramUpdateKind.GuestMessage, TryString(gm, "guest_query_id") ?? TryString(gm, "id"));

        if (update.TryGetProperty("edited_business_message", out var ebm) && ebm.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, ebm, TelegramUpdateKind.EditedBusinessMessage);

        if (update.TryGetProperty("business_message", out var bm) && bm.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, bm, TelegramUpdateKind.BusinessMessage);

        if (update.TryGetProperty("edited_channel_post", out var ecp) && ecp.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, ecp, TelegramUpdateKind.EditedChannelPost);

        if (update.TryGetProperty("channel_post", out var cp) && cp.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, cp, TelegramUpdateKind.ChannelPost);

        if (update.TryGetProperty("edited_message", out var em) && em.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, em, TelegramUpdateKind.EditedMessage);

        if (update.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            return NormalizeMessageObject(updateId, msg, TelegramUpdateKind.Message);

        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = TelegramUpdateKind.Ignored,
            ChatId = 0,
            ChatType = string.Empty,
        };
    }

    public static long SyntheticHiddenUserId(string displayName)
    {
        // 与 quote-bot 一致：确定性负值远低于真实 Telegram ID，且基准是 7 的倍数保持着色映射稳定
        unchecked
        {
            var hash = 0;
            foreach (var ch in displayName)
                hash = (hash * 31) + ch;
            var abs = Math.Abs((long)hash);
            return -(2_100_000_000_000L + abs);
        }
    }

    private static TelegramNormalizedEvent NormalizeMessageObject(
        long updateId,
        JsonElement msg,
        TelegramUpdateKind baseKind,
        string? guestQueryId = null)
    {
        var chat = msg.GetProperty("chat");
        var chatId = chat.GetProperty("id").GetInt64();
        var chatType = TryString(chat, "type") ?? string.Empty;
        var chatTitle = TryString(chat, "title");
        var isForum = TryBool(chat, "is_forum");
        var messageId = TryInt64(msg, "message_id") ?? 0;

        // 群升级为超级群迁移消息
        var migrateTo = TryInt64(msg, "migrate_to_chat_id");
        var migrateFrom = TryInt64(msg, "migrate_from_chat_id");
        if (migrateTo.HasValue || migrateFrom.HasValue)
        {
            return new TelegramNormalizedEvent
            {
                UpdateId = updateId,
                Kind = TelegramUpdateKind.Migration,
                ChatId = chatId,
                ChatType = chatType,
                ChatTitle = chatTitle,
                MessageId = messageId,
                DateUnix = TryInt64(msg, "date") ?? 0,
                MigratedToChatId = migrateTo,
                MigratedFromChatId = migrateFrom,
            };
        }

        // 话题判定：必须先看 is_topic_message；forum 的 General (raw threadId == 1) 归并到根会话（null）
        var isTopic = TryBool(msg, "is_topic_message");
        var rawThreadId = TryInt64(msg, "message_thread_id");
        long? threadId = isTopic && rawThreadId is > 0 and var tid && !(isForum && tid == 1) ? tid : null;

        var hasFrom = msg.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object;
        var hasSenderChat = msg.TryGetProperty("sender_chat", out var senderChat) && senderChat.ValueKind == JsonValueKind.Object;
        var isAnonymousAdmin = hasSenderChat && TryInt64(senderChat, "id") == chatId;
        var isBot = !hasSenderChat && hasFrom && TryBool(from, "is_bot");

        long? senderId = hasSenderChat ? TryInt64(senderChat, "id") : hasFrom ? TryInt64(from, "id") : null;
        string? displayName = hasSenderChat
            ? TryString(senderChat, "title") ?? TryString(senderChat, "username")
            : hasFrom ? FormatUserName(from) : null;
        // 鉴权用户名仅取非 sender_chat 且非 bot 的 from.username；展示用户名另存字段
        string? displayUsername = hasFrom ? TryString(from, "username") : null;
        string? senderUsername = !hasSenderChat && hasFrom && !TryBool(from, "is_bot") ? displayUsername : null;

        var text = ExtractMessageText(msg, out var richJson);
        var caption = TryString(msg, "caption");
        var entities = ExtractEntities(msg.TryGetProperty("entities", out var ents) ? ents :
            msg.TryGetProperty("caption_entities", out var cents) ? cents : default);

        var media = ExtractMedia(msg);
        var reply = ExtractReply(msg, isTopic, rawThreadId);
        var (quoteText, quoteJson) = ExtractQuote(msg, reply);
        var forwardOrigin = ExtractForwardOrigin(msg);
        var (serviceSummary, topicName, topicIcon, clearedIcon) = ExtractServiceAndTopic(msg);
        var finalKind = serviceSummary is not null && text is null && caption is null && media is null
            ? TelegramUpdateKind.Service
            : baseKind;

        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = finalKind,
            ChatId = chatId,
            ChatType = chatType,
            ChatTitle = chatTitle,
            IsForum = isForum,
            IsTopicMessage = isTopic && threadId.HasValue,
            ThreadId = threadId,
            MessageId = messageId,
            DateUnix = TryInt64(msg, "date") ?? 0,
            EditDateUnix = TryInt64(msg, "edit_date"),
            SenderId = senderId,
            SenderDisplayName = displayName,
            SenderUsername = senderUsername,
            SenderDisplayUsername = displayUsername,
            SenderTag = TryString(msg, "author_signature"),
            SenderChatJson = hasSenderChat ? senderChat.GetRawText() : null,
            HasSenderChat = hasSenderChat,
            IsAnonymousAdmin = isAnonymousAdmin,
            IsBot = isBot,
            IsAutomaticForward = TryBool(msg, "is_automatic_forward"),
            Text = text,
            Caption = caption,
            RichMessageJson = richJson,
            Entities = entities,
            Media = media,
            MediaGroupId = TryString(msg, "media_group_id"),
            ShowCaptionAboveMedia = TryBool(msg, "show_caption_above_media"),
            ViaBotUsername = msg.TryGetProperty("via_bot", out var vb) && vb.ValueKind == JsonValueKind.Object ? TryString(vb, "username") : null,
            Reply = reply,
            QuoteText = quoteText,
            QuoteJson = quoteJson,
            ForwardOrigin = forwardOrigin,
            BusinessConnectionId = TryString(msg, "business_connection_id"),
            EphemeralMessageId = TryInt64(msg, "ephemeral_message_id"),
            GuestQueryId = guestQueryId,
            ServiceSummary = serviceSummary,
            TopicEventName = topicName,
            TopicEventIconCustomEmojiId = topicIcon,
            TopicEventClearedIcon = clearedIcon,
        };
    }

    private static TelegramNormalizedEvent NormalizeCallbackQuery(long updateId, JsonElement cq)
    {
        var from = cq.GetProperty("from");
        var msg = cq.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        var hasChat = msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("chat", out var c) && c.ValueKind == JsonValueKind.Object;
        var chatId = hasChat ? msg.GetProperty("chat").GetProperty("id").GetInt64() : 0;
        var chatType = hasChat ? TryString(msg.GetProperty("chat"), "type") ?? string.Empty : string.Empty;
        var messageId = msg.ValueKind == JsonValueKind.Object ? TryInt64(msg, "message_id") ?? 0 : 0;
        var msgFromBot = msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("from", out var mf) && TryBool(mf, "is_bot");
        var isTopic = msg.ValueKind == JsonValueKind.Object && TryBool(msg, "is_topic_message");
        var threadId = isTopic ? TryInt64(msg, "message_thread_id") : null;

        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = TelegramUpdateKind.CallbackQuery,
            ChatId = chatId,
            ChatType = chatType,
            IsTopicMessage = isTopic && threadId is > 0,
            ThreadId = threadId,
            MessageId = messageId,
            SenderId = TryInt64(from, "id"),
            SenderDisplayName = FormatUserName(from),
            SenderUsername = TryString(from, "username"),
            IsBot = TryBool(from, "is_bot") || !msgFromBot && msg.ValueKind == JsonValueKind.Object,
            CallbackQueryId = TryString(cq, "id"),
            CallbackData = TryString(cq, "data"),
            EphemeralMessageId = msg.ValueKind == JsonValueKind.Object ? TryInt64(msg, "ephemeral_message_id") : null,
            RichMessageJson = msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("rich_message", out var rm) ? rm.GetRawText() : null,
        };
    }

    private static TelegramNormalizedEvent NormalizeInlineQuery(long updateId, JsonElement iq)
    {
        var from = iq.GetProperty("from");
        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = TelegramUpdateKind.InlineQuery,
            ChatId = 0,
            ChatType = TryString(iq, "chat_type") ?? string.Empty,
            SenderId = TryInt64(from, "id"),
            SenderDisplayName = FormatUserName(from),
            SenderUsername = TryString(from, "username"),
            IsBot = TryBool(from, "is_bot"),
            InlineQueryId = TryString(iq, "id"),
            InlineQueryText = TryString(iq, "query"),
        };
    }

    private static TelegramNormalizedEvent NormalizeReaction(long updateId, JsonElement r, bool isCount)
    {
        var chat = r.GetProperty("chat");
        var chatId = chat.GetProperty("id").GetInt64();
        var user = !isCount && r.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        var hasUser = user.ValueKind == JsonValueKind.Object;

        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = isCount ? TelegramUpdateKind.MessageReactionCount : TelegramUpdateKind.MessageReaction,
            ChatId = chatId,
            ChatType = TryString(chat, "type") ?? string.Empty,
            ChatTitle = TryString(chat, "title"),
            IsForum = TryBool(chat, "is_forum"),
            // Reaction 更新不带 message_thread_id：上层必须查 Archive.topics/messages，禁止误发到 General！
            MessageId = TryInt64(r, "message_id") ?? 0,
            DateUnix = TryInt64(r, "date") ?? 0,
            SenderId = hasUser ? TryInt64(user, "id") : null,
            SenderDisplayName = hasUser ? FormatUserName(user) : null,
            SenderUsername = hasUser ? TryString(user, "username") : null,
            IsBot = hasUser && TryBool(user, "is_bot"),
            OldReactions = isCount ? [] : ParseReactionArray(r, "old_reaction"),
            NewReactions = isCount ? [] : ParseReactionArray(r, "new_reaction"),
        };
    }

    private static TelegramNormalizedEvent NormalizeChatMember(long updateId, JsonElement cm, bool isMyChatMember)
    {
        var chat = cm.GetProperty("chat");
        var from = cm.GetProperty("from");
        var oldStatus = cm.TryGetProperty("old_chat_member", out var om) ? TryString(om, "status") : null;
        var newStatus = cm.TryGetProperty("new_chat_member", out var nm) ? TryString(nm, "status") : null;
        var oldPresent = oldStatus is "creator" or "administrator" or "member" || (oldStatus == "restricted" && TryBool(om, "is_member"));
        var newPresent = newStatus is "creator" or "administrator" or "member" || (newStatus == "restricted" && TryBool(nm, "is_member"));
        var botMuted = isMyChatMember && newStatus == "restricted" &&
                       nm.TryGetProperty("can_send_messages", out var csm) && csm.ValueKind == JsonValueKind.False;
        var botRemoved = isMyChatMember && newStatus is "left" or "kicked";

        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = isMyChatMember ? TelegramUpdateKind.MyChatMember : TelegramUpdateKind.ChatMember,
            ChatId = chat.GetProperty("id").GetInt64(),
            ChatType = TryString(chat, "type") ?? string.Empty,
            ChatTitle = TryString(chat, "title"),
            DateUnix = TryInt64(cm, "date") ?? 0,
            SenderId = TryInt64(from, "id"),
            SenderDisplayName = FormatUserName(from),
            IsBot = TryBool(from, "is_bot"),
            IsChatMemberJoin = !oldPresent && newPresent,
            IsBotSelfMuted = botMuted,
            IsBotRemovedFromChat = botRemoved,
            ChatMemberStatusChangeJson = JsonSerializer.Serialize(new { oldStatus, newStatus }),
        };
    }

    private static TelegramNormalizedEvent NormalizeJoinRequest(long updateId, JsonElement cjr)
    {
        var chat = cjr.GetProperty("chat");
        var from = cjr.GetProperty("from");
        return new TelegramNormalizedEvent
        {
            UpdateId = updateId,
            Kind = TelegramUpdateKind.ChatJoinRequest,
            ChatId = chat.GetProperty("id").GetInt64(),
            ChatType = TryString(chat, "type") ?? string.Empty,
            ChatTitle = TryString(chat, "title"),
            DateUnix = TryInt64(cjr, "date") ?? 0,
            SenderId = TryInt64(from, "id"),
            SenderDisplayName = FormatUserName(from),
            SenderUsername = TryString(from, "username"),
            JoinRequestUserId = TryInt64(from, "id"),
        };
    }

    private static string? ExtractMessageText(JsonElement msg, out string? richJson)
    {
        richJson = null;
        if (msg.TryGetProperty("rich_message", out var rm) && rm.ValueKind == JsonValueKind.Object)
        {
            richJson = TelegramRichProjector.BoundRawJson(rm);
            var projected = TelegramRichProjector.Project(rm);
            if (!string.IsNullOrEmpty(projected) && projected != TelegramRichProjector.UnavailableMarker)
                return projected;
            return TryString(msg, "text") ?? projected;
        }
        return TryString(msg, "text");
    }

    private static TelegramMediaDescriptor? ExtractMedia(JsonElement msg)
    {
        var hasSpoiler = TryBool(msg, "has_media_spoiler");

        if (msg.TryGetProperty("photo", out var photos) && photos.ValueKind == JsonValueKind.Array && photos.GetArrayLength() > 0)
        {
            var best = photos.EnumerateArray().OrderByDescending(p => (TryInt64(p, "width") ?? 0) * (TryInt64(p, "height") ?? 0)).First();
            return new TelegramMediaDescriptor(
                "photo",
                TryString(best, "file_unique_id") ?? string.Empty,
                TryString(best, "file_id") ?? string.Empty,
                "image/jpeg",
                TryInt32(best, "width"),
                TryInt32(best, "height"),
                TryInt64(best, "file_size"),
                null, null, null, null, false, false, null, hasSpoiler);
        }

        if (msg.TryGetProperty("sticker", out var st) && st.ValueKind == JsonValueKind.Object)
        {
            var isVideo = TryBool(st, "is_video");
            var isAnimated = TryBool(st, "is_animated");
            var thumb = st.TryGetProperty("thumbnail", out var t1) && t1.ValueKind == JsonValueKind.Object ? t1
                : st.TryGetProperty("thumb", out var t2) && t2.ValueKind == JsonValueKind.Object ? t2 : default;
            return new TelegramMediaDescriptor(
                "sticker",
                TryString(st, "file_unique_id") ?? string.Empty,
                TryString(st, "file_id") ?? string.Empty,
                isVideo ? "video/webm" : isAnimated ? "application/x-tgsticker" : "image/webp",
                TryInt32(st, "width"),
                TryInt32(st, "height"),
                TryInt64(st, "file_size"),
                null, null,
                TryString(st, "set_name"),
                TryString(st, "emoji"),
                isAnimated, isVideo,
                thumb.ValueKind == JsonValueKind.Object ? TryString(thumb, "file_id") : null,
                hasSpoiler);
        }

        // 关键：video/animation/video_note 必须在 document 之前判断（Telegram 会给 animation 附带兼容 document 字段）
        foreach (var kind in new[] { "video", "animation", "video_note", "voice", "audio", "document" })
        {
            if (!msg.TryGetProperty(kind, out var m) || m.ValueKind != JsonValueKind.Object) continue;
            var rawFn = TryString(m, "file_name");
            var cleanFn = string.IsNullOrWhiteSpace(rawFn)
                ? null
                : new string(rawFn.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleanFn is { Length: > 120 }) cleanFn = cleanFn[..120];
            var mime = NormalizeMime(TryString(m, "mime_type"), cleanFn);
            var thumb = m.TryGetProperty("thumbnail", out var t1) && t1.ValueKind == JsonValueKind.Object ? t1
                : m.TryGetProperty("thumb", out var t2) && t2.ValueKind == JsonValueKind.Object ? t2 : default;

            return new TelegramMediaDescriptor(
                kind,
                TryString(m, "file_unique_id") ?? string.Empty,
                TryString(m, "file_id") ?? string.Empty,
                mime,
                TryInt32(m, "width"),
                TryInt32(m, "height"),
                TryInt64(m, "file_size"),
                TryInt32(m, "duration"),
                cleanFn, null, null, false, kind is "video" or "animation" or "video_note",
                thumb.ValueKind == JsonValueKind.Object ? TryString(thumb, "file_id") : null,
                hasSpoiler);
        }

        if (msg.TryGetProperty("paid_media", out var pm) && pm.ValueKind == JsonValueKind.Object)
            return new TelegramMediaDescriptor("paid_media", string.Empty, string.Empty, null, null, null, null, null, null, null, null, false, false, null, hasSpoiler);

        if (msg.TryGetProperty("story", out _))
            return new TelegramMediaDescriptor("story", string.Empty, string.Empty, null, null, null, null, null, null, null, null, false, false, null, hasSpoiler);

        return null;
    }

    private static TelegramReplySnapshot? ExtractReply(JsonElement msg, bool isTopic, long? rawThreadId)
    {
        if (msg.TryGetProperty("reply_to_message", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            var rId = TryInt64(r, "message_id");
            // 关键：Forum 话题每条消息都默认“回复”建话题服务消息，必须屏蔽伪回复！
            var isTopicRoot = r.TryGetProperty("forum_topic_created", out _) ||
                              (isTopic && rawThreadId is > 0 && rId == rawThreadId);
            if (isTopicRoot)
                return new TelegramReplySnapshot(null, null, null, null, null, null, null, null, IsForumTopicRootSuppressed: true);

            var rFrom = r.TryGetProperty("from", out var rf) && rf.ValueKind == JsonValueKind.Object ? rf : default;
            var rSc = r.TryGetProperty("sender_chat", out var rsc) && rsc.ValueKind == JsonValueKind.Object ? rsc : default;
            var rText = ExtractMessageText(r, out _) ?? TryString(r, "caption");
            var rMedia = ExtractMedia(r);
            return new TelegramReplySnapshot(
                ExternalKey: null,
                MessageId: rId,
                SourceChatId: r.TryGetProperty("chat", out var rc) ? TryInt64(rc, "id") : null,
                SenderId: rSc.ValueKind == JsonValueKind.Object ? TryInt64(rSc, "id") : rFrom.ValueKind == JsonValueKind.Object ? TryInt64(rFrom, "id") : null,
                DisplayName: rSc.ValueKind == JsonValueKind.Object ? TryString(rSc, "title") : rFrom.ValueKind == JsonValueKind.Object ? FormatUserName(rFrom) : null,
                Username: rFrom.ValueKind == JsonValueKind.Object ? TryString(rFrom, "username") : null,
                Text: rText,
                Media: rMedia,
                IsForumTopicRootSuppressed: false);
        }

        // 跨群/跨话题 external_reply：加 external:<chatId>:<msgId> 前缀防止 ID 碰撞与误判回复机器人
        if (msg.TryGetProperty("external_reply", out var ext) && ext.ValueKind == JsonValueKind.Object)
        {
            var extChatId = ext.TryGetProperty("chat", out var ec) ? TryInt64(ec, "id") : null;
            var extMsgId = TryInt64(ext, "message_id");
            var origin = ext.TryGetProperty("origin", out var eo) ? ParseForwardOriginObject(eo) : null;
            return new TelegramReplySnapshot(
                ExternalKey: $"external:{extChatId ?? 0}:{extMsgId ?? 0}",
                MessageId: extMsgId,
                SourceChatId: extChatId,
                SenderId: origin?.SenderId,
                DisplayName: origin?.DisplayName,
                Username: origin?.Username,
                Text: null,
                Media: ExtractMedia(ext),
                IsForumTopicRootSuppressed: false);
        }

        return null;
    }

    private static (string? QuoteText, string? QuoteJson) ExtractQuote(JsonElement msg, TelegramReplySnapshot? reply)
    {
        if (!msg.TryGetProperty("quote", out var q) || q.ValueKind != JsonValueKind.Object)
            return (null, null);

        var quoteText = TelegramRichProjector.ProjectQuoteText(q);
        // 如果原回复带有 text_link 实体且 quote.position 对齐，反填 URL（AstrBot 技巧）
        if (!string.IsNullOrEmpty(quoteText) &&
            reply?.Text is { Length: > 0 } sourceText &&
            TryInt32(q, "position") is { } pos and >= 0 &&
            pos + quoteText.Length <= sourceText.Length &&
            sourceText.AsSpan(pos, quoteText.Length).Equals(quoteText.AsSpan(), StringComparison.Ordinal) &&
            msg.TryGetProperty("reply_to_message", out var rMsg) &&
            rMsg.TryGetProperty("entities", out var rEnts) &&
            rEnts.ValueKind == JsonValueKind.Array)
        {
            var entities = ExtractEntities(rEnts)
                .Where(e => e.Type == "text_link" && !string.IsNullOrEmpty(e.Url) && e.Offset >= pos && e.Offset + e.Length <= pos + quoteText.Length)
                .OrderByDescending(e => e.Offset + e.Length)
                .ToArray();
            if (entities.Length > 0)
            {
                var updated = quoteText;
                foreach (var e in entities)
                {
                    var insertAt = e.Offset - pos + e.Length;
                    if (insertAt >= 0 && insertAt <= updated.Length)
                        updated = updated.Insert(insertAt, $" ({e.Url})");
                }
                quoteText = updated;
            }
        }

        return (quoteText, q.GetRawText());
    }

    private static TelegramForwardOrigin? ExtractForwardOrigin(JsonElement msg)
    {
        if (msg.TryGetProperty("forward_origin", out var fo) && fo.ValueKind == JsonValueKind.Object)
            return ParseForwardOriginObject(fo);

        // 旧字段回退
        if (TryString(msg, "forward_sender_name") is { Length: > 0 } hidden)
            return new TelegramForwardOrigin("hidden_user", SyntheticHiddenUserId(hidden), hidden, null, null, TryInt64(msg, "forward_date"));
        if (msg.TryGetProperty("forward_from_chat", out var fc) && fc.ValueKind == JsonValueKind.Object)
            return new TelegramForwardOrigin(TryString(fc, "type") ?? "chat", TryInt64(fc, "id"), TryString(fc, "title"), TryString(fc, "username"), TryString(msg, "forward_signature"), TryInt64(msg, "forward_date"));
        if (msg.TryGetProperty("forward_from", out var ff) && ff.ValueKind == JsonValueKind.Object)
            return new TelegramForwardOrigin("user", TryInt64(ff, "id"), FormatUserName(ff), TryString(ff, "username"), null, TryInt64(msg, "forward_date"));

        return null;
    }

    private static TelegramForwardOrigin ParseForwardOriginObject(JsonElement fo)
    {
        var type = TryString(fo, "type") ?? "unknown";
        var date = TryInt64(fo, "date");
        return type switch
        {
            "user" when fo.TryGetProperty("sender_user", out var u) =>
                new TelegramForwardOrigin("user", TryInt64(u, "id"), FormatUserName(u), TryString(u, "username"), null, date),
            "hidden_user" => BuildHiddenForward(TryString(fo, "sender_user_name") ?? "隐藏用户", date),
            "chat" when fo.TryGetProperty("sender_chat", out var c) =>
                new TelegramForwardOrigin("chat", TryInt64(c, "id"), TryString(c, "title"), TryString(c, "username"), TryString(fo, "author_signature"), date),
            "channel" when fo.TryGetProperty("chat", out var ch) =>
                new TelegramForwardOrigin("channel", TryInt64(ch, "id"), TryString(ch, "title"), TryString(ch, "username"), TryString(fo, "author_signature"), date),
            _ => new TelegramForwardOrigin(type, null, null, null, null, date),
        };

        static TelegramForwardOrigin BuildHiddenForward(string name, long? d) =>
            new("hidden_user", SyntheticHiddenUserId(name), name, null, null, d);
    }

    private static (string? Summary, string? TopicName, string? TopicIcon, bool ClearedIcon) ExtractServiceAndTopic(JsonElement msg)
    {
        if (msg.TryGetProperty("forum_topic_created", out var ftc) && ftc.ValueKind == JsonValueKind.Object)
        {
            var name = TryString(ftc, "name");
            return ($"创建话题「{name}」", name, TryString(ftc, "icon_custom_emoji_id"), false);
        }
        if (msg.TryGetProperty("forum_topic_edited", out var fte) && fte.ValueKind == JsonValueKind.Object)
        {
            var name = TryString(fte, "name");
            var hasIcon = fte.TryGetProperty("icon_custom_emoji_id", out var ic);
            var icon = hasIcon && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null;
            var cleared = hasIcon && string.IsNullOrEmpty(icon);
            return (name is not null ? $"话题改名为「{name}」" : "话题已编辑", name, icon, cleared);
        }
        if (msg.TryGetProperty("forum_topic_closed", out _)) return ("话题已关闭", null, null, false);
        if (msg.TryGetProperty("forum_topic_reopened", out _)) return ("话题已重开", null, null, false);
        if (msg.TryGetProperty("new_chat_title", out var nct) && nct.ValueKind == JsonValueKind.String)
            return ($"群名改为「{nct.GetString()}」", null, null, false);
        if (msg.TryGetProperty("new_chat_members", out var ncm) && ncm.ValueKind == JsonValueKind.Array)
            return ($"{ncm.GetArrayLength()} 人加入群聊", null, null, false);
        if (msg.TryGetProperty("left_chat_member", out var lcm) && lcm.ValueKind == JsonValueKind.Object)
            return ($"{FormatUserName(lcm) ?? "成员"} 离开群聊", null, null, false);
        if (msg.TryGetProperty("pinned_message", out _))
            return ("置顶了一条消息", null, null, false);
        if (msg.TryGetProperty("location", out _))
            return ("[位置]", null, null, false);
        if (msg.TryGetProperty("contact", out _))
            return ("[联系人]", null, null, false);
        if (msg.TryGetProperty("poll", out var poll) && poll.ValueKind == JsonValueKind.Object)
            return ($"[投票] {TryString(poll, "question")}", null, null, false);
        if (msg.TryGetProperty("dice", out var dice) && dice.ValueKind == JsonValueKind.Object)
            return ($"[骰子 {TryString(dice, "emoji")}]", null, null, false);
        if (msg.TryGetProperty("checklist", out var cl) && cl.ValueKind == JsonValueKind.Object)
            return ($"[清单] {TryString(cl, "title")}", null, null, false);
        return (null, null, null, false);
    }

    private static IReadOnlyList<TelegramEntity> ExtractEntities(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<TelegramEntity>(arr.GetArrayLength());
        foreach (var e in arr.EnumerateArray())
        {
            var type = TryString(e, "type");
            var offset = TryInt32(e, "offset");
            var length = TryInt32(e, "length");
            if (type is null || offset is null || length is null or <= 0) continue;
            long? userId = e.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? TryInt64(u, "id") : null;
            list.Add(new TelegramEntity(type, offset.Value, length.Value, TryString(e, "url"), userId, TryString(e, "language"), TryString(e, "custom_emoji_id")));
        }
        return list;
    }

    private static IReadOnlyList<TelegramReactionItem> ParseReactionArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<TelegramReactionItem>();
        foreach (var item in arr.EnumerateArray())
        {
            var t = TryString(item, "type") ?? "emoji";
            list.Add(new TelegramReactionItem(t, TryString(item, "emoji"), TryString(item, "custom_emoji_id")));
        }
        return list;
    }

    private static string? NormalizeMime(string? rawMime, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(rawMime))
        {
            var semi = rawMime.IndexOf(';');
            return (semi >= 0 ? rawMime[..semi] : rawMime).Trim().ToLowerInvariant();
        }
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".txt" or ".md" or ".log" or ".csv" => "text/plain",
            ".json" => "application/json",
            ".pdf" => "application/pdf",
            ".ogg" or ".opus" => "audio/ogg",
            ".mp3" => "audio/mpeg",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            _ => null,
        };
    }

    private static string? FormatUserName(JsonElement user)
    {
        var first = TryString(user, "first_name");
        var last = TryString(user, "last_name");
        var full = string.Join(" ", new[] { first, last }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (full.Length > 0) return full;
        return TryString(user, "username");
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static bool TryBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int? TryInt32(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
            ? v
            : null;

    private static long? TryInt64(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
            ? v
            : null;
}
