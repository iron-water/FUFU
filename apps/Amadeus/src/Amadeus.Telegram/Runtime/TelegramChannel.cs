using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Amadeus.Telegram;

/// <summary>
/// 投递给上层宿主（如 Amadeus.Host）的已归一化 Telegram 事件信封。
/// 与 Amadeus.Mind 解耦，宿主按 ChatId/ThreadId 映射为 ChatPlace。
/// </summary>
public sealed record TelegramChannelEvent(
    TelegramNormalizedEvent Event,
    TelegramDirectReason DirectReason,
    bool IsOwner,
    bool IsAdmin,
    bool IsNoise,
    string? TopicName,
    TelegramCommandInvocation? Command);

/// <summary>
/// Telegram IM 插件统一门面：
/// - 骨架基于 pi-extension-telegram-agent（单仓归档 + 双重幂等 + AmbientGate + no_retry 发送 + 脱敏日志）；
/// - 融合 Diana/kmua-bot/jingmei/quote-bot/MaiBot/AstrBot 全部 TG 专属工程亮点；
/// - 实现 IAsyncDisposable，LIFO 优雅关停（停轮询 → 刷相册 → 停 typing → 关库）。
/// </summary>
public sealed class TelegramChannel : IAsyncDisposable
{
    private readonly TelegramOptions _options;
    private readonly Channel<TelegramChannelEvent> _events = Channel.CreateUnbounded<TelegramChannelEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopCts = new();
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private bool _disposed;

    public TelegramOptions Options => _options;
    public TelegramLog Log { get; }
    public TelegramMetrics Metrics { get; }
    public TelegramArchiveStore Archive { get; }
    public TelegramBotClient Client { get; }
    public TelegramRouter Router { get; }
    public TelegramMediaPipeline Media { get; }
    public TelegramTypingCoordinator Typing { get; }
    public TelegramOutboundService Outbound { get; }
    public TelegramCallbackRegistry Callbacks { get; }
    public TelegramRecallProber RecallProber { get; }
    public TelegramMediaGroupAggregator MediaGroups { get; }
    public TelegramPoller Poller { get; }

    public Func<TelegramNormalizedEvent, CancellationToken, Task<string?>>? OnCallbackQuery { get; set; }

