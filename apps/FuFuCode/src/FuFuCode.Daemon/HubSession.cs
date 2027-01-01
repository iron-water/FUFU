using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>收帧的一端。投递必须不阻塞：返回 false 表示对端跟不上，由宿主断开它，让它带序号重订阅。</summary>
internal interface IFrameSink
{
    /// <summary>hello 里报的客户端名；审批与交互按它路由。</summary>
    string Client { get; }
    Guid ConnectionId { get; }

    bool TryDeliver(byte[] message);

    void Lagged();
}

/// <summary>
/// 一个会话在宿主里的唯一事实拥有者：持有 <see cref="PersistentSession"/>，把会话事件编成带序号的帧，
/// 按序投给全部订阅者，并保留最近 <see cref="RingCapacity"/> 帧供断线补发。
/// 快照所需的状态（时间线、会话状态、待批项、待答交互）都在本锁内维护，与帧序号严格一致。
/// 会话策略（发送规则、模型切换、工作台操作、审批路由）分在同名分部文件里。
/// </summary>
internal sealed partial class HubSession : IAsyncDisposable, IBrowserSessionCommands
{
    internal const int RingCapacity = 4096;

    /// <summary>按宿主机静态内存、动态内存负载与活会话数自适应的断线补发环字节上限。</summary>
    internal static long ComputeMaxRingBytes(long totalAvailableMemoryBytes, int activeSessions = 1) =>
        AdaptiveResourceProfile.HostRingBufferMaxBytes(
            new AdaptiveResourceSnapshot(totalAvailableMemoryBytes, 0, 0, Environment.ProcessorCount),
            activeSessions);

    private sealed record Buffered(long Seq, byte[] Message);

    private readonly Lock _gate = new();
    private readonly Queue<Buffered> _ring = new();
    private readonly Func<int> _liveSessionCount;
    private long _ringBytes;
    private long _maxRingBytes;
    private bool _ringBytesOverridden;
    internal long MaxRingBytes
    {
        get { lock (_gate) return _maxRingBytes; }
        set
        {
            lock (_gate)
            {
                _ringBytesOverridden = true;
                _maxRingBytes = Math.Max(1024, value);
            }
        }
    }
    internal (int Count, long Bytes) RingStatsForTesting
    {
        get { lock (_gate) return (_ring.Count, _ringBytes); }
    }
    private readonly List<IFrameSink> _subscribers = [];
    private readonly MessageRebuilder _timeline = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HostServices _services;
    private readonly Action<HubSession> _maybeIdle;
    private readonly bool _previousRunInterrupted;
    private HostSessionState _state;
    private byte[] _stateBytes;
    private long _seq;
    private int _pins;
    private bool _closed;

    // 活动、连接、终态与队列以事件为准：会话派发终态事件时仍持有回合，属性要到事件之后才翻回 Idle。
    private SessionActivity _activity;
    private SessionConnection _connection;
    private SessionOutcome? _lastOutcome;
    private IReadOnlyList<HostQueueItem> _queue;

    // 已接受、但会话还没宣布开工的发送；终态事件后要等会话真正回到空闲才清除，否则紧随其后的发送会变成后续消息。
    private bool _workerPending;
    private long _turnRevision;
    private Task _settling = Task.CompletedTask;
    private int _maintenance;

