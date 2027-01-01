using Fumo.Kernel;

namespace FuFuCode.Core.Hosting;

/// <summary>拓扑打开时团队初始定位命中来源。</summary>
public enum TeamFocusMatch
{
    None,
    Explicit,
    Conversation,
    Project,
    Fallback,
}

/// <summary>Human-facing snapshot labels and notifications, not scheduling or command authority.</summary>
public static class TeamPresentation
{
    public static string State(TeamSnapshot team)
    {
        // One member can need a human while the rest of the team is still running.
        var members = team.Members;
        if (team.Inbox.Any(NeedsAction) || members.Any(m => m.WaitingFor == "human")) return "待人工处理";
        if (members.Any(m => m.State == "running")) return "运行中";
        if (members.Any(m => m.State is "suspended" or "waiting" || m.WaitingFor != null || m.WaitCall != null)) return "已挂起";
        if (members.Any(m => m.State is "failed" or "error")) return "有成员失败";
        return members.Length > 0 && members.All(m => m.State is "ended" or "completed" or "canceled" or "cancelled")
            ? "已结束" : "空闲";
    }

    // Older snapshots have no live activity. Neither a goal nor a previous result is current work.
    public static string Activity(TeamMember member) => member switch
    {
        { WaitingFor: "human" } => "等待人工答复",
        { WaitingFor: not null } => "等待成员",
        { WaitCall: not null } => "等待下属",
        { State: "running" } => string.IsNullOrWhiteSpace(member.Activity) ? "运行中" : member.Activity,
        { State: "waiting" } => "等待中",
        { State: "suspended" } => "已挂起",
        { State: "failed" or "error" } => "失败",
        { State: "canceled" or "cancelled" } => "已取消",
        { State: "ended" or "completed" } => "已结束",
        { State: "idle" } => "空闲",
        _ => "状态未知"
    };

    // Reports go to the operator and deadlock facts to the blocked member, not to "human".
    public static bool InInbox(TeamNotice n) => n.To == "human" || n.Delivery == "result" || n.From == "host";

    // Historical facts stay visible but silent on the first snapshot. Publication commands still
    // require TeamSnapshot.PublicationConfirmation against the current membership and generation.
    public static bool NeedsAction(TeamNotice n) => n.To == "human" &&
        (n.Delivery is "ask" or "approval" || n is { From: "host", Delivery: "proposal_check" });

    public static string Lifetime(string keepAlive) => keepAlive switch
    {
        "auto" => "自动",
        "finish" => "后台运行至完成",
        "suspend" => "挂起",
        "cancel" => "取消",
        _ => "未知"
    };

    /// <summary>将团队收件箱通知解析为团队内的真实目标成员（避免把 host/human/文件路径当会话 ID）。</summary>
    public static TeamMember? InboxTarget(TeamSnapshot team, TeamNotice notice)
    {
        if (notice.From != "host") return team.Members.FirstOrDefault(m => m.Id == notice.From);
        if (team.Members.FirstOrDefault(m => m.Id == notice.To) is { } recipient) return recipient;
        if (team.ProposalConfirmation(notice) is { } check)
            return team.Members.FirstOrDefault(m => m.Id == check.MemberId);
        if (notice.Delivery is "conflict" or "conflict_interrupted" && notice.Refs is { } refs)
        {
            foreach (var id in refs.Skip(1))
                if (team.Members.FirstOrDefault(m => m.Id == id) is { } participant) return participant;
        }
        return team.Members.FirstOrDefault(m => m.OperatorId is null) ?? team.Members.FirstOrDefault();
    }

    public static string DeliveryLabel(string delivery) => delivery switch
    {
        "conflict" => "工作区冲突提示",
        "conflict_interrupted" => "冲突监测中断",
        "deadlock" => "循环等待已拒绝",
        "proposal_check" => "待审批提案",
        "unproposed" => "有未提交改动",
        "basis_review" => "依据待复核",
        "review" => "完成评估",
        "ask" => "提问",
        "approval" => "待审批",
        "result" => "成员报告",
        _ => "新消息",
    };

    /// <summary>
    /// 为当前会话选择拓扑初始团队（输入须已按 Updated 降序排列）：
    /// 显式目标 > 当前会话所在团队 > 当前项目最近团队（根成员优先） > 全局顺位 1。
    /// </summary>
    public static (TeamSnapshot? Team, TeamFocusMatch Match) SelectInitialTeam(
        IReadOnlyList<TeamSnapshot> sortedTeams,
        string? explicitTeamId,
        string? conversationId,
        string? projectPath)
    {
        if (sortedTeams.Count == 0)
            return (null, TeamFocusMatch.None);

        if (!string.IsNullOrWhiteSpace(explicitTeamId))
        {
            for (var i = 0; i < sortedTeams.Count; i++)
                if (string.Equals(sortedTeams[i].Id, explicitTeamId, StringComparison.Ordinal))
                    return (sortedTeams[i], TeamFocusMatch.Explicit);
        }

        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            for (var i = 0; i < sortedTeams.Count; i++)
                if (sortedTeams[i].Members.Any(m => string.Equals(m.Id, conversationId, StringComparison.Ordinal)))
                    return (sortedTeams[i], TeamFocusMatch.Conversation);
        }

        if (NormalizeProjectKey(projectPath) is { } targetProject)
        {
            for (var i = 0; i < sortedTeams.Count; i++)
            {
                if (sortedTeams[i].Members.Any(m => m.OperatorId is null &&
                    MatchesNormalizedProject(m.Project, targetProject)))
                    return (sortedTeams[i], TeamFocusMatch.Project);
            }
            for (var i = 0; i < sortedTeams.Count; i++)
            {
                if (sortedTeams[i].Members.Any(m => MatchesNormalizedProject(m.Project, targetProject)))
                    return (sortedTeams[i], TeamFocusMatch.Project);
            }
        }

        return (sortedTeams[0], TeamFocusMatch.Fallback);
    }

    public static string? UnattachedSessionNotice(TeamFocusMatch match, string? actionHint = null)
    {
        var suffix = string.IsNullOrWhiteSpace(actionHint) ? "" : actionHint;
        return match switch
        {
            TeamFocusMatch.Project => "当前会话没有相关 Labmem 团队，已定位到本项目最近团队" + suffix,
            TeamFocusMatch.Fallback => "当前会话及本项目没有相关 Labmem 团队，当前显示最近团队" + suffix,
            TeamFocusMatch.None => "当前会话没有相关 Labmem 团队" + suffix,
            _ => null,
        };
    }

    private static bool MatchesNormalizedProject(string? candidate, string normalizedTarget) =>
        NormalizeProjectKey(candidate) is { } normalized &&
        string.Equals(normalized, normalizedTarget, PlatformFs.PathComparison);

    private static string? NormalizeProjectKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        try
        {
            if (Path.IsPathRooted(trimmed))
                return AppDataLayout.NormalizeProjectPath(trimmed);
        }
        catch { }
        return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
