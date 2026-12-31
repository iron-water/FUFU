using Fumo.Kernel;
using System.Diagnostics;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static IEnumerable<TeamMember> ForkOwners(TeamSnapshot team) => team.Members.Where(m =>
        m.Identity is { } identity && identity.TeamId == team.Id && identity.MemberId == m.Id &&
        !string.IsNullOrWhiteSpace(m.ForkKey) && !string.IsNullOrWhiteSpace(m.Project));

    private void PinBoardRefs(TeamSnapshot team, BoardEntry entry)
    {
        if (entry.Refs is not { Length: > 0 } refs) return;
        try
        {
            // Nested generations live in the same object store. Pin once at its root, not once per view.
            foreach (var owner in ForkOwners(team).DistinctBy(m => m.Project))
            {
                var root = LabmemWorkspace.Open(_services.Manager.Layout.Root, owner.Project!, team.Id, _shutdown.Token, initialize: false);
                foreach (var id in refs.Distinct(StringComparer.Ordinal)) root.TryPinReference(entry.Id, id);
            }
        }
        catch { ReleaseBoardRefs(team, entry); throw; }
    }

    private void ReleaseBoardRefs(TeamSnapshot team, BoardEntry entry)
    {
        if (entry.Refs is not { Length: > 0 } refs) return;
        foreach (var owner in ForkOwners(team).DistinctBy(m => m.Project))
        {
            try
            {
                var workspace = OpenFork(owner, default);
                foreach (var id in refs.Distinct(StringComparer.Ordinal)) workspace.ReleaseReference(entry.Id, id);
            }
            catch (Exception error) { Trace.TraceWarning($"未能释放黑板引用 {entry.Id}：{error.Message}"); }
        }
    }

    private readonly Lock _workspaceQueue = new();
    private Task _workspaceCollection = Task.CompletedTask;
    private void EnqueueWorkspaceCleanup(Action work)
    {
        lock (_workspaceQueue)
        {
            var previous = _workspaceCollection;
            _workspaceCollection = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try { work(); }
                catch (Exception error) { Trace.TraceWarning("团队工作区回收延后：" + error.Message); }
            });
        }
    }
    private void DrainWorkspaceCollection()
    {
        Task pending;
        lock (_workspaceQueue) pending = _workspaceCollection;
        pending.GetAwaiter().GetResult();
    }
    private void TryDestroyFork(TeamMember member) => EnqueueWorkspaceCleanup(() => DestroyFork(member));
    private void DestroyFork(TeamMember member)
    {
        if (member.ForkKey == null) return;
        var workspace = OpenFork(member, default);
        using var fork = workspace.Resume(member.ForkKey!);
        fork.Destroy();
    }

    // A terminal turn is not a deletion: leave restartable member bindings and published versions intact.
    // Only explicit retirement may destroy member views, in dependency order, off the journal lock.
    private void QueueWorkspaceCollection(TeamSnapshot team, bool retire = false)
    {
        var owners = ForkOwners(team).ToArray();
        if (owners.Length == 0) return;
        EnqueueWorkspaceCleanup(() =>
        {
            var superseded = team.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in team.Board.Where(e => retire || superseded.Contains(e.Id))) ReleaseBoardRefs(team, entry);
            if (retire)
            {
                foreach (var member in owners.Where(m => m.State != "ended"))
                {
                    try { DestroyFork(member); }
                    catch (Exception error) { Trace.TraceWarning($"保留无法回收的工作区 {member.Id}：{error.Message}"); }
                }
            }
            foreach (var member in owners.DistinctBy(m => m.Project))
            {
                var root = LabmemWorkspace.Open(_services.Manager.Layout.Root, member.Project!, team.Id, initialize: false);
                if (retire)
                {
                    // All member, proposal and scope refs are namespaced by a host-generated team id.
                    // Never sweep another team, the project baseline or an independently pinned board entry.
                    var store = root.Project.Store;
                    foreach (var reference in store.ListBranches().Where(r => r.Error == null &&
                        (r.Name.StartsWith(StateRefs(team.Id), StringComparison.Ordinal) ||
                         r.Name.StartsWith(ScopeRef(team.Id, ""), StringComparison.Ordinal))))
                        store.TryUpdateRef(new(reference.Name), reference.Head, null);
                    root.RetireStorage();
                }
                else root.CollectGarbage();
            }
        });
    }

    private void QueueMemberForkCollection(string teamId, TeamMember[] retiredForks)
    {
        if (retiredForks.Length == 0) return;
        EnqueueWorkspaceCleanup(() =>
        {
            foreach (var member in retiredForks)
            {
                try { DestroyFork(member); }
                catch (Exception error) { Trace.TraceWarning($"保留无法回收的退役工作区 {member.Id}：{error.Message}"); }
            }
            foreach (var member in retiredForks.DistinctBy(m => m.Project))
            {
                try
                {
                    var root = LabmemWorkspace.Open(_services.Manager.Layout.Root, member.Project!, teamId, initialize: false);
                    root.CollectGarbage();
                }
                catch (Exception error) { Trace.TraceWarning($"退役成员工作区 GC 延后 {teamId}：{error.Message}"); }
            }
        });
    }

    private async Task<TeamResult> ExportAsync(TeamSnapshot team, TeamCommand command, string? actor, CancellationToken token)
    {
        if (actor != null) throw new UnauthorizedAccessException("导出和导出前补验必须由人类单独发起。");
        var memberId = command.MemberId;
        team = Get(team.Id);
        var owners = ForkOwners(team).Where(m => m.TargetRef?.StartsWith("team-", StringComparison.Ordinal) == true);
        var choices = (memberId == null ? owners.DistinctBy(m => m.Project) : owners.Where(m => m.Id == memberId)).Take(2).ToArray();
        if (choices.Length != 1) throw new InvalidOperationException("请指定目标为团队根引用的成员。");
        var member = choices[0];
        var workspace = OpenFork(member, token);
        var expected = workspace.Head;
        var intent = new TeamNotice(Key(), "human", member.Id, "导出已发布的团队分支", "passive", DateTimeOffset.UtcNow,
            Refs: [workspace.Branch, expected]);
        lock (_gate)
        {
            var current = Get(team.Id);
            var bound = Member(current, member.Id);
            if (bound.ForkKey != member.ForkKey || bound.Project != member.Project || bound.TargetRef != member.TargetRef)
                throw new InvalidOperationException("工作区已切换，请重新导出。");
            token.ThrowIfCancellationRequested();
            if (!command.CheckOnly) Save(current, "export_intent", intent);
        }
        if (command.CheckOnly)
        {
            var project = workspace.Project;
            var head = new Starry.Store.GenerationId(expected);
            if (project.ConfigurationAt(head).CheckExternal)
                throw new InvalidOperationException("依赖外部状态的 check 不能用作导出凭证。");
            var check = await project.CheckAsync(head, head, requireClean: true, token).ConfigureAwait(false);
            if (check.ExitCode != 0) throw new InvalidOperationException($"干净槽位 check 失败，退出码 {check.ExitCode}。");
            if (check.Before != check.After) throw new InvalidOperationException("check 改变了源码，不能用作导出凭证。");
            // Re-read through the same gate as export after slot return and any pending rechecks.
            var evidence = project.FindCheckEvidence(head, head, requireClean: true, token)
                ?? throw new InvalidOperationException("check 结果不稳定或缺少有效的 CleanSlot 通过记录。");
            if (workspace.Head != expected) throw new InvalidOperationException("团队分支已推进，请重新补验。");
            return new([View(Get(team.Id), actor)], $"干净槽位 check 通过，StateId 为 {evidence.Before.Value}，未写入 Git。");
        }
        string commit;
        try { commit = await workspace.ExportAsync(member.Project!, expected, token).ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (_gate) Save(Get(team.Id), "export_error", intent with { Body = error.GetType().Name });
            throw;
        }
        var notice = intent with { Body = $"已导出到本地 Git 提交 {commit}，未推送。", Time = DateTimeOffset.UtcNow,
            Refs = [workspace.Branch, expected, commit] };
        lock (_gate)
        {
            var updated = Save(Get(team.Id), "export", notice);
            // The durable Git binding and journal must both be committed first. Only this project's
            // displaced root heads are eligible; never destroy a view or unpin another owner here.
            EnqueueWorkspaceCleanup(() =>
            {
                workspace.ReleaseExportedPublications(expected);
                workspace.CollectGarbage();
            });
            return new([View(updated, actor)], notice.Body);
        }
    }
}
