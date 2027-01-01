using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Fumo.Kernel.Inference;

/// <summary>无状态子推理的只读输入视图；绝不继承父会话历史，可附带内容摘要供追踪与缓存对齐。</summary>
public sealed record InferenceView(string Label, string Content, string? ContentSha256 = null)
{
    public string ResolveDigest()
    {
        if (!string.IsNullOrWhiteSpace(ContentSha256)) return ContentSha256;
        var bytes = Encoding.UTF8.GetBytes(Content ?? string.Empty);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

/// <summary>递归/并发子推理共享预算规格（零外部依赖，线程安全）。</summary>
public sealed record InferenceBudgetSpec(
    int MaxCalls = 8,
    long MaxBillableTokens = 80_000,
    int MaxDepth = 2,
    long MaxOutputTranche = 16_000,
    int MaxViewBytes = 4 * 1024 * 1024)
{
    public InferenceBudgetSpec Validate()
    {
        if (MaxCalls < 1) throw new ArgumentOutOfRangeException(nameof(MaxCalls), "MaxCalls 必须大于等于 1。");
        if (MaxBillableTokens < 1) throw new ArgumentOutOfRangeException(nameof(MaxBillableTokens), "MaxBillableTokens 必须大于等于 1。");
        if (MaxDepth < 0) throw new ArgumentOutOfRangeException(nameof(MaxDepth), "MaxDepth 不能为负数。");
        if (MaxOutputTranche < 1) throw new ArgumentOutOfRangeException(nameof(MaxOutputTranche), "MaxOutputTranche 必须大于等于 1。");
        if (MaxViewBytes < 1024) throw new ArgumentOutOfRangeException(nameof(MaxViewBytes), "MaxViewBytes 不能小于 1024。");
        return this;
    }
}

/// <summary>单次子推理在预算池中取得的原子预留凭证。</summary>
public readonly record struct InferenceReservation(
    long ReservedTokens,
    int Depth,
    bool Admitted,
    string? DenialReason = null);

/// <summary>
/// 整棵递归/并发子推理树共享的线程安全预算账本：
/// 1) 临界区内原子预留 1 次调用与单次输出分片（默认最多占剩余池 1/4 且封顶 MaxOutputTranche），防止并发兄弟帧超卖；
/// 2) 结算时对 Prompt Cache 命中的输入 Token 免计费（仅扣新增未命中输入 + 输出 Token）；
/// 3) 失败或无用量回报时全额退还输出预留分片，保留已消耗的调用次数计数。
/// </summary>
public sealed class InferenceBudget
{
    private readonly Lock _gate = new();
    private int _callsUsed;
    private long _tokensUsed;
    private long _tokensReserved;

    public InferenceBudgetSpec Spec { get; }

    public InferenceBudget(InferenceBudgetSpec? spec = null)
    {
        Spec = (spec ?? new InferenceBudgetSpec()).Validate();
    }

    public int CallsUsed { get { lock (_gate) return _callsUsed; } }
    public long TokensUsed { get { lock (_gate) return _tokensUsed; } }
    public long TokensReserved { get { lock (_gate) return _tokensReserved; } }
    public int RemainingCalls { get { lock (_gate) return Math.Max(0, Spec.MaxCalls - _callsUsed); } }
    public long RemainingTokens { get { lock (_gate) return Math.Max(0, Spec.MaxBillableTokens - _tokensUsed - _tokensReserved); } }

    public InferenceReservation TryReserve(int depth, long estimatedInputTokens)
    {
        if (depth < 0) return new(0, depth, false, "depth-limit");
        var inputEstimate = Math.Max(0, estimatedInputTokens);
        lock (_gate)
        {
            if (depth > Spec.MaxDepth)
                return new(0, depth, false, "depth-limit");
            if (_callsUsed >= Spec.MaxCalls)
                return new(0, depth, false, "call-limit");

            var remaining = Spec.MaxBillableTokens - _tokensUsed - _tokensReserved;
            if (remaining <= 0 || remaining <= inputEstimate)
                return new(0, depth, false, "token-limit");

            var headroom = remaining - inputEstimate;
            var quarter = headroom / 4;
            var tranche = Math.Min(Math.Max(quarter, Math.Min(1024L, headroom)), Spec.MaxOutputTranche);
            var reserve = Math.Min(remaining, inputEstimate + tranche);

            _callsUsed++;
            _tokensReserved += reserve;
            return new(reserve, depth, true, null);
        }
    }

    public long Settle(InferenceReservation reservation, PureUsage? usage)
    {
        if (!reservation.Admitted) return 0;
        var billable = ComputeBillableTokens(usage);
        lock (_gate)
        {
            _tokensReserved = Math.Max(0, _tokensReserved - reservation.ReservedTokens);
            _tokensUsed += billable;
        }
        return billable;
    }

    public void RefundReservation(InferenceReservation reservation)
    {
        if (!reservation.Admitted) return;
        lock (_gate)
        {
            _tokensReserved = Math.Max(0, _tokensReserved - reservation.ReservedTokens);
        }
    }

    public static long ComputeBillableTokens(PureUsage? usage)
    {
        if (usage is null || usage.IsEmpty) return 0;
        var cacheRead = Math.Max(0, usage.CacheReadTokens ?? 0);
        if (usage.InputTokens is { } input || usage.OutputTokens is { } output)
        {
            var uncachedInput = Math.Max(0, Math.Max(0, usage.InputTokens ?? 0) - cacheRead);
            var outTokens = Math.Max(0, usage.OutputTokens ?? 0);
            return uncachedInput + outTokens;
        }
        return Math.Max(0, Math.Max(0, usage.TotalTokens ?? 0) - cacheRead);
    }
}

/// <summary>单次无状态子推理请求（不触碰主会话历史与工具注册表）。</summary>
public sealed record StatelessInferenceRequest(
    string Task,
    IReadOnlyList<InferenceView>? Views = null,
    string? OutputJsonSchema = null,
    string? SystemPrompt = null,
    string? ModelId = null,
    string? ReasoningEffort = null,
    int Depth = 0,
    InferenceBudget? Budget = null,
    double? Temperature = null,
    int MaxSchemaRepairAttempts = 1);

/// <summary>单次无状态子推理结果；耗尽或校验失败时保留可审计的部分输出与 TraceId。</summary>
public sealed record StatelessInferenceResult(
    bool Success,
    string? Text,
    PureUsage? Usage,
    string? FinishReason = null,
    string? Error = null,
    bool BudgetExhausted = false,
    string? ExhaustedDimension = null,
    string? TraceId = null,
    int Attempts = 1,
    IReadOnlyList<string>? PartialOutputs = null);

/// <summary>
/// 内核暴露给扩展（如 RLM）与动态脚本的极薄无状态推理契约：
/// 复走当前会话的模型协议、取消令牌、子路由降档与用量记账，绝不污染主会话对话流。
/// </summary>
public interface IStatelessInference
{
    Task<StatelessInferenceResult> InferAsync(
        StatelessInferenceRequest request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StatelessInferenceResult>> MapAsync(
        IReadOnlyList<StatelessInferenceRequest> requests,
        int maxConcurrency = 4,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 按 <see cref="CapabilityBus.CurrentAgentId"/> 将宿主共享 <see cref="IStatelessInference"/> 精准路由到调用方会话，
/// 保证多会话/多 Labmem 成员并发执行扩展时零串话、零内存泄漏。
/// </summary>
public sealed class SessionRoutedStatelessInference : IStatelessInference
{
    private readonly ConcurrentDictionary<string, IStatelessInference> _sessions = new(StringComparer.Ordinal);
    private readonly Func<string?> _currentAgentIdProvider;

    public SessionRoutedStatelessInference(Func<string?>? currentAgentIdProvider = null)
    {
        _currentAgentIdProvider = currentAgentIdProvider ?? (() => CapabilityBus.CurrentAgentId);
    }

    public IDisposable Register(string sessionOrAgentId, IStatelessInference inference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionOrAgentId);
        ArgumentNullException.ThrowIfNull(inference);
        _sessions[sessionOrAgentId] = inference;
        return new Registration(this, sessionOrAgentId, inference);
    }

    public Task<StatelessInferenceResult> InferAsync(
        StatelessInferenceRequest request,
        CancellationToken cancellationToken = default) =>
        ResolveCurrent().InferAsync(request, cancellationToken);

    public Task<IReadOnlyList<StatelessInferenceResult>> MapAsync(
        IReadOnlyList<StatelessInferenceRequest> requests,
        int maxConcurrency = 4,
        CancellationToken cancellationToken = default) =>
        ResolveCurrent().MapAsync(requests, maxConcurrency, cancellationToken);

    private IStatelessInference ResolveCurrent()
    {
        var agentId = _currentAgentIdProvider();
        if (!string.IsNullOrWhiteSpace(agentId) && _sessions.TryGetValue(agentId, out var bound))
            return bound;
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(agentId)
                ? "当前异步上下文没有活跃的会话标识，无法路由无状态推理请求。"
                : $"未找到会话 '{agentId}' 注册的无状态推理通道。");
    }

    private sealed class Registration(
        SessionRoutedStatelessInference owner,
        string key,
        IStatelessInference instance) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner._sessions.TryRemove(new KeyValuePair<string, IStatelessInference>(key, instance));
        }
    }
}
