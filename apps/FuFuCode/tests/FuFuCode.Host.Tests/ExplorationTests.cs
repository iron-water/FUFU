using System.Text.Json;
using Fumo;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Host.Tests;

internal static class ExplorationTests
{
    public static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        var checks = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("workspace-trials");
        var hub = fixture.Runtime.Hub;
        var root = (await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"), token)).Id;
        async Task<(PureToolResult Result, WorkspaceTimeline Timeline, KernelEvent[] Entries)> Workspace(object args)
        {
            // A policy update can replace the live instance. Pin only this turn, then rebind.
            var (active, activeLease) = await hub.AcquireAsync(root, token);
            using var commandPin = activeLease;
            var chat = (NativeCSharpChatSession)active.Session.Chat;
            var events = (KernelEventLog)chat.KernelEvents;
            var previous = events.Count;
            fixture.Model.ToolCalls.Enqueue(("workspace", JsonSerializer.Serialize(args)));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "workspace action"), token);
            var expires = DateTime.UtcNow.AddSeconds(12);
            while (active.State.Busy || !events.Read(previous).Any(e => e.Kind == "settled"))
            {
                if (DateTime.UtcNow >= expires)
                    throw new TimeoutException("Model calls: " + fixture.Model.Requests.Count + ", root busy: " + active.State.Busy +
                        " events: " + string.Join(" | ", events.ReadFull(previous).TakeLast(20).Select(e => $"{e.Kind} {e.Detail} {e.Result?.Content}")) +
                        " members: " + string.Join(" | ", hub.Teams.List().SelectMany(t => t.Members).Select(m => $"{m.Id} {m.State} {m.Result}")));
                await Task.Delay(15, token);
            }
            var turn = events.ReadFull(previous);
            var result = turn.SingleOrDefault(e => e.Kind == "result" && e.Call?.Name == "workspace")?.Result
                ?? throw new InvalidDataException(string.Join(" | ", turn.Select(e => $"{e.Kind} {e.Detail} {e.Result?.Content}")));
            return (result, chat.WorkspaceTimeline!, [.. turn]);
        }
        var (spawn, _, events) = await Workspace(new { action = "try", tasks = new[] { "option A", "option B", "option C" }, tokens = 20000 });
        checks.Check(spawn.Success, "solo root starts a managed batch inside its own live turn " + spawn.Content);
        using var opened = JsonDocument.Parse(spawn.Content);
        var id = opened.RootElement.GetProperty("id").GetString()!;
        var teamId = hub.Teams.List().Single().Id;
        async Task<TeamSnapshot> Settled()
        {
            await client.TeamAsync(new("wait", teamId), token);
            while (hub.AnyBusy || hub.Teams.List().Single().Members.Any(m => m.ExplorationId != null &&
                m.State is "running" or "queued" or "starting" or "stopping")) await Task.Delay(15, token);
            return hub.Teams.List().Single();
        }
        var team = await Settled();
        var paths = team.Members.Where(m => m.ExplorationId == id).OrderBy(m => m.Name).ToArray();
        checks.Check(paths.Length == 3 && paths.All(m => m.OperatorId == root && m.Identity?.OperatorChain.Count == 1 &&
            m.State == "idle" && m.ExplorationStart > 0 && m.Tokens > 0 && m.ExplorationTokens == 20000),
            "three managed trial members use real admission, successful settlement and per-session billing " +
            string.Join("; ", paths.Select(m => $"{m.State}: {m.Result} {m.Tokens}")));
        var point = events.Single(e => e.Kind == "try-point");
        var roots = new List<string>();
        for (var i = 0; i < paths.Length; i++)
        {
            var member = paths[i];
            var binding = hub.Teams.WorkspaceBinding(member);
            using (var view = binding.LogicalLease!())
            {
                roots.Add(view.Root);
                checks.Check(view.Current == point.Checkpoint && view.Base == point.Checkpoint && !Path.Exists(view.Root),
                    $"trial {i} has a logical ref at the exact cursor");
            }
            var (branch, held) = await hub.AcquireAsync(member.Id, token);
            using (held)
            {
                var fork = (NativeCSharpChatSession)branch.Session.Chat;
                var child = (KernelEventLog)fork.KernelEvents;
                checks.Check(child.ReadFull().Any(e => e.Kind == "generation" && e.Detail == "fork" && e.Refs?.Single() == point.Sequence) &&
                    child.CountBillableUsageAfter(0) == (member.Tokens, 0) && member.UnknownTokenMessages == 0,
                    $"trial {i} inherited context without charges or invocations");
            }
            var write = await new ProductionToolDispatcher(binding.Directory!) { LogicalLeaseFactory = binding.LogicalLease }
                .DispatchAsync(new("write", "write_file", JsonSerializer.Serialize(new { path = "choice.txt", content = $"option-{i}" })), token);
            checks.Check(write.Success, "independent view " + write.Content);
        }
        var (rejected, original, _) = await Workspace(new { action = "try", id, winner = root });
        checks.Check(!rejected.Success && original.History.LogicalLeaseFactory == null && hub.Teams.List().Single().Board.Length == 0,
            "a foreign winner cannot move the source or create a selection receipt");
        var (selected, timeline, _) = await Workspace(new { action = "try", id, winner = paths[1].Id });
        checks.Check(selected.Success, "accept the middle candidate " + selected.Content);
        var result = await new ProductionToolDispatcher(timeline.History.Root) { Timeline = timeline }
            .DispatchAsync(new("inspect", "read_file", """{"path":"choice.txt"}"""), token);
        checks.Check(result.Success && result.Content.Contains("option-1") && !File.Exists(Path.Combine(fixture.ProjectDirectory, "choice.txt")),
            "only the winner is visible in the root's logical workspace " + result.Content);
        team = await Settled();
        var board = team.Board.Single(e => e.Id == "try-" + id);
        checks.Check(board.Refs?.Length == 3 && paths.All(m => board.Body?.Contains(m.Id) == true) && roots.All(p => !Path.Exists(p)) &&
            team.Members.Where(m => m.ExplorationId == id).All(m => m.State == "ended"),
            "retired siblings leave three pinned summaries with no member directories");
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { MaxConcurrency = 1 }), token);
        var (crowded, rebound, _) = await Workspace(new { action = "try", tasks = new[] { "too many A", "too many B" } });
        checks.Check(!ReferenceEquals(rebound, timeline) && rebound.History.LogicalLeaseFactory != null &&
            await rebound.History.CheckpointAsync(token) == selected.StateAfter,
            "policy rebind opens a new session instance on the selected logical Ref");
        await Settled();
        checks.Check(!crowded.Success && hub.Teams.List().Single().Members.Length == team.Members.Length,
            "host concurrency is checked before any new child or handoff");
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { MaxDepth = 0 }), token);
        var (deep, _, _) = await Workspace(new { action = "try", tasks = new[] { "too deep" } });
        await Settled();
        checks.Check(!deep.Success && hub.Teams.List().Single().Members.Length == team.Members.Length,
            "host depth ceiling rejects another generation");
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { MaxDepth = 1 }), token);
        var (quota, _, _) = await Workspace(new { action = "try", tasks = new[] { "budget cap" }, tokens = 1 });
        checks.Check(quota.Success, "a subsequent batch starts from the new logical head " + quota.Content);
        using var low = JsonDocument.Parse(quota.Content);
        team = await Settled();
        var capped = team.Members.Single(m => m.ExplorationId == low.RootElement.GetProperty("id").GetString());
        checks.Check(capped.Tokens >= 1 && hub.Teams.ExplorationBudgetStop(capped.Id)?.Contains("token") == true,
            $"the first billable response exhausts a tiny budget ({capped.State}, {capped.Tokens}/{capped.ExplorationTokens}, " +
            $"unknown {capped.UnknownTokenMessages}, {capped.Result}, {capped.ActiveTurnOrigin}, {hub.Teams.ExplorationBudgetStop(capped.Id)})");
        var before = fixture.Model.Requests.Count;
        try { await client.TeamAsync(new("send", teamId, capped.Id, Body: "no budget left"), token); }
        catch (Exception ex) when (ex.Message.Contains("token", StringComparison.OrdinalIgnoreCase)) { }
        await Settled();
        checks.Check(fixture.Model.Requests.Count == before, "a depleted trial cannot issue another model request");
        var bill = (await client.TeamAsync(new("bill", teamId), token)).Teams.Single().Bill;
        await client.TeamAsync(new("policy", teamId, root, Policy: new TeamPolicy { TokenBudget = bill.Tokens }), token);
        var (ceiling, _, _) = await Workspace(new { action = "try", tasks = new[] { "exhausted team" }, tokens = 99999 });
        checks.Check(!ceiling.Success && ceiling.Content.Contains("预算") && hub.Teams.List().Single().Members.Length == team.Members.Length,
            "a larger requested allowance cannot override an exhausted team budget");
    }
}
