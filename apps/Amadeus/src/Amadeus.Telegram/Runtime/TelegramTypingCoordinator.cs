namespace Amadeus.Telegram;

/// <summary>
/// 按 (chatId, threadId) 隔离的 typing / upload_* 状态协调器（融合 01/02/04/06/07）：
/// - 立即发送一次，随后每 4s 续期（Telegram 最多维持 ~5s），硬上限 60s 防泄漏；
/// - 仅真实话题消息才附带 message_thread_id；
/// - 遵守 429 retry_after 冷却；纯装饰性质，失败只记日志绝不打断回复；
/// - 在正式发消息前主动 Stop。
/// </summary>
public sealed class TelegramTypingCoordinator : IDisposable
{
    private readonly TelegramBotClient _client;
    private readonly TelegramOptions _options;
    private readonly TelegramLog _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<(long ChatId, long ThreadId), CancellationTokenSource> _active = [];
    private bool _disposed;

    public TelegramTypingCoordinator(TelegramBotClient client, TelegramOptions options, TelegramLog? log = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = log ?? new TelegramLog();
    }

    public void Start(long chatId, long? threadId = null, bool isTopicMessage = false, string action = "typing")
    {
        var key = (chatId, isTopicMessage && threadId is > 0 and var tid ? tid : 0L);
        CancellationTokenSource? old;
        CancellationTokenSource next;
        lock (_gate)
        {
            if (_disposed) return;
            _active.TryGetValue(key, out old);
            next = new CancellationTokenSource();
            _active[key] = next;
        }
        old?.Cancel();
        old?.Dispose();

        _ = Task.Run(async () =>
        {
            var refresh = _options.TypingRefreshInterval;
            var maxDeadline = DateTimeOffset.UtcNow + _options.TypingMaxDuration - refresh;
            try
            {
                while (!next.IsCancellationRequested)
                {
                    var wait = refresh;
                    try
                    {
                        await _client.SendChatActionAsync(chatId, action, threadId, isTopicMessage, next.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (next.IsCancellationRequested) { break; }
                    catch (TelegramApiException ex)
                    {
                        _log.Warn("telegram_typing", "failed", new Dictionary<string, object?> { ["category"] = ex.Category, ["code"] = ex.Code });
                        if (ex.IsPermanentSendError || ex.IsAuthFatal) break;
                        if (ex.IsRateLimited && ex.RetryAfterSeconds is > 0 and var sec)
                            wait = TimeSpan.FromSeconds(Math.Min(sec, 60));
                    }

                    if (DateTimeOffset.UtcNow >= maxDeadline) break;
                    await Task.Delay(wait, next.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_gate)
                {
                    if (_active.TryGetValue(key, out var cur) && ReferenceEquals(cur, next))
                        _active.Remove(key);
                }
                next.Dispose();
            }
        });
    }

    public void Stop(long chatId, long? threadId = null, bool isTopicMessage = false)
    {
        var key = (chatId, isTopicMessage && threadId is > 0 and var tid ? tid : 0L);
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_active.Remove(key, out cts)) return;
        }
        cts.Cancel();
    }

    public void StopAll()
    {
        CancellationTokenSource[] all;
        lock (_gate)
        {
            all = [.. _active.Values];
            _active.Clear();
        }
        foreach (var cts in all) cts.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopAll();
    }
}
