using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>派给「手」执行的一次具体任务请求（无独立人格、可多只并行）。</summary>
public sealed record HandTaskRequest(
    string Task,
    string? ModelId = null,
    int? MaxIterations = null);

public sealed record HandTaskResult(
    string HandId,
    string Task,
    bool Success,
    string Output,
    int ToolCallsCount,
    PureUsage? Usage = null,
    string? Error = null);

/// <summary>
/// 「手」（多步工具执行代理）：
/// - 每次派生独立的 PureCSharpAgentEngine，没有人设与台词样例，也不能直接对人类说话；
/// - 可以同时运行多只（受 MaxConcurrentHands 约束）；
/// - 工具中间过程不污染主对话上下文，只把简洁结果交回给 Amadeus 并在日志记一条 hand-result 摘要。
/// </summary>
public sealed class HandRunner : IDisposable
{
    public const string ToolName = "dispatch_hand";
    public const string EventKind = "hand-result";

    private const string NeutralHandSystemPrompt =
        "你是一个没有独立人设的执行代理（手），只负责使用可用工具完成交办的任务，并返回简洁、准确的事实结果。" +
        "不要角色扮演，不要寒暄，不要使用 <say> 标签。";

    private readonly Func<IPureModelClient> _modelClientFactory;
    private readonly Func<IPureToolDispatcher?>? _toolDispatcherFactory;
    private readonly Func<IReadOnlyList<PureToolDefinition>>? _toolDefinitionsProvider;
    private readonly string? _defaultModelId;
    private readonly int _defaultMaxIterations;
    private readonly SemaphoreSlim _concurrencyGate;
    private int _sequence;
    private int _activeCount;

    public HandRunner(
        Func<IPureModelClient> modelClientFactory,
        Func<IPureToolDispatcher?>? toolDispatcherFactory = null,
        Func<IReadOnlyList<PureToolDefinition>>? toolDefinitionsProvider = null,
        string? defaultModelId = null,
        int maxConcurrentHands = 4,
        int defaultMaxIterations = 16)
    {
        _modelClientFactory = modelClientFactory ?? throw new ArgumentNullException(nameof(modelClientFactory));
        _toolDispatcherFactory = toolDispatcherFactory;
        _toolDefinitionsProvider = toolDefinitionsProvider;
        _defaultModelId = defaultModelId;
        _defaultMaxIterations = Math.Max(1, defaultMaxIterations);
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, maxConcurrentHands), Math.Max(1, maxConcurrentHands));
    }

    public int ActiveCount => Volatile.Read(ref _activeCount);

    public async Task<HandTaskResult> RunAsync(
        HandTaskRequest request,
        KernelEventLog? mainLog = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Task))
            throw new ArgumentException("派给手的任务描述不能为空。", nameof(request));

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _activeCount);
        var handId = $"hand-{Interlocked.Increment(ref _sequence)}";
        try
        {
            var dispatcher = _toolDispatcherFactory?.Invoke();
            var model = _modelClientFactory();
            var maxIter = request.MaxIterations is > 0 ? request.MaxIterations.Value : _defaultMaxIterations;
            var engine = new PureCSharpAgentEngine(dispatcher, model, maxIterations: maxIter);

            var defs = _toolDefinitionsProvider?.Invoke()
                ?? (dispatcher is ICapabilityBus bus ? bus.Catalog().Select(d => d.Definition).ToArray() : []);
            var toolNames = defs.Select(d => d.Name).ToArray();

            var turn = await engine.RunTurnAsync(new PureModelRequest(
                [
                    new PureAgentMessage(PureAgentRole.System, NeutralHandSystemPrompt),
                    new PureAgentMessage(PureAgentRole.User, request.Task.Trim()),
                ],
                toolNames,
                request.ModelId ?? _defaultModelId,
                defs.Count > 0 ? defs : null),
                cancellationToken).ConfigureAwait(false);

            var ok = turn.Status == PureAgentTurnStatus.Completed;
            var output = !string.IsNullOrWhiteSpace(turn.Response.Text)
                ? turn.Response.Text.Trim()
                : (turn.Error ?? (ok ? "（任务已完成，无输出）" : "手执行失败。"));
            var result = new HandTaskResult(handId, request.Task.Trim(), ok, output, turn.ToolResults.Count, turn.Usage, turn.Error);

            if (mainLog is not null)
            {
                var payload = JsonSerializer.SerializeToElement(new
                {
                    handId,
                    task = result.Task,
                    success = result.Success,
                    toolCalls = result.ToolCallsCount,
                });
                mainLog.Append(new(EventKind, Detail: $"[手 {handId}] {result.Task} => {result.Output}")
                {
                    Payload = payload,
                    Usage = result.Usage,
                });
            }

            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _activeCount);
            _concurrencyGate.Release();
        }
    }

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "把需要多步工具操作的活派给一只没有独立人设的「手」去执行，并收回简洁结果（可并行派发多只）。",
        """{"type":"object","properties":{"task":{"type":"string","description":"清晰具体的任务说明与期望返回什么结果"},"max_iterations":{"type":"integer","description":"可选：最大工具轮数"}},"required":["task"]}""");

    public Capability CreateCapability(KernelEventLog mainLog) =>
        new(
            new CapabilityDescriptor(ToolDefinition, ToolEffect.Execute)
            {
                // 每只手独立隔离，允许同批并发派发多只手
                CustomClaim = (call, _) => new($"hand:{call.Id}", ResourceAccess.Read),
            },
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object ||
                    !args.TryGetProperty("task", out var tElem) ||
                    tElem.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(tElem.GetString()))
                {
                    return new PureToolResult(call.Id, false, "参数 'task' 必须是非空字符串。");
                }

                int? maxIter = args.TryGetProperty("max_iterations", out var mElem) &&
                               mElem.ValueKind == JsonValueKind.Number && mElem.TryGetInt32(out var parsed) && parsed > 0
                    ? parsed : null;

                var result = await RunAsync(new HandTaskRequest(tElem.GetString()!, MaxIterations: maxIter), mainLog, ct)
                    .ConfigureAwait(false);
                return new PureToolResult(call.Id, result.Success, result.Output);
            });

    public void Dispose() => _concurrencyGate.Dispose();
}
