using System.Globalization;
using System.Text.Json;
using Amadeus.Mind;
using Fumo.Kernel;

namespace Amadeus.Host;

/// <summary>
/// Amadeus 常驻宿主核心：
/// - 启动时对照 mind/events.jsonl 里的 im-batch 与 im/archive.db，恢复未读和未跑完的批次；
/// - 私聊连发短句按 2s / 最多 10s 合并成一轮，她正在私聊说话时直接插话打断；
/// - 一个 &lt;say&gt; 发一条消息，第一个 &lt;say&gt; 开始后每 4s 续期“正在输入”，纯思考时不显示；
/// - 打断时通过 ResolveInterruptedSpeech 只保留已发出去的 &lt;say&gt;；
/// - 发送失败重试耗尽后下一轮告知她；
/// - 每日 token 限额到达后暂停自己醒来（和看群），主人私聊照常回复；
/// - 宿主处理主人私聊里的管理命令（/status、/switch 等），不写入她的日志；
/// - 停机时先停收消息，等当前这一轮说完发完再退。
/// </summary>
public sealed class AmadeusHostRuntime : IAsyncDisposable
{
    public const string ImBatchEventKind = "im-batch";
    public const string ImBatchDoneEventKind = "im-batch-done";

    private readonly HostConfig _config;
    private readonly HostLayout _layout;
    private readonly IChatChannel _channel;
    private readonly HostInboxStore _inbox;
    private readonly HostObserver _observer;
    private readonly IMindClock _clock;
    private readonly MindTuning _tuning;
    private readonly ChatPlace _ownerPlace;
    private readonly HostOutputSink _outputSink;
    private readonly GroupWatcher _groupWatcher;

    private readonly Lock _privateGate = new();
    private readonly List<ChatLine> _privateBuffer = [];
    private DateTimeOffset _privateFirstAt;
    private DateTimeOffset _privateLastAt;
    private readonly SemaphoreSlim _dispatchSignal = new(0, int.MaxValue);

    private readonly Lock _usageGate = new();
    private DateOnly _usageDate;
    private long _dailyTokensUsed;

    private readonly Lock _activeBatchGate = new();
    private readonly List<string> _activeTurnLineIds = [];

    private DateTimeOffset _lastDispatchClockAt;
    private Task? _inFlightTurn;
    private bool _disposed;

    public AmadeusMind Mind { get; }
    public GroupWatcher Groups => _groupWatcher;
    public long DailyTokensUsed { get { lock (_usageGate) { ResetDailyCounterIfNeededLocked(); return _dailyTokensUsed; } } }
    public bool IsDailyLimitReached => _config.DailyTokenLimit > 0 && DailyTokensUsed >= _config.DailyTokenLimit;

    /// <summary>可选扩展钩子：接收已配置群聊消息（外部监听辅助）。</summary>
    internal Action<ChatLine>? OnGroupLineReceived { get; set; }

    /// <summary>可选扩展钩子：处理额外的宿主私聊命令（如第 5 步的 /pins /recent /pin /unpin /forget）。</summary>
    internal Func<string, string, CancellationToken, Task<string?>>? ExtraCommandHandler { get; set; }

    public AmadeusHostRuntime(
        HostLayout layout,
        HostConfig config,
        IPureModelClient modelClient,
        IChatChannel channel,
        HostInboxStore inbox,
        HostObserver? observer = null,
        IMindClock? clock = null,
        MindTuning? tuning = null,
        PersonaBundle? personaOverride = null,
        Func<string?>? sceneProvider = null,
        Func<string?>? placeProvider = null,
        Func<IReadOnlyList<ChatPlace>>? placesProvider = null,
        Func<IPureToolDispatcher?>? handToolDispatcherFactory = null,
        Func<IReadOnlyList<PureToolDefinition>>? handToolDefinitionsProvider = null,
        IPureModelClient? handModelClient = null,
        IIdleMaterialProvider? idleMaterialProvider = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(inbox);

        _layout = layout;
        _config = config;
        _channel = channel;
        _inbox = inbox;
        _observer = observer ?? new HostObserver();
        _clock = clock ?? SystemMindClock.Instance;
        _tuning = tuning ?? config.Tuning ?? MindTuning.Default;
        _ownerPlace = config.BuildOwnerPlace();
        _usageDate = DateOnly.FromDateTime(_clock.Now.LocalDateTime);
        _lastDispatchClockAt = _clock.Now;
        _groupWatcher = new GroupWatcher(
            _tuning,
            isSenderBlocked: id => Mind?.Social.IsSenderBlocked(id) == true,
            isPlaceMuted: id => Mind?.Social.IsPlaceMuted(id) == true);

        _outputSink = new HostOutputSink(
            channel,
            _observer,
            _clock,
            _tuning,
            onSendFailed: notice => Mind?.AddPendingNotice(notice),
            onTurnUsage: RecordTurnUsage);

        var persona = personaOverride ?? layout.LoadPersonaReadOnly();
        var effectivePlaces = placesProvider ?? (channel is TelegramChatChannel tg
            ? tg.CurrentPlaces
            : config.BuildConfiguredPlaces);

        Mind = new AmadeusMind(new MindOptions
        {
            Persona = persona,
            ModelClient = modelClient,
            HandModelClient = handModelClient,
            HandToolDispatcherFactory = handToolDispatcherFactory,
            HandToolDefinitionsProvider = handToolDefinitionsProvider,
            ModelId = string.IsNullOrWhiteSpace(config.Mind.Model) ? null : config.Mind.Model,
            EventLogPath = layout.EventLogPath,
            SearchIndexPath = layout.MemoryDbPath,
            PrimaryHumanName = string.IsNullOrWhiteSpace(config.Owner.Name) ? "他" : config.Owner.Name,
            SelfName = config.SelfName,
            OwnerPlace = _ownerPlace,
            Places = effectivePlaces,
            Place = placeProvider ?? BuildDefaultPlaceDescription,
            Scene = sceneProvider,
            Clock = _clock,
            Tuning = _tuning,
            IdleMaterialProvider = idleMaterialProvider,
            OutputSink = _outputSink,
            SuppressAutonomousWake = () => IsDailyLimitReached,
            MaxConcurrentHands = Math.Max(1, config.Hands.MaxConcurrentHands),
            HandDefaultMaxIterations = Math.Max(1, config.Hands.DefaultMaxIterations),
            HandDispatchPolicy = EvaluateHostHandPolicy,
            ExtraCapabilities = () => [CreateReadArchiveCapability()],
        });
    }

