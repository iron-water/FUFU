namespace FuFuCode.Fui;

/// <summary>
/// Converts pointer overshoot beyond the transcript viewport edge during drag-selection into
/// smooth, time-based auto-scrolling with a gentle slow start and exponential acceleration.
/// </summary>
internal sealed class TranscriptDragAutoScroll
{
    // Slow start right outside the viewport for precise line-by-line targeting, then convex
    // exponential acceleration as the pointer moves deeper toward (or past) the terminal edge.
    internal const double MinLinesPerSecond = 2.5;
    internal const double MaxEdgeLinesPerSecond = 75.0;
    internal const double MaxOvershootCapLinesPerSecond = 120.0;
    internal const double ExponentialSteepness = 4.5;
    internal const double InitialRemainderSeed = 0.65;
    internal const double MaxTickSeconds = 0.25;
    internal const int TickIntervalMs = 16;

    // When only a single terminal row exists outside the viewport (e.g. a 1-row top header),
    // spatial overshoot cannot exceed 1 row; gently ramp with hold duration so long upward
    // drags remain comfortable while still starting slowly.
    internal const double SingleRowHoldStartLinesPerSecond = 3.0;
    internal const double SingleRowHoldMaxLinesPerSecond = 28.0;
    internal const double SingleRowHoldRampSeconds = 2.0;
    internal const double SingleRowHoldSteepness = 2.5;

    private int _direction; // -1 = scroll down (towards newer/bottom), +1 = scroll up (towards older/top), 0 = inactive
    private int _depth;
    private int _availableMargin;
    private double _holdStartMs;
    private double _lastTickMs;
    private double _remainder;

    internal bool IsActive => _direction != 0 && _depth > 0;
    internal int Direction => _direction;
    internal int Depth => _depth;
    internal int AvailableMargin => _availableMargin;

    internal void Reset()
    {
        _direction = 0;
        _depth = 0;
        _availableMargin = 0;
        _holdStartMs = 0;
        _lastTickMs = 0;
        _remainder = 0;
    }

    internal void UpdateOvershoot(int direction, int depth, int availableMargin, double nowMs)
    {
        if (direction == 0 || depth <= 0)
        {
            Reset();
            return;
        }
        var normalizedDir = direction < 0 ? -1 : 1;
        var margin = Math.Max(1, availableMargin);
        if (_direction != normalizedDir)
        {
            _direction = normalizedDir;
            _depth = depth;
            _availableMargin = margin;
            _holdStartMs = nowMs;
            _lastTickMs = nowMs;
            _remainder = InitialRemainderSeed;
            return;
        }
        _depth = depth;
        _availableMargin = margin;
    }

    internal int Step(double nowMs)
    {
        if (!IsActive) return 0;
        var dtSec = (nowMs - _lastTickMs) / 1000.0;
        if (dtSec <= 0) return 0;
        dtSec = Math.Min(dtSec, MaxTickSeconds);
        _lastTickMs = nowMs;

        var holdSec = Math.Max(0.0, (nowMs - _holdStartMs) / 1000.0);
        var speed = ComputeLinesPerSecond(_depth, _availableMargin, holdSec);
        _remainder += speed * dtSec;
        var lines = (int)Math.Floor(_remainder);
        if (lines > 0) _remainder -= lines;
        return lines;
    }

    internal void SyncBoundary(double nowMs)
    {
        _lastTickMs = nowMs;
        _remainder = 0;
    }

    internal static double ComputeLinesPerSecond(int depth, int availableMargin, double holdSeconds = 0.0)
    {
        if (depth <= 0) return 0.0;
        var margin = Math.Max(1, availableMargin);
        if (margin == 1 && depth == 1)
        {
            var t = Math.Clamp(holdSeconds / SingleRowHoldRampSeconds, 0.0, 1.0);
            var norm = (Math.Exp(SingleRowHoldSteepness * t) - 1.0) /
                       (Math.Exp(SingleRowHoldSteepness) - 1.0);
            return SingleRowHoldStartLinesPerSecond +
                   (SingleRowHoldMaxLinesPerSecond - SingleRowHoldStartLinesPerSecond) * norm;
        }

        var effectiveMargin = Math.Max(2, margin);
        var edgeMax = Math.Min(MaxEdgeLinesPerSecond, MinLinesPerSecond + (effectiveMargin - 1) * 20.0);
        var u = (depth - 1.0) / (effectiveMargin - 1.0);
        var denom = Math.Exp(ExponentialSteepness) - 1.0;
        var factor = (Math.Exp(ExponentialSteepness * Math.Min(u, 1.5)) - 1.0) / denom;
        var speed = MinLinesPerSecond + (edgeMax - MinLinesPerSecond) * factor;
        return Math.Min(MaxOvershootCapLinesPerSecond, speed);
    }
}
