// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Text.Json;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Chrix.App;

internal sealed partial class ChrixWorkspacePage
{
    internal const int SharedReconcileDelayMs = 600;

    private sealed record SharedPlan(ManagementRoute Route, CancellationTokenSource Source, HostWorkspaceProviderState Observation,
        long ObservationVersion, long SessionVersion, ChrixMachineIdentity Bound, IReadOnlyList<SharedLockCheck> Checks);

    private sealed class MachineProbe(MachineClient client, MachineState machine) : IAsyncDisposable
    {
        internal MachineClient Client { get; } = client;
        internal MachineState Machine { get; } = machine;
        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    /// <summary>Evaluate one shared-view mutation against the current verified host authority.
    /// The returned guard revalidates the exact target, observation, session and durable lock
    /// layers synchronously immediately before the SDK dispatch; a denial throws and is never
    /// retried or substituted. Settings channels stay on the owning window host (P2).</summary>
    internal async Task<Action> AuthorizeSharedMutationAsync(ChrixUiMutation mutation, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        var (route, source, observed, bound) = RequireSharedAuthority();
        string method = mutation.Method;

        // Typed settings stay with the P2 host bridge: the shared view must not dispatch them.
        switch (method)
        {
            case "machine.configure":
            case "events.configure":
            case "wayland.configure":
                throw SharedMutationRules.Deny("Machine settings are decided by the owning window host; the shared view dispatches no settings write.");
        }

        if (method == "machine.create")
        {
            if (mutation.Machine is not null) throw SharedMutationRules.Deny("A creation request must not carry a machine identity.");
        }
        else if (mutation.Machine is not { } requested || requested != bound)
            throw SharedMutationRules.Deny("The shared-view request is not bound to the verified workspace instance.");

        var wire = new SharedWire(mutation.Parameters);

        await using var probe = await ProbeBoundAsync(route, source, bound, cancellationToken).ConfigureAwait(true);
        var machine = probe.Machine;
        var client = probe.Client;

        // Dual-end consistency: the host observation must still describe the live machine.
        if (ChrixApi.IsMachineRevision(observed.ObservationRevision) &&
            (machine.Revision is null || machine.Revision != observed.ObservationRevision))
        {
            RequestHostRevalidate();
            throw SharedMutationRules.Deny("The host observation predates the current machine configuration; it is being revalidated.");
        }
        DemandObservedValues(observed, machine);
        if ((observed.Scope == ChrixApi.StoppedSettingsScope) != (machine.State == "stopped"))
        {
            RequestHostRevalidate();
            throw SharedMutationRules.Deny("The host observation scope does not match the current machine state; it is being revalidated.");
        }

        SharedLockCheck[] checks;
        switch (method)
        {
            case "machine.create":
            {
                checks = AuthorizeCreate(wire, observed, route, bound, client);
                break;
            }
            case "machine.start":
            case "machine.stop":
            case "machine.delete":
            {
                wire.Allow("name", "expectedId");
                DemandBoundWire(wire, bound);
                if (method == "machine.start")
                {
                    if (machine.State is not ("stopped" or "failed")) throw SharedMutationRules.Deny("Start requires a stopped machine.");
                    if (machine.Live && !client.Supports("liveFork")) throw SharedMutationRules.Deny("A live machine requires the liveFork capability.");
                }
                else if (method == "machine.stop")
                {
                    if (machine.State is not ("running" or "paused")) throw SharedMutationRules.Deny("Stop requires a running machine.");
                }
                else if (machine.State is not ("stopped" or "failed"))
                    throw SharedMutationRules.Deny("Delete requires a stopped machine.");
                checks = [];
                break;
            }
            case "snapshot.checkpoint":
            {
                wire.Allow("name", "expectedId", "tag", "kind");
                DemandBoundWire(wire, bound);
                DemandName(wire.RequiredString("tag", 40), "checkpoint tag");
                DemandCapture(wire.RequiredString("kind", 8), machine, client);
                checks = [];
                break;
            }
            case "snapshot.fork":
            {
                wire.Allow("name", "expectedId", "target", "kind", "tag");
                DemandBoundWire(wire, bound);
                DemandTarget(wire.RequiredString("target", 40), bound);
                DemandCapture(wire.RequiredString("kind", 8), machine, client);
                if (wire.OptionalString("tag", 40) is { } tag) DemandName(tag, "checkpoint tag");
                // The fork child inherits the exact source configuration, so the complete
                // newMachine candidate is evaluable against the current session locks.
                checks = DemandInherited(observed, route, machine);
                break;
            }
            case "snapshot.restore":
            {
                wire.Allow("name", "expectedId", "tag", "target", "onPortConflict");
                DemandBoundWire(wire, bound);
                string tag = wire.RequiredString("tag", 40);
                DemandName(tag, "checkpoint tag");
                DemandTarget(wire.RequiredString("target", 40), bound);
                if (wire.OptionalString("onPortConflict", 16) is { } conflict && conflict is not ("fail" or "allocate"))
                    throw SharedMutationRules.Deny("Unknown port conflict behaviour.");
                if (!client.Supports("snapshots")) throw SharedMutationRules.Deny("This daemon does not advertise snapshots.");
                using var review = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, source.Token);
                review.CancelAfter(TimeSpan.FromSeconds(8));
                var checkpoint = await FindCheckpointAsync(client, bound, tag, review.Token).ConfigureAwait(true);
                if (checkpoint is null) throw SharedMutationRules.Deny("The checkpoint is not present on the bound machine.");
                if (checkpoint.Value.Kind == "live" && !client.Supports("liveFork"))
                    throw SharedMutationRules.Deny("A live restore requires the liveFork capability.");
                checks = DemandRestored(observed, route, checkpoint.Value);
                break;
            }
            case "snapshot.drop":
            {
                wire.Allow("name", "expectedId", "tag");
                DemandBoundWire(wire, bound);
                DemandName(wire.RequiredString("tag", 40), "checkpoint tag");
                if (!client.Supports("snapshots")) throw SharedMutationRules.Deny("This daemon does not advertise snapshots.");
                checks = [];
                break;
            }
            case "pty.open":
            {
                wire.Allow("name", "expectedId", "cols", "rows", "stdin", "stdout");
                DemandBoundWire(wire, bound);
                _ = wire.RequiredInt("cols", 1, 65535);
                _ = wire.RequiredInt("rows", 1, 65535);
                if (!SharedMutationRules.IsStream(wire.RequiredString("stdin", 128)) ||
                    !SharedMutationRules.IsStream(wire.RequiredString("stdout", 128)))
                    throw SharedMutationRules.Deny("The terminal streams are not valid reservation identifiers.");
                if (machine.State != "running") throw SharedMutationRules.Deny("A guest terminal requires a running machine.");
                if (!client.Supports("pty")) throw SharedMutationRules.Deny("This daemon does not advertise pty.");
                checks = [];
                break;
            }
            default:
                throw SharedMutationRules.Deny("The shared view cannot dispatch this Chrix method.");
        }

