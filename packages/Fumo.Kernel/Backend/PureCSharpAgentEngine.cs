using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;


using Fumo.Kernel.Diagnostics;
using Fumo.Kernel.Inference;

namespace Fumo.Kernel;

/// <summary>纯 C# 模型客户端契约。</summary>
public interface IPureModelClient
{
    Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 纯 C# 原生 Agent 执行引擎实现（NATIVE-CS）：
/// 全程托管运行，零外部 Python/Node.js/RPC 进程依赖。
/// 由 NativeAgentLoop 状态机驱动多轮工具循环、结果回填与上下文维护。
/// 同一时刻只允许一个回合运行；历史通过回合级工作副本合并，读取方不会看到半写状态。
/// </summary>
public sealed partial class PureCSharpAgentEngine : IObservablePureCSharpAgentEngine
{
    private readonly IPureToolDispatcher? _toolDispatcher;
    public IPureToolDispatcher? ToolDispatcher => _toolDispatcher;

    private volatile PermissionMode _mode = PermissionMode.Default;
    public PermissionMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            ResolvePrimitives()?.Mode = value;
        }
    }

    /// <summary>执行变更类工具前的人工审批门；null 表示不审批。</summary>
    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; set; }

    /// <summary>宿主可撤回的本地队列在安全点交付入站事件。已持久投递的消息直接走 Events.DeliverInbound。</summary>
    public Func<KernelInbound?>? PollInbound { get; set; }

    /// <summary>等待实时插话信号；用于在长命令运行期间立即将命令转入后台并响应用户插话。</summary>
    public Func<CancellationToken, Task>? WaitForSteeringAsync { get; set; }

    /// <summary>为可转入后台的工具调用提供独立于单回合释放的取消令牌。</summary>
    public Func<PureToolCall, CancellationToken>? ToolCancellationProvider { get; set; }

    /// <summary>挂起后通知宿主跟踪任务与取消生命周期；任务在 resumed 落盘后完成，宿主不再补写结果消息。</summary>
    public Action<PureToolCall, Task<PureToolResult>>? OnToolSuspendedToBackground { get; set; }

    /// <summary>
    /// 按模型判断能否接收图片：false 时发送层把历史里的图片换成文字说明（工具照常读取、事件日志照常保存原图），
    /// null 表示未知，照常发送。
    /// </summary>
    public Func<string?, bool?>? ImageInput { get; set; }

    private IPureModelClient _modelClient;
    private readonly NativeAgentLoop _loop;
    public KernelScheduler Scheduler { get; } = new();
    /// <summary>回合级活协程恢复管理器：承载原地冻结的 Recoverable 工具异步状态机。</summary>
    public ToolRecoveryManager Recovery { get; } = new();
    // 当前代的可丢弃视图；持久真源只有 Events。回合闸门只允许一个渲染写者。
    private readonly List<PureAgentMessage> _history = [];
    private readonly ContextRenderer _renderer = new();
    public RenderPolicySlot Rendering { get; } = new();
    public void StageRenderer(IContextRenderer candidate, ModelAuthority authority) { authority.Demand(ModelGrant.Renderer); Rendering.Stage(candidate); }
    public KernelParameters Parameters { get; init; } = new();
    public IWorkspaceTimeline? Workspace { get; init; }
    private GenerationFrame? _requestedFrame;
    private IPureModelClient? _pendingClient;
    public Func<PureAgentMessage?>? GenerationPrefix { get; set; }
    /// <summary>宿主要随新一代落盘的状态，写进 generation 行的 Payload；重启时从 Events 首行取回。</summary>
    public Func<System.Text.Json.JsonElement?>? GenerationState { get; set; }
    /// <summary>换代交接的写法；null 用内置的工程摘要。</summary>
    public Func<string>? HandoverInstruction { get; set; }
    /// <summary>借用当前代的前缀旁路想一次：命中同一份 KV 缓存，结果只写成 kind 事件，不进入对话。</summary>
    public async Task<PureModelResponse> ForkAsync(string instruction, string kind, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        PureAgentMessage[] messages; GenerationFrame frame; string? model;
        lock (_gate)
        {
            frame = Events.Frame ?? throw new InvalidOperationException("还没有开始第一代。");
            model = frame.Model ?? _modelId;
            var last = NativeHistoryGroups.Enumerate(_history).TakeWhile(g => g.Complete).LastOrDefault();
            var prefix = _history.Take(last.End).ToArray();
            if (ImageInput?.Invoke(model) == false) prefix = NativeAgentLoop.WithoutImages(prefix);
            messages = [.. prefix, new(PureAgentRole.User, instruction)];
        }
        var response = await InvokeSummarizerAsync(new(messages, frame.Names, model, frame.Tools, frame.Reasoning, NativeWebSearch: frame.NativeWebSearch), cancellationToken).ConfigureAwait(false);
        Events.Append(new(kind, Detail: response.Text) { Usage = response.Usage });
        return response;
    }

    private IStatelessInference? _statelessInference;

    /// <summary>当前引擎绑定的默认无状态子推理通道（不读主历史、不写对话消息流，用量以 inference-usage 记账）。</summary>
    public IStatelessInference StatelessInference => _statelessInference ??= CreateStatelessInference();

    /// <summary>绑定宿主配置的策略受控无状态子推理执行器，保证引擎与扩展/脚本共用同一条策略门控。</summary>
    public void BindStatelessInference(IStatelessInference inference) =>
        _statelessInference = inference ?? throw new ArgumentNullException(nameof(inference));

    /// <summary>创建与本引擎模型端点、路由降档与计费账本绑定的无状态推理执行器。</summary>
    public IStatelessInference CreateStatelessInference(
        Func<string?>? rootEffortProvider = null,
        Func<string, bool>? isModelAllowed = null)
    {
        return new StatelessInferenceRunner(
            clientProvider: () => { lock (_gate) return _modelClient; },
            rootModelProvider: () => { lock (_gate) return Events.Frame?.Model ?? _modelId; },
            rootEffortProvider: rootEffortProvider ?? (() => { lock (_gate) return Events.Frame?.Reasoning; }),
            budgetStopReason: () => Host?.BudgetStopReason?.Invoke(),
            onUsageRecorded: (traceId, usage, model) =>
            {
                if (usage is { IsEmpty: false })
                    Events.Append(new("inference-usage", Detail: string.IsNullOrWhiteSpace(model) ? traceId : $"{traceId}:{model}") { Usage = usage });
            },
            isModelAllowed: isModelAllowed,
            policyStopReason: () => Host is { } h && !h.EffectiveAllowed.HasFlag(ToolEffect.Network)
                ? "当前会话权限不允许网络访问（ToolEffect.Network），已拒绝无状态子推理。"
                : null);
    }
    /// <summary>批次收敛安全点回调：在整批工具结果按序回填后、下一次模型请求前，按需产出单条尾部 OriginKernelNote（OnDemand 手册与 Live 差量）。</summary>
    public Func<IReadOnlyList<PureToolCall>, IReadOnlyList<PureToolResult>, PureAgentMessage?>? OnAfterToolBatch { get; set; }
    private void ActivatePendingClient()
    {
        if (_pendingClient is null) return;
        _modelClient = _pendingClient;
        _loop.SetModelClient(_modelClient);
        _pendingClient = null;
        _contextResolved = false;
        _lastPromptTokens = 0;
    }
    public void RefreshView()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能刷新历史。");
            _history.Clear();
            _history.AddRange(_renderer.Render(Events.ReadWindow()));
        }
    }
    private KernelEvent NewGeneration(string reason, IReadOnlyList<PureAgentMessage> view, GenerationFrame? frame = null,
        string? summary = null, WorkspaceRewind? rewind = null, string? checkpoint = null)
    {
        var chosen = reason is "compact" or "reload" ? Rendering.AtBoundary(Events, view, Host?.ApplicationServices?.Get<IContextRenderer>(), reason, summary) : view;
        // 新会话可能从首帧、导入历史或手动重载开始。首次只标记种子代，不跳到第二代。
        var generation = Events.CurrentGeneration;
        if (generation != 1 || Events.HasGeneration || Events.Frame is not null) generation++;
        var entry = Events.Append(new("generation", Detail: reason)
        {
            Generation = generation, View = chosen.ToArray(), Frame = frame, Agent = Host?.EffectiveAgent,
            Payload = GenerationState?.Invoke(), Checkpoint = checkpoint, Rewind = rewind,
            Refs = rewind is null ? null : [rewind.TargetSequence]
        });
        _lastPromptTokens = 0;
        if (!ReferenceEquals(chosen, view)) { _history.Clear(); _history.AddRange(chosen); }
        return entry;
    }

    private GenerationFrame? BuildNextGenerationFrame(GenerationFrame? fallback)
    {
        var baseFrame = _requestedFrame ?? fallback ?? Events.Frame;
        if (Bus is null || baseFrame is null) return baseFrame;
        var planOnly = Mode == PermissionMode.Plan;
        var activeCatalog = Bus.Catalog()
            .Where(d => !planOnly || d.PlanSafe || d.IsReadOnlyCall is not null)
            .ToArray();
        var (eagerCatalog, _) = PromptSectionEngine.PartitionTools(activeCatalog, Parameters.DeferredExtensionToolThreshold);
        var nextDefs = eagerCatalog.Select(d => d.Definition).ToArray();
        var nextNames = nextDefs.Select(d => d.Name).ToArray();
        var refreshed = baseFrame with { Names = nextNames, Tools = nextDefs };
        if (_requestedFrame is not null) _requestedFrame = refreshed;
        return refreshed;
    }

    public void ReloadGeneration()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能换代。");
            ActivatePendingClient();
            if (GenerationPrefix?.Invoke() is { } prefix && _history.Count > 0 && _history[0].Role == PureAgentRole.System)
                _history[0] = prefix;
            // 换代清帧：下一回合按最新工具分区与系统前缀重新建立 GenerationFrame（让代内热挂脚本/扩展在新代晋升）。
            NewGeneration("reload", _history);
        }
    }

    /// <summary>
    /// 在安全边界从当前房间剥离思考主体的可移植思维快照（Participant ≠ Channel）：
    /// 1) 剥离源房间 [0] System 前缀与工作区绑定分节补丁，仅携带完整配对的对话思维视图；
    /// 2) 源房间事件日志与工作区检查点完整留在原地，仅追加一条 participant-departed 记录；
    /// 3) 严禁携带任何源工作区权限、提权或目录授权。
    /// </summary>
    public ParticipantMindSnapshot DetachMind(
        string participantId,
        string? handle = null,
        string? goal = null,
        string? channelId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("回合运行中不能剥离主体思维，请在安全点停机后再迁出。");
            if (Recovery.ActiveCount > 0) throw new InvalidOperationException("存在挂起恢复中的工具现场，请先恢复或中止后再迁出主体。");
            CompleteInterruptedBatch();
            var lastComplete = NativeHistoryGroups.Enumerate(_history).TakeWhile(g => g.Complete).LastOrDefault();
            var carried = new List<PureAgentMessage>(Math.Max(0, lastComplete.End));
            for (var i = 0; i < lastComplete.End; i++)
            {
                var msg = _history[i];
                if (i == 0 && msg.Role == PureAgentRole.System) continue;
                // 剥离源工作区的结构化分节补丁，防止目标房间重放旧路径分节。
                if (msg.SectionPatches is not null)
                    msg = msg with { SectionPatches = null };
                carried.Add(msg);
            }

            var source = new ParticipantMindSource(
                ChannelId: string.IsNullOrWhiteSpace(channelId) ? (Host?.Identity ?? "channel") : channelId,
                Sequence: Events.Count,
                Workspace: Host?.Workspace);
            Events.Append(new("participant-departed", Detail: participantId) { AdoptedFrom = source });

            return new ParticipantMindSnapshot(
                ParticipantId: participantId,
                Handle: handle,
                ContextView: carried.ToArray(),
                Goal: goal,
                PlanSnippet: CurrentPlanSnippet,
                ModelId: Events.Frame?.Model ?? _modelId,
                ReasoningEffort: Events.Frame?.Reasoning,
                Source: source,
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// 在目标房间接纳游牧主体思维快照并开启新代（Reason="adopt"）：
    /// 1) 目标房间既有历史完整留在其事件日志中供按需 recall，严禁硬灌进迁入主体的活跃上下文窗口；
    /// 2) 系统前缀、权限锁、工具面与目录绑定 100% 由目标宿主重新确立，绝不继承源房间授权。
    /// </summary>
    public KernelEvent AdoptMind(
        ParticipantMindSnapshot snapshot,
        PureAgentMessage? destinationSystemPrefix = null,
        string? arrivalNotice = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("目标房间有回合正在运行，拒绝中途迁入主体。");
            ActivatePendingClient();

            var prefix = destinationSystemPrefix
                ?? GenerationPrefix?.Invoke()
                ?? (_history.FirstOrDefault()?.Role == PureAgentRole.System ? _history[0] : null);

            var nextView = new List<PureAgentMessage>(snapshot.ContextView.Count + 2);
            if (prefix is not null)
                nextView.Add(prefix);

            var carried = snapshot.ContextView.ToList();
            RepairToolCallPairing(carried);
            foreach (var msg in carried)
            {
                if (msg.Role == PureAgentRole.System) continue;
                nextView.Add(msg.SectionPatches is not null ? msg with { SectionPatches = null } : msg);
            }

            var noticeText = !string.IsNullOrWhiteSpace(arrivalNotice)
                ? arrivalNotice.Trim()
                : BuildDefaultArrivalNotice(snapshot, Host?.Workspace);
            nextView.Add(new PureAgentMessage(PureAgentRole.User, noticeText)
            {
                Origin = PureAgentMessage.OriginKernelNote,
            });

            Events.Append(new("participant-arrived", Detail: snapshot.ParticipantId) { AdoptedFrom = snapshot.Source });
            var generation = Events.CurrentGeneration;
            if (generation != 1 || Events.HasGeneration || Events.Frame is not null) generation++;
            var nextFrame = BuildNextGenerationFrame(Events.Frame);
            var entry = Events.Append(new("generation", Detail: "adopt")
            {
                Generation = generation,
                View = nextView.ToArray(),
                Frame = nextFrame,
                Agent = Host?.EffectiveAgent,
                Payload = GenerationState?.Invoke(),
                AdoptedFrom = snapshot.Source,
            });

            _lastPromptTokens = 0;
            _history.Clear();
            _history.AddRange(nextView);
            return entry;
        }
    }

    private static string BuildDefaultArrivalNotice(ParticipantMindSnapshot snapshot, string? destinationWorkspace)
    {
        var sb = new StringBuilder(256);
        sb.Append("[主体迁入] 你的思考上下文已从房间 ");
        sb.Append(snapshot.Source?.ChannelId ?? "parked");
        if (!string.IsNullOrWhiteSpace(snapshot.Source?.Workspace))
            sb.Append("（原工作区：").Append(snapshot.Source.Workspace).Append('）');
        sb.Append(" 迁入当前房间");
        if (!string.IsNullOrWhiteSpace(destinationWorkspace))
            sb.Append("（新工作区：").Append(destinationWorkspace).Append('）');
        sb.Append("。权限锁与目录授权已按当前项目重新计算；当前房间迁入前的旧历史未硬灌入上下文，如需了解请按需使用 recall 读取。");
        if (!string.IsNullOrWhiteSpace(snapshot.Goal))
            sb.Append("\n携带目标：").Append(snapshot.Goal);
        if (!string.IsNullOrWhiteSpace(snapshot.PlanSnippet))
            sb.Append("\n携带计划摘要：\n").Append(snapshot.PlanSnippet.Trim());
        return sb.ToString();
    }
    private readonly object _gate = new();
    private readonly SemaphoreSlim _turnGate = new(1, 1);

    private string? _modelId;
    private volatile bool _isRunning;
    private WorkspaceSwitchHandoff? _pendingWorkspaceSwitch;

    /// <summary>在当前回合内登记待交接的主工作区热切换；工具批收敛后引擎将安全让出由宿主重绑并续跑。</summary>
    public void RequestWorkspaceSwitchHandoff(WorkspaceSwitchHandoff handoff)
    {
        ArgumentNullException.ThrowIfNull(handoff);
        lock (_gate) _pendingWorkspaceSwitch = handoff;
    }

    internal bool HasPendingWorkspaceSwitch { get { lock (_gate) return _pendingWorkspaceSwitch is not null; } }

    internal WorkspaceSwitchHandoff? TakePendingWorkspaceSwitch()
    {
        lock (_gate)
        {
            var pending = _pendingWorkspaceSwitch;
            _pendingWorkspaceSwitch = null;
            return pending;
        }
    }
    public ContextSnapshot InspectContext() => Events.InspectContext(_isRunning);
    public long? LastResolvedContextTokens => _contextResolved ? _resolvedContextTokens : null;
    public string? LastResolvedContextModel => _resolvedContextModel;
    public long? LatestPromptTokens => Events.InspectContext(_isRunning).PromptTokens is { } live
        ? live
        : (_lastPromptTokens > 0 ? _lastPromptTokens : null);

    /// <summary>
    /// 模型声明的上下文窗口（tokens）。由宿主按模型目录注入；返回 null 表示未知。
    /// 这是压缩阈值的真实依据，不用固定字符数猜测模型能力。
    /// </summary>
    public Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver { get; set; }

    /// <summary>上下文使用率达到该比例时触发压缩（默认 0.85，与主流 Harness 的自动压缩区间一致）。</summary>
    public double CompactionThreshold { get; set; } = 0.85;

    /// <summary>最近一次模型请求实际报告的 prompt tokens；用于下一次请求前的压缩判断。</summary>
    private long _lastPromptTokens;

    /// <summary>压缩后到下一次真实 usage 返回前，不再重复压缩。</summary>
    private bool _compactionDeferred;

    /// <summary>同回合内自动压缩连续失败次数（达上限熔断，避免每步反复打失败请求；不阻挡手动压缩或超窗恢复）。</summary>
    private int _consecutiveAutoCompactionFailures;

    private long? _resolvedContextTokens;
    private string? _resolvedContextModel;
    private bool _contextResolved;

    /// <summary>无法获知模型窗口时的物理内存保护，不是产品级上下文限制。</summary>
    private long PhysicalHistoryChars => Parameters.PhysicalHistoryChars;

    public int? MaxIterations
    {
        get => _loop.MaxIterations;
        set => _loop.MaxIterations = value;
    }

    public PureCSharpAgentEngine(
        IPureToolDispatcher? toolDispatcher = null,
        IPureModelClient? modelClient = null,
        int? maxIterations = null)
    {
        _toolDispatcher = toolDispatcher;
        // 生产路径不允许静默回退到“确定性假模型”：没有配置端点时明确失败。
        _modelClient = modelClient ?? new UnconfiguredModelClient();
        _loop = new NativeAgentLoop(_modelClient, _toolDispatcher, maxIterations);
    }

    public PureAgentState GetState()
    {
        lock (_gate)
        {
            return new PureAgentState(_modelId, _history.Count, _isRunning, _history.ToArray());
        }
    }

    /// <summary>
    /// Hot-swaps the model endpoint for an idle session. History, tools, approval
    /// gates and compaction state remain owned by this engine; token accounting is
    /// reset because the new model has a different context window and pricing.
    /// </summary>
    public async Task UpdateModelClientAsync(IPureModelClient modelClient,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_isRunning) throw new InvalidOperationException("运行中的回合不能切换模型端点。");
                _pendingClient = modelClient;
                ActivatePendingClient();
                _lastPromptTokens = 0;
                _resolvedContextTokens = null;
                _resolvedContextModel = null;
                _contextResolved = false;
                _compactionDeferred = false;
                _consecutiveAutoCompactionFailures = 0;
            }
        }
        finally { _turnGate.Release(); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能清空上下文。");
            NewGeneration("reset", []);
            _history.Clear();
        }
    }

    public void RestoreHistory(IReadOnlyList<PureAgentMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中的回合不能被历史恢复覆盖。");
            // Choosing a checkpoint provider can journal diagnostics before importing a legacy
            // transcript. They are not conversational history. Preserve them and reject any other
            // pre-existing event, including an inbound or pending call with no visible message.
            if (Events.Count != 0 && Events.ReadFull().Any(e => e.Kind is not ("history-backend" or "history-compare")))
                throw new InvalidOperationException("非空事件日志不能用消息数组覆盖。");
            var seed = messages.ToList();
            RepairToolCallPairing(seed, Events);
            if (seed.Count > 0) NewGeneration("start", []);
            foreach (var message in seed) Events.Append(new("message", Message: message));
            _history.AddRange(seed);
        }
    }

    /// <summary>
    /// 修复恢复历史中的工具调用配对：为缺失结果的调用补合成结果，并移除孤立工具结果。
    /// 只处理协议结构，不改写已有内容；合法历史保持原样。
    /// </summary>
    public static void RepairToolCallPairing(List<PureAgentMessage> history) => RepairToolCallPairing(history, null);

    /// <summary>按批次和调用 ID 恢复真实回执或挂起占位；不把已派发的工具误报为未执行。</summary>
    public static void RepairToolCallPairing(List<PureAgentMessage> history, KernelEventLog? events)
    {
        IReadOnlyList<KernelEvent>? journal = null;
        for (int i = 0; i < history.Count; i++)
        {
            if (history[i].Role == PureAgentRole.Tool) { history.RemoveAt(i--); continue; }
            if (history[i] is not { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } message) continue;
            int start = i + 1, end = start;
            var answers = new Dictionary<string, PureAgentMessage>(StringComparer.Ordinal);
            while (end < history.Count && history[end].Role == PureAgentRole.Tool)
            {
                if (history[end].ToolCallId is { } id) answers.TryAdd(id, history[end]);
                end++;
            }
            history.RemoveRange(start, end - start);
            foreach (var call in message.ToolCalls)
                history.Insert(++i, answers.GetValueOrDefault(call.Id) ??
                    MissingToolMessage(journal ??= events?.ReadFull(), message.EntryId, call));
        }
    }

    private static PureAgentMessage MissingToolMessage(IReadOnlyList<KernelEvent>? journal, string batchId,
        PureToolCall call, PureCSharpAgentEngine? engine = null)
    {
        KernelEvent? marker = null;
        bool inBatch = false;
        foreach (var e in journal ?? [])
        {
            // 旧 result 与总线标记未必带 BatchId，只能在同一助手消息的协议组内关联，不能跨组复用 ID。
            if (e.Kind == "turn-started") inBatch = false;
            if (e.Kind == "message" && e.Message is { Role: not PureAgentRole.Tool } message)
                inBatch = message.EntryId == batchId;
            if ((e.BatchId is null ? !inBatch : e.BatchId != batchId) || (e.Call?.Id ?? e.Result?.Id) != call.Id) continue;
            if (e.Kind == "suspended" && e.Result?.Suspension is { } wait)
                return new(PureAgentRole.Tool, wait.Placeholder, ToolCallId: call.Id) { ToolIsError = false };
            if (e.Kind == "result" && e.Result is { } result)
                return NativeAgentLoop.ToolMessage(result with { Id = call.Id }, engine?.Parameters, e.Sequence,
                    engine?.Describe(call.Name).MaxResultChars);
            if (e.Kind is "dispatched" or "executed" or "interrupted") marker = e;
        }
        if (marker is not null)
        {
            var outcome = marker.Kind == "executed" ? marker.Result : null;
            var status = outcome is null ? "已派发，完成状态未知" : outcome.Success ? "已执行成功，输出未保存" : "已执行但未成功，输出未保存";
            return NativeAgentLoop.ToolMessage(new(call.Id, outcome?.Success == true, $"[工具{status}。请先核实实际结果，勿重复执行。]")
                { Cancelled = outcome?.Cancelled == true, ExitCode = outcome?.ExitCode }, null, null, null);
        }
        return new(PureAgentRole.Tool, "<tool_use_error>canceled before completion</tool_use_error>", ToolCallId: call.Id)
            { ToolIsError = true, ToolCancelled = true };
    }

    public bool StreamingEnabled => _loop.StreamingEnabled;

    // 崩溃或从批次中途分叉：只在尾部补齐；绝不重跑副作用或修改旧行。
    private void CompleteInterruptedBatch()
    {
        var index = _history.Count - 1;
        while (index >= 0 && _history[index].Role == PureAgentRole.Tool) index--;
        if (index < 0 || _history[index] is not { Role: PureAgentRole.Assistant, ToolCalls.Count: > 0 } assistant) return;
        int answered = _history.Count - index - 1;
        if (answered > assistant.ToolCalls.Count || !_history.Skip(index + 1).Select(m => m.ToolCallId)
            .SequenceEqual(assistant.ToolCalls.Take(answered).Select(c => c.Id)))
            throw new InvalidDataException("工具调用批次历史失序，拒绝继续写入。");
        if (answered == assistant.ToolCalls.Count) return;
        // 文件日志内存里的 result 已瘦身；只有确实缺配对时才读一次磁盘原文。
        var journal = Events.ReadFull(Events.WindowStart);
        if (Events.WindowStart > 0 && !journal.Any(e => e.Message?.EntryId == assistant.EntryId)) journal = Events.ReadFull();
        foreach (var call in assistant.ToolCalls.Skip(answered))
        {
            var message = MissingToolMessage(journal, assistant.EntryId, call, this);
            Events.Append(new("message", Message: message));
            _history.Add(message);
        }
    }

    /// <summary>当前计划的结构化提示片段（由工具调度器维护）；没有计划时为 null。</summary>
    public string? CurrentPlanSnippet => ResolvePrimitives()?.FormatPlanSnippet();

    public KernelEventLog Events { get; init; } = new();
    /// <summary>Rewind from inside an admitted workspace call. The loop will pair that call with its receipt.</summary>
    public void RollbackGeneration(WorkspaceRewind cut, string checkpoint, PureToolCall call)
    {
        lock (_gate)
        {
            var prefix = Events.ReadRange(1, cut.TargetSequence);
            if (prefix.LastOrDefault() is not { } at || at.Sequence != cut.TargetSequence || at.Checkpoint != checkpoint)
                throw new InvalidOperationException("回退位置与检查点不匹配。");
            var restored = _renderer.Render(prefix);
            var last = NativeHistoryGroups.Enumerate(restored).TakeWhile(g => g.Complete).LastOrDefault();
            var view = restored.Take(last.End).ToList();
            // Keep the current host's controls. An earlier model frame cannot grant tools or restore permissions.
            if (_history.FirstOrDefault() is { Role: PureAgentRole.System } system)
            {
                if (view.FirstOrDefault()?.Role == PureAgentRole.System) view[0] = system;
                else view.Insert(0, system);
            }
            if (_isRunning)
            {
                if (_history.LastOrDefault() is not { Role: PureAgentRole.Assistant, ToolCalls: [var pending] } request ||
                    pending.Id != call.Id || pending.Name != call.Name)
                    throw new InvalidOperationException("rewind 必须单独占用一个工具批次。");
                view.Add(request);
            }
            NewGeneration("rewind", view, Events.Frame, rewind: cut, checkpoint: checkpoint);
            _history.Clear();
            _history.AddRange(view);
            _lastPromptTokens = 0;
        }
    }

    public string RollbackGeneration()
    {
        lock (_gate)
        {
            if (_isRunning) throw new InvalidOperationException("运行中不能退代。");
            if (Rendering.Rollback(Events, "用户发起种子退回指令。") is { } restored)
            {
                NewGeneration("rollback", restored, Events.Frame); _history.Clear(); _history.AddRange(restored);
                return "已恢复默认渲染，事件与工作区未改动。";
            }
            var all = Events.ReadFull(Events.PriorWindowStart);
            var index = Array.FindLastIndex(all.ToArray(), e => e.Kind == "generation");
            if (index < 0 || all[index].Generation == 1) return "当前为种子代，没有可退回的上一代。";
            if (all[index].Rewind != null) return "此次换代包含工作区回退，不能单独恢复已放弃的上下文。";
            var previous = all.Take(index).ToArray();
            var view = _renderer.Render(previous).Concat(ContextRenderer.Transcript(all.Skip(index + 1))).ToArray();
            NewGeneration("rollback", view, previous.LastOrDefault(e => e.Frame is not null)?.Frame);
            _history.Clear(); _history.AddRange(view);
            return $"已退回上一代渲染；事件和工作区未改动（当前代 {Events.CurrentGeneration}）。";
        }
    }
    public KernelHost? Host { get; init; }
    public ICapabilityBus? Bus { get; init; }
    public CapabilityDescriptor Describe(string name) =>
        Bus?.Find(name) ?? _toolDispatcher?.DescribeTool(name) ?? Primitives?.DescribeTool(name) ?? KernelToolDefaults.Describe(name);

    /// <summary>
    /// 回合中工具面发生变化时的严格保缓存策略：
    /// - 权限收紧/进入 Plan 模式/信任撤回导致已有工具被移除，或 Labmem 角色升级（team(summon) 新增 msg/board）/退出 Plan 模式恢复内置能力时，立即更新帧；
    /// - 代内热挂载的动态脚本（ToolSource.Script）或热加载/热重载的新增扩展（ToolSource.Extension）不改写顶层 Frame.Tools，
    ///   保留 KV 前缀缓存，由 script(call) / ext(call) 与尾部 Live 分节增量交付，待自然换代时统一晋升。
    /// </summary>
    private void RefreshToolFrameIfChanged()
    {
        if (Bus is null) return;
        lock (_gate)
        {
            if (!_isRunning || _requestedFrame is null || Events.Frame is not { } prior) return;
            var planOnly = Mode == PermissionMode.Plan;
            var activeCatalog = Bus.Catalog()
                .Where(d => !planOnly || d.PlanSafe || d.IsReadOnlyCall is not null)
                .ToArray();
            var (eagerCatalog, _) = PromptSectionEngine.PartitionTools(activeCatalog, Parameters.DeferredExtensionToolThreshold);
            var eagerByName = eagerCatalog.ToDictionary(d => d.Name, StringComparer.Ordinal);
            var priorSet = new HashSet<string>(prior.Names, StringComparer.Ordinal);

            var hasRemoval = prior.Names.Any(name => !eagerByName.ContainsKey(name));
            var hasCoreOrRoleAddition = eagerCatalog.Any(d =>
                !priorSet.Contains(d.Name) &&
                d.Source is not (ToolSource.Script or ToolSource.Extension));

            if (!hasRemoval && !hasCoreOrRoleAddition) return;

            // 保住缓存：即使因移除或角色升级不得不刷新顶层帧，也不把代内新挂的脚本/扩展提前挤进顶层（仍留给门面，换代时晋升）。
            var nextDefs = eagerCatalog
                .Where(d => priorSet.Contains(d.Name) || d.Source is not (ToolSource.Script or ToolSource.Extension))
                .Select(d => d.Definition)
                .ToArray();
            var nextNames = nextDefs.Select(d => d.Name).ToArray();
            if (prior.Names.SequenceEqual(nextNames, StringComparer.Ordinal)) return;
            _requestedFrame = prior with { Names = nextNames, Tools = nextDefs };
            Events.Append(new("frame") { Frame = _requestedFrame, Agent = Host?.EffectiveAgent });
        }
    }
    public IPrimitivesDispatcher? Primitives { get; init; }
    private IPrimitivesDispatcher? ResolvePrimitives() => Primitives ?? _toolDispatcher as IPrimitivesDispatcher;

    public Task<PureAgentTurnResult> RunTurnAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        => RunTurnCoreAsync(request, null, cancellationToken);

    public Task<PureAgentTurnResult> RunObservedTurnAsync(
        PureModelRequest request,
        NativeAgentCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        return RunTurnCoreAsync(request, callbacks, cancellationToken);
    }

    private async Task<PureToolResult> ResumeBackgroundAsync(string batch, PureToolCall call, Task<PureToolResult> task, int? maxChars)
    {
        PureToolResult result;
        try
        {
            result = await task.ConfigureAwait(false);
            result = result.Suspension is null ? result with { Id = call.Id } : new(call.Id, false, "后台任务不能再次挂起。");
        }
        catch (OperationCanceledException e)
        {
            result = new(call.Id, false, (e as ToolCanceledWithReceiptException)?.Receipt ?? "后台任务已取消。") { Cancelled = true };
        }
        catch (Exception e) { result = new(call.Id, false, e.GetBaseException().Message); }
        Events.ResumeBackground(batch, call, result, Parameters, maxChars);
        return result;
    }

    private async Task<PureAgentTurnResult> RunTurnCoreAsync(
        PureModelRequest request,
        NativeAgentCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var turnSpan = PerfTracer.Step("engine.turn", "model", request.ModelId);
        turnSpan.Tag("historyMessages", request.Messages.Count);
        turnSpan.Tag("toolSchema", request.ToolDefinitions?.Count ?? request.ToolNames.Count);
        var waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        turnSpan.Tag("gateWaitMs", (long)System.Diagnostics.Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);

        // 回合直接推进实时历史：回合闸门保证同一时刻只有一个写者，读取方（GetState）在锁内取副本。
        // 不复制整段历史，也不再在结束时合并副本。
        try
        {
            if (Workspace is { } workspace && Events.CurrentCheckpoint is null)
            {
                try { await workspace.EnsureBaseline(cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or NotSupportedException or System.ComponentModel.Win32Exception)
                { Events.Append(new("history-unavailable", Detail: error.Message)); }
            }
            lock (_gate)
            {
                if (_isRunning) throw new InvalidOperationException("已有回合在运行。");
                _isRunning = true;
                _pendingWorkspaceSwitch = null;
                _consecutiveAutoCompactionFailures = 0;
                ActivatePendingClient();
                var effectiveRequestModel = string.IsNullOrWhiteSpace(request.ModelId) ? _modelId : request.ModelId;
                var modelSwitched = !string.IsNullOrWhiteSpace(_modelId) &&
                    !string.IsNullOrWhiteSpace(effectiveRequestModel) &&
                    !string.Equals(effectiveRequestModel, _modelId, StringComparison.Ordinal);
                // 切换模型后，旧模型的 prompt token 数和上下文窗口缓存不能拿来判断新模型的窗口占用。
                if (request.ModelId is { Length: > 0 } requested && requested != _modelId)
                    _lastPromptTokens = 0;
                if (modelSwitched)
                {
                    _resolvedContextTokens = null;
                    _resolvedContextModel = null;
                    _contextResolved = false;
                    _compactionDeferred = false;
                }
                _modelId = effectiveRequestModel;
                CompleteInterruptedBatch();
                if (Events.IsBlocked)
                    return new(PureAgentTurnStatus.Suspended, PureModelResponse.FromText(""), []);
                _requestedFrame = new(effectiveRequestModel, request.ReasoningEffort, request.ToolNames.ToArray(), request.ToolDefinitions?.ToArray(), request.NativeWebSearch);
                bool first = Events.Frame is null;
                if (first && !Events.HasGeneration) NewGeneration("start", _history, _requestedFrame);
                else if (first) Events.Append(new("frame") { Frame = _requestedFrame, Agent = Host?.EffectiveAgent });
                else if (Events.Frame is { } prior && (
                    !string.Equals(prior.Model, _requestedFrame.Model, StringComparison.Ordinal) ||
                    !string.Equals(prior.Reasoning, _requestedFrame.Reasoning, StringComparison.Ordinal) ||
                    prior.NativeWebSearch != _requestedFrame.NativeWebSearch ||
                    !prior.Names.SequenceEqual(_requestedFrame.Names, StringComparer.Ordinal)))
                {
                    // 代内模型、思考等级、原生联网或工具集变了：补一条新帧，让下一轮请求和
                    // ToolsVersion / Prefix 审计快照立刻按新选择生效，避免旧帧锁死模型。
                    Events.Append(new("frame") { Frame = _requestedFrame, Agent = Host?.EffectiveAgent });
                }
                Events.Append(new("turn-started", Detail: Host?.Identity));
                // Imported journals may contain a complete conversation with no generation frame or
                // system prefix. Install the receiving host's prefix before the imported history.
                if (first && _history.Count != 0 && _history[0].Role != PureAgentRole.System &&
                    request.Messages.FirstOrDefault() is { Role: PureAgentRole.System } localPrefix)
                {
                    _history.Insert(0, localPrefix);
                    NewGeneration("prefix", _history, _requestedFrame);
                }
                foreach (var msg in request.Messages)
                {
                    if (msg.Role == PureAgentRole.System && _history.FirstOrDefault()?.Role == PureAgentRole.System)
                    {
                        if (first && _history[0].Content != msg.Content)
                        {
                            _history[0] = msg;
                            NewGeneration("prefix", _history, _requestedFrame);
                        }
                        continue;
                    }
                    Events.Append(new("message", Message: msg));
                    _history.Add(msg);
                }
            }

            using (var compactSpan = PerfTracer.Step("context.compact"))
            {
                compactSpan.Tag("historyMessages", _history.Count);
                await PrepareRequestAsync(request.ModelId ?? _modelId, cancellationToken).ConfigureAwait(false);
                compactSpan.Tag("historyAfter", _history.Count);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var effectiveModel = request.ModelId ?? _modelId;
            int preceding = Events.Count; int callsBefore = _loop.CompletedModelCalls;
            var result = await _loop.ExecuteLoopAsync(_history, request.ToolNames, request.ModelId, new LoopOptions
            {
                OnMessageAppended = message => { Events.Append(new("message", Message: message)); callbacks?.OnMessageAppended?.Invoke(message); },
                Frame = () => Events.Frame,
                ContextCapacity = model => model == _resolvedContextModel ? _resolvedContextTokens : null,
                Execution = Scheduler,
                Parameters = Parameters,
                StreamCallbacks = callbacks?.Stream,
                OnInterrupted = callbacks?.OnInterrupted,
                WatchInterrupt = Events.WatchInterrupt,
                OnToolStarting = callbacks?.OnToolStarting,
                OnToolSettled = callbacks?.OnToolSettled,
                OnToolCompleted = callbacks?.OnToolCompleted,
                ToolDefinitions = request.ToolDefinitions,
                ApprovalGate = ApprovalGate,
                TakeInbound = start =>
                {
                    while (PollInbound?.Invoke() is { } pending) Events.DeliverInbound(pending);
                    var input = Events.ConsumeInbound(start, Rendering);
                    if (input is not null) callbacks?.OnMessageAppended?.Invoke(input);
                    return input;
                },
                IsBlocked = () => Events.IsBlocked,
                IsPending = Events.IsPending,
                ReasoningEffort = request.ReasoningEffort,
                NativeWebSearch = request.NativeWebSearch,
                PrepareRequest = ct => PrepareRequestAsync(effectiveModel, ct),
                OnModelUsage = OnModelUsage,
                EndRound = Workspace is { } timeline ? timeline.EndRound : null,
                RecoverFromContextOverflow = ct => RecoverFromContextOverflowAsync(effectiveModel, ct),
                CurrentMode = () => Mode,
                WaitForSteering = WaitForSteeringAsync,
                ToolCancellationProvider = ToolCancellationProvider,
                ResumeBackground = OnToolSuspendedToBackground is { } observe
                    ? (batch, call, task, maxChars) => observe(call, ResumeBackgroundAsync(batch, call, task, maxChars)) : null,
                ImageInput = ImageInput,
                Describe = Describe,
                Workspace = Host?.Workspace ?? Primitives?.WorkspaceRoot ?? Environment.CurrentDirectory,
                Budget = Host?.Budget ?? new(),
                BudgetStopReason = Host?.BudgetStopReason,
                RecordEvent = e => Events.Append(e).Sequence,
                HistorySync = _gate,
                OnAfterToolBatch = OnAfterToolBatch,
                HasPendingWorkspaceSwitch = () => HasPendingWorkspaceSwitch,
                TakePendingWorkspaceSwitch = TakePendingWorkspaceSwitch,
                Recovery = Recovery,
            }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (result.PendingWorkspaceSwitch is not null)
                return result;
            if (result.Status == PureAgentTurnStatus.Completed && Rendering.ObserveTurn(Events, _loop.CompletedModelCalls - callsBefore,
                Events.ReadWindow(preceding).Where(e => e.Kind == "message" && e.Usage is not null).Select(e => e.Usage!).ToArray()) is { } fallback)
            {
                lock (_gate)
                {
                    NewGeneration("automatic-rollback", fallback, Events.Frame);
                    _history.Clear();
                    _history.AddRange(fallback);
                }
            }
            else if (result.Status == PureAgentTurnStatus.Completed && !cancellationToken.IsCancellationRequested)
            {
                await TryPostTurnPreCompactAsync(effectiveModel, cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            await Recovery.AbortAllAsync(e => Events.Append(e)).ConfigureAwait(false);
            lock (_gate) _isRunning = false;
            _turnGate.Release();
        }
    }
}
