using Fumo;
using FuFuCode.Core.Hosting;
using Starry.Store;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static readonly JsonSerializerOptions ReviewJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private sealed record ProposalWork(string Team, WorkspaceBranch Workspace, SealedProposal Frozen, string? Actor,
        bool Reviewing, CancellationToken Token)
    {
        public StateProposal Proposal => Frozen.Proposal;
        public string Member => Proposal.MemberId;
        public TaskCompletionSource<TeamResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<(string Team, string Target), List<ProposalWork>> _lanes = [];
    internal int ProposalReturnLimit { get; set; } = 3;
    internal TimeSpan ProposalBatchWindow { get; set; } = TimeSpan.FromMilliseconds(40);
    internal TimeSpan ReservationTime { get; set; } = TimeSpan.FromMinutes(2);

    private Task<TeamResult> QueueProposalAsync(string teamId, WorkspaceBranch workspace, SealedProposal frozen,
        string? actor, bool reviewing, CancellationToken token)
    {
        var work = new ProposalWork(teamId, workspace, frozen, actor, reviewing, token);
        var key = (teamId, frozen.Proposal.TargetRef);
        lock (_gate)
        {
            if (!_lanes.TryGetValue(key, out var lane))
            {
                _lanes[key] = lane = [];
                _ = Task.Run(() => DrainProposalsAsync(key));
            }
            lane.Add(work);
            _changed.TrySetResult();
            _changed = Signal();
        }
        return work.Completion.Task;
    }

    private ProposalTrack? Reserved(TeamSnapshot team, string target) => team.Members
        .Where(m => m.TargetRef == target && !IsTerminated(m)).Select(m => _store.Track(team.Id, m.Id))
        .Where(t => t.ReservedUntil > DateTimeOffset.UtcNow).OrderBy(t => t.FirstOrder).FirstOrDefault();

    private async Task DrainProposalsAsync((string Team, string Target) key)
    {
        ProposalWork[] batch = [];
        try
        {
            // Gather concurrent explicit submissions. There is no polling or timer on a WIP member.
            await Task.Delay(ProposalBatchWindow, _shutdown.Token).ConfigureAwait(false);
            while (true)
            {
                Task? waiting = null;
                lock (_gate)
                {
                    _shutdown.Token.ThrowIfCancellationRequested();
                    var lane = _lanes[key];
                    foreach (var canceled in lane.Where(w => w.Token.IsCancellationRequested).ToArray())
                    {
                        lane.Remove(canceled);
                        canceled.Completion.TrySetCanceled(canceled.Token);
                    }
                    if (lane.Count == 0) { _lanes.Remove(key); return; }
                    var reserved = Reserved(Get(key.Team), key.Target);
                    batch = lane.Where(w => reserved == null || reserved.MemberId == w.Member)
                        .OrderBy(w => _store.Track(key.Team, w.Member).FirstOrder).ToArray();
                    if (batch.Length == 0)
                    {
                        var remaining = reserved!.ReservedUntil!.Value - DateTimeOffset.UtcNow;
                        if (remaining > TimeSpan.Zero)
                            waiting = _changed.Task.WaitAsync(remaining, _shutdown.Token);
                    }
                    else
                    {
                        if (batch.Any(w => w.Reviewing || w.Frozen.RequireApproval)) batch = [batch[0]];
                        foreach (var request in batch) lane.Remove(request);
                    }
                }
                if (waiting != null)
                {
                    try { await waiting.ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
                if (batch.Length != 0)
                {
                    try { await AdvanceAsync(batch).ConfigureAwait(false); }
                    catch (Exception error) { foreach (var w in batch) w.Completion.TrySetException(error); }
                }
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_lanes.Remove(key, out var lane)) foreach (var w in lane) w.Completion.TrySetException(error);
                foreach (var w in batch) w.Completion.TrySetException(error);
            }
        }
    }

    private async Task AdvanceAsync(ProposalWork[] batch, string? splitFrom = null)
    {
        var first = batch[0];
        var target = first.Proposal.TargetRef;
        var project = first.Workspace.Project;
        var store = project.Store;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token,
            batch.Length == 1 ? first.Token : CancellationToken.None);
        var ct = cancellation.Token;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var expected = store.Head(target);
            var result = await ProposalAdvance.InspectAsync(project, expected, batch.Select(w => w.Proposal).ToArray(), ct)
                .ConfigureAwait(false);
            var failedCheck = result.CheckEvidence != null && !ProposalAdvance.Passed(result.CheckEvidence);
            var approval = result.CheckEvidence == null || result.CheckInputsTouched.Count > 0 || first.Frozen.RequireApproval;
            if (batch.Length > 1 && (result.Conflicts.Count > 0 || failedCheck || result.BrokenCritical.Count > 0 || approval ||
                batch.Any(w => w.Token.IsCancellationRequested)))
            {
                var reason = failedCheck ? "合成后 check 失败" : "分项核对";
                var ids = string.Join("、", batch.Select(w => w.Proposal.ProposalId));
                lock (_gate) Save(Get(first.Team), "proposal_split", new(Key(), "host", first.Member, reason,
                    "passive", DateTimeOffset.UtcNow, Refs: [target, expected.Value, .. batch.Select(w => w.Proposal.ProposalId)]));
                var half = batch.Length / 2;
                foreach (var group in new[] { batch[..half], batch[half..] })
                {
                    try { await AdvanceAsync(group, $"{reason}，拆批定位 {ids}。 ").ConfigureAwait(false); }
                    catch (Exception error) { foreach (var w in group) w.Completion.TrySetException(error); }
                }
                return;
            }
            if (store.Head(target) != expected) continue;
            if (result.Conflicts.Count > 0 || failedCheck || result.BrokenCritical.Count > 0)
            {
                ReturnProposal(first, expected, result, splitFrom);
                return;
            }
            var next = new GenerationId(result.NewHeadGeneration!);
            TeamSnapshot latest;
            var recipients = new HashSet<string>();
            lock (_gate)
            {
                latest = Get(first.Team);
                foreach (var w in batch)
                {
                    w.Token.ThrowIfCancellationRequested();
                    var bound = Candidate(latest, w.Member, w.Actor, w.Reviewing);
                    if (bound.TargetRef != target || _store.Track(first.Team, w.Member).Pending?.Proposal.ProposalId != w.Proposal.ProposalId)
                        throw new InvalidOperationException("候选已经结案或工作区已改变。");
                    approval |= bound.Identity!.Permissions.RequirePublishCheck;
                }
                if (store.Head(target) != expected) continue;
                if (approval && !(first.Reviewing && first.Frozen.Expected == expected.Value))
                {
                    if (batch.Length > 1) throw new InvalidOperationException("核验策略已变化，请逐份重新提交。");
                    RequestApproval(first, latest, expected, result);
                    return;
                }
                if (result.CheckEvidence is { } evidence && (evidence.Before != store.GetStateId(next) || project.Slots.IsFlaky(evidence.Before)))
                    throw new InvalidOperationException("check 凭证不再有效。");
                var notice = new TeamNotice(first.Frozen.ApprovalId ?? first.Proposal.ProposalId, first.Actor ?? "human", first.Member,
                    $"候选推进 {expected.Value} → {next.Value}", first.Reviewing ? "verified" : "passive", DateTimeOffset.UtcNow,
                    Refs: [target, expected.Value, next.Value, .. batch.Select(w => w.Proposal.ProposalId)]);
                if (first.Reviewing) latest = Save(latest, "proposal_check", notice);
                latest = Save(latest, "advance_intent", notice);
                if (!store.TryUpdateRef(new(target), expected, next, ct)) continue;
                result = result with { Advanced = true };
                latest = RecordAdvance(latest, batch, expected, next, result, notice, recipients);
            }
            DeliverIdle(recipients);
            foreach (var w in batch)
            {
                var message = $"{splitFrom}已推进 {target}，版本 {next.Value}，StateId {result.NewStateId}。";
                if (result.BrokenExploratory.Count > 0) message += " 探索依据变化，仅作提示。";
                w.Completion.TrySetResult(new([View(Get(w.Team), w.Actor)], message));
            }
            return;
        }
    }

    private void RequestApproval(ProposalWork work, TeamSnapshot team, GenerationId expected, AdvanceOutcome outcome)
    {
        var p = work.Proposal;
        var member = Member(team, work.Member);
        var owner = team.Members.SingleOrDefault(m => ScopeRef(team.Id, m.Id) == p.TargetRef);
        var reviewer = owner?.Id ?? "human";
        var criteria = JsonSerializer.Serialize(new { team.DoneWhen, member.BatchDoneWhen, p.Summary }, ReviewJson);
        var reason = outcome.CheckEvidence == null ? "目标未配置 check" : "策略要求核验";
        if (outcome.CheckInputsTouched.Count != 0) reason = "修改或删除已有检查输入 " + string.Join("、", outcome.CheckInputsTouched);
        var message = $"{reason}。请核验成员 {work.Member} 的封存候选 {p.HeadGeneration}，目标 {expected.Value}。条件和摘要仅作文本 {criteria}。";
        var request = new TeamNotice(Key(), "host", reviewer, message, "proposal_check", DateTimeOffset.UtcNow,
            Refs: [p.TargetRef, expected.Value, p.HeadGeneration, work.Member]);
        var track = _store.Track(team.Id, work.Member) with
        {
            Pending = work.Frozen with { ApprovalId = request.Id, Expected = expected.Value }
        };
        var updated = Save(team with { Inbox = [.. team.Inbox.Where(n => ProposalCheckRefs(n)?[3] != work.Member), request] },
            "proposal_check_requested", request, tracks: [track]);
        work.Completion.TrySetResult(new([View(updated, work.Actor)], $"等待 {reviewer} 批准。{message}"));
    }
}