        return GuardShared(new(route, source, observed, observationVersion, Volatile.Read(ref sessionVersion), bound, checks));
    }

    private SharedLockCheck[] AuthorizeCreate(SharedWire wire, HostWorkspaceProviderState observed, ManagementRoute route,
        ChrixMachineIdentity bound, MachineClient client)
    {
        wire.Allow("name", "arch", "image", "cpus", "ramMiB", "live");
        string name = wire.RequiredString("name", 40);
        DemandName(name, "machine name");
        if (name == bound.Name) throw SharedMutationRules.Deny("A new machine must not reuse the bound instance's name.");
        string arch = wire.OptionalString("arch", 16) ?? "amd64";
        if (arch is not ("amd64" or "arm64")) throw SharedMutationRules.Deny("Unknown guest architecture.");
        if (arch == "arm64" && !client.Supports("arch.arm64"))
            throw SharedMutationRules.Deny("This daemon does not advertise arm64 guests.");
        string image = wire.OptionalString("image", 128) ?? "default";
        if (!SharedMutationRules.IsImage(image)) throw SharedMutationRules.Deny("Invalid guest image identifier.");
        int cpus = wire.OptionalInt("cpus", 1, 8) ?? 1;
        int ram = wire.OptionalInt("ramMiB", 48, 8192) ?? 512;
        bool live = wire.OptionalBool("live") ?? false;
        if (live && !client.Supports("liveFork")) throw SharedMutationRules.Deny("A live machine requires the liveFork capability.");
        var candidate = new List<(string Key, JsonElement Value)>
        {
            (SharedMutationRules.Arch, ChrixApi.Element(arch)),
            (SharedMutationRules.Image, ChrixApi.Element(image)),
            (SharedMutationRules.Cpus, ChrixApi.Element(cpus)),
            (SharedMutationRules.RamMiB, ChrixApi.Element(ram)),
            (SharedMutationRules.Live, ChrixApi.Element(live)),
        };
        foreach (string key in SharedMutationRules.NewMachineAuthorityKeys)
            candidate.Add((key, ChrixApi.Element(Array.Empty<string>())));
        return DemandCandidate(observed, route, candidate);
    }

    private SharedLockCheck[] DemandCandidate(HostWorkspaceProviderState observed, ManagementRoute route,
        IEnumerable<(string Key, JsonElement Value)> candidate) => candidate
        .Select(item => SharedMutationRules.Demand(observed.Settings, routes, route, item.Key, item.Value, "newMachine"))
        .ToArray();

