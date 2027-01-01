namespace Fumo.Kernel;

/// <summary>每回合的输入和观测点；不允许在回调里扩张已声明的工具集合。</summary>
public sealed record LoopOptions
{
    public Func<CancellationToken,Task>? EndRound { get; init; }
    public Action<PureAgentMessage>? OnMessageAppended { get; init; }
    public ModelStreamCallbacks? StreamCallbacks { get; init; }
    internal Func<string, string>? OnInterrupted { get; init; }
    internal Func<CancellationTokenSource, IDisposable>? WatchInterrupt { get; init; }
    public Action<PureToolCall>? OnToolStarting { get; init; }
    /// <summary>单条工具在调度器内实际完成时立即回调（先于批次按序落盘，供 UI 并行实时更新与精确计时）。</summary>
    public Action<PureToolCall, PureToolResult>? OnToolSettled { get; init; }
    public Action<PureToolCall, PureToolResult>? OnToolCompleted { get; init; }
    public IReadOnlyList<PureToolDefinition>? ToolDefinitions { get; init; }
    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate { get; init; }
    internal Func<bool, PureAgentMessage?>? TakeInbound { get; init; }
    internal Func<bool>? IsBlocked { get; init; }
    /// <summary>独立驱动循环时接入日志的未决查询，跨回合防重并允许答复后复用；缺省只保护本轮。</summary>
    public Func<string, bool>? IsPending { get; init; }
    internal string? BatchId { get; init; }
    internal bool Guarded { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool NativeWebSearch { get; init; }
    public Func<CancellationToken, Task>? PrepareRequest { get; init; }
    public Action<PureUsage>? OnModelUsage { get; init; }
    public Func<CancellationToken, Task<bool>>? RecoverFromContextOverflow { get; init; }
    public Func<PermissionMode>? CurrentMode { get; init; }
    public Func<CancellationToken, Task>? WaitForSteering { get; init; }
    public Func<PureToolCall, CancellationToken>? ToolCancellationProvider { get; init; }
    internal Action<string, PureToolCall, Task<PureToolResult>, int?>? ResumeBackground { get; init; }
    public Func<string?, bool?>? ImageInput { get; init; }
    public Func<string, CapabilityDescriptor> Describe { get; init; } = KernelToolDefaults.Describe;
    public string Workspace { get; init; } = Environment.CurrentDirectory;
    public IToolScheduler Scheduler { get; init; } = new ResourceScheduler();
    public KernelScheduler? Execution { get; init; }
    public Func<GenerationFrame?>? Frame { get; init; }
    public Func<string?, long?>? ContextCapacity { get; init; }
    public KernelParameters Parameters { get; init; } = new();
    public KernelBudget Budget { get; init; } = new();
    public Func<string?>? BudgetStopReason { get; init; }
    public Func<KernelEvent, long>? RecordEvent { get; init; }
    /// <summary>同步引擎实时历史列表追加的可选锁对象，避免并发读取快照（GetState）读到扩容半写状态。</summary>
    public object? HistorySync { get; init; }
    /// <summary>
    /// 一整批工具结果全部按序回填后、下一次请求模型之前的批次收敛安全点。
    /// 用于同族去重点亮 OnDemand 工具手册与交付代内 Live/自进化分节差量（返回 null 表示无新增）。
    /// </summary>
    public Func<IReadOnlyList<PureToolCall>, IReadOnlyList<PureToolResult>, PureAgentMessage?>? OnAfterToolBatch { get; init; }
    /// <summary>检测当前回合是否已登记待交接的主工作区热切换，避免同批后续工具在旧工作区继续执行。</summary>
    internal Func<bool>? HasPendingWorkspaceSwitch { get; init; }
    /// <summary>取出并清空当前回合登记的主工作区热切换交接请求。</summary>
    internal Func<WorkspaceSwitchHandoff?>? TakePendingWorkspaceSwitch { get; init; }
    /// <summary>回合级活协程恢复管理器；非空时允许 Recoverable 工具原地冻结并在同回合经 resume_recovery 续跑。</summary>
    public ToolRecoveryManager? Recovery { get; init; }
}
