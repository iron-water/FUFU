using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // The membership watermark excludes the operator's existing session and every historical
    // conversation attached later. A generation view may repeat a message; only its original
    // assistant event is billable. Record the watermark in the same append as the subtotal.
    internal static TeamMember ChargeUsage(TeamMember member, IReadOnlyList<KernelEvent>? events, long through)
    {
        if (events == null) return member;
        long lower = BillingFloor(member);
        if (through <= lower) return member;
        long tokens = member.Tokens;
        var unknown = member.UnknownTokenMessages;
        foreach (var entry in events)
        {
            if (entry.Inherited || entry.Sequence <= lower || entry.Sequence > through) continue;
            if (!(entry.Kind == "message" && entry.Message?.Role == PureAgentRole.Assistant) &&
                !(entry.Kind == "request-failed" && entry.Usage != null) &&
                !(entry.Kind == "inference-usage" && entry.Usage != null)) continue;
            if ((entry.Usage ?? entry.Message?.Usage)?.TotalTokens is >= 0 and long total) tokens += total;
            else ++unknown;
        }
        return member with { Tokens = tokens, UnknownTokenMessages = unknown, UsageThrough = through };
    }

    // Optional local scripts run outside the journal lock. Their only choice here is whether
    // an already authorized, passive report should wake its immediate operator. A block, a
    // pending reply, cancellation, or an already active turn always wins over the suggestion.
    private async Task<bool> RequestWakeAsync(TeamSnapshot snapshot, TeamMember member, bool allowFailed)
    {
        var policy = _services.Manager.Settings.Current.TeamSchedule;
        if (policy?.WakeSource == null || member.OperatorId == null || member.IsScribe ||
            !(member.State == "idle" || allowFailed && member.State == "failed")) return false;
        try
        {
            return await TeamSchedule.WakeAsync(policy, Replace(snapshot, member), member, allowFailed, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_shutdown.IsCancellationRequested) _services.Log.Write($"Labmem wake policy {snapshot.Id}: {ex.Message}");
            return false;
        }
    }

    private (long Tokens, int Unknown) InFlightUsage(TeamMember member)
    {
        if (member.State != "running") return (0, 0);
        if (_hub.FindLive(member.Id)?.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log })
            return (0, 0);
        return log.CountBillableUsageAfter(BillingFloor(member));
    }

    private static long BillingFloor(TeamMember member) =>
        Math.Max(member.ExplorationStart ?? 0, Math.Max(member.UsageThrough, member.SettledThrough));

    // A child may itself delegate. Every descendant still spends its ancestors' exploration quotas.
    // Use the same settled + in-flight watermarks as the live bill, even after suspension or restart.
    internal string? ExplorationBudgetStop(string sessionId)
    {
        if (_store.ForMember(sessionId) is not { } team) return null;
        var member = Member(team, sessionId);
        if (member.OperatorId == null || member.ActiveTurnOrigin == "human") return null;
        var chain = team.Members.Where(m => m.ExplorationId != null && (m.Id == member.Id ||
            member.Identity?.OperatorChain.Contains(m.Id) == true)).ToArray();
        if (chain.Length == 0) return null;
        if (IsBudgetExceeded(team, out var reason)) return reason;
        foreach (var batch in chain)
        {
            if (batch.ExplorationTokens is not { } limit) continue;
            var roots = team.Members.Where(m => m.ExplorationId == batch.ExplorationId)
                .Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            long used = 0;
            foreach (var trial in team.Members)
            {
                if (!roots.Contains(trial.Id) && trial.Identity?.OperatorChain.Any(roots.Contains) != true) continue;
                var live = InFlightUsage(trial);
                if (trial.UnknownTokenMessages > 0 || live.Unknown > 0)
                    return "探索成员缺少 token 用量回执，已暂停预算内派发。";
                used += trial.Tokens + live.Tokens;
            }
            if (used >= limit) return $"探索 token 用量已达预算上限（{used}/{limit}）。";
        }
        return null;
    }

    private long TotalInFlightTokens(TeamSnapshot team)
    {
        long delta = 0;
        foreach (var m in team.Members)
            if (m.State == "running") delta += InFlightUsage(m).Tokens;
        return delta;
    }

    private TeamSnapshot WithLiveUsage(TeamSnapshot team)
    {
        long totalDelta = 0;
        var unknownDelta = 0;
        TeamMember[]? updated = null;
        for (var i = 0; i < team.Members.Length; i++)
        {
            var m = team.Members[i];
            if (m.State != "running") continue;
            var (tokens, unknown) = InFlightUsage(m);
            if (tokens <= 0 && unknown <= 0) continue;
            updated ??= team.Members.ToArray();
            updated[i] = m with { Tokens = m.Tokens + tokens, UnknownTokenMessages = m.UnknownTokenMessages + unknown };
            totalDelta += tokens;
            unknownDelta += unknown;
        }
        if (updated == null) return team;
        var nextTokens = team.Bill.Tokens + totalDelta;
        var bill = team.Bill with
        {
            Tokens = nextTokens,
            UnknownTokenMessages = team.Bill.UnknownTokenMessages + unknownDelta,
        };
        return team with { Members = updated, Bill = bill };
    }

    private bool IsBudgetExceeded(TeamSnapshot team, out string reason)
    {
        if (team.TokenBudget is > 0 and var teamLimit)
        {
            var effectiveTokens = team.Bill.Tokens + TotalInFlightTokens(team);
            if (effectiveTokens >= teamLimit)
            {
                reason = $"团队 token 用量已达预算上限（{effectiveTokens:N0} / {teamLimit:N0}），已暂停自动派发；人类仍可直接对话、查看状态或通过 policy 调整/清除 tokenBudget。";
                return true;
            }
        }
        if (_services.Resources.IsBudgetExceeded(out var hostUsed, out var hostLimit))
        {
            reason = $"宿主全局 token 用量已达预算上限（{hostUsed:N0} / {hostLimit:N0}），已暂停自动派发；人类仍可直接对话或调整预算。";
            return true;
        }
        reason = string.Empty;
        return false;
    }

    private TeamSnapshot WithBudgetNotice(TeamSnapshot team, string reason)
    {
        if (team.Inbox.Any(n => n.From == "host" && n.To == "human" && n.Delivery == "budget" && n.Body == reason))
            return team;
        var notice = new TeamNotice(Key(), "host", "human", reason, "budget", DateTimeOffset.UtcNow);
        return team with { Inbox = [.. team.Inbox, notice] };
    }

    private bool MayWake(TeamSnapshot team, TeamMember member, TeamMember owner, bool allowFailed = false) =>
        !_pausedWaitTeams.Contains(team.Id) && !IsBudgetExceeded(team, out _) &&
        TeamSchedule.CanWake(team, member, owner, allowFailed) && CanRoute(team, member, owner) &&
        (team.RunsWithoutWindow || team.Members.Any(m => Hooks.HasInteractiveSubscriber(m.Id)));

    private readonly Dictionary<string, DateTimeOffset> _boardWakeTimes = new(StringComparer.Ordinal);

    /// <summary>当事实板条目命中配置的唤醒标签时，带单成员冷却地唤醒空闲的根协调者、平级协作者或已订阅的中层协调者（不唤醒发帖者本人）。</summary>
    private List<TeamNotice>? TryBuildBoardWakesLocked(ref TeamSnapshot team, BoardEntry entry)
    {
        var reports = CurrentReportSettings();
        if (reports.BoardWakeTags is not { Length: > 0 } wakeTags || entry.Tags is not { Length: > 0 } entryTags)
            return null;
        var matched = entryTags.Where(t => wakeTags.Any(w => string.Equals(w, t, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matched.Length == 0) return null;
        if (_pausedWaitTeams.Contains(team.Id) || IsBudgetExceeded(team, out _) ||
            !(team.RunsWithoutWindow || team.Members.Any(m => Hooks.HasInteractiveSubscriber(m.Id))))
            return null;

        var now = DateTimeOffset.UtcNow;
        var cooldown = TimeSpan.FromSeconds(reports.BoardWakeCooldownSeconds > 0 ? reports.BoardWakeCooldownSeconds : 30);
        var body = $"共享事实板收到高优先级条目（标签：{string.Join(", ", matched)}，id：{entry.Id}，作者：{entry.Author}）：{entry.Title}。请用 board(action=\"read\", id=\"{entry.Id}\") 查阅并统筹处理。";

        List<TeamNotice>? wakes = null;
        var updatedTeam = team;
        foreach (var candidate in team.Members)
        {
            if (candidate.Id == entry.Author || candidate.State != "idle" || candidate.WaitCall != null || candidate.WaitingFor != null || candidate.IsScribe)
                continue;
            var isRoot = IsRoot(candidate);
            var isCoordinator = isRoot || candidate.IsPeer || team.Members.Any(c => c.OperatorId == candidate.Id && !IsTerminated(c));
            if (!isCoordinator) continue;
            if (!isRoot && !Subscribed(team, candidate, entry)) continue;
            if (team.Inbox.Any(n => n.From == candidate.Id && n.Delivery is "ask" or "approval")) continue;
            var wakeKey = $"{team.Id}:{candidate.Id}";
            if (_boardWakeTimes.TryGetValue(wakeKey, out var last) && now - last < cooldown) continue;

            var notice = new TeamNotice(Key(), "host", candidate.Id, body, "followup", now, Refs: [entry.Id]);
            _boardWakeTimes[wakeKey] = now;
            updatedTeam = Replace(updatedTeam, candidate with { State = "running", ActiveTurnOrigin = "board", HumanIntervened = false });
            (wakes ??= new List<TeamNotice>()).Add(notice);
        }
        if (wakes == null) return null;
        team = wakes.Count == 1
            ? Save(updatedTeam, "intent", wakes[0])
            : Save(updatedTeam, "board-wake", intents: wakes.ToArray());
        return wakes;
    }

    // Completion is an observation, not an approval or another turn. Ignore a stale review
    // if a new task arrived or another member finished while the script was running.
    private async Task ReviewSettlementAsync(TeamSnapshot snapshot)
    {
        var policy = _services.Manager.Settings.Current.TeamSchedule;
        if (policy?.CompletionSource == null || snapshot.Members.Any(Unsettled)) return;
        try
        {
            var review = await TeamSchedule.ReviewAsync(policy, snapshot, _shutdown.Token).ConfigureAwait(false);
            if (review == null) return;
            lock (_gate)
            {
                if (_shutdown.IsCancellationRequested || _store.Get(snapshot.Id) is not { } current ||
                    !SameSettlement(snapshot, current)) return;
                var summary = review.Done ? "完成策略：符合条件" : "完成策略：仍需复核";
                if (!string.IsNullOrWhiteSpace(review.Reason)) summary += " · " + review.Reason;
                var notice = new TeamNotice(Key(), "host", "human", summary, "review", DateTimeOffset.UtcNow);
                Save(current with { Inbox = [.. current.Inbox, notice] }, review.Done ? "review_done" : "review_pending", notice);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_shutdown.IsCancellationRequested) _services.Log.Write($"Labmem completion policy {snapshot.Id}: {ex.Message}");
        }
    }

    internal static bool SameSettlement(TeamSnapshot then, TeamSnapshot current) =>
        then.Id == current.Id && then.DoneWhen == current.DoneWhen && then.Bill.Publications == current.Bill.Publications &&
        then.Board.Length == current.Board.Length && then.Bill.Conflicts == current.Bill.Conflicts &&
        then.Bill.Failures == current.Bill.Failures && then.Bill.Cancellations == current.Bill.Cancellations &&
        then.Members.Length == current.Members.Length && then.Members.Zip(current.Members).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.SettledThrough == pair.Second.SettledThrough &&
            pair.First.State == pair.Second.State && !Unsettled(pair.Second) &&
            pair.First.Tokens == pair.Second.Tokens && pair.First.IsScribe == pair.Second.IsScribe &&
            pair.First.OperatorId == pair.Second.OperatorId && pair.First.Result == pair.Second.Result &&
            pair.First.OutputWarning == pair.Second.OutputWarning);
}