    public HubSession(PersistentSession session, HostServices services, Action<HubSession> maybeIdle,
        Func<int>? liveSessionCount = null)
    {
        Session = session;
        _services = services;
        _maybeIdle = maybeIdle;
        _liveSessionCount = liveSessionCount ?? (() => 1);
        _maxRingBytes = AdaptiveResourceProfile.HostRingBufferMaxBytes(_liveSessionCount());
        Info = Describe(session);
        var chat = session.Chat;
        var suspensions = chat is NativeCSharpChatSession { Host: not null, KernelEvents: KernelEventLog log }
            ? log.PendingSuspensions : [];
        foreach (var message in RestoreTimeline(session.History, chat.CurrentModel, suspensions))
            _timeline.RestoreMessage(message);
        _timeline.Flush();
        _activity = chat.Activity;
        _connection = chat.Connection;
        _lastOutcome = chat.LastOutcome;
        _queue = QueueItems((chat as IQueuedChatSession)?.PendingQueue);
        _previousRunInterrupted = session.Coordinator.Snapshot.LastResult == TaskResult.Interrupted;
        if (chat is NativeCSharpChatSession native) AttachImageHooks(native);
        _state = Compose(ReadProps());
        _stateBytes = HostProtocol.Serialize(_state);
        chat.Event += OnEvent;
        if (chat is IExecutionModeSession modes) modes.ExecutionModeChanged += OnModeChanged;
        if (chat is NativeCSharpChatSession observed)
        {
            observed.BackgroundCommandsChanged += OnBackgroundCommandsChanged;
            observed.DirectoriesChanged += OnDirectoriesChanged;
            if (observed.KernelEvents is KernelEventLog observedLog)
                observedLog.Appended += OnKernelEventAppended;
        }
        AttachInteraction();
        if (_services.Teams?.ReconcileOrphanSuspensions(this) == true) RefreshState();
        _services.Bridges.Attach(Info.Id, this);
    }

    // 冷启动时历史包含已配对的协议占位结果。只有同批次、同调用的未决审批仍可续写。
    internal static IEnumerable<ChatMessage> RestoreTimeline(SessionHistory history, string? model,
        IReadOnlyList<KernelEvent> suspensions)
    {
        var approvals = suspensions.Where(e => e is { BatchId: not null, Call: not null, Result.Suspension.BeforeApproval: true })
            .ToLookup(e => "native_" + e.BatchId, e => e.Call!.Id, StringComparer.Ordinal);
        var index = 0;
        for (var n = 0; n < history.Entries.Count; n++)
        {
            var entry = history.Entries[n];
            if (!entry.OnCurrentBranch || entry.Message is not { } source ||
                MessageBlockMapper.MapMessage(source, model, $"history-{index + 1}") is not { } message) continue;
            index++;
            if (approvals.Contains(entry.Id))
            {
                var pending = approvals[entry.Id].ToHashSet(StringComparer.Ordinal);
                // 未封口时整条消息由时间线接管，同批已经落定的调用也要带上结果。
                var results = new Dictionary<string, PiMessage>(StringComparer.Ordinal);
                for (var j = n + 1; j < history.Entries.Count; j++)
                {
                    if (history.Entries[j] is not { OnCurrentBranch: true, Message: { Role: "toolResult" } result }) break;
                    if (result.ToolCallId is { } id) results[id] = result;
                }
                var blocks = message.Blocks.ToArray();
                var active = false;
                for (var i = 0; i < blocks.Length; i++)
                {
                    if (blocks[i] is not ToolCallBlock tool) continue;
                    if (pending.Contains(tool.ToolCallId))
                    {
                        blocks[i] = tool with { Status = ToolCallStatus.Running };
                        active = true;
                    }
                    else if (results.TryGetValue(tool.ToolCallId, out var result))
                    {
                        blocks[i] = tool with
                        {
                            Status = result.IsError == true ? ToolCallStatus.Failed : ToolCallStatus.Completed,
                            Output = string.Concat(result.Content.OfType<PiTextBlock>().Select(t => t.Text)),
                            IsErrorOutput = result.IsError == true
                        };
                    }
                }
                if (active) message = message with { Blocks = blocks, IsComplete = false };
            }
            yield return message;
        }
    }

    public PersistentSession Session { get; }

    public HostSessionInfo Info { get; private set; }

    /// <summary>本次装载的标识；卸载后重新装载会换一个，旧序号随之作废。</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public int SubscriberCount { get { lock (_gate) return _subscribers.Count; } }
    internal bool HasBrowserSubscribers { get { lock (_gate) return _externalSubscribers > 0 || _mobileSubscribers > 0; } }
    CancellationToken IBrowserSessionCommands.Lifetime => _lifetime.Token;
    Task IBrowserSessionCommands.SendBrowserAsync(HostSendArgs args) => SendAsync(BrowserExtensionClient, args);

