using Fumo;
using Fumo.Kernel;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Only state transitions run under the journal lock. Never wait for an agent, a tool or a turn slot there.</summary>
internal sealed partial class TeamRuntime : IDisposable
{
    private readonly SessionHub _hub;
    private readonly HostServices _services;
    private readonly TeamStore _store;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _creation = new(1);
    private readonly AsyncLocal<TeamMember?> _creating = new();
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _changed = Signal();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TeamHooks Hooks { get; }
    internal TeamRuntime(SessionHub hub, HostServices services)
    {
        _hub = hub;
        _services = services;
        _store = new(services.Manager.Layout.Root);
        Hooks = new(this, _creation);
        services.Teams = this;
        foreach (var team in List())
        {
            var current = team;
            if (current.Members.Any(m => m.State == "running"))
                current = Save(current with { Members = current.Members.Select(m => m.State == "running" ? m with { State = "suspended" } : m).ToArray() }, "suspended");
            // Older journals could leave the human-owned root conversation stuck in "canceled" after a turn interrupt or team stop.
            if (current.Members.Any(m => IsRoot(m) && m.State == "canceled"))
                Save(current with { Members = current.Members.Select(m => IsRoot(m) && m.State == "canceled"
                    ? m with { State = "idle", WaitingFor = null, WaitCall = null, WaitDeadline = null } : m).ToArray() }, "root-restored");
        }
        StartConflictWatch();
    }

    internal void BeginShutdown()
    {
        if (!_shutdown.IsCancellationRequested) _shutdown.Cancel();
        StopWaitTimers();
        DisposeMemberMcp();
        lock (_gate)
        {
            _changed.TrySetCanceled();
            Interlocked.Exchange(ref _watchChanged, null)?.TrySetCanceled();
            Interlocked.Exchange(ref _journalWatchChanged, null)?.TrySetCanceled();
        }
    }

    public void Dispose()
    {
        BeginShutdown();
        DrainConflictWatch();
        DrainWorkspaceCollection();
        DisposeMemberMcp();
        DisposeExternalMembers();
        lock (_gate)
        {
            _store.Dispose();
        }
    }

    internal TeamSnapshot[] List() => _store.List();
    internal HashSet<string> BoundSessionIds() => _store.AllMemberIds();
    private TeamSnapshot Get(string id) => _store.Get(id) ?? throw new KeyNotFoundException("未知团队。");
    private static TeamMember Member(TeamSnapshot team, string? id) => team.Members.FirstOrDefault(m => m.Id == id)
        ?? throw new UnauthorizedAccessException("目标不在团队内。");
    private static bool IsRoot(TeamMember member) => member.OperatorId == null;
    // The root conversation belongs to the human and stays reusable across turn interrupts and team stops.
    // Non-root members in "failed" state stay recoverable (via send/steer/ask/human chat); only "ended"
    // and non-root "canceled" are permanently terminated.
    private static bool IsTerminated(TeamMember member) => member.State == "ended" || !IsRoot(member) && member.State == "canceled";
    private static bool CannotAct(TeamMember member) => IsTerminated(member);
    private static bool IsPassiveDelivery(string? delivery) => delivery is "passive" or "passive_in_turn";
    private FuFuCode.Core.TeamReportSettings CurrentReportSettings()
    {
        _services.Manager.Settings.ReloadIfChanged();
        return _services.Manager.Settings.Current.EffectiveTeamReports;
    }
    private static (TeamSnapshot Team, bool Changed) MarkResultsSeen(TeamSnapshot team, string actor, HashSet<string>? ids = null)
    {
        var changed = false;
        var members = team.Members.Select(m =>
        {
            if (m.OperatorId != actor || m.IsScribe || m.ResultRevision <= m.ResultSeenRevision ||
                ids != null && !ids.Contains(m.Id)) return m;
            changed = true;
            return m with { ResultSeenRevision = m.ResultRevision };
        }).ToArray();
        return changed ? (team with { Members = members }, true) : (team, false);
    }
    private static TeamSnapshot Replace(TeamSnapshot team, TeamMember member) =>
        team with { Members = team.Members.Select(m => m.Id == member.Id ? member : m).ToArray() };
    private static string Key() => Guid.NewGuid().ToString("N");
    private static string Require(string? value, string? fieldName = null) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException(string.IsNullOrEmpty(fieldName) ? "缺少必要参数。" : $"缺少必要参数 '{fieldName}'。");
    private TeamSnapshot Save(TeamSnapshot team, string kind, TeamNotice? notice = null, TeamNotice[]? intents = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (kind is "summon" or "attach" or "policy") team = WithPeerEdges(team);
        var edgeCount = team.Edges.Length;
        team = RestrictConflictEdges(team);
        var saved = _store.Append(team.Id, kind, team with { Updated = DateTimeOffset.UtcNow }, notice, intents);
        if (edgeCount != team.Edges.Length || kind is "connect" or "policy" or "canceled" or "root-stopped" ||
            kind == "intent" && notice?.Delivery is "ask" or "reply")
            ArmRoutesLocked(saved);
        NotifyJournalChanged();
        return saved;
    }

