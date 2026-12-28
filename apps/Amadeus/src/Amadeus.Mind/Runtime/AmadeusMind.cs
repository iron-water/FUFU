using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>宿主送入 Amadeus 的一条对话消息（支持主人类、IM 他人、外部来源与立即打断）。</summary>
public sealed record IncomingMessage(
    string Id,
    string From,
    string Text,
    InboundAuthority Authority = InboundAuthority.Human,
    InboundDelivery Delivery = InboundDelivery.Steer,
    bool IsPrimaryHuman = true,
    DateTimeOffset? Timestamp = null,
    IReadOnlyList<PureImageAttachment>? Images = null,
    bool External = false);

public sealed record MindTurnResult(
    string TurnId,
    long Generation,
    string RawText,
    string InnerThought,
    IReadOnlyList<string> SpokenSegments,
    bool WasInterrupted,
    MemorySearchHit? SurfacedMemory,
    PureUsage? Usage = null)
{
    public bool IsSilent => SpokenSegments.Count == 0;
    public string SpokenText => string.Join("\n", SpokenSegments);
}

/// <summary>宿主感官/语音出口回调：只接收 &lt;say&gt; 内部流式分片与回合终态，不泄露内心独白。</summary>
public interface IMindOutputSink
{
    void OnSayDelta(string turnId, int segmentIndex, string delta) { }
    void OnSayCompleted(string turnId, int segmentIndex, string text) { }
    void OnTurnCompleted(MindTurnResult result) { }
    /// <summary>被打断时由宿主裁决实际说出口的部分（如语音播放进度）；返回 null 使用解析器默认裁决。</summary>
    string? ResolveInterruptedSpeech(string generatedRaw, string streamedSpoken) => null;
}

public sealed record MindOptions
{
    public required PersonaBundle Persona { get; init; }
    public required IPureModelClient ModelClient { get; init; }
    public IPureModelClient? SolitudeModelClient { get; init; }
    public IPureModelClient? HandModelClient { get; init; }
    public Func<IPureToolDispatcher?>? HandToolDispatcherFactory { get; init; }
    public Func<IReadOnlyList<PureToolDefinition>>? HandToolDefinitionsProvider { get; init; }
    public string? ModelId { get; init; }
    public string? SolitudeModelId { get; init; }
    public string? HandModelId { get; init; }
    public string? EventLogPath { get; init; }
    public string? SearchIndexPath { get; init; }
    public string PrimaryHumanName { get; init; } = "他";
    public string SelfName { get; init; } = "Amadeus";
    public IMindClock? Clock { get; init; }
    public AlarmBounds? AlarmBounds { get; init; }
    public GenerationTriggerPolicy? GenerationPolicy { get; init; }
    public string? HandoverInstruction { get; init; }
    public Func<KernelInbound, string?>? CustomInboundLabeler { get; init; }
    public ISolitudeMaterialProvider? SolitudeMaterialProvider { get; init; }
    public IReadOnlyList<IMindPlugin>? Plugins { get; init; }
    public IMindOutputSink? OutputSink { get; init; }
    public int MaxConcurrentHands { get; init; } = 4;
    public int HandDefaultMaxIterations { get; init; } = 16;
    public bool AutoInterruptOnHumanMessage { get; init; } = true;
    public bool EnableSurfacing { get; init; } = true;
    public double SurfacingMinScore { get; init; } = 1.0;
    public double SurfacingMinRarity { get; init; } = 0.85;
    public bool SurfaceWithinCurrentGeneration { get; init; }
    public TimeSpan TimestampGapThreshold { get; init; } = MindTimeFormatter.DefaultGapThreshold;
}

