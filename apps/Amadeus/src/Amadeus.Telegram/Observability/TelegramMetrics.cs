namespace Amadeus.Telegram;

/// <summary>
/// O(1) 滑动窗口速率计（源自 quote-bot RateMeter）：固定环形桶 + 访问时惰性清零，无后台定时器与逐事件分配。
/// </summary>
public sealed class TelegramRateMeter
{
    private readonly int[] _buckets;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _gate = new();
    private long _lastSec;

    public TelegramRateMeter(int windowSeconds = 60, Func<DateTimeOffset>? now = null)
    {
        if (windowSeconds is < 1 or > 3600) throw new ArgumentOutOfRangeException(nameof(windowSeconds));
        _buckets = new int[windowSeconds];
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _lastSec = _now().ToUnixTimeSeconds();
    }

    public int WindowSeconds => _buckets.Length;

    public void Tick(int count = 1)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            var sec = _now().ToUnixTimeSeconds();
            RollTo(sec);
            _buckets[(int)((sec % _buckets.Length + _buckets.Length) % _buckets.Length)] += count;
        }
    }

    public double PerSecond()
    {
        lock (_gate)
        {
            RollTo(_now().ToUnixTimeSeconds());
            long total = 0;
            foreach (var b in _buckets) total += b;
            return total / (double)_buckets.Length;
        }
    }

    private void RollTo(long nowSec)
    {
        if (nowSec <= _lastSec) return;
        var elapsed = nowSec - _lastSec;
        if (elapsed >= _buckets.Length)
        {
            Array.Clear(_buckets);
        }
        else
        {
            for (var s = _lastSec + 1; s <= nowSec; s++)
                _buckets[(int)((s % _buckets.Length + _buckets.Length) % _buckets.Length)] = 0;
        }
        _lastSec = nowSec;
    }
}

/// <summary>
/// Telegram 运行指标与 PollWatch（源自 quote-bot）：
/// 联合观察 in_flight 与 poll_age_seconds 可区分“处理队列堵死”与“长轮询本身失联”。
/// </summary>
public sealed class TelegramMetrics
{
    private static readonly double[] DurationBucketsMs = [5, 10, 50, 100, 300, 1000, 3000, 10000];

    private readonly Func<DateTimeOffset> _now;
    private readonly long[] _durationBuckets = new long[DurationBucketsMs.Length + 1];
    private readonly Lock _gate = new();

    private long _updatesRelevant;
    private long _updatesDropped;
    private long _updatesGab;
    private long _pollsWithUpdates;
    private long _pollsEmpty;
    private long _pollsError;
    private long _networkErrors;
    private long _rateLimited;
    private long _inFlight;
    private long _lastPollOkMs;
    private long _lastDeliveryMs;
    private long _lastDryLogMs;
    private long _durationCount;
    private double _durationSumMs;

