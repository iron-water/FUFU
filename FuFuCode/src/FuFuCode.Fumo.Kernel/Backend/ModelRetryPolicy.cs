using System;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 所有原生模型客户端共用的重试规则：只对限流、5xx、传输与明确的上游瞬时流错误重试；
/// 鉴权、参数与内容错误立即失败。退避无随机抖动，便于测试与诊断复现。
/// </summary>
public static class ModelRetryPolicy
{
    public static bool IsRetryable(Exception error) => error switch
    {
        ModelClientException mapped => mapped.IsRetryable ||
                                       mapped.Kind == ModelClientErrorKind.Transport ||
                                       mapped.StatusCode == 408 ||
                                       IsTransientStreamError(mapped),
        _ => false,
    };

    /// <summary>
    /// 网关会把上游断流包装成流内 error 帧（StreamError），而不是 HTTP/传输异常。
    /// 只有明确是连接/上游瞬时故障的文本才重试。
    /// </summary>
    public static bool IsTransientStreamError(ModelClientException error)
    {
        if (error.Kind != ModelClientErrorKind.StreamError) return false;
        var text = string.Join(' ', error.ErrorCode ?? "", error.ErrorBody ?? "", error.Message ?? "");
        return text.Contains("ECONNRESET", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("broke off", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("upstream", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("overloaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("502", StringComparison.Ordinal) ||
               text.Contains("503", StringComparison.Ordinal) ||
               text.Contains("504", StringComparison.Ordinal);
    }

    private static readonly AsyncLocal<Func<TimeSpan, CancellationToken, Task>?> DelayOverride = new();

    /// <summary>
    /// 仅用于测试的异步流局部退避替身；不污染并发用例，返回句柄释放后自动恢复。
    /// </summary>
    public static IDisposable UseDelayOverrideForTesting(Func<TimeSpan, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var previous = DelayOverride.Value;
        DelayOverride.Value = handler;
        return new DelayOverrideScope(previous);
    }

    private sealed class DelayOverrideScope(Func<TimeSpan, CancellationToken, Task>? previous) : IDisposable
    {
        public void Dispose() => DelayOverride.Value = previous;
    }

    /// <summary>计算指数退避时长（500ms、1s、2s、4s、8s… 封顶 30s），若有 HTTP Retry-After 则取较大值（封顶 60s）。</summary>
    public static TimeSpan ComputeDelay(int attempt, Exception? error = null)
    {
        var exponent = Math.Max(0, attempt - 1);
        var backoffMs = Math.Min(30_000, 500 * Math.Pow(2, exponent));
        var delay = TimeSpan.FromMilliseconds(backoffMs);
        if (error is ModelClientException { RetryAfter: { } retryAfter } && retryAfter > delay)
        {
            var cap = TimeSpan.FromSeconds(60);
            delay = retryAfter > cap ? cap : retryAfter;
        }
        return delay;
    }

    /// <summary>退避等待，支持测试替身覆盖。</summary>
    public static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken) =>
        DelayBeforeRetryAsync(attempt, error: null, cancellationToken);

    /// <summary>结合上次错误（含 Retry-After）执行退避等待。</summary>
    public static Task DelayBeforeRetryAsync(int attempt, Exception? error, CancellationToken cancellationToken)
    {
        var delay = ComputeDelay(attempt, error);
        return DelayOverride.Value is { } handler
            ? handler(delay, cancellationToken)
            : Task.Delay(delay, cancellationToken);
    }

    /// <summary>
    /// 包装流式回调并记录“是否已经向调用方交付过可见增量”。
    /// usage 与完成事件不算可见内容：它们不会造成重放重复。
    /// </summary>
    public static ModelStreamCallbacks? TrackDeliveries(ModelStreamCallbacks? callbacks, Action delivered)
    {
        if (callbacks is null) return null;
        return new ModelStreamCallbacks
        {
            OnTextDelta = delta => { delivered(); callbacks.OnTextDelta?.Invoke(delta); },
            OnThinkingDelta = delta => { delivered(); callbacks.OnThinkingDelta?.Invoke(delta); },
            OnToolCallChunk = (id, name, arguments) =>
            {
                delivered();
                callbacks.OnToolCallChunk?.Invoke(id, name, arguments);
            },
            OnToolCallChunkIndexed = (index, id, name, arguments) =>
            {
                delivered();
                callbacks.OnToolCallChunkIndexed?.Invoke(index, id, name, arguments);
            },
            OnWebSearch = search =>
            {
                delivered();
                callbacks.OnWebSearch?.Invoke(search);
            },
            OnUsage = callbacks.OnUsage,
            OnCompleted = callbacks.OnCompleted,
            OnRestart = callbacks.OnRestart,
        };
    }
}
