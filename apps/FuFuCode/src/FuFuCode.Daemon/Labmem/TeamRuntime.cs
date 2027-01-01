using System.Collections.Concurrent;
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
    /// <summary>微秒级窗口钩子同步锁：仅覆盖 TeamHooks 会话切换与新团队最终落盘提交，绝不跨越 I/O 或会话创建。</summary>
    private readonly SemaphoreSlim _hookSync = new(1, 1);
    /// <summary>按团队或起源会话分片的结构变更锁：不同团队并发调集/策略/退役/停止完全互不阻塞。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _teamGates = new(StringComparer.Ordinal);
    private readonly AsyncLocal<TeamMember?> _creating = new();
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _changed = Signal();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TeamHooks Hooks { get; }

    private async Task<IDisposable> AcquireTeamScopeAsync(string scopeKey, CancellationToken ct)
    {
        var gate = _teamGates.GetOrAdd(scopeKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new SemaphoreLease(gate);
    }

    private sealed class SemaphoreLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    internal TeamSnapshot? FindTeamForMember(string sessionId) => _store.ForMember(sessionId);
    internal int TeamCount => _store.TeamCount;
    internal TeamCatalogEntry[] ListCatalog() => _store.ListCatalog();
    internal int EvictColdIdleTeams(TimeSpan maxIdle, int keepHot = 6) => _store.EvictColdIdle(maxIdle, keepHot);

    /// <summary>当团队根会话热切换主工作区后，同步其持久化的根成员项目路径，保证后续在目标项目调集新成员时工作区归属一致。</summary>
    internal void UpdateRootProject(string sessionId, string projectPath)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(projectPath)) return;
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || _store.ForMember(sessionId) is not { } team) return;
            var member = team.Members.FirstOrDefault(m => string.Equals(m.Id, sessionId, StringComparison.Ordinal));
            if (member is null || !IsRoot(member) || member.ForkKey is not null) return;
            if (PlatformFs.PathComparer.Equals(member.Project, projectPath)) return;
            Save(Replace(team, member with { Project = projectPath }), "workspace-switched");
        }
    }

    internal TeamRuntime(SessionHub hub, HostServices services)
    {
        _hub = hub;
        _services = services;
        _store = new(services.Manager.Layout.Root);
        Hooks = new(this, _hookSync);
        services.Teams = this;
        foreach (var catalog in _store.ListCatalog())
        {
            if (catalog.ActiveCount == 0 && !catalog.HasCanceledRoot) continue;
            if (_store.Get(catalog.Id) is not { } current) continue;
            if (current.Members.Any(m => m.State == "running"))
                current = Save(current with { Members = current.Members.Select(m => m.State == "running" ? m with { State = "suspended" } : m).ToArray() }, "suspended");
            // Older journals could leave the human-owned root conversation stuck in "canceled" after a turn interrupt or team stop.
            if (current.Members.Any(m => IsRoot(m) && m.State == "canceled"))
                Save(current with { Members = current.Members.Select(m => IsRoot(m) && m.State == "canceled"
                    ? m with { State = "idle", WaitingFor = null, WaitCall = null, WaitDeadline = null } : m).ToArray() }, "root-restored");
        }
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
    private static bool IsDescendantOf(TeamMember member, string ancestorId) =>
        member.Id != ancestorId &&
        (member.OperatorId == ancestorId || member.Identity?.OperatorChain.Contains(ancestorId) == true);
    private static string? NormalizeRelation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "subordinate" => null,
            "peer" => "peer",
            _ => throw new ArgumentException("relation 仅支持 subordinate 或 peer。"),
        };
    }
    private static string? NormalizeReportDelivery(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            FuFuCode.Core.TeamReportSettings.DeliveryPull => FuFuCode.Core.TeamReportSettings.DeliveryPull,
            FuFuCode.Core.TeamReportSettings.DeliveryPassive => FuFuCode.Core.TeamReportSettings.DeliveryPassive,
            FuFuCode.Core.TeamReportSettings.DeliveryFollowup => FuFuCode.Core.TeamReportSettings.DeliveryFollowup,
            _ => throw new ArgumentException("reportDelivery 仅支持 pull、passive 或 followup。"),
        };
    }
    private static bool IsIdlePassiveRecipient(TeamSnapshot team, TeamMember target, FuFuCode.Core.TeamReportSettings reports)
    {
        if (target.IdleWake.HasValue) return !target.IdleWake.Value;
        if (reports.EffectiveIdleRootSend != FuFuCode.Core.TeamReportSettings.IdleRootPassive) return false;
        return IsRoot(target) || target.IsPeer || team.Members.Any(m => m.OperatorId == target.Id && !IsTerminated(m));
    }
    // The root conversation belongs to the human and stays reusable across turn interrupts and team stops.
    // Non-root members in "failed" state stay recoverable (via send/steer/ask/human chat); only "ended"
    // and non-root "canceled" are permanently terminated.
    private static bool IsTerminated(TeamMember member) => member.State == "ended" || !IsRoot(member) && member.State == "canceled";
    private static bool CannotAct(TeamMember member) => IsTerminated(member);
    private static bool IsPassiveDelivery(string? delivery) => delivery is "passive" or "passive_in_turn";
    private FuFuCode.Core.TeamReportSettings CurrentReportSettings(string? sessionId = null)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) &&
            _hub.FindLive(sessionId)?.Session.Chat is FuFuCode.Core.Backend.NativeCSharpChatSession
            { Governance: FuFuCode.Core.Backend.PermissionCatalogService catalog })
        {
            return catalog.EffectiveTeamReports();
        }
        if (_hub.FocusedSessionId is { Length: > 0 } focused &&
            _hub.FindLive(focused)?.Session.Chat is FuFuCode.Core.Backend.NativeCSharpChatSession
            { Governance: FuFuCode.Core.Backend.PermissionCatalogService focusedCatalog })
        {
            return focusedCatalog.EffectiveTeamReports();
        }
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
    private TeamSnapshot Save(TeamSnapshot team, string kind, TeamNotice? notice = null, TeamNotice[]? intents = null,
        ProposalTrack[]? tracks = null, bool flushToDisk = true)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (kind is "summon" or "attach" or "detach" or "policy") team = WithPeerEdges(team);
        var edgeCount = team.Edges.Length;
        if (team.Edges.Any(e => e.Kind == "conflict")) team = team with { Edges = team.Edges.Where(e => e.Kind != "conflict").ToArray() };
        var saved = _store.Append(team.Id, kind, team with { Updated = DateTimeOffset.UtcNow }, notice, intents, tracks, flushToDisk);
        if (edgeCount != team.Edges.Length || kind is "connect" or "policy" or "canceled" or "root-stopped" ||
            kind == "intent" && notice?.Delivery is "ask" or "reply")
            ArmRoutesLocked(saved);
        NotifyJournalChanged(saved.Id);
        return saved;
    }

    private void NotifyJournalChanged(string? teamId = null, bool removed = false)
    {
        _changed.TrySetResult();
        _changed = Signal();
        NotifyJournalWatch(teamId, removed);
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
                var targets = team.Members.Where(m => m.OperatorId == ownerId && !IsTerminated(m) && (actor == null || !m.IsPeer)).Select(m => m.Id).ToArray();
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
            case "delete" when actor == null:
                if (command.MemberId != null || command.TeamId == null) throw new ArgumentException("delete 仅接受团队 ID，不支持按成员删除。");
                return await DeleteAsync(team.Id, token);
            case "propose": case "approve_proposal": case "export": return await ProposeOrExportAsync(team, command, actor, token);
            case "retire": return await RetireAsync(team.Id, Require(command.MemberId, "memberId"), actor, token);
            case "detach": return await DetachAsync(team.Id, Require(command.MemberId, "memberId"), actor, token);
            case "batch": return await BatchAsync(team, command, token);
        }
        List<TeamNotice>? boardWakes = null;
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
                boardWakes = TryBuildBoardWakesLocked(ref team, entry);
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
        if (boardWakes != null)
            foreach (var wake in boardWakes) Dispatch(team.Id, wake);
        return boardResult;
    }

    private static bool Allowed(TeamMember m, AgentGrants grant) => m.Identity?.MemberId == m.Id && m.Identity.Permissions.Grants.HasFlag(grant);
    private static bool Joins(TeamEdge e, string from, string to, DateTimeOffset now) =>
        (e.From == from && e.To == to || e.From == to && e.To == from) && (e.Expires == null || e.Expires > now);

    // 仅对显式 relation="peer" 成员物化 "peer" 边（与发起者及同起源其他 peer 互通），
    // 普通 subordinate 同级之间走 ReplyRouteUntil 的 AgentEdges.Peer 隐式路由，避免 N 个并行下属产生 O(N^2) 边表膨胀。
    internal static TeamSnapshot WithPeerEdges(TeamSnapshot team)
    {
        var explicitPeers = team.Members.Where(m => m.IsPeer && m.OperatorId != null && !IsTerminated(m) &&
            m.Identity?.MemberId == m.Id && m.Identity.TeamId == team.Id &&
            m.Identity.Permissions.Edges.HasFlag(AgentEdges.Peer)).ToArray();
        if (explicitPeers.Length == 0 && !team.Edges.Any(e => e.Kind == "peer")) return team;
        var membersById = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var edges = team.Edges.Where(e => e.Kind != "peer").ToList();
        foreach (var group in explicitPeers.GroupBy(m => m.OperatorId!))
        {
            var peers = group.ToArray();
            if (membersById.TryGetValue(group.Key, out var owner) && !IsTerminated(owner) &&
                owner.Identity?.Permissions.Edges.HasFlag(AgentEdges.Peer) == true)
            {
                foreach (var p in peers) edges.Add(new(owner.Id, p.Id, "peer"));
            }
            for (int i = 0; i < peers.Length; i++)
                for (int j = i + 1; j < peers.Length; j++) edges.Add(new(peers[i].Id, peers[j].Id, "peer"));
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

    private const int CompactMaxResultNotices = 12;

    private TeamSnapshot View(TeamSnapshot t, string? actor, bool compact = false)
    {
        t = WithLiveUsage(t);
        var now = DateTimeOffset.UtcNow;
        var adjacent = actor == null ? null : t.Edges.Where(e => (e.Expires == null || e.Expires > now) &&
            (e.From == actor || e.To == actor)).Select(e => e.From == actor ? e.To : e.From).ToHashSet(StringComparer.Ordinal);
        var hidden = t.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet();
        var filteredInbox = t.Inbox.Where(n => actor == null || n.To == actor || n.From == actor).ToList();
        if (compact)
        {
            // compact 视图保留全部非 result 通知（ask/approval/proposal_check/conflict/budget 等），
            // 仅保留最近 12 条历史 result 回执并截断正文，避免活跃大团队每帧搬运数百条历史结果。
            var resultSeen = 0;
            for (var i = filteredInbox.Count - 1; i >= 0; i--)
            {
                if (filteredInbox[i].Delivery != "result") continue;
                if (++resultSeen > CompactMaxResultNotices) filteredInbox.RemoveAt(i);
            }
        }
        var inbox = filteredInbox
            .Select(n => n.Delivery == "result" && n.Body.Length > 400 ? n with { Body = TrimTextPreview(n.Body, 400) } : n)
            .ToArray();
        return t with
        {
            Edges = t.Edges.Where(e => e.Expires == null || e.Expires > now).ToArray(),
            Board = t.Board.Where(e => !hidden.Contains(e.Id)).Select(e => e with { Body = null }).ToArray(),
            Inbox = inbox,
            Members = t.Members.Select(m =>
            {
                var visibleResult = actor == null || actor == m.Id || adjacent!.Contains(m.Id) || IsDescendantOf(m, actor) ? m.Result : null;
                // compact 模式下无论团队是否活跃一律截断 Result 预览；完整全文走 status / read_result。
                if (compact && visibleResult is { Length: > 1500 })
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

    /// <summary>轻量化 Alerts 订阅视图：只保留成员最小归属头与人工待办/告警收件，剥离 Result/Policy/Board/Edges。</summary>
    private static TeamSnapshot AlertCompactView(TeamSnapshot t)
    {
        var inbox = new List<TeamNotice>();
        var resultSeen = 0;
        for (var i = t.Inbox.Length - 1; i >= 0; i--)
        {
            var n = t.Inbox[i];
            if (!TeamPresentation.InInbox(n)) continue;
            if (n.Delivery == "result")
            {
                if (++resultSeen > 4) continue;
                if (n.Body.Length > 200) n = n with { Body = TrimTextPreview(n.Body, 200) };
            }
            inbox.Add(n);
        }
        inbox.Reverse();
        var members = new TeamMember[t.Members.Length];
        for (var i = 0; i < t.Members.Length; i++)
        {
            var m = t.Members[i];
            members[i] = new TeamMember(
                m.Id, m.Name, "", m.State, m.OperatorId, m.Workspace,
                WaitingFor: m.WaitingFor, Project: m.Project, WaitCall: m.WaitCall, IsScribe: m.IsScribe)
            {
                Relation = m.Relation,
            };
        }
        return new TeamSnapshot(t.Id, t.Goal, t.Updated, members, [], inbox.ToArray(), [], t.Bill,
            t.DoneWhen, t.Headless, t.KeepAlive)
        {
            TokenBudget = t.TokenBudget,
        };
    }

    /// <summary>冷态团队在 alerts 模式下无需回放 team.jsonl，直接由冷目录构造极薄成员归属壳（满足 SessionModelOnly 检查）。</summary>
    private static TeamSnapshot AlertStubFromCatalog(TeamCatalogEntry catalog)
    {
        var members = new TeamMember[catalog.MemberIds.Length];
        for (var i = 0; i < catalog.MemberIds.Length; i++)
            members[i] = new TeamMember(catalog.MemberIds[i], "", "", "idle", i == 0 ? null : catalog.MemberIds[0], "rw");
        return new TeamSnapshot(catalog.Id, catalog.Goal, catalog.Updated, members, [], [], [], catalog.Bill,
            catalog.DoneWhen, catalog.Headless, catalog.KeepAlive)
        {
            TokenBudget = catalog.TokenBudget,
        };
    }
    private static bool AcceptsIntroduction(TeamMember member)
    {
        bool Tool(string name) => (member.Tools == null || member.Tools.Contains(name)) && member.Excluded?.Contains(name) != true;
        return member.Identity?.Permissions is { } policy && policy.Edges.HasFlag(AgentEdges.Introduction) &&
            policy.Dispatch.AllowedEffects.HasFlag(ToolEffect.Session) && (Tool(CapabilityNames.Msg) || Tool(CapabilityNames.Team));
    }

}
