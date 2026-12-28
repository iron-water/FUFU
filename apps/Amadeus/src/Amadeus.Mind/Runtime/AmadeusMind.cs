using System.Text.Json;
using System.Threading.Channels;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>宿主送入 Amadeus 的一条来信（主人私聊、群聊、IM 他人、外部来源、手的回报与立即打断）。</summary>
public sealed record IncomingMessage(
    string Id,
    string From,
    string Text,
    InboundAuthority Authority = InboundAuthority.Human,
    InboundDelivery Delivery = InboundDelivery.Steer,
    bool IsOwner = true,
    DateTimeOffset? Timestamp = null,
    IReadOnlyList<PureImageAttachment>? Images = null,
    bool External = false,
    ChatPlace? Place = null)
{
    /// <summary>是有人在说话，不是手的回报或宿主提醒。</summary>
    internal bool IsSomeone => Authority is not (InboundAuthority.Agent or InboundAuthority.Host);

    /// <summary>是否由已授权（主人私聊发起）的手返回。</summary>
    internal bool FromAuthorizedHand { get; init; }

    internal ChatPlace EffectivePlace(ChatPlace ownerPlace) => Place ?? ownerPlace;

    internal bool IsOwnerPrivate(ChatPlace ownerPlace) =>
        IsOwner && Authority == InboundAuthority.Human && !External && EffectivePlace(ownerPlace).Kind == PlaceKind.Private;
}

public sealed record MindTurnResult(
    string TurnId,
    long Generation,
    string RawText,
    string InnerThought,
    IReadOnlyList<Utterance> SpokenSegments,
    bool WasInterrupted,
    MemorySearchHit? SurfacedMemory,
    PureUsage? Usage = null,
    // 没人说话、自己醒来时眼前放的东西
    ExternalMaterial? Material = null,
    // 这一轮没跑成的原因；她没有回话不等于她选择沉默
    string? Error = null)
{
    public bool IsSilent => SpokenSegments.Count == 0;
    public string SpokenText => string.Join("\n", SpokenSegments.Select(s => s.Text));
}

/// <summary>宿主感官/语音出口回调：只接收 &lt;say&gt; 内部流式分片与回合终态，不泄露内心独白。</summary>
public interface IMindOutputSink
{
    void OnSayDelta(string turnId, int segmentIndex, Utterance delta) { }
    void OnSayCompleted(string turnId, int segmentIndex, Utterance utterance) { }
    void OnTurnCompleted(MindTurnResult result) { }
    /// <summary>被打断时由宿主裁决实际说出口的部分（如语音播放进度）；返回 null 使用解析器默认裁决。</summary>
    string? ResolveInterruptedSpeech(string generatedRaw, string streamedSpoken) => null;
}

public sealed record MindOptions
{
    public required PersonaBundle Persona { get; init; }
    public required IPureModelClient ModelClient { get; init; }
    public IPureModelClient? HandModelClient { get; init; }
    public Func<IPureToolDispatcher?>? HandToolDispatcherFactory { get; init; }
    public Func<IReadOnlyList<PureToolDefinition>>? HandToolDefinitionsProvider { get; init; }
    public string? ModelId { get; init; }
    public string? HandModelId { get; init; }
    public string? EventLogPath { get; init; }
    public string? SearchIndexPath { get; init; }
    public string PrimaryHumanName { get; init; } = "他";
    public string SelfName { get; init; } = "Amadeus";
    /// <summary>和主人的私聊场合；没人说话、自己醒来时的默认出口。</summary>
    public ChatPlace OwnerPlace { get; init; } = ChatPlaceRules.DefaultOwnerPlace;
    /// <summary>目前已知的全部场合列表（用于 &lt;say to="名字"&gt; 解析与前缀展示）。</summary>
    public Func<IReadOnlyList<ChatPlace>>? Places { get; init; }
    /// <summary>她所在的地方：这台电脑、他能从哪里找到她、她能派人做什么。换代时取一次，整代不变。</summary>
    public Func<string?>? Place { get; init; }
    /// <summary>此刻：他在不在电脑前、屏幕锁没锁、前台是什么程序。每次醒来前取一次，变了才告诉她。</summary>
    public Func<string?>? Scene { get; init; }
    public IMindClock? Clock { get; init; }
    public MindTuning? Tuning { get; init; }
    public AlarmBounds? AlarmBounds { get; init; }
    public GenerationTriggerPolicy? GenerationPolicy { get; init; }
    /// <summary>返回 true 时暂停自己醒来（例如超过每日 token 上限）；主人私聊仍照常处理。</summary>
    public Func<bool>? SuppressAutonomousWake { get; init; }
    public string? HandoverInstruction { get; init; }
    public Func<KernelInbound, string?>? CustomInboundLabeler { get; init; }
    public IIdleMaterialProvider? IdleMaterialProvider { get; init; }
    public IReadOnlyList<IMindPlugin>? Plugins { get; init; }
    public IMindOutputSink? OutputSink { get; init; }
    public int MaxConcurrentHands { get; init; } = 4;
    public int HandDefaultMaxIterations { get; init; } = 16;
    public bool AutoInterruptOnHumanMessage { get; init; } = true;
    public bool EnableSurfacing { get; init; } = true;
    public double SurfacingMinScore { get; init; } = 1.0;
    public double SurfacingMinRarity { get; init; } = 0.85;
    public TimeSpan TimestampGapThreshold { get; init; } = MindTuning.Default.TimeMentionGap;
    /// <summary>断网等失败之后，隔多久再自己醒来或换代。来信不受影响，照常处理。</summary>
    public TimeSpan ErrorBackoff { get; init; } = MindTuning.Default.ErrorBackoff;
}

