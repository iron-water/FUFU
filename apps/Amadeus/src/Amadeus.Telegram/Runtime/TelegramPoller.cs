using System.Diagnostics;
using System.Text.Json;

namespace Amadeus.Telegram;

/// <summary>
/// 长轮询与持久化交接器（骨架源自 pi-extension-telegram-agent poller.ts，融合 01/04/05/06）：
/// - 启动校验 getMe（检查 privacy mode 并绑定 bot_id，换 token 自动清旧 file_id/offset）；
/// - 启动校验 getWebhookInfo（存在 webhook 默认 fail-fast，或按选项显式 deleteWebhook）；
/// - 原子入档：raw_updates + messages + pending_telegram_dispatch + update_offset 同事务；
/// - 毒消息隔离：解析/入库异常进 failed_updates 并原子推进 offset；
/// - 重启先排空 pending，&gt;3 分钟过期消息标 stale 仅入档不路由；
/// - 编辑消息处理器失败保留 pending 不确认（Diana 经验）；
/// - 401/404 与连续 3 次 400 Logged out 立即终止；409 固定等待 30s；429 遵从 retry_after；其余 1s→60s 指数退避；
/// - 独立 30s PollStallWatchdog；停机时发 2s 短超时 getUpdates(offset, 0) 确认已收更新（jingmei 经验）。
/// </summary>
public sealed class TelegramPoller
{
    private readonly TelegramOptions _options;
    private readonly TelegramBotClient _client;
    private readonly TelegramArchiveStore _archive;
    private readonly TelegramLog _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<PendingDispatchItem, TelegramNormalizedEvent, CancellationToken, Task> _onDispatch;
    private readonly Func<TelegramNormalizedEvent, CancellationToken, Task>? _onCallback;

    public TelegramBotIdentity? Identity { get; private set; }

    public TelegramPoller(
        TelegramOptions options,
        TelegramBotClient client,
        TelegramArchiveStore archive,
        Func<PendingDispatchItem, TelegramNormalizedEvent, CancellationToken, Task> onDispatch,
        Func<TelegramNormalizedEvent, CancellationToken, Task>? onCallback = null,
        TelegramLog? log = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? now = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _onDispatch = onDispatch ?? throw new ArgumentNullException(nameof(onDispatch));
        _onCallback = onCallback;
        _log = log ?? new TelegramLog();
        _delay = delay ?? ((span, ct) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, ct));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<TelegramBotIdentity> PreflightAsync(CancellationToken ct = default)
    {
        var me = await _client.GetMeAsync(ct).ConfigureAwait(false);
        Identity = me;
        _archive.BindBotIdentity(me.Id);

        if (!me.CanReadAllGroupMessages)
            _log.Warn("telegram_poller", "privacy_mode_enabled", new Dictionary<string, object?> { ["category"] = "privacy_mode" });

        var webhook = await _client.GetWebhookInfoAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(webhook.Url))
        {
            if (_options.AutoDeleteWebhookOnStart)
            {
                await _client.DeleteWebhookAsync(dropPendingUpdates: false, ct).ConfigureAwait(false);
                _log.Info("telegram_poller", "webhook_deleted", new Dictionary<string, object?> { ["category"] = "ok" });
            }
            else
            {
                _log.Error("telegram_poller", "webhook_conflict", new Dictionary<string, object?> { ["category"] = "webhook_set" });
                throw new TelegramApiException(409, "Webhook is active on this bot token; deleteWebhook before long polling.", kind: TelegramErrorKind.Api);
            }
        }
        return me;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (Identity is null)
            await PreflightAsync(ct).ConfigureAwait(false);

        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdogTask = RunStallWatchdogAsync(watchdogCts.Token);
        var loggedOutFatal = false;
        void OnFatalLoggedOut() => loggedOutFatal = true;
        _client.FatalLoggedOutDetected += OnFatalLoggedOut;

