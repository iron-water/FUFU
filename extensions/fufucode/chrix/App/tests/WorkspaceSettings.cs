// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Extensions;
using Fumo.Kernel;
using Fumo.Security;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Extensions.Chrix;
using FuFuCode.Extensions.Chrix.App;

internal static partial class Program
{
    static void Flow(Fixture fixture, string data, string project)
    {
        var rpc = fixture.Observer;
        var owner = new MachineKey("ui-owned", Text(Await(rpc.CallAsync("machine.create", new { name = "ui-owned", cpus = 1 })), "instanceId"));
        var other = new MachineKey("ui-other", Text(Await(rpc.CallAsync("machine.create", new { name = "ui-other", cpus = 4 })), "instanceId"));
        var workspace = new WorkspaceIdentity(project, "test-project", null, null, project);
        var binding = new ChrixBinding(owner, "/work/tree");
        var target = new ExtensionPermissionTarget("chrix", "test-session", workspace, owner.InstanceId, "stoppedMachine", binding.Value);
        const string cpu = ChrixPermissions.Cpus, ram = ChrixPermissions.RamMiB;
        var store = new PermissionLockStore(data, project);
        var host = new KernelHost("app-ui", project) { Agent = new AgentIdentity("app-ui") };
        var catalog = new PermissionCatalogService(new AppSettingsStore(new AppDataLayout(data)), new SecurityPolicyStore(data), host, project,
            projectTrusted: () => true, locks: store, extensionTarget: () => target, extensionDispatcher: new Observation());
        Check(store.SetProject(cpu, new(PermissionLockState.Bounded, Element(new { minimum = 1, maximum = 2 }))).Success, "set fixture bound");
        var entries = Await(catalog.ListEntriesAsync().AsTask());
        var cpuLock = entries.Single(e => e.Key == cpu) with { ValueStatus = "observed", Value = Element(1) };
        var ramLock = entries.Single(e => e.Key == ram) with { ValueStatus = "observed", Value = Element(512) };
        var redacted = cpuLock with { Key = "chrix.shares", LockLayer = "session", Value = "never-display-value",
            Bound = Element(new { @enum = new[] { "never-display-ref" } }) };
        var state = new HostWorkspaceProviderState(target.SessionId, Guid.NewGuid().ToString("N"), "chrix", "chrix", owner.InstanceId,
            "stoppedMachine", Guid.NewGuid().ToString("N"), new string('a', 64), [cpuLock, ramLock, redacted])
        { WritableKeys = [cpu, ram] };
        var pinned = new ManagementRoute(project, project, fixture.Pipe, workspace,
            new OwnedView(project, fixture.Pipe, owner.Name, binding.GuestRoot, Guid.NewGuid().ToString("N"), "projected", owner.InstanceId));
        var routes = new Routes(pinned, fixture.Connect, new WorkspaceMachineRoutes(data, Path.Combine(data, "extensions", "chrix")));
        var bridge = new SessionBridge(project, state with { TargetId = "another-instance" });
        Check(Await(WorkspaceSessionLocks.ReadLocksAsync(bridge, pinned, default)) == null, "wrong instance is not a binding");
        int readBeforeFallback = bridge.Reads;
        bridge.Change(state with { Scope = "machine" });
        bridge.StoppedScopeUnavailable = true;
        var fallback = Await(WorkspaceSessionLocks.ReadLocksAsync(bridge, pinned, default));
        Check(fallback is { State.Scope: "machine", CanPropose: false } && bridge.Reads == readBeforeFallback + 2,
            "unavailable stopped observation falls back once to lock display only");
        bridge.StoppedScopeUnavailable = false;
        bridge.Change(state with { ObservationRevision = null });
        using var page = new ChrixWorkspacePage(routes, default, isolated: false, session: bridge);
        var root = page.View;
        var window = new Window { Content = root, Width = 1200, Height = 820 };
        window.Show();
        page.SetProject(project, useMock: true);
        Dispatcher.UIThread.RunJobs();
        Check(routes.Connects == 0, "mock route opened no control connection");
        Find<Expander>(root, "ChrixLockCard").IsExpanded = true;
        page.SetProject(project, useMock: false);
        Wait(() => HasMachine(root, owner.Name), "bound exact instance via SDK and host observation");
        Check(!HasMachine(root, "ui-other"), "other machines masked by default");
        var rows = Find<ListBox>(root, "ChrixHostLocks");
        Check(rows.Items.Count == 3 && rows.Items.Any(x => x?.ToString()?.Contains("Bounded · session · 1 permitted") == true) &&
            rows.Items.All(x => x?.ToString()?.Contains("never-display") != true), "redacted live lock projection");
        var cpuInput = Find<TextBox>(root, "ChrixHostCpus");
        var ramInput = Find<TextBox>(root, "ChrixHostRamMiB");
        var apply = Find<Button>(root, "ChrixApplyHostSettings");
        Check(!cpuInput.IsEnabled && !ramInput.IsEnabled && !apply.IsEnabled, "null machine revision forbids proposals");

        // P5 shared Settings page: the host policy adapter projects only the exact bound
        // instance's current observation and never starts a second host bridge read.
        int readsBeforeShared = bridge.Reads;
        Select(root, owner.Name);
        Find<TabControl>(root, "ManagementPages").SelectedIndex = 7;
        var sharedLocks = Find<ListBox>(root, "WorkspaceLocks");
        Wait(() => sharedLocks.Items.Count == 3 && Label(root, "LockState") == UiStatus("settings.locks_present"),
            "shared P5 Settings page receives host-observed locks through the policy adapter");
        var sharedRows = sharedLocks.Items.Cast<object?>().Select(x => x?.ToString() ?? "").ToArray();
        Check(sharedRows.Any(x => x.Contains("chrix.machine.cpus", StringComparison.Ordinal) &&
                x.Contains("Bounded", StringComparison.Ordinal) && x.Contains("min 1", StringComparison.Ordinal) &&
                x.Contains("max 2", StringComparison.Ordinal)) &&
            sharedRows.Any(x => x.Contains("1 permitted value(s)", StringComparison.Ordinal)) &&
            sharedRows.All(x => !x.Contains("never-display", StringComparison.Ordinal)),
            "policy lock projection keeps layered bounds and hides sensitive values");
        Check(bridge.Reads == readsBeforeShared, "shared lock reads never start a host observation");

        Find<CheckBox>(root, "ShowAll").IsChecked = true;
        Wait(() => HasMachine(root, "ui-other"), "explicit all-machines inventory");
        _ = Await(rpc.CallAsync("machine.create", new { name = "ui-event", cpus = 1 }));
        Wait(() => fixture.Received("machine.created", "ui-event") && HasMachine(root, "ui-event"),
            "P7 events.item notification reconciles the shared view inventory");
        Select(root, "ui-other");
        Find<TabControl>(root, "ManagementPages").SelectedIndex = 7;
        Wait(() => sharedLocks.Items.Count == 0 && Label(root, "LockState") == UiStatus("settings.locks_none"),
            "foreign selection never receives bound-instance lock decisions");
        var applyConfiguration = Find<Button>(root, "ApplyConfiguration");
        Wait(() => applyConfiguration.IsEnabled, "shared view defers mutation authority to the host policy");
        Find<TextBox>(root, "ConfigCpus").Text = "2";
        Dispatcher.UIThread.RunJobs();
        ExpectDenied(root, "ApplyConfiguration", "shared-view mutation is refused by the App host policy");
        Check(Cpus(rpc, "ui-other") == 4, "refused shared-view mutation never reached the daemon");
        Find<CheckBox>(root, "ShowAll").IsChecked = false;
        Wait(() => !HasMachine(root, "ui-other") && !HasMachine(root, "ui-event"), "workspace mask restored");

        bridge.Change(state);
        Wait(() => cpuInput.IsEnabled && ramInput.IsEnabled, "bounded CPU and free RAM have atomic observations");
        cpuInput.Text = "3";
        Check(!apply.IsEnabled && bridge.Applies == 0, "observed bound rejects a proposal without dispatch");
        bridge.OnApply = (proposed, _) =>
        {
            Check(proposed.Count == 1 && proposed[cpu].GetInt32() == 2, "exact bounded CPU proposal");
            catalog.AuthorizeExtensionMutation(target, proposed)(); // actual governance behind a fixture bridge
            bridge.Next = state with { ObservationRevision = new string('b', 64),
                Settings = [cpuLock with { Value = Element(2) }, ramLock, redacted] };
            return Task.FromResult(new PolicyMutationResult(true, "fixture only"));
        };
        var original = bridge.Latest;
        cpuInput.Text = "2";
        ramInput.Text = "768";
        Check(!apply.IsEnabled, "one changed key per observed stamp");
        ramInput.Text = "512";
        Click(root, "ChrixApplyHostSettings");
        Wait(() => cpuInput.IsEnabled && cpuInput.Text == "2" && ramInput.Text == "512", "post-CPU re-read, not optimistic UI state");
        Check(bridge.Applies == 1 && ReferenceEquals(bridge.Applied, original) && bridge.Latest?.SubscriptionStamp != original?.SubscriptionStamp,
            "original observation is single-use and refreshed after the host receipt");
        bridge.OnApply = (proposed, _) =>
        {
            Check(proposed.Count == 1 && proposed[ram].GetInt32() == 768, "exact free RAM proposal");
            catalog.AuthorizeExtensionMutation(target, proposed)();
            bridge.Next = state with { ObservationRevision = new string('c', 64),
                Settings = [cpuLock with { Value = Element(2) }, ramLock with { Value = Element(768) }, redacted] };
            return Task.FromResult(new PolicyMutationResult(true, "fixture only"));
        };
        ramInput.Text = "768";
        Click(root, "ChrixApplyHostSettings");
        Wait(() => bridge.Applies == 2 && ramInput.IsEnabled && ramInput.Text == "768", "separate RAM proposal consumes the new observation");
        Check(Cpus(rpc, owner.Name) == 1 && Cpus(rpc, "ui-other") == 4, "App sent no direct configure to the SDK");

        // The stale display is not authorization: the current host lock now refuses.
        Check(store.SetProject(cpu, new(PermissionLockState.Bounded, Element(new { minimum = 2, maximum = 2 }))).Success, "tighten the host bound");
        bridge.OnApply = (proposal, _) =>
        {
            try { catalog.AuthorizeExtensionMutation(target, proposal)(); }
            catch (UnauthorizedAccessException) { return Task.FromResult(new PolicyMutationResult(false, "host lock")); }
            throw new InvalidOperationException("expected the newer host lock to reject");
        };
        int reads = bridge.Reads;
        cpuInput.Text = "1";
        Click(root, "ChrixApplyHostSettings");
        Wait(() => bridge.Applies == 3 && bridge.Reads > reads && Label(root, "ChrixSettingsResult").Contains("未确认"),
            "denial refreshes actual state, not the proposal");

        var late = new TaskCompletionSource<HostWorkspaceProviderState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        reads = bridge.Reads;
        bridge.Pending = late.Task;
        Click(root, "ChrixReadHostLocks");
        Wait(() => bridge.Reads > reads, "old subscription has a pending read");
        bridge.Change(state with { TargetId = "wrong-owner-after-switch" });
        Check(rows.Items.Count == 0 && !apply.IsEnabled, "context change invalidates displayed locks and proposal immediately");
        late.SetResult(state);
        Wait(() => Label(root, "ChrixLockSource").Contains("未返回"), "late observation is discarded; no persistent fallback");
        Check(rows.Items.Count == 0 && !HasMachine(root, owner.Name) && bridge.Applies == 3, "no old write or binding adopted");

        bridge.Change(state);
        Wait(() => HasMachine(root, owner.Name), "revalidation observes the current hosted instance");
        page.Hide();
        Check(!apply.IsEnabled && !page.IsVisible, "hide retires the observation");
        page.Show();
        Wait(() => HasMachine(root, owner.Name), "resume revalidates owned route and host observation");

        // P6 Wayland host: the App composes WaylandWorkspaceHost + WaylandPresentationPresenter.
        // Display approval is limited to the exact bound instance of the verified route.
        var ownerWayland = Await(rpc.CallAsync("wayland.configure",
            new { name = owner.Name, expectedId = owner.InstanceId, enabled = true, clipboardText = false }));
        var otherWayland = Await(rpc.CallAsync("wayland.configure",
            new { name = other.Name, expectedId = other.InstanceId, enabled = true, clipboardText = false }));
        Check(Text(ownerWayland, "state") == "waiting" && Text(otherWayland, "state") == "waiting", "fixture display preferences enabled");
        _ = Await(rpc.CallAsync("machine.start", new { name = owner.Name, expectedId = owner.InstanceId }));
        _ = Await(rpc.CallAsync("machine.start", new { name = other.Name, expectedId = other.InstanceId }));
        Wait(() => HasMachine(root, owner.Name), "started bound machine stays in the masked inventory");
        using (var broker = new WaylandBroker(owner.InstanceId))
        {
            Select(root, owner.Name);
            Find<TabControl>(root, "ManagementPages").SelectedIndex = 8;
            Wait(() => Find<Button>(root, "AttachDisplay").IsEnabled, "bound running machine is eligible for the P6 display lease");
            Click(root, "AttachDisplay");
            var display = Find<ContentControl>(root, "LinuxApplicationsHost");
            var detach = Find<Button>(root, "DetachDisplay");
            Wait(() => display.Content is Control && detach.IsEnabled && !Find<Button>(root, "AttachDisplay").IsEnabled,
                "approved bound instance attaches the P6 presenter through the broker pipe");
            Check(broker.Attached == 1, "presenter acquired one broker-issued lease for the bound instance");
            Click(root, "DetachDisplay");
            Wait(() => display.Content is null && !detach.IsEnabled && broker.Detached == 1,
                "detach releases the P6 display lease");

            Find<CheckBox>(root, "ShowAll").IsChecked = true;
            Wait(() => HasMachine(root, "ui-other"), "foreign running machine appears only as inventory");
            Select(root, "ui-other");
            Find<TabControl>(root, "ManagementPages").SelectedIndex = 8;
            Wait(() => Find<Button>(root, "AttachDisplay").IsEnabled, "foreign machine is attach-eligible by inventory only");
            int attachedBefore = broker.Attached;
            ExpectDenied(root, "AttachDisplay", "display policy refuses the foreign instance before any broker exchange", "WaylandPresenterState");
            Check(display.Content is null && !detach.IsEnabled && broker.Attached == attachedBefore,
                "foreign display attempt never reached the broker endpoint");
            Find<CheckBox>(root, "ShowAll").IsChecked = false;
            Wait(() => !HasMachine(root, "ui-other"), "workspace mask restored after display refusal");
        }

        routes.Projected = false;
        Wait(() => Label(root, "ChrixWorkspaceRoute").Contains("投影已断开") && ramInput.IsEnabled,
            "disconnected workspace still gets its stopped settings from the owning window");
        Check(!HasMachine(root, owner.Name), "projected management inventory stops on disconnect");
        int detachedConnects = routes.Connects;
        bridge.OnApply = (proposed, _) =>
        {
            Check(proposed.Count == 1 && proposed[ram].GetInt32() == 768, "detached page proposes just the changed RAM");
            catalog.AuthorizeExtensionMutation(target, proposed)();
            bridge.Next = state with { ObservationRevision = new string('d', 64), Settings = [cpuLock, ramLock with { Value = Element(768) }] };
            return Task.FromResult(new PolicyMutationResult(true, "fixture only"));
        };
        var detachedObservation = bridge.Latest;
        ramInput.Text = "768";
        Click(root, "ChrixApplyHostSettings");
        Wait(() => bridge.Applies == 4 && ramInput.IsEnabled && ramInput.Text == "768", "detached settings refresh after the host applies");
        Check(ReferenceEquals(bridge.Applied, detachedObservation) && routes.Connects == detachedConnects,
            "detached App submits the exact observation to its host without connecting to chrixd");

        routes.Active = pinned with { Pipe = "different-host-selected-endpoint" };
        Wait(() => Label(root, "ChrixWorkspaceRoute").Contains("不可核验"), "route loss after connect fails closed");
        Check(!HasMachine(root, owner.Name) && !apply.IsEnabled, "never retarget stale binding or offer a write");
        window.Close();
    }

