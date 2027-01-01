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
    public bool FromAuthorizedHand { get; init; }

    internal ChatPlace EffectivePlace(ChatPlace ownerPlace) => Place ?? ownerPlace;

    public bool IsOwnerPrivate(ChatPlace ownerPlace) =>
        IsOwner && Authority == InboundAuthority.Human && !External && EffectivePlace(ownerPlace).Kind == PlaceKind.Private;
}

public sealed record MindTurnResult(
    string TurnId,
    long Generation,
    string RawText,
    string InnerThought,
    IReadOnlyList<Utterance> SpokenSegments,
    bool WasInterrupted,
    ScoredThing? SurfacedMemory,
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
    /// <summary>记忆投影数据库路径（默认与日志同目录下的 memory.db，可随时删掉重建）。</summary>
    public string? MemoryDbPath { get; init; }
    /// <summary>兼容别名：若未填 MemoryDbPath 则使用 SearchIndexPath。</summary>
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
    /// <summary>换代写事指令覆写（默认取 MindTuning.MemoryWriteInstruction）。</summary>
    public string? MemoryWriteInstruction { get; init; }
    public Func<KernelInbound, string?>? CustomInboundLabeler { get; init; }
    public IIdleMaterialProvider? IdleMaterialProvider { get; init; }
    public IReadOnlyList<IMindPlugin>? Plugins { get; init; }
    public IMindOutputSink? OutputSink { get; init; }
    public int MaxConcurrentHands { get; init; } = 4;
    public int HandDefaultMaxIterations { get; init; } = 16;
    /// <summary>
    /// 决定某一轮是否允许派手（以及是否视为“主人授权”）。
    /// 未填时默认：主人私聊与已授权手回报放行（authorizedByOwner=true），独处醒来放行（authorizedByOwner=false），群聊与外部来信默认关闭（可配置解锁）。
    /// </summary>
    public Func<IncomingMessage?, ChatPlace, (bool Allowed, bool AuthorizedByOwner, string? RefusalReason)>? HandDispatchPolicy { get; init; }
    /// <summary>宿主追加的能力工具（例如 read_archive）。</summary>
    public Func<IReadOnlyList<Capability>>? ExtraCapabilities { get; init; }
    public bool AutoInterruptOnHumanMessage { get; init; } = true;
    public bool EnableSurfacing { get; init; } = true;
    public TimeSpan TimestampGapThreshold { get; init; } = MindTuning.Default.TimeMentionGap;
    /// <summary>断网等失败之后，隔多久再自己醒来或换代。来信不受影响，照常处理。</summary>
    public TimeSpan ErrorBackoff { get; init; } = MindTuning.Default.ErrorBackoff;
}