    /// <summary>
    /// 启动对账：拿日志里的 im-batch 和 im/archive.db 对一遍：
    /// 1. 日志里已跑完的批次，把 archive.db 中残留未标已读的补标已读；
    /// 2. 日志里写了 im-batch 但崩溃没跑完的，补跑；
    /// 3. archive.db 里还没读的私聊消息，按序继续处理。
    /// </summary>
    public async Task<int> ReconcileOnStartupAsync(CancellationToken ct = default)
    {
        var completedIds = new HashSet<string>(StringComparer.Ordinal);
        var incompleteBatches = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var orderedIncompleteKeys = new List<string>();

        var total = Mind.Events.Count;
        var chunkSize = Math.Max(1, _tuning.RebuildChunkSize);
        for (long from = 1; from <= total; from += chunkSize)
        {
            var to = Math.Min(total, from + chunkSize - 1);
            var slice = Mind.Events.ReadRange(from, to);
            foreach (var ev in slice)
            {
                if (ev.Kind == ImBatchEventKind && TryReadBatchPayload(ev.Payload, out var batchId, out var ids))
                {
                    if (!incompleteBatches.ContainsKey(batchId))
                        orderedIncompleteKeys.Add(batchId);
                    incompleteBatches[batchId] = ids;
                }
                else if (ev.Kind == ImBatchDoneEventKind && TryReadBatchId(ev.Payload, out var doneId))
                {
                    if (incompleteBatches.Remove(doneId, out var doneIds))
                    {
                        foreach (var id in doneIds) completedIds.Add(id);
                    }
                }
            }
        }

        if (completedIds.Count > 0)
            _inbox.MarkRead(completedIds, _clock.Now);

        var recoveredCount = 0;

        // 先补跑崩溃时未跑完的批次
        foreach (var batchId in orderedIncompleteKeys)
        {
            if (!incompleteBatches.TryGetValue(batchId, out var ids)) continue;
            var lines = _inbox.GetByIds(ids);
            if (lines.Count == 0)
            {
                AppendBatchDone(batchId);
                continue;
            }

            if (lines[0].Place.Kind == PlaceKind.Private)
            {
                await ExecuteOwnerPrivateBatchAsync(lines, existingBatchId: batchId, ct).ConfigureAwait(false);
                recoveredCount += lines.Count;
            }
        }

        // 再处理未读且未进任何已完成批次的私聊消息
        var unreadPrivate = _inbox.GetUnread(PlaceKind.Private)
            .Where(l => !completedIds.Contains(l.Id))
            .ToList();
        if (unreadPrivate.Count > 0)
        {
            var regular = new List<ChatLine>();
            foreach (var line in unreadPrivate)
            {
                if (await TryHandleOwnerCommandAsync(line, ct).ConfigureAwait(false))
                    continue;
                regular.Add(line);
            }
            if (regular.Count > 0)
            {
                await ExecuteOwnerPrivateBatchAsync(regular, existingBatchId: null, ct).ConfigureAwait(false);
                recoveredCount += regular.Count;
            }
        }

        // 未读的群消息装回 GroupWatcher（不直接进 Mind 日志，等满足触发条件再看）
        foreach (var groupLine in _inbox.GetUnread(PlaceKind.Group))
        {
            _groupWatcher.AddLine(groupLine, groupLine.At);
            OnGroupLineReceived?.Invoke(groupLine);
        }
        if (_groupWatcher.HasPendingUnread)
            _dispatchSignal.Release();

        return recoveredCount;
    }

    /// <summary>运行宿主主循环；取消 ct 时先停收消息，等当前回合处理并发完再退出。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await ReconcileOnStartupAsync(ct).ConfigureAwait(false);

        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var residentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var dispatchCts = new CancellationTokenSource();

