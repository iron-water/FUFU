using FuFuCode.Core.Hosting;
using Starry.Store;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private void ReturnProposal(ProposalWork work, GenerationId expected, AdvanceOutcome outcome, string? split)
    {
        var p = work.Proposal;
        var store = work.Workspace.Project.Store;
        var candidate = new GenerationId(p.HeadGeneration);
        var review = outcome.BrokenCritical.Count != 0;
        var conflict = outcome.Conflicts.Count != 0;
        var message = split + (conflict ? "合入冲突，当前状态未改变。双方内容如下。\n" +
            DescribePaths(store, candidate, expected, outcome.Conflicts) : review ? "关键依据变化，已退回原成员复核。" :
            $"候选 {p.ProposalId} 的合成态 check 未通过，退出码 {outcome.CheckEvidence?.ExitCode}，状态 {outcome.NewStateId}。");
        var recipients = new HashSet<string>();
        lock (_gate)
        {
            var team = Get(work.Team);
            var track = _store.Track(team.Id, p.MemberId);
            var count = review || conflict ? track.Returns + 1 : 0;
            var updates = new Dictionary<string, ProposalTrack>();
            var notices = team.Inbox.Where(n => ProposalCheckRefs(n)?[3] != p.MemberId).ToList();
            track = track with
            {
                Pending = null, Returns = count, FirstOrder = count > 0 ? track.FirstOrder : 0,
                ReservedUntil = count >= ProposalReturnLimit ? DateTimeOffset.UtcNow + ReservationTime : null
            };
            if (review)
            {
                var sources = outcome.BrokenCritical.GroupBy(s => Reviewer(team, s.MemberId).Id).ToArray();
                track = track with { AwaitingReview = sources.Select(s => s.Key).Where(id => id != work.Member).ToArray() };
                updates[work.Member] = track;
                foreach (var group in sources)
                {
                    var id = group.Key;
                    var details = DescribeBasis(store, candidate, expected, group);
                    var note = $"关键依据变化，请复核后再次 propose（候选 {p.ProposalId}）。\n" + string.Join("\n", details);
                    var notice = new TeamNotice(Key(), "host", id, note, "basis_review", DateTimeOffset.UtcNow,
                        Refs: [p.TargetRef, expected.Value, p.HeadGeneration, work.Member, .. group.Select(s => s.ProposalId)]);
                    notices.Add(notice);
                    var update = updates.GetValueOrDefault(id) ?? _store.Track(team.Id, id);
                    var delivery = new StateDelivery(outcome.NewHeadGeneration!, false, [note], work.Member);
                    updates[id] = update with { Deliveries = [.. update.Deliveries, delivery] };
                    recipients.Add(id);
                    if (id == work.Member) message += "\n" + string.Join("\n", details);
                    else message += $" 等待 {id} 复核。";
                }
                if (!recipients.Contains(work.Member))
                {
                    updates[work.Member] = track with { Deliveries = [.. track.Deliveries, new(outcome.NewHeadGeneration!, false, [message])] };
                    recipients.Add(work.Member);
                }
            }
            else
            {
                updates[work.Member] = track;
                notices.Add(new(Key(), "host", work.Member, message, "state_update", DateTimeOffset.UtcNow,
                    Refs: [p.TargetRef, expected.Value, p.HeadGeneration]));
            }
            var bound = Member(team, work.Member);
            team = Replace(team, bound with { HasUnproposedChanges = true });
            Save(team with { Inbox = [.. notices] }, conflict ? "proposal_conflict" : review ? "proposal_returned" : "proposal_error",
                new(p.ProposalId, "host", work.Member, message, "passive", DateTimeOffset.UtcNow,
                    Refs: [p.TargetRef, expected.Value, p.HeadGeneration, .. outcome.Conflicts]), tracks: [.. updates.Values]);
        }
        DeliverIdle(recipients);
        work.Completion.TrySetResult(new([View(Get(work.Team), work.Actor)], message));
    }

    // One durable record per ref transition. Keep later work, including subordinate proposals
    // accepted while this scope's sealed proposal was in flight, for the next explicit submission.
    private TeamSnapshot RecordAdvance(TeamSnapshot team, ProposalWork[] batch, GenerationId expected, GenerationId next,
        AdvanceOutcome outcome, TeamNotice notice, HashSet<string> recipients)
    {
        var target = batch[0].Proposal.TargetRef;
        var store = batch[0].Workspace.Project.Store;
        var accepted = batch.Select(w => w.Member).ToHashSet(StringComparer.Ordinal);
        var updates = new Dictionary<string, ProposalTrack>();
        ProposalTrack Read(string id) => updates.GetValueOrDefault(id) ?? _store.Track(team.Id, id);
        void Deliver(string id, bool fromTarget, params string[] notes)
        {
            var track = Read(id);
            updates[id] = track with { Deliveries = [.. track.Deliveries, new(next.Value, fromTarget, notes)] };
            recipients.Add(id);
        }
        foreach (var w in batch)
        {
            var track = Read(w.Member);
            updates[w.Member] = track with
            {
                Pending = null, Through = w.Frozen.Through, Returns = 0, FirstOrder = 0, ReservedUntil = null,
                Included = track.Included.Where(c => !w.Frozen.Includes.Contains(c.ProposalId)).ToArray(),
                AwaitingReview = [], Unproposed = null,
                // A successful CAS subsumes previously queued heads of the same target.
                Deliveries = track.Deliveries.Where(d => !d.FromTarget || d.ReviewFor != null).ToArray()
            };
            Deliver(w.Member, true);
            team = Replace(team, Member(team, w.Member) with { HasUnproposedChanges = false });
        }
        foreach (var m in team.Members)
        {
            if (m.ForkKey == null || m.ExplorationId != null || IsTerminated(m)) continue;
            var prior = Read(m.Id);
            if (prior.AwaitingReview.Any(accepted.Contains))
                updates[m.Id] = prior with { AwaitingReview = prior.AwaitingReview.Where(id => !accepted.Contains(id)).ToArray() };
            if (ScopeRef(team.Id, m.Id) == target)
            {
                var parent = Read(m.Id);
                var added = batch.Select(w => new Contribution(w.Proposal.ProposalId, next.Value, w.Proposal.Basis));
                updates[m.Id] = parent with { Included = [.. parent.Included, .. added] };
                Deliver(m.Id, false, "下属已交付候选。请核对合入结果，自洽后再向上 propose。");
            }
            else if (m.TargetRef == target && !accepted.Contains(m.Id) && (m.State == "running" || !m.HasUnproposedChanges))
            {
                // Observation replay is performed again on receipt, after this member's tool batch
                // has finished, so reads that raced with our CAS cannot be missed.
                Deliver(m.Id, true);
            }
        }
        foreach (var group in outcome.BrokenExploratory.GroupBy(s => Reviewer(team, s.MemberId).Id))
        {
            var item = batch.First(w => w.Proposal.Basis.Any(b => b.ProposalId == group.First().ProposalId));
            var details = DescribeBasis(store, new(item.Proposal.HeadGeneration), expected, group);
            Deliver(group.Key, accepted.Contains(group.Key), ["探索依据变化，仅作提示。", .. details]);
        }
        bool Keep(TeamNotice n) => !((ProposalCheckRefs(n) is [_, _, _, var id] && accepted.Contains(id)) ||
            (n.Delivery is "basis_review" or "unproposed" && accepted.Contains(n.To)));
        return Save(team with { Inbox = team.Inbox.Where(Keep).ToArray() }, "advance", notice, tracks: [.. updates.Values]);
    }
}