/// <summary>
/// Amadeus 人格与记忆内核主入口：
/// - 单一意识：对话与独处共享同一串行闸门与同一条 FUMO 事件时间线；
/// - 人格内核：锁死 Ring 0 人设与台词样例、&lt;say&gt; 内心/说话流式分流、按时机换代；
/// - 记忆内核：不可变日志真源、SQLite 双字分词可重建搜索索引、心里的事（note）、不可变交接（handover）、浮现与回想；
/// - 常驻循环：Next(来信, 到期的惦记, 闹钟)，对话中被人类插话走 InboundDelivery.Interrupt 立即打断并保留已说出口半句。
/// </summary>
public sealed class AmadeusMind : IDisposable
{
    private readonly MindOptions _options;
    private readonly IMindClock _clock;
    private readonly GenerationTriggerPolicy _generationPolicy;
    private readonly IReadOnlyList<IMindPlugin> _plugins;
    private readonly SemaphoreSlim _consciousnessGate = new(1, 1);
    private readonly Channel<IncomingMessage> _incoming = Channel.CreateUnbounded<IncomingMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _stateGate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource _wakeSignal = new();
    private DateTimeOffset? _lastActivityTime;
    private DateTimeOffset _generationStartedAt;
    private int _turnsInCurrentGeneration;
    private bool _inConversationTurn;
    private bool _disposed;

    public PersonaBundle Persona { get; }
    public KernelEventLog Events { get; }
    public PureCSharpAgentEngine Engine { get; }
    public MindContextRenderer Renderer { get; }
    public NoteStore Notes { get; }
    public AlarmController Alarm { get; }
    public MemorySearchIndex SearchIndex { get; }
    public HandRunner Hands { get; }
    public SolitudeRunner Solitude { get; }

    public event Action<MindTurnResult>? TurnCompleted;
    public event Action<SolitudeResult>? SolitudeCompleted;

    public int TurnsInCurrentGeneration { get { lock (_stateGate) return _turnsInCurrentGeneration; } }
    public DateTimeOffset? LastActivityTime { get { lock (_stateGate) return _lastActivityTime; } }

    public AmadeusMind(MindOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Persona);
        ArgumentNullException.ThrowIfNull(options.ModelClient);

        _options = options;
        Persona = options.Persona;
        _clock = options.Clock ?? SystemMindClock.Instance;
        _generationPolicy = options.GenerationPolicy ?? GenerationTriggerPolicy.Default;
        _plugins = options.Plugins is { Count: > 0 } p ? p.ToArray() : [];
        _generationStartedAt = _clock.Now;

        Events = new KernelEventLog();
        if (!string.IsNullOrWhiteSpace(options.EventLogPath))
            Events.Bind(options.EventLogPath);

        Notes = new NoteStore();
        Alarm = new AlarmController(options.AlarmBounds, _clock.Now);

        var indexPath = options.SearchIndexPath;
        if (string.IsNullOrWhiteSpace(indexPath) && !string.IsNullOrWhiteSpace(options.EventLogPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(options.EventLogPath));
            if (!string.IsNullOrEmpty(dir))
                indexPath = Path.Combine(dir, "memory-index.db");
        }
        SearchIndex = new MemorySearchIndex(indexPath, options.PrimaryHumanName, options.SelfName);

        Hands = new HandRunner(
            () => options.HandModelClient ?? options.ModelClient,
            options.HandToolDispatcherFactory,
            options.HandToolDefinitionsProvider,
            options.HandModelId ?? options.ModelId,
            options.MaxConcurrentHands,
            options.HandDefaultMaxIterations);

        Solitude = new SolitudeRunner(
            Persona,
            options.SolitudeModelClient ?? options.ModelClient,
            options.SolitudeModelId ?? options.ModelId,
            Events,
            Notes,
            Alarm,
            SearchIndex,
            Hands,
            _clock);

        Renderer = new MindContextRenderer(
            _generationPolicy.ForcedKeepRecentTurns,
            options.CustomInboundLabeler,
            BuildCurrentConversationPrefix);

        var hadExistingEvents = Events.Count > 0;
        if (hadExistingEvents)
        {
            Notes.RebuildFromLog(Events);
            Alarm.RestoreFromLog(Events);
            SearchIndex.SyncFromLog(Events);
            RestoreRuntimeCountersFromLog();
        }

