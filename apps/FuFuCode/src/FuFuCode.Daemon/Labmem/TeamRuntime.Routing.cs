using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private readonly Dictionary<(string Team, string Sender, string Receiver), Queue<long>> _routeTimes = [];

    private Task<TeamResult> RouteAsync(string teamId, TeamCommand command, string? actor, CancellationToken token, bool external = false, bool forceHuman = false)
    {
        var body = Require(command.Body, "body");
        var ask = command.Action == "ask";
        KernelInbound? fallbackInbound = null;
        if (actor != null && command.Action == "reply" && !string.IsNullOrWhiteSpace(command.InReplyTo) &&
            _hub.FindLive(actor)?.Session.Chat is NativeCSharpChatSession { KernelEvents: { } actorLog })
        {
            var replyTargetId = command.InReplyTo.Trim();
            fallbackInbound = actorLog.Read()
                .LastOrDefault(e => e.Inbound is { } inbound &&
                                    string.Equals(inbound.Id, replyTargetId, StringComparison.Ordinal) &&
                                    !inbound.ReplyRequested &&
                                    inbound.Delivery != InboundDelivery.Reply)
                ?.Inbound;
        }

        TeamSnapshot team;
        TeamNotice notice;
        string? downgradedReplyFromId = null;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            team = Get(teamId);
            var sender = actor == null ? null : Member(team, actor);
            var from = external ? "mcp" : sender?.Id ?? "human";
            var effectiveAction = command.Action;
            var effectiveRefs = command.Refs;
            string? fallbackTargetId = null;
            TeamNotice? question = null;
            if (command.Action == "reply")
            {
                var callId = Require(command.InReplyTo, "inReplyTo");
                var matches = team.Inbox.Where(n => n.Delivery == "ask" && (n.Id == callId || n.ReceiptId == callId) &&
                    (command.MemberId == null || n.From == command.MemberId)).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    question = matches[0];
                    if (actor != null && actor != question.To || command.MemberId != null && command.MemberId != question.From)
                        throw new UnauthorizedAccessException("答复与原问题的收发方不符。");
                }
                else if (matches.Length > 1)
                {
                    throw new InvalidOperationException("调用编号不唯一，请指定问题的 receiptId。");
                }
                else
                {
                    // 模型常对普通 send/steer 误调 reply(inReplyTo=<消息id>)：在严格排除 approval 与已答复 ask 的前提下，
                    // 若确认 actor 确实收过该非 ask 同伴消息且发信方仍在团队内，则按正常 send 路由与鉴权平滑送达并保留引用。
                    var isPendingApproval = team.Inbox.Any(n => n.Delivery == "approval" && (n.Id == callId || n.ReceiptId == callId));
                    if (actor != null && !isPendingApproval && fallbackInbound is { From.Length: > 0 } received &&
                        team.Members.Any(m => m.Id == received.From) &&
                        (command.MemberId == null || command.MemberId == received.From))
                    {
                        effectiveAction = "send";
                        fallbackTargetId = received.From;
                        effectiveRefs = AppendRef(effectiveRefs, callId);
                        downgradedReplyFromId = callId;
                    }
                    else
                    {
                        throw new InvalidOperationException(actor != null
                            ? "问题不存在或已答复（reply 仅用于答复带 ReplyRequested 的 ask 提问；回复普通消息请改用 action=\"send\"）。"
                            : "问题不存在或已答复。");
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(command.InReplyTo))
            {
                if (actor != null && command.Action == "send")
                {
                    var pendingAsk = team.Inbox.FirstOrDefault(n =>
                        n.Delivery == "ask" && n.To == actor &&
                        (n.Id == command.InReplyTo || n.ReceiptId == command.InReplyTo));
                    if (pendingAsk != null)
                        throw new ArgumentException($"'{command.InReplyTo}' 是来自 {pendingAsk.From} 的挂起提问（ask），请改用 action=\"reply\"（不要用 send）答复以解除对方等待。");
                    effectiveRefs = AppendRef(effectiveRefs, command.InReplyTo);
                }
                else
                {
                    throw new ArgumentException("只有 reply 可以指定 inReplyTo。");
                }
            }

            var to = question?.From ?? fallbackTargetId ?? Require(command.MemberId, "memberId");
            if (!forceHuman && to == "human" && sender?.OperatorId is { } upstream && !Allowed(sender, AgentGrants.Escalate))
                to = upstream;
            var target = to == "human" ? null : Member(team, to);
            if (from == to) throw new InvalidOperationException("不能向自己发送消息。");
            if (sender != null && CannotAct(sender) || target != null && CannotAct(target))
                throw new InvalidOperationException("成员已结束。");
            if (sender != null && !(forceHuman && to == "human") && !CanRoute(team, sender, target))
                throw new UnauthorizedAccessException("没有有效的通讯连接。");

            if (ask && sender != null && target != null && !CanRoute(team, target, sender))
                throw new UnauthorizedAccessException("对方没有可用的答复连接。");
            if (external && (effectiveAction is not ("send" or "steer") || sender is not { OperatorId: null } ||
                target?.OperatorId != sender.Id || sender.Identity?.Permissions.Dispatch is not { Enabled: true, AllowAttach: true }))
                throw new UnauthorizedAccessException("外部操作者未获当前团队或目标的授权。");
            var delivery = effectiveAction;
            var passiveSend = false;
            if (effectiveAction == "send" && sender != null && target != null &&
                (sender.OperatorId == target.Id || IsDescendantOf(sender, target.Id)))
            {
                var reports = CurrentReportSettings();
                if (IsIdlePassiveRecipient(team, target, reports))
                {
                    passiveSend = true;
                    delivery = reports.EffectiveBusyOperatorSend == FuFuCode.Core.TeamReportSettings.SendInTurn
                        ? "passive_in_turn" : "passive";
                }
            }
            if (effectiveAction != "reply" && actor != null && target != null && !passiveSend &&
                IsBudgetExceeded(team, out var budgetReason))
            {
                var noted = WithBudgetNotice(team, budgetReason);
                if (!ReferenceEquals(noted, team)) Save(noted, "budget");
                throw new InvalidOperationException(budgetReason);
            }
            var id = ask ? Require(command.Id) : Key();
            notice = new(id, from, to, body, delivery, DateTimeOffset.UtcNow, question?.Id, effectiveRefs, ReceiptId: ask ? Key() : null)
            {
                ExternalOperatorRoot = external ? sender!.Id : null
            };
            if (ask)
            {
                if (sender == null) throw new ArgumentException("ask 需要成员的内核调用。");
                if (team.Inbox.Any(n => n.Delivery == "ask" && n.Id == id && n.From == from)) throw new InvalidOperationException("问题编号重复。");
                // Both kinds suspend a kernel call, but only a blocking ask creates a wait edge.
                if (command.Blocking)
                {
                    if (sender.WaitCall != null || sender.WaitingFor != null)
                        throw new InvalidOperationException("成员已有阻塞等待。");
                    if (WouldDeadlock(team, from, [to])) throw Deadlock(teamId, from, to);
                    team = Replace(team, sender with { State = "suspended", WaitCall = id, WaitingFor = to, WaitDeadline = null });
                }
            }
            if (question != null)
            {
                team = team with { Inbox = team.Inbox.Where(n => n.DeliveryId != question.DeliveryId).ToArray() };
                if (target != null && target.WaitCall == question.Id)
                    target = target with { WaitCall = null, WaitingFor = null, WaitDeadline = null };
            }
            if (ask || target == null) team = team with { Inbox = [.. team.Inbox, notice] };
            if (target != null && target.WaitCall == null && !passiveSend)
                team = Replace(team, ClearStaleFailureOnResume(target) with
                {
                    State = _pausedWaitTeams.Contains(teamId) ? "suspended" : "running",
                    ActiveTurnOrigin = actor == null ? "human_command" : "operator",
                    HumanIntervened = false,
                });

            var route = (teamId, from, to);
            if (!_routeTimes.TryGetValue(route, out var times)) _routeTimes[route] = times = new();
            var now = TimeProvider.System.GetTimestamp();
            while (times.TryPeek(out var first) && TimeProvider.System.GetElapsedTime(first, now) >= TimeSpan.FromMinutes(1))
                times.Dequeue();
            if (times.Count >= 120) throw new InvalidOperationException("消息过于频繁，请稍后重试。");
            team = Save(team, "intent", notice);
            times.Enqueue(now);
            // For a human the durable inbox itself is the receiver; no session can acknowledge it.
            if (target == null) team = Save(team, "delivered", notice);
        }
        if (notice.To != "human") Dispatch(teamId, notice);
        var message = ask
            ? "suspended"
            : downgradedReplyFromId is not null
                ? $"{notice.Id}（原消息 {downgradedReplyFromId} 非 ask 提问，已自动按普通 send 送达并保留引用；后续回复普通消息请直接用 send）"
                : notice.Id;
        return Task.FromResult(new TeamResult([View(team, actor)], message));
    }

    private static string[] AppendRef(string[]? existing, string reference)
    {
        if (existing is null || existing.Length == 0) return [reference];
        return existing.Contains(reference, StringComparer.Ordinal) ? existing : [.. existing, reference];
    }

    private static bool CanRoute(TeamSnapshot team, TeamMember sender, TeamMember? target)
    {
        var edges = sender.Identity?.Permissions.Edges ?? AgentEdges.None;
        if (target == null) return edges.HasFlag(AgentEdges.Host);
        return ReplyRouteUntil(team, sender, target.Id, DateTimeOffset.UtcNow) != DateTimeOffset.MinValue;
    }

    // A permanent route wins over temporary grants. On overlap the last usable edge determines
    // when the host must check again. Never invent a time limit for the question itself.
    private static DateTimeOffset ReplyRouteUntil(TeamSnapshot team, TeamMember sender, string target, DateTimeOffset now)
    {
        var edges = sender.Identity?.Permissions.Edges ?? AgentEdges.None;
        var targetMember = team.Members.FirstOrDefault(m => m.Id == target);
        if (targetMember != null)
        {
            // 多级树状协同：只要保留 Operator 边权限，祖先与任意后代之间均可跨层路由/等待/答复，消除单跳分裂。
            if (edges.HasFlag(AgentEdges.Operator) &&
                (IsDescendantOf(targetMember, sender.Id) || IsDescendantOf(sender, targetMember.Id)))
                return DateTimeOffset.MaxValue;
            // 同级隐式 peer 路由：双方均拥有 AgentEdges.Peer 且共享同一操作者时可直接通信，无需 O(N^2) 物化边。
            if (edges.HasFlag(AgentEdges.Peer) &&
                sender.OperatorId != null && sender.OperatorId == targetMember.OperatorId &&
                targetMember.Identity?.Permissions.Edges.HasFlag(AgentEdges.Peer) == true)
                return DateTimeOffset.MaxValue;
        }
        var until = DateTimeOffset.MinValue;
        foreach (var edge in team.Edges)
        {
            if (!Joins(edge, sender.Id, target, now) || !edges.HasFlag(edge.Kind switch
            {
                "operator" => AgentEdges.Operator,
                "peer" => AgentEdges.Peer,
                _ => AgentEdges.Introduction
            })) continue;
            if (edge.Expires == null) return DateTimeOffset.MaxValue;
            if (edge.Expires > until) until = edge.Expires.Value;
        }
        return until;
    }
}