    public TelegramRateMeter RequestRate { get; }
    public TimeSpan FreshnessWindow { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan DrySpellInterval { get; init; } = TimeSpan.FromMinutes(5);

    public TelegramMetrics(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        RequestRate = new TelegramRateMeter(60, _now);
        var startMs = _now().ToUnixTimeMilliseconds();
        _lastPollOkMs = startMs;
        _lastDeliveryMs = startMs;
    }

    public void RecordRelevant() => Interlocked.Increment(ref _updatesRelevant);
    public void RecordDropped() => Interlocked.Increment(ref _updatesDropped);
    public void RecordGab() => Interlocked.Increment(ref _updatesGab);
    public void RecordNetworkError() => Interlocked.Increment(ref _networkErrors);
    public void RecordRateLimited() => Interlocked.Increment(ref _rateLimited);
    public void EnterUpdate() { Interlocked.Increment(ref _inFlight); RequestRate.Tick(); }
    public void ExitUpdate() => Interlocked.Decrement(ref _inFlight);

    public bool RecordPollSuccess(int updateCount)
    {
        var nowMs = _now().ToUnixTimeMilliseconds();
        Interlocked.Exchange(ref _lastPollOkMs, nowMs);
        if (updateCount > 0)
        {
            Interlocked.Increment(ref _pollsWithUpdates);
            Interlocked.Exchange(ref _lastDeliveryMs, nowMs);
            return false;
        }

        Interlocked.Increment(ref _pollsEmpty);
        var lastDelivery = Interlocked.Read(ref _lastDeliveryMs);
        var lastDryLog = Interlocked.Read(ref _lastDryLogMs);
        if (nowMs - lastDelivery >= (long)DrySpellInterval.TotalMilliseconds &&
            nowMs - lastDryLog >= (long)DrySpellInterval.TotalMilliseconds)
        {
            Interlocked.Exchange(ref _lastDryLogMs, nowMs);
            return true; // 提示可能出现静默掉线的“200 空包”
        }
        return false;
    }

    public void RecordPollError() => Interlocked.Increment(ref _pollsError);

    public void RecordUpdateDuration(TimeSpan elapsed)
    {
        var ms = Math.Max(0, elapsed.TotalMilliseconds);
        lock (_gate)
        {
            _durationCount++;
            _durationSumMs += ms;
            var placed = false;
            for (var i = 0; i < DurationBucketsMs.Length; i++)
            {
                if (ms <= DurationBucketsMs[i])
                {
                    _durationBuckets[i]++;
                    placed = true;
                    break;
                }
            }
            if (!placed) _durationBuckets[^1]++;
        }
    }

    public bool IsPollFresh => PollAge <= FreshnessWindow;

    public TimeSpan PollAge
    {
        get
        {
            var delta = _now().ToUnixTimeMilliseconds() - Interlocked.Read(ref _lastPollOkMs);
            return TimeSpan.FromMilliseconds(Math.Max(0, delta));
        }
    }

    public TelegramMetricsSnapshot Snapshot()
    {
        long count;
        double avg;
        double p95;
        lock (_gate)
        {
            count = _durationCount;
            avg = count > 0 ? _durationSumMs / count : 0;
            p95 = EstimateP95(count);
        }
        return new TelegramMetricsSnapshot(
            UpdatesRelevant: Interlocked.Read(ref _updatesRelevant),
            UpdatesGab: Interlocked.Read(ref _updatesGab),
            UpdatesDropped: Interlocked.Read(ref _updatesDropped),
            PollsWithUpdates: Interlocked.Read(ref _pollsWithUpdates),
            PollsEmpty: Interlocked.Read(ref _pollsEmpty),
            PollsError: Interlocked.Read(ref _pollsError),
            NetworkErrors: Interlocked.Read(ref _networkErrors),
            RateLimited: Interlocked.Read(ref _rateLimited),
            InFlight: Interlocked.Read(ref _inFlight),
            PollAgeSeconds: PollAge.TotalSeconds,
            IsPollFresh: IsPollFresh,
            UpdatesPerSecond: RequestRate.PerSecond(),
            DurationAvgMs: avg,
            DurationP95Ms: p95);
    }

    private double EstimateP95(long total)
    {
        if (total <= 0) return 0;
        var target = total * 0.95;
        long cumulative = 0;
        double prevUpper = 0;
        for (var i = 0; i < DurationBucketsMs.Length; i++)
        {
            var bucketCount = _durationBuckets[i];
            if (cumulative + bucketCount >= target)
            {
                var fraction = bucketCount > 0 ? (target - cumulative) / bucketCount : 0;
                return prevUpper + (DurationBucketsMs[i] - prevUpper) * fraction;
            }
            cumulative += bucketCount;
            prevUpper = DurationBucketsMs[i];
        }
        return DurationBucketsMs[^1];
    }
}

public sealed record TelegramMetricsSnapshot(
    long UpdatesRelevant,
    long UpdatesGab,
    long UpdatesDropped,
    long PollsWithUpdates,
    long PollsEmpty,
    long PollsError,
    long NetworkErrors,
    long RateLimited,
    long InFlight,
    double PollAgeSeconds,
    bool IsPollFresh,
    double UpdatesPerSecond,
    double DurationAvgMs,
    double DurationP95Ms);
