using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    // A journal may have been opened from an existing human conversation. Only a durable summon
    // proves that a session belongs to this team; an attach (or an old, ambiguous record) does not.
    private async Task<TeamResult> DeleteAsync(string id, CancellationToken token)
    {
        using (await AcquireTeamScopeAsync("team:" + id, token).ConfigureAwait(false))
        {
            var ids = Get(id).Members.Select(m => m.Id).ToArray();
            using (await AcquireHandoffsAsync(ids, token).ConfigureAwait(false))
            {
                TeamSnapshot Ready()
                {
                    var team = Get(id);
                    if (team.Members.Any(m => Unsettled(m) || m.WaitCall != null || m.WaitingFor != null) ||
                        team.Inbox.Any(n => n.Delivery is "ask" or "approval") || _scribes.Contains(id) || HasAnyPublishingLocked(id))
                        throw new InvalidOperationException("请先停止或完成成员、未决提问和发布，再删除团队。");
                    return team;
                }
                return await _hub.RebindIdleAsync(ids, false, _ =>
                {
                    lock (_gate) Ready();
                    return new([], "团队已删除，原对话与接入的会话已保留。");
                }, token, afterUnload: () =>
                {
                    // Still under the hub loading barrier. If deletion fails the old binding must
                    // remain in force; no isolated member may reopen as a privileged local session.
                    lock (_gate)
                    {
                        var team = Ready();
                        var manager = _services.Manager;
                        foreach (var member in team.Members.Where(m => m.OperatorId != null && _store.WasSummoned(id, m.Id)))
                        {
                            if (manager.Metadata.TryGetSession(member.Id) == null) continue; // retry after interruption
                            var project = member.Project ?? team.Members.Single(m => m.OperatorId == null).Project;
                            if (project == null) throw new InvalidDataException("无法验证受管成员的项目目录。");
                            SessionDeletion.Delete(manager.Layout, manager.Metadata, project, member.Id);
                            _services.Launches.Forget(member.Id);
                        }
                        _store.Delete(id);
                        RevokeTeamMemberMcp(id);
                        _pausedWaitTeams.Remove(id);
                        DisarmRoutesLocked(id);
                        foreach (var member in team.Members) DisarmWaitLocked(member.Id);
                        foreach (var key in _routeTimes.Keys.Where(k => k.Team == id).ToArray()) _routeTimes.Remove(key);
                        NotifyJournalChanged(id, removed: true);
                        QueueWorkspaceCollection(team, retire: true);
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    private static HashSet<string> CollectSubtree(TeamSnapshot team, string rootId)
    {
        var subtree = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var children = team.Members.ToLookup(m => m.OperatorId);
        var queue = new Queue<string>();
        queue.Enqueue(rootId);
        while (queue.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (subtree.Add(child.Id)) queue.Enqueue(child.Id);
        return subtree;
    }

    private async Task<TeamResult> RetireAsync(string id, string memberId, string? actor, CancellationToken token)
    {
        using (await AcquireTeamScopeAsync("team:" + id, token).ConfigureAwait(false))
        {
            string[] subtreeIds;
            lock (_gate)
            {
                var probe = Get(id);
                var target = Member(probe, memberId);
                if (IsRoot(target))
                    throw new InvalidOperationException("不能退役团队根会话，如需清理整队请使用 delete。");
                if (actor != null)
                {
                    if (target.IsPeer && target.OperatorId == actor)
                        throw new UnauthorizedAccessException("平级协作者（peer）不能被发起者单方面退役，请通过 msg 协商或由人类介入。");
                    var caller = Member(probe, actor);
                    if (IsTerminated(caller) || !Allowed(caller, Fumo.Kernel.AgentGrants.StopDescendants) ||
                        target.OperatorId != actor && target.Identity?.OperatorChain.Contains(actor) != true)
                        throw new UnauthorizedAccessException("只能退役已获授权的下属子树。");
                }
                subtreeIds = CollectSubtree(probe, memberId).ToArray();
            }

            using (await AcquireHandoffsAsync(subtreeIds, token).ConfigureAwait(false))
            {
                TeamMember[] forksToCollect = [];
                TeamSnapshot? afterRetire = null;
                var wakeups = new List<TeamNotice>();
                void ValidateRetireLocked(TeamSnapshot team, HashSet<string> subtree)
                {
                    if (HasPublishingForSubtreeLocked(id, subtree) || _scribes.Contains(id) && subtree.Any(k => Member(team, k).IsScribe))
                        throw new InvalidOperationException("成员正在发布、同步或写入摘要，请稍后再退役。");
                    var subMembers = team.Members.Where(m => subtree.Contains(m.Id)).ToArray();
                    if (subMembers.Any(m => Unsettled(m) || m.WaitCall != null || m.WaitingFor != null) ||
                        team.Inbox.Any(n => n.Delivery is "ask" or "approval" && (subtree.Contains(n.From) || subtree.Contains(n.To))) ||
                        subMembers.Any(m => m.ForkKey != null && _batchViews.Contains((id, m.ForkKey))))
                        throw new InvalidOperationException("请先停止或完成该成员及其下属的运行、等待、提问和前台批次，再退役。");
                }

                await _hub.RebindIdleAsync(subtreeIds, false, _ =>
                {
                    lock (_gate)
                    {
                        var team = Get(id);
                        ValidateRetireLocked(team, CollectSubtree(team, memberId));
                    }
                    return new TeamResult([]);
                }, token, afterUnload: () =>
                {
                    lock (_gate)
                    {
                        var team = Get(id);
                        var subtree = CollectSubtree(team, memberId);
                        ValidateRetireLocked(team, subtree);
                        var subMembers = team.Members.Where(m => subtree.Contains(m.Id)).ToArray();
                        forksToCollect = subMembers
                            .Where(m => m.State != "ended" && !string.IsNullOrWhiteSpace(m.ForkKey) && !string.IsNullOrWhiteSpace(m.Project))
                            .ToArray();
                        var updatedTeam = team with
                        {
                            Members = team.Members.Select(m => !subtree.Contains(m.Id) ? m : m with
                            {
                                State = "ended",
                                WaitingFor = null,
                                WaitCall = null,
                                WaitScope = null,
                                WaitDeadline = null,
                                ActiveTurnOrigin = null,
                                HumanIntervened = false,
                            }).ToArray(),
                            Edges = team.Edges.Where(e => e.Kind == "operator" || !subtree.Contains(e.From) && !subtree.Contains(e.To)).ToArray(),
                            Inbox = team.Inbox.Where(n => ProposalCheckRefs(n) is not [_, _, _, var targetId] || !subtree.Contains(targetId)).ToArray(),
                        };
                        updatedTeam = Save(updatedTeam, "retire");
                        foreach (var retiredId in subtree)
                        {
                            DisarmWaitLocked(retiredId);
                            RevokeMemberMcp(retiredId);
                        }
                        afterRetire = WakeWaitersLocked(updatedTeam, wakeups, memberId);
                    }
                }).ConfigureAwait(false);

                foreach (var wake in wakeups) Dispatch(id, wake);
                if (forksToCollect.Length > 0)
                    QueueMemberForkCollection(id, forksToCollect);
                var latest = afterRetire ?? Get(id);
                var summary = forksToCollect.Length > 0
                    ? $"已退役 {subtreeIds.Length} 名成员并安排回收 {forksToCollect.Length} 个隔离工作区（账单与事实板引用已保留）。"
                    : $"已退役 {subtreeIds.Length} 名成员（账单与事实板引用已保留）。";
                return new([View(latest, actor)], summary);
            }
        }
    }

    /// <summary>
    /// 将空闲、工作区已结清的非根成员从 Labmem 团队安全脱离为普通独立会话（<c>attach</c> 的对称逆操作）：
    /// 1) 完整保留该成员的对话历史与上下文思维，解除 <c>TeamStore</c> 绑定并回收其已结清的隔离工作区视图；
    /// 2) 团队账单历史 token 与事实板引用完好保留，不会因成员离队而丢失；
    /// 3) 父成员离队不杀下属：直属子成员（不依赖离队者 rw 子作用域引用者）保持存活/运行，安全向上改挂至离队者的上级
    ///    （<c>OperatorId</c> 与 <c>OperatorChain</c> 同步收缩，严守单调权限天花板不放宽）。
    /// </summary>
    private async Task<TeamResult> DetachAsync(string id, string memberId, string? actor, CancellationToken token)
    {
        using (await AcquireTeamScopeAsync("team:" + id, token).ConfigureAwait(false))
        {
            lock (_gate)
            {
                var probe = Get(id);
                var target = Member(probe, memberId);
                if (IsRoot(target))
                    throw new InvalidOperationException("不能脱离团队根会话，如需清理整队请使用 delete。");
                if (IsExternalMember(target))
                    throw new InvalidOperationException("外部代理成员没有本地普通会话，请使用 retire 退役。");
                if (actor != null)
                {
                    if (actor == memberId)
                    {
                        if (!target.IsPeer)
                            throw new UnauthorizedAccessException("受托下属不能自行脱离团队，请由已获授权的上级或人类执行 detach。");
                    }
                    else
                    {
                        if (target.IsPeer && target.OperatorId == actor)
                            throw new UnauthorizedAccessException("平级协作者（peer）不能被发起者单方面脱离，请通过 msg 协商、由其本人 detach 或由人类介入。");
                        var caller = Member(probe, actor);
                        if (IsTerminated(caller) || !Allowed(caller, AgentGrants.StopDescendants) ||
                            target.OperatorId != actor && target.Identity?.OperatorChain.Contains(actor) != true)
                            throw new UnauthorizedAccessException("只能脱离已获授权的下属成员。");
                    }
                }
            }

            using (await AcquireHandoffsAsync([memberId], token).ConfigureAwait(false))
            {
                TeamMember? forkToCollect = null;
                TeamSnapshot? afterDetach = null;
                var wakeups = new List<TeamNotice>();
                var reparentedCount = 0;

                void ValidateDetachLocked(TeamSnapshot team, out TeamMember target)
                {
                    target = Member(team, memberId);
                    if (IsRoot(target))
                        throw new InvalidOperationException("不能脱离团队根会话，如需清理整队请使用 delete。");
                    if (IsExternalMember(target))
                        throw new InvalidOperationException("外部代理成员没有本地普通会话，请使用 retire 退役。");
                    if (HasPublishingForSubtreeLocked(id, new HashSet<string>(StringComparer.Ordinal) { memberId }) ||
                        _scribes.Contains(id) && target.IsScribe)
                        throw new InvalidOperationException("成员正在发布、同步或写入摘要，请稍后再脱离。");
                    if (Unsettled(target) || target.WaitCall != null || target.WaitingFor != null ||
                        team.Inbox.Any(n => n.Delivery is "ask" or "approval" && (n.From == memberId || n.To == memberId)) ||
                        target.ForkKey != null && _batchViews.Contains((id, target.ForkKey)))
                        throw new InvalidOperationException("请先停止或完成该成员的运行、等待、提问和前台批次，再 detach。");
                    var track = _store.Track(id, memberId);
                    if (target.HasUnproposedChanges || track.Pending != null || track.Included.Length > 0 || track.AwaitingReview.Length > 0)
                        throw new InvalidOperationException("该成员仍有未提交或待核验的工作区改动，请先完成 propose / approve_proposal（或改用 retire 放弃）后再 detach。");
                    var scopeRef = ScopeRef(id, memberId);
                    if (team.Members.Any(m => m.Id != memberId && !IsTerminated(m) && m.Workspace == "rw" && m.TargetRef == scopeRef))
                        throw new InvalidOperationException("存在仍以该成员子作用域引用（scope）为提交目标的活跃读写下属，请先让其交付合并或退役后再 detach。");
                }

                await _hub.RebindIdleAsync([memberId], false, _ =>
                {
                    lock (_gate) ValidateDetachLocked(Get(id), out var _);
                    return new TeamResult([]);
                }, token, afterUnload: () =>
                {
                    lock (_gate)
                    {
                        var team = Get(id);
                        ValidateDetachLocked(team, out var target);
                        var newParentId = target.OperatorId!;
                        var scopeRef = ScopeRef(id, memberId);
                        if (target.State != "ended" && !string.IsNullOrWhiteSpace(target.ForkKey) && !string.IsNullOrWhiteSpace(target.Project))
                            forkToCollect = target;

                        var remaining = new List<TeamMember>(team.Members.Length - 1);
                        reparentedCount = 0;
                        foreach (var m in team.Members)
                        {
                            if (m.Id == memberId) continue;
                            var next = m;
                            if (next.OperatorId == memberId)
                            {
                                next = next with { OperatorId = newParentId };
                                if (!IsTerminated(next)) reparentedCount++;
                            }
                            if (next.Identity is { } ident && ident.OperatorChain.Contains(memberId))
                            {
                                var contracted = Array.AsReadOnly(ident.OperatorChain.Where(x => x != memberId).ToArray());
                                next = next with { Identity = ident with { OperatorChain = contracted } };
                            }
                            if (next.Workspace != "rw" && next.TargetRef == scopeRef)
                                next = next with { TargetRef = target.TargetRef };
                            remaining.Add(next);
                        }

                        var nextEdges = new List<TeamEdge>(team.Edges.Length);
                        var existingOperatorEdges = new HashSet<(string From, string To)>();
                        foreach (var e in team.Edges)
                        {
                            if (e.Kind == "operator" && e.From == memberId)
                            {
                                if (e.To != newParentId && existingOperatorEdges.Add((newParentId, e.To)))
                                    nextEdges.Add(new TeamEdge(newParentId, e.To, "operator", e.Expires));
                                continue;
                            }
                            if (e.From == memberId || e.To == memberId) continue;
                            if (e.Kind == "operator" && !existingOperatorEdges.Add((e.From, e.To))) continue;
                            nextEdges.Add(e);
                        }

                        var nextInbox = team.Inbox
                            .Where(n => ProposalCheckRefs(n) is not [_, _, _, var targetId] || targetId != memberId)
                            .Where(n => !(n.To == memberId && n.Delivery is "unproposed" or "basis_review" or "state_update"))
                            .ToList();

                        var newParent = remaining.FirstOrDefault(m => m.Id == newParentId);
                        if (reparentedCount > 0 && newParent != null && !IsTerminated(newParent))
                        {
                            nextInbox.Add(new TeamNotice(
                                Key(), "host", newParentId,
                                $"成员 {target.Name} ({target.Id}) 已脱离团队，其 {reparentedCount} 名直属下属已安全改挂到你名下继续执行。",
                                "passive", DateTimeOffset.UtcNow));
                        }

                        var deferAdmission = _pausedWaitTeams.Contains(id);
                        var detachedWaitReplies = new List<TeamNotice>();
                        for (var i = 0; i < remaining.Count; i++)
                        {
                            var w = remaining[i];
                            if (w is not { State: "suspended", WaitCall: { } call } || w.WaitingFor != memberId) continue;
                            if (nextInbox.Any(n => n.From == w.Id && n.Delivery == "ask" && n.Id == call)) continue;
                            var reply = new TeamNotice(Key(), "host", w.Id, $"目标成员 {target.Name} ({target.Id}) 已脱离团队（detach）。", "reply", DateTimeOffset.UtcNow, call);
                            remaining[i] = w with
                            {
                                State = deferAdmission ? "suspended" : "running",
                                WaitingFor = null,
                                WaitCall = null,
                                WaitScope = null,
                                WaitDeadline = null,
                            };
                            DisarmWaitLocked(w.Id);
                            detachedWaitReplies.Add(reply);
                        }

                        var updatedTeam = team with
                        {
                            Members = [.. remaining],
                            Edges = [.. nextEdges],
                            Inbox = [.. nextInbox],
                        };
                        updatedTeam = Save(updatedTeam, "detach");
                        foreach (var reply in detachedWaitReplies)
                        {
                            updatedTeam = Save(updatedTeam, "intent", reply);
                            if (!deferAdmission) wakeups.Add(reply);
                        }
                        DisarmWaitLocked(memberId);
                        RevokeMemberMcp(memberId);
                        afterDetach = WakeWaitersLocked(updatedTeam, wakeups, memberId);
                    }
                }).ConfigureAwait(false);

                foreach (var wake in wakeups) Dispatch(id, wake);
                if (forkToCollect is not null)
                    QueueMemberForkCollection(id, [forkToCollect]);
                var latest = afterDetach ?? Get(id);
                var childNote = reparentedCount > 0 ? $"，原 {reparentedCount} 名直属下属已向上改挂至上级继续执行" : string.Empty;
                var forkNote = forkToCollect is not null ? "并已安排回收原隔离工作区视图" : string.Empty;
                var summary = $"成员 {memberId} 已安全脱离团队并恢复为普通独立会话（完整对话历史、团队历史账单与事实板引用均已保留{childNote}{forkNote}）。";
                return new([View(latest, actor)], summary);
            }
        }
    }

    // 按 (teamId, scope) 细粒度计数，避免无关分支的 propose 阻塞其他子树退役；删除整队仍检查全部 scope。
    private readonly Dictionary<(string TeamId, string Scope), int> _publishing = new();
    private bool HasAnyPublishingLocked(string teamId) => _publishing.Keys.Any(k => k.TeamId == teamId);
    private bool HasPublishingForSubtreeLocked(string teamId, HashSet<string> subtree) =>
        _publishing.ContainsKey((teamId, "*")) || subtree.Any(memberId => _publishing.ContainsKey((teamId, memberId)));

    private async Task<TeamResult> ProposeOrExportAsync(TeamSnapshot team, TeamCommand command, string? actor, CancellationToken token)
    {
        var scope = command.Action switch
        {
            "propose" => command.MemberId ?? actor ?? "*",
            _ => command.MemberId ?? "*",
        };
        var publishKey = (team.Id, scope);
        lock (_gate)
        {
            team = Get(team.Id);
            _publishing[publishKey] = _publishing.GetValueOrDefault(publishKey) + 1;
        }
        try
        {
            return command.Action switch
            {
                "export" => await ExportAsync(team, command, actor, token).ConfigureAwait(false),
                _ => await ProposeAsync(team, command, actor, token).ConfigureAwait(false),
            };
        }
        finally
        {
            lock (_gate) if (--_publishing[publishKey] == 0) _publishing.Remove(publishKey);
        }
    }
}
