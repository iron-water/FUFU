// SPDX-License-Identifier: GPL-2.0-or-later
using FuFuCode.Extensions.Sdk;
using Fumo;
using Fumo.Extensions;
using Fumo.Kernel;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Chrix.Sdk;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using Fumo.Kernel.Services;
using FuFuCode.Extensions.Chrix;

internal static partial class Program
{
    private static readonly MachineKey Machine = new("template", "10000000000000000000000000000001");
    private static readonly ChrixBinding Binding = new(Machine, "/work/tree");

    private static async Task Main(string[] args)
    {
        if (args is ["--vector", var subset])
        {
            Environment.ExitCode = await VectorSupplement.RunAsync(subset);
            return;
        }
        var manifest = ExtensionManifest.Load(Path.Combine(AppContext.BaseDirectory, "manifest.json"));
        Check(manifest.PermissionKeys.Count == 21 && manifest.PermissionKeys.All(k => k.ModelExposed && !k.PromptVisible), "manifest parser and key count");
        var ext = new ChrixExtension();
        var scope = new RecordingScope();
        await ext.ActivateAsync(scope, default);
        Check(scope.Slots.SetEquals(ext.ProvidedSlots.Select(s => s.Contract)) && scope.Slots.Count == 3 &&
            ext.ProvidedSlots.All(s => s.Cardinality == ServiceCardinality.Collection), "scoped registrations and no legacy launcher");
        Check(scope.Panels.For("chrix").Single() is { IsSidebarPanel: false } page &&
            page.BuildSnapshot().Actions.Single().Id == "check-daemon", "read-only extension details page");
        await scope.CloseAsync();
        Check(scope.Panels.Items.Count == 0, "page removed by scope cleanup");

        Check(ChrixBinding.Read(Binding.Value) == Binding, "binding round trip");
        var workspaceProvider = new ChrixWorkspaceProvider(new WorkspaceJournal(AppContext.BaseDirectory));
        var record = new WorkspaceRecord(new("project", null, null, null, "view"), "chat", "chrix", "repository", "git",
            new("git"), [], true) { ExecutionProviderId = "chrix", ExecutionBinding = Binding.Value };
        Check(!WorkspaceService.IsBuiltinProviderName("chrix") && !WorkspaceService.IsReservedProviderName("chrix"),
            "external chrix provider remains outside the built-in and reserved workspace providers");
        Check(workspaceProvider.GetExecutionPermissionBinding(record) == new WorkspacePermissionBinding("chrix", Machine.InstanceId),
            "settings and audit use the pinned instance, not the name");
        Refused(() => workspaceProvider.GetExecutionPermissionBinding(record with { ExecutionProviderId = "other" }), "bindingInvalid");
        Refused(() => ChrixBinding.Read(JsonDocument.Parse("""{"version":1,"version":1,"name":"template","instanceId":"10000000000000000000000000000001","guestRoot":"/work/tree"}""").RootElement), "bindingInvalid");
        Check(!ChrixApi.GuestPath("/a/../b") && !ChrixApi.GuestPath("/a//b") && !ChrixApi.GuestPath("/a/"), "canonical guest paths");
        Check(GuestCommand.Argv(null, "printf '%s' '$VAR'; exit 4").SequenceEqual(new[] { "/bin/sh", "-c", "printf '%s' '$VAR'; exit 4" }), "command undergoes no interpolation");
        Check(GuestCommand.Argv("bash", "exit 0")[0] == "/bin/bash", "guest bash");
        Refused(() => GuestCommand.Argv("pwsh", "exit 1"), "unsupportedShell");
        Refused(() => GuestCommand.ValidateLaunch(["/bin/sh", "-c", new string('汉', 8192)], "/work/tree", 1000), "invalidValue");
        Check(GuestCommand.Parse("execution", ChrixApi.Element(new { exit = 124 })).TimedOut == false, "numeric exit is not timeout");
        Check(GuestCommand.Parse("execution", ChrixApi.Element(new { exit = 124, timedOut = true })).TimedOut, "explicit timeout receipt");
        var stopped = new MachineState(Machine, "amd64", "base", 2, 512, false, "stopped");
        Check(ChrixWorkspaceProvider.SelectBranch(stopped, "adaptive", false) == "cold", "cold before dispatch");
        Check(ChrixWorkspaceProvider.SelectBranch(stopped with { Live = true, State = "running" }, "adaptive", true) == "live", "live branch");
        Refused(() => ChrixWorkspaceProvider.SelectBranch(stopped with { Live = true, State = "running" }, "adaptive", false), "capabilityUnavailable");
        Refused(() => ChrixWorkspaceProvider.SelectBranch(stopped, "live", true), "capabilityUnavailable");
        var port = ChrixApi.Element(new { protocol = "tcp", hostIp = "127.0.0.1", hostPort = 8080, guestPort = 80 });
        Check(ChrixPermissions.Ports([port])?.GetArrayLength() == 1 && ChrixPermissions.Ports([port, port]) is null, "observed exact binding and duplicates");
        var observed = new Dictionary<string, JsonElement>();
        string? revision = ChrixPermissions.ReadBudget(observed,
            ChrixApi.Element(new { name = "template", scope = "task", taskId = "task-1", budgetRevision = "19", limits = new { memoryBytes = "4096" }, action = "pause" }),
            Machine.Name, "task", "task-1");
        Check(revision == "19" && observed["chrix.budget.memoryBytes"].GetUInt64() == 4096 && observed["chrix.budget.cpuTimeNs"].ValueKind == JsonValueKind.Null,
            "wire budget decimal, absence and exact task scope");
        var settings = new ChrixPermissions(new WorkspaceJournal(AppContext.BaseDirectory));
        var target = new ExtensionPermissionTarget("chrix", "session", new("root", null, null, null, "view"), Machine.InstanceId, "machine", Binding.Value);
        var denied = await settings.ApplyAsync(target, "observation:stale", new Dictionary<string, JsonElement>(),
            () => throw new Exception("a guard cannot replace missing atomic revision support"), default);
        Check(!denied.Success, "no revision-less mutation");
        if (OperatingSystem.IsWindows())
        {
            const string view = @"C:\view\0123456789";
            Check(CloudProjection.RelativeParts(view, view).Length == 0 && CloudProjection.RelativeParts(view, view + @"\src\Tools").SequenceEqual(new[] { "src", "Tools" }), "mapped cwd");
            Refused(() => CloudProjection.RelativeParts(view, view + @"-other\src"), "cwdOutsideMapping");
            Refused(() => CloudProjection.RelativeParts(view, view + @"\..\src"), "cwdOutsideMapping");
            Refused(() => CloudProjection.RelativeParts(view, view + @"\NUL.txt"), "cwdOutsideMapping");
            Refused(() => CloudProjection.RelativeParts(view, "/work/tree"), "cwdOutsideMapping");
            var owned = new OwnedView(view, "fixture", "template", "/work/tree", "10000000000000000000000000000002", "mounting", Machine.InstanceId);
            var receipt = new { mounted = true, backend = "cloudfiles", name = Machine.Name, instanceId = Machine.InstanceId, path = owned.GuestRoot, hostPath = view };
            ChrixWorkspaceProvider.VerifyReceipt(ChrixApi.Element(receipt), owned);
            Refused(() => ChrixWorkspaceProvider.VerifyReceipt(ChrixApi.Element(receipt with { hostPath = view + "-other" }), owned), "bindingInvalid");
            Refused(() => ChrixWorkspaceProvider.VerifyReceipt(ChrixApi.Element(receipt with { backend = "projfs" }), owned), "bindingInvalid");
        }
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var authorityCase in Enum.GetValues<AuthorityCase>()) await VerifyForkAuthority(authorityCase, testDeadline.Token);
        await Transport(Scenario.Normal, testDeadline.Token);
        await Transport(Scenario.CancelRace, testDeadline.Token);
        await Transport(Scenario.RefuseCwd, testDeadline.Token);
        if (ChrixApi.Availability.Available) await VerifyResourceRevision(testDeadline.Token);
        Console.WriteLine("PASS Chrix extension: routing, frozen projection gate, authority rejection, SDK output/cancel and guarded settings vectors (loopback)");
    }

    private static void Check(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
    private static void Refused(Action run, string reason)
    {
        try { run(); }
        catch (SessionExecutionException e) when (e.Reason == reason) { return; }
        throw new InvalidDataException("Expected " + reason);
    }

    private sealed class RecordingScope : IExtensionScope
    {
        internal HashSet<Type> Slots { get; } = [];
        public ExtensionContext Context { get; } = new("chrix", AppContext.BaseDirectory, AppContext.BaseDirectory, null, new(null), null);
        public CancellationToken Stopping => default;
        internal Contributions<ExtensionPanel> Panels { get; } = new();
        private readonly Stack<Func<ValueTask>> cleanups = new();
        public T? Get<T>() where T : class => Panels as T;
        public void Provide<T>(T value) where T : class => Check(Slots.Add(typeof(T)), "duplicate slot");
        public void OnDispose(Func<ValueTask> cleanup) => cleanups.Push(cleanup);
        internal async Task CloseAsync()
        {
            while (cleanups.TryPop(out var cleanup)) await cleanup();
            Slots.Clear();
        }
    }

    private sealed class Output : ISessionCommandOutput
    {
        internal MemoryStream Stdout { get; } = new();
        internal MemoryStream Stderr { get; } = new();
        public ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            (channel == SessionCommandChannel.Stdout ? Stdout : Stderr).Write(bytes.Span);
            return ValueTask.CompletedTask;
        }
    }

    private enum AuthorityCase { ProjectionMissing, FrozenCapabilitiesOnly, Empty, Permissions, Shares, Ports, MoreShares }

    private static async Task VerifyForkAuthority(AuthorityCase scenario, CancellationToken ct)
    {
        string name = "chrix-ext-authority-" + Guid.NewGuid().ToString("N");
        using var control = Pipe(name, PipeDirection.InOut);
        var peer = Serve();
        string? reason = null;
        await using (var client = await MachineClient.ConnectAsync(name, ct))
        {
            try
            {
                ChrixApi.Capabilities(client, ChrixApi.ForkRequirements);
                // The same read-only check precedes real snapshot.fork; no SDK mutation in this fixture.
                await ChrixWorkspaceProvider.RequireNoHostAttachments(client, Machine, ct);
            }
            catch (SessionExecutionException e) { reason = e.Reason; }
        }
        await peer;
        Check(reason == (scenario switch
        {
            AuthorityCase.ProjectionMissing => "capabilityUnavailable",
            AuthorityCase.FrozenCapabilitiesOnly or AuthorityCase.Empty => null,
            _ => "grantInvalid",
        }), $"frozen projection/authority gate: {scenario}; got {reason}");

        async Task Serve()
        {
            await control.WaitForConnectionAsync(ct);
            var hello = await Frame(control, ct);
            Check(ChrixApi.Text(hello, "method") == "initialize", "negotiate projection before querying authority");
            string[] capabilities = scenario switch
            {
                AuthorityCase.ProjectionMissing => ["snapshots", "guestFs", "hostPermissions", "hostShares", "portForward"],
                AuthorityCase.FrozenCapabilitiesOnly => ["snapshots", "guestFs", "workspaceProjection"],
                _ => ["snapshots", "guestFs", "workspaceProjection", "hostPermissions", "hostShares", "portForward"],
            };
            await Reply(control, hello, new { major = 1, capabilities }, ct);
            if (scenario is not (AuthorityCase.ProjectionMissing or AuthorityCase.FrozenCapabilitiesOnly))
            {
                var planes = new (string Method, string Field, AuthorityCase Reject, object Entry)[]
                {
                    ("permissions.get", "grants", AuthorityCase.Permissions, new { kind = "hostCommands", grantRef = Machine.InstanceId }),
                    ("share.list", "shares", AuthorityCase.Shares, new { shareId = Machine.InstanceId, hostPath = @"C:\\example", path = "/example", mode = "ro" }),
                    ("port.list", "ports", AuthorityCase.Ports, new { portId = "p1", hostIp = "127.0.0.1", hostPort = 8080, guestPort = 80, protocol = "tcp" }),
                };
                foreach (var (method, field, reject, entry) in planes)
                {
                    var request = await Frame(control, ct);
                    var p = ChrixApi.Get(request, "params");
                    Check(ChrixApi.Text(request, "method") == method && ChrixApi.Text(p, "name") == Machine.Name &&
                        ChrixApi.Text(p, "expectedId") == Machine.InstanceId, "authority lookup pinned to source instance");
                    bool paged = scenario == AuthorityCase.MoreShares && method == "share.list";
                    var reply = new Dictionary<string, object> { [field] = scenario == reject ? new[] { entry } : Array.Empty<object>() };
                    if (paged) reply["cursor"] = "next-page";
                    await Reply(control, request, reply, ct);
                    if (scenario == reject || paged) break;
                }
            }
            Check(await control.ReadAsync(new byte[1], ct) == 0, "no branch, authority mutator, or follow-up query after preflight");
        }
    }

    private enum Scenario { Normal, CancelRace, RefuseCwd }

    private static async Task Transport(Scenario scenario, CancellationToken ct)
    {
        bool cancel = scenario == Scenario.CancelRace, refused = scenario == Scenario.RefuseCwd;
        string name = "chrix-ext-fixture-" + Guid.NewGuid().ToString("N");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var control = Pipe(name, PipeDirection.InOut);
        using var stdout = Pipe(name + "-stdout", PipeDirection.Out);
        using var stderr = Pipe(name + "-stderr", PipeDirection.Out);
        var peer = Serve();
        await using var client = await MachineClient.ConnectAsync(name, ct);
        ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
        await ChrixWorkspaceProvider.RequireNoHostAttachments(client, Machine, ct);
        var output = new Output();
        bool guarded = false;
        try
        {
            var receipt = await GuestCommand.RunAsync(client, Machine, ["/bin/sh", "-c", "exit 124"], "/work/tree", 10_000,
                Stopwatch.GetTimestamp(), () => guarded = true, output, stop.Token, default, stop.Token, "task-1",
                token => GuestCommand.VerifyDirectoryAsync(client, Machine, "/work/tree", token));
            Check(!cancel && !refused && receipt.ExitCode == 124 && !receipt.TimedOut, "guest exit 124 remains normal");
        }
        catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
        catch (SessionExecutionException error) when (refused && error.Reason == "cwdOutsideMapping") { }
        await peer;
        if (refused) Check(!guarded && output.Stdout.Length == 0 && output.Stderr.Length == 0, "rejected cwd never launches");
        else Check(guarded && output.Stdout.ToArray().AsSpan().SequenceEqual("out\n"u8) &&
            output.Stderr.ToArray().AsSpan().SequenceEqual("err\n"u8), "guard and independent drained outputs");

        async Task Serve()
        {
            await control.WaitForConnectionAsync(ct);
            var hello = await Frame(control, ct);
            Check(ChrixApi.Text(hello, "method") == "initialize", "initialize precedes RPCs");
            await Reply(control, hello, new { major = 1, capabilities = new[] { "guestFs", "workspaceProjection" } }, ct);
            foreach (var (reservation, pipe, suffix) in new[] { ("a", stdout, "-stdout"), ("b", stderr, "-stderr") })
            {
                var request = await Frame(control, ct);
                Check(ChrixApi.Text(request, "method") == "stream.open" && ChrixApi.Text(ChrixApi.Get(request, "params"), "direction") == "download", "two downloads");
                var connected = pipe.WaitForConnectionAsync(ct);
                await Reply(control, request, new { streamId = reservation, pipeName = name + suffix }, ct);
                await connected;
            }
            foreach (var path in new[] { "/work", "/work/tree" })
            {
                var request = await Frame(control, ct);
                var parameters = ChrixApi.Get(request, "params");
                Check(ChrixApi.Text(request, "method") == "fs.stat" && ChrixApi.Text(parameters, "path") == path &&
                    ChrixApi.Text(parameters, "expectedId") == Machine.InstanceId, "check each guest path component on the same instance");
                await Reply(control, request, new { path, kind = refused && path == "/work/tree" ? "symlink" : "directory" }, ct);
            }
            if (refused)
            {
                foreach (var id in new[] { "a", "b" })
                {
                    var request = await Frame(control, ct);
                    Check(ChrixApi.Text(request, "method") == "stream.close" &&
                        ChrixApi.Text(ChrixApi.Get(request, "params"), "streamId") == id, "close reservations instead of dispatch");
                    await Error(control, request, -32005, ct);
                }
                return;
            }
            var run = await Frame(control, ct);
            var call = ChrixApi.Get(run, "params");
            Check(ChrixApi.Text(run, "method") == "exec.run" && ChrixApi.Text(call, "name") == Machine.Name && ChrixApi.Text(call, "expectedId") == Machine.InstanceId &&
                ChrixApi.Text(call, "stdout") == "a" && ChrixApi.Text(call, "stderr") == "b" && !call.TryGetProperty("stdin", out _) &&
                ChrixApi.Text(call, "taskId") == "task-1", "guard, stream IDs, EOF and trusted task identity");
            await stdout.WriteAsync("out\n"u8.ToArray(), ct);
            await stderr.WriteAsync("err\n"u8.ToArray(), ct);
            if (cancel)
            {
                stop.Cancel();
                for (int i = 0; i < 2; i++)
                {
                    var request = await Frame(control, ct);
                    var p = ChrixApi.Get(request, "params");
                    Check(ChrixApi.Text(request, "method") == "exec.cancel" && ChrixApi.Text(p, "expectedId") == Machine.InstanceId &&
                        ChrixApi.Text(p, "executionId") == ChrixApi.Text(call, "executionId"), "cancel only original scoped execution");
                    if (i == 0) await Error(control, request, -32004, ct);
                    else await Reply(control, request, new { cancelled = true }, ct);
                }
            }
            stdout.Dispose(); stderr.Dispose();
            await Reply(control, run, new { exit = cancel ? 143 : 124 }, ct);
        }
    }

    private static NamedPipeServerStream Pipe(string name, PipeDirection direction) =>
        new(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
    private static async Task<JsonElement> Frame(Stream control, CancellationToken ct)
    {
        var header = new byte[4];
        await control.ReadExactlyAsync(header, ct);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        Check(length is > 0 and <= 262144, "fixture frame size");
        var bytes = new byte[(int)length]; await control.ReadExactlyAsync(bytes, ct);
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.Clone();
    }
    private static Task Reply(Stream control, JsonElement request, object result, CancellationToken ct) =>
        Send(control, new { jsonrpc = "2.0", id = ChrixApi.Get(request, "id"), result }, ct);
    private static Task Error(Stream control, JsonElement request, int code, CancellationToken ct) =>
        Send(control, new { jsonrpc = "2.0", id = ChrixApi.Get(request, "id"), error = new { code, message = "fixture" } }, ct);
    private static async Task Send(Stream control, object frame, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await control.WriteAsync(header, ct); await control.WriteAsync(bytes, ct);
    }
}
