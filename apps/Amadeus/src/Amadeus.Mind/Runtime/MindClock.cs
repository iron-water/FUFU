using System.Globalization;

namespace Amadeus.Mind;

/// <summary>可替换时钟抽象，生产用系统时间，测试可确定性推进虚拟时间。</summary>
public interface IMindClock
{
    DateTimeOffset Now { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SystemMindClock : IMindClock
{
    public static SystemMindClock Instance { get; } = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);
}

/// <summary>时间只在有意义时出现：隔了够久、跨了一天，或有人隔了很久才开口，才写一行。</summary>
public static class MindTimeFormatter
{
    public static readonly TimeSpan DefaultGapThreshold = MindTuning.Default.TimeMentionGap;

    /// <param name="lastShown">上一次告诉她时间是什么时候；null 表示还没告诉过。</param>
    /// <param name="lastTalk">上一次有人和她说话是什么时候。她自己醒来不算。</param>
    public static string? FormatTimeLine(
        DateTimeOffset now,
        DateTimeOffset? lastShown,
        DateTimeOffset? lastTalk,
        bool someoneSpeaking,
        TimeSpan? gapThreshold = null)
    {
        var threshold = gapThreshold ?? DefaultGapThreshold;
        var longSilence = lastTalk is { } last && now - last >= threshold;
        if (!(someoneSpeaking && longSilence) && lastShown is { } shown && now - shown < threshold && now.Date == shown.ToOffset(now.Offset).Date) return null;
        var line = now.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
        return longSilence
            ? $"{line}，距上次说话 {FormatDuration(now - lastTalk!.Value)}。"
            : line + "。";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
        {
            var days = (int)Math.Floor(duration.TotalDays);
            var hours = duration.Hours;
            return hours > 0 ? $"{days} 天 {hours} 小时" : $"{days} 天";
        }
        if (duration.TotalHours >= 1)
        {
            var hours = (int)Math.Round(duration.TotalHours);
            return $"{hours} 小时";
        }
        var minutes = Math.Max(1, (int)Math.Round(duration.TotalMinutes));
        return $"{minutes} 分钟";
    }
}
