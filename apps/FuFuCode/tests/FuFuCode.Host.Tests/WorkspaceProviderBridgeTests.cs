using Fumo.Extensions;
using Fumo;
using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using Fumo.Kernel.Services;

namespace FuFuCode.Host.Tests;

internal static class WorkspaceProviderBridgeTests
{
    private const string ProviderId = "settings-fixture";
    private const string TargetId = "fixture-instance";
    private const string StoppedScope = "stoppedMachine";
    private const string ReadOnly = ProviderId + ".readOnly";
    private const string Limit = ProviderId + ".limit";
    private const string Implicit = ProviderId + ".implicit";
    private const string Missing = ProviderId + ".missing";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Console.WriteLine("SKIP workspace-provider bridge requires a supported managed directory identity");
            return;
        }
        var checks = new Checks();
        await using var fixture = await Fixture.CreateAsync();
        var manager = fixture.Runtime.Hub.Manager;
        var pool = OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(fixture.Root)!).DriveFormat == "NTFS"
            ? await ProjectionPoolTests.PrepareAsync(fixture, checks) : WorkspacePool.For(fixture.Layout.Root);
        var view = Path.Combine(pool.Views, Guid.NewGuid().ToString("N")[..10]);
        var marker = view + ".exec-lease";
        var metadata = view + ".json";
        var provider = new Provider();
        var locks = new PermissionLockStore(fixture.Layout.Root, fixture.ProjectDirectory);
        locks.ExtensionKeys.Register(ExtensionManifest.Parse("""
            {"sdk":2,"id":"settings-fixture","name":"Fixture","version":"1.0.0","fumo":"Fixture.dll",
             "permissionKeys":[
                 {"key":"settings-fixture.limit","title":"Limit","schema":{"type":"integer","minimum":1,"maximum":32},"defaultValue":4,"boundMode":"range","feature":"limits","valueScopes":["stoppedMachine"]},
                 {"key":"settings-fixture.implicit","title":"Implicit","schema":{"type":"boolean"},"defaultValue":true,"boundMode":"valueEnum","feature":"limits","valueScopes":["stoppedMachine"]},
                 {"key":"settings-fixture.readOnly","title":"Read only","schema":{"type":"boolean"},"defaultValue":true,"boundMode":"valueEnum","feature":"limits","valueScopes":["stoppedMachine"]},
                 {"key":"settings-fixture.missing","title":"Missing","schema":{"type":"integer"},"defaultValue":8,"boundMode":"range","feature":"limits","valueScopes":["stoppedMachine"]}
             ]}
            """));
        var identity = new WorkspaceIdentity(fixture.ProjectDirectory, null, new string('a', 40), null, view);
        var record = new WorkspaceRecord(identity, "chat", ProviderId, fixture.ProjectDirectory, Path.Combine(fixture.Root, "git"),
            new(Path.Combine(fixture.Root, "git")), [], true)
        {
            RequiresSessionExecution = true,
            ExecutionProviderId = ProviderId,
            ExecutionIntentProviderId = ProviderId,
            ExecutionBinding = Element(new { instance = TargetId })
        };

        Directory.CreateDirectory(view);
        try
        {
            File.WriteAllBytes(marker, []);
            File.WriteAllText(metadata, JsonSerializer.Serialize(record, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var services = fixture.Runtime.Extensions.Services;
            await using var registration = await services.RegisterAsync(new(ProviderId,
                [new(typeof(IWorkspaceForkProvider), ServiceCardinality.Collection),
                 new(typeof(ISessionSandboxExecutionService), ServiceCardinality.Collection),
                 new(typeof(IExtensionPermissionHandler), ServiceCardinality.Collection)], [], [], (scope, _) =>
                {
                    scope.Provide<IWorkspaceForkProvider>(provider);
                    scope.Provide<ISessionSandboxExecutionService>(provider);
                    scope.Provide<IExtensionPermissionHandler>(provider);
                    return ValueTask.CompletedTask;
                }));
            await using var owner = await fixture.ConnectAsync("provider-window-owner");
            await using var other = await fixture.ConnectAsync("provider-window-other");
            checks.Check(owner.Welcome.WorkspaceProviderSettings, "FumoHost advertises workspace settings transport");

            var original = manager.BindKernel;
            manager.BindKernel = (project, session) =>
            {
                var binding = original(project, session);
                return binding with { Host = binding.Host with { Workspace = view, WorkspaceIdentity = identity } };
            };
            HostSessionInfo sessionInfo;
            try
            {
                manager.SetProjectTrustDecision(fixture.ProjectDirectory, ProjectTrustDecision.Trust);
                sessionInfo = await owner.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                    new HostCreateArgs(fixture.ProjectDirectory, ExecutionMode: "full", CheckpointsMode: "off"));
            }
            finally { manager.BindKernel = original; }
            var sessionId = sessionInfo.Id;
            var epoch = await Subscribe(owner, sessionId);
            var query = new HostWorkspaceProviderReadArgs(sessionId, epoch, ProviderId) { Scope = StoppedScope };

            await Refused(() => other.RequestAsync(HostProtocol.Ops.WorkspaceProviderRead, query), "No current subscribed");
            await Refused(() => owner.RequestAsync(HostProtocol.Ops.WorkspaceProviderRead,
                query with { SessionEpoch = new string('0', 32) }), "context changed");
            using (var duplicate = JsonDocument.Parse($$"""{"sessionId":"{{sessionId}}","sessionEpoch":"{{epoch}}","extensionId":"{{ProviderId}}","extensionId":"{{ProviderId}}"}"""))
                await Refused(() => owner.RequestAsync(HostProtocol.Ops.WorkspaceProviderRead, duplicate.RootElement), "repeated");

            checks.Check(await Read(owner, query with { Scope = null }) is null,
                "stopped settings do not make the disconnected projection ready");
            checks.Check(await Read(owner, query with { Scope = "unattested" }) is null,
                "a caller-selected scope requires the materializer's attestation");
            provider.ReplacementTarget = "another-instance";
            checks.Check(await Read(owner, query) is null, "settings attestation cannot redirect the workspace to another target");
            provider.ReplacementTarget = null;
            provider.Atomic = false;
            var readOnly = await Observe(owner);
            checks.Check(readOnly.WritableKeys.Count == 0, "an older or non-atomic provider is read-only");
            await Refused(() => Submit(owner, readOnly), "No matching workspace observation");
            provider.Atomic = true;

            var observed = await Observe(owner);
            checks.Check(observed is { TargetId: TargetId, Scope: StoppedScope, ObservationRevision: "rev-0" } &&
                observed.WritableKeys.ToHashSet(StringComparer.Ordinal).SetEquals([Limit, Implicit]) &&
                observed.Settings.Single(e => e.Key == Limit) is { ValueStatus: "observed", Value: JsonElement amount } && amount.GetInt32() == 3 &&
                observed.Settings.Single(e => e.Key == Missing) is { ValueStatus: "unknown", Value: null },
                "observation distinguishes atomic keys, ordinary observed keys and manifest defaults");
            var route = new WorkspaceService(fixture.Layout.Root, services).PinExecution(view, identity);
            var rejected = await checks.CapturesAsync<SessionExecutionException>(() => route.ExecuteAsync(sessionId,
                new SessionCommandRequest("fixture", "not executed", view, null, 1000), new UnexpectedOutput(),
                () => throw new CheckFailed("a settings-only attachment reached execution policy check"),
                _ => throw new CheckFailed("a settings-only attachment entered the execution provider"), CancellationToken.None).AsTask());
            checks.Check(rejected?.Reason == "workspaceNotReady", "stopped settings never satisfy the execution pin");
            checks.Equal(epoch, await Subscribe(other, sessionId), "the same live session may have two subscriptions");
            await Refused(() => Submit(other, observed), "No matching workspace observation");
            await Refused(() => owner.RequestAsync<PolicyMutationResult>(HostProtocol.Ops.WorkspaceProviderApply,
                Proposal(observed) with { TargetId = "another-instance" }), "No matching workspace observation");
            await Refused(() => owner.RequestAsync<PolicyMutationResult>(HostProtocol.Ops.WorkspaceProviderApply,
                Proposal(observed) with { Scope = "machine" }), "No matching workspace observation");
            checks.Check(!(await owner.RequestAsync<PolicyMutationResult>(HostProtocol.Ops.WorkspaceProviderApply,
                    Proposal(observed) with { Requested = new Dictionary<string, JsonElement> { [ReadOnly] = Element(false) } })).Success && provider.ApplyCalls == 0,
                "an observed but non-atomic key is never dispatched");
            provider.IncludeReadOnly = true;
            checks.Check(!(await Submit(owner, await Observe(owner))).Success && provider.ApplyCalls == 0,
                "a plan cannot add a non-atomic side effect");
            provider.IncludeReadOnly = false;

            observed = await Observe(owner);
            checks.Check(locks.SetHumanLocked(Implicit, true).Success, "lock only in isolated fixture data root");
            provider.IncludeImplicit = true;
            checks.Check(!(await Submit(owner, observed)).Success && provider.ApplyCalls == 0,
                "a locked implicit change prevents even entering the handler");
            await Refused(() => Submit(owner, observed), "No matching workspace observation");
            checks.Check(locks.ClearHuman(Implicit).Success, "clear only the isolated fixture lock");
            provider.IncludeImplicit = false;

            observed = await Observe(owner);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeGuard = async ct => { entered.TrySetResult(); await resume.Task.WaitAsync(Deadline, ct); };
            var pending = Submit(owner, observed);
            try
            {
                await entered.Task.WaitAsync(Deadline);
                await owner.RequestAsync(HostProtocol.Ops.WorkspaceProviderDiscard, new HostWorkspaceProviderDiscardArgs(sessionId, epoch))
                    .WaitAsync(Deadline);
            }
            finally { resume.TrySetResult(); }
            checks.Check(!(await pending).Success && provider.Applied == 0, "a discarded context cannot consume the host Guard");
            provider.BeforeGuard = _ =>
            {
                if (!locks.SetHumanLocked(Limit, true).Success) throw new InvalidOperationException("fixture lock write failed");
                return Task.CompletedTask;
            };
            checks.Check(!(await Submit(owner, await Observe(owner))).Success && provider.ApplyCalls == 2 && provider.Applied == 0,
                "Guard re-resolves policy immediately before dispatch");
            provider.BeforeGuard = null;
            checks.Check(locks.ClearHuman(Limit).Success, "restore fixture policy");
            checks.Check(locks.SetHuman(Limit, new LockSpec(PermissionLockState.Bounded, Element(new { minimum = 3, maximum = 4 }))).Success,
                "install a fixture resource bound");
            var bounded = await Observe(owner);
            checks.Check(bounded.Settings.Single(e => e.Key == Limit) is { Locked: false, Bound: not null } &&
                !(await Submit(owner, bounded)).Success && provider.ApplyCalls == 2,
                "a bounded observation reports the range and denies an out-of-range value before dispatch");
            checks.Check((await Submit(owner, await Observe(owner), 4)).Success && provider.Applied == 1,
                "a candidate inside the same bound is accepted");
            checks.Check(locks.ClearHuman(Limit).Success, "remove the fixture bound");
            provider.SkipGuard = true;
            checks.Check(!(await Submit(owner, await Observe(owner))).Success, "an unguarded success reply is rejected");
            provider.SkipGuard = false;
            checks.Check((await Submit(owner, await Observe(owner))).Success && provider.Applied == 2,
                "an otherwise free, supported proposal changes only the observed target");

            observed = await Observe(owner);
            var beforeStale = provider.ApplyCalls;
            provider.PeerChanges++;
            checks.Check(!(await Submit(owner, observed)).Success && provider.ApplyCalls == beforeStale,
                "a newer daemon revision invalidates a proposal for the same instance before dispatch");

            observed = await Observe(owner);
            await owner.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(sessionId));
            await Subscribe(owner, sessionId);
            await Refused(() => Submit(owner, observed), "No matching workspace observation");
            await using var remote = await RemoteSession.OpenAsync(fixture.RemoteOptions("provider-page"), sessionId);
            var state = await remote.ReadWorkspaceProviderAsync(ProviderId, StoppedScope, CancellationToken.None) ?? throw new CheckFailed("remote provider read");
            await remote.DiscardWorkspaceProviderObservationAsync();
            checks.Check(!(await remote.ApplyWorkspaceProviderSettingsAsync(state, Proposal(state).Requested)).Success && provider.Applied == 2,
                "retained RemoteSession cannot use a discarded observation");

            var local = await fixture.CreateSessionAsync(other);
            var localEpoch = await Subscribe(other, local.Id);
            checks.Check(await Read(other, query with { SessionId = local.Id, SessionEpoch = localEpoch }) is null,
                "an unbound session does not borrow a provider from another session");

            async Task<HostWorkspaceProviderState> Observe(FumoHostClient client) =>
                await Read(client, query) ?? throw new CheckFailed("no live provider observation in fixture");

            async Task Refused(Func<Task> call, string reason) =>
                checks.Check((await checks.CapturesAsync<HostRequestException>(call))?.Error.Contains(reason, StringComparison.Ordinal) == true, reason);
        }
        finally
        {
            File.Delete(metadata);
            File.Delete(marker);
            Directory.Delete(view, recursive: true);
        }
    }

    private static async Task<string> Subscribe(FumoHostClient client, string sessionId) =>
        (await client.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(sessionId))).Epoch;

    private static async Task<HostWorkspaceProviderState?> Read(FumoHostClient client, HostWorkspaceProviderReadArgs query) =>
        (await client.RequestAsync<HostWorkspaceProviderReadResult>(HostProtocol.Ops.WorkspaceProviderRead, query)).State;

    private static Task<PolicyMutationResult> Submit(FumoHostClient client, HostWorkspaceProviderState state, int value = 5) =>
        client.RequestAsync<PolicyMutationResult>(HostProtocol.Ops.WorkspaceProviderApply, Proposal(state, value));

    private static HostWorkspaceProviderApplyArgs Proposal(HostWorkspaceProviderState o, int value = 5) => new(o.SessionId, o.SessionEpoch,
        o.ProviderId, o.ExtensionId, o.TargetId, o.Scope, o.SubscriptionStamp, o.ObservationRevision!,
        new Dictionary<string, JsonElement> { [Limit] = Element(value) });

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);

    private sealed class UnexpectedOutput : ISessionCommandOutput
    {
        public ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
            throw new CheckFailed("a settings-only attachment emitted command output");
    }

    private sealed class Provider : IWorkspaceForkProvider, ISessionSandboxExecutionService, IWorkspaceSettingsPermissionHandler
    {
        public string Name => WorkspaceProviderBridgeTests.ProviderId;
        public string ProviderId => Name;
        public string ExtensionId => Name;
        public bool RequiresSessionExecution => true;
        public string ExpectedExecutionProviderId => ProviderId;
        public SessionExecutionAvailability Availability => new(true);
        public bool Atomic { get; set; }
        public string? ReplacementTarget { get; set; }
        public bool IncludeReadOnly { get; set; }
        public bool IncludeImplicit { get; set; }
        public bool SkipGuard { get; set; }
        public Func<CancellationToken, Task>? BeforeGuard { get; set; }
        public int ApplyCalls { get; private set; }
        public int Applied { get; private set; }
        public int PeerChanges { get; set; }
        private string Revision => "rev-" + (Applied + PeerChanges);
        private int _value = 3;

        public void VerifyExecutionWorkspace(WorkspaceRecord r) =>
            throw new SessionExecutionException("workspaceNotReady", "The fixture guest projection is detached.");

        public WorkspacePermissionBinding? GetExecutionPermissionBinding(WorkspaceRecord r) =>
            new(ExtensionId, r.ExecutionBinding!.Value.GetProperty("instance").GetString()!);

        public WorkspacePermissionBinding? VerifySettingsPermissionBinding(WorkspaceRecord r, string scope) =>
            scope == StoppedScope && GetExecutionPermissionBinding(r) is { } owner
                ? new(owner.ExtensionId, ReplacementTarget ?? owner.TargetId, scope) : null;

        public IReadOnlyList<string> GetAtomicallyWritableSettings(ExtensionPermissionTarget target,
            ExtensionPermissionSnapshot observation) => Atomic && target.Scope == StoppedScope ? [Limit, Implicit] : [];
        public Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild build, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(WorkspacePool pool, WorkspaceRecord r, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<SessionCommandResult> ExecuteAsync(SessionExecutionContext context, SessionCommandRequest request,
            ISessionCommandOutput output, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<ExtensionPermissionSnapshot?> ReadAsync(ExtensionPermissionTarget target, CancellationToken ct) =>
            ValueTask.FromResult<ExtensionPermissionSnapshot?>(new(Revision,
                new Dictionary<string, JsonElement> { [Limit] = Element(_value), [Implicit] = Element(true), [ReadOnly] = Element(true) }));

        public ValueTask<IReadOnlyDictionary<string, JsonElement>> PlanAsync(ExtensionPermissionTarget target,
            string expectedRevision, IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct)
        {
            var complete = requested.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            if (IncludeImplicit) complete.Add(Implicit, Element(false));
            if (IncludeReadOnly) complete.Add(ReadOnly, Element(false));
            return ValueTask.FromResult<IReadOnlyDictionary<string, JsonElement>>(complete);
        }

        public async ValueTask<PolicyMutationResult> ApplyAsync(ExtensionPermissionTarget target,
            string expectedRevision, IReadOnlyDictionary<string, JsonElement> candidate, Action beforeDispatch, CancellationToken ct)
        {
            ApplyCalls++;
            if (BeforeGuard is { } before) await before(ct);
            if (SkipGuard) return new(true, "fixture returned without dispatch evidence");
            if (expectedRevision != Revision) return new(false, "fixture revision changed");
            beforeDispatch();
            _value = candidate[Limit].GetInt32();
            Applied++;
            return new(true, "applied");
        }
    }
}
