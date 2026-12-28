using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>闹钟间隔的 Bounded 范围锁边界（由人类设定，模型只能在上下限内自调）。</summary>
public sealed record AlarmBounds(TimeSpan Minimum, TimeSpan Maximum, TimeSpan DefaultInterval)
{
    public static AlarmBounds Default { get; } = new(
        Minimum: TimeSpan.FromMinutes(2),
        Maximum: TimeSpan.FromHours(4),
        DefaultInterval: TimeSpan.FromMinutes(10));

    public void Validate()
    {
        if (Minimum <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Minimum), "闹钟最小间隔必须大于 0。");
        if (Maximum < Minimum)
            throw new ArgumentOutOfRangeException(nameof(Maximum), "闹钟最大间隔不能小于最小间隔。");
        if (DefaultInterval < Minimum || DefaultInterval > Maximum)
            throw new ArgumentOutOfRangeException(nameof(DefaultInterval), "默认闹钟间隔必须落在最小与最大边界之间。");
    }

    public PermissionLockRecord ToLockRecord(DateTimeOffset? at = null)
    {
        Validate();
        var bound = JsonSerializer.SerializeToElement(new
        {
            minimum = Math.Round(Minimum.TotalMinutes, 2),
            maximum = Math.Round(Maximum.TotalMinutes, 2),
        });
        return new PermissionLockRecord(PermissionLockState.Bounded, bound, Layer: "host", SetBy: "human", At: at);
    }
}

/// <summary>管理独处闹钟间隔，使用 FUMO Bounded 权限锁模型校验上下限，并将修改记录到事件日志。</summary>
public sealed class AlarmController
{
    public const string ToolName = "set_alarm";
    public const string EventKind = "alarm-updated";
    public const string PolicyKey = "amadeus.alarm.interval_minutes";

    private readonly Lock _gate = new();
    private TimeSpan _currentInterval;
    private readonly AlarmBounds _bounds;
    private readonly PermissionLockRecord _lockRecord;

    public AlarmController(AlarmBounds? bounds = null, DateTimeOffset? initializedAt = null)
    {
        _bounds = bounds ?? AlarmBounds.Default;
        _bounds.Validate();
        _currentInterval = _bounds.DefaultInterval;
        _lockRecord = _bounds.ToLockRecord(initializedAt);
    }

    public AlarmBounds Bounds => _bounds;
    public PermissionLockRecord LockRecord => _lockRecord;

    public TimeSpan CurrentInterval
    {
        get { lock (_gate) return _currentInterval; }
    }

    /// <summary>从事件日志重放最近一次有效的闹钟设定，并受当前宿主边界约束。</summary>
    public void RestoreFromLog(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        double? lastMinutes = null;
        foreach (var e in log.Read())
        {
            if (e.Kind != EventKind || e.Payload is not { ValueKind: JsonValueKind.Object } payload) continue;
            if (payload.TryGetProperty("minutes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out var val))
                lastMinutes = val;
        }
        if (lastMinutes is { } minutes)
        {
            var clamped = TimeSpan.FromMinutes(Math.Clamp(minutes, _bounds.Minimum.TotalMinutes, _bounds.Maximum.TotalMinutes));
            lock (_gate) _currentInterval = clamped;
        }
    }

    public bool TrySetIntervalByModel(TimeSpan requested, KernelEventLog log, out string message, string? reason = null)
    {
        if (requested < _bounds.Minimum || requested > _bounds.Maximum)
        {
            message = $"闹钟间隔 {requested.TotalMinutes:0.##} 分钟超出允许范围（受 Bounded 锁限制：{_bounds.Minimum.TotalMinutes:0.##}–{_bounds.Maximum.TotalMinutes:0.##} 分钟）。";
            return false;
        }

        lock (_gate) _currentInterval = requested;
        var payload = JsonSerializer.SerializeToElement(new
        {
            key = PolicyKey,
            minutes = Math.Round(requested.TotalMinutes, 2),
            reason,
            bound = _lockRecord.Bound,
        });
        log.Append(new(EventKind, Detail: $"闹钟调整为 {requested.TotalMinutes:0.##} 分钟") { Payload = payload });
        message = $"下次独处闹钟已设为 {requested.TotalMinutes:0.##} 分钟后。";
        return true;
    }

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "调整没人找你说话时下次独处醒来的闹钟间隔（分钟），受宿主 Bounded 锁上下限约束。",
        """{"type":"object","properties":{"minutes":{"type":"number","description":"下次醒来间隔（分钟）"},"reason":{"type":"string","description":"可选：调整原因"}},"required":["minutes"]}""");

    public Capability CreateCapability(KernelEventLog log) =>
        new(
            new CapabilityDescriptor(ToolDefinition, ToolEffect.Session),
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object ||
                    !args.TryGetProperty("minutes", out var mElem) ||
                    mElem.ValueKind != JsonValueKind.Number ||
                    !mElem.TryGetDouble(out var minutes) ||
                    !double.IsFinite(minutes) ||
                    minutes <= 0)
                {
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数 'minutes' 必须是正数。"));
                }

                var reason = args.TryGetProperty("reason", out var rElem) && rElem.ValueKind == JsonValueKind.String
                    ? rElem.GetString()
                    : null;
                var ok = TrySetIntervalByModel(TimeSpan.FromMinutes(minutes), log, out var msg, reason);
                return Task.FromResult(new PureToolResult(call.Id, ok, msg));
            });
}
