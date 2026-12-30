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
                            .Where(m => m.Workspace == "fork" && m.State != "ended" && !string.IsNullOrWhiteSpace(m.ForkKey) && !string.IsNullOrWhiteSpace(m.Project))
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
                            Inbox = team.Inbox.Where(n => PublishCheckRefs(n) is not [_, _, _, var targetId] || !subtree.Contains(targetId)).ToArray(),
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

    // 按 (teamId, scope) 细粒度计数，避免无关分支的 publish/sync 阻塞其他子树退役；删除整队仍检查全部 scope。
    private readonly Dictionary<(string TeamId, string Scope), int> _publishing = new();
    private bool HasAnyPublishingLocked(string teamId) => _publishing.Keys.Any(k => k.TeamId == teamId);
    private bool HasPublishingForSubtreeLocked(string teamId, HashSet<string> subtree) =>
        _publishing.ContainsKey((teamId, "*")) || subtree.Any(memberId => _publishing.ContainsKey((teamId, memberId)));

    private async Task<TeamResult> PublishOrExportAsync(TeamSnapshot team, TeamCommand command, string? actor, CancellationToken token)
    {
        var scope = command.Action switch
        {
            "sync" => command.MemberId ?? actor ?? "*",
            "publish" => command.MemberId ?? "*",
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
                "export" => await ExportAsync(team, command.MemberId, actor, token).ConfigureAwait(false),
                "sync" => SyncFork(team, Require(command.MemberId ?? actor, "memberId"), actor, token),
                _ => Publish(team, Require(command.MemberId), actor, token, command.VerifiedGeneration, command.Id),
            };
        }
        finally
        {
            lock (_gate) if (--_publishing[publishKey] == 0) _publishing.Remove(publishKey);
        }
    }
}
