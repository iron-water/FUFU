// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Extensions;
using Fumo;
using Fumo.Kernel;
using System.IO.Pipes;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Extensions.Chrix;

internal static partial class Program
{
    private static async Task VerifyResourceRevision(CancellationToken ct)
    {
        var before = new string('a', 64);
        var after = new string('b', 64);
        var upper = before.ToUpperInvariant();
        var pipe = "chrix-settings-test-" + Guid.NewGuid().ToString("N");
        var scratch = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "revision-" + Guid.NewGuid().ToString("N"))).FullName;
        var previousPipe = Environment.GetEnvironmentVariable("CHRIX_PIPE");
        Environment.SetEnvironmentVariable("CHRIX_PIPE", pipe);
        try
        {
            string view = CloudProjection.HostPath(Path.Combine(scratch, "0123456789"));
            DirectoryStamp root;
            using (var pins = new CloudProjection.Pins()) root = CloudProjection.Reserve(pins, view);
            // Synthetic stopped-workspace record: a real local NTFS identity, deliberately
            // no connected Cloud Files provider and no current witness to hydrate or execute.
            var journal = new WorkspaceJournal(Path.Combine(scratch, "extension-data"));
            var planned = new OwnedView(view, pipe, Machine.Name, Binding.GuestRoot, Guid.NewGuid().ToString("N"), "planned");
            var child = planned with { Phase = "child", InstanceId = Machine.InstanceId };
            var mounting = child with { Phase = "mounting" };
            journal.Begin(planned);
            journal.Save(planned, child);
            journal.Save(child, mounting);
            journal.Save(mounting, mounting with { Phase = "projected",
                Projection = new(root, root with { Low = root.Low == 1 ? 2ul : 1ul }) });
            var workspace = new WorkspaceIdentity(scratch, "settings-fixture", null, null, view);
            var target = new ExtensionPermissionTarget("chrix", "session", workspace, Machine.InstanceId, "stoppedMachine", Binding.Value);
            var provider = new ChrixWorkspaceProvider(journal);
            var record = new WorkspaceRecord(workspace, "chat", "chrix", "fixture", "git", new("git"), [], true)
            { ExecutionProviderId = "chrix", ExecutionBinding = Binding.Value };
            Check(provider.GetExecutionPermissionBinding(record)?.Scope == "machine" &&
                provider.VerifySettingsPermissionBinding(record, "stoppedMachine") == new WorkspacePermissionBinding("chrix", Machine.InstanceId, "stoppedMachine"),
                "stopped settings attest independent of guest execution; owner and execution scope remain pinned");
            // The settings-only scope is attested with the durable root pin alone; it must never
            // widen into execution or guest file access without the connected Cloud Files proof.
            Check(provider.VerifySettingsPermissionBinding(record, "machine") == null &&
                Refuses(() => provider.VerifySettingsPermissionBinding(record with { Retired = true }, "stoppedMachine")) &&
                Refuses(() => provider.VerifySettingsPermissionBinding(record with { Ready = false }, "stoppedMachine")),
                "only the durable ready stopped-machine view attests the settings-only scope");
            Check(Refuses(() => provider.VerifyExecutionWorkspace(record)) &&
                Refuses(() => provider.VerifyExecutionDirectory(record, view)),
                "a stopped-machine settings attestation never authorizes guest execution or files");
            Environment.SetEnvironmentVariable("CHRIX_PIPE", pipe + "-changed");
            try { Refused(() => provider.VerifySettingsPermissionBinding(record, "stoppedMachine"), "bindingInvalid"); }
            finally { Environment.SetEnvironmentVariable("CHRIX_PIPE", pipe); }
            var settings = new ChrixPermissions(journal);
            var snapshot = await One(before, gets: 2, token => settings.ReadAsync(target, token));
            Check(snapshot != null && snapshot.Revision == before && snapshot.Values[ChrixPermissions.Cpus].GetInt32() == 1 &&
                snapshot.Values[ChrixPermissions.RamMiB].GetInt32() == 512 &&
                settings.GetAtomicallyWritableSettings(target, snapshot).SequenceEqual(new[] { ChrixPermissions.Cpus, ChrixPermissions.RamMiB }),
                "same-receipt observed CPU/RAM and negotiated revision; other keys not writable");
            var old = await One(null, gets: 2, token => settings.ReadAsync(target, token), negotiated: false);
            Check(old != null && old.Revision.StartsWith("observation:", StringComparison.Ordinal) &&
                settings.GetAtomicallyWritableSettings(target, old).Count == 0, "old daemon is read-only");
            Check(await One(null, gets: 1, token => settings.ReadAsync(target, token)) == null &&
                await One(upper, gets: 1, token => settings.ReadAsync(target, token)) == null, "declared revision must exist and use lower-case hex");

            var request = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [ChrixPermissions.Cpus] = ChrixApi.Element(2) };
            var patch = await One(before, gets: 2, token => settings.PlanAsync(target, before, request, token));
            Check(patch.Count == 1 && patch[ChrixPermissions.Cpus].GetInt32() == 2, "lock plan is the exact immutable CPU patch");
            var ram = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [ChrixPermissions.RamMiB] = ChrixApi.Element(768) };
            var ramPatch = await One(before, gets: 2, token => settings.PlanAsync(target, before, ram, token));
            Check(ramPatch.Count == 1 && ramPatch[ChrixPermissions.RamMiB].GetInt32() == 768, "lock plan is the exact immutable RAM patch");
            int guardCalls = 0;
            Action guard = () => Interlocked.Increment(ref guardCalls);
            var stale = await One(after, gets: 1, token => settings.ApplyAsync(target, before, patch, guard, token));
            var running = await One(before, gets: 1, token => settings.ApplyAsync(target, before, patch, guard, token), state: "running");
            var noChange = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [ChrixPermissions.Cpus] = ChrixApi.Element(1) };
            var unchanged = await One(before, gets: 1, token => settings.ApplyAsync(target, before, noChange, guard, token));
            var oldApply = await One(null, gets: 0, token => settings.ApplyAsync(target, before, patch, guard, token), negotiated: false);
            var wrongScope = await settings.ApplyAsync(target with { Scope = "machine" }, before, patch, guard, ct);
            var live = await settings.ApplyAsync(target, before, new Dictionary<string, JsonElement> { ["chrix.machine.live"] = ChrixApi.Element(true) }, guard, ct);
            var noGuard = await settings.ApplyAsync(target, before, patch, null!, ct);
            var malformed = await settings.ApplyAsync(target, upper, patch, guard, ct);
            var multiPatch = new Dictionary<string, JsonElement>(request) { [ChrixPermissions.RamMiB] = ChrixApi.Element(768) };
            var multi = await settings.ApplyAsync(target, before, multiPatch, guard, ct);
            Check(!stale.Success && !running.Success && !unchanged.Success && !oldApply.Success && !wrongScope.Success &&
                !live.Success && !noGuard.Success && !malformed.Success && !multi.Success && guardCalls == 0,
                "no dispatch without a changed key, stopped scope, matching revision, capability and guard");

            bool refusedByGuard = await One<bool>(before, gets: 1, async token =>
            {
                try
                {
                    await settings.ApplyAsync(target, before, patch, () => throw new UnauthorizedAccessException("fixture tightened lock"), token);
                    return false;
                }
                catch (UnauthorizedAccessException) { return true; }
            });
            Check(refusedByGuard, "final guard denial sends no configure frame");
            var success = await One(before, gets: 1, token => settings.ApplyAsync(target, before, patch, guard, token),
                configure: async (server, call) =>
                {
                    Check(Volatile.Read(ref guardCalls) == 1, "one synchronous guard ran before the configure frame");
                    await Reply(server, call, Receipt(after, 2, 512), ct);
                });
            Check(success.Success && guardCalls == 1, "exact guarded CPU CAS receipt");
            var ramSuccess = await One(before, gets: 1, token => settings.ApplyAsync(target, before, ramPatch, guard, token),
                configureField: "ramMiB", configure: async (server, call) =>
                {
                    Check(Volatile.Read(ref guardCalls) == 2, "separate one-shot RAM guard");
                    await Reply(server, call, Receipt(after, 1, 768), ct);
                });
            Check(ramSuccess.Success && guardCalls == 2, "exact guarded RAM CAS receipt");
            var conflict = await One(before, gets: 1, token => settings.ApplyAsync(target, before, patch, guard, token),
                configure: async (server, call) =>
                {
                    Check(Volatile.Read(ref guardCalls) == 3, "guard precedes failed CAS too");
                    await Error(server, call, -32005, ct);
                });
            Check(!conflict.Success && guardCalls == 3, "server stale revision is not replayed");

            Directory.Move(view, view + "-old");
            Directory.CreateDirectory(view);
            Refused(() => provider.VerifySettingsPermissionBinding(record, "stoppedMachine"), "bindingInvalid");
            Check(await settings.ReadAsync(target, ct) == null, "replacement directory is not re-adopted");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHRIX_PIPE", previousPipe);
            Directory.Delete(scratch, recursive: true);
        }

        static bool Refuses(Action run)
        {
            try { run(); return false; }
            catch (SessionExecutionException e) { return e.Reason is "bindingInvalid" or "capabilityUnavailable"; }
        }

        async Task<T> One<T>(string? revision, int gets, Func<CancellationToken, ValueTask<T>> run, bool negotiated = true,
            string state = "stopped", string configureField = "cpus", Func<NamedPipeServerStream, JsonElement, Task>? configure = null)
        {
            using var server = Pipe(pipe, PipeDirection.InOut);
            var peer = Serve();
            try { return await run(ct); }
            finally { await peer; }

            async Task Serve()
            {
                await server.WaitForConnectionAsync(ct);
                var hello = await Frame(server, ct);
                Check(ChrixApi.Text(hello, "method") == "initialize", "settings fixture negotiates before queries");
                string[] capabilities = negotiated ? ["guestFs", "workspaceProjection", "machineRevision"] : ["guestFs", "workspaceProjection"];
                await Reply(server, hello, new { major = 1, capabilities }, ct);
                for (int i = 0; i < gets; i++)
                {
                    var get = await Frame(server, ct);
                    var args = ChrixApi.Get(get, "params");
                    Check(ChrixApi.Text(get, "method") == "machine.get" && args.EnumerateObject().Count() == 2 &&
                        ChrixApi.Text(args, "name") == Machine.Name && ChrixApi.Text(args, "expectedId") == Machine.InstanceId, "read pins the machine registration");
                    await Reply(server, get, Receipt(revision, 1, 512, state), ct);
                }
                if (configure != null)
                {
                    var call = await Frame(server, ct);
                    var args = ChrixApi.Get(call, "params");
                    Check(ChrixApi.Text(call, "method") == "machine.configure" &&
                        ChrixApi.Text(args, "name") == Machine.Name && ChrixApi.Text(args, "expectedId") == Machine.InstanceId &&
                        ChrixApi.Text(args, "expectedRevision") == before && args.EnumerateObject().Count() == 4 &&
                        ChrixApi.Number(args, configureField) == (configureField == "cpus" ? 2 : 768), "atomic single-resource change, no implicit fields");
                    await configure(server, call);
                }
                Check(await server.ReadAsync(new byte[1], ct) == 0, "no extra or retried settings dispatch after receipt or refusal");
            }
        }

        static object Receipt(string? revision, int cpus, int ramMiB, string state = "stopped")
        {
            var receipt = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["name"] = Machine.Name, ["instanceId"] = Machine.InstanceId, ["arch"] = "amd64", ["image"] = "fixture",
                ["cpus"] = cpus, ["ramMiB"] = ramMiB, ["live"] = false, ["state"] = state,
            };
            if (revision != null) receipt.Add("revision", revision);
            return receipt;
        }
    }
}
