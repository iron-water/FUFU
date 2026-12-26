// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo;
using Fumo.Kernel;
using System.Diagnostics;
using System.Text.Json;
using Chrix.Sdk;

namespace FuFuCode.Extensions.Chrix;

internal sealed class ChrixWorkspaceProvider(WorkspaceJournal journal) : IWorkspaceForkProvider
{
    public string Name => ChrixApi.Id;
    public bool RequiresSessionExecution => true;
    public bool RequiresProjectionPool => true;
    public bool AllowUnboundFallback => true;
    public SessionExecutionAvailability Availability => ChrixApi.Availability;

    public void VerifyExecutionWorkspace(WorkspaceRecord record)
    {
        ChrixApi.Require(Availability.Available, "providerUnavailable", "Chrix is unavailable on this platform.");
        var owned = journal.Require(record.Identity.ViewRoot, RecordBinding(record));
        using var pins = new CloudProjection.Pins();
        _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection);
    }

    public void VerifyExecutionDirectory(WorkspaceRecord record, string canonicalHostCwd)
    {
        var owned = journal.Require(record.Identity.ViewRoot, RecordBinding(record));
        var parts = CloudProjection.RelativeParts(owned.View, canonicalHostCwd);
        using var pins = new CloudProjection.Pins();
        _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection, parts);
    }

    public WorkspacePermissionBinding? GetExecutionPermissionBinding(WorkspaceRecord record) =>
        new(ChrixApi.Id, RecordBinding(record).Machine.InstanceId);

    public WorkspacePermissionBinding? VerifySettingsPermissionBinding(WorkspaceRecord record, string scope) =>
        scope == ChrixApi.StoppedSettingsScope
            ? new(ChrixApi.Id, VerifySettingsAttachment(record).Binding.Machine.InstanceId, scope)
            : null;

    internal OwnedView VerifySettingsAttachment(WorkspaceRecord record)
    {
        ChrixApi.Require(Availability.Available && record.Ready && !record.Retired, "bindingInvalid", "No ready Chrix settings attachment.");
        var binding = RecordBinding(record);
        var owned = journal.Require(record.Identity.ViewRoot, binding);
        using var pins = new CloudProjection.Pins();
        CloudProjection.PinSettingsRoot(pins, owned);
        ChrixApi.Require(owned.Pipe == MachineClient.ResolvePipeName() && journal.Require(owned.View, binding) == owned,
            "bindingInvalid", "The Chrix settings endpoint or attachment changed.");
        return owned;
    }

    private static ChrixBinding RecordBinding(WorkspaceRecord record)
    {
        ChrixApi.Require(record.Provider == ChrixApi.Id && record.ExecutionProviderId == ChrixApi.Id,
            "bindingInvalid", "The record is not a Chrix execution binding.");
        return ChrixBinding.Read(record.ExecutionBinding);
    }

    internal static string SelectBranch(MachineState source, string mode, bool liveSupported)
    {
        if (mode != "cold" && source.Live && source.State == "running" && liveSupported) return "live";
        if (mode != "live" && !source.Live && source.State == "stopped") return "cold";
        throw ChrixApi.Error("capabilityUnavailable", "No compatible branch mode for the pinned template; an active source will not be stopped or downgraded.");
    }

    public async Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild build, CancellationToken ct)
    {
        ChrixApi.Require(Availability.Available, "providerUnavailable", "Chrix is unavailable on this platform.");
        build.VerifyCurrent();
        ChrixApi.Require(build.Dependencies.Length == 0, "capabilityUnavailable", "Host shared dependency directories cannot be granted to a Chrix workspace.");
        string view = CloudProjection.HostPath(build.ViewRoot);
        ChrixApi.Require(Path.GetDirectoryName(view) == CloudProjection.HostPath(build.Pool.Views) && view.Length <= 200 &&
            (ChrixApi.Hex(build.Commit, 40) || ChrixApi.Hex(build.Commit, 64)), "bindingInvalid", "Invalid managed Chrix view or base commit.");
        CloudProjection.RequireNtfs(view);
        var selected = journal.SelectSource(build);
        string guestRoot = selected.Binding.GuestRoot;
        ChrixApi.Require(guestRoot.Count(c => c == '/') <= 48 && ChrixApi.Utf8.GetByteCount(guestRoot) <= 4095 - 45,
            "bindingInvalid", "The guest root leaves no space for the required projection witness.");
        await using var client = await ChrixApi.ConnectAsync(ct).ConfigureAwait(false);
        ChrixApi.Capabilities(client, ChrixApi.ForkRequirements);
        ChrixApi.Require(selected.Owned is null || selected.Owned.Pipe == client.PipeName, "bindingInvalid", "The template belongs to a different Chrix endpoint.");
        var source = await selected.Binding.Machine.ReadAsync(client, ct).ConfigureAwait(false);
        if (source.Arch == "arm64") ChrixApi.Capabilities(client, ["arch.arm64"]);
        string kind = SelectBranch(source, selected.Mode, client.Supports("liveFork"));
        await RequireNoHostAttachments(client, source.Key, ct).ConfigureAwait(false);
        ChrixApi.Require(await source.Key.ReadAsync(client, ct).ConfigureAwait(false) == source,
            "bindingInvalid", "The template configuration changed during planning.");

        string childName = "fumo-" + Guid.NewGuid().ToString("N");
        var owned = new OwnedView(view, client.PipeName, childName, guestRoot, Guid.NewGuid().ToString("N"), "planned");
        var checkedValues = Candidate(source);
        var authoriseFork = build.AuthorizeMutation(new(ChrixApi.Id, childName, "newMachine"),
            ChrixApi.Element(new { template = selected.Binding.Value, target = childName, kind }), checkedValues);
        using var reservation = new CloudProjection.Pins();
        var reservedRoot = CloudProjection.Reserve(reservation, view);
        journal.Begin(owned);
        bool forkDispatched = false;
        try
        {
            using var sourcePins = new CloudProjection.Pins();
            if (selected.Owned is { } pinned)
            {
                ChrixApi.Require(journal.Require(pinned.View, selected.Binding) == pinned, "bindingInvalid", "The source projection changed.");
                _ = CloudProjection.Verify(sourcePins, pinned.View, pinned.Witness, pinned.Projection);
            }
            ct.ThrowIfCancellationRequested();
            authoriseFork();
            forkDispatched = true;
            var response = await client.CallAsync("snapshot.fork", source.Key.Args(("target", childName), ("kind", kind)), ct).ConfigureAwait(false);
            var key = MachineKey.Checked(ChrixApi.Text(response, "name"), ChrixApi.Text(response, "instanceId"));
            ChrixApi.Require(key.Name == childName && key.InstanceId != source.Key.InstanceId, "bindingInvalid", "The fork did not identify a fresh child.");
            owned = Advance(owned, owned with { InstanceId = key.InstanceId, Phase = "child" });
            var child = MachineState.Parse(response);
            ChrixApi.Require(child.Matches(source) && child.State == (kind == "cold" ? "stopped" : "running"),
                "bindingInvalid", "The child does not match the authorized branch configuration.");
            await RequireNoHostAttachments(client, key, ct).ConfigureAwait(false);

            if (kind == "cold")
            {
                var authoriseStart = build.AuthorizeMutation(new(ChrixApi.Id, key.InstanceId, "newMachine"), owned.Binding.Value, Candidate(child));
                ct.ThrowIfCancellationRequested();
                authoriseStart();
                var started = MachineState.Parse(await client.CallAsync("machine.start", key.Args(), ct).ConfigureAwait(false));
                ChrixApi.Require(started.Key == key && started.State == "running" && started.Matches(child), "bindingInvalid", "The child start was not confirmed.");
            }
            await VerifyGuestWorktree(client, key, guestRoot, build.Commit, build.VerifyCurrent, ct).ConfigureAwait(false);
            await WriteWitness(client, owned, build.VerifyCurrent, ct).ConfigureAwait(false);

            // Once fs.mount may have run we cannot guess whether this is our projection. Keep
            // the intent on failure until actual receipt + native anchor + round trip are known.
            owned = Advance(owned, owned with { Phase = "mounting" });
            ct.ThrowIfCancellationRequested();
            build.VerifyCurrent();
            var mounted = await client.CallAsync("fs.mount", key.Args(("path", guestRoot), ("hostPath", view), ("backend", "cloudfiles")), ct).ConfigureAwait(false);
            VerifyReceipt(mounted, owned);
            using (var pins = new CloudProjection.Pins())
            {
                var stamp = CloudProjection.Verify(pins, view, owned.Witness, expected: null);
                ChrixApi.Require(stamp.Root == reservedRoot, "bindingInvalid", "The reserved host directory was replaced.");
                await ReadWitness(view, owned, ct).ConfigureAwait(false);
                _ = CloudProjection.Verify(pins, view, owned.Witness, stamp);
                build.VerifyCurrent();
                owned = Advance(owned, owned with { Phase = "projected", Projection = stamp });
            }
            // The worktree is the Linux directory. Never point host Git at the projected .git.
            return new(build.GitDirectory, ExecutionBinding: new(ChrixApi.Id, owned.Binding.Value));
        }
        catch (Exception error)
        {
            if (!forkDispatched) journal.Forget(owned);
            else if (owned.Phase is "child" or "projected")
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await RetireAsync(client, owned, cleanup.Token).ConfigureAwait(false); }
                catch (Exception)
                { throw ChrixApi.Error("cleanupUnresolved", "Chrix could not confirm workspace cleanup; its ownership record was retained."); }
            }
            else if (owned.Phase is "planned" or "mounting" && error is not UnauthorizedAccessException)
                throw ChrixApi.Error("workspaceNotReady", "Chrix did not confirm workspace creation or projection; intent was retained, no operation was replayed.");
            if (error is ChrixRpcException rpc)
                throw ChrixApi.Error(rpc.Code == -32003 ? "capabilityUnavailable" : "workspaceNotReady", "The daemon rejected the verified workspace operation.");
            throw;
        }
    }

    private OwnedView Advance(OwnedView prior, OwnedView next) { journal.Save(prior, next); return next; }

    public async Task RemoveAsync(WorkspacePool pool, WorkspaceRecord record, CancellationToken ct)
    {
        ChrixApi.Require(record.Retired && !record.Ready &&
            Path.GetDirectoryName(CloudProjection.HostPath(record.Identity.ViewRoot)) == CloudProjection.HostPath(pool.Views),
            "bindingInvalid", "Only a retired Chrix view belonging to this pool can be removed.");
        var owned = journal.Require(record.Identity.ViewRoot, RecordBinding(record), retiring: true);
        await using var client = await ChrixApi.ConnectAsync(ct).ConfigureAwait(false);
        await RetireAsync(client, owned, ct).ConfigureAwait(false);
    }

    private async Task RetireAsync(MachineClient client, OwnedView owned, CancellationToken ct)
    {
        var key = owned.Binding.Machine;
        ChrixApi.Require(client.PipeName == owned.Pipe && owned.Phase is "child" or "projected" or "detached", "bindingInvalid", "Unverified workspace cleanup scope.");
        var machine = await key.ReadAsync(client, ct).ConfigureAwait(false);
        using var retiredRoot = new CloudProjection.Pins();
        if (owned.Phase == "projected")
        {
            if (machine.State != "stopped")
            {
                using (var pins = new CloudProjection.Pins())
                    _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection);
                // Release witness handles before CfUnregisterSyncRoot.
                var response = await client.CallAsync("fs.umount", key.Args(), ct).ConfigureAwait(false);
                ChrixApi.Require(!ChrixApi.Bool(response, "mounted"), "cleanupUnresolved", "Projection detach was not confirmed.");
            }
            // machine.stop detaches its projection. Preserve the durable root through deletion.
            CloudProjection.PinSettingsRoot(retiredRoot, owned);
            owned = Advance(owned, owned with { Phase = "detached" });
        }
        else if (owned.Phase == "detached") CloudProjection.PinSettingsRoot(retiredRoot, owned);
        if (machine.State != "stopped")
        {
            var stopped = MachineState.Parse(await client.CallAsync("machine.stop", key.Args(), ct).ConfigureAwait(false));
            ChrixApi.Require(stopped.Key == key && stopped.State == "stopped", "cleanupUnresolved", "Child shutdown was not confirmed.");
        }
        var deleted = await client.CallAsync("machine.delete", key.Args(), ct).ConfigureAwait(false);
        ChrixApi.Require(ChrixApi.Bool(deleted, "deleted"), "cleanupUnresolved", "Child deletion was not confirmed.");
        // Do not recursively delete a former projected path: hydrated files or an unrelated
        // remount may be present. Host-owned lifecycle metadata is separate from those files.
        journal.Forget(owned);
    }

    internal static void VerifyReceipt(JsonElement result, OwnedView owned)
    {
        ChrixApi.Shape(result, "mounted", "backend", "name", "instanceId", "path", "hostPath");
        ChrixApi.Require(ChrixApi.Bool(result, "mounted") && ChrixApi.Text(result, "name") == owned.Name &&
            ChrixApi.Text(result, "instanceId") == owned.InstanceId && ChrixApi.Text(result, "path") == owned.GuestRoot &&
            CloudProjection.HostPath(ChrixApi.Text(result, "hostPath")) == owned.View && ChrixApi.Text(result, "backend") == "cloudfiles",
            "bindingInvalid", "The daemon returned an alternate or unverified workspace projection.");
    }

    private static Dictionary<string, JsonElement> Candidate(MachineState state)
    {
        var candidate = state.Configuration();
        foreach (string name in new[] { "network.egress", "hostCommands", "shares", "ports", "sharedMemory", "computeBridge" })
            candidate.Add("chrix." + name, ChrixApi.Element(Array.Empty<string>()));
        return candidate;
    }

    internal static async Task RequireNoHostAttachments(MachineClient client, MachineKey key, CancellationToken ct)
    {
        // Empty lists do not prove offline. The workspaceProjection guarantee is enforced
        // by the daemon at fork/start and mount, and prevents reconfiguration while projected.
        // Independently reject any host authorities reported by the supported read APIs.
        foreach (var (feature, method, field) in new[]
        {
            ("hostPermissions", "permissions.get", "grants"), ("hostShares", "share.list", "shares"), ("portForward", "port.list", "ports"),
        })
        {
            if (!client.Supports(feature)) continue;
            var result = await client.CallAsync(method, key.Args(), ct).ConfigureAwait(false);
            ChrixApi.Require(ChrixApi.List(result, field, 256).Length == 0 && !result.TryGetProperty("cursor", out _),
                "grantInvalid", "The Chrix workspace template or child has host authority; a v1 workspace must be authority-free.");
        }
    }

    private static async Task VerifyGuestWorktree(MachineClient client, MachineKey child, string root, string commit, Action guard, CancellationToken ct)
    {
        // Fixed guest argv, CWD supplied separately. Guest Git is never executed on the host.
        using var capture = new ProbeOutput();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        string[] argv = ["/usr/bin/git", "--no-optional-locks", "rev-parse", "--show-toplevel", "HEAD^{commit}"];
        var result = await GuestCommand.RunAsync(client, child, argv, root, 20000, Stopwatch.GetTimestamp(), guard,
            capture, ct, deadline.Token, setup.Token, prepare: token => GuestCommand.VerifyDirectoryAsync(client, child, root, token)).ConfigureAwait(false);
        ChrixApi.Require(!result.TimedOut && result.ExitCode == 0 && capture.Stdout.ToArray().AsSpan().SequenceEqual(ChrixApi.Utf8.GetBytes(root + "\n" + commit + "\n")),
            "workspaceNotReady", "Guest worktree root or base commit differs from the host build.");
    }

    private sealed class ProbeOutput : ISessionCommandOutput, IDisposable
    {
        internal MemoryStream Stdout { get; } = new();
        public void Dispose() => Stdout.Dispose();
        public ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (channel == SessionCommandChannel.Stdout)
            {
                ChrixApi.Require(bytes.Length + Stdout.Length <= 8192, "workspaceNotReady", "Guest worktree verification output exceeded its bound.");
                Stdout.Write(bytes.Span);
            }
            return ValueTask.CompletedTask;
        }
    }

    private static byte[] WitnessBytes(OwnedView owned) => ChrixApi.Utf8.GetBytes(owned.WitnessId + "\n" + owned.InstanceId + "\n");

    private static async Task WriteWitness(MachineClient client, OwnedView owned, Action guard, CancellationToken ct)
    {
        var key = owned.Binding.Machine;
        var bytes = WitnessBytes(owned);
        using var send = CancellationTokenSource.CreateLinkedTokenSource(ct);
        send.CancelAfter(TimeSpan.FromSeconds(12));
        var (id, pipe) = await client.OpenStreamAsync("upload", send.Token).ConfigureAwait(false);
        Task<JsonElement>? write = null;
        try
        {
            await GuestCommand.VerifyDirectoryAsync(client, key, owned.GuestRoot, send.Token).ConfigureAwait(false);
            guard();
            send.Token.ThrowIfCancellationRequested();
            write = client.CallAsync("fs.write", key.Args(("path", owned.GuestRoot + "/" + owned.Witness),
                ("streamId", id), ("overwrite", false), ("expectedBytes", bytes.Length)), send.Token);
            try { await pipe.WriteAsync(bytes, send.Token).ConfigureAwait(false); }
            finally { pipe.Dispose(); }
            var result = await write.ConfigureAwait(false);
            ChrixApi.Require(ChrixApi.Number(result, "bytesWritten") == bytes.Length, "workspaceNotReady", "Guest projection witness was not written.");
        }
        finally
        {
            pipe.Dispose();
            if (write is not { IsCompletedSuccessfully: true })
            {
                send.Cancel();
                if (write is not null) GuestCommand.ObserveFault(write);
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await GuestCommand.CloseAsync(client, id, release.Token).ConfigureAwait(false);
            }
        }
    }

    private static async Task ReadWitness(string view, OwnedView owned, CancellationToken ct)
    {
        await using var file = new FileStream(Path.Join(view, owned.Witness), FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            256, FileOptions.Asynchronous);
        var expected = WitnessBytes(owned);
        var data = new byte[expected.Length + 1];
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(TimeSpan.FromSeconds(8));
        int count = await file.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, cancellationToken: read.Token).ConfigureAwait(false);
        ChrixApi.Require(count == expected.Length && data.AsSpan(0, count).SequenceEqual(expected), "workspaceNotReady", "The projected guest file did not round-trip.");
    }
}
