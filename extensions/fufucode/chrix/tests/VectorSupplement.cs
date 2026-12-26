// SPDX-License-Identifier: GPL-2.0-or-later
// Supplemental G4 provider-vector probes. Use --vector all or a comma-separated subset.
// Compiled into FuFuCode.Extensions.Chrix.Tests so it sees the same internals as Program.cs.
// Drives the real ChrixApi/GuestCommand/MachineKey code against a loopback fake Machine API
// peer (same framing as Program.cs) for vectors that Program.cs does not cover:
//   large-streams        large UTF-8 stdout+stderr split across chunk boundaries, exit 17
//   cancel-predispatch   cancellation after stream reservations, before exec.run
//   deadline-cancel      host deadline after exec.run submitted -> exec.cancel + timedOut receipt
//   caller-cancel        caller cancellation in flight -> exec.cancel, OperationCanceledException
//   unload-cancel        extension withdrawal cancels the leased SDK call and waits for guest exit
//   policy-recheck       revoke or tighten session permission before the guarded CPU update (Windows x64)
//   registry-reload      global/project Chrix and stock locks across package removal and reactivation
//   grant-policy         complete compute/SHM and port tuples checked by the host policy guard
//   replacement          machine.get returning a replaced instanceId -> bindingInvalid; -32005 conflict
using Fumo;
using Fumo.Extensions;
using Fumo.Kernel;
using Fumo.Security;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Chrix.Sdk;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;
using Fumo.Kernel.Services;
using FuFuCode.Extensions.Chrix;

internal static class VectorSupplement
{
    private static readonly MachineKey Machine = new("template", "10000000000000000000000000000001");

