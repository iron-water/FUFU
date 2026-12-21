using System;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 所有原生模型客户端共用的重试规则：只对限流、5xx、传输与明确的上游瞬时流错误重试；
/// 鉴权、参数与内容错误立即失败。<see cref="ComputeDelay"/> 保持确定性便于测试与诊断复现；
/// 真实限流等待在 <see cref="DelayBeforeRetryAsync"/> 中加入小幅正向抖动以打散多代理惊群。
/// </summary>
public static class ModelRetryPolicy
{
    /// <summary>判断错误是否属于周期配额/余额/套餐额度耗尽（即使返回 HTTP 429 也不应短窗高频空转重试）。</summary>
    public static bool IsQuotaOrAllowanceExhausted(Exception? error) => error switch
    {
        ModelClientException mapped =>
            ModelClientErrorMapper.IsQuotaOrAllowanceExhaustedText(mapped.ErrorCode) ||
            ModelClientErrorMapper.IsQuotaOrAllowanceExhaustedText(mapped.Message) ||
            ModelClientErrorMapper.IsQuotaOrAllowanceExhaustedText(mapped.ErrorBody),
        _ => false,
    };

    public static bool IsRetryable(Exception error) => error switch
    {
        ModelClientException mapped when IsQuotaOrAllowanceExhausted(mapped) => false,
        ModelClientException mapped => mapped.IsRetryable ||
                                       mapped.Kind == ModelClientErrorKind.Transport ||
                                       mapped.StatusCode == 408 ||
                                       IsTransientStreamError(mapped),
        _ => false,
    };

    /// <summary>判断错误是否属于限流（HTTP 429 或流内包装的 429 / Cloudflare 1015 限流）。</summary>
    public static bool IsRateLimited(Exception? error) => error switch
    {
        ModelClientException { Kind: ModelClientErrorKind.RateLimited } => true,
        ModelClientException { StatusCode: 429 } => true,
        ModelClientException { Kind: ModelClientErrorKind.StreamError } mapped =>
            ModelClientErrorMapper.IsRateLimitText(mapped.ErrorCode) ||
            ModelClientErrorMapper.IsRateLimitText(mapped.Message) ||
            ModelClientErrorMapper.IsRateLimitText(mapped.ErrorBody),
        _ => false,
    };

    /// <summary>
    /// 网关会把上游断流或限流包装成流内 error 帧（StreamError），而不是 HTTP/传输异常。
    /// 只有明确是连接/限流/上游瞬时故障的文本才重试。
    /// </summary>
    public static bool IsTransientStreamError(ModelClientException error)
    {
        if (error.Kind != ModelClientErrorKind.StreamError) return false;
        var text = string.Join(' ', error.ErrorCode ?? "", error.ErrorBody ?? "", error.Message ?? "");
        return ModelClientErrorMapper.IsRateLimitText(text) ||
               text.Contains("ECONNRESET", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("broke off", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("reset by peer", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unexpected eof", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("upstream", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("overloaded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("service unavailable", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("bad gateway", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("gateway timeout", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("internal server error", StringComparison.OrdinalIgnoreCase) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 408) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 500) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 502) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 503) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 504) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 520) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 521) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 522) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 523) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 524) ||
               ModelClientErrorMapper.ContainsStatusCode(text, 529);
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

    /// <summary>判断错误是否属于上游 5xx / 代理断连 / 传输层或流内瞬时断流（不含 HTTP 408 与 429）。</summary>
    public static bool IsUpstreamOrTransportTransient(Exception? error) => error switch
    {
        ModelClientException { Kind: ModelClientErrorKind.ServerError or ModelClientErrorKind.Transport } => true,
        ModelClientException { Kind: ModelClientErrorKind.StreamError } mapped =>
            !IsRateLimited(mapped) && IsTransientStreamError(mapped),
        _ => false,
    };

    /// <summary>单次模型调用自动重试的默认累计墙钟上限：快速 429/502 走完 5 次退避仅需约 2 分钟；上游卡队列 5–7 分钟时最多自动重试一次后交回协调器切渠道。</summary>
    public static readonly TimeSpan DefaultMaxRetryWindow = TimeSpan.FromMinutes(10);

    /// <summary>判断累计耗时加上下一次退避是否仍在重试时间窗内；<paramref name="maxWindow"/> 为 null 或非正值表示不设上限。</summary>
    public static bool HasRetryBudget(TimeSpan elapsed, TimeSpan nextDelay, TimeSpan? maxWindow)
    {
        if (maxWindow is not { } cap || cap <= TimeSpan.Zero) return true;
        return elapsed + nextDelay <= cap;
    }

    /// <summary>
    /// 计算指数退避时长：
    /// - 限流错误（429 / Cloudflare 1015）：3s、8s、20s、40s、60s（5 次重试跨度 131s，覆盖 60s 限流窗）；
    /// - 上游 5xx / 代理 TCP 重置 / 传输断流：2s、5s、12s、25s、45s（5 次重试跨度 89s，覆盖代理切换与网关抖动）；
    /// - 其余可重试故障（含 HTTP 408）：500ms、1s、2s、4s、8s…（封顶 30s）；
    /// 若上游提供 HTTP Retry-After 则取较大值（封顶 60s）。
    /// </summary>
    public static TimeSpan ComputeDelay(int attempt, Exception? error = null)
    {
        TimeSpan delay;
        if (IsRateLimited(error))
        {
            delay = attempt switch
            {
                <= 1 => TimeSpan.FromSeconds(3),
                2 => TimeSpan.FromSeconds(8),
                3 => TimeSpan.FromSeconds(20),
                4 => TimeSpan.FromSeconds(40),
                _ => TimeSpan.FromSeconds(60),
            };
        }
        else if (IsUpstreamOrTransportTransient(error))
        {
            delay = attempt switch
            {
                <= 1 => TimeSpan.FromSeconds(2),
                2 => TimeSpan.FromSeconds(5),
                3 => TimeSpan.FromSeconds(12),
                4 => TimeSpan.FromSeconds(25),
                _ => TimeSpan.FromSeconds(45),
            };
        }
        else
        {
            var exponent = Math.Max(0, attempt - 1);
            var backoffMs = Math.Min(30_000, 500 * Math.Pow(2, exponent));
            delay = TimeSpan.FromMilliseconds(backoffMs);
        }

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

    /// <summary>结合上次错误（含 Retry-After 与惊群抖动）执行退避等待。</summary>
    public static Task DelayBeforeRetryAsync(int attempt, Exception? error, CancellationToken cancellationToken)
    {
        var delay = ComputeDelay(attempt, error);
        if (DelayOverride.Value is { } handler)
            return handler(delay, cancellationToken);
        if (IsRateLimited(error))
            delay = ApplyJitter(delay, 0.25);
        else if (IsUpstreamOrTransportTransient(error))
            delay = ApplyJitter(delay, 0.20);
        return Task.Delay(delay, cancellationToken);
    }

    private static TimeSpan ApplyJitter(TimeSpan delay, double spread)
    {
        // 多代理共享渠道/代理端口撞限流或断连时加入正向抖动（上限 60s），避免同时重放形成惊群。
        var cap = TimeSpan.FromSeconds(60);
        if (delay >= cap) return cap;
        var jitteredMs = delay.TotalMilliseconds * (1.0 + spread * Random.Shared.NextDouble());
        return TimeSpan.FromMilliseconds(Math.Min(cap.TotalMilliseconds, jitteredMs));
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
            OnRetry = callbacks.OnRetry,
        };
    }
}