        var host = new KernelHost("amadeus-mind", Environment.CurrentDirectory, ToolEffect.All);
        var bus = new CapabilityBus(BuildConversationCapabilities, host);
        Engine = new PureCSharpAgentEngine(bus, options.ModelClient)
        {
            Events = Events,
            Host = host,
            Bus = bus,
            GenerationPrefix = BuildCurrentConversationPrefix,
            HandoverInstruction = () => string.IsNullOrWhiteSpace(options.HandoverInstruction)
                ? HandoverStore.DefaultHandoverInstruction
                : options.HandoverInstruction!,
        };

        // 第一次开口前即挂上持久化渲染器并关闭观察期自动撤回
        Engine.Rendering.Stage(Renderer, observe: false);
        if (hadExistingEvents)
        {
            Engine.RefreshView();
            Renderer.PrepareNextSwitch(GenerationSwitchMode.RestoreCurrentGeneration);
            Engine.ReloadGeneration();
        }
        else
        {
            // 种子代直接激活渲染器并写入 Ring 0 前缀（保持 Generation = 1）
            Renderer.PrepareNextSwitch(GenerationSwitchMode.Clean);
            Engine.ReloadGeneration();
        }
    }

    /// <summary>向常驻循环投递来信；若她正在对话说话且满足打断条件，立刻通过 InboundDelivery.Interrupt 打断。</summary>
    public void EnqueueMessage(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();

        var shouldInterrupt = message.Delivery == InboundDelivery.Interrupt ||
                              (_options.AutoInterruptOnHumanMessage && message.Authority == InboundAuthority.Human && !message.External);
        if (shouldInterrupt && TryInterruptActiveTurn(message))
            return;

        _incoming.Writer.TryWrite(message);
        SignalWake();
    }

    /// <summary>如果当前正在执行对话回合，直接向 FUMO 内核投递 Interrupt 事件以立即打断在途流。</summary>
    public bool TryInterruptActiveTurn(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_stateGate)
        {
            if (!_inConversationTurn) return false;
        }

        var inbound = new KernelInbound(
            message.Id,
            message.From,
            message.Text,
            message.Authority,
            InboundDelivery.Interrupt,
            External: message.External)
        {
            Images = message.Images,
        };
        Events.DeliverInbound(inbound);
        return true;
    }

    /// <summary>执行一次完整对话回合（包含按时机自动换代、时间戳与浮现注记、&lt;say&gt; 流式分流、插件钩子与索引同步）。</summary>
    public async Task<MindTurnResult> ConverseAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfDisposed();

        await _consciousnessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ConverseUnderLockAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _consciousnessGate.Release();
        }
    }

    /// <summary>显式触发一次换代（写不可变 handover → 重建前缀 → 切换视图 → 通知插件）。</summary>
    public async Task<HandoverRecord?> SwitchGenerationAsync(
        string reason = "manual",
        bool keepRecentTurns = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _consciousnessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SwitchGenerationUnderLockAsync(reason, keepRecentTurns, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _consciousnessGate.Release();
        }
    }

    /// <summary>执行一次独处周期；如果她有话想对人类说，自动转交给对话通道。</summary>
    public async Task<(SolitudeResult Solitude, MindTurnResult? Conversation)> RunSolitudeOnceAsync(
        ExternalMaterial? explicitMaterial = null,
        MindNote? dueReminder = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _consciousnessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var solitude = await RunSolitudeUnderLockAsync(explicitMaterial, dueReminder, cancellationToken).ConfigureAwait(false);
            MindTurnResult? followUp = null;
            if (!string.IsNullOrWhiteSpace(solitude.MessageToHuman))
            {
                var handoff = new IncomingMessage(
                    Id: $"solitude-handoff:{solitude.EventSequence}",
                    From: "solitude",
                    Text: $"你刚才独处时看了「{solitude.Material.Title}」，想跟他说：{solitude.MessageToHuman}",
                    Authority: InboundAuthority.Host,
                    Delivery: InboundDelivery.Wake,
                    IsPrimaryHuman: false,
                    Timestamp: _clock.Now);
                followUp = await ConverseUnderLockAsync(handoff, cancellationToken).ConfigureAwait(false);
            }
            return (solitude, followUp);
        }
        finally
        {
            _consciousnessGate.Release();
        }
    }

    /// <summary>
    /// 常驻主循环：while (alive) { Next(来信, 到期的惦记, 闹钟) }。
    /// 任意时刻只有一个意识在跑（对话和独处严格串行）。
    /// </summary>
    public async Task RunResidentLoopAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var loopToken = loopCts.Token;
        var nextAlarmAt = _clock.Now + Alarm.CurrentInterval;

        while (!loopToken.IsCancellationRequested)
        {
            // 1. 优先排空已到达的来信
            if (_incoming.Reader.TryRead(out var readyMessage))
            {
                await ConverseAsync(readyMessage, loopToken).ConfigureAwait(false);
                nextAlarmAt = _clock.Now + Alarm.CurrentInterval;
                continue;
            }

            // 2. 检查是否已有到期的惦记
            var now = _clock.Now;
            Notes.SyncFromLog(Events);
            var dueReminders = Notes.GetDueReminders(now);
            if (dueReminders.Count > 0)
            {
                var due = dueReminders[0];
                Notes.MarkReminderTriggered(Events, due);
                var (sol, _) = await RunSolitudeOnceAsync(dueReminder: due, cancellationToken: loopToken).ConfigureAwait(false);
                nextAlarmAt = _clock.Now + sol.NextAlarmInterval;
                continue;
            }

            // 3. 检查闹钟是否已到点
            if (now >= nextAlarmAt)
            {
                var (sol, _) = await RunSolitudeOnceAsync(cancellationToken: loopToken).ConfigureAwait(false);
                nextAlarmAt = _clock.Now + sol.NextAlarmInterval;
                continue;
            }

            // 4. 等待三者中最早到达的一个：来信 / 下一个到期惦记 / 闹钟
            var nextDue = Notes.GetNextScheduledDueTime();
            var wakeTarget = nextDue is { } d && d < nextAlarmAt ? d : nextAlarmAt;
            var waitDuration = wakeTarget - now;
            if (waitDuration < TimeSpan.Zero) waitDuration = TimeSpan.Zero;

            CancellationToken wakeToken;
            lock (_stateGate)
            {
                if (_disposed) break;
                wakeToken = _wakeSignal.Token;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(loopToken, wakeToken);

            var readTask = _incoming.Reader.WaitToReadAsync(linked.Token).AsTask();
            var delayTask = _clock.DelayAsync(waitDuration, linked.Token);
            try
            {
                await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!loopToken.IsCancellationRequested)
            {
                // 被新来信或闹钟重置信号唤醒，继续主循环判断
            }
            finally
            {
                linked.Cancel();
            }
        }
    }

    private async Task<MindTurnResult> ConverseUnderLockAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        var now = message.Timestamp ?? _clock.Now;
        var prevTime = _lastActivityTime;

        // 1. 安静超过阈值（默认 30 分钟）且当前代已有对话：先自然换代再回应
        if (prevTime is { } prev &&
            now - prev >= _generationPolicy.QuietDuration &&
            _turnsInCurrentGeneration > 0)
        {
            await SwitchGenerationUnderLockAsync("quiet-timeout", keepRecentTurns: false, cancellationToken).ConfigureAwait(false);
        }

        // 2. 索引追平 + 浮现（用原话搜最相关且够罕见的一条往事）
        SearchIndex.SyncFromLog(Events);
        MemorySearchHit? surfaced = null;
        if (_options.EnableSurfacing && !string.IsNullOrWhiteSpace(message.Text))
        {
            surfaced = SearchIndex.SurfaceBest(
                message.Text,
                excludeGeneration: _options.SurfaceWithinCurrentGeneration ? null : Events.CurrentGeneration,
                minScore: _options.SurfacingMinScore,
                minRarity: _options.SurfacingMinRarity);
        }

        var turnId = Guid.NewGuid().ToString("N");
        var beforeCtx = new BeforeSpeakContext(turnId, Events.CurrentGeneration, message, surfaced, now);
        var anchorHints = new List<string>();
        foreach (var plugin in _plugins)
        {
            try
            {
                var hint = await plugin.OnBeforeSpeakAsync(beforeCtx, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hint)) anchorHints.Add(hint.Trim());
            }
            catch (Exception ex)
            {
                LogPluginError(plugin.Id, "OnBeforeSpeak", ex);
            }
        }

        // 3. 构造单独一条 OriginKernelNote（时间戳 + 浮现 + 插件锚定），放在原话前面，保持原话干净
        var noteLines = new List<string>
        {
            MindTimeFormatter.FormatInputTimeLine(now, prevTime, someoneSpeaking: true, _options.TimestampGapThreshold),
        };
        if (surfaced is not null)
            noteLines.Add(surfaced.FormatAsSurfacing());
        foreach (var hint in anchorHints)
            noteLines.Add(hint);

        var turnMessages = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, string.Join("\n", noteLines))
            {
                Origin = PureAgentMessage.OriginKernelNote,
            }
        };

        var isDirectPrimaryHuman = message is { IsPrimaryHuman: true, Authority: InboundAuthority.Human, External: false };
        if (isDirectPrimaryHuman)
        {
            turnMessages.Add(new PureAgentMessage(PureAgentRole.User, message.Text, Images: message.Images));
        }
        else
        {
            // 非主人类消息（宿主提醒、IM 他人、外部资料等）走 Wake 经 FUMO 入站核验与 LabelInbound 封装
            Events.DeliverInbound(new KernelInbound(
                message.Id,
                message.From,
                message.Text,
                message.Authority,
                InboundDelivery.Wake,
                External: message.External)
            {
                Images = message.Images,
            });
        }

        var catalog = Engine.Bus!.Catalog();
        var defs = catalog.Select(d => d.Definition).ToArray();
        var names = defs.Select(d => d.Name).ToArray();

        // 4. 流式解析 <say> 分流并挂载 OnInterrupted 回调
        var sink = _options.OutputSink;
        var parser = new SayStreamParser(
            onSayDelta: (idx, delta) => sink?.OnSayDelta(turnId, idx, delta),
            onSayCompleted: (idx, text) => sink?.OnSayCompleted(turnId, idx, text));
        var wasInterrupted = false;
        var appendedAssistantMessages = new List<PureAgentMessage>();

        var callbacks = new NativeAgentCallbacks
        {
            Stream = new ModelStreamCallbacks
            {
                OnTextDelta = delta => parser.Feed(delta),
                OnRestart = () => parser.Reset(),
                OnRetry = (_, _, _, _) => parser.Reset(),
            },
            OnInterrupted = generatedRaw =>
            {
                wasInterrupted = true;
                var partial = SayStreamParser.BuildInterruptedContent(
                    generatedRaw,
                    sink is null ? null : sink.ResolveInterruptedSpeech);
                parser.ResetAfterInterrupt();
                return partial;
            },
            OnMessageAppended = msg =>
            {
                if (msg.Role == PureAgentRole.Assistant)
                {
                    if (msg.Interrupted) wasInterrupted = true;
                    appendedAssistantMessages.Add(msg);
                }
            },
        };

        lock (_stateGate) _inConversationTurn = true;
        PureAgentTurnResult engineResult;
        try
        {
            engineResult = await Engine.RunObservedTurnAsync(
                new PureModelRequest(turnMessages, names, _options.ModelId, defs),
                callbacks,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateGate) _inConversationTurn = false;
        }

        // 如果是非流式客户端，补一次完整解析通知
        var rawFinal = engineResult.Response.Text ?? string.Empty;
        var finalParsed = parser.Complete();
        if (string.IsNullOrEmpty(finalParsed.Raw) && !string.IsNullOrEmpty(rawFinal))
        {
            finalParsed = SayStreamParser.Parse(rawFinal);
            for (var i = 0; i < finalParsed.SpokenSegments.Count; i++)
            {
                sink?.OnSayDelta(turnId, i, finalParsed.SpokenSegments[i]);
                sink?.OnSayCompleted(turnId, i, finalParsed.SpokenSegments[i]);
            }
        }

        Notes.SyncFromLog(Events);
        SearchIndex.SyncFromLog(Events);

        lock (_stateGate)
        {
            _lastActivityTime = _clock.Now;
            _turnsInCurrentGeneration++;
        }

        var result = new MindTurnResult(
            turnId,
            Events.CurrentGeneration,
            rawFinal,
            finalParsed.InnerThought,
            finalParsed.SpokenSegments,
            wasInterrupted,
            surfaced,
            engineResult.Usage);

        sink?.OnTurnCompleted(result);
        TurnCompleted?.Invoke(result);

        var afterCtx = new AfterSpeakContext(result, Events, _clock.Now);
        foreach (var plugin in _plugins)
        {
            try
            {
                await plugin.OnAfterSpeakAsync(afterCtx, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPluginError(plugin.Id, "OnAfterSpeak", ex);
            }
        }

        // 5. 连续对话达到本代轮次上限（默认 40 轮）时，在回合结束后自然换代
        if (_turnsInCurrentGeneration >= _generationPolicy.MaxTurnsPerGeneration && !cancellationToken.IsCancellationRequested)
        {
            await SwitchGenerationUnderLockAsync("max-turns", keepRecentTurns: false, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<HandoverRecord?> SwitchGenerationUnderLockAsync(
        string reason,
        bool keepRecentTurns,
        CancellationToken cancellationToken)
    {
        var previousGen = Events.CurrentGeneration;
        var beforeCtx = new GenerationSwitchContext(previousGen, previousGen, reason, null, Events, _clock.Now);
        foreach (var plugin in _plugins)
        {
            try
            {
                await plugin.OnBeforeGenerationSwitchAsync(beforeCtx, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPluginError(plugin.Id, "OnBeforeGenerationSwitch", ex);
            }
        }

        HandoverRecord? handover = null;
        if (Events.Frame is not null && _turnsInCurrentGeneration > 0)
        {
            handover = await HandoverStore.WriteViaForkAsync(Engine, _options.HandoverInstruction, cancellationToken)
                .ConfigureAwait(false);
        }

        Notes.SyncFromLog(Events);
        lock (_stateGate)
        {
            _generationStartedAt = _clock.Now;
            _turnsInCurrentGeneration = 0;
        }

        Renderer.PrepareNextSwitch(
            keepRecentTurns ? GenerationSwitchMode.CarryRecentTurns : GenerationSwitchMode.Clean,
            _generationPolicy.ForcedKeepRecentTurns);
        Engine.ReloadGeneration();
        SearchIndex.SyncFromLog(Events);

        var afterCtx = new GenerationSwitchContext(previousGen, Events.CurrentGeneration, reason, handover, Events, _clock.Now);
        foreach (var plugin in _plugins)
        {
            try
            {
                await plugin.OnAfterGenerationSwitchAsync(afterCtx, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogPluginError(plugin.Id, "OnAfterGenerationSwitch", ex);
            }
        }

        return handover;
    }

    private async Task<SolitudeResult> RunSolitudeUnderLockAsync(
        ExternalMaterial? explicitMaterial,
        MindNote? dueReminder,
        CancellationToken cancellationToken)
    {
        var now = _clock.Now;
        Notes.SyncFromLog(Events);
        var material = explicitMaterial
            ?? (dueReminder is not null
                ? new ExternalMaterial("reminder", $"到点的惦记 [{dueReminder.Id}]", $"{dueReminder.What}（原定：{dueReminder.When}）", now, dueReminder.Id)
                : await PickSolitudeMaterialAsync(now, cancellationToken).ConfigureAwait(false));

        var result = await Solitude.RunAsync(material, _lastActivityTime, cancellationToken).ConfigureAwait(false);
        lock (_stateGate) _lastActivityTime = _clock.Now;
        SolitudeCompleted?.Invoke(result);
        return result;
    }

    private async Task<ExternalMaterial> PickSolitudeMaterialAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hookCtx = new SolitudeHookContext(now, Notes.AlwaysRemember, Notes.PendingReminders, Events);
        foreach (var plugin in _plugins)
        {
            try
            {
                if (await plugin.OnSolitudeAsync(hookCtx, cancellationToken).ConfigureAwait(false) is { } fromPlugin)
                    return fromPlugin;
            }
            catch (Exception ex)
            {
                LogPluginError(plugin.Id, "OnSolitude", ex);
            }
        }

        if (_options.SolitudeMaterialProvider is { } provider)
        {
            var req = new SolitudeMaterialRequest(now, Notes.AlwaysRemember, Notes.PendingReminders);
            if (await provider.PickMaterialAsync(req, cancellationToken).ConfigureAwait(false) is { } fromProvider)
                return fromProvider;
        }

        if (Notes.PendingReminders.Count > 0)
        {
            var note = Notes.PendingReminders[0];
            return new ExternalMaterial("reminder", $"惦记着的事 [{note.Id}]", $"{note.What}（{note.When}）", now, note.Id);
        }

        var recentHandover = HandoverStore.ReadRecent(Events, 1).FirstOrDefault();
        if (recentHandover is not null)
            return new ExternalMaterial("recent-handover", $"第 {recentHandover.Generation} 代的交接回顾", recentHandover.Text, now, $"handover:{recentHandover.Sequence}");

        return new ExternalMaterial("ambient", "当前状态", $"现在是 {now:yyyy年M月d日 HH:mm}，暂时没有新的外部材料。", now);
    }

    private PureAgentMessage BuildCurrentConversationPrefix()
    {
        Notes.SyncFromLog(Events);
        var recentHandovers = HandoverStore.ReadRecent(Events, _generationPolicy.MaxPrefixHandovers);
        return PersonaPromptBuilder.BuildConversationPrefix(
            Persona,
            _generationStartedAt,
            Notes.AlwaysRemember,
            Notes.PendingReminders,
            recentHandovers);
    }

    private IEnumerable<Capability> BuildConversationCapabilities() =>
    [
        Notes.CreateCapability(Events, _clock),
        SearchIndex.CreateRememberCapability(Events),
        RecallCapability.For(Events),
        Hands.CreateCapability(Events),
        Alarm.CreateCapability(Events),
    ];

    private void RestoreRuntimeCountersFromLog()
    {
        var all = Events.Read();
        if (all.Count == 0) return;

        var currentGen = Events.CurrentGeneration;
        var turns = 0;
        DateTimeOffset? lastTime = null;
        DateTimeOffset? genStart = null;
        foreach (var e in all)
        {
            if (e.Timestamp is { } ts)
            {
                if (e.Kind is "message" or SolitudeRunner.EventKind)
                    lastTime = ts;
                if (e.Kind == "generation" && e.Generation == currentGen)
                    genStart = ts;
            }
            if (e.Generation == currentGen && e.Kind == "message" &&
                e.Message is { Role: PureAgentRole.User } m &&
                !PromptSectionEngine.IsKernelNote(m))
            {
                turns++;
            }
        }
        _lastActivityTime = lastTime;
        _generationStartedAt = genStart ?? lastTime ?? _clock.Now;
        _turnsInCurrentGeneration = turns;
    }

    private void LogPluginError(string pluginId, string hook, Exception error)
    {
        var payload = JsonSerializer.SerializeToElement(new { pluginId, hook, error = error.Message });
        Events.Append(new("plugin-error", Detail: $"插件 {pluginId}.{hook} 失败：{error.Message}") { Payload = payload });
    }

    private void SignalWake()
    {
        CancellationTokenSource? old = null;
        lock (_stateGate)
        {
            if (_disposed) return;
            old = _wakeSignal;
            _wakeSignal = new CancellationTokenSource();
        }
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { old.Dispose(); }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        CancellationTokenSource? wake;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            wake = _wakeSignal;
        }
        try { _disposeCts.Cancel(); } catch { }
        try { wake.Cancel(); } catch { }
        try { wake.Dispose(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
        _incoming.Writer.TryComplete();
        Hands.Dispose();
        SearchIndex.Dispose();
        _consciousnessGate.Dispose();
    }
}