    private static readonly byte[] OutBytes = Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Repeat("流-A中🙂-B|", 120_000)));
    private static readonly byte[] ErrBytes = Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Repeat(" ошибка-中🙂-stderr ", 50_000)));

    private static void Trace(string message)
    {
        var path = Environment.GetEnvironmentVariable("CHRIX_VECTOR_TRACE");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, $"[{DateTime.UtcNow:HH:mm:ss.fff}] {message}\n"); } catch (IOException) { }
    }

    /// <summary>Entry point for the supplemental probes; args "all" or comma-separated names.
    /// Run with <c>--vector NAME</c>.</summary>
    internal static async Task<int> RunAsync(string probe)
    {
        string[] names = probe == "all"
            ? ["large-streams", "cancel-predispatch", "deadline-cancel", "caller-cancel", "unload-cancel",
               "policy-recheck", "registry-reload", "grant-policy", "replacement"]
            : probe.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (probe == "all" && !ChrixApi.Availability.Available)
        {
            Console.WriteLine("SUPPLEMENT policy-recheck: SKIP (requires Windows x64 stopped settings)");
            names = names.Where(name => name != "policy-recheck").ToArray();
        }
        int failures = 0;
        foreach (var name in names)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                switch (name)
                {
                    case "large-streams": await LargeStreamsAsync(); break;
                    case "cancel-predispatch": await CancelPreDispatchAsync(); break;
                    case "deadline-cancel": await DeadlineCancelAsync(); break;
                    case "caller-cancel": await CancelInFlightAsync(unload: false); break;
                    case "unload-cancel": await CancelInFlightAsync(unload: true); break;
                    case "policy-recheck": await PolicyRecheckAsync(); break;
                    case "registry-reload": await RegistryReloadAsync(); break;
                    case "grant-policy": await GrantPolicyAsync(); break;
                    case "replacement": await ReplacementAsync(); break;
                    default: throw new ArgumentException("unknown --vector option: " + name);
                }
                Console.WriteLine($"SUPPLEMENT {name}: PASS ({sw.ElapsedMilliseconds} ms)");
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                failures++;
                Console.Error.WriteLine($"SUPPLEMENT {name}: FAIL {e.Message}");
                Console.Error.WriteLine(e);
                Console.Error.Flush();
            }
        }
        Console.WriteLine($"SUPPLEMENT SUMMARY: {names.Length - failures} passed, {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    // ---- probes ---------------------------------------------------------------------------

    private static async Task LargeStreamsAsync()
    {
        var name = NewName();
        using var control = NewPipe(name, PipeDirection.InOut);
        using var stdout = NewPipe(name + "-so", PipeDirection.Out);
        using var stderr = NewPipe(name + "-se", PipeDirection.Out);
        var peer = ServeLarge(name, control, stdout, stderr);
        var output = new Buffer();
        bool guarded = false;
        await using var client = await MachineClient.ConnectAsync(name);
        ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
        using var deadline = new CancellationTokenSource(15_000);
        var receipt = await GuestCommand.RunAsync(client, Machine, ["/bin/sh", "-c", "exit 17"], "/work/tree", 15_000,
            Stopwatch.GetTimestamp(), () => guarded = true, output, CancellationToken.None, deadline.Token, deadline.Token,
            "task-1", token => GuestCommand.VerifyDirectoryAsync(client, Machine, "/work/tree", token))
            .WaitAsync(TimeSpan.FromSeconds(30));
        Check(guarded, "dispatch guard ran");
        Check(receipt.ExitCode == 17 && !receipt.TimedOut,
            $"exit 17 is a completed receipt (exit={receipt.ExitCode}, timedOut={receipt.TimedOut})");
        Check(receipt.ExecutionId.Length == 32, "executionId is the 32-hex local id");
        Check(output.Stdout.ToArray().AsSpan().SequenceEqual(OutBytes),
            $"stdout exact {OutBytes.Length} bytes incl. split UTF-8 (got {output.Stdout.Length})");
        Check(output.Stderr.ToArray().AsSpan().SequenceEqual(ErrBytes),
            $"stderr exact {ErrBytes.Length} bytes incl. split UTF-8 (got {output.Stderr.Length})");
        await peer;
    }

    private static async Task ServeLarge(string name, NamedPipeServerStream control, NamedPipeServerStream stdout,
        NamedPipeServerStream stderr)
    {
        await Handshake(control, ["guestFs", "workspaceProjection"]);
        await OpenDownload(control, stdout, "a", name + "-so");
        await OpenDownload(control, stderr, "b", name + "-se");
        await ExpectFsStat(control, "/work");
        await ExpectFsStat(control, "/work/tree");
        var run = await ReadFrame(control, CancellationToken.None);
        var call = ChrixApi.Get(run, "params");
        Check(ChrixApi.Text(run, "method") == "exec.run", "exec.run");
        Check(ChrixApi.Text(call, "name") == Machine.Name && ChrixApi.Text(call, "expectedId") == Machine.InstanceId,
            "exec.run pinned to expectedId");
        Check(!call.TryGetProperty("stdin", out _), "exec.run omits stdin for EOF");
        Check(ChrixApi.Text(call, "stdout") == "a" && ChrixApi.Text(call, "stderr") == "b", "distinct download stream ids");
        Check(ChrixApi.Text(call, "cwd") == "/work/tree", "guest cwd");
        Check(ChrixApi.Text(call, "taskId") == "task-1", "trusted task identity");
        Check(ChrixApi.List(call, "argv", 4).Select(x => x.GetString()).SequenceEqual(["/bin/sh", "-c", "exit 17"]),
            "argv untouched");
        Check(ChrixApi.Number(call, "timeoutMs") is > 0 and <= 15_000, "bounded timeoutMs");
        Check(ChrixApi.Hex(ChrixApi.Text(call, "executionId"), 32), "32-hex execution id");
        await WriteSplit(stdout, OutBytes);
        await WriteSplit(stderr, ErrBytes);
        stdout.Dispose();
        stderr.Dispose();
        await Reply(control, run, new { exit = 17 });
    }

    private static async Task CancelPreDispatchAsync()
    {
        var name = NewName();
        using var control = NewPipe(name, PipeDirection.InOut);
        using var stdout = NewPipe(name + "-so", PipeDirection.Out);
        using var stderr = NewPipe(name + "-se", PipeDirection.Out);
        var closed = new List<string>();
        async Task Peer()
        {
            await Handshake(control, ["guestFs", "workspaceProjection"]);
            await OpenDownload(control, stdout, "a", name + "-so");
            await OpenDownload(control, stderr, "b", name + "-se");
            for (int i = 0; i < 2; i++)
            {
                var request = await ReadFrame(control, CancellationToken.None);
                var p = ChrixApi.Get(request, "params");
                Check(ChrixApi.Text(request, "method") == "stream.close", "unused reservation closed");
                closed.Add(ChrixApi.Text(p, "streamId"));
                await Reply(control, request, new { closed = true });
            }
            await ExpectNoFurtherFramesAsync(control, 400, "after pre-dispatch cancel");
        }
        var peer = Peer();
        var output = new Buffer();
        bool guarded = false;
        await using var client = await MachineClient.ConnectAsync(name);
        using var caller = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await GuestCommand.RunAsync(client, Machine, ["/bin/sh", "-c", "exit 0"], "/work/tree", 10_000,
                Stopwatch.GetTimestamp(), () => guarded = true, output, caller.Token, CancellationToken.None, caller.Token,
                prepare: _ => { caller.Cancel(); return Task.CompletedTask; })
                .WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (OperationCanceledException) { cancelled = true; }
        await peer;
        Check(cancelled, "pre-dispatch cancellation surfaces as OperationCanceledException");
        Check(guarded, "host guard ran before the pre-send cancellation check");
        Check(closed.SequenceEqual(["a", "b"]), "closed both unused reservations: " + string.Join(',', closed));
        Check(output.Stdout.Length == 0 && output.Stderr.Length == 0, "no guest output for cancelled pre-dispatch");
    }

    private static async Task DeadlineCancelAsync()
    {
        var name = NewName();
        using var control = NewPipe(name, PipeDirection.InOut);
        using var stdout = NewPipe(name + "-so", PipeDirection.Out);
        using var stderr = NewPipe(name + "-se", PipeDirection.Out);
        string? runId = null, cancelId = null;
        int runs = 0, cancels = 0;
        async Task Peer()
        {
            await Handshake(control, ["guestFs", "workspaceProjection"]);
            await OpenDownload(control, stdout, "a", name + "-so");
            await OpenDownload(control, stderr, "b", name + "-se");
            await ExpectFsStat(control, "/work");
            await ExpectFsStat(control, "/work/tree");
            var run = await ReadFrame(control, CancellationToken.None);
            var call = ChrixApi.Get(run, "params");
            Check(ChrixApi.Text(run, "method") == "exec.run", "exec.run submitted");
            runs++;
            runId = ChrixApi.Text(call, "executionId");
            var cancel = await ReadFrame(control, CancellationToken.None);
            var cp = ChrixApi.Get(cancel, "params");
            Check(ChrixApi.Text(cancel, "method") == "exec.cancel", "exec.cancel after deadline");
            Check(ChrixApi.Text(cp, "name") == Machine.Name && ChrixApi.Text(cp, "expectedId") == Machine.InstanceId &&
                ChrixApi.Text(cp, "executionId") == runId, "cancel targets the exact execution and pinned instance");
            cancels++;
            cancelId = ChrixApi.Text(cp, "executionId");
            await Reply(control, cancel, new { cancelled = true });
            await Reply(control, run, new { exit = 143 });
            stdout.Dispose();
            stderr.Dispose();
            await ExpectNoFurtherFramesAsync(control, 400, "after deadline receipt");
        }
        var peer = Peer();
        await using var client = await MachineClient.ConnectAsync(name);
        using var deadline = new CancellationTokenSource(1200);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None, deadline.Token);
        var receipt = await GuestCommand.RunAsync(client, Machine, ["/bin/sh", "-c", "sleep 30"], "/work/tree", 1200,
            Stopwatch.GetTimestamp(), () => { }, new Buffer(), CancellationToken.None, deadline.Token, setup.Token,
            null, token => GuestCommand.VerifyDirectoryAsync(client, Machine, "/work/tree", token))
            .WaitAsync(TimeSpan.FromSeconds(30));
        await peer;
        Check(receipt.TimedOut && receipt.ExitCode == 143,
            $"deadline produced a timedOut receipt (exit={receipt.ExitCode}, timedOut={receipt.TimedOut})");
        Check(runs == 1 && cancels == 1 && cancelId == runId,
            $"one exec.run and one exec.cancel for the same execution (runs={runs}, cancels={cancels})");
    }

    private static async Task CancelInFlightAsync(bool unload)
    {
        using var package = unload ? new TestPackage() : null;
        await using var runtime = package?.Open();
        if (runtime != null) await package!.EnableAsync(runtime);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = NewName();
        using var control = NewPipe(name, PipeDirection.InOut);
        using var stdout = NewPipe(name + "-so", PipeDirection.Out);
        using var stderr = NewPipe(name + "-se", PipeDirection.Out);
        var runSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new Buffer(drained);
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Peer()
        {
            await Handshake(control, ["guestFs", "workspaceProjection"]);
            await OpenDownload(control, stdout, "a", name + "-so");
            await OpenDownload(control, stderr, "b", name + "-se");
            await ExpectFsStat(control, "/work");
            await ExpectFsStat(control, "/work/tree");
            var run = await ReadFrame(control, CancellationToken.None);
            var call = ChrixApi.Get(run, "params");
            Check(ChrixApi.Text(run, "method") == "exec.run", "exec.run submitted");
            var runId = ChrixApi.Text(call, "executionId");
            Check(ChrixApi.Hex(runId, 32) && ChrixApi.Text(call, "name") == Machine.Name &&
                ChrixApi.Text(call, "expectedId") == Machine.InstanceId, "run targets pinned instance");
            runSeen.TrySetResult();
            var cancel = await ReadFrame(control, limit.Token);
            var cp = ChrixApi.Get(cancel, "params");
            Check(ChrixApi.Text(cancel, "method") == "exec.cancel" && ChrixApi.Text(cp, "name") == Machine.Name &&
                ChrixApi.Text(cp, "expectedId") == Machine.InstanceId && ChrixApi.Text(cp, "executionId") == runId,
                "cancellation targets the exact execution");
            await Reply(control, cancel, new { cancelled = true });
            // Keep exit pending until the client drains output emitted during termination.
            await stdout.WriteAsync(new byte[] { 42 }, limit.Token);
            await allowExit.Task.WaitAsync(limit.Token);
            await Reply(control, run, new { exit = 143 });
            stdout.Dispose();
            stderr.Dispose();
            Check(await control.ReadAsync(new byte[1], limit.Token) == 0, "no extra run or cancel before disconnect");
        }
        var peer = Peer();
        using var caller = new CancellationTokenSource();
        await using (var client = await MachineClient.ConnectAsync(name, limit.Token))
        {
            // Use the actual selected provider's stopping token with the transport below the
            // Cloud Files boundary. WorkspaceExecutionRoutingTests covers the host dispatcher.
            Task<SessionCommandResult> Run(CancellationToken token) => GuestCommand.RunAsync(client, Machine,
                ["/bin/sh", "-c", "sleep 30"], "/work/tree", 30_000, Stopwatch.GetTimestamp(), () => { },
                output, token, CancellationToken.None, token, null,
                ct => GuestCommand.VerifyDirectoryAsync(client, Machine, "/work/tree", ct));
            var pending = runtime == null ? Run(caller.Token) :
                runtime.Services.CallSelectedAsync<ISessionSandboxExecutionService, SessionCommandResult>(
                    p => p.ProviderId == ChrixApi.Id, (provider, lease) =>
                    {
                        Check(provider is ChrixCommandProvider, "selected the real Chrix command provider");
                        return new(Run(lease));
                    }, caller.Token).AsTask();
            await runSeen.Task.WaitAsync(limit.Token);
            var stopping = runtime == null ? caller.CancelAsync() : runtime.SetEnabledAsync(ChrixApi.Id, false);
            try
            {
                await drained.Task.WaitAsync(limit.Token);
                Check(!pending.IsCompleted && output.Stdout.ToArray() is [42],
                    "command drained output and still waited for exit after cancellation");
                if (runtime != null)
                    Check(!caller.IsCancellationRequested && !stopping.IsCompleted &&
                        !runtime.Services.HasSingle<ISessionSandboxExecutionService>(p => p.ProviderId == ChrixApi.Id),
                        "unpublished extension waits for the leased command without caller cancellation");
            }
            finally { allowExit.TrySetResult(); }
            try { await pending.WaitAsync(limit.Token); throw new InvalidDataException("cancelled command returned success"); }
            catch (OperationCanceledException) when (!limit.IsCancellationRequested) { }
            await stopping.WaitAsync(limit.Token);
        }
        await peer.WaitAsync(limit.Token);
        if (unload) Console.WriteLine("  Unload observed one exec.run, one matching exec.cancel, drained stdout and confirmed exit 143");
    }

    // All extension state, lock layers and project data belong to this test only. The
    // package uses the shipped manifest and the same extension assembly as the test runner.
    private sealed class TestPackage : IDisposable
    {
        // The projection verifies each component with an ordinal comparison.
        // A service host can spell Windows\Temp differently from the actual path.
        // Use the isolated test output tree and keep the production check intact.
        private readonly DirectoryInfo root = Directory.CreateDirectory(
            Path.Combine(AppContext.BaseDirectory, $"chrix-vector-{Guid.NewGuid():N}"));
        internal string Data => Path.Combine(root.FullName, "data");
        internal string Project => Path.Combine(root.FullName, "project");
        private string Extensions => Path.Combine(root.FullName, "ext");
        internal string Package => Path.Combine(Extensions, ChrixApi.Id);
        internal string Removed => Path.Combine(root.FullName, "uninstalled");

        internal TestPackage()
        {
            Directory.CreateDirectory(Project);
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Package);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "manifest.json"), Path.Combine(Package, "manifest.json"));
            var assembly = typeof(ChrixExtension).Assembly.Location;
            File.Copy(assembly, Path.Combine(Package, Path.GetFileName(assembly)));
        }

        internal ExtensionRuntime Open() => new(new()
        {
            DataRoot = Data, Roots = [Extensions], WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>> { [ChrixApi.Id] = () => [new ChrixExtension()] }
        });

        internal async Task EnableAsync(ExtensionRuntime runtime)
        {
            await runtime.StartAsync(Project);
            await runtime.SetEnabledAsync(ChrixApi.Id, true);
            Check(runtime.Services.HasSingle<IExtensionPermissionHandler>(p => p is ChrixPermissions), "one live Chrix handler");
        }

        internal PermissionCatalogService Catalog(ExtensionRuntime runtime, Func<ExtensionPermissionTarget?> target,
            SessionLockTracker? tracker = null, AgentIdentity? agent = null) => new(
                new AppSettingsStore(new AppDataLayout(Data)), new SecurityPolicyStore(Data),
                new KernelHost(Project, Project) { Agent = agent ?? new AgentIdentity("root") }, Project,
                projectTrusted: () => true, locks: new PermissionLockStore(Data, Project), sessionLocks: tracker,
                extensionTarget: target, extensionDispatcher: new HandlerDispatch(runtime.Services));

        public void Dispose() => root.Delete(recursive: true);
    }

    private sealed class HandlerDispatch(KernelServices services) : IExtensionPermissionDispatcher
    {
        public bool IsAvailable(string id) => services.HasSingle<IExtensionPermissionHandler>(h => h.ExtensionId == id);
        public ValueTask<TResult> CallAsync<TResult>(string id,
            Func<IExtensionPermissionHandler, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct) =>
            services.CallSelectedAsync(h => h.ExtensionId == id, invoke, ct);
    }

    private static async Task PolicyRecheckAsync()
    {
        if (!ChrixApi.Availability.Available) throw new PlatformNotSupportedException("Windows x64 required");
        using var fixture = new TestPackage();
        await using var runtime = fixture.Open();
        await fixture.EnableAsync(runtime);
        const string cpu = ChrixPermissions.Cpus;
        var locks = new PermissionLockStore(fixture.Data, fixture.Project);
        Check(locks.SetHumanLocked(cpu, true).Success, "install CPU lock in isolated data root");
        var pipe = NewName();
        var view = CloudProjection.HostPath(Path.Combine(fixture.Project, "0123456789"));
        DirectoryStamp stamp;
        using (var pins = new CloudProjection.Pins()) stamp = CloudProjection.Reserve(pins, view);
        // Only a stopped settings root is attested. No live projection or guest is mounted.
        var journal = new WorkspaceJournal(Path.Combine(fixture.Data, "extensions", ChrixApi.Id));
        var planned = new OwnedView(view, pipe, Machine.Name, "/work/tree", Guid.NewGuid().ToString("N"), "planned");
        var child = planned with { Phase = "child", InstanceId = Machine.InstanceId };
        var mounting = child with { Phase = "mounting" };
        journal.Begin(planned);
        journal.Save(planned, child);
        journal.Save(child, mounting);
        journal.Save(mounting, mounting with { Phase = "projected",
            Projection = new(stamp, stamp with { Low = stamp.Low == 1 ? 2ul : 1ul }) });
        var target = new ExtensionPermissionTarget(ChrixApi.Id, "fixture", new(fixture.Project, null, null, null, view),
            Machine.InstanceId, ChrixApi.StoppedSettingsScope, child.Binding.Value);
        ExtensionPermissionTarget? current = target;
        var tracker = new SessionLockTracker(new KernelEventLog());
        var catalog = fixture.Catalog(runtime, () => current, tracker);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var revision = new string('a', 64);
        var prior = Environment.GetEnvironmentVariable("CHRIX_PIPE");
        Environment.SetEnvironmentVariable("CHRIX_PIPE", pipe, EnvironmentVariableTarget.Process);
        try
        {
            var subordinate = fixture.Catalog(runtime, () => current, agent: new AgentIdentity("child", "team") { OperatorChain = ["parent"] });
            Check(!(await subordinate.PrepareElevationAsync("child", cpu, "grant", "2", null, "fixture", "session", ct)).Supported,
                "subordinate cannot elevate through the operator ceiling");
            await Attempt("locked", grant: false);
            await Attempt("tightened", grant: true, () => tracker.AppendModelLock(cpu, PermissionLockState.Locked, null));
            await Attempt("revoked", grant: true, () => current = null);
            await Attempt("replaced", grant: true, () => current = target with { TargetId = new string('b', 32) });
            await Attempt("authorized", grant: true);
            Check(locks.IsLocked(cpu), "single-use grant preserved the persistent lock");
        }
        finally { Environment.SetEnvironmentVariable("CHRIX_PIPE", prior, EnvironmentVariableTarget.Process); }

        async Task Attempt(string id, bool grant, Action? interrupt = null)
        {
            current = target;
            bool accept = grant && interrupt == null;
            // Observe and plan each read two matching snapshots. Elevation adds its own
            // observation. Interrupt the last machine.get immediately before the host guard.
            int writes = 0;
            var peer = ServeSettings();
            try
            {
                if (grant)
                {
                    var request = await catalog.PrepareElevationAsync(id, cpu, "grant", "2", null, "fixture", "session", ct);
                    Check(request.Supported, "prepared " + id);
                    var outcome = await catalog.ApplyHumanElevationAsync(request, ElevationDecisionScope.Session, ct);
                    Check(outcome.Applied == accept, "unexpected grant outcome for " + id + ": " + outcome.Message);
                    Check(!(await catalog.ApplyHumanElevationAsync(request, ElevationDecisionScope.Session, ct)).Applied,
                        "cannot replay " + id);
                }
                else Check(!(await catalog.SetValueAsync(cpu, ChrixApi.Element(2), ct)).Success, "locked CPU denied");
                await peer.WaitAsync(ct);
            }
            catch
            {
                await deadline.CancelAsync();
                try { await peer; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                throw;
            }
            Check(writes == (accept ? 1 : 0), "unexpected configure count in " + id);
            Console.WriteLine($"  CPU {id}: configure={writes}");

            async Task ServeSettings()
            {
                var before = new { name = Machine.Name, instanceId = Machine.InstanceId, arch = "amd64", image = "fixture",
                    cpus = 1, ramMiB = 512, live = false, state = "stopped", revision };
                for (int step = 0; step < (grant ? 4 : 2); step++)
                {
                    using var server = NewPipe(pipe, PipeDirection.InOut);
                    await Handshake(server, ["guestFs", "workspaceProjection", "machineRevision"], ct);
                    bool commit = step == 3;
                    for (int get = 0; get < (commit ? 1 : 2); get++)
                    {
                        var read = await ReadFrame(server, ct);
                        var args = ChrixApi.Get(read, "params");
                        Check(ChrixApi.Text(read, "method") == "machine.get" && ChrixApi.Text(args, "name") == Machine.Name &&
                            ChrixApi.Text(args, "expectedId") == Machine.InstanceId, "pinned read in " + id);
                        if (commit) interrupt?.Invoke();
                        await Reply(server, read, before, ct);
                    }
                    if (commit && accept)
                    {
                        var write = await ReadFrame(server, ct);
                        var args = ChrixApi.Get(write, "params");
                        Check(ChrixApi.Text(write, "method") == "machine.configure" && args.EnumerateObject().Count() == 4 &&
                            ChrixApi.Text(args, "name") == Machine.Name && ChrixApi.Text(args, "expectedId") == Machine.InstanceId &&
                            ChrixApi.Text(args, "expectedRevision") == revision && ChrixApi.Number(args, "cpus") == 2,
                            "only the authorized instance, CPU count and revision may be submitted");
                        writes++;
                        await Reply(server, write, before with { cpus = 2, revision = new string('b', 64) }, ct);
                    }
                    Check(await server.ReadAsync(new byte[1], ct) == 0, "unexpected SDK mutation or replay in " + id);
                }
            }
        }
    }

    private static async Task RegistryReloadAsync()
    {
        using var fixture = new TestPackage();
        const string cpu = ChrixPermissions.Cpus;
        void CheckLocks()
        {
            var locks = new PermissionLockStore(fixture.Data, fixture.Project);
            var range = locks.Resolve(cpu);
            Check(!range.Allows(ChrixApi.Element(1)) && range.Allows(ChrixApi.Element(2)) &&
                range.Allows(ChrixApi.Element(4)) && !range.Allows(ChrixApi.Element(5)), "both Chrix bounds survived");
            Check(locks.IsLocked(CapabilityRegistry.SessionApproval) && locks.IsLocked(CapabilityRegistry.BrowserEnabled) &&
                locks.LoadError == null, "both stock locks survived");
        }
        static void Inert(ExtensionRuntime runtime) => Check(runtime.Services.All<IExtensionPermissionHandler>().Count == 0 &&
            runtime.Services.All<ISessionSandboxExecutionService>().Count == 0, "no live permission or execution handler");

        await using (var installed = fixture.Open())
        {
            await fixture.EnableAsync(installed);
            var locks = new PermissionLockStore(fixture.Data, fixture.Project);
            Check(locks.SetHuman(cpu, new(PermissionLockState.Bounded, ChrixApi.Element(new { minimum = 2 }))).Success &&
                locks.SetProject(cpu, new(PermissionLockState.Bounded, ChrixApi.Element(new { maximum = 4 }))).Success &&
                locks.SetHumanLocked(CapabilityRegistry.SessionApproval, true).Success &&
                locks.SetProjectLocked(CapabilityRegistry.BrowserEnabled, true).Success, "persist two lock layers");
            await installed.SetEnabledAsync(ChrixApi.Id, false);
            Inert(installed);
        }
        Directory.Move(fixture.Package, fixture.Removed);
        await using (var absent = fixture.Open())
        {
            await absent.StartAsync(fixture.Project);
            Check(absent.Catalog.Find(ChrixApi.Id) == null, "package absent after restart");
            Inert(absent);
            var catalog = fixture.Catalog(absent, () => new(ChrixApi.Id, "fixture",
                new(fixture.Project, null, null, null, fixture.Project), Machine.InstanceId, ChrixApi.StoppedSettingsScope,
                new ChrixBinding(Machine, "/work/tree").Value));
            Check(await catalog.FindEntryAsync(cpu) is { ValueStatus: "unavailable", Value: null } &&
                !(await catalog.SetValueAsync(cpu, ChrixApi.Element(3))).Success, "dormant CPU key cannot dispatch");
            CheckLocks();
        }
        Directory.Move(fixture.Removed, fixture.Package);
        await using var restored = fixture.Open();
        await fixture.EnableAsync(restored);
        CheckLocks();
        Console.WriteLine("  Fresh runtimes preserved global and project CPU bounds [2,4] and both stock locks through removal and reinstall");
    }

    private static async Task GrantPolicyAsync()
    {
        using var fixture = new TestPackage();
        await using var runtime = fixture.Open();
        await fixture.EnableAsync(runtime);
        var target = new ExtensionPermissionTarget(ChrixApi.Id, "fixture", new(fixture.Project, null, null, null, fixture.Project),
            Machine.InstanceId, "machine", new ChrixBinding(Machine, "/work/tree").Value);
        var catalog = fixture.Catalog(runtime, () => target);
        var locks = new PermissionLockStore(fixture.Data, fixture.Project);
        const string compute = "chrix.computeBridge", shm = "chrix.sharedMemory", ports = "chrix.ports";
        string[] refs = [new string('a', 32)];
        var port = new { protocol = "tcp", hostIp = "127.0.0.1", hostPort = 18080, guestPort = 80 };
        Check(locks.SetHumanLocked(shm, true).Success &&
            locks.SetProject(compute, new(PermissionLockState.Bounded, ChrixApi.Element(new { @enum = refs }))).Success &&
            locks.SetProject(ports, new(PermissionLockState.Bounded, ChrixApi.Element(new { @enum = new[] { port } }))).Success &&
            locks.Resolve(compute).Allows(ChrixApi.Element(refs)), "allow compute reference but deny shared memory");
        void Denied(Dictionary<string, JsonElement> effects, string key)
        {
            try { catalog.AuthorizeExtensionMutation(target, effects)(); }
            catch (UnauthorizedAccessException ex) when (ex.Message.Contains(key, StringComparison.Ordinal)) { return; }
            throw new InvalidDataException("missing lock refusal for " + key);
        }
        // The host sees the complete candidate. Resolving the dependency and choosing a
        // conflict default belong to the daemon, outside this policy-boundary test.
        Denied(new() { [compute] = ChrixApi.Element(refs), [shm] = ChrixApi.Element(new[] { new string('b', 32) }) }, shm);
        catalog.AuthorizeExtensionMutation(target, new Dictionary<string, JsonElement>
            { [ports] = ChrixApi.Element(new[] { port }) })();
        Denied(new() { [ports] = ChrixApi.Element(new[] { port with { hostPort = 18081 } }) }, ports);
        try
        {
            catalog.AuthorizeExtensionMutation(target, new Dictionary<string, JsonElement>
                { [ports] = ChrixApi.Element(new[] { port with { hostPort = 0 } }) });
            throw new InvalidDataException("automatic port selection passed schema validation");
        }
        catch (ArgumentException ex) when (ex.Message.Contains(ports, StringComparison.Ordinal)) { }
        Console.WriteLine("  Host rejected the compute + SHM candidate, accepted port 18080, denied 18081 and rejected port 0 at validation");
    }

    private static async Task ReplacementAsync()
    {
        // 1) Same name, different instanceId -> bindingInvalid before any guarded call.
        {
            var name = NewName();
            using var control = NewPipe(name, PipeDirection.InOut);
            async Task Peer()
            {
                await Handshake(control, []);
                var get = await ReadFrame(control, CancellationToken.None);
                var p = ChrixApi.Get(get, "params");
                Check(ChrixApi.Text(get, "method") == "machine.get" && ChrixApi.Text(p, "name") == Machine.Name &&
                    ChrixApi.Text(p, "expectedId") == Machine.InstanceId, "machine.get carries expectedId");
                await Reply(control, get, new
                {
                    name = Machine.Name,
                    instanceId = "00000000000000000000000000000002",
                    arch = "amd64",
                    image = "default",
                    cpus = 1,
                    ramMiB = 512,
                    live = false,
                    state = "stopped",
                });
                await ExpectNoFurtherFramesAsync(control, 400, "after replaced-instance refusal");
            }
            var peer = Peer();
            await using var client = await MachineClient.ConnectAsync(name);
            SessionExecutionException? refused = null;
            try { _ = await Machine.ReadAsync(client, CancellationToken.None); }
            catch (SessionExecutionException e) { refused = e; }
            await peer;
            Check(refused is { Reason: "bindingInvalid" } && refused.Message.Contains("machine registration changed", StringComparison.Ordinal),
                "replaced instance refused as bindingInvalid: " + refused);
            Check(Machine.Args(("executionId", "x")).TryGetValue("expectedId", out var expected) &&
                (string)expected == Machine.InstanceId, "guarded args pin the original instanceId");
        }
        // 2) Daemon conflict (-32005) propagates once; no adoption, no retry.
        {
            var name = NewName();
            using var control = NewPipe(name, PipeDirection.InOut);
            int gets = 0;
            async Task Peer()
            {
                await Handshake(control, []);
                var get = await ReadFrame(control, CancellationToken.None);
                gets++;
                await RpcError(control, get, -32005, "instance mismatch");
                await ExpectNoFurtherFramesAsync(control, 400, "after -32005 conflict");
            }
            var peer = Peer();
            await using var client = await MachineClient.ConnectAsync(name);
            ChrixRpcException? conflict = null;
            try { _ = await Machine.ReadAsync(client, CancellationToken.None); }
            catch (ChrixRpcException e) { conflict = e; }
            await peer;
            Check(conflict is { Code: -32005 } && gets == 1, "conflict -32005 propagates without retry: " + conflict?.Code);
        }
        // 3) Positive control: matching instance with a negotiated revision parses.
        {
            var name = NewName();
            using var control = NewPipe(name, PipeDirection.InOut);
            async Task Peer()
            {
                await Handshake(control, ["machineRevision"]);
                var get = await ReadFrame(control, CancellationToken.None);
                await Reply(control, get, new
                {
                    name = Machine.Name,
                    instanceId = Machine.InstanceId,
                    arch = "amd64",
                    image = "default",
                    cpus = 1,
                    ramMiB = 512,
                    live = false,
                    state = "stopped",
                    revision = new string('a', 64),
                });
            }
            var peer = Peer();
            await using var client = await MachineClient.ConnectAsync(name);
            var state = await Machine.ReadAsync(client, CancellationToken.None);
            await peer;
            Check(state.Key == Machine && state.State == "stopped" && state.Revision == new string('a', 64),
                "matching instance with revision parses");
        }
    }

    // ---- peer helpers ---------------------------------------------------------------------

    private static async Task Handshake(NamedPipeServerStream control, string[] capabilities, CancellationToken ct = default)
    {
        await control.WaitForConnectionAsync(ct);
        var hello = await ReadFrame(control, ct);
        Check(ChrixApi.Text(hello, "method") == "initialize", "initialize precedes RPCs");
        await Reply(control, hello, new { major = 1, capabilities }, ct);
    }

    private static async Task OpenDownload(NamedPipeServerStream control, NamedPipeServerStream data, string id, string pipeName)
    {
        var request = await ReadFrame(control, CancellationToken.None);
        var p = ChrixApi.Get(request, "params");
        Check(ChrixApi.Text(request, "method") == "stream.open" && ChrixApi.Text(p, "direction") == "download",
            "stream.open download");
        // Arm the accept before advertising the pipe, as chrixd does. A cancelled
        // caller can connect and close before the reply's continuation runs.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connected = data.WaitForConnectionAsync(deadline.Token);
        await Reply(control, request, new { streamId = id, pipeName }, deadline.Token);
        await connected;
    }

    private static async Task ExpectFsStat(NamedPipeServerStream control, string path)
    {
        var request = await ReadFrame(control, CancellationToken.None);
        var p = ChrixApi.Get(request, "params");
        Check(ChrixApi.Text(request, "method") == "fs.stat" && ChrixApi.Text(p, "path") == path &&
            ChrixApi.Text(p, "expectedId") == Machine.InstanceId && ChrixApi.Text(p, "name") == Machine.Name,
            "fs.stat for " + path + " pinned to the template instance");
        await Reply(control, request, new { path, kind = "directory" });
    }

    private static async Task ExpectNoFurtherFramesAsync(Stream control, int ms, string when)
    {
        // Cancelling a pending pipe ReadAsync is not guaranteed to wake promptly on Windows,
        // so race the read against a timer and abandon a still-pending read on timeout.
        using var wait = new CancellationTokenSource();
        var read = ReadFrame(control, wait.Token);
        if (await Task.WhenAny(read, Task.Delay(ms)) != read)
        {
            wait.Cancel();
            _ = read.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return;
        }
        try
        {
            var extra = await read;
            throw new InvalidDataException("unexpected frame " + when + ": " + extra);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
    }

    private static async Task WriteSplit(Stream pipe, byte[] data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int n = offset == 0 ? 1 : Math.Min(8191, data.Length - offset);
            await pipe.WriteAsync(data.AsMemory(offset, n));
            await pipe.FlushAsync();
            offset += n;
        }
    }

    private static string NewName() => "chrix-supp-" + Guid.NewGuid().ToString("N");

    private static NamedPipeServerStream NewPipe(string name, PipeDirection direction) =>
        new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

    private static async Task<JsonElement> ReadFrame(Stream control, CancellationToken ct)
    {
        var header = new byte[4];
        await control.ReadExactlyAsync(header, ct);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        Check(length is > 0 and <= 262144, "frame size " + length);
        var bytes = new byte[(int)length];
        await control.ReadExactlyAsync(bytes, ct);
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.Clone();
    }

    private static Task Reply(Stream control, JsonElement request, object result, CancellationToken ct = default) =>
        Send(control, new { jsonrpc = "2.0", id = ChrixApi.Get(request, "id"), result }, ct);

    private static Task RpcError(Stream control, JsonElement request, int code, string message, CancellationToken ct = default) =>
        Send(control, new { jsonrpc = "2.0", id = ChrixApi.Get(request, "id"), error = new { code, message } }, ct);

    private static async Task Send(Stream control, object frame, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await control.WriteAsync(header, ct);
        await control.WriteAsync(bytes, ct);
        await control.FlushAsync(ct);
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidDataException(what);
    }

    private sealed class Buffer(TaskCompletionSource? drained = null) : ISessionCommandOutput
    {
        private readonly object _gate = new();
        internal readonly MemoryStream Stdout = new();
        internal readonly MemoryStream Stderr = new();

        public ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) (channel == SessionCommandChannel.Stdout ? Stdout : Stderr).Write(bytes.Span);
            drained?.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
