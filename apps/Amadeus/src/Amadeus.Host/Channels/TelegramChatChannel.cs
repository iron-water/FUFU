using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Amadeus.Mind;
using Amadeus.Telegram;

namespace Amadeus.Host;

/// <summary>
/// Telegram IM 通道实现（复用 Amadeus.Telegram 的 API 客户端、归档、归一化、路由与脱敏层）：
/// - getUpdates 长轮询：先入 archive.db，再推进 offset；
/// - 认人只看数字 Telegram ID；owner.telegramId == 0 时谁都不回，只在控制台打印来信 ID；
/// - 陌生人私聊、未配置群聊绝不吐出给 Mind；
/// - 发送失败重试 3 次，遇到 429 按 retry_after 等待；令牌绝不进日志或异常。
/// </summary>
public sealed class TelegramChatChannel : IChatChannel
{
    private readonly HostConfig _config;
    private readonly HostInboxStore _inbox;
    private readonly HostObserver _observer;
    private readonly IMindClock _clock;
    private readonly MindTuning _tuning;
    private readonly TelegramArchiveStore _archive;
    private readonly TelegramBotClient _client;
    private readonly TelegramRouter _router;
    private readonly TelegramOptions _telegramOptions;
    private readonly ChatPlace _ownerPlace;
    private readonly HashSet<long> _allowedGroups;
    private readonly ConcurrentDictionary<long, string> _groupNames = new();
    private readonly ConcurrentDictionary<long, int> _groupMemberCounts = new();
    private readonly HashSet<long> _loggedUnlistedGroups = [];
    private readonly Lock _unlistedGate = new();
    private readonly int _pollTimeoutSeconds;
    private TelegramBotIdentity? _botIdentity;
    private bool _disposed;

    /// <summary>仅用于测试：在归档写入后、推进 offset 前触发（可模拟崩溃）。</summary>
    internal Action<long>? OnAfterArchiveBeforeOffsetAdvance { get; set; }

    public TelegramBotIdentity? BotIdentity => _botIdentity;

    public TelegramChatChannel(
        HostConfig config,
        HostInboxStore inbox,
        HostObserver observer,
        IMindClock? clock = null,
        MindTuning? tuning = null,
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        int pollTimeoutSeconds = 10)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(inbox);
        ArgumentNullException.ThrowIfNull(observer);

        _config = config;
        _inbox = inbox;
        _observer = observer;
        _clock = clock ?? SystemMindClock.Instance;
        _tuning = tuning ?? config.Tuning ?? MindTuning.Default;
        _ownerPlace = config.BuildOwnerPlace();
        _pollTimeoutSeconds = Math.Clamp(pollTimeoutSeconds, 1, 50);

        _allowedGroups = [];
        foreach (var group in config.Telegram.Groups)
        {
            if (group.Id == 0) continue;
            _allowedGroups.Add(group.Id);
            if (!string.IsNullOrWhiteSpace(group.Name))
                _groupNames[group.Id] = group.Name.Trim();
        }

        // 先读取并向脱敏器注册令牌，绝不保存在可序列化字段中
        var token = config.ResolveTelegramToken(envReader);

        _telegramOptions = new TelegramOptions
        {
            TokenEnvironmentVariable = config.Telegram.TokenEnv,
            TokenProvider = () => token,
            ApiBaseUrl = string.IsNullOrWhiteSpace(config.Telegram.ApiBaseUrl)
                ? TelegramConstants.DefaultApiBaseUrl
                : config.Telegram.ApiBaseUrl.Trim(),
            ProxyUrl = config.Telegram.ProxyUrl,
            OwnerUserId = config.Owner.TelegramId,
            AllowedGroupIds = _allowedGroups,
            BotDisplayName = config.SelfName,
            PollTimeoutSeconds = _pollTimeoutSeconds,
            // 重试与 429 等待统一在 SendAsync 内通过 IMindClock 管控，确保 5xx 与 429 都能精确按规则重试 3 次
            MaxOutboundRetries = 0,
            ArchiveDatabasePath = inbox.DatabasePath,
        };
        _telegramOptions.Validate();