        var backoff = TimeSpan.FromSeconds(1);
        var connected = false;
        try
        {
            while (!ct.IsCancellationRequested && !loggedOutFatal)
            {
                try
                {
                    await DeliverPendingAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || loggedOutFatal) break;

                    var offset = _archive.GetPollOffset();
                    var updates = await _client.GetUpdatesAsync(offset, _options.PollTimeoutSeconds, ct: ct).ConfigureAwait(false);
                    if (!connected)
                    {
                        _log.Info("telegram_poller", "connected", new Dictionary<string, object?> { ["category"] = "ok" });
                        connected = true;
                    }

                    foreach (var update in updates)
                    {
                        if (ct.IsCancellationRequested) break;
                        var updateId = update.TryGetProperty("update_id", out var idEl) && idEl.TryGetInt64(out var parsedId) ? parsedId : -1;
                        if (updateId < 0) continue;
                        var currentOffset = _archive.GetPollOffset();
                        if (currentOffset > 0 && updateId < currentOffset) continue;

                        var rawJson = update.GetRawText();
                        try
                        {
                            var ev = TelegramNormalizer.Normalize(update);
                            if (ev.Kind == TelegramUpdateKind.CallbackQuery && _onCallback is not null)
                                await _onCallback(ev, ct).ConfigureAwait(false);

                            var enqueue = ev.Kind is not (TelegramUpdateKind.Ignored or TelegramUpdateKind.CallbackQuery or TelegramUpdateKind.InlineQuery or TelegramUpdateKind.Migration or TelegramUpdateKind.DeletedBusinessMessages);
                            _archive.IngestAtomic(updateId, rawJson, ev, enqueue);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            // 毒消息隔离：记录 failed_updates 并原子推进游标，防止单条畸形更新卡死整个 bot
                            _archive.QuarantinePoisonUpdate(updateId, rawJson, ex);
                            _log.Error("telegram_poller", "quarantined_update", new Dictionary<string, object?> { ["category"] = "bad_payload", ["update_id"] = updateId });
                        }

                        await DeliverPendingAsync(ct).ConfigureAwait(false);
                    }

                    backoff = TimeSpan.FromSeconds(1);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (TelegramApiException ex) when (ex.IsAuthFatal)
                {
                    _log.Error("telegram_poller", "auth_failed", new Dictionary<string, object?> { ["category"] = "auth", ["code"] = ex.Code });
                    throw;
                }
                catch (TelegramApiException ex) when (ex.IsLoggedOut && loggedOutFatal)
                {
                    throw;
                }
                catch (TelegramApiException ex)
                {
                    TimeSpan wait;
                    if (ex.IsRateLimited && ex.RetryAfterSeconds is > 0 and var sec)
                    {
                        _client.Metrics.RecordRateLimited();
                        wait = TimeSpan.FromSeconds(Math.Min(sec, 300));
                    }
                    else if (ex.IsConflict)
                    {
                        wait = TimeSpan.FromSeconds(30);
                        _log.Error("telegram_poller", "poll_conflict", new Dictionary<string, object?> { ["category"] = "conflict", ["code"] = 409 });
                    }
                    else
                    {
                        wait = backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
                        backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                        _log.Warn("telegram_poller", "poll_failed", new Dictionary<string, object?> { ["category"] = ex.Category, ["code"] = ex.Code });
                    }
                    await _delay(wait, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _client.FatalLoggedOutDetected -= OnFatalLoggedOut;
            watchdogCts.Cancel();
            try { await watchdogTask.ConfigureAwait(false); } catch { }
            await ConfirmFinalOffsetAsync().ConfigureAwait(false);
        }
    }

    public async Task DeliverPendingAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pending = _archive.PeekPendingDispatch();
            if (pending is null) return;

            TelegramNormalizedEvent ev;
            try
            {
                using var doc = JsonDocument.Parse(pending.RawJson);
                ev = TelegramNormalizer.Normalize(doc.RootElement);
            }
            catch (Exception ex)
            {
                _archive.CompletePendingDispatch(pending.UpdateId);
                _archive.QuarantinePoisonUpdate(pending.UpdateId, pending.RawJson, ex);
                continue;
            }

            // >3 分钟积压消息仅保留在归档，不触发路由/模型/回复（jingmei 经验）
            var age = _now().ToUnixTimeMilliseconds() - pending.ReceivedAtMs;
            if (age > (long)_options.StaleMessageExpiry.TotalMilliseconds)
            {
                _archive.CompletePendingDispatch(pending.UpdateId);
                _log.Info("telegram_poller", "stale_skipped", new Dictionary<string, object?> { ["category"] = "stale", ["update_id"] = pending.UpdateId });
                continue;
            }

            var sw = Stopwatch.StartNew();
            _client.Metrics.EnterUpdate();
            try
            {
                await _onDispatch(pending, ev, ct).ConfigureAwait(false);
                _archive.CompletePendingDispatch(pending.UpdateId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 编辑消息处理器失败保留 pending 以便重投（Diana 经验）；不杀掉整个轮询循环
                if (pending.Kind == "edited")
                {
                    _log.Warn("telegram_poller", "edit_dispatch_retry", new Dictionary<string, object?> { ["category"] = "error", ["update_id"] = pending.UpdateId });
                    throw new TelegramApiException(503, "edit dispatch failed; retained for redelivery", kind: TelegramErrorKind.Http);
                }
                _archive.CompletePendingDispatch(pending.UpdateId);
                _log.Error("telegram_poller", "dispatch_failed", new Dictionary<string, object?> { ["category"] = "error", ["update_id"] = pending.UpdateId });
            }
            finally
            {
                sw.Stop();
                _client.Metrics.ExitUpdate();
                _client.Metrics.RecordUpdateDuration(sw.Elapsed);
            }
        }
    }

    private async Task ConfirmFinalOffsetAsync()
    {
        var offset = _archive.GetPollOffset();
        if (offset <= 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _client.GetUpdatesAsync(offset, timeoutSeconds: 0, ct: cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 停机确认失败不影响本地已持久化的 offset
        }
    }

    private async Task RunStallWatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (!_client.Metrics.IsPollFresh)
                {
                    var snap = _client.Metrics.Snapshot();
                    _log.Error("telegram_watchdog", "poll_stalled", new Dictionary<string, object?>
                    {
                        ["category"] = "timeout",
                        ["poll_age_s"] = Math.Round(snap.PollAgeSeconds, 1),
                        ["in_flight"] = snap.InFlight,
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