        var receiveTask = RunReceiveLoopAsync(receiveCts.Token);
        var residentTask = Mind.RunResidentLoopAsync(residentCts.Token);
        var dispatchTask = RunPrivateDispatchLoopAsync(dispatchCts.Token);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }

        // 优雅停机：先停收消息、停自主唤醒，再等正在进行的这一轮结束与发送队列排空
        receiveCts.Cancel();
        residentCts.Cancel();
        try { await receiveTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        try { await residentTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

        dispatchCts.Cancel();
        _dispatchSignal.Release();
        try { await dispatchTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

        if (_inFlightTurn is { } running)
        {
            try { await running.ConfigureAwait(false); } catch { }
        }
        await _outputSink.DrainAllSendsAsync().ConfigureAwait(false);
    }

    /// <summary>直接送入一条私聊消息（按连发合并或同场合打断规则调度）。</summary>
    public async Task EnqueueIncomingLineAsync(ChatLine line, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Place.Kind == PlaceKind.Group)
        {
            _groupWatcher.AddLine(line, _clock.Now);
            OnGroupLineReceived?.Invoke(line);
            _dispatchSignal.Release();
            return;
        }

        if (!line.IsOwner)
        {
            if (!_config.AllowNonOwnerPrivate || Mind.Social.IsSenderBlocked(line.SenderId) || Mind.Social.IsPlaceMuted(line.Place.Id))
                return;

            var externalDm = new IncomingMessage(
                line.Id,
                line.SenderName,
                line.Text,
                InboundAuthority.Human,
                InboundDelivery.Wake,
                IsOwner: false,
                Timestamp: line.At,
                External: true,
                Place: line.Place);
            Mind.EnqueueMessage(externalDm);
            _inbox.MarkRead([line.Id], _clock.Now);
            return;
        }

        if (await TryHandleOwnerCommandAsync(line, ct).ConfigureAwait(false))
            return;

        // 如果她此刻正在私聊里说话，同场合立刻插话打断
        if (Mind.ActivePlace is { } active && string.Equals(active.Id, _ownerPlace.Id, StringComparison.Ordinal))
        {
            var cutInMsg = new IncomingMessage(
                line.Id,
                line.SenderName,
                line.Text,
                InboundAuthority.Human,
                InboundDelivery.Interrupt,
                IsOwner: true,
                Timestamp: line.At,
                External: false,
                Place: line.Place);
            if (Mind.TryCutIn(cutInMsg))
            {
                lock (_activeBatchGate) _activeTurnLineIds.Add(line.Id);
                return;
            }
        }

        var now = _clock.Now;
        lock (_privateGate)
        {
            if (_privateBuffer.Count == 0)
                _privateFirstAt = now;
            _privateLastAt = now;
            _privateBuffer.Add(line);
        }
        _dispatchSignal.Release();
    }

    /// <summary>立即把当前已缓冲的私聊短句合成一轮执行（测试或优雅关机辅助）。</summary>
    public async Task<MindTurnResult?> FlushPrivateBufferAsync(CancellationToken ct = default)
    {
        ChatLine[] batch;
        lock (_privateGate)
        {
            if (_privateBuffer.Count == 0) return null;
            batch = [.. _privateBuffer];
            _privateBuffer.Clear();
        }
        return await ExecuteOwnerPrivateBatchAsync(batch, existingBatchId: null, ct).ConfigureAwait(false);
    }

    /// <summary>执行一批已收到的主人私聊消息，记录 im-batch / im-batch-done 并在完成后标已读。</summary>
    internal async Task<MindTurnResult> ExecuteOwnerPrivateBatchAsync(
        IReadOnlyList<ChatLine> lines,
        string? existingBatchId,
        CancellationToken ct)
    {
        var ids = lines.Select(l => l.Id).ToList();
        var batchId = existingBatchId ?? Guid.NewGuid().ToString("N");
        if (existingBatchId is null)
            AppendBatchStart(batchId, _ownerPlace.Id, ids);

        lock (_activeBatchGate)
        {
            _activeTurnLineIds.Clear();
            _activeTurnLineIds.AddRange(ids);
        }

        var combinedText = string.Join("\n", lines.Select(l => l.Text));
        var last = lines[^1];
        var incoming = new IncomingMessage(
            Id: ids.Count == 1 ? ids[0] : $"batch:{batchId}",
            From: last.SenderName,
            Text: combinedText,
            InboundAuthority.Human,
            InboundDelivery.Steer,
            IsOwner: true,
            Timestamp: last.At,
            External: false,
            Place: _ownerPlace);

        var task = Mind.ConverseAsync(incoming, ct);
        _inFlightTurn = task;
        MindTurnResult result;
        try
        {
            result = await task.ConfigureAwait(false);
            await _outputSink.DrainTurnSendsAsync(result.TurnId).ConfigureAwait(false);
        }
        finally
        {
            _inFlightTurn = null;
        }

        List<string> allHandledIds;
        lock (_activeBatchGate)
        {
            allHandledIds = [.. _activeTurnLineIds];
            _activeTurnLineIds.Clear();
        }

        AppendBatchDone(batchId);
        _inbox.MarkRead(allHandledIds, _clock.Now);
        return result;
    }

    /// <summary>判断并执行主人私聊里的宿主管理命令（/status、/switch 及可扩展命令），绝不写进 Mind 日志。</summary>
    public async Task<bool> TryHandleOwnerCommandAsync(ChatLine line, CancellationToken ct = default)
    {
        if (!line.IsOwner || line.Place.Kind != PlaceKind.Private) return false;
        var trimmed = line.Text.Trim();
        if (!trimmed.StartsWith('/')) return false;

        var space = trimmed.IndexOfAny([' ', '\t', '\n', '\r']);
        var rawCmd = space < 0 ? trimmed : trimmed[..space];
        var args = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim();
        var at = rawCmd.IndexOf('@');
        var cmd = (at < 0 ? rawCmd : rawCmd[..at]).ToLowerInvariant();

        string? reply = cmd switch
        {
            "/status" => FormatStatusReply(),
            "/switch" => await HandleSwitchCommandAsync(ct).ConfigureAwait(false),
            "/pins" => FormatPinsReply(),
            "/recent" => FormatRecentReply(),
            "/pin" => HandleOwnerPinCommand(args),
            "/unpin" => HandleOwnerUnpinCommand(args),
            "/forget" => HandleOwnerForgetCommand(args),
            "/social" => Mind.Social.FormatSummary(),
            _ => ExtraCommandHandler is not null
                ? await ExtraCommandHandler(cmd, args, ct).ConfigureAwait(false)
                : null,
        };

        if (reply is null) return false;

        _inbox.MarkRead([line.Id], _clock.Now);
        await _channel.SendAsync(line.Place, reply, line.Id.StartsWith("tg:", StringComparison.Ordinal) ? ExtractMessageId(line.Id) : null, ct).ConfigureAwait(false);
        return true;
    }

    private async Task RunReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var line in _channel.ReceiveAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) break;
                await EnqueueIncomingLineAsync(line, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _observer.Error("IM 接收循环异常退出", ex);
        }
    }

    /// <summary>执行一批已就绪的群聊消息：群消息一律标 External=true 且 IsOwner=false（不能打断、手不动），只把她看过的进日志。</summary>
    internal async Task<MindTurnResult> ExecuteGroupBatchAsync(GroupBatch batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var shownIds = batch.ShownLines.Select(l => l.Id).ToArray();
        var batchId = Guid.NewGuid().ToString("N");
        AppendBatchStart(batchId, batch.Place.Id, shownIds);

        var last = batch.ShownLines[^1];
        var incoming = new IncomingMessage(
            Id: $"group:{batchId}",
            From: batch.Place.Name,
            Text: batch.FormattedBody,
            Authority: InboundAuthority.Human,
            Delivery: InboundDelivery.Wake,
            IsOwner: last.IsOwner,
            Timestamp: last.At,
            External: true, // 群成员的话标 External，不能打断她
            Place: batch.Place);

        var task = Mind.ConverseAsync(incoming, ct);
        _inFlightTurn = task;
        MindTurnResult result;
        try
        {
            result = await task.ConfigureAwait(false);
            await _outputSink.DrainTurnSendsAsync(result.TurnId).ConfigureAwait(false);
        }
        finally
        {
            _inFlightTurn = null;
        }

        if (!batch.WasDirectCall && MindTuning.NormalizeOptionalLimit(_tuning.GroupMaxProactiveSpeaks) is not null)
        {
            var groupSpokenCount = result.SpokenSegments.Count(s => string.Equals(s.Place.Id, batch.Place.Id, StringComparison.Ordinal));
            if (groupSpokenCount > 0)
                _groupWatcher.RecordProactiveSpeak(batch.Place.Id, _clock.Now, groupSpokenCount);
        }

        AppendBatchDone(batchId);
        // 把这一批覆盖到的全部群未读（含前面跳过的 N 句）在 archive.db 标已读，避免反复重看
        _inbox.MarkRead(batch.AllUnread.Select(l => l.Id), _clock.Now);
        return result;
    }

    /// <summary>
    /// 电脑睡醒后积压消息合批处理：按场合（私聊 1 轮，每个有未读的群各 1 轮）一次性合并处理，绝不一句一句补回。
    /// </summary>
    public async Task<int> CoalesceBacklogAfterWakeAsync(CancellationToken ct = default)
    {
        var turns = 0;

        // 1. 私聊积压合为一轮（优先）
        ChatLine[] privateBatch;
        lock (_privateGate)
        {
            privateBatch = _privateBuffer.Count > 0 ? [.. _privateBuffer] : [];
            _privateBuffer.Clear();
        }
        if (privateBatch.Length > 0)
        {
            await ExecuteOwnerPrivateBatchAsync(privateBatch, existingBatchId: null, ct).ConfigureAwait(false);
            turns++;
        }

        // 2. 各群聊积压按场合各合为一轮
        var groupBatches = _groupWatcher.DrainAllAsBatches(_clock.Now);
        foreach (var batch in groupBatches)
        {
            await ExecuteGroupBatchAsync(batch, ct).ConfigureAwait(false);
            turns++;
        }

        _lastDispatchClockAt = _clock.Now;
        return turns;
    }

    private async Task RunPrivateDispatchLoopAsync(CancellationToken stopToken)
    {
        _lastDispatchClockAt = _clock.Now;
        while (!stopToken.IsCancellationRequested)
        {
            var now = _clock.Now;
            var suppressAmbient = IsDailyLimitReached;

            // 检测电脑休眠睡醒引起的长时间跳变：把积压的私聊/群聊消息按场合一次性合批，而不是逐句补回
            if (_tuning.WakeCoalesceGap > TimeSpan.Zero &&
                now - _lastDispatchClockAt >= _tuning.WakeCoalesceGap &&
                (HasBufferedPrivate() || _groupWatcher.HasPendingUnread))
            {
                await CoalesceBacklogAfterWakeAsync(CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            _lastDispatchClockAt = now;

            // 1. 私聊严格优先于群聊
            ChatLine[]? readyPrivate = null;
            DateTimeOffset? privateWakeAt = null;
            lock (_privateGate)
            {
                if (_privateBuffer.Count > 0)
                {
                    var byDebounce = _privateLastAt + _tuning.PrivateMergeDebounce;
                    var byMaxWait = _privateFirstAt + _tuning.PrivateMergeMaxWait;
                    var flushAt = byDebounce < byMaxWait ? byDebounce : byMaxWait;
                    if (now >= flushAt)
                    {
                        readyPrivate = [.. _privateBuffer];
                        _privateBuffer.Clear();
                    }
                    else
                    {
                        privateWakeAt = flushAt;
                    }
                }
            }

            if (readyPrivate is not null)
            {
                await ExecuteOwnerPrivateBatchAsync(readyPrivate, existingBatchId: null, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            // 2. 只有私聊没有正在等待/就绪的消息时，才处理已就绪的群聊批次
            if (privateWakeAt is null)
            {
                var readyGroup = _groupWatcher.TryTakeReadyBatch(now, suppressAmbient);
                if (readyGroup is not null)
                {
                    await ExecuteGroupBatchAsync(readyGroup, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
            }

            // 3. 计算下次唤醒时间：取私聊防抖与群聊触发时间中更早的那个
            var groupWakeAt = _groupWatcher.GetNextWakeTime(now, suppressAmbient);
            DateTimeOffset? nextWake = (privateWakeAt, groupWakeAt) switch
            {
                ({ } p, { } g) => p < g ? p : g,
                ({ } p, null) => p,
                (null, { } g) => g,
                _ => null,
            };

            try
            {
                if (nextWake is null)
                {
                    await _dispatchSignal.WaitAsync(stopToken).ConfigureAwait(false);
                }
                else
                {
                    var remaining = nextWake.Value - _clock.Now;
                    if (remaining > TimeSpan.Zero)
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                        var delayTask = _clock.DelayAsync(remaining, waitCts.Token);
                        var signalTask = _dispatchSignal.WaitAsync(waitCts.Token);
                        await Task.WhenAny(delayTask, signalTask).ConfigureAwait(false);
                        waitCts.Cancel();
                    }
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private string FormatStatusReply()
    {
        var lastTalk = Mind.LastTalkAt is { } lt
            ? lt.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture)
            : "暂无";
        var limitText = _config.DailyTokenLimit > 0
            ? $"{DailyTokensUsed} / {_config.DailyTokenLimit}{(IsDailyLimitReached ? "（已达上限，暂停自主醒来）" : string.Empty)}"
            : $"{DailyTokensUsed}（不限）";
        return $"状态：第 {Mind.Events.CurrentGeneration} 代，本代 {Mind.TurnsInCurrentGeneration} 轮。\n" +
               $"闹钟间隔：{Mind.Alarm.CurrentInterval.TotalMinutes:0.##} 分钟；上次说话：{lastTalk}。\n" +
               $"今日 Token：{limitText}。";
    }

    private async Task<string> HandleSwitchCommandAsync(CancellationToken ct)
    {
        var beforeGen = Mind.Events.CurrentGeneration;
        var written = await Mind.SwitchGenerationAsync("manual", keepRecentTurns: false, ct).ConfigureAwait(false);
        var afterGen = Mind.Events.CurrentGeneration;
        if (written is not null && afterGen > beforeGen)
        {
            _observer.LogGenerationSwitch(beforeGen, afterGen, "manual");
            return written.Count > 0
                ? $"已手动换代到第 {afterGen} 代（写下 {written.Count} 件事）。"
                : $"已手动换代到第 {afterGen} 代。";
        }
        return "换代未完成（可能暂无新内容或模型调用失败）。";
    }

    private string FormatPinsReply()
    {
        Mind.Memory.SyncFromLog(Mind.Events);
        var pins = Mind.Memory.GetPinnedThings();
        if (pins.Count == 0) return "当前没有钉住的事。";
        return "已钉住的事：\n" + string.Join("\n", pins.Select(t =>
            $"- #{t.Id}{(t.ByOwner ? "（主人钉住）" : string.Empty)} {t.What}"));
    }

    private string FormatRecentReply()
    {
        Mind.Memory.SyncFromLog(Mind.Events);
        var recent = Mind.Memory.GetRecentThings(20);
        if (recent.Count == 0) return "还没有写下的事。";
        return "最近写下的事：\n" + string.Join("\n", recent.Select(t =>
        {
            var tag = t.Weight switch { Weight.Pinned => "钉住", Weight.LetGo => "放下", _ => "普通" };
            var rep = t.ReplacedBy is { } r ? $"，已被 #{r} 取代" : string.Empty;
            return $"- #{t.Id} [{t.At.ToLocalTime():M月d日 HH:mm} · {tag}{rep}] {t.What}";
        }));
    }

    private string HandleOwnerPinCommand(string args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return "用法：/pin 内容或编号";

        var trimmed = args.Trim();
        var idText = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var existingId) && existingId > 0 &&
            Mind.Memory.GetThing(existingId) is not null)
        {
            var res = Mind.Memory.MarkThing(Mind.Events, existingId, "pin", by: "owner", timestamp: _clock.Now);
            if (!res.Success) return res.Message;
            Mind.AddPendingNotice($"主人刚刚钉住了一件事（#{res.Thing!.Id}）：{res.Thing.What}");
            return $"已钉住 #{res.Thing.Id}：{res.Thing.What}";
        }

        var seq = Math.Max(1, Mind.Events.Count);
        var created = Mind.Memory.WriteThing(Mind.Events, new ThingDraft(
            What: trimmed,
            Weight: Weight.Pinned,
            From: seq,
            To: seq,
            Place: _ownerPlace,
            By: "owner",
            Timestamp: _clock.Now));
        if (!created.Success) return created.Message;
        Mind.AddPendingNotice($"主人刚刚钉住了一件事（#{created.Thing!.Id}）：{created.Thing.What}");
        return $"已记下并钉住 #{created.Thing.Id}：{created.Thing.What}";
    }

    private string HandleOwnerUnpinCommand(string args)
    {
        var id = ParseThingIdArg(args);
        if (id is null) return "用法：/unpin 编号";
        var res = Mind.Memory.MarkThing(Mind.Events, id.Value, "normal", by: "owner", timestamp: _clock.Now);
        return res.Success ? $"已取消钉住 #{id.Value}：{res.Thing!.What}" : res.Message;
    }

    private string HandleOwnerForgetCommand(string args)
    {
        var id = ParseThingIdArg(args);
        if (id is null) return "用法：/forget 编号";
        var res = Mind.Memory.MarkThing(Mind.Events, id.Value, "let_go", by: "owner", timestamp: _clock.Now);
        if (!res.Success) return res.Message;
        Mind.AddPendingNotice($"主人刚刚让你放下了一件事（#{res.Thing!.Id}）：{res.Thing.What}");
        return $"已放下 #{id.Value}（降低权重，未删除）：{res.Thing.What}";
    }

    private static long? ParseThingIdArg(string args)
    {
        var trimmed = (args ?? string.Empty).Trim();
        if (trimmed.StartsWith('#')) trimmed = trimmed[1..];
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    private (bool Allowed, bool AuthorizedByOwner, string? RefusalReason) EvaluateHostHandPolicy(
        IncomingMessage? message,
        ChatPlace turnPlace)
    {
        if (message is not null && message.IsOwnerPrivate(_ownerPlace))
            return (true, true, null);
        if (message is { Authority: InboundAuthority.Agent, FromAuthorizedHand: true })
            return (true, true, null);
        if (message is null || message is { Authority: InboundAuthority.Agent })
            return _config.Hands.AllowInAutonomousWake
                ? (true, false, null)
                : (false, false, "配置已关闭自主醒来时的派手权限（hands.allowInAutonomousWake=false）。");
        if (turnPlace.Kind == PlaceKind.Group)
            return _config.Hands.AllowInGroups
                ? (true, message.IsOwner, null)
                : (false, false, "群聊默认未开放派手（如需放开，请在 amadeus.json 设置 hands.allowInGroups=true）。");
        return _config.Hands.AllowFromNonOwnerPrivate
            ? (true, false, null)
            : (false, false, "非主人私聊默认未开放派手（如需放开，请在 amadeus.json 设置 hands.allowFromNonOwnerPrivate=true）。");
    }

    private Capability CreateReadArchiveCapability()
    {
        var def = new PureToolDefinition(
            "read_archive",
            "翻看 IM 归档消息（archive.db），包括此前跳过的群聊、静音或潜伏期间的消息。",
            """{"type":"object","properties":{"place_id":{"type":"string","description":"可选：场合 ID（如 tg:-100...）"},"sender_id":{"type":"string","description":"可选：发送者 ID"},"limit":{"type":"integer","description":"可选：返回最近多少条（不传则按配置默认或全部）"}}}""");
        return new Capability(
            CapabilityDescriptor.Meta(def, ToolEffect.Read) with { MaxResultChars = 32 * 1024 },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                var placeId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("place_id", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var senderId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("sender_id", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                int? limit = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var lv) && lv > 0 ? lv : _tuning.GroupMaxBatchMessages;
                var lines = _inbox.QueryArchive(placeId, senderId, limit);
                if (lines.Count == 0)
                    return Task.FromResult(new PureToolResult(call.Id, true, "归档里没有找到符合条件的消息。"));

                var text = string.Join("\n", lines.Select(line =>
                    $"[{line.At.ToLocalTime():yyyy-MM-dd HH:mm}] [{line.Place.Name}/{line.Place.Id}] {line.SenderName}({line.SenderId})：{line.Text}"));
                return Task.FromResult(new PureToolResult(call.Id, true, text));
            });
    }

    private bool HasBufferedPrivate() { lock (_privateGate) return _privateBuffer.Count > 0; }

    private string BuildDefaultPlaceDescription()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(MindEnvironment.DescribeMachine());
        sb.Append($"{_config.Owner.Name}可以通过 Telegram 找到你。");
        if (_config.Projects is { Count: > 0 })
        {
            var items = _config.Projects
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}({(string.IsNullOrWhiteSpace(kv.Value.PermissionMode) ? "plan" : kv.Value.PermissionMode)})");
            sb.Append($"派手时可用 fufucode 处理以下项目：{string.Join("、", items)}。");
        }
        return sb.ToString();
    }

    private void RecordTurnUsage(MindTurnResult result)
    {
        long totalToday;
        lock (_usageGate)
        {
            ResetDailyCounterIfNeededLocked();
            if (result.Usage is { } u)
                _dailyTokensUsed += Math.Max(0L, u.InputTokens ?? 0L) + Math.Max(0L, u.OutputTokens ?? 0L);
            totalToday = _dailyTokensUsed;
        }
        _observer.LogTurn(result, totalToday, _config.DailyTokenLimit);
    }

    private void ResetDailyCounterIfNeededLocked()
    {
        var today = DateOnly.FromDateTime(_clock.Now.LocalDateTime);
        if (today != _usageDate)
        {
            _usageDate = today;
            _dailyTokensUsed = 0;
        }
    }

    private void AppendBatchStart(string batchId, string placeId, IReadOnlyList<string> lineIds)
    {
        Mind.Events.Append(new KernelEvent(ImBatchEventKind, Detail: $"{placeId}:{lineIds.Count}")
        {
            Payload = JsonSerializer.SerializeToElement(new { batchId, placeId, ids = lineIds }),
        });
    }

    private void AppendBatchDone(string batchId)
    {
        Mind.Events.Append(new KernelEvent(ImBatchDoneEventKind, Detail: batchId)
        {
            Payload = JsonSerializer.SerializeToElement(new { batchId }),
        });
    }

    private static bool TryReadBatchPayload(JsonElement? payload, out string batchId, out List<string> ids)
    {
        batchId = string.Empty;
        ids = [];
        if (payload is not { ValueKind: JsonValueKind.Object } obj) return false;
        if (!obj.TryGetProperty("batchId", out var bid) || bid.ValueKind != JsonValueKind.String) return false;
        batchId = bid.GetString() ?? string.Empty;
        if (batchId.Length == 0) return false;
        if (obj.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                    ids.Add(id);
            }
        }
        return true;
    }

    private static bool TryReadBatchId(JsonElement? payload, out string batchId)
    {
        batchId = string.Empty;
        if (payload is not { ValueKind: JsonValueKind.Object } obj) return false;
        if (!obj.TryGetProperty("batchId", out var bid) || bid.ValueKind != JsonValueKind.String) return false;
        batchId = bid.GetString() ?? string.Empty;
        return batchId.Length > 0;
    }

    private static string? ExtractMessageId(string lineId)
    {
        var lastColon = lineId.LastIndexOf(':');
        return lastColon >= 0 && lastColon + 1 < lineId.Length ? lineId[(lastColon + 1)..] : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _outputSink.DrainAllSendsAsync().ConfigureAwait(false);
        _outputSink.Dispose();
        Mind.Dispose();
        _dispatchSignal.Dispose();
    }

    /// <summary>
    /// 连接 AmadeusMind 输出与 IChatChannel 的流式出口：
    /// - 首个 &lt;say&gt; 开始才显示 typing，每 4 秒续期；纯内心不发 typing；
    /// - 每个闭合 &lt;say&gt; 立即串行发出；
    /// - 被打断时只把已发出的片段汇报给内核。
    /// </summary>
    private sealed class HostOutputSink : IMindOutputSink, IDisposable
    {
        private readonly IChatChannel _channel;
        private readonly HostObserver _observer;
        private readonly IMindClock _clock;
        private readonly MindTuning _tuning;
        private readonly Action<string> _onSendFailed;
        private readonly Action<MindTurnResult> _onTurnUsage;

        private readonly Lock _gate = new();
        private readonly Dictionary<string, TurnDeliveryState> _turns = new(StringComparer.Ordinal);
        private string? _activeTurnId;

        public HostOutputSink(
            IChatChannel channel,
            HostObserver observer,
            IMindClock clock,
            MindTuning tuning,
            Action<string> onSendFailed,
            Action<MindTurnResult> onTurnUsage)
        {
            _channel = channel;
            _observer = observer;
            _clock = clock;
            _tuning = tuning;
            _onSendFailed = onSendFailed;
            _onTurnUsage = onTurnUsage;
        }

        public void OnSayDelta(string turnId, int segmentIndex, Utterance delta)
        {
            TurnDeliveryState state;
            bool startTyping;
            lock (_gate)
            {
                _activeTurnId = turnId;
                state = GetOrCreateLocked(turnId);
                startTyping = state.EnsureTypingStarted(delta.Place, out var cts);
                if (startTyping)
                    _ = RunTypingLoopAsync(delta.Place, cts.Token);
            }
        }

        public void OnSayCompleted(string turnId, int segmentIndex, Utterance utterance)
        {
            TurnDeliveryState state;
            lock (_gate)
            {
                _activeTurnId = turnId;
                state = GetOrCreateLocked(turnId);
                state.StopTyping(utterance.Place);
                state.EnqueueSend(async () =>
                {
                    try
                    {
                        await _channel.SendAsync(utterance.Place, utterance.Text, replyToId: null, CancellationToken.None).ConfigureAwait(false);
                        state.RecordSent(utterance);
                    }
                    catch (Exception ex)
                    {
                        _observer.Error($"向「{utterance.Place.Name}」发送消息失败", ex);
                        _onSendFailed($"上一轮有一句话没发出去（{utterance.Place.Name}）：{utterance.Text}");
                    }
                });
            }
        }

        public string? ResolveInterruptedSpeech(string generatedRaw, string streamedSpoken)
        {
            lock (_gate)
            {
                if (_activeTurnId is null || !_turns.TryGetValue(_activeTurnId, out var state))
                    return string.Empty;
                state.StopAllTyping();
                return state.FormatAlreadySentAsSayTags();
            }
        }

        public void OnTurnCompleted(MindTurnResult result)
        {
            lock (_gate)
            {
                if (_turns.TryGetValue(result.TurnId, out var state))
                    state.StopAllTyping();
                if (_activeTurnId == result.TurnId)
                    _activeTurnId = null;
            }
            _onTurnUsage(result);
        }

        public async Task DrainTurnSendsAsync(string turnId)
        {
            Task tail;
            lock (_gate)
            {
                if (!_turns.TryGetValue(turnId, out var state)) return;
                tail = state.PendingSendTail;
            }
            try { await tail.ConfigureAwait(false); }
            finally
            {
                lock (_gate)
                {
                    if (_turns.Remove(turnId, out var removed))
                        removed.StopAllTyping();
                }
            }
        }

        public async Task DrainAllSendsAsync()
        {
            TurnDeliveryState[] all;
            lock (_gate)
            {
                all = [.. _turns.Values];
                _turns.Clear();
            }
            foreach (var state in all)
            {
                state.StopAllTyping();
                try { await state.PendingSendTail.ConfigureAwait(false); } catch { }
            }
        }

        private async Task RunTypingLoopAsync(ChatPlace place, CancellationToken ct)
        {
            var interval = _tuning.TypingRefreshInterval;
            DateTimeOffset? maxDeadline = _tuning.TypingMaxDuration is { } cap && cap > TimeSpan.Zero
                ? _clock.Now + cap
                : null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _channel.ShowTypingAsync(place, ct).ConfigureAwait(false);
                    if (maxDeadline is { } d && _clock.Now >= d) break;
                    await _clock.DelayAsync(interval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        private TurnDeliveryState GetOrCreateLocked(string turnId)
        {
            if (!_turns.TryGetValue(turnId, out var state))
                _turns[turnId] = state = new TurnDeliveryState();
            return state;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var state in _turns.Values)
                    state.StopAllTyping();
                _turns.Clear();
            }
        }

        private sealed class TurnDeliveryState
        {
            private readonly Lock _lock = new();
            private readonly Dictionary<string, CancellationTokenSource> _typing = new(StringComparer.Ordinal);
            private readonly List<Utterance> _sent = [];
            private Task _sendTail = Task.CompletedTask;

            public Task PendingSendTail { get { lock (_lock) return _sendTail; } }

            public bool EnsureTypingStarted(ChatPlace place, out CancellationTokenSource cts)
            {
                lock (_lock)
                {
                    if (_typing.TryGetValue(place.Id, out var existing) && !existing.IsCancellationRequested)
                    {
                        cts = existing;
                        return false;
                    }
                    cts = new CancellationTokenSource();
                    _typing[place.Id] = cts;
                    return true;
                }
            }

            public void StopTyping(ChatPlace place)
            {
                CancellationTokenSource? cts;
                lock (_lock)
                {
                    if (!_typing.Remove(place.Id, out cts)) return;
                }
                cts.Cancel();
                cts.Dispose();
            }

            public void StopAllTyping()
            {
                CancellationTokenSource[] all;
                lock (_lock)
                {
                    all = [.. _typing.Values];
                    _typing.Clear();
                }
                foreach (var cts in all)
                {
                    cts.Cancel();
                    cts.Dispose();
                }
            }

            public void EnqueueSend(Func<Task> work)
            {
                lock (_lock)
                {
                    _sendTail = _sendTail.ContinueWith(_ => work(), TaskScheduler.Default).Unwrap();
                }
            }

            public void RecordSent(Utterance utterance)
            {
                lock (_lock) _sent.Add(utterance);
            }

            public string FormatAlreadySentAsSayTags()
            {
                lock (_lock)
                {
                    if (_sent.Count == 0) return string.Empty;
                    return string.Join("\n", _sent.Select(u => $"<say>{u.Text}</say>"));
                }
            }
        }
    }
}