/// <summary>
/// Amadeus 人格与记忆内核主入口：
/// - 只有一种运行状态：来信、手的回报、到期的惦记、闹钟只是叫醒她的原因不同，都进同一个上下文，说不说话由她决定；
/// - 人格内核：锁死 Ring 0 人设与台词样例、&lt;say&gt; 内心/说话流式分流、按时机换代；
/// - 记忆内核：不可变日志真源（内存只留当前代）、可重建搜索索引、心里的事（note）、不可变交接（handover）、浮现与回想；
/// - 环境：所在的地方进前缀，此刻与时间只在变了的时候补一句。
/// </summary>
public sealed class AmadeusMind : IDisposable
{
    public const string MaterialEventKind = "material";
    public const string ErrorEventKind = "mind-error";

    private readonly MindOptions _options;
    private readonly MindTuning _tuning;
    private readonly IMindClock _clock;
    private readonly GenerationTriggerPolicy _generationPolicy;
    private readonly IReadOnlyList<IMindPlugin> _plugins;
    private readonly SemaphoreSlim _consciousnessGate = new(1, 1);
    private readonly Channel<IncomingMessage> _priorityIncoming = Channel.CreateUnbounded<IncomingMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<IncomingMessage> _incoming = Channel.CreateUnbounded<IncomingMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly HashSet<string> _shownMaterials = new(StringComparer.Ordinal);

    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, bool> _cutIns = new(StringComparer.Ordinal); // 本轮插进来的话 -> 是否已进日志
    private readonly List<string> _pendingDeliveryNotices = [];
    private List<HandoverRecord> _handovers = [];
    private DateTimeOffset _generationStartedAt;
    private DateTimeOffset? _lastTalkAt;
    private DateTimeOffset? _lastTimeShown;
    private string? _lastPlaceId;
    private ChatPlace? _activePlace;
    private bool _canDispatchHand;
    private int _turns;
    private bool _talked;
    private bool _awake;
    private bool _disposed;

    public PersonaBundle Persona { get; }
    public KernelEventLog Events { get; }
    public PureCSharpAgentEngine Engine { get; }
    public MindContextRenderer Renderer { get; }
    public NoteStore Notes { get; }
    public AlarmController Alarm { get; }
    public MemorySearchIndex SearchIndex { get; }
    public HandRunner Hands { get; }

    public event Action<MindTurnResult>? TurnCompleted;

    public int TurnsInCurrentGeneration { get { lock (_stateGate) return _turns; } }
    /// <summary>上一次有人和她说话的时间。她自己醒来不算。</summary>
    public DateTimeOffset? LastTalkAt { get { lock (_stateGate) return _lastTalkAt; } }
    /// <summary>她此刻正醒着处理的场合（不在回合中时为 null）。</summary>
    public ChatPlace? ActivePlace { get { lock (_stateGate) return _awake ? _activePlace : null; } }

    /// <summary>向下一轮开头注入一条宿主提示（如发送失败、主人钉住/放下某件事）。</summary>
    public void AddPendingNotice(string notice)
    {
        if (string.IsNullOrWhiteSpace(notice)) return;
        lock (_stateGate) _pendingDeliveryNotices.Add(notice.Trim());
    }

    public AmadeusMind(MindOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Persona);
        ArgumentNullException.ThrowIfNull(options.ModelClient);

        _options = options;
        _tuning = options.Tuning ?? MindTuning.Default;
        Persona = options.Persona;
        _clock = options.Clock ?? SystemMindClock.Instance;
        _generationPolicy = options.GenerationPolicy ?? _tuning.ToGenerationPolicy();
        _plugins = options.Plugins is { Count: > 0 } p ? p.ToArray() : [];
        _generationStartedAt = _clock.Now;

        Events = new KernelEventLog { CurrentGenerationOnly = true };
        if (!string.IsNullOrWhiteSpace(options.EventLogPath))
            Events.Bind(options.EventLogPath);

