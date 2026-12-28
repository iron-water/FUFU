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

/// <summary>时间戳行格式化器：每次输入/醒来前随输入追加，间隔超过阈值（默认 30 分钟）时一并写出间隔。</summary>
public static class MindTimeFormatter
{
    public static readonly TimeSpan DefaultGapThreshold = TimeSpan.FromMinutes(30);

    public static string FormatInputTimeLine(
        DateTimeOffset now,
        DateTimeOffset? previousTime,
        bool someoneSpeaking,
        TimeSpan? gapThreshold = null)
    {
        var threshold = gapThreshold ?? DefaultGapThreshold;
        var datePart = now.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
        var gap = previousTime is { } prev && now > prev ? now - prev : TimeSpan.Zero;

        if (gap >= threshold)
        {
            var gapText = FormatDuration(gap);
            return someoneSpeaking
                ? $"{datePart}，距上次 {gapText}。"
                : $"{datePart}，距上次 {gapText}。没有人说话。";
        }

        return someoneSpeaking
            ? datePart
            : $"{datePart}。没有人说话。";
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
