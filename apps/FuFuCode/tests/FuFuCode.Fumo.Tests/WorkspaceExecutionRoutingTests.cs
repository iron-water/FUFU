using global::Fumo;
using global::Fumo.Extensions;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System.Diagnostics;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;
using Fumo.Kernel.Services;

namespace FuFuCode.Fumo.Tests;

internal static class WorkspaceExecutionRoutingTests
{
    public static async Task RunAsync(Checks checks)
    {
        await TestScopedRegistration(checks);
        await TestWithdrawal(checks);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var data = Path.Combine(Path.GetTempPath(), "fumo-route-test-" + Guid.NewGuid().ToString("N"));
        await using var services = new KernelServices();
        var workspace = new WorkspaceService(data, services);
        var project = Path.Combine(data, "project");
        var view = Path.Combine(workspace.Pool.Views, "00000000a1");
        var child = Path.Combine(view, "child");
        var identity = new WorkspaceIdentity(project, "project-id", new string('a', 40), "task-id", view);
        var binding = JsonSerializer.SerializeToElement(new { instance = "fixed-instance" });
        var record = new WorkspaceRecord(identity, "chat", "fixture-mat", project, Path.Combine(data, "owned-git"),
            new(Path.Combine(data, "owned-git")), [], true)
        {
            RequiresSessionExecution = true,
            ExecutionProviderId = "selected",
            ExecutionIntentProviderId = "selected",
            ExecutionBinding = binding,
        };
        void Save(WorkspaceRecord r) => File.WriteAllText(view + ".json", JsonSerializer.Serialize(r, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var launch = new Legacy();
        var provider = new Runner("selected");
        var irrelevant = new Runner("other");
        var audit = new List<SessionExecutionAudit>();
        var policies = 0;
        var isolation = false;
        var state = 0;
        Action Capture(PureToolCall _)
        {
            var before = state;
            return () =>
            {
                policies++;
                if (state != before) throw new SessionExecutionException("lockDenied", "Fixture policy changed.");
            };
        }
        ProductionToolDispatcher Dispatch(string path, WorkspaceIdentity? supplied = null,
            Func<WorkspaceBranch.Lease>? lease = null) => new(path)
        {
            LogicalLeaseFactory = lease,
            CommandServices = services,
            CommandExecutionRoute = workspace.PinExecution(path, supplied),
            CommandExecutionSessionId = "session-id",
            CaptureExecutionPolicy = Capture,
            RequiresWriteIsolation = _ => isolation,
            WriteIsolation = _ => throw new InvalidOperationException("Bound call must not construct host isolation."),
            SessionExecutionAudit = (_, entry) => audit.Add(entry),
            HostExecutionAudit = (_, _, pid) => checks.Check(pid is null, "Named routes have no host PID"),
        };
        static PureToolCall Call(string? cwd = null) => new(Guid.NewGuid().ToString("N"), "run_command",
            JsonSerializer.Serialize(new { command = "printf '%s' '$x'", shell = "bash", cwd }));
        static void Failure(Checks c, PureToolResult r, string reason) =>
            c.Check(!r.Success && r.Content.Contains("[" + reason + "]", StringComparison.Ordinal), reason + ": " + r.Content);
        try
        {
            Directory.CreateDirectory(project);
            Directory.CreateDirectory(child);
            File.WriteAllBytes(view + ".exec-lease", []);
            Save(record);
            await using var legacy = await services.ProvideAsync<ISandboxExecutionService>(launch);
            await using var materializer = await Register<IWorkspaceForkProvider>(services, "mat", new Materializer());
            await using var selected = await Register<ISessionSandboxExecutionService>(services, "exec-selected", provider);
            await using var other = await Register<ISessionSandboxExecutionService>(services, "exec-other", irrelevant);
            var dispatch = Dispatch(child, identity);
            var plan = Dispatch(child, identity);
            plan.Mode = PermissionMode.Plan;
            var refused = await plan.DispatchAsync(Call());
            checks.Check(!refused.Success && refused.Content.Contains("Plan", StringComparison.Ordinal),
                "Plan blocks bound run_command before dispatch");

            var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(data), child) { ManagedWorkspaceRoot = child };
            var guarded = new SecurityToolDispatcher(dispatch, evaluator, new SecurityAuditStore(data));
            var approvals = 0;
            var denied = await guarded.ExecuteCheckedAsync(Call(), (_, _) => { approvals++; return Task.FromResult(false); },
                ordinaryApproval: true, recheckMode: () => throw new CheckFailed("Denied approval continued"), ct: default);
            checks.Check(approvals == 1 && !denied.Success && denied.Suspension is null, "Manual refusal stops the bound command at approval");

            var broken = new ExecutionLease(child, fail: true);
            var logical = Dispatch(child, identity, () => broken);
            var failed = await logical.DispatchAsync(Call());
            checks.Check(!failed.Success && failed.Content.Contains("fixture materialization failed", StringComparison.Ordinal) &&
                broken.Attempts == 1 && broken.Disposed, "Failed logical materialization closes the lease before bound execution");
            if (OperatingSystem.IsWindows())
            {
                using var batch = new ExecutionLease(child, fail: false);
                var batchDispatcher = Dispatch(child, identity, () => throw new CheckFailed("Batch requested a second lease"));
                var result = await WorkspacePowerShellBatch.RunAsync(batch, batchDispatcher.DispatchAsync, ["Write-Output fixture"],
                    (_, _) => throw new CheckFailed("Rejected host batch reached a checkpoint"));
                Failure(checks, result, "hostBatchUnsupported");
                checks.Equal(1, batch.Attempts, "The trusted batch used only its own matching lease");
            }
            checks.Check(provider.Calls == 0 && irrelevant.Calls == 0 && launch.Calls == 0 && audit.Count == 0 && policies == 0,
                "Preflight refusals never enter the provider or reach the host launcher");

            provider.Run = async (context, request, output, ct) =>
            {
                context.VerifyCurrent();
                checks.Check(context.SessionId == "session-id" && context.Workspace == identity &&
                    context.Binding.GetProperty("instance").GetString() == "fixed-instance", "Uses exact pinned workspace and instance");
                checks.Check(request.WorkingDirectory == child && request.RequestedShell == "bash" &&
                    request.Command == "printf '%s' '$x'" && request.TimeoutMs > 0, "Passes original guest command and nested host cwd");
                await output.WriteAsync(SessionCommandChannel.Stdout, new byte[] { 0xe4, 0xb8 }, ct);
                await output.WriteAsync(SessionCommandChannel.Stderr, new byte[] { 0xe6 }, ct);
                await output.WriteAsync(SessionCommandChannel.Stdout, new byte[] { 0xad }, ct);
                await output.WriteAsync(SessionCommandChannel.Stderr, new byte[] { 0x96, 0x87 }, ct);
                return new("receipt-one", 124, false);
            };
            var done = await dispatch.DispatchAsync(Call());
            checks.Check(done.Success && done.ExitCode == 124 && done.Content.Contains("STDOUT:\n中\nSTDERR:\n文", StringComparison.Ordinal),
                "Independent split UTF-8 streams; numeric 124 is not a timeout");
            checks.Check(audit.Any(e => e is { State: "execution-exited", ProviderId: "selected", TargetId: "fixed-instance", ExecutionId: "receipt-one" }) &&
                irrelevant.Calls == 0 && launch.Calls == 0 && policies >= 3, "Exact selection and policy verification before, during and after provider invocation");

            isolation = true;
            Failure(checks, await dispatch.DispatchAsync(Call()), "isolationUnsupported");
            isolation = false;
            var sibling = Directory.CreateDirectory(view + "-sibling").FullName;
            Failure(checks, await dispatch.DispatchAsync(Call(sibling)), "cwdOutsideMapping");
            Failure(checks, await Dispatch(child, identity with { TaskId = "wrong" }).DispatchAsync(Call()), "bindingInvalid");
            await using (await Register<ISessionSandboxExecutionService>(services, "duplicate", new Runner("selected")))
                Failure(checks, await dispatch.DispatchAsync(Call()), "providerConflict");
            checks.Check(provider.Calls == 1 && irrelevant.Calls == 0 && launch.Calls == 0,
                "Isolation, cwd, binding and duplicate ID denials make no extra provider or host calls");

            provider.Run = (c, _, _, _) =>
            {
                c.VerifyCurrent();
                ++state;
                return ValueTask.FromResult(new SessionCommandResult("receipt-after-change", 0, false));
            };
            Failure(checks, await dispatch.DispatchAsync(Call()), "lockDenied");
            checks.Check(audit.Any(e => e is { State: "execution-result-rejected", ExecutionId: "receipt-after-change" }), "Post-dispatch recheck records rejected receipt");
            provider.Run = (_, _, _, _) => ValueTask.FromResult(new SessionCommandResult("no-verify", 0, false));
            Failure(checks, await dispatch.DispatchAsync(Call()), "executionUnknown");
            provider.Run = (c, _, _, _) =>
            {
                c.VerifyCurrent();
                return ValueTask.FromResult(new SessionCommandResult("confirmed-timeout", 124, true));
            };
            var timed = await dispatch.DispatchAsync(Call());
            checks.Check(!timed.Success && timed.Content.Contains("ExitCode: aborted", StringComparison.Ordinal), "Explicit timeout receipt fails the tool, not a second launcher");

            Save(record with { ExecutionBinding = JsonSerializer.SerializeToElement(new { instance = "replaced" }) });
            Failure(checks, await dispatch.DispatchAsync(Call()), "bindingInvalid");
            Save(record);
            Directory.Move(view, view + "-replaced");
            Directory.CreateDirectory(child);
            Failure(checks, await dispatch.DispatchAsync(Call()), "bindingInvalid");
            Directory.Delete(view, recursive: true);
            Directory.Move(view + "-replaced", view);

            Save(record with { Ready = false, ExecutionProviderId = null, ExecutionBinding = null });
            var pending = Dispatch(child, identity);
            Failure(checks, await pending.DispatchAsync(Call()), "workspaceNotReady");
            Save(record);
            checks.Check((await pending.DispatchAsync(Call())).Content.Contains("ExitCode: aborted", StringComparison.Ordinal),
                "Host materialization completes the same intent only after it is ready");

            var entered = Signal(); var cancelling = Signal(); var terminated = Signal();
            var call = Call();
            var callsBefore = provider.Calls;
            var auditBefore = audit.Count;
            var limit = TimeSpan.FromSeconds(5);
            provider.Run = async (context, request, _, token) =>
            {
                context.VerifyCurrent();
                checks.Equal(call.Id, request.CallId, "The selected provider received the pending call");
                entered.TrySetResult();
                try { await Task.Delay(limit, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelling.TrySetResult();
                    await terminated.Task.WaitAsync(limit);
                    throw;
                }
                throw new CheckFailed("Expected lease cancellation");
            };
            var running = dispatch.DispatchAsync(call);
            await entered.Task.WaitAsync(limit);
            var withdrawing = selected.DisposeAsync().AsTask();
            try
            {
                await cancelling.Task.WaitAsync(limit);
                checks.Check(!running.IsCompleted && !withdrawing.IsCompleted &&
                    !services.HasSingle<ISessionSandboxExecutionService>(p => p.ProviderId == provider.ProviderId),
                    "In-flight withdrawal unpublishes the provider and waits for termination");
            }
            finally { terminated.TrySetResult(); }
            await withdrawing.WaitAsync(limit);
            Failure(checks, await running.WaitAsync(limit), "providerUnavailable");
            Failure(checks, await dispatch.DispatchAsync(Call()), "providerUnavailable");
            checks.Check(provider.Calls == callsBefore + 1 && audit.Skip(auditBefore).ToArray() is
                [{ State: "execution-provider-entered", ProviderId: "selected", TargetId: "fixed-instance" },
                 { State: "execution-cancelled", ProviderId: "selected", TargetId: "fixed-instance" }],
                "Withdrawal cancels one pinned execution without retry or an exit receipt");
            checks.Check(launch.Calls == 0 && irrelevant.Calls == 0, "Disabling a bound provider preserves the pin, never falls back");
            var local = new ProductionToolDispatcher(project)
            {
                CommandServices = services,
                CommandExecutionRoute = workspace.PinExecution(project)
            };
            await local.DispatchAsync(new("local", "run_command", JsonSerializer.Serialize(new { command = "echo fixture", shell = OperatingSystem.IsWindows() ? "cmd" : "sh" })));
            checks.Equal(1, launch.Calls, "An unbound workspace still uses the legacy host launcher");
        }
        finally
        {
            if (Directory.Exists(workspace.Pool.Root)) Directory.Delete(workspace.Pool.Root, recursive: true);
            if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
        }
    }

    private static async Task TestScopedRegistration(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fumo-route-scope-" + Guid.NewGuid().ToString("N"));
        var ext = Path.Combine(root, "ext");
        try
        {
            var ids = new[] { "routealpha", "routebeta", "routebad" };
            var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var dir = Directory.CreateDirectory(Path.Combine(ext, id)).FullName;
                File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
                {
                    sdk = 2, id, name = id, version = "1.0.0", category = "workspace", fumo = "Stub.dll", enabledByDefault = true
                }));
                File.WriteAllBytes(Path.Combine(dir, "Stub.dll"), []);
                factories[id] = () => [new ScopedProvider(id, id == "routebad")];
            }
            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = Path.Combine(root, "data"), Roots = [ext], Factories = factories, WatchState = false
            });
            await runtime.StartAsync(null);
            checks.Check(runtime.Services.All<ISessionSandboxExecutionService>().Select(p => p.ProviderId).Order()
                .SequenceEqual(ids.Take(2)) && runtime.Services.Get<ISandboxExecutionService>() is null,
                "Scoped collection registration coexists and cannot replace the legacy launcher");
            await runtime.SetEnabledAsync("routealpha", false);
            checks.Check(!runtime.Services.HasSingle<ISessionSandboxExecutionService>(p => p.ProviderId == "routealpha") &&
                runtime.Services.HasSingle<ISessionSandboxExecutionService>(p => p.ProviderId == "routebeta"), "Disabling an extension withdraws only its route");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class ScopedProvider(string id, bool bad) : IExtension
    {
        public IReadOnlyList<ServiceSlot> ProvidedSlots => bad ? [new(typeof(ISandboxExecutionService))] :
            [new(typeof(ISessionSandboxExecutionService), ServiceCardinality.Collection)];
        public Task ActivateAsync(IExtensionScope scope, CancellationToken ct)
        {
            if (bad) scope.Provide<ISandboxExecutionService>(new Runner(id));
            else scope.Provide<ISessionSandboxExecutionService>(new Runner(id));
            return Task.CompletedTask;
        }
    }

    private static async Task TestWithdrawal(Checks checks)
    {
        await using var registry = new KernelServices();
        var entered = Signal(); var stopping = Signal(); var allowCleanup = Signal(); var disposed = Signal();
        await using var module = await Register(registry, "leased", new Runner("exact"), () => disposed.TrySetResult());
        var running = registry.CallSelectedAsync<Runner, bool>(p => p.ProviderId == "exact", async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                stopping.TrySetResult();
                await allowCleanup.Task.ConfigureAwait(false);
                return true;
            }
            return false;
        }).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var withdrawal = module.DisposeAsync().AsTask();
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(!registry.HasSingle<Runner>(p => p.ProviderId == "exact") && !disposed.Task.IsCompleted && !withdrawal.IsCompleted,
                "Withdrawn before cancellation; resources retained through leased cleanup");
        }
        finally { allowCleanup.TrySetResult(); }
        await withdrawal.WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(await running && disposed.Task.IsCompleted, "Lease releases after invocation cleanup");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ValueTask<IAsyncDisposable> Register<T>(KernelServices services, string module, T value, Action? disposed = null) where T : class =>
        services.RegisterAsync(new(module, [new(typeof(T), ServiceCardinality.Collection)], [], [], (scope, _) =>
        {
            scope.Provide<T>(value);
            if (disposed is not null) scope.OnDispose(() => { disposed(); return ValueTask.CompletedTask; });
            return ValueTask.CompletedTask;
        }));

    private sealed class ExecutionLease(string root, bool fail) : WorkspaceBranch.Lease
    {
        public override string Root => root;
        public override bool IsLogical => true;
        public int Attempts { get; private set; }
        public bool Disposed { get; private set; }
        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Attempts++;
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (fail) throw new IOException("fixture materialization failed");
            return ValueTask.FromResult(root);
        }
        public override void Dispose() => Disposed = true;
        public override string Base => throw new NotSupportedException();
        public override string Current => throw new NotSupportedException();
        public override string Checkpoint(CancellationToken ct = default) => throw new NotSupportedException();
        public override WorkspaceBranch.Merge RefreshFrom(string newer, CancellationToken ct = default) => throw new NotSupportedException();
        public override void Destroy() => throw new NotSupportedException();
        public override Task EnsureMaterializedAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Materializer : IWorkspaceForkProvider
    {
        public string Name => "fixture-mat";
        public bool RequiresSessionExecution => true;
        public string ExpectedExecutionProviderId => "selected";
        public WorkspacePermissionBinding? GetExecutionPermissionBinding(WorkspaceRecord r) =>
            new("fixture", r.ExecutionBinding!.Value.GetProperty("instance").GetString()!);
        public Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild _, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(WorkspacePool _, WorkspaceRecord r, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Runner(string id) : ISessionSandboxExecutionService
    {
        public string ProviderId => id;
        public SessionExecutionAvailability Availability => new(true);
        public int Calls { get; private set; }
        public Func<SessionExecutionContext, SessionCommandRequest, ISessionCommandOutput, CancellationToken, ValueTask<SessionCommandResult>>? Run { get; set; }
        public ValueTask<SessionCommandResult> ExecuteAsync(SessionExecutionContext context, SessionCommandRequest request,
            ISessionCommandOutput output, CancellationToken ct)
        {
            Calls++;
            return Run!(context, request, output, ct);
        }
    }

    private sealed class Legacy : ISandboxExecutionService
    {
        public string ProviderId => "legacy";
        public int Calls { get; private set; }
        public ValueTask<ICommandProcess> StartAsync(ProcessStartInfo _, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromException<ICommandProcess>(new InvalidOperationException("Fixture host launcher; no process started."));
        }
    }
}
