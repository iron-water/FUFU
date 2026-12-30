using Fumo.Kernel;
using System.Diagnostics;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private const int MaxStoredResultNotices = 200;

    private static TeamNotice[] AppendResultNoticeBounded(TeamNotice[] inbox, TeamMember[] members, TeamNotice report)
    {
        var resultCount = inbox.Count(n => n.Delivery == "result");
        if (resultCount < MaxStoredResultNotices) return [.. inbox, report];
        // 优先淘汰已被上级读取或已被同成员新结果替代的历史回执，保护尚未被读取成员的最新一条回执。
        var unseenSenders = members
            .Where(m => m.ResultRevision > m.ResultSeenRevision)
            .Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal);
        var protectedIndices = new HashSet<int>();
        if (unseenSenders.Count > 0)
        {
            var seenLatest = new HashSet<string>(StringComparer.Ordinal);
            for (var i = inbox.Length - 1; i >= 0; i--)
            {
                var item = inbox[i];
                if (item.Delivery != "result" || item.From == report.From) continue;
                if (unseenSenders.Contains(item.From) && seenLatest.Add(item.From))
                    protectedIndices.Add(i);
            }
        }
        var drop = resultCount - MaxStoredResultNotices + 1;
        var dropped = new HashSet<int>();
        for (var i = 0; i < inbox.Length && drop > 0; i++)
        {
            if (inbox[i].Delivery != "result" || protectedIndices.Contains(i)) continue;
            dropped.Add(i);
            drop--;
        }
        for (var i = 0; i < inbox.Length && drop > 0; i++)
        {
            if (inbox[i].Delivery != "result" || dropped.Contains(i)) continue;
            dropped.Add(i);
            drop--;
        }
        var kept = new List<TeamNotice>(inbox.Length - dropped.Count + 1);
        for (var i = 0; i < inbox.Length; i++)
        {
            if (!dropped.Contains(i)) kept.Add(inbox[i]);
        }
        kept.Add(report);
        return [.. kept];
    }

    // Pending answers still block a wait, but only an active turn consumes dispatch quota.
    internal static bool OccupiesSlot(TeamMember member) => member.State == "running";
    private static bool Unsettled(TeamMember member) => member.State is "running" or "suspended" or "waiting";
    // 人类对空闲专项成员发起的直接侧聊（ActiveTurnOrigin == "human"）不劫持上级的宽泛 wait-all；显式指定 memberId 时照常等待。
    private static bool UnsettledForWait(TeamMember member, string? explicitTarget) =>
        Unsettled(member) && (explicitTarget != null || member.ActiveTurnOrigin != "human");

    private InvalidOperationException Deadlock(string id, string from, string target)
    {
        var notice = new TeamNotice(Key(), "host", from, $"等待 {target} 会形成循环，已拒绝。", "deadlock", DateTimeOffset.UtcNow);
        var current = Get(id);
        Save(current with { Inbox = [.. current.Inbox, notice] }, "deadlock", notice);
        return new InvalidOperationException(notice.Body);
    }

    private static string? NormalizeWaitScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return null;
        return scope.Trim().ToLowerInvariant() switch
        {
            "direct" => null,
            "subtree" => "subtree",
            _ => throw new ArgumentException("wait 的 scope 仅支持 direct 或 subtree。"),
        };
    }

    private static TeamMember[] WaitTargets(TeamSnapshot team, string? actor, string? target, string? scope = null)
    {
        if (target != null) return [Member(team, target)];
        var subtree = string.Equals(scope, "subtree", StringComparison.OrdinalIgnoreCase);
        return team.Members.Where(m =>
        {
            if (m.IsPeer) return false;
            if (actor == null) return m.OperatorId != null;
            return subtree ? IsDescendantOf(m, actor) : m.OperatorId == actor;
        }).ToArray();
    }

    // A wait without memberId depends on every unsettled direct (or subtree) non-peer subordinate.
    // Treat those implicit edges like an ask, without mistaking a diamond for a cycle.
    internal static bool WouldDeadlock(TeamSnapshot team, string waiter, IEnumerable<string> targets)
    {
        var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var children = team.Members.Where(m => Unsettled(m) && !m.IsPeer).ToLookup(m => m.OperatorId);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(targets);
        while (pending.TryPop(out var id))
        {
            if (id == waiter) return true;
            if (!visited.Add(id) || !members.TryGetValue(id, out var next)) continue;
            if (next.WaitingFor != null) pending.Push(next.WaitingFor);
            else if (next.WaitCall != null)
            {
                if (string.Equals(next.WaitScope, "subtree", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var desc in team.Members)
                        if (Unsettled(desc) && !desc.IsPeer && IsDescendantOf(desc, id)) pending.Push(desc.Id);
                }
                else
                {
                    foreach (var child in children[id]) pending.Push(child.Id);
                }
            }
        }
        return false;
    }

    private async Task<TeamResult> WaitAsync(string id, TeamCommand command, string? actor, CancellationToken token)
    {
        var waitScope = NormalizeWaitScope(command.Scope);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                var team = Get(id);
                var targets = WaitTargets(team, actor, command.MemberId, waitScope);
                var waiter = actor == null ? null : Member(team, actor);
                if (waiter != null && targets.Any(m => !CanRoute(team, waiter, m)))
                    throw new UnauthorizedAccessException("只能等待已连接的成员。");
                if (!targets.Any(t => UnsettledForWait(t, command.MemberId)))
                {
                    if (actor != null)
                    {
                        var (marked, seenChanged) = MarkResultsSeen(team, actor,
                            targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
                        if (seenChanged) team = Save(marked, "result-cursor");
                    }
                    return new([View(team, actor)]);
                }
                if (waiter != null)
                {
                    if (waiter.WaitCall != null || waiter.WaitingFor != null || IsTerminated(waiter))
                        throw new InvalidOperationException("成员已结束或已有等待中的调用。");
                    if (WouldDeadlock(team, waiter.Id, targets.Where(t => UnsettledForWait(t, command.MemberId)).Select(t => t.Id)))
                        throw Deadlock(team.Id, waiter.Id, command.MemberId ?? (waitScope == "subtree" ? "整棵子树" : "所有下属"));
                    // K1 records the suspension after this tool returns. Delivery waits for that record.
                    waiter = waiter with
                    {
                        State = "suspended",
                        WaitCall = Require(command.Id),
                        WaitingFor = command.MemberId,
                        WaitScope = command.MemberId == null ? waitScope : null,
                        WaitDeadline = command.TimeoutSeconds is { } timeout
                            ? DateTimeOffset.UtcNow.AddSeconds(timeout) : null
                    };
                    Save(Replace(team, waiter), "wait");
                    ArmWaitLocked(id, waiter);
                    return new([], "suspended");
                }
                changed = _changed.Task;
            }
            if (command.TimeoutSeconds is not { } seconds) await changed.WaitAsync(token).ConfigureAwait(false);
            else
            {
                var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("等待团队超时。");
                // WaitAsync's timer takes milliseconds. A large explicit duration is not an early timeout.
                var slice = TimeSpan.FromMilliseconds(int.MaxValue);
                try { await changed.WaitAsync(remaining > slice ? slice : remaining, token).ConfigureAwait(false); }
                catch (TimeoutException) when (remaining > slice) { }
            }
        }
    }

    internal Task SettledAsync(HubSession session) => SettleTurnAsync(session, null, 0);

    private static string? ExtractFailureDetail(IReadOnlyList<KernelEvent>? recent, long start, long terminalSequence)
    {
        if (recent == null) return null;
        var settledDetail = recent.LastOrDefault(e => e.Sequence == terminalSequence && e.Kind == "settled")?.Detail?.Trim();
        if (!string.IsNullOrWhiteSpace(settledDetail))
        {
            var colon = settledDetail.IndexOf(':');
            if (colon < 0 || !string.IsNullOrWhiteSpace(settledDetail[(colon + 1)..]))
                return settledDetail;
        }
        var requestFailed = recent.LastOrDefault(e => e.Sequence > start && e.Sequence <= terminalSequence &&
            e.Kind == "request-failed" && !string.IsNullOrWhiteSpace(e.Detail))?.Detail?.Trim();
        return !string.IsNullOrWhiteSpace(requestFailed) ? requestFailed : settledDetail;
    }

    private async Task SettleTurnAsync(HubSession session, SessionOutcome? recovered, long terminalSequence)
    {
        if (_shutdown.IsCancellationRequested) return;
        var id = session.Info.Id;
        var snapshot = _store.ForMember(id);
        if (snapshot == null) return;
        var member = Member(snapshot, id);
        var state = session.State;
        if (state.Busy || member.State == "ended") return;
        var log = (session.Session.Chat as NativeCSharpChatSession)?.KernelEvents as KernelEventLog;
        var blocked = log?.IsBlocked == true;
        var watermark = log != null && log.Count < member.SettledThrough ? 0 : member.SettledThrough;
        var recent = log?.Read(watermark);
        if (recovered == null) terminalSequence = recent?.LastOrDefault(e => e.Kind == "settled")?.Sequence ?? 0;
        if (log != null && terminalSequence <= watermark) return;
        var start = recent?.LastOrDefault(e => e.Kind == "turn-started")?.Sequence ?? 0;
        var result = blocked ? null : recent == null ? session.RunSummary().LastAssistantText :
            recent.LastOrDefault(e => e.Sequence > start && e.Sequence <= terminalSequence &&
                e.Message?.Role == PureAgentRole.Assistant)?.Message?.Content ?? "";
        var status = blocked ? "suspended" : (recovered ?? state.LastOutcome) switch
        {
            SessionOutcome.Completed => "idle",
            SessionOutcome.Suspended => "suspended",
            SessionOutcome.Interrupted => IsRoot(member) ? "idle" : "canceled",
            _ => "failed"
        };
        if (!blocked && status == "failed")
        {
            // 模型或内核失败时往往没有新的助手文本；把 settled / request-failed 的真实错误摘要写入 Result，
            // 让上级协调者与人类通过 status / read_result / 收件箱直接看到失败原因，而不是空串。
            var failureDetail = ExtractFailureDetail(recent, start, terminalSequence);
            if (!string.IsNullOrWhiteSpace(failureDetail))
                result = string.IsNullOrWhiteSpace(result) ? failureDetail : $"{failureDetail}\n{result}";
        }
        var canCheckpoint = !blocked && !IsTerminated(member) && member.ForkKey != null;
        if (canCheckpoint)
        {
            lock (_gate)
            {
                var current = Get(snapshot.Id);
                canCheckpoint = !current.Members.Any(m => m.Id != id && m.ForkKey == member.ForkKey && m.State == "running");
            }
        }
        if (canCheckpoint)
        {
            try { Checkpoint(member); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                status = "failed";
                result = $"工作区检查点失败：{ex.Message}\n{result}";
            }
        }

        var outputWarning = status == "idle" ? TeamOutput.Validate(result, member.OutputSchema, member.SchemaMode) : null;
        if (outputWarning != null && member.SchemaMode == MemberSchemaMode.Strict) status = "failed";
        var notices = new List<TeamNotice>();
        TeamSnapshot settled;
        var reportSettings = CurrentReportSettings();
        var allowFailureWake = reportSettings.WakeOnFailure;
        var hasWakeScript = _services.Manager.Settings.Current.TeamSchedule?.WakeSource != null;
        var isHumanSideChatProbe = !IsRoot(member) && member.ActiveTurnOrigin == "human";
        var wake = !blocked && !IsTerminated(member) && !isHumanSideChatProbe && hasWakeScript &&
            await RequestWakeAsync(snapshot, ChargeUsage(member, recent, terminalSequence) with
                { State = status, Result = result, OutputWarning = outputWarning }, allowFailureWake).ConfigureAwait(false);
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || session.State.Busy) return;
            var team = Get(snapshot.Id);
            member = Member(team, id);
            var lockedWatermark = log != null && log.Count < member.SettledThrough ? 0 : member.SettledThrough;
            if (member.State == "ended" || log != null && terminalSequence <= lockedWatermark) return;
            if (recovered != null && (member.State != "suspended" || log!.IsBlocked ||
                log.Read(terminalSequence).Any(IsNewWork))) return;
            if (lockedWatermark != member.SettledThrough)
                member = member with { SettledThrough = lockedWatermark, UsageThrough = Math.Min(member.UsageThrough, lockedWatermark) };
            var liveState = session.State;
            member = WithSessionModel(ChargeUsage(member, recent, terminalSequence) with { SettledThrough = terminalSequence }, liveState);
            var wasCanceled = !IsRoot(member) && member.State == "canceled";
            if (wasCanceled) status = "canceled";
            else if (blocked)
            {
                // A reply may already have unblocked the batch while we were reading the log.
                if (log?.IsBlocked != true) return;
                team = Save(Replace(team, member with { State = "suspended" }), "suspended");
                // The last child or the deadline may have won before K1 committed this suspension.
                if (member.WaitCall is { } waiting && !team.Inbox.Any(n => n.From == id && n.Delivery == "ask" && n.Id == waiting))
                {
                    CompleteWaitLocked(team, member, "host", false, out var notice);
                    if (notice != null) Dispatch(team.Id, notice);
                }
                return;
            }

            var isHumanSideChat = !IsRoot(member) && member.ActiveTurnOrigin == "human";
            var humanIntervened = member.HumanIntervened;
            if (isHumanSideChat)
            {
                // 人类对空闲专项成员的直接侧聊：保留原任务交付结果，不触发上级结果修订号，仅向下属上级投递轻量被动告知。
                var keepPreviousResult = status == "idle" && !string.IsNullOrWhiteSpace(member.Result);
                member = member with
                {
                    State = status,
                    Result = keepPreviousResult ? member.Result : result,
                    OutputWarning = keepPreviousResult ? member.OutputWarning : outputWarning,
                    WaitingFor = null,
                    WaitCall = null,
                    WaitScope = null,
                    WaitDeadline = null,
                    ActiveTurnOrigin = null,
                    HumanIntervened = false,
                };
                team = Replace(team, member);
                if (member.OperatorId is { } sideParent && !wasCanceled && !member.IsScribe)
                {
                    var sideOwner = Member(team, sideParent);
                    if (!CannotAct(sideOwner))
                    {
                        var sideSummary = $"人类直接与下属 {member.Name} ({member.Id}) 进行了侧聊（状态：{status}，原任务结果已保留）。摘要：{SummarizeResult(result, outputWarning)}";
                        var sideNotice = new TeamNotice(Key(), "host", sideParent, sideSummary, "passive", DateTimeOffset.UtcNow);
                        notices.Add(sideNotice);
                    }
                }
            }
            else
            {
                var nextRevision = member.OperatorId != null && !member.IsScribe && !wasCanceled
                    ? member.ResultRevision + 1 : member.ResultRevision;
                member = member with
                {
                    State = status,
                    Result = result,
                    OutputWarning = outputWarning,
                    ResultRevision = nextRevision,
                    WaitingFor = null,
                    WaitCall = null,
                    WaitScope = null,
                    WaitDeadline = null,
                    ActiveTurnOrigin = null,
                    HumanIntervened = false,
                };
                team = Replace(team, member);
                if (member.OperatorId is { } parent)
                {
                    var summary = string.IsNullOrWhiteSpace(result) ? status : result;
                    if (outputWarning != null) summary = $"{outputWarning}\n{summary}";
                    if (humanIntervened) summary = $"（人类曾实时介入指导）\n{summary}";
                    var report = new TeamNotice(Key(), id, parent, summary,
                        "result", DateTimeOffset.UtcNow);
                    var inboxReport = report with { Body = TrimTextPreview(report.Body, 400) };
                    team = team with { Inbox = AppendResultNoticeBounded(team.Inbox, team.Members, inboxReport) };
                    var owner = Member(team, parent);
                    if (!CannotAct(owner) && owner.WaitCall == null && !wasCanceled && !member.IsScribe)
                    {
                        var deliveryMode = member.ReportDelivery ?? reportSettings.EffectiveCompletionDelivery;
                        var ownerSuppressesIdleWake = owner.IdleWake == false;
                        var wantFollowup = hasWakeScript
                            ? wake
                            : (!ownerSuppressesIdleWake && deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryFollowup) ||
                              allowFailureWake && status == "failed";
                        var followup = wantFollowup && MayWake(team, member, owner, allowFailed: allowFailureWake);
                        if (followup)
                        {
                            member = member with { ResultSeenRevision = nextRevision };
                            team = Replace(Replace(team, member), ClearStaleFailureOnResume(owner) with { State = "running", ActiveTurnOrigin = "operator", HumanIntervened = false });
                            notices.Add(report with { Delivery = "followup" });
                        }
                        else
                        {
                            if (wantFollowup && IsBudgetExceeded(team, out var budgetReason))
                                team = WithBudgetNotice(team, budgetReason);
                            if (deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryPassive)
                            {
                                member = member with { ResultSeenRevision = nextRevision };
                                team = Replace(team, member);
                                notices.Add(report with { Delivery = "passive" });
                            }
                            else if (status == "failed" && owner.State == "running" &&
                                     reportSettings.EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn)
                            {
                                // 运行中的上级在工具批安全点立刻获知下属失败及真实死因，避免盲跑数分钟误以为下属仍在线；
                                // 采用 passive_in_turn，绝不唤醒空闲上级，也不产生幽灵续回合。
                                member = member with { ResultSeenRevision = nextRevision };
                                team = Replace(team, member);
                                notices.Add(report with
                                {
                                    Body = $"下属 {member.Name} ({member.Id}) 执行失败：{TrimTextPreview(summary, 500)}",
                                    Delivery = "passive_in_turn",
                                });
                            }
                        }
                    }
                }
            }
            team = Save(team, "settled", intents: notices.Count == 0 ? null : notices.ToArray());
            DisarmWaitLocked(id);
            settled = WakeWaitersLocked(team, notices, id);
        }
        foreach (var notice in notices) Dispatch(snapshot.Id, notice);
        await ReviewSettlementAsync(settled).ConfigureAwait(false);
    }

    /// <summary>在持锁条件下唤醒 wait 等待者与目标已终态化的 ask 提问者。</summary>
    private TeamSnapshot WakeWaitersLocked(TeamSnapshot team, List<TeamNotice> notices, string? sourceId = null,
        bool deferAdmission = false)
    {
        deferAdmission |= _pausedWaitTeams.Contains(team.Id);
        team = SettleQuestionsLocked(team, notices, deferAdmission);
        foreach (var waiter in team.Members)
        {
            if (waiter is not { State: "suspended", WaitCall: { } call } ||
                team.Inbox.Any(n => n.From == waiter.Id && n.Delivery == "ask" && n.Id == call)) continue;
            team = CompleteWaitLocked(team, waiter, sourceId, deferAdmission, out var notice);
            if (notice != null) notices.Add(notice);
        }
        return team;
    }

    private TeamSnapshot SettleQuestionsLocked(TeamSnapshot team, List<TeamNotice> notices, bool deferAdmission)
    {
        // The inbox, not WaitCall, owns questions: a non-blocking ask can outlive its turn
        // and even coexist with a different blocking wait. Never clear that other wait.
        foreach (var question in team.Inbox.Where(n => n.Delivery == "ask" && n.To != "human"))
        {
            var target = team.Members.FirstOrDefault(m => m.Id == question.To);
            var asker = Member(team, question.From);
            var active = target != null && target.State is not ("failed" or "canceled" or "ended");
            var askerStopped = IsTerminated(asker) || asker.State == "failed";
            if (active && !askerStopped && CanRoute(team, target!, asker)) continue;
            team = team with { Inbox = team.Inbox.Where(n => n.DeliveryId != question.DeliveryId).ToArray() };
            if (askerStopped)
            {
                team = Save(team, "interaction-closed");
                continue;
            }
            var reason = target == null ? $"提问目标 {question.To} 已不在团队内。"
                : active ? $"提问目标 {target.Id} 的答复连接已失效，无法继续答复。"
                : $"提问目标 {target.Id} 已进入 {target.State} 状态，无法继续答复。";
            var reply = new TeamNotice(Key(), "host", asker.Id, reason, "reply", DateTimeOffset.UtcNow, question.Id);
            if (asker.WaitCall == question.Id)
                asker = asker with { WaitingFor = null, WaitCall = null, WaitDeadline = null };
            if (asker.WaitCall == null) asker = asker with { State = deferAdmission ? "suspended" : "running" };
            team = Save(Replace(team, asker), "intent", reply);
            if (!deferAdmission) notices.Add(reply);
        }
        return team;
    }
}
