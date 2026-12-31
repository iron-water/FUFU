using Fumo;
using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.App.Abstractions;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

internal static class WorkspaceTrajectoryTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("trajectory");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var source = Path.Combine(project, "note.txt");
            File.WriteAllText(source, "original");
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            var manager = new PersistentSessionManager(layout);
            manager.SetProjectTrustDecision(project, ProjectTrustDecision.Trust);
            string sessionId, checkpoint;
            long through;
            await using (var session = await manager.CreateAsync(project))
            {
                sessionId = session.Session.Id;
                var chat = (NativeCSharpChatSession)session.Chat;
                var timeline = chat.WorkspaceTimeline!;
                var log = (KernelEventLog)chat.KernelEvents;
                await timeline.EnsureBaseline(default);
                checkpoint = log.CurrentCheckpoint!;
                var state = timeline.History.Project.Store.GetStateId(new(checkpoint));
                Observation read = new(ObservationKind.Query, ObservationTier.Critical, ".", checkpoint, "hit")
                    { Hits = [new("note.txt", 1)], Query = "original" };
                var basis = new PureToolResult("read", true, "original") { Observed = [read] };
                log.Append(new("message", Message: new(PureAgentRole.Assistant, "prefix", Usage: new(3, 2, 5))));
                log.Append(new("executed", Result: basis));
                through = log.Append(new("result", Result: basis)).Sequence;
                log.Append(new("message", Message: new(PureAgentRole.Assistant, "discard-this-view", Usage: new(2, 3, 5))));
                log.Append(new("result", Call: new("effect", "run_command", "{}"),
                    Result: new("effect", true, "done") { Observed = [Observation.WholeTree(checkpoint)] }, ExternalEffects: true));
                File.WriteAllText(source, "user-edits");
                var model = new RewindModel(through, async () =>
                {
                    var fork = await manager.ForkAsync(session, $"event:{through}");
                    await using var branch = fork.Session;
                    var child = (NativeCSharpChatSession)branch.Chat;
                    var history = child.WorkspaceTimeline!.History;
                    var childLog = (KernelEventLog)child.KernelEvents;
                    checks.Check(childLog.ReadFull().Any(e => e.Inherited && e.Message?.Content == "prefix") &&
                        childLog.CountBillableUsageAfter(0) == (0L, 0), "copied replies are neither billed nor counted as unknown usage");
                    checks.Check(branch.Project.Id == session.Project.Id && history.LogicalLeaseFactory != null &&
                        await history.CheckpointAsync(default) == checkpoint, "active parent forks at one exact cursor in the same project");
                    checks.Check(Directory.GetDirectories(project).Length == 0, "fork creates no physical project folder");
                });
                await chat.ReplaceModelClientAsync(model, "offline", null, false);
                await chat.SetExecutionModeAsync("full");
                var before = File.ReadAllBytes(session.Session.FilePath!);
                var end = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
                chat.Event += (_, e) => { if (e is SessionEvent.TurnSettled done) end.TrySetResult(done); };
                await chat.SendAsync("rewind-this-instruction");
                var outcome = await end.Task.WaitAsync(TimeSpan.FromSeconds(15));
                checks.Check(outcome.Outcome == SessionOutcome.Completed, "live rewind completed " + outcome);
                var journal = log.ReadFull();
                var cut = journal.SingleOrDefault(e => e.Rewind != null);
                checks.Check(cut?.Rewind is { Reason: "discard branch" } rewind && rewind.TargetSequence == through &&
                    rewind.StateId == state.Value && rewind.ExternalEffects.Any(x => x.Contains("effect")) &&
                    cut.Checkpoint == checkpoint && cut.Generation > journal[(int)through - 1].Generation,
                    "one generation records the cut, state, reason and irreversible effects: " +
                    string.Join(" ", journal.Where(e => e.Result is { Success: false }).Select(e => e.Result!.Content)));
                checks.Check(File.ReadAllBytes(session.Session.FilePath!).AsSpan().StartsWith(before), "rewind never edits the on-disk prefix");
                checks.Check(model.Requests[^1].Messages.All(m => m.Content != "discard-this-view" && m.Content != "rewind-this-instruction") &&
                    model.Requests[^1].Messages.Any(m => m.Role == PureAgentRole.Tool && m.Content.Contains("run_command")) &&
                    NativeHistoryGroups.Enumerate(model.Requests[^1].Messages).All(g => g.Complete),
                    "the next model request contains the rewind receipt and a complete tool group only");
                checks.Check(log.CountBillableUsageAfter(0).Tokens >= 5 && journal.Any(e => e.Message?.Content == "discard-this-view"),
                    "the audit trail and charges retain the abandoned messages");
                checks.Check(KernelEventLog.ActiveObservations(journal) is [{ Kind: ObservationKind.Query }, { Kind: ObservationKind.File }],
                    "active basis deduplicates deserialized query hits and drops abandoned observations");
                checks.Check(await timeline.History.CheckpointAsync(default) == checkpoint && File.ReadAllText(source) == "user-edits" &&
                    model.Requests[^1].Messages.Any(m => m.Role == PureAgentRole.Tool && m.Content.Contains("original")),
                    "ordinary chat switches to the logical Ref while the physical user tree stays put");
            }
            await using var reopened = await manager.ResumeAsync(sessionId);
            var resumed = (NativeCSharpChatSession)reopened.Chat;
            var replay = resumed.KernelEvents.ReadFull();
            checks.Check(await resumed.WorkspaceTimeline!.History.CheckpointAsync(default) == checkpoint &&
                replay.Any(e => e.Rewind?.TargetSequence == through) && KernelEventLog.ActiveObservations(replay) is [{ Kind: ObservationKind.Query }, { Kind: ObservationKind.File }] &&
                new ContextRenderer().Render(replay).All(m => m.Content != "discard-this-view"), "restart restores the logical Ref and replayable generation");
            var tool = resumed.WorkspaceTimeline!.Tools().Single(t => t.Descriptor.Name == "workspace");
            var rejected = await tool.Execute(new("bad", "workspace", """{"action":"rewind","sequence":9999999,"reason":"bad"}"""), default);
            checks.Check(!rejected.Success && resumed.KernelEvents.ReadFull().Count == replay.Count,
                "unowned cursors do not mutate files, generation or log");
            var sessionRef = resumed.WorkspaceTimeline.History.LogicalLeaseFactory!;
            manager.BindKernel = (record, _) => new(new("chat", record.Path) { CheckpointsMode = "off" });
            await using var disabled = await manager.ResumeAsync(sessionId);
            var active = (NativeCSharpChatSession)disabled.Chat;
            checks.Check(active.WorkspaceTimeline?.IsAvailable == false, "host can disable new checkpoints on a logical session");
            await active.ReplaceModelClientAsync(new LogicalEditModel(), "offline", null, false);
            await active.SetExecutionModeAsync("full");
            var done = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
            active.Event += (_, e) => { if (e is SessionEvent.TurnSettled finished) done.TrySetResult(finished); };
            await active.SendAsync("private write");
            var edited = await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var privateView = sessionRef();
            using var reader = new StreamReader(privateView.Project.Store.OpenRead(new(privateView.Current), "note.txt"));
            checks.Check(edited.Outcome == SessionOutcome.Completed && File.ReadAllText(source) == "user-edits" && reader.ReadToEnd() == "isolated-edit",
                "disabling checkpoints cannot redirect a logical write into the physical project: " +
                string.Join(" | ", active.KernelEvents.ReadFull(replay.Count).Where(e => e.Result != null).Select(e => e.Result!.Content)));
        }
        finally { TestTemp.Delete(root); }
    }

    private sealed class LogicalEditModel : IPureModelClient
    {
        private int calls;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken token = default) =>
            Task.FromResult(++calls switch
            {
                1 => PureModelResponse.FromToolCalls([new("private-write", "write_file",
                    """{"path":"note.txt","content":"isolated"}""")]),
                2 => PureModelResponse.FromToolCalls([new("private-edit", "edit_file",
                    """{"path":"note.txt","old_string":"isolated","new_string":"isolated-edit"}""")]),
                _ => PureModelResponse.FromText("done")
            });
    }

    private sealed class RewindModel(long sequence, Func<Task> whileRunning) : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = [];
        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken token = default)
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                await whileRunning();
                return PureModelResponse.FromToolCalls([new("rewind", "workspace",
                    JsonSerializer.Serialize(new { action = "rewind", sequence, reason = "discard branch" }))]);
            }
            return Requests.Count == 2 ? PureModelResponse.FromToolCalls([new("read-again", "read_file", """{"path":"note.txt"}""")])
                : PureModelResponse.FromText("done");
        }
    }
}