        Notes = new NoteStore();
        Alarm = new AlarmController(options.AlarmBounds ?? _tuning.ToAlarmBounds(), _clock.Now);
        Hands = new HandRunner(
            () => options.HandModelClient ?? options.ModelClient,
            options.HandToolDispatcherFactory,
            options.HandToolDefinitionsProvider,
            options.HandModelId ?? options.ModelId,
            options.MaxConcurrentHands,
            options.HandDefaultMaxIterations);

        var indexPath = options.SearchIndexPath;
        if (string.IsNullOrWhiteSpace(indexPath) && !string.IsNullOrWhiteSpace(options.EventLogPath) &&
            Path.GetDirectoryName(Path.GetFullPath(options.EventLogPath)) is { Length: > 0 } dir)
            indexPath = Path.Combine(dir, "memory-index.db");
        SearchIndex = new MemorySearchIndex(indexPath, options.PrimaryHumanName, options.SelfName);

        Renderer = new MindContextRenderer(
            _generationPolicy.ForcedKeepRecentTurns,
            options.CustomInboundLabeler,
            BuildPrefix);

        var resumed = Events.Count > 0;
        if (resumed)
        {
            RestoreState();
            SearchIndex.SyncFromLog(Events);
        }
        else _lastTimeShown = _generationStartedAt;

        var host = new KernelHost("amadeus-mind", Environment.CurrentDirectory, ToolEffect.All);
        var bus = new CapabilityBus(BuildCapabilities, host);
        Engine = new PureCSharpAgentEngine(bus, options.ModelClient)
        {
            Events = Events,
            Host = host,
            Bus = bus,
            GenerationPrefix = BuildPrefix,
            GenerationState = CaptureState,
            HandoverInstruction = () => string.IsNullOrWhiteSpace(options.HandoverInstruction)
                ? HandoverStore.DefaultHandoverInstruction
                : options.HandoverInstruction!,
        };

        // 第一次开口前就挂上渲染器并关闭观察期。重启算一次换代，但带着当前代全部原文；新生时只写入 Ring 0 前缀。
        Engine.Rendering.Stage(Renderer, observe: false);
        if (resumed) Engine.RefreshView();
        Renderer.PrepareNextSwitch(resumed ? GenerationSwitchMode.RestoreCurrentGeneration : GenerationSwitchMode.Clean);
        Engine.ReloadGeneration();

