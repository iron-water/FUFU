// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Extensions.Chrix;
using FuFuCode.Extensions.Chrix.App;

internal static partial class Program
{
    internal const string SharedCapabilities =
        "guestFs,workspaceProjection,machineRevision,events,kernelEvents,resourceBudgets,wayland,execAsync,pty,snapshots,liveFork";

    sealed class ScopeHolder { internal volatile string Scope = "stoppedMachine"; }

    static void OpenTab(Control root, int index)
    {
        Find<TabControl>(root, "ManagementPages").SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
    }

    static void WaitIdle(Control root) =>
        Wait(() => Find<Button>(root, "ChrixReadHostLocks").IsEnabled, "host observation refresh idle");

    static bool MachineExists(MachineClient rpc, string name)
    {
        try
        {
            Await(rpc.CallAsync("machine.get", new { name }));
            return true;
        }
        catch (Exception error) when (error is not TimeoutException) { return false; }
    }

    static JsonElement ReadMachine(MachineClient rpc, string name) => Await(rpc.CallAsync("machine.get", new { name }));

    /// <summary>Shared-view mutation flow against the real P2 lock layers: bound creation,
    /// guest terminal, checkpoints, fork, fork-tree switching and dual-end status refresh.
    /// Locks are real project-layer decisions read by the real PermissionLockStore and the
    /// projected session observation comes from the real PermissionCatalogService.</summary>
    static void SharedFlow(Fixture fixture, string data, string project)
    {
        var rpc = fixture.Observer;
        var created = Await(rpc.CallAsync("machine.create", new { name = "ui-bound", cpus = 1, ramMiB = 512, live = true }));
        var owner = new MachineKey("ui-bound", Text(created, "instanceId"));
        var workspace = new WorkspaceIdentity(project, "test-project", null, null, project);
        var binding = new ChrixBinding(owner, "/work/tree");
        var target = new ExtensionPermissionTarget("chrix", "test-session", workspace, owner.InstanceId, "stoppedMachine", binding.Value);
        const string cpu = ChrixPermissions.Cpus, ram = ChrixPermissions.RamMiB, liveKey = "chrix.machine.live",
            egress = "chrix.network.egress";
        var store = new PermissionLockStore(data, project);
        foreach (var key in new[] { cpu, ram, liveKey, egress }) _ = store.ClearProject(key);
        Check(store.SetProject(cpu, new(PermissionLockState.Bounded, Element(new { minimum = 1, maximum = 2 }))).Success,
            "set fixture CPU bound 1..2");
        var host = new KernelHost("app-ui", project) { Agent = new AgentIdentity("app-ui") };
        var scope = new ScopeHolder();
        var catalog = new PermissionCatalogService(new AppSettingsStore(new AppDataLayout(data)), new SecurityPolicyStore(data), host, project,
            projectTrusted: () => true, locks: store,
            extensionTarget: () => target with { Scope = scope.Scope }, extensionDispatcher: new Observation());
        var pinned = new ManagementRoute(project, project, fixture.Pipe, workspace,
            new OwnedView(project, fixture.Pipe, owner.Name, binding.GuestRoot, Guid.NewGuid().ToString("N"), "projected", owner.InstanceId));
        var routes = new Routes(pinned, fixture.Connect, new WorkspaceMachineRoutes(data, Path.Combine(data, "extensions", "chrix")));
        var bridge = new MutationBridge(project, "test-session", rpc, catalog, scope, new ChrixMachineIdentity(owner.Name, owner.InstanceId));
        using var page = new ChrixWorkspacePage(routes, default, isolated: false, session: bridge);
        var root = page.View;
        var window = new Window { Content = root, Width = 1280, Height = 900 };
        window.Show();
        page.SetProject(project, useMock: true);
        Dispatcher.UIThread.RunJobs();
        Check(routes.Connects == 0, "mock route opened no control connection");
        Find<Expander>(root, "ChrixLockCard").IsExpanded = true;
        page.SetProject(project, useMock: false);
        Wait(() => HasMachine(root, "ui-bound"), "P5 binding created from the verified host observation");
        Wait(() => Label(root, "ConnectionState").Contains("events + reconciliation", StringComparison.Ordinal),
            "shared P5 view negotiated the P7 event subscription over the advertised capability");
        WaitIdle(root);

        // 1. Bound creation: the complete newMachine candidate (explicit fields + declared
        // defaults + implicit empty authority lists) is evaluated against the session locks.
        OpenTab(root, 0);
        Find<TextBox>(root, "CreateName").Text = "ui-too-big";
        Find<TextBox>(root, "CreateCpus").Text = "4";
        Find<TextBox>(root, "CreateRam").Text = "512";
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "CPU bound denies an oversized create");
        Check(!MachineExists(rpc, "ui-too-big"), "denied create dispatched no machine.create");
        WaitIdle(root);
        Find<TextBox>(root, "CreateCpus").Text = "2";
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Machine created", StringComparison.Ordinal), "bounded create accepted");
        var made = ReadMachine(rpc, "ui-too-big");
        Check(made.GetProperty("cpus").GetInt32() == 2 && Text(made, "state") == "stopped", "created machine matches the evaluated candidate");
        Check(!HasMachine(root, "ui-too-big"), "a created machine is not silently bound into the workspace");
        WaitIdle(root);