    private void NotifyJournalChanged()
    {
        _changed.TrySetResult();
        _changed = Signal();
        NotifyJournalWatch();
    }
    private TeamSnapshot Resolve(string? id, string? actor)
    {
        var team = (id is not null ? Get(id) : actor is null ? null : _store.ForMember(actor))
            ?? throw new InvalidOperationException("请先调集团队或指定 teamId。");
        if (actor != null && Member(team, actor).Identity?.MemberId != actor)
            throw new UnauthorizedAccessException("没有有效的操作者身份。");
        return team;
    }

    internal async Task<TeamResult> ExecuteAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (command.Action is "wait" or "connect" && command.TimeoutSeconds is <= 0)
            throw new ArgumentException("timeoutSeconds 必须为正整数。");
        // A foreground workspace batch is a human opt-in. No member, model parameter or external
        // operator reaches it; the model-visible surface has neither the action nor the steps field.
        if (command.Action == "batch" && actor != null)
            throw new UnauthorizedAccessException("前台批次只能由人类发起。");
        if (command.Action == "list")
        {
            if (actor == null) return new(List().Select(t => View(t, null, compact: true)).ToArray());
            return _store.ForMember(actor) is { } own && Member(own, actor).Identity?.MemberId == actor
                ? new([View(own, actor, compact: true)]) : new([]);
        }
        if (command.Action == "summon") return await SummonAsync(command, actor, token);
        if (command.Action == "policy") return await PolicyAsync(command, actor, token);
        if (command.Action == "model") return await SetMemberModelAsync(command, actor, token);
        if (command.Action == "attach") return await AttachAsync(command, actor, token);
        var team = Resolve(command.TeamId, actor);
        switch (command.Action)
        {
            case "status": case "observe": case "bill": case "board_list":
                if (command.MemberId != null) Member(team, command.MemberId);
                return new([View(team, actor)]);
            case "read_result":
                if (command.MemberId != null) Member(team, command.MemberId);
                if (actor != null)
                {
                    lock (_gate)
                    {
                        team = Get(team.Id);
                        var filter = command.MemberId == null ? null : new HashSet<string>(StringComparer.Ordinal) { command.MemberId };
                        var (marked, changed) = MarkResultsSeen(team, actor, filter);
                        if (changed) team = Save(marked, "result-cursor");
                    }
                }
                return new([View(team, actor)]);
            case "read":
            {
                var entryId = Require(command.Id, "id");
                var entry = team.Board.FirstOrDefault(e => e.Id == entryId)
                    ?? throw new KeyNotFoundException($"事实板条目不存在：'{entryId}'（请先用 board(action=\"list\") 获取条目 id）。");
                return new([], Entry: entry);
            }
            case "wait": return await WaitAsync(team.Id, command, actor, token);
            case "send": case "steer": case "ask": case "reply": return await RouteAsync(team.Id, command, actor, token);
            case "stop":
            {
                if (!string.IsNullOrWhiteSpace(command.MemberId))
                    return await StopAsync(team.Id, command.MemberId, actor, token);
                var ownerId = actor ?? team.Members.Single(m => m.OperatorId == null).Id;
                var targets = team.Members.Where(m => m.OperatorId == ownerId && !IsTerminated(m)).Select(m => m.Id).ToArray();
                if (targets.Length == 0)
                    return new([View(team, actor)], "当前没有运行中的下属成员需要停止。");
                TeamResult? stopped = null;
                foreach (var targetId in targets)
                    stopped = await StopAsync(team.Id, targetId, actor, token).ConfigureAwait(false);
                return stopped!;
            }
            case "lifetime" when actor == null:
                if (command.Body is not ("auto" or "suspend" or "cancel" or "finish"))
                    throw new ArgumentException("存活策略应为 auto、suspend、cancel 或 finish。");
                lock (_gate) team = Save(Get(team.Id) with { KeepAlive = command.Body }, "lifetime");
                if (team.RunsWithoutWindow && (team.Members.Any(m => m.State == "suspended") || HasWindowBarrier(team.Id)))
                    await SetLifetimeAsync(team.Id, "resume").ConfigureAwait(false);
                return new([View(Get(team.Id), null)]);
            case "resolve_conflict" when actor == null: return ResolveConflict(team.Id, Require(command.Id));
            case "delete" when actor == null:
                if (command.MemberId != null || command.TeamId == null) throw new ArgumentException("delete 仅接受团队 ID，不支持按成员删除。");
                return await DeleteAsync(team.Id, token);
            case "publish": case "export": case "sync": return await PublishOrExportAsync(team, command, actor, token);
            case "retire": return await RetireAsync(team.Id, Require(command.MemberId, "memberId"), actor, token);
            case "batch": return await BatchAsync(team, command, token);
        }
        TeamNotice? boardWake = null;
        TeamResult boardResult;
        lock (_gate)
        {
            team = Get(team.Id);
            if (command.Action == "post")
            {
                if (actor != null && Member(team, actor).IsScribe)
                    throw new UnauthorizedAccessException("书记只能读取事实，由宿主在完成时写入摘要。");
                var title = Require(command.Title, "title");
                var body = Require(command.Body, "body");
                if (title.Contains('\n') || title.Contains('\r'))
                    throw new ArgumentException("标题限一行。");
                if (command.Supersedes?.Any(id => !team.Board.Any(e => e.Id == id)) == true) throw new ArgumentException("未知的被替代条目。");
                var entry = new BoardEntry(Key(), actor ?? "human", DateTimeOffset.UtcNow, title, body, command.Refs, command.Tags, command.Supersedes);
                team = CommitBoardEntry(team, entry);
                boardWake = TryBuildBoardWakeLocked(ref team, entry);
                ScheduleScribe(team);
                boardResult = new([View(team, actor)], Entry: entry);
            }
            else if (command.Action == "connect")
            {
                var a = Member(team, command.MemberId);
                var b = Member(team, command.OtherId);
                if (a == b || CannotAct(a) || CannotAct(b) || !AcceptsIntroduction(a) || !AcceptsIntroduction(b) ||
                    actor != null && (!CanRoute(team, Member(team, actor), a) || !CanRoute(team, Member(team, actor), b) ||
                    !Allowed(Member(team, actor), AgentGrants.Introduce))) throw new UnauthorizedAccessException("无权引介。");
                // A temporary conflict observation or peer opt-in cannot stand in for a deliberate
                // introduction. Its revocation must not remove the separately issued connection.
                var now = DateTimeOffset.UtcNow;
                var expires = command.TimeoutSeconds is int seconds ? now.AddSeconds(seconds) : (DateTimeOffset?)null;
                var introduction = team.Edges.FirstOrDefault(e => e.Kind == "introduction" && Joins(e, a.Id, b.Id, now));
                if (introduction == null || introduction.Expires != null && (expires == null || expires > introduction.Expires))
                    team = Save(team with { Edges = [.. team.Edges.Where(e => e != introduction && (e.Expires == null || e.Expires > now)),
                        new(a.Id, b.Id, "introduction", expires)] }, "connect");
                return new([View(team, actor)]);
            }
            else
            {
                throw new ArgumentException("未知团队命令。");
            }
        }
        if (boardWake != null) Dispatch(team.Id, boardWake);
        return boardResult;
    }

    private static bool Allowed(TeamMember m, AgentGrants grant) => m.Identity?.MemberId == m.Id && m.Identity.Permissions.Grants.HasFlag(grant);
    private static bool Joins(TeamEdge e, string from, string to, DateTimeOffset now) =>
        (e.From == from && e.To == to || e.From == to && e.To == from) && (e.Expires == null || e.Expires > now);

    // No sibling fanout by default. Only materialize peer edges when BOTH identities opted in;
    // recompute on membership/policy changes without touching independent host introductions.
    internal static TeamSnapshot WithPeerEdges(TeamSnapshot team)
    {
        var peers = team.Members.Where(m => m.OperatorId != null && m.Identity?.MemberId == m.Id &&
            m.Identity.TeamId == team.Id && m.Identity.Permissions.Edges.HasFlag(AgentEdges.Peer)).ToArray();
        if (peers.Length < 2 && !team.Edges.Any(e => e.Kind == "peer")) return team;
        var edges = team.Edges.Where(e => e.Kind != "peer").ToList();
        foreach (var siblings in peers.GroupBy(m => m.OperatorId))
        {
            var group = siblings.ToArray();
            for (int i = 0; i < group.Length; i++)
                for (int j = i + 1; j < group.Length; j++) edges.Add(new(group[i].Id, group[j].Id, "peer"));
        }
        return team with { Edges = [.. edges] };
    }
    internal static string TrimTextPreview(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        var cut = maxChars > 0 && char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
        return text[..cut] + "…";
    }

    /// <summary>将活会话当前的实际模型与思考强度持久回写到成员快照，避免空闲卸载或重启后退回空值。</summary>
    private static TeamMember WithSessionModel(TeamMember member, HostSessionState state) =>
        member with
        {
            Model = string.IsNullOrWhiteSpace(state.Model) ? member.Model : state.Model,
            Effort = string.IsNullOrWhiteSpace(state.ThinkingLevel) ? member.Effort : state.ThinkingLevel,
        };

    /// <summary>成员从 failed 恢复进入新一轮运行时清除上轮遗留的失败错误摘要，避免运行中仍展示旧 Failed 文案。</summary>
    private static TeamMember ClearStaleFailureOnResume(TeamMember member) =>
        member.State == "failed" ? member with { Result = null, OutputWarning = null } : member;

    private TeamSnapshot View(TeamSnapshot t, string? actor, bool compact = false)
    {
        t = WithLiveUsage(t);
        var now = DateTimeOffset.UtcNow;
        var adjacent = actor == null ? null : t.Edges.Where(e => (e.Expires == null || e.Expires > now) &&
            (e.From == actor || e.To == actor)).Select(e => e.From == actor ? e.To : e.From).ToHashSet(StringComparer.Ordinal);
        var hidden = t.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet();
        var hasActive = compact && t.Members.Any(m => m.State is "running" or "suspended");
        var inbox = t.Inbox
            .Where(n => actor == null || n.To == actor || n.From == actor)
            .Select(n => n.Delivery == "result" && n.Body.Length > 400 ? n with { Body = TrimTextPreview(n.Body, 400) } : n)
            .ToArray();
        return t with
        {
            Edges = t.Edges.Where(e => e.Expires == null || e.Expires > now).ToArray(),
            Board = t.Board.Where(e => !hidden.Contains(e.Id)).Select(e => e with { Body = null }).ToArray(),
            Inbox = inbox,
            Members = t.Members.Select(m =>
            {
                var visibleResult = actor == null || actor == m.Id || adjacent!.Contains(m.Id) ? m.Result : null;
                if (compact && !hasActive && visibleResult is { Length: > 1500 })
                    visibleResult = TrimTextPreview(visibleResult, 1500);
                var liveState = m.Model == null || m.Effort == null ? _hub.FindLive(m.Id)?.State : null;
                return m with
                {
                    Project = actor == null ? m.Project : null,
                    ForkKey = null,
                    Identity = actor == null && !compact ? m.Identity : null,
                    Policy = m.Identity == null ? null : Issued(m),
                    PolicyCeiling = null,
                    PolicyPrefill = actor == null && !compact ? m.PolicyPrefill : null,
                    BoardSubscription = actor == null || actor == m.Id ? m.BoardSubscription : null,
                    Result = visibleResult,
                    Model = m.Model ?? liveState?.Model,
                    Effort = m.Effort ?? liveState?.ThinkingLevel,
                };
            }).ToArray()
        };
    }
}