    /// <summary>Fixture broker endpoint for chrix-&lt;instanceId&gt;. It only performs the
    /// length-prefixed wayland-present attach/detach exchange: grant issuance for a
    /// policy-approved instance and an empty acknowledgement for lease release.</summary>
    sealed class WaylandBroker : IDisposable
    {
        readonly CancellationTokenSource stop = new();
        readonly string instanceId;
        readonly Task loop;
        readonly Guid lease = Guid.NewGuid();
        int attached, detached;

        internal WaylandBroker(string instanceId)
        {
            this.instanceId = instanceId;
            loop = Task.Run(ServeAsync);
        }

        internal int Attached => Volatile.Read(ref attached);
        internal int Detached => Volatile.Read(ref detached);

        async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var server = new NamedPipeServerStream("chrix-" + instanceId, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                    await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                    byte[] request = await ReadFrameAsync(server, stop.Token).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(request);
                    string op = document.RootElement.GetProperty("Op").GetString() ?? "";
                    string path = document.RootElement.GetProperty("Path").GetString() ?? "";
                    string base64 = "";
                    if (op == "wayland-present" && path == "attach")
                    {
                        Interlocked.Increment(ref attached);
                        var grant = new Dictionary<string, object?>
                        {
                            ["InstanceId"] = instanceId, ["RunId"] = Guid.NewGuid().ToString("N"),
                            ["ResourceSession"] = Guid.NewGuid(), ["Lease"] = lease,
                            ["LeaseGeneration"] = 1, ["ClipboardText"] = false,
                        };
                        base64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(grant));
                    }
                    else if (op == "wayland-present" && path == "detach:" + lease.ToString("N"))
                        Interlocked.Increment(ref detached);
                    byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["Exit"] = 0, ["Base64"] = base64 });
                    await WriteFrameAsync(server, reply, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or JsonException
                or InvalidOperationException or KeyNotFoundException) { }
        }

        static async Task<byte[]> ReadFrameAsync(Stream pipe, CancellationToken ct)
        {
            byte[] prefix = new byte[4];
            await pipe.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            if (length > 262144) throw new IOException("oversize fixture frame");
            byte[] data = new byte[length];
            await pipe.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            return data;
        }

        static async Task WriteFrameAsync(Stream pipe, byte[] data, CancellationToken ct)
        {
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)data.Length);
            await pipe.WriteAsync(prefix, ct).ConfigureAwait(false);
            await pipe.WriteAsync(data, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            stop.Cancel();
            try { loop.Wait(2000); } catch (AggregateException) { }
            stop.Dispose();
        }
    }

    sealed class SessionBridge(string project, HostWorkspaceProviderState initial) : IWorkspaceSessionBridge
    {
        internal HostWorkspaceProviderState Next = initial;
        internal HostWorkspaceProviderState? Latest, Applied;
        internal Func<IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<PolicyMutationResult>>? OnApply;
        internal Task<HostWorkspaceProviderState?>? Pending;
        internal int Reads, Applies;
        internal bool StoppedScopeUnavailable;
        private int generation;
        public string ProjectPath => project;
        public string SessionId => Next.SessionId;
        public string? ProjectId => null;
        public string? CurrentModel => null;
        public string? BackendName => null;
        public bool IsMock => false;
        public bool IsChatPage => true;
        public bool IsSettingsPage => false;
        public event Action? ContextChanged;
        public event Action? TurnSettled { add { } remove { } }
        internal void Change(HostWorkspaceProviderState next)
        {
            ++generation;
            Pending = null;
            Latest = null;
            Next = next;
            ContextChanged?.Invoke();
        }
        public Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, CancellationToken ct = default) =>
            ReadWorkspaceProviderAsync(extensionId, null, ct);
        public async Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, string? scope, CancellationToken ct)
        {
            Check(extensionId == "chrix" && (scope is null or "stoppedMachine"), "only the owning provider's declarations are requested");
            ct.ThrowIfCancellationRequested();
            ++Reads;
            int epoch = generation;
            HostWorkspaceProviderState? value = null;
            if (scope is null || !StoppedScopeUnavailable)
                value = Pending is { } late ? await late : Next with { SubscriptionStamp = Guid.NewGuid().ToString("N") };
            if (epoch == generation && !ct.IsCancellationRequested) Latest = value;
            return value; // fixture deliberately lets a late reply reach the page
        }
        public Task<PolicyMutationResult> ApplyWorkspaceProviderSettingsAsync(HostWorkspaceProviderState expected,
            IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Check(ReferenceEquals(expected, Latest) && expected.ObservationRevision != null, "exact latest observation and revision required");
            Applied = expected;
            Latest = null;
            ++Applies;
            return OnApply?.Invoke(requested, ct) ?? throw new InvalidOperationException("unexpected settings proposal");
        }
        public Task<ChangeRangeReport> QueryWorkspaceChangesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChangeRangeReport> QuerySessionWritesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> InsertChatReferenceAsync(string text, string? imagePath = null) => throw new NotSupportedException();
        public void NotifyTimeline(string message) => throw new NotSupportedException();
        public Task<bool> ConfirmActionAsync(string title, string message, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ShowReadOnlyFileAsync(string path, int line = 1) => throw new NotSupportedException();
        public Task<string?> PickSavePathAsync(string title, string suggestedFileName, string? defaultExtension = null,
            string? fileTypeName = null, IReadOnlyList<string>? patterns = null) => throw new NotSupportedException();
        public Task CopyTextAsync(string text) => throw new NotSupportedException();
        public void OpenExternal(string pathOrUrl) => throw new NotSupportedException();
        public bool IsExtensionAvailable(string extensionId) => extensionId == "chrix";
        public IReadOnlyList<HostDiagramRendererInfo> HostDiagrams => [];
        public Task<HostDiagramRenderResult?> RenderHostDiagramAsync(HostDiagramRenderArgs args, CancellationToken ct = default) => throw new NotSupportedException();
        public Control CreateMarkdownView(string markdown, string? basePath = null) => throw new NotSupportedException();
        public void ShowImageLightbox(Control owner, Control? source, string filePath) => throw new NotSupportedException();
    }
}