        // 2. A Locked implicit default refuses every creation until it is cleared.
        Check(store.SetProject(egress, new(PermissionLockState.Locked)).Success, "lock egress");
        Find<TextBox>(root, "CreateName").Text = "ui-egress";
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "a locked implicit default denies creation");
        Check(!MachineExists(rpc, "ui-egress"), "denied implicit-default create dispatched nothing");
        _ = store.ClearProject(egress);
        WaitIdle(root);

        // 3. A boolean enum bound on chrix.machine.live rejects non-live creation and accepts live.
        Check(store.SetProject(liveKey, new(PermissionLockState.Bounded, Element(new { @enum = new[] { true } }))).Success,
            "bound live enum to true");
        Click(root, "ChrixReadHostLocks");
        Wait(() => Find<ListBox>(root, "ChrixHostLocks").Items.Any(i =>
                i?.ToString()?.Contains(liveKey, StringComparison.Ordinal) == true &&
                i?.ToString()?.Contains("1 permitted value(s)", StringComparison.Ordinal) == true),
            "host lock projection shows the live enum bound");
        WaitIdle(root);
        Find<TextBox>(root, "CreateName").Text = "ui-nolive";
        Find<TextBox>(root, "CreateCpus").Text = "1";
        Find<CheckBox>(root, "CreateLive").IsChecked = false;
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "live enum bound denies a non-live create");
        Check(!MachineExists(rpc, "ui-nolive"), "denied non-live create dispatched nothing");
        WaitIdle(root);
        Find<CheckBox>(root, "CreateLive").IsChecked = true;
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Machine created", StringComparison.Ordinal), "live create accepted under the enum bound");
        WaitIdle(root);

        // 4. Bound start: exact instance + expectedId. After dispatch the App-side observation
        // refreshes into the ordinary scope (running) so both ends describe the same state.
        Select(root, "ui-bound");
        OpenTab(root, 0);
        Click(root, "StartMachine");
        Wait(() => Label(root, "SelectedMachine").Contains("Running", StringComparison.Ordinal), "bound machine started through the shared view");
        Wait(() => Label(root, "ChrixLockSource").Contains("只读", StringComparison.Ordinal),
            "running machine observation fell back to the ordinary scope and is read-only");
        Check(!Find<TextBox>(root, "ChrixHostCpus").IsEnabled, "no atomic stopped settings are offered while running");
        WaitIdle(root);

        // 5. Terminal on the bound running machine; a foreign machine is refused before dispatch.
        OpenTab(root, 2);
        Click(root, "OpenTerminal");
        Wait(() => Label(root, "TerminalState").Contains("Guest PTY on ui-bound", StringComparison.Ordinal), "bound machine opens a guest PTY");
        Find<TextBox>(root, "TerminalText").Text = "shared-fixture";
        Click(root, "SendTerminal");
        Click(root, "CloseTerminal");
        Wait(() => Label(root, "TerminalState").Contains("disconnected", StringComparison.Ordinal), "terminal closes on action");
        WaitIdle(root);
        _ = Await(rpc.CallAsync("machine.start", new { name = "ui-too-big" }));
        Find<CheckBox>(root, "ShowAll").IsChecked = true;
        Wait(() => HasMachine(root, "ui-too-big"), "show all reveals the foreign running machine as inventory");
        Select(root, "ui-too-big");
        Wait(() => Label(root, "SelectedMachine").Contains("Running", StringComparison.Ordinal), "foreign machine shown running");
        OpenTab(root, 2);
        Click(root, "OpenTerminal");
        Wait(() => Label(root, "TerminalState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "foreign machine terminal refused by the policy");
        WaitIdle(root);
        Find<CheckBox>(root, "ShowAll").IsChecked = false;
        Wait(() => !HasMachine(root, "ui-too-big"), "workspace mask restored");
        Select(root, "ui-bound");
        Wait(() => Label(root, "SelectedMachine").StartsWith("ui-bound", StringComparison.Ordinal), "bound machine selected");

        // 6. Live checkpoint on the bound running live machine; foreign checkpoints are refused.
        OpenTab(root, 3);
        Find<TextBox>(root, "CheckpointTag").Text = "cap-live";
        Find<CheckBox>(root, "SnapshotLive").IsChecked = true;
        Click(root, "Checkpoint");
        Wait(() => Find<ListBox>(root, "Checkpoints").Items.Any(i => i?.ToString()?.StartsWith("cap-live", StringComparison.Ordinal) == true),
            "live checkpoint listed");
        WaitIdle(root);
        _ = Await(rpc.CallAsync("machine.stop", new { name = "ui-too-big" }));
        Find<CheckBox>(root, "ShowAll").IsChecked = true;
        Wait(() => HasMachine(root, "ui-too-big"), "inventory restored for the foreign cold capture");
        Select(root, "ui-too-big");
        Wait(() => Label(root, "SelectedMachine").Contains("Stopped", StringComparison.Ordinal), "foreign machine stopped for cold capture");
        Find<CheckBox>(root, "SnapshotLive").IsChecked = false;
        Find<TextBox>(root, "CheckpointTag").Text = "cap-foreign";
        Click(root, "Checkpoint");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "foreign checkpoint refused by the policy");
        Check(Await(rpc.CallAsync("snapshot.list", new { name = "ui-too-big" })).GetProperty("snapshots").GetArrayLength() == 0,
            "refused foreign checkpoint dispatched no RPC");
        WaitIdle(root);
        Find<CheckBox>(root, "ShowAll").IsChecked = false;
        Wait(() => !HasMachine(root, "ui-too-big"), "workspace mask restored after the foreign checkpoint refusal");
        Select(root, "ui-bound");

        // 7. Stop returns the observation to the stopped-machine scope: atomic settings are
        // offered again on the App end and a cold checkpoint is accepted on the P5 end.
        OpenTab(root, 0);
        Click(root, "StopMachine");
        Wait(() => Label(root, "SelectedMachine").Contains("Stopped", StringComparison.Ordinal), "bound machine stopped");
        Wait(() => Label(root, "ChrixLockSource").Contains("宿主重新裁决", StringComparison.Ordinal),
            "stopped-machine observation restored in real time");
        Check(Find<TextBox>(root, "ChrixHostCpus").IsEnabled && Find<TextBox>(root, "ChrixHostRamMiB").IsEnabled,
            "atomic stopped-machine observations available again after revalidation");
        WaitIdle(root);
        OpenTab(root, 3);
        Find<CheckBox>(root, "SnapshotLive").IsChecked = false;
        Find<TextBox>(root, "CheckpointTag").Text = "cap-cold";
        Click(root, "Checkpoint");
        Wait(() => Find<ListBox>(root, "Checkpoints").Items.Any(i => i?.ToString()?.StartsWith("cap-cold", StringComparison.Ordinal) == true),
            "cold checkpoint listed");
        WaitIdle(root);

        // 7b. Restore cannot prove the checkpoint's captured topology while a session bound
        // constrains CPU, so the conservative policy refuses it before any dispatch.
        var checkpointList = Find<ListBox>(root, "Checkpoints");
        checkpointList.SelectedItem = checkpointList.Items.Single(i => i?.ToString()?.StartsWith("cap-cold", StringComparison.Ordinal) == true);
        Dispatcher.UIThread.RunJobs();
        Find<TextBox>(root, "BranchName").Text = "ui-restore";
        Click(root, "Restore");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "restore is refused while a bound constrains the unseen captured topology");
        Check(!MachineExists(rpc, "ui-restore"), "refused restore dispatched nothing");
        WaitIdle(root);

        // 8. Cold fork inherits the exact source configuration and is evaluated as a complete
        // newMachine candidate; the child never extends the workspace binding implicitly.
        Find<TextBox>(root, "BranchName").Text = "ui-branch-a";
        Click(root, "Fork");
        Wait(() => Label(root, "OperationState").Contains("Branch ui-branch-a created", StringComparison.Ordinal), "bound fork accepted");
        var child = ReadMachine(rpc, "ui-branch-a");
        Check(Text(child, "state") == "stopped" && child.GetProperty("live").GetBoolean() && child.GetProperty("cpus").GetInt32() == 1,
            "fork child inherited the source configuration");
        Check(!HasMachine(root, "ui-branch-a"), "fork does not implicitly extend the workspace binding");
        WaitIdle(root);

        // 9. A configuration change after the observed revision is a CAS mismatch: the fork is
        // refused, revalidation follows, and the inherited bound violation stays refused.
        string revision = Text(ReadMachine(rpc, "ui-bound"), "revision");
        var configured = Await(rpc.CallAsync("machine.configure",
            new { name = "ui-bound", expectedId = owner.InstanceId, cpus = 3, expectedRevision = revision }));
        string nextRevision = Text(configured, "revision");
        Check(nextRevision != revision, "fixture changed the machine revision");
        Find<TextBox>(root, "BranchName").Text = "ui-branch-b";
        Click(root, "Fork");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "stale observation refuses the fork");
        Check(!MachineExists(rpc, "ui-branch-b"), "stale-observation fork dispatched nothing");
        Wait(() => Find<TextBox>(root, "ChrixHostCpus").Text == "3", "host observation revalidated to the new revision");
        WaitIdle(root);
        Find<CheckBox>(root, "ShowAll").IsChecked = true; Wait(() => HasMachine(root, "ui-too-big"), "refresh scope");
        Find<CheckBox>(root, "ShowAll").IsChecked = false; Wait(() => !HasMachine(root, "ui-too-big"), "refresh scope restored");
        Select(root, "ui-bound");
        Find<TextBox>(root, "BranchName").Text = "ui-branch-b";
        Click(root, "Fork");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "inherited CPU above the session bound stays refused");
        Check(!MachineExists(rpc, "ui-branch-b"), "bound-violating fork dispatched nothing");
        WaitIdle(root);
        var restored = Await(rpc.CallAsync("machine.configure",
            new { name = "ui-bound", expectedId = owner.InstanceId, cpus = 1, expectedRevision = nextRevision }));
        _ = Text(restored, "revision");
        Click(root, "ChrixReadHostLocks");
        Wait(() => Find<TextBox>(root, "ChrixHostCpus").Text == "1", "host observation revalidated after restoring the configuration");
        WaitIdle(root);
        Find<TextBox>(root, "BranchName").Text = "ui-branch-b";
        Click(root, "Fork");
        Wait(() => Label(root, "OperationState").Contains("Branch ui-branch-b created", StringComparison.Ordinal),
            "fork accepted again after the observation was revalidated");
        WaitIdle(root);

        // 10. Fork-tree switching: the branch machine is selected from the visible tree, but
        // authority stays with the exact bound instance (no lock decisions, no mutations).
        Find<CheckBox>(root, "ShowAll").IsChecked = true;
        Wait(() => HasMachine(root, "ui-branch-a") && HasMachine(root, "ui-branch-b"), "branch machines appear as inventory only");
        OpenTab(root, 3);
        Wait(() => Find<ListBox>(root, "BranchTree").Items.Any(i => i?.ToString()?.Contains("ui-branch-a", StringComparison.Ordinal) == true),
            "branch tree lists the fork children in the full view");
        var tree = Find<ListBox>(root, "BranchTree");
        tree.SelectedItem = tree.Items.Single(i => i?.ToString()?.Contains("ui-branch-a", StringComparison.Ordinal) == true);
        Dispatcher.UIThread.RunJobs();
        Click(root, "SwitchBranch");
        Wait(() => Label(root, "SelectedMachine").StartsWith("ui-branch-a", StringComparison.Ordinal), "tree switch selects the branch machine");
        OpenTab(root, 7);
        Wait(() => Find<ListBox>(root, "WorkspaceLocks").Items.Count == 0 &&
                Label(root, "LockState").Contains("did not report locks", StringComparison.Ordinal),
            "foreign branch selection receives no lock decisions");
        OpenTab(root, 0);
        Click(root, "StartMachine");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "tree-switched foreign branch has no mutation authority");
        Check(Text(ReadMachine(rpc, "ui-branch-a"), "state") == "stopped", "denied branch start dispatched nothing");
        WaitIdle(root);
        Select(root, "ui-bound");
        Wait(() => Label(root, "SelectedMachine").StartsWith("ui-bound", StringComparison.Ordinal), "bound machine selected again");
        Find<CheckBox>(root, "ShowAll").IsChecked = false;
        Wait(() => !HasMachine(root, "ui-branch-a") && !HasMachine(root, "ui-branch-b"), "workspace mask restored");
        Select(root, "ui-bound");
        Wait(() => Label(root, "SelectedMachine").StartsWith("ui-bound", StringComparison.Ordinal), "bound machine selected again");

        // 11. A fresh user workspace lock reaches both ends: the App projection, the shared P5
        // lock list and the next shared creation authorization all follow the new decision.
        Check(store.SetProject(cpu, new(PermissionLockState.Bounded, Element(new { minimum = 2, maximum = 2 }))).Success,
            "tighten CPU bound to exactly 2");
        Click(root, "ChrixReadHostLocks");
        Wait(() => Find<ListBox>(root, "ChrixHostLocks").Items.Any(i =>
                i?.ToString()?.Contains(cpu, StringComparison.Ordinal) == true &&
                i?.ToString()?.Contains("min 2", StringComparison.Ordinal) == true &&
                i?.ToString()?.Contains("max 2", StringComparison.Ordinal) == true),
            "host lock projection tightened");
        WaitIdle(root);
        OpenTab(root, 7);
        Wait(() => Find<ListBox>(root, "WorkspaceLocks").Items.Any(i =>
                i?.ToString()?.Contains(cpu, StringComparison.Ordinal) == true &&
                i?.ToString()?.Contains("min 2", StringComparison.Ordinal) == true),
            "shared P5 lock projection follows the new session decision");
        OpenTab(root, 0);
        Find<TextBox>(root, "CreateName").Text = "ui-two";
        Find<TextBox>(root, "CreateCpus").Text = "1";
        Find<CheckBox>(root, "CreateLive").IsChecked = true;
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "tightened bound rejects a lower CPU creation");
        Check(!MachineExists(rpc, "ui-two"), "denied create dispatched nothing");
        WaitIdle(root);
        Find<TextBox>(root, "CreateCpus").Text = "2";
        Click(root, "CreateMachine");
        Wait(() => Label(root, "OperationState").Contains("Machine created", StringComparison.Ordinal), "create accepted at the bounded value");
        WaitIdle(root);

        // 12. Stopped-machine settings still belong to the P2 host bridge: the shared P5
        // configure is refused and never reaches the daemon.
        Select(root, "ui-bound");
        OpenTab(root, 7);
        Find<TextBox>(root, "ConfigCpus").Text = "2";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ApplyConfiguration");
        Wait(() => Label(root, "OperationState").Contains("Host policy did not authorize", StringComparison.Ordinal),
            "shared configure stays refused: settings use the owning window host");
        Check(Cpus(rpc, "ui-bound") == 1, "refused shared configure never reached the daemon");
        WaitIdle(root);

        // 13. A host session context change retires the local binding/observation; the page
        // revalidates from the current session and rebinds only the verified instance.
        int reads = bridge.Reads;
        bridge.Change();
        Wait(() => bridge.Reads > reads, "context change forces a fresh host observation");
        Wait(() => HasMachine(root, "ui-bound") && !HasMachine(root, "ui-branch-b"), "binding re-established from the current observation");
        WaitIdle(root);
        Check(Label(root, "ChrixWorkspaceRoute").Contains("已核验", StringComparison.Ordinal), "route reports the verified session again");
        window.Close();
    }

    /// <summary>Window bridge double: it projects the real PermissionCatalogService decisions
    /// (real PermissionLockStore layers) and, like the host, only offers the stopped-machine
    /// scope while the bound machine is stopped. The ordinary scope never carries a machine
    /// revision, so nothing here invents the CAS anchor the host owns.</summary>
    sealed class MutationBridge(string project, string sessionId, MachineClient observer, PermissionCatalogService catalog,
        ScopeHolder scopes, ChrixMachineIdentity owner) : IWorkspaceSessionBridge
    {
        private readonly string epoch = Guid.NewGuid().ToString("N");
        internal int Reads, Applies, ScopedReads, OrdinaryReads, Generation;
        internal HostWorkspaceProviderState? Latest;
        public string ProjectPath => project;
        public string SessionId => sessionId;
        public string? ProjectId => null;
        public string? CurrentModel => null;
        public string? BackendName => null;
        public bool IsMock => false;
        public bool IsChatPage => true;
        public bool IsSettingsPage => false;
        public event Action? ContextChanged;
        public event Action? TurnSettled { add { } remove { } }

        internal void Change()
        {
            ++Generation;
            Latest = null;
            ContextChanged?.Invoke();
        }

        public Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, CancellationToken ct = default) =>
            ReadWorkspaceProviderAsync(extensionId, null, ct);

        public async Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, string? scope, CancellationToken ct)
        {
            if (extensionId != "chrix") return null;
            ct.ThrowIfCancellationRequested();
            ++Reads;
            int epochSnapshot = Generation;
            var response = await observer.CallAsync("machine.get", new { name = owner.Name, expectedId = owner.InstanceId }, ct);
            bool stopped = Text(response, "state") == "stopped";
            string requested = scope ?? "machine";
            if (requested == "stoppedMachine" && !stopped)
            {
                ++ScopedReads;
                if (epochSnapshot == Generation) Latest = null;
                return null;
            }
            string target = requested == "stoppedMachine" ? "stoppedMachine" : "machine";
            if (target == "stoppedMachine") ++ScopedReads; else ++OrdinaryReads;
            scopes.Scope = target;
            var all = await catalog.ListEntriesAsync(ct);
            var entries = all.Where(entry => entry.Key.StartsWith("chrix.", StringComparison.Ordinal)).ToArray();
            if (target == "stoppedMachine")
            {
                int cpus = response.GetProperty("cpus").GetInt32();
                int ramMiB = response.GetProperty("ramMiB").GetInt32();
                bool live = response.GetProperty("live").GetBoolean();
                entries = entries.Select(entry => entry.Key switch
                {
                    "chrix.machine.cpus" => entry with { ValueStatus = "observed", Value = Element(cpus) },
                    "chrix.machine.ramMiB" => entry with { ValueStatus = "observed", Value = Element(ramMiB) },
                    "chrix.machine.live" => entry with { ValueStatus = "observed", Value = Element(live) },
                    _ => entry,
                }).ToArray();
            }
            string revision = target == "stoppedMachine" ? Text(response, "revision") : "observation:" + new string('e', 64);
            var state = new HostWorkspaceProviderState(sessionId, epoch, "chrix", "chrix", owner.InstanceId, target,
                Guid.NewGuid().ToString("N"), revision, entries)
            {
                WritableKeys = target == "stoppedMachine" ? [ChrixPermissions.Cpus, ChrixPermissions.RamMiB] : [],
            };
            ct.ThrowIfCancellationRequested();
            if (epochSnapshot == Generation) Latest = state;
            return state;
        }

        public Task<PolicyMutationResult> ApplyWorkspaceProviderSettingsAsync(HostWorkspaceProviderState expected,
            IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Check(ReferenceEquals(expected, Latest) && expected.ObservationRevision != null, "exact latest observation required");
            Latest = null;
            ++Applies;
            return Task.FromResult(new PolicyMutationResult(false, "fixture: shared-mutation flow proposes no settings"));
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