    private SharedLockCheck[] DemandInherited(HostWorkspaceProviderState observed, ManagementRoute route, MachineState machine)
    {
        var candidate = new List<(string Key, JsonElement Value)>
        {
            (SharedMutationRules.Arch, ChrixApi.Element(machine.Arch)),
            (SharedMutationRules.Image, ChrixApi.Element(machine.Image)),
            (SharedMutationRules.Cpus, ChrixApi.Element(machine.Cpus)),
            (SharedMutationRules.RamMiB, ChrixApi.Element(machine.RamMiB)),
            (SharedMutationRules.Live, ChrixApi.Element(machine.Live)),
        };
        foreach (string key in SharedMutationRules.NewMachineAuthorityKeys)
            candidate.Add((key, ChrixApi.Element(Array.Empty<string>())));
        return DemandCandidate(observed, route, candidate);
    }

    private SharedLockCheck[] DemandRestored(HostWorkspaceProviderState observed, ManagementRoute route,
        (string Tag, string Arch, string Kind) checkpoint)
    {
        var checks = new List<SharedLockCheck>
        {
            SharedMutationRules.Demand(observed.Settings, routes, route, SharedMutationRules.Arch,
                ChrixApi.Element(checkpoint.Arch), "newMachine"),
        };
        foreach (string key in new[] { SharedMutationRules.Cpus, SharedMutationRules.RamMiB, SharedMutationRules.Live })
            checks.Add(SharedMutationRules.DemandUnconstrained(observed.Settings, routes, route, key, "newMachine"));
        foreach (string key in SharedMutationRules.NewMachineAuthorityKeys)
            checks.Add(SharedMutationRules.Demand(observed.Settings, routes, route, key, ChrixApi.Element(Array.Empty<string>()), "newMachine"));
        return checks.ToArray();
    }

    private static void DemandBoundWire(SharedWire wire, ChrixMachineIdentity bound)
    {
        if (wire.RequiredString("name", 40) != bound.Name || wire.RequiredString("expectedId", 32) != bound.InstanceId)
            throw SharedMutationRules.Deny("The request does not name the exact verified bound instance.");
    }

    private static void DemandName(string value, string what)
    {
        if (!SharedMutationRules.IsName(value)) throw SharedMutationRules.Deny($"Invalid {what}.");
    }

    private static void DemandTarget(string target, ChrixMachineIdentity bound)
    {
        DemandName(target, "branch target name");
        if (target == bound.Name) throw SharedMutationRules.Deny("A branch must create a different machine name.");
    }

    private static void DemandCapture(string kind, MachineState machine, MachineClient client)
    {
        if (!client.Supports("snapshots")) throw SharedMutationRules.Deny("This daemon does not advertise snapshots.");
        if (kind == "cold")
        {
            if (machine.State != "stopped") throw SharedMutationRules.Deny("A cold capture requires a stopped machine.");
        }
        else if (kind == "live")
        {
            if (!client.Supports("liveFork") || !machine.Live || machine.State != "running")
                throw SharedMutationRules.Deny("A live capture requires a running live machine and the liveFork capability.");
        }
        else throw SharedMutationRules.Deny("Unknown checkpoint kind.");
    }

    private static void DemandObservedValues(HostWorkspaceProviderState observed, MachineState machine)
    {
        foreach (var entry in observed.Settings)
        {
            if (entry.ValueStatus != "observed") continue;
            bool match = entry.Key switch
            {
                SharedMutationRules.Cpus => ReadNumber(entry.Value) == machine.Cpus,
                SharedMutationRules.RamMiB => ReadNumber(entry.Value) == machine.RamMiB,
                SharedMutationRules.Live => ReadBool(entry.Value) == machine.Live,
                _ => true,
            };
            if (!match) throw SharedMutationRules.Deny("The host observation values disagree with the current machine.");
        }
    }