/// <summary>
/// Amadeus 人格与记忆内核主入口：
/// - 只有一种运行状态：来信、手的回报、到期的事、闹钟只是叫醒她的原因不同，都进同一个上下文，说不说话由她决定；
/// - 人格内核：锁死 Ring 0 人设与台词样例、&lt;say&gt; 内心/说话流式分流、按时机换代；
/// - 记忆内核：不可变日志真源（内存只留当前代）、可重建 SQLite 投影（MemoryStore）、ACT-R 浮现、逐层 remember 与 mark、换代写成“事”；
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
    private readonly Dictionary<string, bool> _cutIns = new(StringComparer.Ordinal);
    private readonly List<string> _pendingDeliveryNotices = [];
    private readonly HashSet<long> _surfacedThisGen = [];
    private readonly HashSet<long> _prefixThingIds = [];
    private readonly List<long> _turnRememberedIds = [];
    private readonly List<(long Seq, ChatPlace Place)> _genPlaceHistory = [];
    private DateTimeOffset _generationStartedAt;
    private DateTimeOffset? _lastTalkAt;
    private DateTimeOffset? _lastTimeShown;
    private string? _lastPlaceId;
    private string? _lastPersonaText;
    private string? _lastVoicesDigest;
    private ChatPlace? _activePlace;
    private bool _canDispatchHand;
    private bool _handAuthorizedByOwner;
    private string? _handRefusalReason;
    private int _turns;
    private bool _talked;
    private bool _awake;
    private bool _disposed;

    /// <summary>仅用于测试：在换代写事的关键阶段注入故障验证崩溃恢复。</summary>
    internal Action<MemoryWriteStage, int>? OnMemoryWriteStageForTest { get; set; }

    public PersonaBundle Persona { get; }
    public KernelEventLog Events { get; }
    public PureCSharpAgentEngine Engine { get; }
    public MindContextRenderer Renderer { get; }
    public MemoryStore Memory { get; }
    public AlarmController Alarm { get; }
    public HandRunner Hands { get; }
    public SocialPolicy Social { get; }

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
        _lastPersonaText = Persona.PersonaText;
        _lastVoicesDigest = Persona.VoicesDigest;

        Events = new KernelEventLog { CurrentGenerationOnly = true };
        if (!string.IsNullOrWhiteSpace(options.EventLogPath))
            Events.Bind(options.EventLogPath);

        Alarm = new AlarmController(options.AlarmBounds ?? _tuning.ToAlarmBounds(), _clock.Now);
        Social = new SocialPolicy();
        Hands = new HandRunner(
            () => options.HandModelClient ?? options.ModelClient,
            options.HandToolDispatcherFactory,
            options.HandToolDefinitionsProvider,
            options.HandModelId ?? options.ModelId,
            options.MaxConcurrentHands,
            options.HandDefaultMaxIterations);

        var dbPath = !string.IsNullOrWhiteSpace(options.MemoryDbPath)
            ? options.MemoryDbPath
            : options.SearchIndexPath;
        if (string.IsNullOrWhiteSpace(dbPath) && !string.IsNullOrWhiteSpace(options.EventLogPath) &&
            Path.GetDirectoryName(Path.GetFullPath(options.EventLogPath)) is { Length: > 0 } dir)
            dbPath = Path.Combine(dir, "memory.db");
        Memory = new MemoryStore(dbPath, options.PrimaryHumanName, options.SelfName, _tuning);

        Renderer = new MindContextRenderer(
            _generationPolicy.ForcedKeepRecentTurns,
            options.CustomInboundLabeler,
            BuildPrefix);

        var resumed = Events.Count > 0;
        var resumedPendingDraft = false;
        if (resumed)
        {
            RestoreState();
            Memory.SyncFromLog(Events);

            // 检查人设正文或台词样例（voices.jsonl）是否被主人改动过：变了就写一条记忆，并标记改人设序号
            var personaDiff = MemoryWriter.BuildPersonaChangeSummary(_lastPersonaText, Persona.PersonaText, _tuning.PersonaChangeSummaryMaxChars);
            var voicesChanged = _lastVoicesDigest is not null &&
                                !string.Equals(_lastVoicesDigest, Persona.VoicesDigest, StringComparison.Ordinal);
            if (personaDiff is not null || voicesChanged)
            {
                var summary = personaDiff is not null && voicesChanged
                    ? $"{personaDiff} 同时更新了台词样例（voices.jsonl）。"
                    : personaDiff ?? "台词样例（voices.jsonl）被主人改过。";
                Events.Append(new KernelEvent(MemoryStore.PersonaChangedEventKind, Detail: summary) { Timestamp = _clock.Now });
                var seq = Math.Max(1, Events.Count);
                Memory.WriteThing(Events, new ThingDraft(
                    What: summary,
                    Weight: Weight.Normal,
                    From: seq,
                    To: seq,
                    Place: _options.OwnerPlace,
                    By: "owner",
                    Timestamp: _clock.Now));
                Memory.SyncFromLog(Events);
            }
            _lastPersonaText = Persona.PersonaText;
            _lastVoicesDigest = Persona.VoicesDigest;

            // 检查崩溃前是否留下了未完成换代的 memory-draft：直接续写未落盘的事并完成换代，不重新问模型
            var (foundDraft, draftOutcome) = MemoryWriter.TryResumePendingDraft(
                Events, Memory, _options.OwnerPlace, ResolvePlaceForRange, _clock.Now, _tuning);
            if (foundDraft && draftOutcome.Succeeded)
            {
                resumedPendingDraft = true;
                lock (_stateGate) _pendingDeliveryNotices.AddRange(draftOutcome.Notices);
                BeginGeneration();
            }
        }
        else
        {
            _lastTimeShown = _generationStartedAt;
        }

        var host = new KernelHost("amadeus-mind", Environment.CurrentDirectory, ToolEffect.All);
        var bus = new CapabilityBus(BuildCapabilities, host);
        Engine = new PureCSharpAgentEngine(bus, options.ModelClient)
        {
            Events = Events,
            Host = host,
            Bus = bus,
            GenerationPrefix = BuildPrefix,
            GenerationState = CaptureState,
            HandoverInstruction = BuildCompactionWritePrompt,
        };

        // 第一次开口前就挂上渲染器并关闭观察期。
        Engine.Rendering.Stage(Renderer, observe: false);
        if (resumed) Engine.RefreshView();
        Renderer.PrepareNextSwitch(resumedPendingDraft
            ? GenerationSwitchMode.Clean
            : resumed
                ? GenerationSwitchMode.RestoreCurrentGeneration
                : GenerationSwitchMode.Clean);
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

    /// <summary>换代：她写下本代的“事” → 重建前缀 → 切换视图。回空或失败就不换，返回 null，当前代原样保留。</summary>
    public Task<IReadOnlyList<Thing>?> SwitchGenerationAsync(
        string reason = "manual",
        bool keepRecentTurns = false,
        CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async ct =>
        {
            var (switched, written) = await SwitchUnderLockAsync(reason, keepRecentTurns, ct).ConfigureAwait(false);
            return switched ? written : null;
        }, cancellationToken);

    private async Task<T> ExclusiveAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _consciousnessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await body(cancellationToken).ConfigureAwait(false); }
        finally { _consciousnessGate.Release(); }
    }

    /// <summary>
    /// 常驻循环：来信、安静够久该换代、到期的事、闹钟，谁先到算谁，任何时刻只处理一件。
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
                        if (!await ExclusiveAsync(async ct => (await SwitchUnderLockAsync("quiet", false, ct).ConfigureAwait(false)).Switched, token).ConfigureAwait(false))
                            holdUntil = _clock.Now + _options.ErrorBackoff;
                        continue;
                    }

                    Memory.SyncFromLog(Events);
                    var due = Memory.GetUnfiredDueThings(now).FirstOrDefault();
                    var suppressWake = _options.SuppressAutonomousWake?.Invoke() == true;
                    if (!suppressWake && (due is not null || now >= nextAlarm))
                    {
                        var turn = await WakeAsync(due is null ? null : DueThingMaterial(due, now), token).ConfigureAwait(false);
                        if (turn?.Error is not null)
                            holdUntil = _clock.Now + _options.ErrorBackoff;
                        else if (due is not null)
                            Memory.MarkThing(Events, due.Id, "fired", by: "self", timestamp: _clock.Now);
                        if (turn?.Error is null)
                            nextAlarm = _clock.Now + Alarm.CurrentInterval;
                        continue;
                    }
                    if (suppressWake && now >= nextAlarm)
                        nextAlarm = now + Alarm.CurrentInterval;
                }

                Memory.SyncFromLog(Events);
                var nextDue = Memory.GetNextUnfiredDueTime();
                var wakeAt = new[] { nextAlarm, nextDue ?? nextAlarm, QuietSwitchAt ?? nextAlarm }.Min();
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
        var (canDispatch, handAuthorized, handRefusal) = EvaluateHandPolicy(message, turnPlace, isOwnerPrivate);

        if (someone && QuietSwitchAt is { } quietAt && now >= quietAt)
            await SwitchUnderLockAsync("quiet", false, cancellationToken).ConfigureAwait(false);

        Memory.SyncFromLog(Events);
        var history = Engine.GetState().History ?? [];

        HashSet<long> excludeIds;
        lock (_stateGate)
        {
            excludeIds = [.. _prefixThingIds, .. _surfacedThisGen];
            _turnRememberedIds.Clear();
        }

        var surfaced = _options.EnableSurfacing && someone && !string.IsNullOrWhiteSpace(message!.Text)
            ? MemorySelector.SurfaceBest(Memory, message.Text, turnPlace, now, excludeIds, _tuning)
            : null;

        if (surfaced is not null)
        {
            lock (_stateGate) _surfacedThisGen.Add(surfaced.Thing.Id);
        }

        var turnId = Guid.NewGuid().ToString("N");
        var turnMessages = new List<PureAgentMessage>();
        if (await BuildNoteAsync(turnId, message, turnPlace, material, surfaced, history, now, cancellationToken).ConfigureAwait(false) is { } note)
            turnMessages.Add(note);

        if (isOwnerPrivate)
            turnMessages.Add(new PureAgentMessage(PureAgentRole.User, message!.Text, Images: message.Images));
        else if (message is not null)
            Events.DeliverInbound(ToInbound(message, InboundDelivery.Wake));

        if (material is not null)
            Events.Append(material.Ref is { } origin
                ? new(MaterialEventKind, Detail: $"{material.Source}：{material.Title}") { Refs = [origin] }
                : new(MaterialEventKind, Detail: $"{material.Source}：{material.Title}\n{material.Content.Trim()}"));

        var seqBeforeTurn = Events.Count;
        lock (_stateGate)
        {
            if (someone) { _talked = true; _lastTalkAt = now; }
            _cutIns.Clear();
            _activePlace = turnPlace;
            _canDispatchHand = canDispatch;
            _handAuthorizedByOwner = handAuthorized;
            _handRefusalReason = handRefusal;
            _awake = true;
            _genPlaceHistory.Add((seqBeforeTurn + 1, turnPlace));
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
            while (engineResult.Status == PureAgentTurnStatus.Completed && await HasUnreadCutInAsync().ConfigureAwait(false));
        }
        finally
        {
            lock (_stateGate)
            {
                _awake = false;
                _activePlace = null;
                _canDispatchHand = false;
                _handAuthorizedByOwner = false;
                _handRefusalReason = null;
            }
        }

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

        // 自动判定本轮浮现或被 remember 搜到的事是否“用上了”（输出含其罕见词 m >= 4 且不在对方刚说的话里）
        List<long> usedCandidates;
        lock (_stateGate)
        {
            _turns++;
            usedCandidates = [.. _turnRememberedIds];
            _turnRememberedIds.Clear();
        }
        if (surfaced is not null) usedCandidates.Add(surfaced.Thing.Id);
        if (error is null && usedCandidates.Count > 0 && !string.IsNullOrWhiteSpace(raw))
        {
            MemorySelector.DetectAndRecordUsedThings(
                Memory, Events, usedCandidates, message?.Text, raw, _clock.Now, _tuning);
        }

        Memory.SyncFromLog(Events);

        var result = new MindTurnResult(turnId, Events.CurrentGeneration, raw, parsed.InnerThought, parsed.SpokenSegments,
            wasInterrupted, surfaced, engineResult.Usage, material, error);
        sink?.OnTurnCompleted(result);
        TurnCompleted?.Invoke(result);

        var afterCtx = new AfterSpeakContext(result, Events, _clock.Now);
        await EachPluginAsync("OnAfterSpeak", plugin => plugin.OnAfterSpeakAsync(afterCtx, cancellationToken)).ConfigureAwait(false);

        if (error is null &&
            MindTuning.NormalizeOptionalLimit(_generationPolicy.MaxTurnsPerGeneration) is { } maxTurns &&
            _turns >= maxTurns &&
            !cancellationToken.IsCancellationRequested)
        {
            var midChat = QuietSwitchAt is { } quietAfter && _clock.Now < quietAfter;
            await SwitchUnderLockAsync("max-turns", midChat, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<PureAgentMessage?> BuildNoteAsync(
        string turnId, IncomingMessage? message, ChatPlace turnPlace, ExternalMaterial? material, ScoredThing? surfaced,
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
        if (surfaced is not null) lines.Add(surfaced.FormatAsSurfacing(now));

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
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    private async Task<(bool Switched, IReadOnlyList<Thing> Written)> SwitchUnderLockAsync(
        string reason,
        bool keepRecentTurns,
        CancellationToken cancellationToken)
    {
        var previous = Events.CurrentGeneration;
        var beforeCtx = new GenerationSwitchContext(previous, previous, reason, [], Events, _clock.Now);
        await EachPluginAsync("OnBeforeGenerationSwitch", plugin => plugin.OnBeforeGenerationSwitchAsync(beforeCtx, cancellationToken)).ConfigureAwait(false);

        IReadOnlyList<Thing> written = [];
        if (Events.Frame is not null && _turns > 0)
        {
            Memory.SyncFromLog(Events);
            var window = Events.ReadWindow();
            var genFrom = window.Count > 0 ? window[0].Sequence : 1;
            var genTo = Events.Count;
            long[] surfacedCopy;
            lock (_stateGate) surfacedCopy = [.. _surfacedThisGen];

            try
            {
                var outcome = await MemoryWriter.WriteViaForkAsync(
                    Engine,
                    Memory,
                    surfacedCopy,
                    genFrom,
                    genTo,
                    _options.OwnerPlace,
                    ResolvePlaceForRange,
                    _clock.Now,
                    _tuning,
                    _options.MemoryWriteInstruction,
                    OnMemoryWriteStageForTest,
                    cancellationToken).ConfigureAwait(false);

                if (!outcome.Succeeded)
                    throw new InvalidOperationException("换代写事返回为空。");

                written = outcome.WrittenThings;
                if (outcome.Notices.Count > 0)
                {
                    lock (_stateGate) _pendingDeliveryNotices.AddRange(outcome.Notices);
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                // 若是测试主动注入的崩溃异常（非一般业务/网络失败），向上抛出以便模拟进程崩溃
                if (OnMemoryWriteStageForTest is not null && error is SimulatedCrashException)
                    throw;

                LogError("memory-write", error);
                return (false, []);
            }
        }

        OnMemoryWriteStageForTest?.Invoke(MemoryWriteStage.BeforeGenerationSwitch, written.Count);

        Memory.SyncFromLog(Events);
        BeginGeneration();
        Renderer.PrepareNextSwitch(
            keepRecentTurns ? GenerationSwitchMode.CarryRecentTurns : GenerationSwitchMode.Clean,
            _generationPolicy.ForcedKeepRecentTurns);
        Engine.ReloadGeneration();

        var afterCtx = new GenerationSwitchContext(previous, Events.CurrentGeneration, reason, written, Events, _clock.Now);
        await EachPluginAsync("OnAfterGenerationSwitch", plugin => plugin.OnAfterGenerationSwitchAsync(afterCtx, cancellationToken)).ConfigureAwait(false);
        return (true, written);
    }

    // 内核因为上下文写满自己压缩过：用同一套规则解析并落盘成“事”
    private void AdoptCompaction()
    {
        if (Renderer.TakeCompactionSummary() is not { } summary) return;
        Memory.SyncFromLog(Events);
        var genFrom = Math.Max(1, Events.WindowStart + 1);
        var genTo = Math.Max(genFrom, Events.Count);
        var outcome = MemoryWriter.CommitDraft(
            Events,
            Memory,
            summary,
            genFrom,
            genTo,
            _options.OwnerPlace,
            ResolvePlaceForRange,
            _clock.Now,
            _tuning);
        if (outcome.Notices.Count > 0)
        {
            lock (_stateGate) _pendingDeliveryNotices.AddRange(outcome.Notices);
        }
        BeginGeneration();
    }

    private string BuildCompactionWritePrompt()
    {
        Memory.SyncFromLog(Events);
        long[] surfacedCopy;
        lock (_stateGate) surfacedCopy = [.. _surfacedThisGen];
        return MemoryWriter.BuildPrompt(Events, Memory, surfacedCopy, _clock.Now, _tuning, _options.MemoryWriteInstruction);
    }

    private void BeginGeneration()
    {
        lock (_stateGate)
        {
            _generationStartedAt = _clock.Now;
            _lastTimeShown = _generationStartedAt;
            _lastPlaceId = null;
            _turns = 0;
            _talked = false;
            _surfacedThisGen.Clear();
            _genPlaceHistory.Clear();
        }
        _shownMaterials.Clear();
    }

    private ChatPlace ResolvePlaceForRange(long fromSeq, long toSeq)
    {
        lock (_stateGate)
        {
            if (_genPlaceHistory.Count == 0) return _options.OwnerPlace;
            // 若该区间内出现过私聊，保守标记为私聊（保护隐私不被带进群里浮现）；否则取区间内最后出现的场合
            ChatPlace? matched = null;
            foreach (var (seq, place) in _genPlaceHistory)
            {
                if (seq < fromSeq || seq > toSeq) continue;
                if (place.Kind == PlaceKind.Private) return place;
                matched = place;
            }
            return matched ?? _genPlaceHistory[^1].Place;
        }
    }

    private async Task<ExternalMaterial?> PickMaterialAsync(CancellationToken cancellationToken)
    {
        var now = _clock.Now;
        Memory.SyncFromLog(Events);
        var pinned = Memory.GetPinnedThings();
        var dueSoon = Memory.GetDueThingsWithin(now, _tuning.DueSoonHorizon);
        var context = new IdleContext(now, pinned, dueSoon, Events);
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

        foreach (var thing in dueSoon.Where(t => !t.Fired))
            if (DueThingMaterial(thing, now) is var reminder && Fresh(reminder)) return reminder;

        if (Memory.RandomPastEntry(Events.WindowStart) is { } past &&
            new ExternalMaterial("往事", $"{past.Timestamp.ToLocalTime():M月d日 HH:mm} {past.Speaker}", past.Content, now, $"memory:{past.Sequence}") { Ref = past.Sequence } is var memory && Fresh(memory))
            return memory;

        return null;
    }

    private static ExternalMaterial DueThingMaterial(Thing thing, DateTimeOffset now) =>
        new("到期的事",
            $"[#{thing.Id}] {thing.What}",
            thing.Due is { } due ? $"约定时间：{due.ToLocalTime():yyyy年M月d日 HH:mm}" : thing.What,
            now,
            $"due:{thing.Id}")
        {
            Ref = thing.Id,
        };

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
        Memory.SyncFromLog(Events);
        var pinned = Memory.GetPinnedThings();
        var dueSoon = Memory.GetDueThingsWithin(_generationStartedAt, _tuning.DueSoonHorizon);
        var recent = Memory.GetThingsFromRecentGenerations(_tuning.PrefixRecentGenerations);

        lock (_stateGate)
        {
            _prefixThingIds.Clear();
            foreach (var t in pinned) _prefixThingIds.Add(t.Id);
            foreach (var t in dueSoon) _prefixThingIds.Add(t.Id);
            foreach (var t in recent) _prefixThingIds.Add(t.Id);
        }

        return PersonaPromptBuilder.BuildPrefix(
            Persona,
            Sense(_options.Place, "place") ?? MindEnvironment.DescribeMachine(),
            Sense(_options.Scene, "scene"),
            Alarm,
            _generationStartedAt,
            pinned,
            dueSoon,
            recent,
            AllPlaces(),
            dueSoonHorizon: _tuning.DueSoonHorizon,
            recentGenerations: _tuning.PrefixRecentGenerations);
    }

    private (bool Allowed, bool AuthorizedByOwner, string? RefusalReason) EvaluateHandPolicy(
        IncomingMessage? message,
        ChatPlace turnPlace,
        bool isOwnerPrivate)
    {
        if (_options.HandDispatchPolicy is { } custom)
            return custom(message, turnPlace);

        if (isOwnerPrivate)
            return (true, true, null);
        if (message is { Authority: InboundAuthority.Agent, FromAuthorizedHand: true })
            return (true, true, null);
        if (message is null || message is { Authority: InboundAuthority.Agent })
            return (true, false, null);

        return (false, false, "当前场合默认未开放派手（可在 amadeus.json 的 hands 中放开）。");
    }

    private IEnumerable<Capability> BuildCapabilities()
    {
        var list = new List<Capability>
        {
            MemoryTools.CreateRememberCapability(Memory, Events, _clock, _tuning, ids =>
            {
                lock (_stateGate) _turnRememberedIds.AddRange(ids);
            }),
            MemoryTools.CreateMarkCapability(Memory, Events, _clock, () =>
            {
                lock (_stateGate) return _activePlace ?? _options.OwnerPlace;
            }, _tuning),
            Hands.CreateCapability(
                Events,
                OnHandReturned,
                () => { lock (_stateGate) return _canDispatchHand; },
                () => { lock (_stateGate) return _handAuthorizedByOwner; },
                () => { lock (_stateGate) return _handRefusalReason ?? HandRunner.RefusedMessage; }),
            Alarm.CreateCapability(Events),
            Social.CreateCapability(Events, _clock),
        };

        if (_options.ExtraCapabilities?.Invoke() is { Count: > 0 } extras)
            list.AddRange(extras);

        return list;
    }

    private static KernelInbound ToInbound(IncomingMessage message, InboundDelivery delivery) =>
        new(message.Id, message.From, message.Text, message.Authority, delivery, External: message.External) { Images = message.Images };

    private string? Sense(Func<string?>? source, string name)
    {
        try { return source?.Invoke() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null; }
        catch (Exception error) { LogError(name, error); return null; }
    }

    private JsonElement? CaptureState()
    {
        lock (_stateGate)
        {
            return new MindState(
                Alarm.CurrentInterval.TotalMinutes,
                _generationStartedAt,
                _lastTalkAt,
                _turns,
                _talked,
                Hands.Open,
                _lastPlaceId,
                _surfacedThisGen.Order().ToArray(),
                _lastPersonaText,
                Social.BlockedUsers,
                Social.MutedPlaces,
                _lastVoicesDigest).ToPayload();
        }
    }

    private void RestoreState()
    {
        IEnumerable<KernelEvent> events = Events.ReadWindow();
        var head = events.First();
        if (MindState.FromPayload(head.Payload) is { } state)
        {
            Alarm.Restore(state.AlarmMinutes);
            Hands.Restore(state.Hands);
            Social.Restore(state.BlockedUsers, state.MutedPlaces);
            (_generationStartedAt, _lastTalkAt, _turns, _talked, _lastPlaceId, _lastPersonaText, _lastVoicesDigest) =
                (state.GenerationStartedAt, state.LastTalkAt, state.Turns, state.Talked, state.LastPlaceId,
                 state.LastPersonaText ?? _lastPersonaText, state.LastVoicesDigest);
            _surfacedThisGen.Clear();
            if (state.SurfacedIds is not null)
                _surfacedThisGen.UnionWith(state.SurfacedIds);
            events = events.Skip(1);
        }
        else
        {
            events = Events.Read();
        }

        var senders = new Dictionary<string, KernelInbound>(StringComparer.Ordinal);
        foreach (var open in events.Take(1).Prepend(head).SelectMany(e => e.Carry?.Open ?? []))
            if (open.Inbound is { } pending) senders[pending.Id] = pending;
        foreach (var e in events)
        {
            Alarm.Replay(e);
            Hands.Replay(e);
            Social.Replay(e);
            if (e.Inbound is { } input) senders[input.Id] = input;
            switch (e.Kind)
            {
                case "turn-started": _turns++; break;
                case "generation":
                    (_turns, _talked, _generationStartedAt) = (0, false, e.Timestamp ?? _generationStartedAt);
                    _surfacedThisGen.Clear();
                    break;
                case "message" when e.Message is { Role: PureAgentRole.User } said && !PromptSectionEngine.IsKernelNote(said) &&
                                    !(e.ConsumedInboundId is { } id && senders.GetValueOrDefault(id)?.Authority is InboundAuthority.Agent or InboundAuthority.Host):
                    (_talked, _lastTalkAt) = (true, e.Timestamp ?? _lastTalkAt);
                    break;
            }
        }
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
        catch (Exception) { }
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
        Memory.Dispose();
    }
}

/// <summary>仅供测试注入换代写事中途崩溃，用于验证重启续写不重不漏。</summary>
internal sealed class SimulatedCrashException(string message) : Exception(message);
