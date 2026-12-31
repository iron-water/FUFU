using Fumo;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Starry.Store;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private WorkspaceBranch OpenFork(TeamMember member, CancellationToken token, bool initialize = false)
    {
        if (member.Identity is not { } identity || identity.MemberId != member.Id ||
            string.IsNullOrWhiteSpace(identity.TeamId) || string.IsNullOrWhiteSpace(member.ForkKey) ||
            string.IsNullOrWhiteSpace(member.Project) || !Path.IsPathFullyQualified(member.Project))
            throw new InvalidDataException("成员缺少宿主签发的工作区绑定。");
        return LabmemWorkspace.Open(_services.Manager.Layout.Root, member.Project, identity.TeamId, token, initialize);
    }

    private static string ScopeRef(string team, string owner) => $"scope-{team}/{owner}";
    private static string StateRefs(string team) => $"labmem-{team}/";
    private static string DraftRef(string team, string member) => StateRefs(team) + "draft/" + member;

    private TeamMember PrepareView(TeamSnapshot team, TeamMember member, TeamMember owner, CancellationToken token)
    {
        if (member.Identity?.TeamId != team.Id || member.ForkKey == null || member.OperatorId != owner.Id ||
            owner.Identity?.TeamId != team.Id || member.Project != owner.Project)
            throw new InvalidDataException("工作区与操作者的绑定不匹配。");
        var root = OpenFork(member, token, initialize: true);
        var store = root.Project.Store;
        var target = root.Branch;
        if (owner.ForkKey != null)
        {
            if (member.IsPeer || owner.Workspace != "rw") target = Require(owner.TargetRef);
            else
            {
                target = ScopeRef(team.Id, owner.Id);
                if (!store.TryHead(target, out _))
                {
                    using var parent = root.Resume(owner.ForkKey);
                    store.TryUpdateRef(new(target), null, new(parent.Current), token);
                }
            }
        }
        var initial = store.Head(target);
        using var view = root.ForkLogical(member.ForkKey, token);
        try
        {
            if (view.Current != initial.Value)
            {
                view.SetCurrent(initial.Value, token);
                view.MarkAccepted(initial.Value);
            }
            return member with { TargetRef = target };
        }
        catch { view.Destroy(); throw; }
    }

    internal (string? Directory, Func<WorkspaceBranch.Lease>? LogicalLease) WorkspaceBinding(TeamMember? member)
    {
        if (member?.ForkKey is not { } key) return (null, null);
        var workspace = OpenFork(member, _shutdown.Token);
        using var view = workspace.Resume(key);
        return (view.Root, () => { _shutdown.Token.ThrowIfCancellationRequested(); return workspace.Resume(key); });
    }

    internal string? WorkingDirectory(TeamMember? member) => WorkspaceBinding(member).Directory;

    private void Checkpoint(TeamMember member)
    {
        if (member.Workspace != "rw" || member.ForkKey == null || member.ExplorationId != null) return;
        var token = _shutdown.Token;
        var root = OpenFork(member, token);
        using var view = root.Resume(member.ForkKey);
        var generation = view.Checkpoint(token);
        RecordCheckpoint(member, Require(member.TargetRef), generation, root.Project.Store, view.Base);
    }

    private static string[]? ProposalCheckRefs(TeamNotice notice) => notice is
        { From: "host", Delivery: "proposal_check", Refs: { Length: 4 } refs } ? refs : null;

    private static void SetPin(SnapshotStore store, string name, string? generation)
    {
        GenerationId? old = store.TryHead(name, out var head) ? head : null;
        if (old?.Value == generation) return;
        if (!store.TryUpdateRef(new(name), old, generation == null ? null : new GenerationId(generation)))
            throw new IOException("候选引用已改变。请重试。");
    }

    private void RecordCheckpoint(TeamMember member, string target, string generation, SnapshotStore store, string basis)
    {
        var teamId = member.Identity!.TeamId!;
        var dirty = generation != basis && store.GetStateId(new(generation)) != store.GetStateId(new(basis));
        lock (_gate)
        {
            var team = Get(teamId);
            var track = _store.Track(teamId, member.Id);
            var draft = dirty && track.Pending == null ? generation : null;
            var remind = draft != null && track.Unproposed == null;
            SetPin(store, DraftRef(teamId, member.Id), draft);
            var bound = Member(team, member.Id);
            team = Replace(team, bound with { HasUnproposedChanges = draft != null });
            if (draft == null)
                team = team with { Inbox = team.Inbox.Where(n => n.To != member.Id || n.Delivery != "unproposed").ToArray() };
            if (remind)
            {
                var notice = new TeamNotice(Key(), "host", member.Id,
                    "你有未提交改动。完成自洽修改后用 team(action=\"propose\") 交付。当前版本已钉固。",
                    "unproposed", DateTimeOffset.UtcNow, Refs: [target, generation]);
                team = team with { Inbox = [.. team.Inbox, notice] };
            }
            Save(team, "checkpoint", new(Key(), "host", member.Id, "工作区检查点", "passive",
                DateTimeOffset.UtcNow, Refs: [target, generation]), tracks: [track with { Unproposed = draft }]);
        }
    }

    private async Task<(long Through, IReadOnlyList<Observation> Basis)> ReadBasisAsync(TeamMember member, long after,
        CancellationToken ct)
    {
        static (long, IReadOnlyList<Observation>) Collect(KernelEventLog log, long cursor)
        {
            var events = log.Read(cursor);
            return (events.LastOrDefault()?.Sequence ?? cursor, KernelEventLog.ActiveObservations(events));
        }
        if (IsExternalMember(member))
        {
            if (_externalSlots.TryGetValue(member.Id, out var slot)) return Collect(slot.Observations, after);
            var path = ExternalObservationPath(_services.Manager.Layout.Root, member.Identity!.TeamId!, member.Id);
            if (!File.Exists(path)) return (after, []);
            var log = new KernelEventLog();
            log.Bind(path);
            return Collect(log, after);
        }
        var (session, pin) = await _hub.AcquireAsync(member.Id, ct).ConfigureAwait(false);
        using (pin)
        {
            if (session.Session.Chat is not NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                throw new InvalidOperationException("成员缺少可重放的工具依据。");
            return Collect(log, after);
        }
    }

    private static TeamMember Candidate(TeamSnapshot team, string id, string? actor, bool reviewing)
    {
        var member = Member(team, id);
        if (member.ExplorationId != null)
            throw new UnauthorizedAccessException("探索成员必须由发起者通过 workspace try 选取，不能直接推进目标引用。");
        if (member.Workspace != "rw" || member.ForkKey == null || member.TargetRef == null ||
            member.Identity?.TeamId != team.Id || member.Identity.MemberId != member.Id || member.State == "ended")
            throw new UnauthorizedAccessException("只能交付当前团队签发的读写工作区。");
        if (actor != null)
        {
            var caller = Member(team, actor);
            if (CannotAct(caller) || !Allowed(caller, AgentGrants.Publish) ||
                (!reviewing && actor != id) || (reviewing && (actor == id || member.TargetRef != ScopeRef(team.Id, actor))))
                throw new UnauthorizedAccessException("成员只能提交自己的状态，或核验获授权的直属下属候选。");
        }
        return member;
    }

    private async Task<TeamResult> ProposeAsync(TeamSnapshot team, TeamCommand command, string? actor, CancellationToken ct)
    {
        var reviewing = command.Action == "approve_proposal";
        var id = Require(command.MemberId ?? (reviewing ? null : actor), "memberId");
        var member = Candidate(team, id, actor, reviewing);
        if (command.Ref != null && command.Ref != member.TargetRef)
            throw new UnauthorizedAccessException("不能跳过宿主签发的目标引用。");
        if (!reviewing && (command.VerifiedGeneration != null || command.Id != null))
            throw new UnauthorizedAccessException("propose 不能自证核验。");
        using var admission = await AcquireTeamScopeAsync("proposal:" + team.Id + ":" + id, ct).ConfigureAwait(false);
        var workspace = OpenFork(member, ct);
        var track = _store.Track(team.Id, id);
        SealedProposal sealedState;
        if (reviewing)
        {
            sealedState = track.Pending ?? throw new InvalidOperationException("没有在途候选。");
            var notice = team.Inbox.SingleOrDefault(n => n.Id == command.Id && ProposalCheckRefs(n)?[3] == id);
            if (notice == null || sealedState.ApprovalId != notice.Id || command.VerifiedGeneration != sealedState.Proposal.HeadGeneration ||
                notice.Refs![1] != sealedState.Expected || actor != null && notice.To != actor)
                throw new UnauthorizedAccessException("核验请求、版本或审批者不匹配。");
        }
        else if (track.Pending is { } pending)
        {
            // A retry after a restart resumes the sealed generation. Later edits remain separate WIP.
            if (pending.ApprovalId != null && workspace.Project.Store.Head(member.TargetRef!).Value == pending.Expected)
                throw new InvalidOperationException("候选已在等待核验，请使用 approve_proposal。");
            sealedState = pending;
        }
        else
        {
            if (track.AwaitingReview.Any(who => !IsTerminated(Member(team, who))))
                throw new InvalidOperationException("等待原成员复核并再次 propose：" + string.Join("、", track.AwaitingReview));
            if (track.Deliveries.Length > 0)
            {
                var note = ReceiveWorkspaceChanges(id, _hub.FindLive(id)?.Session.Chat is NativeCSharpChatSession chat
                    ? chat.KernelEvents as KernelEventLog : null);
                if (note != null) return new([View(Get(team.Id), actor)], note + "\n请核对后再 propose。");
                track = _store.Track(team.Id, id);
                if (track.Deliveries.Length > 0) throw new InvalidOperationException("正在等待前台命令结束后合入变化。");
            }
            var observations = await ReadBasisAsync(member, track.Through, ct).ConfigureAwait(false);
            using var lease = workspace.Resume(member.ForkKey!);
            if (WorkspaceExecution.ForegroundActive(lease.Root)) throw new InvalidOperationException("请在当前命令结束后提交。");
            var store = workspace.Project.Store;
            var generation = lease.Checkpoint(ct);
            var target = Require(member.TargetRef);
            var head = store.Head(target);
            var proposalId = Key();
            lock (_gate)
            {
                team = Get(team.Id);
                member = Candidate(team, id, actor, false);
                var latest = _store.Track(team.Id, id, out var sequence);
                if (latest != track || latest.Pending != null || _batchViews.Contains((team.Id, member.ForkKey!)))
                    throw new InvalidOperationException("成员状态已改变，请核对后重新提交。");
                var review = team.Inbox.Any(n => n.To == id && n.Delivery == "basis_review");
                if (latest.Included.Length == 0 && !review && store.GetStateId(new(generation)) == store.GetStateId(new(lease.Base)))
                    throw new InvalidOperationException("没有未提交的改动。");
                BasisSource[] basis = [new(id, proposalId, observations.Basis), .. latest.Included.SelectMany(c => c.Basis)];
                var proposal = new StateProposal(proposalId, id, target, generation, basis, latest.Returns, command.Summary);
                var common = store.FindMergeBase(new(generation), head, ct);
                sealedState = new(proposal, common.Value, observations.Through, latest.Included.Select(c => c.ProposalId).ToArray(),
                    member.Identity!.Permissions.RequirePublishCheck);
                var pins = StateRefs(team.Id) + "proposal/" + proposalId + "/";
                SetPin(store, pins + "head", generation);
                SetPin(store, pins + "base", common.Value);
                foreach (var version in basis.SelectMany(b => b.Observed).Select(o => o.Generation).Distinct()
                    .Where(g => g != generation && g != common.Value && Guid.TryParseExact(g, "N", out _)))
                    SetPin(store, pins + version, version);
                track = latest with { Pending = sealedState, Unproposed = null,
                    FirstOrder = latest.FirstOrder == 0 ? sequence + 1 : latest.FirstOrder };
                team = Replace(team, member with { HasUnproposedChanges = false });
                Save(team with { Inbox = team.Inbox.Where(n => n.To != id || n.Delivery != "unproposed").ToArray() },
                    "propose", new(proposalId, actor ?? "human", id, command.Summary ?? "提交候选", "passive",
                    DateTimeOffset.UtcNow, Refs: [target, common.Value, generation]), tracks: [track]);
                SetPin(store, DraftRef(team.Id, member.Id), null);
            }
        }
        return await QueueProposalAsync(team.Id, workspace, sealedState, actor, reviewing, ct).ConfigureAwait(false);
    }
}
