using System.Text.Json;
using Fumo;
using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private sealed record ExplorationBatch(string Id, WorkspaceTrial Point, PersistentSessionManager.NativeFork Fork);

    private TeamMember PrepareExploration(TeamMember member, ExplorationBatch batch, CancellationToken ct)
    {
        var point = batch.Point;
        var workspace = OpenFork(member, ct);
        using var lease = workspace.Resume(Require(member.ForkKey));
        if (lease.Project.Store.GetStateId(new(point.Generation), ct).Value != point.StateId)
            throw new InvalidDataException("分身与发起者不在同一项目状态。");
        if (lease.Current != point.Generation) lease.SetCurrent(point.Generation, ct);
        if (lease.Base != point.Generation) lease.MarkAccepted(point.Generation);
        return member with
        {
            ExplorationId = batch.Id, ExplorationStart = point.Sequence, ExplorationTokens = point.Tokens,
            UsageThrough = point.Sequence, SettledThrough = point.Sequence
        };
    }

    internal async Task<WorkspaceTrialResult> TryWorkspaceAsync(string actor, WorkspaceTrial point, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (parent, pin) = await _hub.AcquireAsync(actor, ct).ConfigureAwait(false);
        using var hold = pin;
        var host = CollaborationHost(parent);
        if (!host.EffectiveAllowed.HasFlag(ToolEffect.Write) || parent.State.IsPlanMode ||
            _services.Manager.GetProjectTrustStatus(parent.Info.ProjectPath) is
                { RequiresDecision: true } or { Decision: ProjectTrustDecision.DoNotTrust })
            throw new UnauthorizedAccessException("只有受信任且获准写入的会话可探索工作区。");
        if (point.BatchId != null) return await InspectExplorationAsync(actor, point, ct).ConfigureAwait(false);
        var fork = PersistentSessionManager.SealTrajectory(parent.Session, point);
        // Take the tightest still-available budget. Summon rechecks policy and admission under the
        // same team scope lock as ordinary dispatch; the model cannot pick its own parent or role.
        var allowance = point.Tokens;
        void Limit(long remaining) => allowance = Math.Min(allowance ?? remaining, remaining);
        if (_services.Resources.TokenBudget is { } hostLimit) Limit(hostLimit - _services.Resources.TotalTokens);
        if (_store.ForMember(actor) is { TokenBudget: { } teamLimit } current)
            Limit(teamLimit - current.Bill.Tokens - TotalInFlightTokens(current));
        if (allowance is <= 0) throw new UnauthorizedAccessException("探索 token 预算已用尽。");
        if (ExplorationBudgetStop(actor) is { } stopped) throw new UnauthorizedAccessException(stopped);
        var batch = new ExplorationBatch(Key(), point with { Tokens = allowance }, fork);
        var tasks = point.Tasks.Select((prompt, i) => new TeamTask(prompt, $"try-{i + 1}", "rw")
            { ReportDelivery = "pull", IdleWake = false }).ToArray();
        var result = await SummonAsync(new("summon", Goal: "并行探索", Tasks: tasks), actor, ct,
            exploration: batch).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            id = batch.Id, sequence = point.Sequence, stateId = point.StateId, tokens = allowance,
            members = result.CreatedMemberIds,
            next = "用 workspace(action=try, id=批次) 查看结果，追加 winner=成员 ID 选取候选。"
        }), batch.Id);
    }

    private async Task<WorkspaceTrialResult> InspectExplorationAsync(string actor, WorkspaceTrial point, CancellationToken ct)
    {
        var id = Require(point.BatchId);
        var team = Resolve(null, actor);
        var members = team.Members.Where(m => m.OperatorId == actor && m.ExplorationId == id).ToArray();
        if (members.Length == 0 || CannotAct(Member(team, actor))) throw new UnauthorizedAccessException("没有属于当前会话的探索批次。");
        if (point.Winner == null)
        {
            var usage = WithLiveUsage(team);
            return new(JsonSerializer.Serialize(new
            {
                id, members = usage.Members.Where(m => m.ExplorationId == id).Select(m =>
                    new { m.Id, m.State, m.Tokens, m.UnknownTokenMessages, m.Result })
            }), id);
        }
        var winner = members.SingleOrDefault(m => m.Id == point.Winner)
            ?? throw new UnauthorizedAccessException("所选成员不属于本批次。");
        var entryId = "try-" + id;
        var winnerTag = "winner-" + winner.Id;
        var receipt = team.Board.SingleOrDefault(e => e.Id == entryId);
        if (receipt is null)
        {
            using var scope = await AcquireTeamScopeAsync("team:" + team.Id, ct).ConfigureAwait(false);
            using var transfers = await AcquireHandoffsAsync(members.Select(m => m.Id), ct).ConfigureAwait(false);
            var workspace = OpenFork(winner, ct);
            lock (_gate)
            {
                team = Get(team.Id);
                members = members.Select(m => Member(team, m.Id)).ToArray();
                if (members.Any(m => Unsettled(m) || m.State == "ended" || m.ExplorationId != id || m.OperatorId != actor ||
                    m.ForkKey == null || _batchViews.Contains((team.Id, m.ForkKey))) || Member(team, winner.Id).State != "idle")
                    throw new InvalidOperationException("请等待全部探索结束，并选择一个成功完成的成员。");
                var generations = new List<string>();
                var summaries = new List<string>();
                foreach (var member in members.OrderByDescending(m => m.Id == winner.Id))
                {
                    using var lease = workspace.Resume(Require(member.ForkKey));
                    if (WorkspaceExecution.ForegroundActive(lease.Root)) throw new InvalidOperationException("探索命令尚未收敛。");
                    var generation = lease.Current;
                    generations.Add(generation);
                    var label = member.Id == winner.Id ? "候选" : "未采用";
                    var text = member.Result ?? member.Goal;
                    summaries.Add($"{label} {member.Id} ({member.State}, {member.Tokens} tokens, {generation})\n" +
                        (text.Length > 2000 ? text[..2000] + "…" : text));
                }
                receipt = new(entryId, "host", DateTimeOffset.UtcNow, $"探索 {id} 的候选与未采用方案",
                    string.Join("\n\n", summaries), [.. generations], ["try", winnerTag]);
                // CommitBoardEntry pins each immutable generation before it journals the receipt.
                CommitBoardEntry(team, receipt);
            }
        }
        if (receipt.Author != "host" || receipt.Tags?.Contains(winnerTag) != true || receipt.Refs is not [var candidate, ..])
            throw new InvalidOperationException("该批次已选定其他候选。");
        // A retried selection after an interrupted tool call can read the pinned result without
        // reviving a retired member. The inherited prefix already belongs to the caller's basis.
        var child = _services.Manager.Metadata.GetSession(winner.Id);
        var journal = new KernelEventLog();
        journal.Bind(NativeSessionFactory.SessionFilePath(_services.Manager.Layout, child.ProjectId, winner.Id));
        var basis = KernelEventLog.ActiveObservations(journal.Read(winner.ExplorationStart ?? 0));
        foreach (var member in members.Where(m => m.State != "ended"))
            await RetireAsync(team.Id, member.Id, actor, ct).ConfigureAwait(false);
        return new($"已选取 {winner.Id}，其他方案的摘要和状态已钉固在事实板 {entryId}。", id, candidate, basis);
    }
}