        var tgLog = new TelegramLog(clock: () => _clock.Now);
        _archive = new TelegramArchiveStore(inbox.DatabasePath, () => _clock.Now);
        _client = new TelegramBotClient(
            _telegramOptions,
            httpClient,
            log: tgLog,
            delay: (span, ct) => _clock.DelayAsync(span, ct),
            now: () => _clock.Now);
        _router = new TelegramRouter(_telegramOptions, _archive, tgLog);
    }

    public IReadOnlyList<ChatPlace> CurrentPlaces()
    {
        var list = new List<ChatPlace> { _ownerPlace };
        foreach (var groupId in _allowedGroups)
        {
            var name = _groupNames.TryGetValue(groupId, out var known) && !string.IsNullOrWhiteSpace(known)
                ? known
                : $"群{groupId}";
            int? count = _groupMemberCounts.TryGetValue(groupId, out var c) && c > 0 ? c : null;
            list.Add(new ChatPlace(GroupPlaceId(groupId), PlaceKind.Group, name) { MemberCount = count });
        }
        return list;
    }

    public async IAsyncEnumerable<ChatLine> ReceiveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureBotIdentityAsync(ct).ConfigureAwait(false);

        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            IReadOnlyList<JsonElement> updates;
            try
            {
                var offset = _inbox.GetPollOffset();
                updates = await _client.GetUpdatesAsync(offset, _pollTimeoutSeconds, ct: ct).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                yield break;
            }
            catch (TelegramApiException ex) when (ex.IsAuthFatal)
            {
                _observer.Error($"Telegram 鉴权失败（code={ex.Code}），停止轮询。");
                yield break;
            }
            catch (TelegramApiException ex)
            {
                var wait = ex.IsRateLimited && ex.RetryAfterSeconds is > 0 and var sec
                    ? TimeSpan.FromSeconds(Math.Min(sec, 300))
                    : backoff;
                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                _observer.Warn($"Telegram 轮询出错（{ex.Category}，code={ex.Code}），{wait.TotalSeconds:0.#} 秒后重试。");
                try { await _clock.DelayAsync(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { yield break; }
                continue;
            }
            catch (Exception ex)
            {
                _observer.Error("Telegram 轮询异常，稍后重试", ex);
                var wait = backoff;
                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                try { await _clock.DelayAsync(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { yield break; }
                continue;
            }

            foreach (var update in updates)
            {
                if (ct.IsCancellationRequested) yield break;
                var line = await ProcessUpdateAsync(update, ct).ConfigureAwait(false);
                if (line is not null)
                    yield return line;
            }
        }
    }

    /// <summary>单条更新处理：先归档 raw_updates/messages 与 host_inbox，再推进 offset。</summary>
    internal async Task<ChatLine?> ProcessUpdateAsync(JsonElement update, CancellationToken ct)
    {
        if (!update.TryGetProperty("update_id", out var idEl) || !idEl.TryGetInt64(out var updateId) || updateId < 0)
            return null;

        var currentOffset = _inbox.GetPollOffset();
        if (currentOffset > 0 && updateId < currentOffset)
            return null;

        var rawJson = update.GetRawText();
        TelegramNormalizedEvent ev;
        try
        {
            ev = TelegramNormalizer.Normalize(update);
        }
        catch (Exception ex)
        {
            _archive.QuarantinePoisonUpdate(updateId, rawJson, ex);
            _inbox.AdvancePollOffset(updateId + 1);
            _observer.Warn($"跳过畸形 Telegram 更新 update_id={updateId}");
            return null;
        }

        // 1. 先写入底层原始归档（不含 pending_telegram_dispatch，由 host_inbox 统一管理未读状态）
        _archive.IngestAtomic(updateId, rawJson, ev, enqueueDispatch: false);

        ChatLine? emitted = null;
        var isNew = false;

        if (ev.Kind is TelegramUpdateKind.Message or TelegramUpdateKind.EditedMessage && !ev.IsBot)
        {
            if (ev.IsPrivate)
            {
                if (_config.Owner.TelegramId == 0)
                {
                    if (ev.SenderId is { } senderId)
                        _observer.Info($"收到未配置主人的私聊，来信人 Telegram 数字 ID = {senderId}（请填入 amadeus.json 的 owner.telegramId）。");
                }
                else if (ev.SenderId == _config.Owner.TelegramId && !ev.HasSenderChat)
                {
                    var text = FormatMessageText(ev);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var candidate = new ChatLine(
                            Id: $"tg:{ev.ChatId}:{ev.MessageId}",
                            Place: _ownerPlace,
                            SenderId: ev.SenderId.Value.ToString(CultureInfo.InvariantCulture),
                            SenderName: string.IsNullOrWhiteSpace(_config.Owner.Name)
                                ? ev.SenderDisplayName ?? "他"
                                : _config.Owner.Name,
                            IsOwner: true,
                            ToHer: true,
                            Text: text,
                            At: ev.DateUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(ev.DateUnix) : _clock.Now,
                            ReplyToId: ev.Reply?.MessageId?.ToString(CultureInfo.InvariantCulture));
                        isNew = _inbox.ArchiveIncoming(candidate, updateId);
                        if (isNew) emitted = candidate;
                    }
                }
                else if (_config.AllowNonOwnerPrivate && ev.SenderId is { } otherId && !ev.HasSenderChat)
                {
                    var text = FormatMessageText(ev);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var senderName = string.IsNullOrWhiteSpace(ev.SenderDisplayName)
                            ? otherId.ToString(CultureInfo.InvariantCulture)
                            : ev.SenderDisplayName!;
                        var otherPlace = new ChatPlace(GroupPlaceId(ev.ChatId), PlaceKind.Private, senderName);
                        var candidate = new ChatLine(
                            Id: $"tg:{ev.ChatId}:{ev.MessageId}",
                            Place: otherPlace,
                            SenderId: otherId.ToString(CultureInfo.InvariantCulture),
                            SenderName: senderName,
                            IsOwner: false,
                            ToHer: true,
                            Text: text,
                            At: ev.DateUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(ev.DateUnix) : _clock.Now,
                            ReplyToId: ev.Reply?.MessageId?.ToString(CultureInfo.InvariantCulture));
                        isNew = _inbox.ArchiveIncoming(candidate, updateId);
                        if (isNew) emitted = candidate;
                    }
                }
            }
            else if (ev.IsGroupLike)
            {
                if (!_allowedGroups.Contains(ev.ChatId))
                {
                    bool firstSight;
                    lock (_unlistedGate) firstSight = _loggedUnlistedGroups.Add(ev.ChatId);
                    if (firstSight)
                    {
                        var title = string.IsNullOrWhiteSpace(ev.ChatTitle) ? "(无名)" : ev.ChatTitle;
                        _observer.Info($"忽略未配置群聊：群 ID = {ev.ChatId}，名称 = {title}");
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(ev.ChatTitle) && !_groupNames.ContainsKey(ev.ChatId))
                        _groupNames[ev.ChatId] = ev.ChatTitle.Trim();

                    var memberCount = await TryGetMemberCountAsync(ev.ChatId, ct).ConfigureAwait(false);
                    var groupName = _groupNames.TryGetValue(ev.ChatId, out var gn) ? gn : ev.ChatTitle ?? $"群{ev.ChatId}";
                    var groupPlace = new ChatPlace(GroupPlaceId(ev.ChatId), PlaceKind.Group, groupName)
                    {
                        MemberCount = memberCount,
                    };
                    var text = FormatMessageText(ev);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var identity = _botIdentity ?? new TelegramBotIdentity(0, string.Empty, _config.SelfName, false);
                        var direct = _router.DetectDirectReason(ev, identity);
                        var isOwner = _config.Owner.TelegramId > 0 && !ev.HasSenderChat && ev.SenderId == _config.Owner.TelegramId;
                        var senderName = !string.IsNullOrWhiteSpace(ev.SenderDisplayName)
                            ? ev.SenderDisplayName!
                            : ev.SenderId?.ToString(CultureInfo.InvariantCulture) ?? "群友";
                        var candidate = new ChatLine(
                            Id: $"tg:{ev.ChatId}:{ev.MessageId}",
                            Place: groupPlace,
                            SenderId: ev.SenderId?.ToString(CultureInfo.InvariantCulture) ?? "0",
                            SenderName: senderName,
                            IsOwner: isOwner,
                            ToHer: direct != TelegramDirectReason.None,
                            Text: text,
                            At: ev.DateUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(ev.DateUnix) : _clock.Now,
                            ReplyToId: ev.Reply?.MessageId?.ToString(CultureInfo.InvariantCulture));
                        isNew = _inbox.ArchiveIncoming(candidate, updateId);
                        if (isNew) emitted = candidate;
                    }
                }
            }
        }

        // 测试钩子：允许在“已入档、未推进 offset”之间模拟崩溃
        OnAfterArchiveBeforeOffsetAdvance?.Invoke(updateId);

        // 2. 归档完成后再推进 offset
        _inbox.AdvancePollOffset(updateId + 1);
        return emitted;
    }

    public async Task SendAsync(ChatPlace place, string text, string? replyToId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(place);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(text)) return;

        var chatId = ResolveChatId(place);
        long? replyMid = long.TryParse(replyToId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReply) && parsedReply > 0
            ? parsedReply
            : null;

        var formatted = TelegramMarkdownRenderer.Render(text, defuseBareMentions: true);
        var chunks = TelegramMarkdownRenderer.SplitFormatted(formatted);

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var chunkReply = i == 0 ? replyMid : null;
            await SendChunkWithRetryAsync(chatId, chunk, chunkReply, ct).ConfigureAwait(false);
        }
    }

    public async Task ShowTypingAsync(ChatPlace place, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(place);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var chatId = ResolveChatId(place);
        try
        {
            await _client.SendChatActionAsync(chatId, "typing", ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _observer.Warn($"发送正在输入状态失败：{TelegramRedactor.Shared.Redact(ex.Message)}");
        }
    }

    private async Task SendChunkWithRetryAsync(long chatId, TelegramFormattedMessage chunk, long? replyToId, CancellationToken ct)
    {
        var maxRetries = Math.Max(0, _tuning.SendMaxRetries);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                TelegramSendResult res;
                try
                {
                    res = await _client.SendMessageAsync(
                        chatId,
                        chunk.Text,
                        entities: chunk.Entities.Count > 0 ? chunk.Entities : null,
                        replyToMessageId: replyToId,
                        disableLinkPreview: true,
                        ct: ct).ConfigureAwait(false);
                }
                catch (TelegramApiException ex) when (chunk.Entities.Count > 0 && ex.IsEntityParseError)
                {
                    res = await _client.SendMessageAsync(
                        chatId,
                        chunk.Text,
                        entities: null,
                        replyToMessageId: replyToId,
                        disableLinkPreview: true,
                        ct: ct).ConfigureAwait(false);
                }

                TryRecordSent(res);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TelegramApiException ex)
            {
                var retryable = ex.IsRateLimited || (!ex.IsPermanentSendError && !ex.IsAuthFatal && (ex.Code >= 500 || ex.Code == 0 || ex.IsTransportTransient));
                if (!retryable || attempt >= maxRetries)
                {
                    var safeMsg = TelegramRedactor.Shared.Redact(ex.Message);
                    throw new InvalidOperationException($"Telegram 发送失败（code={ex.Code}，category={ex.Category}）：{safeMsg}");
                }

                var wait = ex.IsRateLimited && ex.RetryAfterSeconds is > 0 and var sec
                    ? TimeSpan.FromSeconds(Math.Min(sec, 300))
                    : TimeSpan.FromSeconds(Math.Min(8, Math.Pow(2, attempt)));
                await _clock.DelayAsync(wait, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (attempt >= maxRetries)
                    throw new InvalidOperationException($"Telegram 发送失败：{TelegramRedactor.Shared.Redact(ex.Message)}");

                await _clock.DelayAsync(TimeSpan.FromSeconds(Math.Min(8, Math.Pow(2, attempt))), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task EnsureBotIdentityAsync(CancellationToken ct)
    {
        if (_botIdentity is not null) return;
        try
        {
            _botIdentity = await _client.GetMeAsync(ct).ConfigureAwait(false);
            _archive.BindBotIdentity(_botIdentity.Id);
            if (!_botIdentity.CanReadAllGroupMessages && _allowedGroups.Count > 0)
                _observer.Warn("Telegram 机器人开启了隐私模式（can_read_all_group_messages=false），群里可能看不到普通消息。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _observer.Warn($"获取机器人身份 getMe 失败，暂用配置名称继续：{TelegramRedactor.Shared.Redact(ex.Message)}");
            _botIdentity = new TelegramBotIdentity(0, string.Empty, _config.SelfName, false);
        }
    }

    private async Task<int?> TryGetMemberCountAsync(long chatId, CancellationToken ct)
    {
        if (_groupMemberCounts.TryGetValue(chatId, out var cached) && cached > 0)
            return cached;
        try
        {
            var count = await _client.GetChatMemberCountAsync(chatId, ct).ConfigureAwait(false);
            if (count > 0)
            {
                _groupMemberCounts[chatId] = count;
                return count;
            }
        }
        catch
        {
            // 获取群人数失败不影响消息处理
        }
        return null;
    }

    private long ResolveChatId(ChatPlace place)
    {
        if (string.Equals(place.Id, _ownerPlace.Id, StringComparison.Ordinal))
        {
            if (_config.Owner.TelegramId == 0)
                throw new InvalidOperationException("尚未配置 owner.telegramId，无法发送私聊消息。");
            return _config.Owner.TelegramId;
        }

        const string prefix = "tg:";
        if (place.Id.StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(place.Id.AsSpan(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid))
            return gid;

        throw new InvalidOperationException($"未知的 Telegram 场合标识：{place.Id}");
    }

    public static string GroupPlaceId(long chatId) => $"tg:{chatId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>第一版媒体占位符格式化（如 [图片]、[语音]、[文件 ...]），带正文或说明时拼接。</summary>
    public static string FormatMessageText(TelegramNormalizedEvent ev)
    {
        var mediaTag = ev.Media?.FormatTag();
        var body = ev.EffectiveText?.Trim();
        if (!string.IsNullOrEmpty(mediaTag) && !string.IsNullOrEmpty(body))
            return $"{mediaTag} {body}";
        if (!string.IsNullOrEmpty(mediaTag))
            return mediaTag;
        return body ?? string.Empty;
    }

    private void TryRecordSent(TelegramSendResult result)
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

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _client.Dispose();
        _archive.Dispose();
        return ValueTask.CompletedTask;
    }
}