    public TelegramChannel(
        TelegramOptions options,
        HttpClient? httpClient = null,
        TelegramLog? log = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? now = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;

        var clock = now ?? (() => DateTimeOffset.UtcNow);
        Log = log ?? new TelegramLog(clock: clock);
        Metrics = new TelegramMetrics(clock);
        Archive = new TelegramArchiveStore(options.ArchiveDatabasePath, clock);
        Client = new TelegramBotClient(options, httpClient, Metrics, Log, delay, clock);
        Router = new TelegramRouter(options, Archive, Log);
        Media = new TelegramMediaPipeline(options, Log);
        Typing = new TelegramTypingCoordinator(Client, options, Log);
        Outbound = new TelegramOutboundService(options, Client, Archive, Typing, Log, clock);
        Callbacks = new TelegramCallbackRegistry(Archive, clock);
        RecallProber = new TelegramRecallProber(Client, Archive, delay, clock);
        MediaGroups = new TelegramMediaGroupAggregator(
            options.MediaGroupDebounce,
            options.MediaGroupMaxWait,
            items => EmitNormalizedAsync(TelegramMediaGroupAggregator.MergeGroup(items), CancellationToken.None));
        Poller = new TelegramPoller(options, Client, Archive, HandleDispatchAsync, HandleCallbackAsync, Log, delay, clock);
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pollTask is not null) return Task.CompletedTask;
        Archive.RunRetention(_options.RawUpdateRetentionDays);
        _pollCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token, ct);
        _pollTask = Poller.RunAsync(_pollCts.Token);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<TelegramChannelEvent> ReceiveAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var ev in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return ev;
    }

    public Task<TelegramSendOutcome> SendAsync(TelegramSendRequest request, CancellationToken ct = default) =>
        Outbound.SendAsync(request, ct);

    public void ShowTyping(long chatId, long? threadId = null, bool isTopicMessage = false, string action = "typing") =>
        Typing.Start(chatId, threadId, isTopicMessage, action);

    public void StopTyping(long chatId, long? threadId = null, bool isTopicMessage = false) =>
        Typing.Stop(chatId, threadId, isTopicMessage);

    private Task HandleDispatchAsync(PendingDispatchItem pending, TelegramNormalizedEvent ev, CancellationToken ct)
    {
        if (ev.Kind is TelegramUpdateKind.Message or TelegramUpdateKind.ChannelPost &&
            MediaGroups.TryEnqueue(ev))
            return Task.CompletedTask;

        return EmitNormalizedAsync(ev, ct);
    }

    private Task EmitNormalizedAsync(TelegramNormalizedEvent ev, CancellationToken ct)
    {
        // Reaction 更新缺 message_thread_id：若归属 forum 群且查不到原消息，宁可丢弃不误投到 General（MaiBot 经验）
        if (ev.Kind is TelegramUpdateKind.MessageReaction or TelegramUpdateKind.MessageReactionCount && ev.IsForum)
        {
            var found = Archive.LookupMessageTopic(ev.ChatId, ev.MessageId);
            if (found is null)
            {
                Metrics.RecordDropped();
                return Task.CompletedTask;
            }
            ev = ev with { ThreadId = found.Value.ThreadId, IsTopicMessage = found.Value.IsTopic };
        }

        if (!Router.IsChatAllowed(ev))
        {
            if (ev.IsPrivate && _options.OwnerUserId == 0 && ev.SenderId is { } discoveryId)
                Log.Info("telegram_channel", "owner_unconfigured_sender", new Dictionary<string, object?> { ["category"] = "private", ["sender_id"] = discoveryId });
            Metrics.RecordDropped();
            if (ev.IsGroupLike && ev.SenderId is { } sid && !ev.IsBot)
                Router.RecordActivity(ev.ChatId, sid, ev.DateUnix);
            return Task.CompletedTask;
        }

        var isOwner = _options.OwnerUserId > 0 && !ev.HasSenderChat && !ev.IsBot && ev.SenderId == _options.OwnerUserId;
        var isAdmin = Router.IsAdmin(ev);
        var identity = Poller.Identity ?? new TelegramBotIdentity(0, string.Empty, _options.BotDisplayName, false);
        var direct = Router.DetectDirectReason(ev, identity);
        var cmd = TelegramRouter.ParseCommand(ev, identity.Username);
        if (cmd is not null)
            Archive.MarkControlMessage(ev.ChatId, ev.MessageId);

        if (ev.IsGroupLike && ev.SenderId is { } actUser && !ev.IsBot)
            Router.RecordActivity(ev.ChatId, actUser, ev.DateUnix);

        if (direct != TelegramDirectReason.None || cmd is not null || ev.IsPrivate)
            Metrics.RecordRelevant();
        else
            Metrics.RecordGab();

        var topicName = ev.IsTopicMessage && ev.ThreadId is > 0 and var tid ? Archive.GetTopicName(ev.ChatId, tid) : null;
        var envelope = new TelegramChannelEvent(ev, direct, isOwner, isAdmin, IsNoise: direct == TelegramDirectReason.None && cmd is null && !ev.IsPrivate, topicName, cmd);
        _events.Writer.TryWrite(envelope);
        return Task.CompletedTask;
    }

    private async Task HandleCallbackAsync(TelegramNormalizedEvent ev, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ev.CallbackQueryId)) return;
        string? notice = null;
        try
        {
            if (OnCallbackQuery is not null)
                notice = await OnCallbackQuery(ev, ct).ConfigureAwait(false);
        }
        finally
        {
            // 无论是否识别，务必应答 callbackQuery 消除客户端转圈（AstrBot/quote-bot）
            try
            {
                await Client.AnswerCallbackQueryAsync(ev.CallbackQueryId, notice, showAlert: !string.IsNullOrEmpty(notice), ct: ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // LIFO 优雅关停：停轮询 → 刷相册 → 停 typing → 关事件流 → 释 HTTP → 关 SQLite
        _stopCts.Cancel();
        if (_pollTask is not null)
        {
            try { await _pollTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch { }
        }
        await MediaGroups.DisposeAsync().ConfigureAwait(false);
        Typing.Dispose();
        _events.Writer.TryComplete();
        Client.Dispose();
        Archive.Dispose();
        _pollCts?.Dispose();
        _stopCts.Dispose();
    }
}
