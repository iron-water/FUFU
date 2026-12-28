namespace Amadeus.Telegram;

/// <summary>
/// 入站相册（media_group_id）防抖聚合器（融合 AstrBot + quote-bot + Diana，修复 AstrBot 3 个已知 bug）：
/// - 键绑定 (chatId, mediaGroupId) 且带容量上限（修复全局无界字典）；
/// - 合并 1..N 项的 caption（修复丢弃第 2..N 项配文）；
/// - 任一项含 has_media_spoiler 则整组传递剧透标记；
/// - 优雅停机 FlushAll()，不丢在途相册。
/// </summary>
public sealed class TelegramMediaGroupAggregator : IAsyncDisposable
{
    private const int MaxPendingGroups = 256;

    private readonly TimeSpan _debounce;
    private readonly TimeSpan _maxWait;
    private readonly Func<IReadOnlyList<TelegramNormalizedEvent>, Task> _onBatch;
    private readonly Lock _gate = new();
    private readonly Dictionary<(long ChatId, string GroupId), PendingGroup> _groups = [];
    private bool _disposed;

    private sealed class PendingGroup(DateTimeOffset firstAt)
    {
        public DateTimeOffset FirstAt { get; } = firstAt;
        public List<TelegramNormalizedEvent> Items { get; } = [];
        public CancellationTokenSource? TimerCts { get; set; }
    }

    public TelegramMediaGroupAggregator(
        TimeSpan debounce,
        TimeSpan maxWait,
        Func<IReadOnlyList<TelegramNormalizedEvent>, Task> onBatch)
    {
        _debounce = debounce;
        _maxWait = maxWait;
        _onBatch = onBatch ?? throw new ArgumentNullException(nameof(onBatch));
    }

    /// <summary>非 media_group 消息返回 false 供调用方直通；相册消息入组并异步防抖派发，返回 true。</summary>
    public bool TryEnqueue(TelegramNormalizedEvent ev)
    {
        if (string.IsNullOrEmpty(ev.MediaGroupId)) return false;
        var key = (ev.ChatId, ev.MediaGroupId);
        CancellationTokenSource? oldCts;
        CancellationTokenSource newCts;
        TimeSpan wait;
        List<TelegramNormalizedEvent>? overflow = null;

        lock (_gate)
        {
            if (_disposed) return false;
            if (!_groups.TryGetValue(key, out var group))
            {
                if (_groups.Count >= MaxPendingGroups)
                {
                    var oldestKey = _groups.OrderBy(kv => kv.Value.FirstAt).First().Key;
                    var oldest = _groups[oldestKey];
                    _groups.Remove(oldestKey);
                    oldest.TimerCts?.Cancel();
                    overflow = oldest.Items;
                }
                group = new PendingGroup(DateTimeOffset.UtcNow);
                _groups[key] = group;
            }
            group.Items.Add(ev);
            oldCts = group.TimerCts;
            newCts = new CancellationTokenSource();
            group.TimerCts = newCts;

            var remaining = _maxWait - (DateTimeOffset.UtcNow - group.FirstAt);
            wait = remaining < _debounce ? (remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining) : _debounce;
        }

        oldCts?.Cancel();
        oldCts?.Dispose();
        if (overflow is { Count: > 0 }) _ = DispatchSafeAsync(overflow);

        _ = Task.Run(async () =>
        {
            try
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, newCts.Token).ConfigureAwait(false);
                await FlushOneAsync(key).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
        return true;
    }

    public static TelegramNormalizedEvent MergeGroup(IReadOnlyList<TelegramNormalizedEvent> items)
    {
        if (items.Count == 1) return items[0];
        var ordered = items.OrderBy(x => x.MessageId).ToArray();
        var baseItem = ordered.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Caption ?? x.Text)) ?? ordered[0];
        var extraCaptions = ordered
            .Where(x => !ReferenceEquals(x, baseItem) && !string.IsNullOrWhiteSpace(x.Caption))
            .Select(x => x.Caption!.Trim())
            .ToArray();
        var mergedCaption = extraCaptions.Length == 0
            ? baseItem.Caption
            : string.Join("\n", new[] { baseItem.Caption?.Trim() }.Concat(extraCaptions).Where(s => !string.IsNullOrEmpty(s)));
        var anySpoiler = ordered.Any(x => x.Media?.HasMediaSpoiler == true);
        var media = baseItem.Media is not null && anySpoiler
            ? baseItem.Media with { HasMediaSpoiler = true }
            : baseItem.Media;

        return baseItem with { Caption = mergedCaption, Media = media };
    }

    public async Task FlushAllAsync()
    {
        List<List<TelegramNormalizedEvent>> batches = [];
        lock (_gate)
        {
            foreach (var g in _groups.Values)
            {
                g.TimerCts?.Cancel();
                g.TimerCts?.Dispose();
                if (g.Items.Count > 0) batches.Add(g.Items);
            }
            _groups.Clear();
        }
        foreach (var batch in batches)
            await DispatchSafeAsync(batch).ConfigureAwait(false);
    }

    private async Task FlushOneAsync((long ChatId, string GroupId) key)
    {
        List<TelegramNormalizedEvent>? items = null;
        lock (_gate)
        {
            if (_groups.TryGetValue(key, out var g))
            {
                _groups.Remove(key);
                g.TimerCts?.Dispose();
                items = g.Items;
            }
        }
        if (items is { Count: > 0 })
            await DispatchSafeAsync(items).ConfigureAwait(false);
    }

    private async Task DispatchSafeAsync(List<TelegramNormalizedEvent> items)
    {
        try { await _onBatch(items).ConfigureAwait(false); }
        catch { /* 业务错误由上层日志处理，不崩溃定时器 */ }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await FlushAllAsync().ConfigureAwait(false);
    }
}
