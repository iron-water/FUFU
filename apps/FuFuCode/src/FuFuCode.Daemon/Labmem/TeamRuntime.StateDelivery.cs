using Fumo;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Starry.Store;
using System.Text.Json;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static TeamMember Reviewer(TeamSnapshot team, string id)
    {
        var member = Member(team, id);
        while (IsTerminated(member) && member.OperatorId is { } parent) member = Member(team, parent);
        return member;
    }

    private static string DescribePaths(SnapshotStore store, GenerationId from, GenerationId to, IEnumerable<string> paths)
    {
        List<string> lines = [];
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            var diff = store.DiffFile(from, to, path);
            if (diff.Status != FileDiffStatus.Ok || diff.Lines.Count == 0)
            {
                lines.Add($"{path}（{diff.Status}，{from.Value} → {to.Value}）");
                continue;
            }
            string Text(FileDiffChange change) => string.Join(" | ", diff.Lines.Where(l => l.Change == change)
                .Take(8).Select(l => $"{l.FromLine ?? l.ToLine} {Head(l.Text, 256)}"));
            lines.Add($"{path} 当时是 {JsonSerializer.Serialize(Text(FileDiffChange.Removed), ReviewJson)}，现在是 {JsonSerializer.Serialize(Text(FileDiffChange.Added), ReviewJson)}");
        }
        return string.Join("\n", lines);
    }

    private static string[] DescribeBasis(SnapshotStore store, GenerationId candidate, GenerationId target,
        IEnumerable<BasisSource> sources)
    {
        var conditions = sources.SelectMany(s => s.Observed.Select(o => (s.MemberId, Observation: o))).ToArray();
        if (conditions.Length == 0) return [];
        var common = store.FindMergeBase(candidate, target);
        var paths = conditions.Where(c => c.Observation.Kind is not (ObservationKind.Directory or ObservationKind.Query))
            .Select(c => c.Observation.Path);
        if (conditions.Any(c => c.Observation.Kind is ObservationKind.Directory or ObservationKind.Query))
            paths = paths.Concat(store.DiffLogicalDelta(common, target).Changes.Select(c => c.RelativePath));
        var reasons = conditions.Select(c =>
        {
            var o = c.Observation;
            return $"{o.Tier} {o.Kind} {o.Path}" + (o.StartLine == null ? "" : $":{o.StartLine}-{o.EndLine}") +
                (o.Query == null ? "" : " " + Head(o.Query, 400)) + $"（读取者 {c.MemberId}）";
        });
        return [.. reasons.Distinct(), DescribePaths(store, common, target, paths)];
    }

    // Consume only at a model boundary, or while idle. The member lease also serializes against a
    // concurrent edit. A failed acquisition or a live foreground command leaves the delivery queued.
    private string? ReceiveWorkspaceChanges(string memberId, KernelEventLog? log, bool idle = false)
    {
        if (_shutdown.IsCancellationRequested || _store.ForMember(memberId) is not { } team) return null;
        var member = Member(team, memberId);
        if (member.ForkKey == null || IsTerminated(member)) return null;
        var track = _store.Track(team.Id, memberId);
        if (track.Pending != null || idle && member.State == "running") return null;
        var pending = track.Deliveries;
        var queued = team.Inbox.Where(n => n.To == memberId && n.From == "host" &&
            n.Delivery is "state_update" or "unproposed").ToArray();
        if (pending.Length == 0 && (idle || queued.Length == 0)) return null;
        List<string> notes = [];
        if (!idle) notes.AddRange(queued.Select(n => n.Body));
        try
        {
            using var lease = pending.Length == 0 ? null : OpenFork(member, _shutdown.Token).Resume(member.ForkKey);
            if (lease != null && WorkspaceExecution.ForegroundActive(lease.Root)) return null;
            var observations = log == null ? [] : KernelEventLog.ActiveObservations(log.Read(track.Through));
            var applied = new List<string>();
            if (lease != null)
            {
                var store = lease.Project.Store;
                foreach (var delivery in pending)
                {
                    var before = new GenerationId(lease.Current);
                    var target = new GenerationId(delivery.Head);
                    var merged = ProposalAdvance.Compose(store, before, [target], _shutdown.Token);
                    if (merged.Head is not { } after)
                    {
                        notes.Add("合入冲突，保留当前状态。请处理双方内容：\n" +
                            DescribePaths(store, before, target, merged.Conflicts.Select(c => c.Path)));
                        continue;
                    }
                    var changed = ProposalAdvance.Changed(store, before, target,
                        [new(memberId, "live", observations)], _shutdown.Token);
                    var descriptions = DescribeBasis(store, before, target, changed.Critical.Concat(changed.Exploratory));
                    if (before != after) lease.SetCurrent(after.Value, _shutdown.Token);
                    if (delivery.FromTarget && lease.Base != target.Value) lease.MarkAccepted(target.Value);
                    if (before != after) notes.Add($"工作区已合入其他改动，状态 {before.Value} → {after.Value}。");
                    notes.AddRange(delivery.Notices);
                    notes.AddRange(descriptions);
                    applied.Add(after.Value);
                }
            }
            var text = string.Join("\n", notes.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            lock (_gate)
            {
                var current = Get(team.Id);
                var live = _store.Track(team.Id, memberId);
                if (live.Pending != null || live.Deliveries.Length < pending.Length) return null;
                var inbox = current.Inbox.Where(n => idle || !queued.Any(q => q.Id == n.Id)).ToList();
                if (idle && text.Length != 0)
                    inbox.Add(new(Key(), "host", memberId, text, "state_update", DateTimeOffset.UtcNow, Refs: [.. applied]));
                if (lease != null)
                {
                    var dirty = lease.Current != lease.Base && lease.Project.Store.GetStateId(new(lease.Current)) != lease.Project.Store.GetStateId(new(lease.Base));
                    var version = dirty ? lease.Current : null;
                    SetPin(lease.Project.Store, DraftRef(team.Id, memberId), version);
                    current = Replace(current, Member(current, memberId) with { HasUnproposedChanges = dirty });
                    live = live with { Unproposed = version, Deliveries = live.Deliveries.Skip(pending.Length).ToArray() };
                }
                Save(current with { Inbox = [.. inbox] }, "state_delivered",
                    new(Key(), "host", memberId, text, "passive", DateTimeOffset.UtcNow, Refs: [.. applied]), tracks: [live]);
            }
            return text.Length == 0 ? null : text;
        }
        catch (IOException error)
        {
            _services.Log.Write($"Deferred workspace delivery to {memberId}: {error.Message}");
            return null;
        }
    }

    private void DeliverIdle(IEnumerable<string> recipients)
    {
        foreach (var recipient in recipients.Distinct())
        {
            try
            {
                var chat = _hub.FindLive(recipient)?.Session.Chat as NativeCSharpChatSession;
                ReceiveWorkspaceChanges(recipient, chat?.KernelEvents as KernelEventLog, idle: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _services.Log.Write($"Workspace delivery remains queued for {recipient}: {ex.Message}");
            }
        }
    }
}
