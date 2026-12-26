using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmemRecoveryTests
{
    public static async Task ReconcileAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        string id, child;
        long terminal;
        await using (var client = await fixture.ConnectAsync("journal-before-restart"))
        {
            var root = await fixture.CreateSessionAsync(client);
            var team = (await client.TeamAsync(new("summon", MemberId: root.Id, Goal: "once-only"))).Teams.Single();
            id = team.Id;
            var done = (await client.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
            var member = done.Members.Single(m => m.OperatorId == root.Id);
            child = member.Id;
            terminal = member.SettledThrough;
            check.Check(terminal > 0 && done.RunsWithoutWindow, "headless member recorded its kernel watermark");
            var (session, pin) = await fixture.Runtime.Hub.AcquireAsync(child, default);
            using (pin)
            {
                var events = ((NativeCSharpChatSession)session.Session.Chat).KernelEvents.Read();
                var stale = member with { SettledThrough = 0, State = "suspended" };
                SessionOutcome? Outcome(params KernelEvent[] tail) => TeamRuntime.RecoverableOutcome(id, stale, [.. events, .. tail], []);
                check.Equal(SessionOutcome.Completed, Outcome(), "the terminal belongs to this member");
                check.Check(TeamRuntime.RecoverableOutcome(id, member, events, []) == null, "already projected settlement is not new");
                check.Check(Outcome(new KernelEvent("turn-started") { Sequence = terminal + 1 }) == null, "new unfinished turn wins");
                var after = new KernelEvent("inbound") { Sequence = terminal + 1, Inbound = new("new", "host", "work") };
                check.Check(Outcome(after) == null, "unconsumed work prevents folding an old completion");
                check.Equal(SessionOutcome.Completed, Outcome(after with { Inbound = after.Inbound! with { Delivery = InboundDelivery.Passive } }),
                    "passive reminders cannot trigger a second turn");
                check.Check(TeamRuntime.RecoverableOutcome(id, stale, events,
                    [new("late", "host", child, "work", "wake", DateTimeOffset.UtcNow)]) == null, "undelivered intent wins over old completion");
            }
        }

        var requests = fixture.Model.StreamingRequests;
        // Crash just after the receiver finished, before either the receipt or the team result was appended.
        await fixture.RestartAsync(() =>
        {
            var path = Directory.GetFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
            var lines = File.ReadAllLines(path);
            var through = Array.FindIndex(lines, line => JsonSerializer.Deserialize<TeamEvent>(line) is
                { Kind: "summon", Intents: [{ Delivery: "wake" }] });
            check.Check(through >= 0, "found initial wake intent");
            File.WriteAllText(path, string.Join('\n', lines.Take(through + 1)) + "\n");
        });
        await using var reopened = await fixture.ConnectAsync("journal-recovered");
        var recovered = (await reopened.TeamAsync(new("wait", id, TimeoutSeconds: 15))).Teams.Single();
        var final = recovered.Members.Single(m => m.Id == child);
        check.Check(final.State == "idle" && final.SettledThrough == terminal && final.Result?.Contains("Hello world") == true,
            "reconcile from kernel without re-running");
        check.Equal(1, recovered.Inbox.Count(n => n.From == child && n.Delivery == "result"), "one completion report");
        check.Equal(requests, fixture.Model.StreamingRequests, "reconciliation did not call the provider");
    }

    public static async Task ReplyDuringCommandAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync(TimeSpan.FromMilliseconds(250));
        string id, root;
        await using (var first = await fixture.ConnectAsync("start-team"))
        {
            root = (await first.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"))).Id;
            id = (await first.TeamAsync(new("summon", MemberId: root, Goal: "bring up team"))).Teams.Single().Id;
            await first.TeamAsync(new("wait", id, TimeoutSeconds: 15));
        }
        await fixture.RestartAsync();
        await using var client = await fixture.ConnectAsync("nonblocking-reply");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var release = Path.Combine(fixture.ProjectDirectory, "finish.command");
        var command = OperatingSystem.IsWindows()
            ? new { command = "Set-Content started.command ready; while (!(Test-Path finish.command)) { Start-Sleep -Milliseconds 50 }; Write-Output finished", shell = "pwsh" }
            : new { command = "touch started.command; while [ ! -f finish.command ]; do sleep 0.05; done; echo finished", shell = "sh" };
        fixture.Model.ToolCalls.Enqueue(("msg", """{"action":"ask","memberId":"human","body":"live-question","blocking":false}"""));
        fixture.Model.ToolCalls.Enqueue(("run_command", JsonSerializer.Serialize(command)));
        try
        {
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "ask then continue working"));
            while (!File.Exists(Path.Combine(fixture.ProjectDirectory, "started.command"))) await Task.Delay(25, limit.Token);
            var session = fixture.Runtime.Hub.FindLive(root)!;
            var native = (NativeCSharpChatSession)session.Session.Chat;
            check.Check(native.TerminalFacts.Unknown.Count != 0 && session.State.Busy, "dispatched external command still owns the turn");
            var question = (await client.TeamAsync(new("status", id))).Teams.Single().Inbox.Single(n => n.Delivery == "ask");
            await client.TeamAsync(new("reply", id, Body: "continue-approved", InReplyTo: question.DeliveryId));
            while (!native.KernelEvents.Read().Any(e => e.Inbound?.Body == "continue-approved")) await Task.Delay(25, limit.Token);
            while (session.State.Busy || session.State.BackgroundCommands.Count == 0) await Task.Delay(25, limit.Token);
            await Task.Delay(600, limit.Token);
            check.Check(session.Busy && ReferenceEquals(session, fixture.Runtime.Hub.FindLive(root)), "live background worker prevents idle eviction");
            check.Check(fixture.Model.Requests.Any(r => r.Contains("continue-approved", StringComparison.Ordinal)), "reply reached the active model");
        }
        finally { File.WriteAllText(release, "done"); }
        while (fixture.Runtime.Hub.FindLive(root) != null) await Task.Delay(25, limit.Token);
        var (reloaded, lease) = await fixture.Runtime.Hub.AcquireAsync(root, default);
        using (lease)
        {
            var events = ((NativeCSharpChatSession)reloaded.Session.Chat).KernelEvents.Read();
            check.Equal(1, events.Count(e => e.Kind == "resumed" && e.Inbound?.Body == "continue-approved"), "answer committed once");
            check.Check(events.Any(e => e is { Kind: "resumed", Call.Name: "run_command", Result.Success: true }), "background result survives idle eviction");
        }
    }

    public static async Task WaitAfterTimedOutCommandAndStopAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = limit.Token;
        Task<TeamResult> Run(TeamCommand command) => fixture.Runtime.Hub.Teams.ExecuteAsync(command, null, token);
        TeamMember Current(string id) => fixture.Runtime.Hub.Teams.Binding(id)!;

        string root, child, teamId;
        await using (var setup = await fixture.ConnectAsync("setup-wait-recovery"))
        {
            root = (await setup.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"))).Id;
            var team = (await Run(new("summon", MemberId: root, Goal: "wait recovery",
                Tasks: [new("initial", "worker", "shared_ro")]))).Teams.Single();
            teamId = team.Id;
            child = team.Members.Single(m => m.OperatorId == root).Id;
            await Run(new("wait", teamId));
        }
        await fixture.RestartAsync(); // Root is now bound with full team capabilities.

        async Task<HubSession> WaitRootSuspendedAsync()
        {
            while (true)
            {
                if (Current(root) is { State: "suspended", WaitCall: not null } &&
                    fixture.Runtime.Hub.FindLive(root) is { State.Busy: false } live)
                    return live;
                await Task.Delay(20, token);
            }
        }

        // 1. Same-turn timed-out run_command (process exited cleanly) followed by team wait must NOT falsely fail wake-up.
        var hold1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold1.Task;
        try
        {
            await Run(new("send", teamId, child, Body: "slow worker 1"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            var slowCmd = OperatingSystem.IsWindows()
                ? new { command = "Start-Sleep -Seconds 15", shell = "pwsh", timeout_seconds = 1 }
                : new { command = "sleep 15", shell = "sh", timeout_seconds = 1 };
            fixture.Model.ToolCalls.Enqueue(("run_command", JsonSerializer.Serialize(slowCmd)));
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await using var client = await fixture.ConnectAsync("timeout-then-wait");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "run slow command then wait for worker"));
            var rootLive = await WaitRootSuspendedAsync();
            var rootNative = (NativeCSharpChatSession)rootLive.Session.Chat;
            check.Equal("team", rootLive.State.BlockedWaitingFor, "suspended team wait exposes BlockedWaitingFor=team");
            check.Check(rootLive.State.CanStop && rootLive.State.CanSend, "suspended team wait allows stop and human send (auto-backgrounds wait)");
            check.Check(rootNative.TerminalFacts.UnownedUnknown.Count == 0 && rootNative.TerminalFacts.ProcessesWithoutObservedExit.Count == 0,
                "timed-out command whose process exited has no unowned unknown effects");

            hold1.TrySetResult();
            await Run(new("wait", teamId, root));
            check.Check(Current(root) is { State: "idle", WaitCall: null } && !((KernelEventLog)rootNative.KernelEvents).IsBlocked,
                "team wait reply after an earlier timed-out command wakes root cleanly");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold1.TrySetResult();
        }

        // 2. Genuine unowned effects-unknown during team wait still blocks auto-wake, AND unblocks kernel suspension so session isn't bricked.
        var hold2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold2.Task;
        try
        {
            await Run(new("send", teamId, child, Body: "slow worker 2"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await using var client = await fixture.ConnectAsync("effects-unknown-unblock");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait before uncertain effect"));
            var rootLive = await WaitRootSuspendedAsync();
            var log = (KernelEventLog)((NativeCSharpChatSession)rootLive.Session.Chat).KernelEvents;
            log.Append(new("effects-unknown", Call: new("uncertain-call", "run_command", "{}"), ExternalEffects: true));
            hold2.TrySetResult();
            while (Current(root).State != "failed")
                await Task.Delay(20, token);
            while (log.IsBlocked || rootLive.State.BlockedWaitingFor != null)
                await Task.Delay(20, token);
            check.Check(!log.IsBlocked && rootLive.State.BlockedWaitingFor == null,
                "failed reply delivery clears kernel PendingSuspensions instead of bricking the session");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "continue after manual check"));
            while (rootLive.State.Busy || Current(root).State != "idle")
                await Task.Delay(20, token);
            check.Check(Current(root).State == "idle", "user can immediately send again after failed reply delivery");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold2.TrySetResult();
        }

        // 3. Legacy orphan brain-split (kernel still blocked on team wait while team.jsonl already failed with no WaitCall) self-heals on load.
        var hold3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold3.Task;
        try
        {
            await Run(new("send", teamId, child, Body: "slow worker 3"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await using var client = await fixture.ConnectAsync("seed-orphan");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait then simulate legacy orphan"));
            await WaitRootSuspendedAsync();
            var waitCallId = Current(root).WaitCall!;
            hold3.TrySetResult();
            await Run(new("wait", teamId, child));
            var failedSnapshot = fixture.Runtime.Hub.Teams.List().Single();
            // Simulate legacy brain-split on disk: kernel keeps suspended call_wait without resumed, while team.jsonl has root failed with no WaitCall.
            await fixture.RestartAsync(() =>
            {
                var sessionFile = Directory.GetFiles(Path.Combine(fixture.Layout.Root, "sessions"), $"{root}.jsonl", SearchOption.AllDirectories).Single();
                var kLines = File.ReadAllLines(sessionFile).Where(l => !l.Contains("\"Kind\":\"resumed\"", StringComparison.Ordinal) || !l.Contains(waitCallId, StringComparison.Ordinal)).ToArray();
                // Truncate kernel log right after the suspended team wait settled.
                var cut = Array.FindIndex(kLines, l => l.Contains(waitCallId, StringComparison.Ordinal) && l.Contains("\"Kind\":\"suspended\"", StringComparison.Ordinal));
                check.Check(cut > 0, "found suspended team wait in kernel log");
                var endCut = cut + 1;
                while (endCut < kLines.Length && !kLines[endCut].Contains("\"Kind\":\"settled\"", StringComparison.Ordinal)) endCut++;
                File.WriteAllLines(sessionFile, kLines.Take(endCut + 1));

                var teamFile = Directory.GetFiles(Path.Combine(fixture.Layout.Root, "teams"), "team.jsonl", SearchOption.AllDirectories).Single();
                var tLines = File.ReadAllLines(teamFile);
                var waitIdx = Array.FindLastIndex(tLines, l => l.Contains(waitCallId, StringComparison.Ordinal) && l.Contains("\"Kind\":\"wait\"", StringComparison.Ordinal));
                check.Check(waitIdx > 0, "found wait event in team.jsonl");
                var failedRoot = failedSnapshot.Members.Single(m => m.Id == root) with
                {
                    State = "failed",
                    Result = "存在未知外部效应，停止自动唤醒。",
                    WaitCall = null,
                    WaitingFor = null,
                    WaitDeadline = null
                };
                var lastSeq = JsonSerializer.Deserialize<TeamEvent>(tLines[^1])!.Seq;
                var failedEvent = new TeamEvent(1, lastSeq + 1, teamId, "failed", DateTimeOffset.UtcNow, null, null, false,
                    new TeamChanges<TeamMember>(failedSnapshot.Members.Length, new Dictionary<int, TeamMember> { [0] = failedRoot }),
                    null, null, null, null, false, null, null, null);
                File.AppendAllText(teamFile, JsonSerializer.Serialize(failedEvent) + "\n");
            });
            await using var reopened = await fixture.ConnectAsync("reopen-orphan");
            await reopened.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "hello after orphan self-heal"));
            var healed = fixture.Runtime.Hub.FindLive(root)!;
            while (healed.State.Busy || Current(root).State != "idle") await Task.Delay(20, token);
            check.Check(!((KernelEventLog)((NativeCSharpChatSession)healed.Session.Chat).KernelEvents).IsBlocked &&
                Current(root).State == "idle",
                "legacy orphaned team wait self-heals on load and accepts new user messages");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold3.TrySetResult();
        }

        // 4. User session.stop cancels root's active team wait without killing the running child.
        var hold4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold4.Task;
        try
        {
            await Run(new("send", teamId, child, Body: "slow worker 4"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await using var client = await fixture.ConnectAsync("stop-active-wait");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait then user stops wait"));
            var rootLive = await WaitRootSuspendedAsync();
            check.Equal("team", rootLive.State.BlockedWaitingFor, "active wait reports BlockedWaitingFor=team");
            check.Check(rootLive.State.CanStop, "active wait reports CanStop=true");

            await client.RequestAsync(HostProtocol.Ops.Stop, new HostSessionArgs(root));
            check.Check(rootLive.State.BlockedWaitingFor == null && !rootLive.State.CanStop && rootLive.State.CanSend,
                "session.stop clears BlockedWaitingFor and restores CanSend");
            check.Check(Current(root) is { State: "idle", WaitCall: null } && Current(child).State == "running",
                "session.stop cancels root's team wait without killing running child");
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "new prompt while child still works"));
            fixture.Model.Hold = null;
            hold4.TrySetResult();
            while (rootLive.State.Busy) await Task.Delay(20, token);
            await Run(new("wait", teamId, child));
            check.Equal("idle", Current(child).State, "child finished cleanly after root canceled wait");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold4.TrySetResult();
        }

        // 5. Force host restart while a KeepAlive=finish subordinate is actively running must NOT permanently cancel it;
        //    host-shutdown marks the interruption so restart auto-resumes the subordinate cleanly to idle!
        await Run(new("lifetime", teamId, Body: "finish"));
        var hold5 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.ResetFirstChunk();
        fixture.Model.Hold = hold5.Task;
        try
        {
            await Run(new("send", teamId, child, Body: "in-flight across force restart"));
            await fixture.Model.FirstChunkSent.Task.WaitAsync(token);
            // Release hold5 AFTER RestartAsync begins shutting down so the live turn exits via host shutdown.
            var releaseOnShutdown = Task.Run(async () =>
            {
                await Task.Delay(120, CancellationToken.None);
                fixture.Model.Hold = null;
                hold5.TrySetResult();
            });
            await fixture.RestartAsync();
            await releaseOnShutdown;
            // On the restarted KeepAlive=finish host, the subordinate must auto-resume (NOT become permanently canceled)!
            while (Current(child).State is "suspended" or "running")
                await Task.Delay(25, token);
            check.Equal("idle", Current(child).State,
                "force host restart auto-resumes running KeepAlive=finish subordinate instead of permanently canceling it");
        }
        finally
        {
            fixture.Model.Hold = null;
            hold5.TrySetResult();
        }

        // 6. Real HostLauncher.ConnectOrStartAsync boots detached FumoHost cleanly on Windows (CREATE_BREAKAWAY_FROM_JOB +
        //    bInheritHandles=false + quoted path containing spaces) and shuts down cleanly.
        var hostExe = Path.Combine(AppContext.BaseDirectory,
            HostProtocol.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (File.Exists(hostExe))
        {
            var detachedRoot = Fixture.NewRoot("detached host");
            var prevExtRoot = Environment.GetEnvironmentVariable(FuFuCode.Core.Extensions.ExtensionCatalog.RootVariable);
            Environment.SetEnvironmentVariable(FuFuCode.Core.Extensions.ExtensionCatalog.RootVariable, Path.Combine(detachedRoot, "no-extensions"));
            try
            {
                var spacedLayout = new FuFuCode.Core.AppDataLayout(Path.Combine(detachedRoot, "data with spaces"));
                await using var hostClient = await HostLauncher.ConnectOrStartAsync(
                    spacedLayout, "detached-launcher-test", hostExe, TimeSpan.FromSeconds(45), token);
                check.Check(hostClient.Welcome.Pid != Environment.ProcessId && hostClient.Welcome.DataRoot == spacedLayout.Root,
                    "detached HostLauncher starts real FumoHost with spaced data root cleanly");
                using var hostProc = System.Diagnostics.Process.GetProcessById(hostClient.Welcome.Pid);
                await hostClient.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs(), token);
                await hostProc.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token);
                check.Check(hostProc.HasExited && (!OperatingSystem.IsWindows() || hostProc.ExitCode == 0),
                    "detached FumoHost shuts down cleanly with exit code 0");
            }
            finally
            {
                Environment.SetEnvironmentVariable(FuFuCode.Core.Extensions.ExtensionCatalog.RootVariable, prevExtRoot);
                try { Directory.Delete(detachedRoot, recursive: true); } catch { }
            }
        }
    }

    public static async Task HumanPreemptQueueAndBackgroundWaitAsync()
    {
        var check = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        Task<TeamResult> Run(TeamCommand command) => fixture.Runtime.Hub.Teams.ExecuteAsync(command, null, token);
        TeamMember Current(string id) => fixture.Runtime.Hub.Teams.Binding(id)!;

        string root, child, teamId;
        await using (var setup = await fixture.ConnectAsync("setup-human-wait-control"))
        {
            root = (await setup.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"))).Id;
            var team = (await Run(new("summon", MemberId: root, Goal: "human wait control",
                Tasks: [new("initial", "worker", "shared_ro")]))).Teams.Single();
            teamId = team.Id;
            child = team.Members.Single(m => m.OperatorId == root).Id;
            await Run(new("wait", teamId));
        }
        await fixture.RestartAsync(); // Root is now bound with full team capabilities.

        async Task<HubSession> WaitRootSuspendedAsync()
        {
            while (true)
            {
                if (Current(root) is { State: "suspended", WaitCall: not null } &&
                    fixture.Runtime.Hub.FindLive(root) is { State.Busy: false, State.BlockedWaitingFor: "team" } live)
                    return live;
                await Task.Delay(20, token);
            }
        }

        await using var client = await fixture.ConnectAsync("human-wait-control");

        // 1. Direct human Send / Steer during active team(wait) auto-backgrounds the wait WITHOUT killing the child,
        //    runs the human prompt immediately, and child's later completion delivers cleanly without failing root.
        var started1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.HoldWhen = body =>
        {
            if (!body.Contains("long-running-child-1", StringComparison.Ordinal)) return null;
            started1.TrySetResult();
            return release1.Task;
        };
        try
        {
            await Run(new("send", teamId, child, Body: "long-running-child-1"));
            await started1.Task.WaitAsync(token);

            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait on child 1"));
            var rootLive = await WaitRootSuspendedAsync();
            check.Check(rootLive.State.CanSend && rootLive.State.CanStop && !rootLive.State.Busy,
                "active team wait keeps CanSend=true, CanStop=true, Busy=false");

            await client.RequestAsync(HostProtocol.Ops.Send,
                new HostSendArgs(root, "human-preempt-prompt-1", HostDelivery.Steer));
            while (!fixture.Model.Requests.Any(r => r.Contains("human-preempt-prompt-1", StringComparison.Ordinal)))
                await Task.Delay(20, token);
            while (rootLive.State.Busy || Current(root).State != "idle")
                await Task.Delay(20, token);

            check.Check(rootLive.State.BlockedWaitingFor == null && Current(root).WaitCall == null,
                "human steer during team wait clears wait and executes immediately");
            check.Equal("running", Current(child).State,
                "auto-backgrounding wait via human steer does NOT kill running subordinate");

            release1.TrySetResult();
            await Run(new("wait", teamId, child));
            await Task.Delay(150, token);
            check.Equal("idle", Current(child).State, "child 1 finished cleanly after wait moved to background");
            check.Check(Current(root).State is "idle" or "running",
                $"root did not fail when child 1 completed after backgrounding (state={Current(root).State})");
        }
        finally
        {
            fixture.Model.HoldWhen = null;
            release1.TrySetResult();
        }

        // 2. Human FollowUp during active team(wait) queues WITHOUT interrupting team(wait),
        //    and automatically runs right after child finishes and wakes root!
        var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.HoldWhen = body =>
        {
            if (!body.Contains("long-running-child-2", StringComparison.Ordinal)) return null;
            started2.TrySetResult();
            return release2.Task;
        };
        try
        {
            await Run(new("send", teamId, child, Body: "long-running-child-2"));
            await started2.Task.WaitAsync(token);

            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait on child 2"));
            var rootLive = await WaitRootSuspendedAsync();

            await client.RequestAsync(HostProtocol.Ops.Send,
                new HostSendArgs(root, "human-queued-after-wait-2", HostDelivery.FollowUp));
            check.Equal("team", rootLive.State.BlockedWaitingFor,
                "FollowUp during team wait keeps Blocking wait intact");
            check.Check(!rootLive.State.Busy && rootLive.State.CanSend,
                "FollowUp during team wait does not mark root Busy or disable CanSend");
            check.Equal(1, rootLive.State.Queue.Count, "FollowUp is recorded in root's Queue");
            check.Equal("human-queued-after-wait-2", rootLive.State.Queue[0].Text, "queued prompt text preserved");
            check.Equal("running", Current(child).State, "child 2 keeps running while prompt is queued");
            check.Check(!fixture.Model.Requests.Any(r => r.Contains("human-queued-after-wait-2", StringComparison.Ordinal)),
                "queued prompt waits until team wait completes");

            release2.TrySetResult();
            while (!fixture.Model.Requests.Any(r => r.Contains("human-queued-after-wait-2", StringComparison.Ordinal)))
                await Task.Delay(25, token);
            while (rootLive.State.Busy || rootLive.State.Queue.Count > 0 || Current(root).State != "idle")
                await Task.Delay(25, token);

            check.Equal("idle", Current(child).State, "child 2 settled to idle");
            check.Equal("idle", Current(root).State, "root settled to idle after auto-running queued FollowUp");
            check.Equal(0, rootLive.State.Queue.Count, "queued FollowUp drained cleanly after wake turn");
        }
        finally
        {
            fixture.Model.HoldWhen = null;
            release2.TrySetResult();
        }

        // 3. Explicit session.backgroundWait moves active team(wait) to background without killing child,
        //    and automatically starts an already-queued FollowUp prompt!
        var started3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.HoldWhen = body =>
        {
            if (!body.Contains("long-running-child-3", StringComparison.Ordinal)) return null;
            started3.TrySetResult();
            return release3.Task;
        };
        try
        {
            await Run(new("send", teamId, child, Body: "long-running-child-3"));
            await started3.Task.WaitAsync(token);

            fixture.Model.ToolCalls.Enqueue(("team", """{"action":"wait","timeoutSeconds":60}"""));
            await client.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(root, "wait on child 3"));
            var rootLive = await WaitRootSuspendedAsync();

            await client.RequestAsync(HostProtocol.Ops.Send,
                new HostSendArgs(root, "human-queued-then-bg-3", HostDelivery.FollowUp));
            check.Equal(1, rootLive.State.Queue.Count, "queued prompt sits ready before explicit backgroundWait");

            var bgNotice = (await client.RequestAsync<HostTextResult>(HostProtocol.Ops.BackgroundWait, new HostSessionArgs(root))).Text;
            check.Check(bgNotice.Contains("后台", StringComparison.Ordinal),
                $"session.backgroundWait reports backgrounding notice: {bgNotice}");

            while (!fixture.Model.Requests.Any(r => r.Contains("human-queued-then-bg-3", StringComparison.Ordinal)))
                await Task.Delay(25, token);
            while (rootLive.State.Busy || rootLive.State.Queue.Count > 0 || Current(root).State != "idle")
                await Task.Delay(25, token);

            check.Check(rootLive.State.BlockedWaitingFor == null && Current(root).WaitCall == null,
                "session.backgroundWait cleared BlockedWaitingFor and WaitCall");
            check.Equal("running", Current(child).State,
                "session.backgroundWait did NOT kill running child 3");

            release3.TrySetResult();
            await Run(new("wait", teamId, child));
            await Task.Delay(150, token);
            check.Equal("idle", Current(child).State, "child 3 completed cleanly after explicit backgroundWait");
            check.Check(Current(root).State is "idle" or "running",
                $"root remained healthy after child 3 completed (state={Current(root).State})");
        }
        finally
        {
            fixture.Model.HoldWhen = null;
            release3.TrySetResult();
        }
    }
}
