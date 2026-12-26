using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    /// <summary>
    /// 只读汇总全部团队进度与「会话 → 团队成员」反查表；
    /// 使用 <c>TeamActivity(observe: false)</c>，绝不置位 watch 标志或装载离线会话。
    /// </summary>
    internal (HostTeamOverview[] Teams, Dictionary<string, List<HostSessionTeamRef>> MemberIndex) SnapshotOverview(
        Func<string, HubSession?> findLive)
    {
        TeamSnapshot[] snapshots;
        lock (_gate)
            snapshots = List();
        var index = new Dictionary<string, List<HostSessionTeamRef>>(StringComparer.Ordinal);
        var teams = new HostTeamOverview[snapshots.Length];

        for (var t = 0; t < snapshots.Length; t++)
        {
            var snap = snapshots[t];
            var members = new HostTeamMemberOverview[snap.Members.Length];
            var failures = 0;

            for (var i = 0; i < snap.Members.Length; i++)
            {
                var m = snap.Members[i];
                var liveActivity = m.State == "running" ? findLive(m.Id)?.TeamActivity(observe: false) : null;
                var effectiveMember = liveActivity is null ? m : m with { Activity = liveActivity };
                var isRoot = IsRoot(m);
                if (m.State is "failed" or "error") failures++;

                members[i] = new HostTeamMemberOverview(
                    m.Id,
                    m.Name,
                    m.State,
                    TeamPresentation.Activity(effectiveMember),
                    liveActivity,
                    m.Model,
                    m.Effort,
                    m.Workspace,
                    m.Tokens,
                    m.UnknownTokenMessages,
                    m.WaitingFor,
                    m.WaitCall,
                    m.ActiveTurnOrigin,
                    m.HumanIntervened,
                    isRoot);

                if (!index.TryGetValue(m.Id, out var refs))
                    index[m.Id] = refs = [];
                refs.Add(new HostSessionTeamRef(snap.Id, m.Id, m.Name, m.State, isRoot));
            }

            var pendingActions = snap.Inbox.Count(TeamPresentation.NeedsAction);
            teams[t] = new HostTeamOverview(
                snap.Id,
                snap.Goal,
                TeamPresentation.State(snap),
                snap.DoneWhen,
                snap.KeepAlive,
                snap.Headless,
                snap.Updated,
                snap.ActiveSlots,
                snap.Members.Length,
                pendingActions,
                failures,
                snap.Bill.Conflicts,
                snap.Bill.Tokens,
                snap.Bill.UnknownTokenMessages,
                snap.TokenBudget,
                snap.Bill.WallSeconds,
                members);
        }

        Array.Sort(teams, static (a, b) =>
        {
            var activeA = a.ActiveSlots > 0 || a.PendingActions > 0;
            var activeB = b.ActiveSlots > 0 || b.PendingActions > 0;
            var cmp = activeB.CompareTo(activeA);
            return cmp != 0 ? cmp : b.Updated.CompareTo(a.Updated);
        });

        return (teams, index);
    }
}
