using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Amadeus.Telegram;

public enum TelegramSendStatus
{
    Ok,
    RejectedRetryable,
    PermanentFailed,
    NoRetryPartialOrUnknown,
    SuppressedEphemeral,
}

public sealed record TelegramSendOutcome(
    TelegramSendStatus Status,
    IReadOnlyList<long> SentMessageIds,
    string? ErrorCategory = null,
    bool PersistFailed = false)
{
    public bool IsOk => Status == TelegramSendStatus.Ok;
    public bool MustNotRetry => Status is TelegramSendStatus.NoRetryPartialOrUnknown or TelegramSendStatus.PermanentFailed or TelegramSendStatus.SuppressedEphemeral;
}

public sealed record TelegramSendRequest
{
    public required long ChatId { get; init; }
    public string? TurnId { get; init; }
    public string? Text { get; init; }
    public string? RichMarkdown { get; init; }
    public IReadOnlyDictionary<string, long>? TrustedMentions { get; init; }
    public long? ReplyToMessageId { get; init; }
    public long? MessageThreadId { get; init; }
    public bool IsTopicMessage { get; init; }
    public string? BusinessConnectionId { get; init; }
    public long? EphemeralReceiverUserId { get; init; }
    public long? EphemeralReplyMessageId { get; init; }
    public TelegramInlineKeyboardMarkup? ReplyMarkup { get; init; }
    public string? StickerShortIdOrFileId { get; init; }
    public string? ReactionEmoji { get; init; }
    public IReadOnlyList<TelegramUploadMedia>? MediaItems { get; init; }
    public bool? DisableLinkPreview { get; init; }
}

/// <summary>
/// 统一出站投递服务（融合 7 个项目全部出站可靠性与安全经验）：
/// - 每会话串行锁保证分片顺序；发送前先关闭 typing；
/// - Rich Message 熔断器（连续失败 3 次暂停 300s，kmua）+ 链接预览优先降级（Diana）；
/// - Markdown → UTF-16 entities（无 MarkdownV2 报错），实体 400 自动回退纯文本；
/// - sendVoice 遇 Voice_messages_forbidden 自动回退 sendDocument（AstrBot）；
/// - ephemeral 回复失败绝不回退为公开回复（quote-bot 安全铁律）；
/// - 两阶段 prepare-all-then-send-all + OutboundStepLedger 幂等账本 + no_retry 三态结果（01/02/06）；
/// - 每次发送回执落盘归档（Telegram 不回显自身消息，02/04）；
/// - 支持私聊 sendMessageDraft（300ms 合并，清空前发沙漏，01/07）与可选群聊 editMessageText 流式（07）。
/// </summary>
public sealed class TelegramOutboundService
{
    private readonly TelegramOptions _options;
    private readonly TelegramBotClient _client;
    private readonly TelegramArchiveStore _archive;
    private readonly TelegramTypingCoordinator _typing;
    private readonly TelegramLog _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _chatLocks = new();
    private readonly Lock _richGate = new();
    private int _richFailures;
    private DateTimeOffset _richDisabledUntil = DateTimeOffset.MinValue;

