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
    string? Error = null,
    bool AuthorizedByOwner = true);

/// <summary>
/// 「手」（多步工具执行代理）：
/// - 每次派生独立的 PureCSharpAgentEngine，没有人设与台词样例，也不能直接对人类说话；
/// - 可以同时运行多只（受 MaxConcurrentHands 约束）；
/// - 派出后立刻返回，她可以继续说话；工具中间过程不进她的上下文，做完只把结果交回。
/// </summary>
public sealed class HandRunner : IDisposable
{
    public const string ToolName = "dispatch_hand";
    public const string EventKind = "hand-result";
    public const string StartedEventKind = "hand-started";

    private const string NeutralHandSystemPrompt =
        "你是一个没有独立人设的执行代理（手），只负责使用可用工具完成交办的任务，并返回简洁、准确的事实结果。" +
        "不要角色扮演，不要寒暄，不要使用 <say> 标签。";

    private readonly Func<IPureModelClient> _modelClientFactory;
    private readonly Func<IPureToolDispatcher?>? _toolDispatcherFactory;
    private readonly Func<IReadOnlyList<PureToolDefinition>>? _toolDefinitionsProvider;
    private readonly string? _defaultModelId;
    private readonly int _defaultMaxIterations;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Task, bool Authorized)> _open = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();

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

    public int ActiveCount { get { lock (_gate) return _open.Count; } }

    public const string RefusedMessage = "这一轮不是他在私聊里说话，手不动。想做就先私下问他。";

    /// <summary>
    /// 派出一只手，立刻返回编号，不等它做完。做完后写一条 hand-result，再经 <paramref name="returned"/> 交回给她。
    /// </summary>
    public string Start(HandTaskRequest request, KernelEventLog log, Action<HandTaskResult> returned, bool authorizedByOwner = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(returned);
        if (string.IsNullOrWhiteSpace(request.Task))
            throw new ArgumentException("派给手的任务描述不能为空。", nameof(request));

        // 编号取自日志序号，重启后也不会重复。
        var handId = $"hand-{log.Append(new(StartedEventKind, Detail: request.Task.Trim())).Sequence}";
        lock (_gate) _open[handId] = (request.Task.Trim(), authorizedByOwner);
        _ = Task.Run(async () =>
        {
            HandTaskResult result;
            try { result = await RunAsync(handId, request, authorizedByOwner, _stop.Token).ConfigureAwait(false); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; } // 正在退出：留作未完成，下次启动时告诉她
            catch (Exception error) { result = new(handId, request.Task.Trim(), false, "没做成：" + error.Message, 0, Error: error.Message, AuthorizedByOwner: authorizedByOwner); }
            Finish(log, result);
            returned(result);
        });
        return handId;
    }

    /// <summary>重启前派出、没有做完的手：如实记为没做成，返回给她。</summary>
    internal IReadOnlyList<HandTaskResult> AbandonOpen(KernelEventLog log)
    {
        OpenHand[] open;
        lock (_gate) open = [.. _open.Select(h => new OpenHand(h.Key, h.Value.Task, h.Value.Authorized))];
        return open.Select(h =>
        {
            var result = new HandTaskResult(h.Id, h.Task, false, "程序中途重启，这件事没做完。", 0, Error: "restarted", AuthorizedByOwner: h.Authorized);
            Finish(log, result);
            return result;
        }).ToArray();
    }

    internal IReadOnlyList<OpenHand> Open { get { lock (_gate) return [.. _open.Select(h => new OpenHand(h.Key, h.Value.Task, h.Value.Authorized))]; } }

    internal void Restore(IEnumerable<OpenHand> open)
    {
        lock (_gate) foreach (var hand in open) _open[hand.Id] = (hand.Task, hand.Authorized);
    }

    internal void Replay(KernelEvent e)
    {
        lock (_gate)
        {
            if (e.Kind == StartedEventKind) _open[$"hand-{e.Sequence}"] = (e.Detail ?? string.Empty, true);
            else if (e.Kind == EventKind && e.Payload is { ValueKind: JsonValueKind.Object } payload &&
                     payload.TryGetProperty("handId", out var id) && id.GetString() is { } handId) _open.Remove(handId);
        }
    }

    private void Finish(KernelEventLog log, HandTaskResult result)
    {
        lock (_gate) _open.Remove(result.HandId);
        log.Append(new(EventKind, Detail: $"[手 {result.HandId}] {result.Task} => {result.Output}")
        {
            Payload = JsonSerializer.SerializeToElement(new
            {
                handId = result.HandId,
                task = result.Task,
                success = result.Success,
                toolCalls = result.ToolCallsCount,
                authorizedByOwner = result.AuthorizedByOwner,
            }),
            Usage = result.Usage,
        });
    }

    private async Task<HandTaskResult> RunAsync(string handId, HandTaskRequest request, bool authorizedByOwner, CancellationToken cancellationToken)
    {
        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dispatcher = _toolDispatcherFactory?.Invoke();
            var maxIter = request.MaxIterations is > 0 ? request.MaxIterations.Value : _defaultMaxIterations;
            var engine = new PureCSharpAgentEngine(dispatcher, _modelClientFactory(), maxIterations: maxIter);
            var defs = _toolDefinitionsProvider?.Invoke()
                ?? (dispatcher is ICapabilityBus bus ? bus.Catalog().Select(d => d.Definition).ToArray() : []);

            var turn = await engine.RunTurnAsync(new PureModelRequest(
                [
                    new PureAgentMessage(PureAgentRole.System, NeutralHandSystemPrompt),
                    new PureAgentMessage(PureAgentRole.User, request.Task.Trim()),
                ],
                defs.Select(d => d.Name).ToArray(),
                request.ModelId ?? _defaultModelId,
                defs.Count > 0 ? defs : null),
                cancellationToken).ConfigureAwait(false);

            var ok = turn.Status == PureAgentTurnStatus.Completed;
            var output = !string.IsNullOrWhiteSpace(turn.Response.Text)
                ? turn.Response.Text.Trim()
                : (turn.Error ?? (ok ? "（任务已完成，无输出）" : "手执行失败。"));
            return new HandTaskResult(handId, request.Task.Trim(), ok, output, turn.ToolResults.Count, turn.Usage, turn.Error, AuthorizedByOwner: authorizedByOwner);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "把要多步才能做完的活派给一只「手」。派出后立刻返回，它在后台做，做完会来告诉你；可以同时派好几只。",
        """{"type":"object","properties":{"task":{"type":"string","description":"清晰具体的任务说明与期望返回什么结果"},"max_iterations":{"type":"integer","description":"可选：最大工具轮数"}},"required":["task"]}""");

    public Capability CreateCapability(
        KernelEventLog log,
        Action<HandTaskResult> returned,
        Func<bool>? canDispatch = null,
        Func<bool>? isAuthorizedByOwner = null,
        Func<string>? refusalMessageProvider = null) =>
        new(
            new CapabilityDescriptor(ToolDefinition, ToolEffect.Execute)
            {
                // 每只手独立隔离，允许同批并发派发多只手
                CustomClaim = (call, _) => new($"hand:{call.Id}", ResourceAccess.Read),
            },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                // 工具清单保持不变（保护前缀缓存），只按当前场合与策略判定是否放行
                if (canDispatch is not null && !canDispatch())
                {
                    var reason = refusalMessageProvider?.Invoke();
                    return Task.FromResult(new PureToolResult(
                        call.Id,
                        false,
                        string.IsNullOrWhiteSpace(reason) ? RefusedMessage : reason));
                }

                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object ||
                    !args.TryGetProperty("task", out var tElem) ||
                    tElem.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(tElem.GetString()))
                {
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数 'task' 必须是非空字符串。"));
                }

                int? maxIter = args.TryGetProperty("max_iterations", out var mElem) &&
                               mElem.ValueKind == JsonValueKind.Number && mElem.TryGetInt32(out var parsed) && parsed > 0
                    ? parsed : null;

                var authorized = isAuthorizedByOwner?.Invoke() ?? true;
                var handId = Start(new HandTaskRequest(tElem.GetString()!, MaxIterations: maxIter), log, returned, authorizedByOwner: authorized);
                return Task.FromResult(new PureToolResult(call.Id, true, $"已派出 {handId}，做完会来告诉你。"));
            });

    public void Dispose() => _stop.Cancel();
}