        foreach (var abandoned in Hands.AbandonOpen(Events)) OnHandReturned(abandoned);
    }

    /// <summary>投递一条来信。只有同一个场合的话才能打断她；主人私聊在排队时优先于群聊消息。</summary>
    public void EnqueueMessage(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var place = message.EffectivePlace(_options.OwnerPlace);
        var interrupt = message.Delivery == InboundDelivery.Interrupt ||
                        (_options.AutoInterruptOnHumanMessage && message.Authority == InboundAuthority.Human && !message.External);
        if (interrupt && TryCutIn(message))
            return;

        if (message.IsOwner && place.Kind == PlaceKind.Private)
            _priorityIncoming.Writer.TryWrite(message);
        else
            _incoming.Writer.TryWrite(message);
    }

    /// <summary>她正醒着且来信与当前轮次属于同一个场合时，把话插进当前这一轮；不同场合返回 false，绝不跨场合打断。</summary>
    public bool TryCutIn(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var place = message.EffectivePlace(_options.OwnerPlace);
        lock (_stateGate)
        {
            if (!_awake || _activePlace is null || !string.Equals(_activePlace.Id, place.Id, StringComparison.Ordinal))
                return false;
            _cutIns[message.Id] = false;
            if (message.IsSomeone) { _talked = true; _lastTalkAt = message.Timestamp ?? _clock.Now; }
        }
        try
        {
            Events.DeliverInbound(ToInbound(message, InboundDelivery.Interrupt));
        }
        finally
        {
            lock (_stateGate) if (_cutIns.ContainsKey(message.Id)) _cutIns[message.Id] = true;
        }
        return true;
    }

    /// <summary>有人说话，或手回来了。</summary>
    public Task<MindTurnResult> ConverseAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ExclusiveAsync(ct => TurnUnderLockAsync(message, null, ct), cancellationToken);
    }

    /// <summary>没人说话，自己醒来一次。眼前没有新东西可看时不醒，返回 null。</summary>
    public Task<MindTurnResult?> WakeAsync(ExternalMaterial? material = null, CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async ct =>
            (material ?? await PickMaterialAsync(ct).ConfigureAwait(false)) is { } picked
                ? await TurnUnderLockAsync(null, picked, ct).ConfigureAwait(false)
                : null, cancellationToken);

    /// <summary>换代：她写下交接 → 重建前缀 → 切换视图。交接没写成就不换，返回 null，当前代原样保留。</summary>
    public Task<HandoverRecord?> SwitchGenerationAsync(
        string reason = "manual",
        bool keepRecentTurns = false,
        CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async ct => (await SwitchUnderLockAsync(reason, keepRecentTurns, ct).ConfigureAwait(false)).Handover, cancellationToken);

    private async Task<T> ExclusiveAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _consciousnessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await body(cancellationToken).ConfigureAwait(false); }
        finally { _consciousnessGate.Release(); }
    }

    /// <summary>
    /// 常驻循环：来信、安静够久该换代、到期的惦记、闹钟，谁先到算谁，任何时刻只处理一件。
    /// 单次失败只记一笔、隔一会儿再试，不会让她停下。
    /// </summary>
    public async Task RunResidentLoopAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var token = loopCts.Token;
        var nextAlarm = _clock.Now + Alarm.CurrentInterval;
        var holdUntil = DateTimeOffset.MinValue;

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (_priorityIncoming.Reader.TryRead(out var priorityMessage))
                {
                    await ConverseAsync(priorityMessage, token).ConfigureAwait(false);
                    nextAlarm = _clock.Now + Alarm.CurrentInterval;
                    continue;
                }

                if (_incoming.Reader.TryRead(out var message))
                {
                    await ConverseAsync(message, token).ConfigureAwait(false);
                    nextAlarm = _clock.Now + Alarm.CurrentInterval;
                    continue;
                }

                var now = _clock.Now;
                if (now >= holdUntil)
                {
                    if (QuietSwitchAt is { } quietAt && now >= quietAt)
                    {
                        // 趁安静把交接写好，他回来时不用等
                        if (!await ExclusiveAsync(async ct => (await SwitchUnderLockAsync("quiet", false, ct).ConfigureAwait(false)).Switched, token).ConfigureAwait(false))
                            holdUntil = _clock.Now + _options.ErrorBackoff;
                        continue;
                    }

                    var due = Notes.GetDueReminders(now).FirstOrDefault();
                    var suppressWake = _options.SuppressAutonomousWake?.Invoke() == true;
                    if (!suppressWake && (due is not null || now >= nextAlarm))
                    {
                        var turn = await WakeAsync(due is null ? null : ReminderMaterial(due, now), token).ConfigureAwait(false);
                        if (turn?.Error is not null) holdUntil = _clock.Now + _options.ErrorBackoff;
                        else if (due is not null) Notes.MarkReminderTriggered(Events, due); // 她真的看到了才算提醒过
                        if (turn?.Error is null) nextAlarm = _clock.Now + Alarm.CurrentInterval;
                        continue;
                    }
                    if (suppressWake && now >= nextAlarm)
                    {
                        nextAlarm = now + Alarm.CurrentInterval;
                    }
                }

                var wakeAt = new[] { nextAlarm, Notes.GetNextScheduledDueTime() ?? nextAlarm, QuietSwitchAt ?? nextAlarm }.Min();
                if (wakeAt < holdUntil) wakeAt = holdUntil;
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    await Task.WhenAny(
                        _priorityIncoming.Reader.WaitToReadAsync(waiting.Token).AsTask(),
                        _incoming.Reader.WaitToReadAsync(waiting.Token).AsTask(),
                        _clock.DelayAsync(wakeAt - now, waiting.Token)).ConfigureAwait(false);
                }
                finally { waiting.Cancel(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                LogError("loop", error);
                holdUntil = _clock.Now + _options.ErrorBackoff;
            }
        }
    }

    /// <summary>这一代聊过天、之后安静够久，就该换代。没聊过天不因为安静而换。</summary>
    private DateTimeOffset? QuietSwitchAt
    {
        get { lock (_stateGate) return _talked && _turns > 0 && _lastTalkAt is { } at ? at + _generationPolicy.QuietDuration : null; }
    }

    private async Task<MindTurnResult> TurnUnderLockAsync(IncomingMessage? message, ExternalMaterial? material, CancellationToken cancellationToken)
    {
        var now = message?.Timestamp ?? _clock.Now;
        var someone = message?.IsSomeone == true;
        var turnPlace = message?.EffectivePlace(_options.OwnerPlace) ?? _options.OwnerPlace;
        var isOwnerPrivate = message is not null && message.IsOwnerPrivate(_options.OwnerPlace);
        var canDispatch = isOwnerPrivate || (message is { Authority: InboundAuthority.Agent, FromAuthorizedHand: true });

        // 常驻循环通常已经趁安静换过代；宿主直接调用或恰好赶在前面时在这里补上。
        if (someone && QuietSwitchAt is { } quietAt && now >= quietAt)
            await SwitchUnderLockAsync("quiet", false, cancellationToken).ConfigureAwait(false);

        SearchIndex.SyncFromLog(Events);
        var history = Engine.GetState().History ?? [];
        var surfaced = _options.EnableSurfacing && someone && !string.IsNullOrWhiteSpace(message!.Text)
            ? SearchIndex.SurfaceBest(
                message.Text,
                skip: hit => history.Any(m => m.Content.Contains(hit.Content, StringComparison.Ordinal)),
                minScore: _options.SurfacingMinScore,
                minRarity: _options.SurfacingMinRarity)
            : null;

        var turnId = Guid.NewGuid().ToString("N");
        var turnMessages = new List<PureAgentMessage>();
        if (await BuildNoteAsync(turnId, message, turnPlace, material, surfaced, history, now, cancellationToken).ConfigureAwait(false) is { } note)
            turnMessages.Add(note);

        if (isOwnerPrivate)
            turnMessages.Add(new PureAgentMessage(PureAgentRole.User, message!.Text, Images: message.Images));
        else if (message is not null)
            Events.DeliverInbound(ToInbound(message, InboundDelivery.Wake)); // 来源由内核核验并经 LabelInbound 标注

        if (material is not null)
            Events.Append(material.Ref is { } origin
                ? new(MaterialEventKind, Detail: $"{material.Source}：{material.Title}") { Refs = [origin] }
                : new(MaterialEventKind, Detail: $"{material.Source}：{material.Title}\n{material.Content.Trim()}"));

        lock (_stateGate)
        {
            if (someone) { _talked = true; _lastTalkAt = now; }
            _cutIns.Clear();
            _activePlace = turnPlace;
            _canDispatchHand = canDispatch;
            _awake = true;
        }

        var knownPlaces = AllPlaces();
        ChatPlace? ResolveTarget(string? target) => ChatPlaceRules.ResolveTarget(target, turnPlace, knownPlaces);
        var sink = _options.OutputSink;
        var parser = new SayStreamParser(
            onSayDelta: (idx, delta) => sink?.OnSayDelta(turnId, idx, delta),
            onSayCompleted: (idx, utterance) => sink?.OnSayCompleted(turnId, idx, utterance),
            defaultPlace: turnPlace,
            resolvePlace: ResolveTarget);
        var wasInterrupted = false;
        var callbacks = new NativeAgentCallbacks
        {
            Stream = new ModelStreamCallbacks
            {
                OnTextDelta = parser.Feed,
                OnRestart = parser.Reset,
                OnRetry = (_, _, _, _) => parser.Reset(),
            },
            OnInterrupted = generatedRaw =>
            {
                wasInterrupted = true;
                var partial = SayStreamParser.BuildInterruptedContent(
                    generatedRaw,
                    sink is null ? null : sink.ResolveInterruptedSpeech,
                    defaultPlace: turnPlace,
                    resolvePlace: ResolveTarget);
                parser.ResetAfterInterrupt();
                return partial;
            },
        };

        var generation = Events.CurrentGeneration;
        PureAgentTurnResult engineResult;
        try
        {
            var defs = Engine.Bus!.Catalog().Select(d => d.Definition).ToArray();
            var names = defs.Select(d => d.Name).ToArray();
            do
            {
                engineResult = await Engine.RunObservedTurnAsync(
                    new PureModelRequest(turnMessages, names, _options.ModelId, defs), callbacks, cancellationToken).ConfigureAwait(false);
                turnMessages = [];
            }
            // 话音刚落时插进来的话，这一轮没赶上看，接着再跑一轮，不能没人理。
            while (engineResult.Status == PureAgentTurnStatus.Completed && await HasUnreadCutInAsync().ConfigureAwait(false));
        }
        finally
        {
            lock (_stateGate)
            {
                _awake = false;
                _activePlace = null;
                _canDispatchHand = false;
            }
        }

        // 如果是非流式客户端，补一次完整解析通知
        var raw = engineResult.Response.Text ?? string.Empty;
        var parsed = parser.Complete();
        if (string.IsNullOrEmpty(parsed.Raw) && !string.IsNullOrEmpty(raw))
        {
            parsed = SayStreamParser.Parse(raw, defaultPlace: turnPlace, resolvePlace: ResolveTarget);
            for (var i = 0; i < parsed.SpokenSegments.Count; i++)
            {
                sink?.OnSayDelta(turnId, i, parsed.SpokenSegments[i]);
                sink?.OnSayCompleted(turnId, i, parsed.SpokenSegments[i]);
            }
        }

        if (parsed.UnresolvedTargets.Count > 0)
        {
            lock (_stateGate)
            {
                foreach (var missing in parsed.UnresolvedTargets)
                    _pendingDeliveryNotices.Add(ChatPlaceRules.FormatMissingTargetNotice(missing));
            }
        }

        var error = engineResult.Status == PureAgentTurnStatus.Completed ? null : engineResult.Error ?? engineResult.Status.ToString();
        if (Events.CurrentGeneration != generation) AdoptCompaction();
        lock (_stateGate) _turns++;
        SearchIndex.SyncFromLog(Events);

        var result = new MindTurnResult(turnId, Events.CurrentGeneration, raw, parsed.InnerThought, parsed.SpokenSegments,
            wasInterrupted, surfaced, engineResult.Usage, material, error);
        sink?.OnTurnCompleted(result);
        TurnCompleted?.Invoke(result);

        var afterCtx = new AfterSpeakContext(result, Events, _clock.Now);
        await EachPluginAsync("OnAfterSpeak", plugin => plugin.OnAfterSpeakAsync(afterCtx, cancellationToken)).ConfigureAwait(false);

        // 连续太多轮：还在聊就带上最近几轮，没在聊就干净地换。
        if (error is null && _turns >= _generationPolicy.MaxTurnsPerGeneration && !cancellationToken.IsCancellationRequested)
        {
            var midChat = QuietSwitchAt is { } quietAfter && _clock.Now < quietAfter;
            await SwitchUnderLockAsync("max-turns", midChat, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>放在这一轮最前面的一条注记：环境变化、场合变化、未发出去提示、时间、想起的往事、插件提示，以及没人说话时眼前的东西。</summary>
    private async Task<PureAgentMessage?> BuildNoteAsync(
        string turnId, IncomingMessage? message, ChatPlace turnPlace, ExternalMaterial? material, MemorySearchHit? surfaced,
        IReadOnlyList<PureAgentMessage> history, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var scene = MindEnvironment.SceneDelta(history, Sense(_options.Scene, "scene"));
        var lines = new List<string>();
        if (scene is not null) lines.Add(scene.Content);

        string[] notices;
        bool placeChanged;
        lock (_stateGate)
        {
            placeChanged = !string.Equals(_lastPlaceId, turnPlace.Id, StringComparison.Ordinal);
            if (placeChanged) _lastPlaceId = turnPlace.Id;
            notices = _pendingDeliveryNotices.Count > 0 ? [.. _pendingDeliveryNotices] : [];
            _pendingDeliveryNotices.Clear();
        }
        if (placeChanged)
            lines.Add(ChatPlaceRules.FormatEyeLine(turnPlace, _options.PrimaryHumanName));
        lines.AddRange(notices);

        if (MindTimeFormatter.FormatTimeLine(now, _lastTimeShown, _lastTalkAt, message?.IsSomeone == true, _options.TimestampGapThreshold) is { } time)
        {
            lines.Add(time);
            _lastTimeShown = now;
        }
        if (surfaced is not null) lines.Add(surfaced.FormatAsSurfacing());

        var before = new BeforeSpeakContext(turnId, Events.CurrentGeneration, message, material, surfaced, now);
        await EachPluginAsync("OnBeforeSpeak", async plugin =>
        {
            if (await plugin.OnBeforeSpeakAsync(before, cancellationToken).ConfigureAwait(false) is { } hint && !string.IsNullOrWhiteSpace(hint))
                lines.Add(hint.Trim());
        }).ConfigureAwait(false);

        if (material is not null)
            lines.Add($"没有人说话。\n【眼前 · {material.Source}】{material.Title}\n{material.Content.Trim()}");

        return lines.Count == 0 ? null : new PureAgentMessage(PureAgentRole.User, string.Join("\n", lines))
        {
            Origin = PureAgentMessage.OriginKernelNote,
            SectionPatches = scene?.SectionPatches,
        };
    }

    private async Task<bool> HasUnreadCutInAsync()
    {
        while (true)
        {
            lock (_stateGate)
            {
                if (_cutIns.Values.All(delivered => delivered))
                {
                    // 收到了、还没进上下文的才算没看。中途换过代时，没看的会跟着换代行带过来。
                    var unread = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var e in _cutIns.Count == 0 ? [] : Events.ReadWindow())
                    {
                        foreach (var open in e.Carry?.Open ?? []) if (open.Inbound is { } carried) unread.Add(carried.Id);
                        if (e.Inbound is { } input) unread.Add(input.Id);
                        if (e.ConsumedInboundId is { } id) unread.Remove(id);
                    }
                    unread.IntersectWith(_cutIns.Keys);
                    if (unread.Count > 0) return true;
                    _awake = false;
                    return false;
                }
            }
            await Task.Delay(1).ConfigureAwait(false); // 正在写进日志，稍等
        }
    }

    private async Task<(bool Switched, HandoverRecord? Handover)> SwitchUnderLockAsync(string reason, bool keepRecentTurns, CancellationToken cancellationToken)
    {
        var previous = Events.CurrentGeneration;
        var beforeCtx = new GenerationSwitchContext(previous, previous, reason, null, Events, _clock.Now);
        await EachPluginAsync("OnBeforeGenerationSwitch", plugin => plugin.OnBeforeGenerationSwitchAsync(beforeCtx, cancellationToken)).ConfigureAwait(false);

        HandoverRecord? handover = null;
        if (Events.Frame is not null && _turns > 0)
        {
            try
            {
                handover = await HandoverStore.WriteViaForkAsync(Engine, _options.HandoverInstruction, cancellationToken).ConfigureAwait(false);
                if (handover is null) throw new InvalidOperationException("交接是空的。");
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                LogError("handover", error);
                return (false, null); // 没写成交接就换代，这一代的事会从她眼前消失
            }
            Keep(handover = handover with { Talked = _talked });
        }

        SearchIndex.SyncFromLog(Events);
        BeginGeneration();
        Renderer.PrepareNextSwitch(
            keepRecentTurns ? GenerationSwitchMode.CarryRecentTurns : GenerationSwitchMode.Clean,
            _generationPolicy.ForcedKeepRecentTurns);
        Engine.ReloadGeneration();

        var afterCtx = new GenerationSwitchContext(previous, Events.CurrentGeneration, reason, handover, Events, _clock.Now);
        await EachPluginAsync("OnAfterGenerationSwitch", plugin => plugin.OnAfterGenerationSwitchAsync(afterCtx, cancellationToken)).ConfigureAwait(false);
        return (true, handover);
    }

    // 内核因为上下文写满自己压缩过：把她当时写下的交接收进来，和平常换代留下的一样。
    private void AdoptCompaction()
    {
        if (Renderer.TakeCompactionSummary() is not { } summary) return;
        Keep(HandoverStore.Parse(Events.Append(new(HandoverStore.EventKind, Detail: summary))) with { Talked = _talked });
        BeginGeneration();
    }

    private void Keep(HandoverRecord handover) =>
        _handovers = [.. HandoverStore.Select([.. _handovers, handover], _generationPolicy.MaxPrefixHandovers)];

    private void BeginGeneration()
    {
        lock (_stateGate)
        {
            _generationStartedAt = _clock.Now;
            _lastTimeShown = _generationStartedAt; // 新前缀里写着这一代几点开始
            _lastPlaceId = null; // 换代后重新写一次“眼前：……”
            _turns = 0;
            _talked = false;
        }
        _shownMaterials.Clear();
    }

    /// <summary>按插件、宿主、惦记的事、随便一件往事的顺序找一样这一代没看过的东西。</summary>
    private async Task<ExternalMaterial?> PickMaterialAsync(CancellationToken cancellationToken)
    {
        var now = _clock.Now;
        var context = new IdleContext(now, Notes.AlwaysRemember, Notes.PendingReminders, Events);
        ExternalMaterial? picked = null;
        bool Fresh(ExternalMaterial? material) => material is not null && _shownMaterials.Add(material.Key);

        await EachPluginAsync("OnIdle", async plugin =>
        {
            if (picked is null && await plugin.OnIdleAsync(context, cancellationToken).ConfigureAwait(false) is { } offered && Fresh(offered))
                picked = offered;
        }).ConfigureAwait(false);
        if (picked is not null) return picked;

        if (_options.IdleMaterialProvider is { } provider &&
            await provider.PickMaterialAsync(context, cancellationToken).ConfigureAwait(false) is { } provided && Fresh(provided))
            return provided;

        foreach (var note in context.PendingReminders)
            if (ReminderMaterial(note, now) is var reminder && Fresh(reminder)) return reminder;

        if (SearchIndex.RandomPast(Events.WindowStart) is { } past &&
            new ExternalMaterial("往事", $"{past.Timestamp.ToLocalTime():M月d日 HH:mm} {past.Who}", past.Content, now, $"memory:{past.Sequence}") { Ref = past.Sequence } is var memory && Fresh(memory))
            return memory;

        return null;
    }

    private static ExternalMaterial ReminderMaterial(MindNote note, DateTimeOffset now) =>
        new("惦记", $"[{note.Id}] {note.What}", $"当时定的时候：{note.When}", now, $"note:{note.Id}:{note.EventSequence}");

    private void OnHandReturned(HandTaskResult result)
    {
        if (_disposed) return;
        _incoming.Writer.TryWrite(new IncomingMessage(
            $"{result.HandId}:result",
            result.HandId,
            $"你派去做「{result.Task}」的手回来了（{(result.Success ? "做成了" : "没做成")}）：\n{result.Output}",
            InboundAuthority.Agent,
            InboundDelivery.Wake,
            IsOwner: false,
            Place: _options.OwnerPlace)
        {
            FromAuthorizedHand = result.AuthorizedByOwner,
        });
    }

    private IReadOnlyList<ChatPlace> AllPlaces()
    {
        var list = _options.Places?.Invoke();
        if (list is not { Count: > 0 }) return [_options.OwnerPlace];
        if (list.Any(p => string.Equals(p.Id, _options.OwnerPlace.Id, StringComparison.Ordinal))) return list;
        return [_options.OwnerPlace, .. list];
    }

    private PureAgentMessage BuildPrefix()
    {
        Notes.SyncFromLog(Events);
        return PersonaPromptBuilder.BuildPrefix(
            Persona,
            Sense(_options.Place, "place") ?? MindEnvironment.DescribeMachine(),
            Sense(_options.Scene, "scene"),
            Alarm,
            _generationStartedAt,
            Notes.AlwaysRemember,
            Notes.PendingReminders,
            _handovers,
            AllPlaces());
    }

    private IEnumerable<Capability> BuildCapabilities() =>
    [
        Notes.CreateCapability(Events, _clock),
        SearchIndex.CreateRememberCapability(Events),
        RecallCapability.For(Events),
        Hands.CreateCapability(Events, OnHandReturned, () => { lock (_stateGate) return _canDispatchHand; }),
        Alarm.CreateCapability(Events),
    ];

    private static KernelInbound ToInbound(IncomingMessage message, InboundDelivery delivery) =>
        new(message.Id, message.From, message.Text, message.Authority, delivery, External: message.External) { Images = message.Images };

    private string? Sense(Func<string?>? source, string name)
    {
        try { return source?.Invoke() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null; }
        catch (Exception error) { LogError(name, error); return null; }
    }

    private JsonElement? CaptureState()
    {
        Notes.SyncFromLog(Events);
        var (notes, triggered, nextId) = Notes.Snapshot();
        lock (_stateGate)
            return new MindState(notes, triggered, nextId, _handovers, Alarm.CurrentInterval.TotalMinutes,
                _generationStartedAt, _lastTalkAt, _turns, _talked, Hands.Open, _lastPlaceId).ToPayload();
    }

    /// <summary>从最近一次换代的快照恢复，再重放这一代的事件。没有快照的日志就整份重放。</summary>
    private void RestoreState()
    {
        IEnumerable<KernelEvent> events = Events.ReadWindow();
        if (events.First() is var head && MindState.FromPayload(head.Payload) is { } state)
        {
            Notes.Restore(state.Notes, state.TriggeredNotes, state.NextNoteId, head.Sequence);
            Alarm.Restore(state.AlarmMinutes);
            Hands.Restore(state.Hands);
            _handovers = [.. state.Handovers];
            (_generationStartedAt, _lastTalkAt, _turns, _talked, _lastPlaceId) =
                (state.GenerationStartedAt, state.LastTalkAt, state.Turns, state.Talked, state.LastPlaceId);
            events = events.Skip(1);
        }
        else events = Events.Read();

        var senders = new Dictionary<string, KernelInbound>(StringComparer.Ordinal);
        foreach (var open in events.Take(1).Prepend(head).SelectMany(e => e.Carry?.Open ?? []))
            if (open.Inbound is { } pending) senders[pending.Id] = pending;
        foreach (var e in events)
        {
            Alarm.Replay(e);
            Hands.Replay(e);
            if (e.Inbound is { } input) senders[input.Id] = input;
            switch (e.Kind)
            {
                case "turn-started": _turns++; break;
                case "generation":
                    (_turns, _talked, _generationStartedAt) = (0, false, e.Timestamp ?? _generationStartedAt);
                    break;
                case HandoverStore.EventKind when !string.IsNullOrWhiteSpace(e.Detail):
                    Keep(HandoverStore.Parse(e) with { Talked = _talked });
                    break;
                case "message" when e.Message is { Role: PureAgentRole.User } said && !PromptSectionEngine.IsKernelNote(said) &&
                                    !(e.ConsumedInboundId is { } id && senders.GetValueOrDefault(id)?.Authority is InboundAuthority.Agent or InboundAuthority.Host):
                    (_talked, _lastTalkAt) = (true, e.Timestamp ?? _lastTalkAt);
                    break;
            }
        }
        Notes.SyncFromLog(Events);
    }

    private async Task EachPluginAsync(string hook, Func<IMindPlugin, ValueTask> call)
    {
        foreach (var plugin in _plugins)
        {
            try { await call(plugin).ConfigureAwait(false); }
            catch (Exception error)
            {
                Events.Append(new("plugin-error", Detail: $"插件 {plugin.Id}.{hook} 失败：{error.Message}")
                {
                    Payload = JsonSerializer.SerializeToElement(new { pluginId = plugin.Id, hook, error = error.Message }),
                });
            }
        }
    }

    private void LogError(string where, Exception error)
    {
        try { Events.Append(new(ErrorEventKind, Detail: $"{where}：{error.GetType().Name}: {error.Message}")); }
        catch (Exception) { /* 日志本身写不进去（例如磁盘满）时也不能让循环停下 */ }
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _disposeCts.Cancel();
        _priorityIncoming.Writer.TryComplete();
        _incoming.Writer.TryComplete();
        Hands.Dispose();
        SearchIndex.Dispose();
    }
}
