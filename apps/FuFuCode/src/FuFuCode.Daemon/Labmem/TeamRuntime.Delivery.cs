using System.Collections.Concurrent;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // 按成员分片的短交接锁：跨成员/跨团队投递 100% 并发，多成员操作严格按 Ordinal 字典序加锁零死锁。
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _memberHandoffs = new(StringComparer.Ordinal);

    private async Task<IDisposable> AcquireHandoffAsync(string memberId, CancellationToken ct)
    {
        var gate = _memberHandoffs.GetOrAdd(memberId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new SemaphoreLease(gate);
    }

    private async Task<IDisposable> AcquireHandoffsAsync(IEnumerable<string> memberIds, CancellationToken ct)
    {
        var ordered = memberIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0) return EmptyLease.Instance;
        if (ordered.Length == 1) return await AcquireHandoffAsync(ordered[0], ct).ConfigureAwait(false);
        var acquired = new List<SemaphoreSlim>(ordered.Length);
        try
        {
            foreach (var id in ordered)
            {
                var gate = _memberHandoffs.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
                acquired.Add(gate);
            }
            return new MultiSemaphoreLease(acquired);
        }
        catch
        {
            for (var i = acquired.Count - 1; i >= 0; i--) acquired[i].Release();
            throw;
        }
    }

    private sealed class EmptyLease : IDisposable
    {
        public static readonly EmptyLease Instance = new();
        public void Dispose() { }
    }

    private sealed class MultiSemaphoreLease(List<SemaphoreSlim> gates) : IDisposable
    {
        private List<SemaphoreSlim>? _gates = gates;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gates, null) is not { } list) return;
            for (var i = list.Count - 1; i >= 0; i--) list[i].Release();
        }
    }

    internal void Recover()
    {
        _shutdown.Token.Register(StopWaitTimers);
        var hotTeams = new List<TeamSnapshot>();
        foreach (var catalog in _store.ListCatalog())
        {
            if (!catalog.IsHot) continue;
            if (_store.Get(catalog.Id) is { } team) hotTeams.Add(team);
        }
        lock (_gate)
        {
            // Restart never grants a closed team permission to wake the model. Its original
            // absolute deadlines are reconciled on the next interactive resume instead.
            foreach (var team in hotTeams)
                if (!team.RunsWithoutWindow && TeamHooks.HasPendingWork(team))
                    _pausedWaitTeams.Add(team.Id);
            _routesReady = true;
        }
        foreach (var team in hotTeams) _ = RecoverAsync(team);
    }

    private async Task RecoverAsync(TeamSnapshot team)
    {
        try
        {
            // Never let a replayed intent jump the lifetime barrier or precede the unknown-effect check.
            if (team.RunsWithoutWindow) await SetLifetimeAsync(team.Id, "resume").ConfigureAwait(false);
            foreach (var notice in _store.Pending(team.Id))
            {
                // For a human the intent already committed the inbox entry.
                if (notice.To == "human")
                {
                    lock (_gate) Save(Get(team.Id), "delivered", notice);
                }
                else if (IsPassiveDelivery(notice.Delivery) || Member(Get(team.Id), notice.To).State != "suspended")
                    Dispatch(team.Id, notice);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { _services.Log.Write($"Recover {team.Id}: {ex.Message}"); }
    }

    private void Dispatch(string teamId, TeamNotice notice)
    {
        _ = Task.Run(async () =>
        {
            try { await DeliverAsync(teamId, notice, _shutdown.Token).ConfigureAwait(false); }
            catch (Exception) when (_shutdown.IsCancellationRequested) { }
            catch (Exception ex) { _services.Log.Write($"Labmem delivery {notice.Id}: {ex.Message}"); }
        });
    }

    private enum ReplySuspensionMatch { Dropped, Ready, Released }

    private async Task<ReplySuspensionMatch> AwaitSuspensionAsync(string teamId, HubSession session, KernelEventLog log,
        TeamNotice notice, CancellationToken token)
    {
        var call = Require(notice.InReplyTo);
        var history = log.Read();
        bool Ready() => log.PendingSuspensions.Any(e => e.Call?.Id == call);
        if (Ready() || history.Any(e => e.Inbound?.Id == notice.DeliveryId)) return ReplySuspensionMatch.Ready;
        if (history.Any(e => e.Kind == "resumed" && e.Call?.Id == call)) return ReplySuspensionMatch.Released;
        // A different batch can reuse the same call ID. Only the receipt of THIS reply is evidence
        // of prior delivery. Subscribe after the watermark and relinquish the pin on stop/settle.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var stream = log.Subscribe(history.LastOrDefault()?.Sequence ?? 0, cancel.Token).GetAsyncEnumerator();
        var next = stream.MoveNextAsync().AsTask();
        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (!_store.IsPending(teamId, notice.DeliveryId)) return ReplySuspensionMatch.Dropped;
                    changed = _changed.Task;
                }
                if (Ready()) return ReplySuspensionMatch.Ready;
                if (!session.State.Busy && !next.IsCompleted)
                {
                    if (log.Read().Any(e => e.Kind == "resumed" && e.Call?.Id == call))
                        return ReplySuspensionMatch.Released;
                    throw new InvalidOperationException("未找到等待该答复的工具调用，已停止自动恢复。");
                }
                if (await Task.WhenAny(next, changed).ConfigureAwait(false) != next) continue;
                if (!await next.ConfigureAwait(false)) return ReplySuspensionMatch.Dropped;
                var entry = stream.Current;
                if (entry.Inbound?.Id == notice.DeliveryId || entry.Kind == "suspended" && entry.Call?.Id == call)
                    return ReplySuspensionMatch.Ready;
                if (entry.Kind == "resumed" && entry.Call?.Id == call)
                    return ReplySuspensionMatch.Released;
                next = stream.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            cancel.Cancel();
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    // Until a running tool writes its receipt, the same event prefix can also describe a crashed
    // worker. A live turn can accept a reply without recovery. Detached workers own only their IDs.
    private static bool HasUnownedEffects(HubSession session, NativeCSharpChatSession native)
    {
        var state = session.State; // HubSession.Busy also includes our own pin.
        if (state.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle) return false;
        var facts = native.TerminalFacts;
        return facts.UnownedUnknown.Any(id => !state.BackgroundCommands.Any(command => command.Id == id)) ||
            facts.ProcessesWithoutObservedExit.Count != 0 && state.BackgroundCommands.Count == 0;
    }

    private static bool IsBlockingLabmemSuspension(KernelEvent entry) =>
        entry.Call is { Id.Length: > 0, Name: CapabilityNames.Team or CapabilityNames.Msg } &&
        entry.Result?.Suspension is { Blocking: true, BeforeApproval: false };

    private static bool IsBackgroundableLabmemSuspension(KernelEvent entry) =>
        IsBlockingLabmemSuspension(entry) &&
        !string.Equals(entry.Result?.Suspension?.WaitingFor, "human", StringComparison.Ordinal);

    private async Task DeliverAsync(string teamId, TeamNotice notice, CancellationToken token)
    {
        try
        {
            var snapshot = Get(teamId);
            var target = Member(snapshot, notice.To);
            if (CannotAct(target)) return;
            if (IsExternalMember(target))
            {
                await DispatchExternalNoticeAsync(teamId, notice, token).ConfigureAwait(false);
                return;
            }
            var authority = notice.From switch
            {
                "human" => InboundAuthority.Human,
                "host" => InboundAuthority.Host,
                "mcp" when notice is { ExternalOperatorRoot: { } root, Delivery: "send" or "steer" } &&
                    root == target.OperatorId => InboundAuthority.Operator,
                _ when notice.From == target.OperatorId || target.Identity?.OperatorChain.Contains(notice.From) == true => InboundAuthority.Operator,
                _ => InboundAuthority.Agent
            };
            var delivery = notice.Delivery switch
            {
                "wake" => InboundDelivery.Wake,
                "reply" => InboundDelivery.Reply,
                "passive" or "passive_in_turn" => InboundDelivery.Passive,
                "send" or "followup" => InboundDelivery.Followup,
                "steer" or "ask" => InboundDelivery.Steer,
                _ => throw new InvalidOperationException("未知投递方式。")
            };
            var isUpwardSend = notice.Delivery == "send" && authority == InboundAuthority.Agent &&
                snapshot.Members.FirstOrDefault(m => m.Id == notice.From)?.OperatorId == target.Id;
            var safePoint = notice.Delivery == "passive_in_turn" ||
                isUpwardSend && CurrentReportSettings().EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn;
            var (session, lease) = await _hub.AcquireAsync(target.Id, token).ConfigureAwait(false);
            using var pin = lease;
            if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } native)
                throw new NotSupportedException("当前会话不支持团队投递。");
            var downgradedPassive = false;
            if (delivery == InboundDelivery.Reply)
            {
                var match = await AwaitSuspensionAsync(teamId, session, log, notice, token).ConfigureAwait(false);
                if (match == ReplySuspensionMatch.Dropped) return;
                if (match == ReplySuspensionMatch.Released)
                {
                    // 原阻塞等待已被人类转入后台或停止：降级为被动通知交付协作结果，绝不误标主成员失败。
                    delivery = InboundDelivery.Passive;
                    safePoint = true;
                    downgradedPassive = true;
                }
                else if (HasUnownedEffects(session, native))
                    throw new InvalidOperationException("存在未知外部效应，停止自动唤醒。");
            }

            using (await AcquireHandoffAsync(target.Id, token).ConfigureAwait(false))
            {
                if (CannotAct(Member(Get(teamId), target.Id)) ||
                    !_store.IsPending(teamId, notice.DeliveryId)) return;
                // A lifetime pause applies to *all* active deliveries, not only team(wait).
                // The intent retains its ID and is drained when the window barrier is lifted.
                if (delivery != InboundDelivery.Passive && HasWindowBarrier(teamId)) return;
                if (delivery != InboundDelivery.Passive && (!log.IsBlocked || delivery == InboundDelivery.Reply))
                    PrepareTurn(session);
                await session.DeliverAsync(new KernelInbound(notice.DeliveryId, notice.From, notice.Body, authority,
                    delivery, downgradedPassive ? null : notice.InReplyTo, notice.Refs,
                    External: (downgradedPassive || IsPassiveDelivery(notice.Delivery)) && authority != InboundAuthority.Agent)
                {
                    SafePoint = safePoint,
                    ReplyRequested = !downgradedPassive && notice.Delivery == "ask",
                }).ConfigureAwait(false);
                lock (_gate)
                {
                    var team = Get(teamId);
                    var member = Member(team, target.Id);
                    // The intent already retired its wait. A new model batch may have started
                    // immediately on receipt and reused the provider call ID; never clear it here.
                    if (delivery != InboundDelivery.Passive && member.WaitingFor == null && member.WaitCall == null &&
                        member.State is "idle" or "suspended" or "running" or "failed")
                    {
                        if (log.IsBlocked) member = member with { State = "suspended" };
                        else if (session.State.Busy) member = ClearStaleFailureOnResume(member) with { State = "running" };
                    }
                    member = WithSessionModel(member, session.State);
                    Save(Replace(team, member), "delivered", notice);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested || _shutdown.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _services.Log.Write($"Labmem delivery {notice.Id}: {ex.Message}");
            var wakeups = new List<TeamNotice>();
            var recordedFailure = false;
            lock (_gate)
            {
                if (_store.Get(teamId) is not { } team) return;
                var member = Member(team, notice.To);
                if (IsTerminated(member) || !_store.IsPending(teamId, notice.DeliveryId)) return;
                var nextRevision = member.OperatorId != null && !member.IsScribe
                    ? member.ResultRevision + 1 : member.ResultRevision;
                var failedMember = member with
                {
                    State = "failed",
                    Result = ex.Message,
                    ResultRevision = nextRevision,
                    WaitingFor = null,
                    WaitCall = null,
                    WaitDeadline = null,
                    ActiveTurnOrigin = null,
                    HumanIntervened = false,
                };
                team = Save(Replace(team, failedMember), "failed", notice);
                DisarmWaitLocked(member.Id);
                team = WakeWaitersLocked(team, wakeups, member.Id);
                if (failedMember.OperatorId is { } failParent && !failedMember.IsScribe)
                {
                    var failOwner = Member(team, failParent);
                    var failReportSettings = CurrentReportSettings();
                    if (!CannotAct(failOwner) && failOwner.WaitCall == null)
                    {
                        if (failReportSettings.WakeOnFailure && MayWake(team, failedMember, failOwner, allowFailed: true))
                        {
                            var failWake = new TeamNotice(Key(), failedMember.Id, failParent,
                                $"成员 {failedMember.Name} ({failedMember.Id}) 投递失败：{ex.Message}", "followup", DateTimeOffset.UtcNow);
                            team = Save(Replace(Replace(team, failedMember with { ResultSeenRevision = nextRevision }),
                                ClearStaleFailureOnResume(failOwner) with { State = "running", ActiveTurnOrigin = "operator", HumanIntervened = false }), "intent", failWake);
                            wakeups.Add(failWake);
                        }
                        else if (failOwner.State == "running" &&
                                 failReportSettings.EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn)
                        {
                            var failAlert = new TeamNotice(Key(), failedMember.Id, failParent,
                                $"下属 {failedMember.Name} ({failedMember.Id}) 投递失败：{TrimTextPreview(ex.Message, 500)}", "passive_in_turn", DateTimeOffset.UtcNow);
                            team = Save(Replace(team, failedMember with { ResultSeenRevision = nextRevision }), "intent", failAlert);
                            wakeups.Add(failAlert);
                        }
                    }
                }
                recordedFailure = true;
            }
            if (recordedFailure)
            {
                if (notice.Delivery == "reply" && notice.InReplyTo is { Length: > 0 } replyCallId)
                    await ClearFailedReplySuspensionAsync(teamId, notice.To, replyCallId, ex.Message).ConfigureAwait(false);
                else if (_hub.FindLive(notice.To) is { } live)
                    live.EmitNotice("error", $"团队协作投递失败：{ex.Message}");
            }
            foreach (var wake in wakeups) Dispatch(teamId, wake);
        }
    }

    private async Task<TeamResult> StopAsync(string teamId, string id, string? actor, CancellationToken token)
    {
        var subtree = new HashSet<string>(StringComparer.Ordinal) { id };
        var suspendedWaitersToUnblock = new List<string>();
        var wakeups = new List<TeamNotice>();
        using (await AcquireTeamScopeAsync("team:" + teamId, token).ConfigureAwait(false))
        {
            string[] targetIds;
            lock (_gate)
            {
                var probe = Get(teamId);
                Member(probe, id);
                targetIds = CollectSubtree(probe, id).ToArray();
            }
            using (await AcquireHandoffsAsync(targetIds, token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    var team = Get(teamId);
                    var target = Member(team, id);
                    if (actor != null && target.IsPeer && target.OperatorId == actor)
                        throw new UnauthorizedAccessException("平级协作者（peer）不能被发起者单方面强停，请通过 msg 协商或由人类介入。");
                    if (actor != null && (!Allowed(Member(team, actor), AgentGrants.StopDescendants) ||
                        target.OperatorId == null || target.OperatorId != actor && target.Identity?.OperatorChain.Contains(actor) != true))
                        throw new UnauthorizedAccessException("只能停止已获授权的下属子树。");

                    var children = team.Members.ToLookup(m => m.OperatorId);
                    var queue = new Queue<string>();
                    queue.Enqueue(id);
                    while (queue.TryDequeue(out var parent))
                        foreach (var child in children[parent])
                            if (subtree.Add(child.Id)) queue.Enqueue(child.Id);
                    // A reply intent clears WaitCall before delivery. Cancellation can still
                    // win this handoff, even if the receiver was evicted in the meantime.
                    var pendingReplies = _store.Pending(teamId).Where(n => n.Delivery == "reply").Select(n => n.To).ToHashSet();
                    var openQuestions = team.Inbox.Where(n => n.Delivery is "ask" or "approval").Select(n => n.From).ToHashSet();
                    foreach (var m in team.Members)
                        if (subtree.Contains(m.Id) && (m.WaitCall != null || pendingReplies.Contains(m.Id) || openQuestions.Contains(m.Id)))
                            suspendedWaitersToUnblock.Add(m.Id);
                    var stoppedRoot = IsRoot(target);
                    team = team with
                    {
                        Inbox = team.Inbox.Where(n => !(n.Delivery is "ask" or "approval" && subtree.Contains(n.From))).ToArray(),
                        Members = team.Members.Select(m => !subtree.Contains(m.Id) ? m
                            : IsRoot(m) ? (m.State == "ended" ? m : m with { State = "idle", WaitingFor = null, WaitCall = null, WaitScope = null, WaitDeadline = null })
                            : m.State is not ("ended" or "failed")
                                ? m with { State = "canceled", WaitingFor = null, WaitCall = null, WaitScope = null, WaitDeadline = null } : m).ToArray(),
                    };
                    team = Save(team, stoppedRoot ? "root-stopped" : "canceled");
                    foreach (var canceled in subtree) DisarmWaitLocked(canceled);
                    WakeWaitersLocked(team, wakeups, id);
                }
            }
        }

        // Once cancellation is durable, a disconnect must not leave half the subtree running.
        await Task.WhenAll(subtree.Select(async memberId =>
        {
            await StopExternalMemberAsync(memberId).ConfigureAwait(false);
            if (_hub.FindLive(memberId) is { } liveSession)
                await liveSession.StopAsync().ConfigureAwait(false);
        })).ConfigureAwait(false);
        foreach (var memberId in subtree)
        {
            var live = _hub.FindLive(memberId);
            if (live is null && suspendedWaitersToUnblock.Contains(memberId))
            {
                try
                {
                    var (acquired, pin) = await _hub.AcquireAsync(memberId, _shutdown.Token).ConfigureAwait(false);
                    using (pin) ClearNonLifetimeSuspensions(acquired, teamId);
                }
                catch (Exception ex) { _services.Log.Write($"Cancel wait {memberId}: {ex.Message}"); }
                continue;
            }
            if (live is not null) ClearNonLifetimeSuspensions(live, teamId);
        }
        foreach (var wake in wakeups) Dispatch(teamId, wake);
        return new([View(Get(teamId), actor)]);
    }

    private void ClearNonLifetimeSuspensions(HubSession session, string teamId)
    {
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return;
        // Concurrent subtree stops can overlap after the durable cancellation. Serialize the
        // final read-and-close so both cannot append a receipt for the same suspended batch.
        lock (_gate)
        {
            foreach (var pending in log.PendingSuspensions)
            {
                if (pending.Call is not { Id: { Length: > 0 } callId } || pending.Call.Name == LifetimeWait) continue;
                log.Append(new("resumed", Call: pending.Call, Detail: teamId, Result: new(callId, false, "等待已停止。"))
                    { BatchId = pending.BatchId });
            }
        }
    }

    private async Task ClearFailedReplySuspensionAsync(string teamId, string memberId, string callId, string reason)
    {
        if (_shutdown.IsCancellationRequested) return;
        try
        {
            var live = _hub.FindLive(memberId);
            IDisposable? pin = null;
            if (live is null)
                (live, pin) = await _hub.AcquireAsync(memberId, _shutdown.Token).ConfigureAwait(false);
            using (pin)
            {
                var cleared = false;
                if (live.Session.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                {
                    lock (_gate)
                    {
                        foreach (var pending in log.PendingSuspensions)
                        {
                            if (pending.Call is not { Id: var pendingId } || pendingId != callId ||
                                pending.Call.Name == LifetimeWait) continue;
                            log.Append(new("resumed", Call: pending.Call, Detail: teamId,
                                Result: new(callId, false, $"协作唤醒失败：{reason}"))
                            { BatchId = pending.BatchId });
                            cleared = true;
                        }
                    }
                }
                live.EmitNotice("error", $"团队协作唤醒失败：{reason}");
                if (cleared) live.RefreshState();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { _services.Log.Write($"Clear failed reply {memberId}/{callId}: {ex.Message}"); }
    }

    /// <summary>
    /// 解除已与 Labmem 脱节的历史悬空 team/msg 阻塞挂起（如旧版本投递失败仅标 failed 未清内核 PendingSuspensions）。
    /// 仅在会话空闲且既无 WaitCall、无未答 ask、无待投 reply 意图时生效，绝不打断有效等待。
    /// </summary>
    internal bool ReconcileOrphanSuspensions(HubSession session)
    {
        if (_shutdown.IsCancellationRequested) return false;
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log } || !log.IsBlocked)
            return false;
        if (session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle || session.State?.Busy == true)
            return false;
        var memberId = session.Info.Id;
        var reconciled = false;
        string? notice = null;
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested ||
                session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle ||
                session.State?.Busy == true)
                return false;
            var blocking = log.PendingSuspensions.Where(IsBlockingLabmemSuspension).ToArray();
            if (blocking.Length == 0) return false;
            var team = _store.ForMember(memberId);
            var member = team?.Members.FirstOrDefault(m => m.Id == memberId);
            var pending = team == null ? [] : _store.Pending(team.Id);
            foreach (var entry in blocking)
            {
                var callId = entry.Call!.Id;
                var stillOwned = member?.WaitCall == callId ||
                    team?.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId && n.Id == callId) == true ||
                    pending.Any(n => n.To == memberId && n.Delivery == "reply" && n.InReplyTo == callId);
                if (stillOwned) continue;
                var reason = member is { State: "failed", Result.Length: > 0 }
                    ? $"协作等待已结束（先前投递失败：{member.Result}）。请使用 team status / read_result 查看成员最新结果。"
                    : "协作等待已失效（无对应待答复记录），已自动解除阻塞。";
                log.Append(new("resumed", Call: entry.Call, Detail: team?.Id ?? "orphan-reconcile",
                    Result: new(callId, false, reason))
                { BatchId = entry.BatchId });
                reconciled = true;
                notice ??= reason;
            }
            if (reconciled && team != null && member != null && IsRoot(member) &&
                member.State is "failed" or "suspended" && member.WaitCall == null && !log.IsBlocked)
            {
                var clampedSettled = Math.Min(member.SettledThrough, log.Count);
                Save(Replace(team, member with
                {
                    State = "idle",
                    WaitingFor = null,
                    WaitCall = null,
                    WaitDeadline = null,
                    SettledThrough = clampedSettled,
                    UsageThrough = Math.Min(member.UsageThrough, clampedSettled),
                }), "root-restored");
            }
        }
        if (reconciled)
        {
            _services.Log.Write($"Labmem orphan wait reconciled for {memberId}: {notice}");
            session.EmitNotice("info", notice!);
        }
        return reconciled;
    }

    /// <summary>
    /// 人类最高权限抢占或主动转后台：将当前会话的阻塞协作等待（team wait / 等待其他成员回复）无损送入后台，
    /// 绝不取消或杀死任何子成员；下属完成后按既有汇报策略送达收件箱，主会话立即可接受人类新指令或推进排队。
    /// </summary>
    internal async Task<string?> BackgroundMemberWaitAsync(HubSession session, string reason)
    {
        if (_shutdown.IsCancellationRequested) return null;
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return null;
        var memberId = session.Info.Id;
        var hasKernelWait = log.PendingSuspensions.Any(IsBackgroundableLabmemSuspension);
        if (!hasKernelWait)
        {
            var probe = _store.ForMember(memberId);
            if (probe == null) return null;
            var probed = probe.Members.FirstOrDefault(m => m.Id == memberId);
            var hasNonHumanWaitCall = probed is { WaitCall: { } wc } &&
                !probe.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId && n.To == "human" && n.Id == wc);
            if (!hasNonHumanWaitCall) return null;
        }

        string? summary = null;
        using (await AcquireHandoffAsync(memberId, _shutdown.Token).ConfigureAwait(false))
        {
            lock (_gate)
            {
                var team = _store.ForMember(memberId);
                var member = team?.Members.FirstOrDefault(m => m.Id == memberId);
                var oldWaitCall = member?.WaitCall;
                var hasNonHumanTeamWait = member is { WaitCall: { } wc } && team != null &&
                    !team.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId && n.To == "human" && n.Id == wc);
                var kernelPending = log.PendingSuspensions.Where(IsBackgroundableLabmemSuspension).ToArray();
                if (!hasNonHumanTeamWait && kernelPending.Length == 0) return null;

                var activeSummary = "";
                var lateReplySummary = "";
                if (team != null && member != null)
                {
                    DisarmWaitLocked(memberId);
                    var activeChildren = team.Members
                        .Where(m => m.Id != memberId && Unsettled(m) &&
                            (member.WaitingFor == null ? m.OperatorId == memberId : m.Id == member.WaitingFor))
                        .Select(m => $"{m.Name}({m.State})")
                        .ToArray();
                    if (activeChildren.Length > 0)
                        activeSummary = $"（仍在后台运行：{string.Join("、", activeChildren)}）";

                    var pendingReplies = _store.Pending(team.Id)
                        .Where(n => n.To == memberId && n.Delivery == "reply" &&
                            (oldWaitCall != null && n.InReplyTo == oldWaitCall ||
                             kernelPending.Any(p => p.Call?.Id == n.InReplyTo)))
                        .ToArray();
                    if (pendingReplies.Length > 0)
                        lateReplySummary = "\n已同步收到最新协作结果：\n" + string.Join("\n", pendingReplies.Select(r => r.Body));

                    var nextState = member.State switch
                    {
                        "suspended" => "idle",
                        "failed" when IsRoot(member) => "idle",
                        _ => member.State
                    };
                    var updatedMember = member with
                    {
                        State = nextState,
                        WaitingFor = null,
                        WaitCall = null,
                        WaitScope = null,
                        WaitDeadline = null
                    };
                    var updatedInbox = team.Inbox.Where(n =>
                        !(n.Delivery == "ask" && n.From == memberId && n.To != "human" &&
                          (oldWaitCall != null && n.Id == oldWaitCall || kernelPending.Any(p => p.Call?.Id == n.Id)))).ToArray();
                    var updatedTeam = Replace(team with { Inbox = updatedInbox }, updatedMember);
                    var bgNotice = new TeamNotice(Key(), "host", memberId,
                        $"协作等待已转入后台：{reason}{activeSummary}", "wait-backgrounded", DateTimeOffset.UtcNow);
                    updatedTeam = Save(updatedTeam, "wait-backgrounded", bgNotice);
                    foreach (var settledReply in pendingReplies)
                        updatedTeam = Save(updatedTeam, "delivered", settledReply);
                }

                var resumeBody = $"[等待已转入后台] {reason}。未取消任何协作下属{activeSummary}。" +
                    "请优先响应人类新指令；下属完成后结果将按汇报策略送达收件箱，也可随时通过 team status / read_result 查阅。" +
                    lateReplySummary;
                foreach (var pending in kernelPending)
                {
                    log.Append(new("resumed", Call: pending.Call, Detail: team?.Id ?? "background-wait",
                        Result: new(pending.Call!.Id, true, resumeBody))
                    { BatchId = pending.BatchId });
                }

                summary = string.IsNullOrEmpty(activeSummary)
                    ? "协作等待已转入后台，当前会话可继续接收指令。"
                    : $"协作等待已转入后台{activeSummary}，当前会话可继续接收指令。";
            }
        }

        if (summary != null)
        {
            session.RefreshState();
            session.EmitNotice("info", summary);
        }
        return summary;
    }

    /// <summary>用户主动对当前会话执行停止时，同步解除该会话自身的阻塞 team/msg 等待，不强杀子成员。</summary>
    internal async Task CancelMemberWaitAsync(HubSession session)
    {
        if (_shutdown.IsCancellationRequested) return;
        if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log }) return;
        var memberId = session.Info.Id;
        var hasWork = log.PendingSuspensions.Any(IsBlockingLabmemSuspension);
        if (!hasWork)
        {
            var probe = _store.ForMember(memberId);
            if (probe == null) return;
            var probed = probe.Members.FirstOrDefault(m => m.Id == memberId);
            if (probed == null || probed.WaitCall == null &&
                !probe.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId) &&
                !_store.Pending(probe.Id).Any(n => n.To == memberId && n.Delivery == "reply"))
                return;
        }
        var wakeups = new List<TeamNotice>();
        string? wakeupTeamId = null;
        using (await AcquireHandoffAsync(memberId, _shutdown.Token).ConfigureAwait(false))
        {
            lock (_gate)
            {
                var team = _store.ForMember(memberId);
                if (team != null && team.Members.FirstOrDefault(m => m.Id == memberId) is { } member)
                {
                    wakeupTeamId = team.Id;
                    var hasTeamWait = member.WaitCall != null ||
                        team.Inbox.Any(n => n.Delivery == "ask" && n.From == memberId) ||
                        _store.Pending(team.Id).Any(n => n.To == memberId && n.Delivery == "reply") ||
                        log.PendingSuspensions.Any(IsBlockingLabmemSuspension);
                    if (hasTeamWait)
                    {
                        DisarmWaitLocked(memberId);
                        var nextState = member.State switch
                        {
                            "suspended" => IsRoot(member) ? "idle" : "canceled",
                            "failed" when IsRoot(member) => "idle",
                            _ => member.State
                        };
                        var updatedMember = member with
                        {
                            State = nextState,
                            WaitingFor = null,
                            WaitCall = null,
                            WaitScope = null,
                            WaitDeadline = null
                        };
                        var updatedTeam = Replace(team with
                        {
                            Inbox = team.Inbox.Where(n => !(n.Delivery == "ask" && n.From == memberId)).ToArray()
                        }, updatedMember);
                        var cancelNotice = new TeamNotice(Key(), "host", memberId, "用户已停止等待。", "wait-canceled", DateTimeOffset.UtcNow);
                        updatedTeam = Save(updatedTeam, "wait-canceled", cancelNotice);
                        if (!IsRoot(updatedMember) && updatedMember.State == "canceled")
                            WakeWaitersLocked(updatedTeam, wakeups, memberId);
                    }
                }
                foreach (var pending in log.PendingSuspensions)
                {
                    if (!IsBlockingLabmemSuspension(pending)) continue;
                    log.Append(new("resumed", Call: pending.Call, Detail: wakeupTeamId ?? "stop",
                        Result: new(pending.Call!.Id, false, "等待已停止。"))
                    { BatchId = pending.BatchId });
                }
            }
        }
        if (wakeupTeamId != null)
            foreach (var wake in wakeups) Dispatch(wakeupTeamId, wake);
    }

    /// <summary>定时心跳任务唤醒已有团队的空闲协调者（或指定成员），尊重无窗策略、并发忙态与 token 预算。</summary>
    internal Task<bool> TriggerScheduledHeartbeatAsync(string teamId, string? memberId, string prompt, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        TeamNotice? wakeup = null;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var team = Get(teamId);
            var target = string.IsNullOrWhiteSpace(memberId)
                ? team.Members.Single(m => m.OperatorId == null)
                : Member(team, memberId);
            if (IsTerminated(target))
                throw new InvalidOperationException("定时心跳目标成员已结束。");
            if (_pausedWaitTeams.Contains(team.Id) ||
                !(team.RunsWithoutWindow || team.Members.Any(m => Hooks.HasInteractiveSubscriber(m.Id))))
                return Task.FromResult(false);
            if (IsBudgetExceeded(team, out var budgetReason))
            {
                var noted = WithBudgetNotice(team, budgetReason);
                if (!ReferenceEquals(noted, team)) Save(noted, "budget");
                return Task.FromResult(false);
            }
            if (target.State != "idle" || target.WaitCall != null || target.WaitingFor != null ||
                team.Inbox.Any(n => n.From == target.Id && n.Delivery is "ask" or "approval"))
                return Task.FromResult(false);
            wakeup = new TeamNotice(Key(), "host", target.Id, prompt, "followup", DateTimeOffset.UtcNow);
            Save(Replace(team, target with { State = "running", ActiveTurnOrigin = "cron", HumanIntervened = false }), "intent", wakeup);
        }
        Dispatch(teamId, wakeup);
        return Task.FromResult(true);
    }
}