    public TelegramOutboundService(
        TelegramOptions options,
        TelegramBotClient client,
        TelegramArchiveStore archive,
        TelegramTypingCoordinator typing,
        TelegramLog? log = null,
        Func<DateTimeOffset>? now = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _typing = typing ?? throw new ArgumentNullException(nameof(typing));
        _log = log ?? new TelegramLog();
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsRichCircuitOpen { get { lock (_richGate) return _now() < _richDisabledUntil; } }

    public async Task<TelegramSendOutcome> SendAsync(TelegramSendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var chatLock = _chatLocks.GetOrAdd(request.ChatId, _ => new SemaphoreSlim(1, 1));
        await chatLock.WaitAsync(ct).ConfigureAwait(false);
        var sentIds = new List<long>();
        var persistFailed = false;
        try
        {
            _typing.Stop(request.ChatId, request.MessageThreadId, request.IsTopicMessage);

            // 1. Rich Message（或自动升级），带熔断器与链接预览回退
            if (!string.IsNullOrWhiteSpace(request.RichMarkdown))
            {
                var useRich = _options.EnableRichMessages && !IsRichCircuitOpen &&
                              !TelegramMarkdownRenderer.RichPrefersLinkPreviewFallback(request.RichMarkdown);
                if (useRich)
                {
                    var richResult = await TrySendRichAsync(request, sentIds, ct).ConfigureAwait(false);
                    if (richResult.Handled)
                    {
                        if (richResult.PersistFailed) persistFailed = true;
                        if (richResult.Outcome is not null) return richResult.Outcome;
                    }
                    else
                    {
                        // 仅明确不支持或降级时改走普通 Markdown sendMessage
                        var fallback = request with { Text = request.RichMarkdown, RichMarkdown = null };
                        var fbOutcome = await SendTextChunksAsync(fallback, sentIds, ct).ConfigureAwait(false);
                        return fbOutcome;
                    }
                }
                else
                {
                    var fallback = request with { Text = request.RichMarkdown, RichMarkdown = null };
                    return await SendTextChunksAsync(fallback, sentIds, ct).ConfigureAwait(false);
                }
            }

            // 2. 普通文本（Markdown → UTF-16 Entities + 400 回退纯文本）
            if (!string.IsNullOrWhiteSpace(request.Text))
            {
                var textOutcome = await SendTextChunksAsync(request, sentIds, ct).ConfigureAwait(false);
                if (!textOutcome.IsOk) return textOutcome;
                persistFailed |= textOutcome.PersistFailed;
            }

            // 3. 媒体上传（两阶段：先校验全部大小，再逐组发送；相册 2..10，单文件独立发送）
            if (request.MediaItems is { Count: > 0 } mediaList)
            {
                foreach (var item in mediaList)
                {
                    if (item.ByteLength is { } len && len > _options.MaxUploadBytes)
                        return new TelegramSendOutcome(
                            sentIds.Count > 0 ? TelegramSendStatus.NoRetryPartialOrUnknown : TelegramSendStatus.PermanentFailed,
                            sentIds, "permanent");
                }

                var replyId = sentIds.Count == 0 ? request.ReplyToMessageId : null;
                if (mediaList.Count >= 2 && mediaList.All(m => m.Kind is "photo" or "video" or "document"))
                {
                    var stepKey = StepKey("media_group", mediaList.Count.ToString());
                    if (LookupLedger(request.TurnId, stepKey) is { } existingMid)
                    {
                        sentIds.Add(existingMid);
                    }
                    else
                    {
                        var groupResults = await _client.SendMediaGroupAsync(
                            request.ChatId, mediaList, replyId, request.MessageThreadId, request.IsTopicMessage, ct).ConfigureAwait(false);
                        foreach (var r in groupResults)
                        {
                            sentIds.Add(r.MessageId);
                            persistFailed |= !TryRecordSent(r, request.MessageThreadId, request.IsTopicMessage);
                            RecordLedger(request.TurnId, stepKey + ":" + r.MessageId, request.ChatId, r.MessageId);
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < mediaList.Count; i++)
                    {
                        var item = mediaList[i];
                        var stepKey = StepKey("media", $"{i}:{item.Kind}:{item.FileName}");
                        if (LookupLedger(request.TurnId, stepKey) is { } existingMid)
                        {
                            sentIds.Add(existingMid);
                            continue;
                        }
                        TelegramSendResult r;
                        try
                        {
                            r = await _client.SendSingleUploadAsync(
                                request.ChatId, item, i == 0 ? replyId : null, request.MessageThreadId, request.IsTopicMessage, ct).ConfigureAwait(false);
                        }
                        catch (TelegramApiException ex) when (item.Kind == "voice" && ex.IsVoiceForbidden)
                        {
                            // 用户禁收语音时自动降级为 sendDocument（AstrBot 经验）
                            var docFallback = item with { Kind = "document" };
                            r = await _client.SendSingleUploadAsync(
                                request.ChatId, docFallback, i == 0 ? replyId : null, request.MessageThreadId, request.IsTopicMessage, ct).ConfigureAwait(false);
                        }
                        sentIds.Add(r.MessageId);
                        persistFailed |= !TryRecordSent(r, request.MessageThreadId, request.IsTopicMessage);
                        RecordLedger(request.TurnId, stepKey, request.ChatId, r.MessageId);
                    }
                }
            }

            // 4. 贴纸
            if (!string.IsNullOrWhiteSpace(request.StickerShortIdOrFileId))
            {
                var stepKey = StepKey("sticker", request.StickerShortIdOrFileId);
                if (LookupLedger(request.TurnId, stepKey) is { } existingMid)
                {
                    sentIds.Add(existingMid);
                }
                else
                {
                    var botId = TelegramRedactor.ExtractBotId(_options.ResolveToken()) ?? 0;
                    var resolved = _archive.GetStickerFileId(request.StickerShortIdOrFileId, botId) ?? request.StickerShortIdOrFileId;
                    var r = await _client.SendStickerByIdAsync(
                        request.ChatId, resolved, sentIds.Count == 0 ? request.ReplyToMessageId : null,
                        request.MessageThreadId, request.IsTopicMessage, ct).ConfigureAwait(false);
                    sentIds.Add(r.MessageId);
                    persistFailed |= !TryRecordSent(r, request.MessageThreadId, request.IsTopicMessage);
                    RecordLedger(request.TurnId, stepKey, request.ChatId, r.MessageId);
                }
            }

            // 5. 表态（Reaction）
            if (!string.IsNullOrWhiteSpace(request.ReactionEmoji) && request.ReplyToMessageId is > 0 and var targetMid)
            {
                var normalized = TelegramReactions.Normalize(request.ReactionEmoji);
                if (normalized is not null)
                {
                    await _client.SetMessageReactionAsync(
                        request.ChatId, targetMid, [new TelegramReactionItem("emoji", normalized)], ct: ct).ConfigureAwait(false);
                }
            }

            if (persistFailed)
                return new TelegramSendOutcome(TelegramSendStatus.NoRetryPartialOrUnknown, sentIds, "committed", PersistFailed: true);

            return new TelegramSendOutcome(TelegramSendStatus.Ok, sentIds);
        }
        catch (TelegramApiException ex)
        {
            // Ephemeral 安全规则：临时私密回复失败绝不回退为公开回复！
            if (request.EphemeralReceiverUserId.HasValue || request.EphemeralReplyMessageId.HasValue)
            {
                _log.Warn("telegram_outbound", "ephemeral_failed", new Dictionary<string, object?> { ["category"] = ex.Category, ["code"] = ex.Code });
                return new TelegramSendOutcome(TelegramSendStatus.SuppressedEphemeral, sentIds, ex.Category);
            }

            if (sentIds.Count > 0 || (!ex.NeverSent && ex.IsTransportTransient))
                return new TelegramSendOutcome(TelegramSendStatus.NoRetryPartialOrUnknown, sentIds, ex.Category);

            if (ex.IsPermanentSendError || ex.IsAuthFatal)
                return new TelegramSendOutcome(TelegramSendStatus.PermanentFailed, sentIds, ex.Category);

            return new TelegramSendOutcome(TelegramSendStatus.RejectedRetryable, sentIds, ex.Category);
        }
        finally
        {
            chatLock.Release();
        }
    }

    /// <summary>私聊 sendMessageDraft 流式草稿（Bot API 9.3+）：失败立即禁用且不标记已提交。</summary>
    public TelegramDraftStreamer CreatePrivateDraftStreamer(long chatId, long? threadId = null, bool isTopicMessage = false) =>
        new(_client, chatId, threadId, isTopicMessage);

    /// <summary>群聊 sendMessage + editMessageText 流式输出器（AstrBot：中间纯文本、终态切 Markdown 实体、仅 edit 可重试、超 4096 自动滚段）。</summary>
    public TelegramGroupEditStreamer CreateGroupEditStreamer(long chatId, long? replyToMessageId = null, long? threadId = null, bool isTopicMessage = false) =>
        new(_client, _archive, chatId, replyToMessageId, threadId, isTopicMessage, _now);

    private async Task<(bool Handled, bool PersistFailed, TelegramSendOutcome? Outcome)> TrySendRichAsync(
        TelegramSendRequest request,
        List<long> sentIds,
        CancellationToken ct)
    {
        var prepared = TelegramMarkdownRenderer.PrepareRichMarkdown(request.RichMarkdown!);
        var stepKey = StepKey("rich", prepared);
        if (LookupLedger(request.TurnId, stepKey) is { } existingMid)
        {
            sentIds.Add(existingMid);
            return (true, false, null);
        }

        try
        {
            var r = await _client.SendRichMessageAsync(
                request.ChatId, prepared, skipEntityDetection: true,
                request.ReplyToMessageId, request.MessageThreadId, request.IsTopicMessage,
                request.EphemeralReceiverUserId, request.EphemeralReplyMessageId, ct).ConfigureAwait(false);
            lock (_richGate) _richFailures = 0;
            sentIds.Add(r.MessageId);
            var ok = TryRecordSent(r, request.MessageThreadId, request.IsTopicMessage);
            RecordLedger(request.TurnId, stepKey, request.ChatId, r.MessageId);
            return (true, !ok, null);
        }
        catch (TelegramApiException ex) when (ex.IsRichUnsupported)
        {
            TripRichCircuit(force: true);
            return (false, false, null);
        }
        catch (TelegramApiException ex) when (ex.Code == 400 && !ex.IsPermanentSendError)
        {
            TripRichCircuit(force: false);
            return (false, false, null);
        }
    }

    private async Task<TelegramSendOutcome> SendTextChunksAsync(TelegramSendRequest request, List<long> sentIds, CancellationToken ct)
    {
        var persistFailed = false;
        var formatted = TelegramMarkdownRenderer.Render(request.Text!, defuseBareMentions: true, request.TrustedMentions);
        var chunks = TelegramMarkdownRenderer.SplitFormatted(formatted);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var isFirst = i == 0 && sentIds.Count == 0;
            var isLast = i == chunks.Count - 1;
            var stepKey = StepKey($"text:{i}", chunk.Text);
            if (LookupLedger(request.TurnId, stepKey) is { } existingMid)
            {
                sentIds.Add(existingMid);
                continue;
            }

            TelegramSendResult r;
            try
            {
                r = await _client.SendMessageAsync(
                    request.ChatId,
                    chunk.Text,
                    entities: chunk.Entities,
                    replyToMessageId: isFirst ? request.ReplyToMessageId : null,
                    messageThreadId: request.MessageThreadId,
                    isTopicMessage: request.IsTopicMessage,
                    replyMarkup: isLast ? request.ReplyMarkup : null,
                    disableLinkPreview: request.DisableLinkPreview,
                    businessConnectionId: request.BusinessConnectionId,
                    ephemeralReceiverUserId: request.EphemeralReceiverUserId,
                    ephemeralReplyMessageId: isFirst ? request.EphemeralReplyMessageId : null,
                    ct: ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex) when (chunk.Entities.Count > 0 && ex.IsEntityParseError)
            {
                // 仅明确是实体解析错误才剥离 entities 重试纯文本（修复 jingmei 盲重试任意 400 bug）
                r = await _client.SendMessageAsync(
                    request.ChatId,
                    chunk.Text,
                    entities: null,
                    replyToMessageId: isFirst ? request.ReplyToMessageId : null,
                    messageThreadId: request.MessageThreadId,
                    isTopicMessage: request.IsTopicMessage,
                    replyMarkup: isLast ? request.ReplyMarkup : null,
                    disableLinkPreview: request.DisableLinkPreview,
                    businessConnectionId: request.BusinessConnectionId,
                    ephemeralReceiverUserId: request.EphemeralReceiverUserId,
                    ephemeralReplyMessageId: isFirst ? request.EphemeralReplyMessageId : null,
                    ct: ct).ConfigureAwait(false);
            }

            sentIds.Add(r.MessageId);
            persistFailed |= !TryRecordSent(r, request.MessageThreadId, request.IsTopicMessage);
            RecordLedger(request.TurnId, stepKey, request.ChatId, r.MessageId);
        }

        return new TelegramSendOutcome(
            persistFailed ? TelegramSendStatus.NoRetryPartialOrUnknown : TelegramSendStatus.Ok,
            sentIds,
            persistFailed ? "committed" : null,
            persistFailed);
    }

    private void TripRichCircuit(bool force)
    {
        lock (_richGate)
        {
            _richFailures = force ? 3 : _richFailures + 1;
            if (_richFailures >= 3)
            {
                _richDisabledUntil = _now() + TimeSpan.FromSeconds(300);
                _richFailures = 0;
            }
        }
    }

    private bool TryRecordSent(TelegramSendResult result, long? threadId, bool isTopic)
    {
        try
        {
            var raw = result.RawMessage;
            if (raw.ValueKind != JsonValueKind.Object) return true;
            var synthetic = JsonSerializer.SerializeToElement(new { update_id = 0, message = raw });
            var normalized = TelegramNormalizer.Normalize(synthetic);
            if (normalized.MessageId > 0)
            {
                if (isTopic && threadId.HasValue && !normalized.ThreadId.HasValue)
                    normalized = normalized with { ThreadId = threadId, IsTopicMessage = true };
                _archive.RecordSentMessage(normalized);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private long? LookupLedger(string? turnId, string stepKey) =>
        string.IsNullOrEmpty(turnId) ? null : _archive.LookupLedgerMessageId(turnId, stepKey);

    private void RecordLedger(string? turnId, string stepKey, long chatId, long messageId)
    {
        if (!string.IsNullOrEmpty(turnId))
            _archive.RecordLedgerStep(turnId, stepKey, chatId, messageId);
    }

    private static string StepKey(string prefix, string content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..16];
        return $"{prefix}:{hash}";
    }
}

/// <summary>
/// 私聊 sendMessageDraft 节流器（源自 Diana + AstrBot）：
/// 300ms 最小帧间隔，单次失败即禁用本轮草稿，不标记回合已提交。
/// </summary>
public sealed class TelegramDraftStreamer
{
    private readonly TelegramBotClient _client;
    private readonly long _chatId;
    private readonly long? _threadId;
    private readonly bool _isTopic;
    private readonly int _draftId;
    private DateTimeOffset _lastSentAt = DateTimeOffset.MinValue;
    private bool _disabled;

    public bool IsDisabled => _disabled;

    internal TelegramDraftStreamer(TelegramBotClient client, long chatId, long? threadId, bool isTopic)
    {
        _client = client;
        _chatId = chatId;
        _threadId = threadId;
        _isTopic = isTopic;
        _draftId = client.NextDraftId();
    }

    public async Task PushAsync(string text, CancellationToken ct = default)
    {
        if (_disabled || string.IsNullOrEmpty(text)) return;
        var now = DateTimeOffset.UtcNow;
        if (now - _lastSentAt < TimeSpan.FromMilliseconds(300)) return;
        var clipped = TelegramMessageRenderer.BoundUtf16(text, TelegramConstants.MaxTextUtf16Units);
        try
        {
            await _client.SendMessageDraftAsync(_chatId, _draftId, clipped, messageThreadId: _threadId, isTopicMessage: _isTopic, ct: ct).ConfigureAwait(false);
            _lastSentAt = now;
        }
        catch (TelegramApiException)
        {
            _disabled = true;
        }
    }

    public async Task ClearBeforeFinalAsync(CancellationToken ct = default)
    {
        if (_disabled) return;
        try
        {
            await _client.SendMessageDraftAsync(_chatId, _draftId, "⏳", messageThreadId: _threadId, isTopicMessage: _isTopic, ct: ct).ConfigureAwait(false);
        }
        catch (TelegramApiException)
        {
            _disabled = true;
        }
    }
}

/// <summary>
/// 群聊 editMessageText 流式器（源自 AstrBot）：
/// - 0.6s 编辑节流、1.0s 滚段间隔；
/// - 中间帧用纯文本，仅 final=true 切换 UTF-16 实体并遇实体 400 自动回退纯文本；
/// - 忽略 "message is not modified"；超 4096 自动开新消息滚段。
/// </summary>
public sealed class TelegramGroupEditStreamer
{
    private readonly TelegramBotClient _client;
    private readonly TelegramArchiveStore _archive;
    private readonly long _chatId;
    private readonly long? _replyToMessageId;
    private readonly long? _threadId;
    private readonly bool _isTopic;
    private readonly Func<DateTimeOffset> _now;
    private readonly List<long> _sentMessageIds = [];
    private long? _activeMessageId;
    private string _lastSentText = string.Empty;
    private DateTimeOffset _lastEditAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSendAt = DateTimeOffset.MinValue;

    public IReadOnlyList<long> SentMessageIds => _sentMessageIds;

    internal TelegramGroupEditStreamer(
        TelegramBotClient client,
        TelegramArchiveStore archive,
        long chatId,
        long? replyToMessageId,
        long? threadId,
        bool isTopic,
        Func<DateTimeOffset> now)
    {
        _client = client;
        _archive = archive;
        _chatId = chatId;
        _replyToMessageId = replyToMessageId;
        _threadId = threadId;
        _isTopic = isTopic;
        _now = now;
    }

    public async Task UpdateAsync(string text, bool isFinal = false, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        var now = _now();
        if (!isFinal && _activeMessageId.HasValue && now - _lastEditAt < TimeSpan.FromMilliseconds(600))
            return;

        if (!isFinal)
        {
            if (text.Length > TelegramConstants.MaxTextUtf16Units)
            {
                var chunks = TelegramMarkdownRenderer.SplitPlain(text);
                var head = chunks[0];
                await SendOrEditPlainAsync(head, ct).ConfigureAwait(false);
                _activeMessageId = null;
                _lastSentText = string.Empty;
                text = string.Concat(chunks.Skip(1));
                if (text.Length == 0) return;
            }
            await SendOrEditPlainAsync(text, ct).ConfigureAwait(false);
            return;
        }

        // 终态：尝试切到 Markdown → UTF-16 entities；超长则分片滚段
        var formatted = TelegramMarkdownRenderer.Render(text);
        var formattedChunks = TelegramMarkdownRenderer.SplitFormatted(formatted);
        for (var i = 0; i < formattedChunks.Count; i++)
        {
            var chunk = formattedChunks[i];
            if (i == 0 && _activeMessageId is { } activeId)
            {
                try
                {
                    await _client.EditMessageTextAsync(_chatId, activeId, chunk.Text, entities: chunk.Entities, ct: ct).ConfigureAwait(false);
                }
                catch (TelegramApiException ex) when (ex.IsMessageNotModified) { }
                catch (TelegramApiException ex) when (chunk.Entities.Count > 0 && ex.IsEntityParseError)
                {
                    try { await _client.EditMessageTextAsync(_chatId, activeId, chunk.Text, ct: ct).ConfigureAwait(false); }
                    catch (TelegramApiException e2) when (e2.IsMessageNotModified) { }
                }
                _lastSentText = chunk.Text;
                _lastEditAt = _now();
            }
            else
            {
                if (_sentMessageIds.Count > 0 && _now() - _lastSendAt < TimeSpan.FromSeconds(1))
                    await Task.Delay(TimeSpan.FromSeconds(1) - (_now() - _lastSendAt), ct).ConfigureAwait(false);
                TelegramSendResult res;
                try
                {
                    res = await _client.SendMessageAsync(
                        _chatId, chunk.Text, entities: chunk.Entities,
                        replyToMessageId: _sentMessageIds.Count == 0 ? _replyToMessageId : null,
                        messageThreadId: _threadId, isTopicMessage: _isTopic, ct: ct).ConfigureAwait(false);
                }
                catch (TelegramApiException ex) when (chunk.Entities.Count > 0 && ex.IsEntityParseError)
                {
                    res = await _client.SendMessageAsync(
                        _chatId, chunk.Text,
                        replyToMessageId: _sentMessageIds.Count == 0 ? _replyToMessageId : null,
                        messageThreadId: _threadId, isTopicMessage: _isTopic, ct: ct).ConfigureAwait(false);
                }
                _activeMessageId = res.MessageId;
                _sentMessageIds.Add(res.MessageId);
                _lastSendAt = _now();
                _lastEditAt = _lastSendAt;
                _lastSentText = chunk.Text;
                TryRecord(res);
            }
        }
    }

    private async Task SendOrEditPlainAsync(string plain, CancellationToken ct)
    {
        if (plain == _lastSentText) return;
        if (_activeMessageId is { } mid)
        {
            try
            {
                await _client.EditMessageTextAsync(_chatId, mid, plain, ct: ct).ConfigureAwait(false);
                _lastSentText = plain;
                _lastEditAt = _now();
            }
            catch (TelegramApiException ex) when (ex.IsMessageNotModified) { }
            return;
        }
        var res = await _client.SendMessageAsync(
            _chatId, plain,
            replyToMessageId: _sentMessageIds.Count == 0 ? _replyToMessageId : null,
            messageThreadId: _threadId, isTopicMessage: _isTopic, ct: ct).ConfigureAwait(false);
        _activeMessageId = res.MessageId;
        _sentMessageIds.Add(res.MessageId);
        _lastSendAt = _now();
        _lastEditAt = _lastSendAt;
        _lastSentText = plain;
        TryRecord(res);
    }

    private void TryRecord(TelegramSendResult result)
    {
        try
        {
            if (result.RawMessage.ValueKind != JsonValueKind.Object) return;
            var synthetic = JsonSerializer.SerializeToElement(new { update_id = 0, message = result.RawMessage });
            var normalized = TelegramNormalizer.Normalize(synthetic);
            if (normalized.MessageId > 0) _archive.RecordSentMessage(normalized);
        }
        catch { }
    }
}