    public event Action<SessionEvent>? TimelineChanged;
    public event Action<HostSessionState>? BrowserStateChanged;

    BrowserSessionView IBrowserSessionCommands.ReadBrowserView(Func<long> readSequence)
    {
        // 快照和增量在同一位置切分，避免把已包含的 delta 再追加一次，或漏掉快照之后的 delta。
        lock (_gate)
            return new(_timeline.Timeline.Select(entry => entry.Message).OfType<ChatMessage>().ToArray(), readSequence(), _state);
    }

    private void ApplyTimelineLocked(SessionEvent e)
    {
        _timeline.Apply(e);
        TimelineChanged?.Invoke(e);
    }

    // 浏览器订阅与桌面订阅一样保活。不能长期 Pin，否则空闲会话也会被上报为忙。
    IDisposable IBrowserSessionCommands.SubscribeBrowser()
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            _externalSubscribers++;
            RetargetLocked();
        }
        return new Release(() =>
        {
            lock (_gate)
            {
                _externalSubscribers--;
                if (_closed || _externalSubscribers > 0) return;
                RetargetLocked();
            }
            _maybeIdle(this);
        });
    }

    public HostSessionState State { get { lock (_gate) return _state; } }

    /// <summary>在跑、有排队、有待批或待答、或被命令钉住时不卸载。</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
                return _pins > 0 || _state.Busy || _queue.Count > 0 || _state.BackgroundCommands.Count > 0 || _approvals.Count > 0 ||
                    _dialogs.Count > 0 || _pendingDelegatedTools.Count > 0;
        }
    }

    internal static HostSessionInfo Describe(PersistentSession session) =>
        new(session.Session.Id, session.Project.Id, session.Project.Path, SessionTitles.Display(session.Session),
            BackendCapabilities.StorageId(session.Session.Backend), session.Session.ParentSessionId,
            session.Directories?.Snapshot());

    /// <summary>
    /// 订阅：<paramref name="epoch"/> 与本次装载一致且 <paramref name="since"/> 之后的帧仍在缓冲里就补发，否则给快照。
    /// <paramref name="respond"/> 在锁内调用，保证应答先于补发帧与实时帧进入对端队列。
    /// </summary>
    public async Task SubscribeAsync(IFrameSink sink, string? epoch, long since, Func<HostSubscribeResult, bool> respond,
        CancellationToken cancellationToken)
    {
        // 历史在锁外读：会话可能在自己的锁里引发事件，反过来持本锁读历史会锁序倒置。
        // 读完后若序号已变就重读，保证快照里的历史与 Seq 对应同一时刻。
        HostHistory? history = null;
        long historySeq = -1;
        while (true)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                var resumable = epoch == Epoch && since >= 0 && since <= _seq &&
                                !NeedsDelegationSnapshotLocked(sink, since) &&
                                (since == _seq || _ring.TryPeek(out var oldest) && oldest.Seq <= since + 1);
                if (resumable || history is not null && historySeq == _seq)
                {
                    SubscribeLocked(sink, resumable, since, history, respond);
                    return;
                }
                historySeq = _seq;
            }
            history = await ReadHistoryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void SubscribeLocked(IFrameSink sink, bool resumable, long since, HostHistory? history,
        Func<HostSubscribeResult, bool> respond)
    {
        var replay = new List<byte[]>();
        HostSubscribeResult result;
        if (resumable)
        {
            foreach (var item in _ring)
                if (item.Seq > since) replay.Add(item.Message);
            result = new(Epoch, _seq, null, replay.Count);
        }
        else
        {
            result = new(Epoch, _seq, new HostSnapshot(Info, Epoch, _seq, _state, _timeline.Timeline.ToArray(), history!,
                _approvals.Values.ToArray(), _dialogs.Values.Select(d => d.Dialog).ToArray())
            {
                PendingToolCalls = _pendingDelegatedTools.Values.Where(p => ReferenceEquals(p.Owner, sink))
                    .Select(p => p.Request).ToArray()
            }, 0);
        }

        // 同一连接重复订阅不改变归属。快照与补发入队失败才视为离线。
        if (!respond(result) || replay.Any(message => !sink.TryDeliver(message)))
        {
            _subscribers.Remove(sink);
            DisconnectDelegationsLocked(sink);
            sink.Lagged();
            RetargetLocked();
            return;
        }
        if (!_subscribers.Contains(sink)) _subscribers.Add(sink);
    }

    public void Unsubscribe(IFrameSink sink)
    {
        bool last;
        lock (_gate)
        {
            if (!_subscribers.Remove(sink)) return;
            DisconnectDelegationsLocked(sink);
            last = _subscribers.Count == 0;
            RetargetLocked();
        }
        if (last) _maybeIdle(this);
    }

    /// <summary>命令执行期间钉住会话，防止被闲置卸载。</summary>
    public IDisposable Pin()
    {
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            _pins++;
        }
        return new Release(() =>
        {
            lock (_gate) _pins--;
            _maybeIdle(this);
        });
    }

    private sealed class Release(Action action) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) action();
        }
    }

    private void OnEvent(object? sender, SessionEvent e)
    {
        var delta = e is SessionEvent.TextAppended or SessionEvent.ThinkingAppended or SessionEvent.ToolCallAppended;
        // 在锁外读会话属性：事件可能在会话自己的锁里引发，反过来持本锁读属性会形成锁序倒置。
        var props = delta ? null : ReadProps(e is SessionEvent.MessageFinished or SessionEvent.TurnSettled);
        var settle = false;
        lock (_gate)
        {
            if (_closed) return;
            ApplyTimelineLocked(e);
            if (!delta) TrackActivityLocked(e);
            switch (e)
            {
                case SessionEvent.ActivityChanged changed:
                    _activity = changed.Activity;
                    if (changed.Activity == SessionActivity.Running) _workerPending = true;
                    break;
                case SessionEvent.ConnectionChanged connection:
                    _connection = connection.Connection;
                    break;
                case SessionEvent.QueueChanged queue:
                    _queue = QueueItems(queue);
                    if (queue.QueuedCount > 0 && (props?.BlockedWaitingFor is null || _activity != SessionActivity.Idle))
                        _workerPending = true;
                    break;
                case SessionEvent.QueueCleared:
                    _queue = [];
                    break;
                case SessionEvent.MessageFinished { FinalMessage.Role: MessageRole.User } user:
                    TrackTurnOwnerLocked(user.FinalMessage);
                    break;
                case SessionEvent.ToolCallStatusChanged { Status: ToolCallStatus.Completed or ToolCallStatus.Failed or ToolCallStatus.Cancelled }:
                    _services.Surfaces?.ScheduleReactiveRefresh(Info.Id, Info.ProjectPath, "tool_result");
                    break;
                case SessionEvent.TurnSettled settled:
                    _lastOutcome = settled.Outcome;
                    _timeline.Flush();
                    CloseDialogsLocked();
                    settle = _queue.Count == 0 || settled.Outcome == SessionOutcome.Suspended;
                    break;
            }
            Emit(HostProtocol.Frames.Event, HostProtocol.ToElement<SessionEvent>(e));
            if (props is not null) PublishStateLocked(props);
            if (settle) _settling = SettleAsync();
        }
    }

    /// <summary>终态事件在会话工作线程里派发；等它真正放手再宣布空闲。</summary>
    private async Task SettleAsync()
    {
        await Task.Yield();
        while (Session.Chat.Activity != SessionActivity.Idle && !_lifetime.IsCancellationRequested)
            await Task.Delay(1).ConfigureAwait(false);
        var props = ReadProps(recountUsage: true);
        bool idle;
        lock (_gate)
        {
            if (_closed) return;
            if (Session.Chat.Activity == SessionActivity.Idle) _activity = SessionActivity.Idle;
            if ((_queue.Count == 0 || props.BlockedWaitingFor is not null) && _activity == SessionActivity.Idle)
                _workerPending = false;
            if (!_ringBytesOverridden)
            {
                _maxRingBytes = AdaptiveResourceProfile.HostRingBufferMaxBytes(_liveSessionCount());
                TrimRingLocked();
            }
            PublishStateLocked(props);
            idle = !_state.Busy;
        }
        if (idle)
        {
            ReleaseTurnSlot();
            if (Session.Chat is NativeCSharpChatSession nativeSwitch &&
                nativeSwitch.TakePendingWorkspaceSwitch() is { } handoff &&
                _services.CompleteAiWorkspaceSwitchAsync is { } completeSwitch)
            {
                string? owner;
                lock (_gate) owner = _turnOwner;
                var (steer, queue) = nativeSwitch.DrainPendingQueues();
                _ = Task.Run(() => completeSwitch(this, handoff, owner, steer, queue));
                return;
            }
            if (_services.Teams is { } teams) await teams.SettledAsync(this).ConfigureAwait(false);
            if (_services.Surfaces is { } surfaces) await surfaces.OnTurnSettledAsync(Info.Id, Info.ProjectPath).ConfigureAwait(false);
            _maybeIdle(this);
        }
    }

    internal void EmitNotice(string kind, string text) =>
        Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice(kind, text)));

    private void OnKernelEventAppended(KernelEvent entry)
    {
        if (entry.Kind != "inference-usage" || entry.Usage is not { IsEmpty: false }) return;
        var usage = CountUsage();
        _usage = usage;
        _services.Resources.RecordSessionUsage(Info.Id, usage);
    }

    private IDisposable? _turnSlot;

    private void ReplaceTurnSlot(IDisposable? slot) =>
        Interlocked.Exchange(ref _turnSlot, slot)?.Dispose();

    private void ReleaseTurnSlot() => ReplaceTurnSlot(null);

    private void OnModeChanged(string mode) => RefreshState();

    private void OnDirectoriesChanged(IReadOnlyList<SessionDirectoryBinding> directories)
    {
        lock (_gate) Info = Info with { AdditionalDirectories = directories };
        RefreshState();
    }

    private void OnBackgroundCommandsChanged(IReadOnlyList<NativeCSharpChatSession.BackgroundCommandInfo> commands, string? notice)
    {
        RefreshState();
        if (!string.IsNullOrWhiteSpace(notice))
            Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice("background", notice)));
        // A detached command owns a live worker but not a model turn slot. Re-arm idle eviction only after it exits.
        if (commands.Count == 0) _maybeIdle(this);
    }

    /// <summary>从会话属性重算状态，变了就推。命令执行后与非事件通知后调用。</summary>
    internal void RefreshState()
    {
        var props = ReadProps();
        lock (_gate)
            if (!_closed) PublishStateLocked(props);
    }

    private sealed record Props(string? Model, bool CanSend, string? ThinkingLevel, string? ExecutionMode, string? Title,
        IReadOnlyList<string> Recoverable, string? Plan, IReadOnlyList<HostBackgroundCommand> Background,
        UsageTotals? Usage,
        long? ContextTokens, double? CompactionThreshold, string? BlockedWaitingFor, bool BlocksHumanSend,
        IReadOnlyList<SessionDirectoryBinding> AdditionalDirectories,
        bool IsPlanMode, string? ApprovalLevel, int ActiveSessionOverrides);

    // 用量按整段历史计算；只在消息落定与回合结束时重算，流式与其他边界沿用上次结果。
    private volatile UsageTotals? _usage;

    private Props ReadProps(bool recountUsage = false)
    {
        var chat = Session.Chat;
        var native = chat as NativeCSharpChatSession;
        if (recountUsage || _usage is null)
        {
            _usage = CountUsage();
            _services.Resources.RecordSessionUsage(Info.Id, _usage);
        }
        // 原生 FUMO 会话以内核当前代真实采样为唯一真相源；换代/压缩/重置后未采样返回 null，绝不回退到跨代旧历史。
        var contextTokens = native is not null ? native.LatestPromptTokens : LatestHistoryPromptTokens();
        return new(
            chat.CurrentModel,
            chat.CanSend,
            native?.ThinkingLevel,
            (chat as IExecutionModeSession)?.ExecutionMode,
            Session.Session.Name,
            Session.Coordinator.Snapshot.RecoverableQueue.ToArray(),
            native?.CurrentPlanSnippet,
            native?.BackgroundCommands.Select(c => new HostBackgroundCommand(c.Id, c.Command, c.StartedAt)).ToArray() ?? [],
            _usage,
            contextTokens,
            native?.CompactionThreshold,
            native?.BlockedWaitingFor,
            native?.HasHumanOrApprovalBlock == true,
            native?.SessionDirectories?.Snapshot() ?? [],
            native?.IsPlanModeActive == true,
            native?.CurrentApprovalLevel.ToString(),
            native?.Governance?.ListSessionOverrides().Count ?? 0);
    }

    private long? LatestHistoryPromptTokens()
    {
        try
        {
            var messages = Session.History.CurrentBranchMessages;
            for (var i = messages.Count - 1; i >= 0; i--)
            {
                var m = messages[i];
                if (!string.Equals(m.Role, "assistant", StringComparison.Ordinal) ||
                    m.Usage is not { Input: { } input } usage || input < 0)
                    continue;
                return input + (usage.CacheRead ?? 0) + (usage.CacheWrite ?? 0);
            }
        }
        catch { }
        return null;
    }

    private UsageTotals? CountUsage()
    {
        try { return Session.Coordinator.GetUsage().Session; }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { return null; }
    }

    private HostSessionState Compose(Props props)
    {
        var blocked = !string.IsNullOrWhiteSpace(props.BlockedWaitingFor);
        // 挂起等待协作回复期间允许人类排队，此时模型并未运行，不应因 _queue 非空把会话伪报为 Busy 或锁死发送。
        var busy = _workerPending || _activity != SessionActivity.Idle || (!blocked && _queue.Count > 0) || _maintenance > 0;
        return new(_connection, _activity, _lastOutcome, busy, props.CanSend && !busy && !props.BlocksHumanSend,
            _activity != SessionActivity.Idle || (!blocked && _queue.Count > 0) || _workerPending || blocked, props.Model, props.ThinkingLevel,
            props.ExecutionMode, props.Title, _queue, props.Recoverable, props.Plan, props.Background,
            _previousRunInterrupted, ImagesAllowed(props.Model), ContextWindowFor(props.Model, startProbe: !_closed), props.Usage,
            props.ContextTokens, props.CompactionThreshold, props.BlockedWaitingFor, props.AdditionalDirectories,
            props.IsPlanMode, props.ApprovalLevel, props.ActiveSessionOverrides);
    }

    /// <summary>持锁调用：按序列化结果判断是否变化（记录里的列表按引用比较，不可靠）。</summary>
    private void PublishStateLocked(Props props)
    {
        var state = Compose(props);
        var bytes = HostProtocol.Serialize(state);
        if (bytes.AsSpan().SequenceEqual(_stateBytes)) return;
        _state = state;
        _stateBytes = bytes;
        Emit(HostProtocol.Frames.State, HostProtocol.ToElement(state));
        BrowserStateChanged?.Invoke(state);
    }

    private void Publish(string type, JsonElement payload)
    {
        lock (_gate)
            if (!_closed) Emit(type, payload);
    }

    /// <summary>持锁调用：编号、入缓冲、按序投给每个订阅者；投不进去的订阅者被断开。</summary>
    private void Emit(string type, JsonElement payload, IFrameSink? target = null, string? closedToolCall = null)
    {
        var frame = new HostFrame(Info.Id, Epoch, ++_seq, type, payload) { ClosedToolCall = closedToolCall };
        if (!_ringBytesOverridden && (_seq & 63) == 0)
            _maxRingBytes = AdaptiveResourceProfile.HostRingBufferMaxBytes(_liveSessionCount());
        var message = HostProtocol.Serialize(new HostMessage(HostMessage.FrameKind) { Frame = frame });
        var directed = message;
        if (target is not null)
        {
            // 所有订阅者都要收到同一序号。环和旁观者只拿 v3 已知的状态帧，绝不回放工具执行请求。
            _lastDelegationSeq = frame.Seq;
            var state = new HostFrame(Info.Id, Epoch, frame.Seq, HostProtocol.Frames.State, HostProtocol.ToElement(_state));
            message = HostProtocol.Serialize(new HostMessage(HostMessage.FrameKind) { Frame = state });
        }
        _ring.Enqueue(new(frame.Seq, message));
        _ringBytes += message.Length;
        TrimRingLocked();
        // 同时覆盖实时交互和 K1 恢复、撤回。只通知手机重读，不跨端转发宿主帧正文。
        if (type is HostProtocol.Frames.Approval or HostProtocol.Frames.ApprovalClosed or
            HostProtocol.Frames.Dialog or HostProtocol.Frames.DialogClosed) MobileUiChanged?.Invoke();
        var dropped = false;
        for (var i = _subscribers.Count - 1; i >= 0; i--)
        {
            if (_subscribers[i].TryDeliver(ReferenceEquals(_subscribers[i], target) ? directed : message)) continue;
            var lagging = _subscribers[i];
            _subscribers.RemoveAt(i);
            DisconnectDelegationsLocked(lagging);
            lagging.Lagged();
            dropped = true;
        }
        if (dropped) RetargetLocked();
    }

    private void TrimRingLocked()
    {
        while (_ring.Count > RingCapacity || (_ringBytes > _maxRingBytes && _ring.Count > 1))
        {
            var removed = _ring.Dequeue();
            _ringBytes -= removed.Message.Length;
        }
    }

    private async Task<HostHistory> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        // 原生 FUMO 会话的完整历史即 Native 消息列表，客户端直接零 JSON 还原 SessionHistory，
        // 不再在宿主侧序列化并在 WS 线上传输一份等价的 Pi entries 冗余副本（省去整包 LOH 与一半带宽）。
        if (Session.Chat is NativeCSharpChatSession native)
            return new(HostHistoryHelper.EmptyEntries, native.GetHistoryMessages(), Session.Session.FilePath);
        var entries = await Session.Coordinator.QueryEntriesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!entries.Success || entries.Data is not { } data)
            throw new InvalidOperationException(entries.Error ?? "会话没有返回历史。");
        return new(data.Clone(), [], Session.Session.FilePath);
    }

    private static IReadOnlyList<HostQueueItem> QueueItems(SessionEvent.QueueChanged? queue) =>
        queue is null
            ? []
            : queue.QueuedTexts.Select((text, i) => new HostQueueItem(text, queue.Steering is { } s && i < s.Count && s[i]))
                .ToArray();

    internal void EmitCheckpoint(string workingDirectory, string checkpointId) =>
        Publish(HostProtocol.Frames.Checkpoint, HostProtocol.ToElement(new HostCheckpointNotice(workingDirectory, checkpointId)));

    internal void MarkHostShutdown() => (Session.Chat as NativeCSharpChatSession)?.MarkHostShutdown();

    public async ValueTask DisposeAsync()
    {
        _services.Bridges.Detach(Info.Id, this);
        _services.Surfaces?.OnSessionClosed(Info.Id);
        lock (_gate)
        {
            if (_closed) return;
            DisconnectDelegationsLocked(null);
            Emit(HostProtocol.Frames.Closed, HostProtocol.ToElement(new { }));
            _closed = true;
            _subscribers.Clear();
            _ring.Clear();
            _ringBytes = 0;
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        var chat = Session.Chat;
        chat.Event -= OnEvent;
        if (chat is IExecutionModeSession modes) modes.ExecutionModeChanged -= OnModeChanged;
        if (chat is NativeCSharpChatSession native)
        {
            native.BackgroundCommandsChanged -= OnBackgroundCommandsChanged;
            native.DirectoriesChanged -= OnDirectoriesChanged;
            if (native.KernelEvents is KernelEventLog nativeLog)
                nativeLog.Appended -= OnKernelEventAppended;
        }
        DetachInteraction();
        ReleaseTurnSlot();
        await Session.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