    private static int? ReadNumber(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out int number) => number,
        int number => number,
        _ => null,
    };

    private static bool? ReadBool(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        bool flag => flag,
        _ => null,
    };

    private static async Task<(string Tag, string Arch, string Kind)?> FindCheckpointAsync(MachineClient client,
        ChrixMachineIdentity bound, string tag, CancellationToken ct)
    {
        string? cursor = null;
        for (int page = 0; page < 4; ++page)
        {
            object request = cursor is null
                ? new { name = bound.Name, expectedId = bound.InstanceId, limit = 64 }
                : new { name = bound.Name, expectedId = bound.InstanceId, cursor, limit = 64 };
            var reply = await client.CallAsync("snapshot.list", request, ct).ConfigureAwait(true);
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("snapshots", out var rows) ||
                rows.ValueKind != JsonValueKind.Array) throw SharedMutationRules.Deny("Invalid checkpoint list result.");
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) throw SharedMutationRules.Deny("Invalid checkpoint row.");
                if (!row.TryGetProperty("tag", out var rowTag) || rowTag.ValueKind != JsonValueKind.String)
                    throw SharedMutationRules.Deny("Invalid checkpoint tag.");
                if (rowTag.GetString() != tag) continue;
                string arch = row.TryGetProperty("arch", out var archValue) && archValue.ValueKind == JsonValueKind.String
                    ? archValue.GetString() ?? "" : "";
                string kind = row.TryGetProperty("kind", out var kindValue) && kindValue.ValueKind == JsonValueKind.String
                    ? kindValue.GetString() ?? "" : "";
                if (arch is not ("amd64" or "arm64") || kind is not ("cold" or "live"))
                    throw SharedMutationRules.Deny("Invalid checkpoint topology.");
                return (tag, arch, kind);
            }
            cursor = reply.TryGetProperty("cursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (cursor is null) return null;
            if (cursor.Length is 0 or > 512) throw SharedMutationRules.Deny("Invalid checkpoint page cursor.");
        }
        return null;
    }

    private (ManagementRoute Route, CancellationTokenSource Source, HostWorkspaceProviderState Observation, ChrixMachineIdentity Bound)
        RequireSharedAuthority()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed || isolated || stopping.IsCancellationRequested || !ready || !inventoryReady || !attached || occluded ||
            reading || submitting || session is not { } bridge || watcher is not { } source || source.IsCancellationRequested ||
            pin is not { } route || route.Machine is not { } owner || observation is not { } observed ||
            visibleOwner is not { } bound || observationVersion != Volatile.Read(ref sessionVersion) ||
            owner != bound || observed.TargetId != bound.InstanceId ||
            !WorkspaceSessionLocks.Matches(bridge, route, observed))
            throw SharedMutationRules.Deny("The shared view has no verified host authority for this request.");
        return (route, source, observed, bound);
    }

    private async Task<MachineProbe> ProbeBoundAsync(ManagementRoute route, CancellationTokenSource source,
        ChrixMachineIdentity bound, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, source.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(8));
        var pinned = route;
        var client = await Task.Run(() => routes.ConnectAsync(pinned, linked.Token), linked.Token).ConfigureAwait(true);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            if (!Current(source) || !ready || !inventoryReady || !ReferenceEquals(pin, pinned))
                throw SharedMutationRules.Deny("The workspace route changed while the request was being verified.");
            var reply = await client.CallAsync("machine.get",
                new { name = bound.Name, expectedId = bound.InstanceId }, linked.Token).ConfigureAwait(true);
            var state = MachineState.Parse(reply);
            if (state.Key.Name != bound.Name || state.Key.InstanceId != bound.InstanceId ||
                (client.Supports(ChrixApi.MachineRevision) && state.Revision is null))
                throw SharedMutationRules.Deny("The bound machine identity or revision could not be verified.");
            return new MachineProbe(client, state);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(true);
            throw;
        }
    }

    private void RequestHostRevalidate()
    {
        if (disposed || watcher is null || stopping.IsCancellationRequested) return;
        readNext = true;
        reconcileNotBefore = 0;
    }

    private Action GuardShared(SharedPlan plan)
    {
        int used = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref used, 1) != 0)
                throw new InvalidOperationException("This shared-view authorization was already consumed.");
            Dispatcher.UIThread.VerifyAccess();
            if (disposed || isolated || stopping.IsCancellationRequested || !ready || !inventoryReady || !attached || occluded ||
                reading || submitting || session is not { } bridge || !ReferenceEquals(watcher, plan.Source) ||
                plan.Source.IsCancellationRequested || !ReferenceEquals(pin, plan.Route) || visibleOwner != plan.Bound ||
                !ReferenceEquals(observation, plan.Observation) || observationVersion != plan.ObservationVersion ||
                Volatile.Read(ref sessionVersion) != plan.SessionVersion ||
                !WorkspaceSessionLocks.Matches(bridge, plan.Route, plan.Observation))
                throw SharedMutationRules.Deny("The shared-view target or host observation changed; the request was not dispatched.");
            try { routes.Verify(plan.Route); }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { throw SharedMutationRules.Deny("The workspace route could not be revalidated; the request was not dispatched."); }
            foreach (var check in plan.Checks)
            {
                var now = routes.ResolveLock(plan.Route, check.Key);
                if (SharedMutationRules.Signature(now) != check.Signature ||
                    (check.Value is { } value ? !now.Allows(value) : !now.IsFree))
                    throw SharedMutationRules.Deny("The permission lock decision changed; the request was not dispatched.");
            }
            // After an authorized dispatch the owning host observation is re-read so the App
            // face and the shared view describe the same machine state (dual-end consistency).
            readNext = true;
            reconcileNotBefore = Environment.TickCount64 + SharedReconcileDelayMs;
        };
    }
}
