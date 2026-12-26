// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Extensions;
using Fumo.Kernel;
using Fumo.Security;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Extensions.Chrix;
using FuFuCode.Extensions.Chrix.App;

internal static partial class Program
{
    static List<string> Events(Control root) =>
        Find<ListBox>(root, "ChrixSecurityEvents").Items.Select(x => x?.ToString() ?? "").ToList();

    static List<string> SecurityLocks(Control root) =>
        Find<ListBox>(root, "ChrixSecurityLocks").Items.Select(x => x?.ToString() ?? "").ToList();

    /// <summary>Reusable page fixture for the P7 security center flows: the real
    /// PermissionCatalogService projects the real PermissionLockStore layers into the host
    /// observation bridge, and every Chrix connection goes to the in-process EventDaemon over
    /// the real SDK framing.</summary>
    sealed class SecurityHarness : IDisposable
    {
        internal readonly EventDaemon Daemon;
        internal readonly string Data, Project;
        internal readonly MachineKey Owner;
        internal readonly PermissionLockStore Store;
        internal readonly ChrixTopologyHub Hub = new();
        internal readonly Routes Routes;
        internal readonly ChrixWorkspacePage Page;
        internal readonly Window Window;
        internal readonly Control Root;
        private readonly MachineClient observer;

        internal SecurityHarness(string scratch, string tag, EventDaemon daemon, string registeredData)
        {
            Daemon = daemon;
            string root = Directory.CreateDirectory(Path.Combine(scratch, "p7-" + tag + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
            Data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            Project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            // The extension manifest keys were registered into the main fixture data root when
            // the App face was enabled; the private data root carries the same trusted index so
            // the real catalog projects chrix.events.* / chrix.budget.* entries for this session.
            string index = Path.Combine(registeredData, "extension-permission-keys.json");
            if (File.Exists(index)) File.Copy(index, Path.Combine(Data, "extension-permission-keys.json"));
            var record = daemon.Machine;
            Owner = new MachineKey(record.Name, record.InstanceId);
            Store = new PermissionLockStore(Data, Project);
            var workspace = new WorkspaceIdentity(Project, "test-project", null, null, Project);
            var binding = new ChrixBinding(Owner, "/work/tree");
            var target = new ExtensionPermissionTarget("chrix", "test-session", workspace, Owner.InstanceId, "stoppedMachine", binding.Value);
            var host = new KernelHost("app-ui", Project) { Agent = new AgentIdentity("app-ui") };
            var scope = new ScopeHolder();
            var catalog = new PermissionCatalogService(new AppSettingsStore(new AppDataLayout(Data)), new SecurityPolicyStore(Data), host, Project,
                projectTrusted: () => true, locks: Store, extensionTarget: () => target with { Scope = scope.Scope }, extensionDispatcher: new Observation());
            observer = Await(MachineClient.ConnectAsync(daemon.Pipe));
            var pinned = new ManagementRoute(Project, Project, daemon.Pipe, workspace,
                new OwnedView(Project, daemon.Pipe, Owner.Name, binding.GuestRoot, Guid.NewGuid().ToString("N"), "projected", Owner.InstanceId));
            Routes = new Routes(pinned, token => MachineClient.ConnectAsync(daemon.Pipe, token),
                new WorkspaceMachineRoutes(Data, Path.Combine(Data, "extensions", "chrix")));
            var bridge = new MutationBridge(Project, "test-session", observer, catalog, scope, new ChrixMachineIdentity(Owner.Name, Owner.InstanceId));
            Page = new ChrixWorkspacePage(Routes, default, isolated: false, session: bridge, hub: Hub,
                feedHeartbeat: TimeSpan.FromMilliseconds(200));
            Root = Page.View;
            Window = new Window { Content = Root, Width = 1280, Height = 900 };
            Window.Show();
            Page.SetProject(Project, useMock: true);
            Dispatcher.UIThread.RunJobs();
            Check(Routes.Connects == 0, "mock route opened no control connection");
            Find<Expander>(Root, "ChrixLockCard").IsExpanded = true;
            Find<Expander>(Root, "ChrixSecurityCard").IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Page.SetProject(Project, useMock: false);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            try { Window.Close(); } catch (Exception) { }
            try { Page.Dispose(); } catch (Exception) { }
            try { Await(observer.DisposeAsync().AsTask()); } catch (Exception) { }
        }
    }

    static void EventsAndBudgetFlow(string scratch, string registeredData)
    {
        string pipe = "chrix-g8-" + Guid.NewGuid().ToString("N");
        using var daemon = new EventDaemon(pipe, P7Capabilities.Split(','));
        using var h = new SecurityHarness(scratch, "events", daemon, registeredData);
        var root = h.Root;
        Wait(() => HasMachine(root, h.Owner.Name), "P5 binding created from the verified host observation");
        Wait(() => Label(root, "ChrixSecurityState").Contains("已订阅", StringComparison.Ordinal),
            "P7 event feed subscribed for the exact bound machine");
        WaitIdle(root);
        var feedSub = daemon.History().Last(s => s.Kinds.Contains("kernel.exec"));
        Check(feedSub.Name == h.Owner.Name &&
            new[] { "kernel.exec", "kernel.fileWrite", "kernel.connect", "meter.sample", "budget.exceeded", "budget.unavailable" }
                .All(feedSub.Kinds.Contains), "feed subscription requested only the advertised kernel and budget kinds");

        // 1. Kernel events are projected with typed, non-sensitive fields only.
        var exec = daemon.EmitKernelExec(h.Owner.Name, pid: 42);
        Wait(() => Events(root).Any(x => x.Contains("kernel.exec", StringComparison.Ordinal) && x.Contains("pid 42", StringComparison.Ordinal)),
            "kernel.exec projected into the security center");
        Wait(() => Label(root, "ChrixSecurityState").Contains("接受 1", StringComparison.Ordinal), "accepted counter reached 1");
        _ = daemon.EmitKernelWrite(h.Owner.Name, prefixIndex: 1, bytes: 128);
        Wait(() => Events(root).Any(x => x.Contains("kernel.fileWrite", StringComparison.Ordinal) &&
            x.Contains("前缀 #1", StringComparison.Ordinal) && x.Contains("128 字节", StringComparison.Ordinal)),
            "kernel.fileWrite shows only the prefix index and byte count");
        _ = daemon.EmitKernelConnect(h.Owner.Name, "ipv6", "loopback");
        Wait(() => Events(root).Any(x => x.Contains("kernel.connect", StringComparison.Ordinal) && x.Contains("ipv6 loopback", StringComparison.Ordinal)),
            "kernel.connect shows only family and peer scope");

        // 2. Duplicate and stale items are dropped by the ordered cursor.
        int before = Events(root).Count;
        daemon.DeliverDuplicate(feedSub.Id, exec);
        Wait(() => Label(root, "ChrixSecurityState").Contains("重复 1", StringComparison.Ordinal), "duplicate event item dropped by cursor");
        Check(Events(root).Count == before, "duplicate added no row");
        daemon.DeliverDuplicate(feedSub.Id, daemon.CraftKernelExecAt(1, daemon.Epoch, 99));
        Wait(() => Label(root, "ChrixSecurityState").Contains("重复 2", StringComparison.Ordinal), "stale cursor ignored");
        Check(Events(root).Count == before, "stale cursor added no row");

        // 3. Synthetic gaps advance the cursor and stay visible.
        ulong gapAt = daemon.Seq + 2;
        _ = daemon.EmitGapAt(gapAt, "sourceLoss", lost: "2");
        Wait(() => Events(root).Any(x => x.Contains($"缺口 #{gapAt}", StringComparison.Ordinal) && x.Contains("sourceLoss", StringComparison.Ordinal)),
            "synthetic source gap visible with its cursor");
        Wait(() => Label(root, "ChrixSecurityState").Contains("缺口 1", StringComparison.Ordinal), "gap counter reached 1");
        daemon.SkipSeq(gapAt);
        _ = daemon.EmitKernelExec(h.Owner.Name, pid: 77);
        Wait(() => Events(root).Any(x => x.Contains("pid 77", StringComparison.Ordinal)), "event after the gap accepted in order");

        string oldEpoch = daemon.Epoch;
        _ = daemon.RotateEpoch();
        Wait(() => Events(root).Any(x => x.Contains("epochChanged", StringComparison.Ordinal)), "epoch change gap rendered");
        Wait(() => Label(root, "ChrixSecurityState").Contains("缺口 2", StringComparison.Ordinal), "epoch gap counted");
        daemon.DeliverDuplicate(feedSub.Id, exec);
        Wait(() => Label(root, "ChrixSecurityState").Contains("重复 3", StringComparison.Ordinal), "retired-epoch item ignored, not a cursor reset");
        _ = daemon.EmitKernelExec(h.Owner.Name, pid: 88);
        Wait(() => Events(root).Any(x => x.Contains("pid 88", StringComparison.Ordinal)), "new-epoch event accepted");

        // 4. Disconnect: the heartbeat detects it, the feed reconnects with the last cursor.
        string cursorEpoch = daemon.Epoch;
        ulong cursorSeq = daemon.Seq;
        int subsBefore = daemon.History().Count(s => s.Kinds.Contains("kernel.exec"));
        daemon.DropFeedConnections();
        Wait(() => daemon.History().Count(s => s.Kinds.Contains("kernel.exec")) > subsBefore, "feed re-subscribed after the connection dropped");
        var resumed = daemon.History().Last(s => s.Kinds.Contains("kernel.exec"));
        Check(resumed.Connection != feedSub.Connection && resumed.AfterEpoch == cursorEpoch && resumed.AfterSeq == cursorSeq,
            "resubscribe used the last processed cursor on a fresh connection");
        Wait(() => Label(root, "ChrixSecurityState").Contains("已订阅", StringComparison.Ordinal) &&
            Label(root, "ChrixSecurityState").Contains("已带游标续传", StringComparison.Ordinal), "feed state returned to subscribed with cursor resume");
        _ = daemon.EmitKernelExec(h.Owner.Name, pid: 99);
        Wait(() => Events(root).Any(x => x.Contains("pid 99", StringComparison.Ordinal)), "event after reconnect accepted");

        // 5. The topology hub (Labmem-style topology subscription source) mirrors the activity.
        var topo = h.Hub.Read();
        Check(topo.Machine == h.Owner.Name && topo.Nodes.Any(x => x.Contains("● " + h.Owner.Name, StringComparison.Ordinal)) &&
            topo.Nodes.Any(x => x.Contains("kernel.exec ×", StringComparison.Ordinal)), "topology hub reflects the subscription activity");
        var panel = h.Hub.CreatePanel();
        Check(panel is { PanelId: "chrix-topology", IsSidebarPanel: true }, "topology panel is a sidebar-capable declarative panel");
        var snapshot = panel.BuildSnapshot();
        Check(snapshot.Title == "Chrix 活动拓扑" &&
            snapshot.Rows.Any(x => x.Contains("● " + h.Owner.Name, StringComparison.Ordinal)) &&
            snapshot.Actions.Any(a => a.Id == "retry"), "topology panel renders the live subscription snapshot");

        // 6. Revocation: a -32003 subscribe response stops the feed without automatic retry.
        daemon.FailNextSubscribe(-32003);
        int subsAtRevoke = daemon.History().Count(s => s.Kinds.Contains("kernel.exec"));
        daemon.DropFeedConnections();
        Wait(() => Label(root, "ChrixSecurityState").Contains("已撤销", StringComparison.Ordinal), "revoked subscription reported without silent retry");
        Thread.Sleep(700);
        Dispatcher.UIThread.RunJobs();
        Check(daemon.History().Count(s => s.Kinds.Contains("kernel.exec")) == subsAtRevoke, "revoked feed did not auto-resubscribe");
        Check(Find<Button>(root, "ChrixRetryEvents").IsEnabled, "manual retry is available after revocation");
        Click(root, "ChrixRetryEvents");
        Wait(() => Label(root, "ChrixSecurityState").Contains("已订阅", StringComparison.Ordinal), "manual retry resubscribes");
        WaitIdle(root);

        // 7. Hiding the page revokes the subscription (daemon sees unsubscribe); resuming resubscribes.
        int unsubsBefore = daemon.Unsubscribes;
        h.Page.Hide();
        Wait(() => daemon.Unsubscribes > unsubsBefore, "hiding the page unsubscribed the feed");
        Wait(() => Label(root, "ChrixSecurityState").Contains("未订阅", StringComparison.Ordinal), "feed retired when the binding was hidden");
        Check(h.Hub.Read().Machine.Length == 0, "topology hub cleared when the binding was retired");
        h.Page.Show();
        Wait(() => Label(root, "ChrixSecurityState").Contains("已订阅", StringComparison.Ordinal), "feed resubscribed after the page resumed");
        WaitIdle(root);

        // 8. Capture policy through the guarded host path.
        Wait(() => Find<Button>(root, "ChrixApplyCapture").IsEnabled, "capture controls enabled with kernelEvents advertised");
        Find<CheckBox>(root, "ChrixCaptureEnabled").IsChecked = true;
        Find<TextBox>(root, "ChrixCapturePrefixes").Text = "/work/out\n/etc";
        Find<TextBox>(root, "ChrixCaptureRetention").Text = "120";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("捕获已启用", StringComparison.Ordinal) &&
            Label(root, "ChrixCaptureState").Contains("2 个前缀", StringComparison.Ordinal) &&
            Label(root, "ChrixCaptureState").Contains("保留 120 s", StringComparison.Ordinal),
            "events.configure applied and the daemon echo verified");
        var configureRequest = daemon.ConfigureRequests().Last();
        Check(Text(configureRequest, "expectedId") == h.Owner.InstanceId &&
            configureRequest.GetProperty("writePrefixes").GetArrayLength() == 2 &&
            configureRequest.GetProperty("retentionSeconds").GetInt32() == 120 &&
            configureRequest.GetProperty("enabled").GetBoolean(), "events.configure carried the exact expectedId and complete candidate");
        WaitIdle(root);

        Check(h.Store.SetProject(ChrixEventWire.EnabledKey, new(PermissionLockState.Bounded, Element(new { @enum = new[] { false } }))).Success,
            "bound events.enabled to false");
        Click(root, "ChrixReadHostLocks");
        WaitIdle(root);
        Wait(() => SecurityLocks(root).Any(x => x.Contains("chrix.events.enabled", StringComparison.Ordinal) &&
            x.Contains("1 permitted value(s)", StringComparison.Ordinal)), "capture lock row displayed from the host observation");
        int configures = daemon.Configures;
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("宿主策略拒绝", StringComparison.Ordinal),
            "capture enabling refused by the session/project lock layers");
        Check(daemon.Configures == configures, "refused capture dispatched no events.configure");
        WaitIdle(root);
        Find<CheckBox>(root, "ChrixCaptureEnabled").IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("捕获已停用", StringComparison.Ordinal), "disabling capture allowed by the enum bound");
        WaitIdle(root);
        _ = h.Store.ClearProject(ChrixEventWire.EnabledKey);

        Check(h.Store.SetProject(ChrixEventWire.RetentionKey, new(PermissionLockState.Bounded, Element(new { minimum = 10, maximum = 60 }))).Success,
            "bound retention 10..60");
        Click(root, "ChrixReadHostLocks");
        WaitIdle(root);
        Find<CheckBox>(root, "ChrixCaptureEnabled").IsChecked = true;
        Find<TextBox>(root, "ChrixCaptureRetention").Text = "120";
        Dispatcher.UIThread.RunJobs();
        int boundConfigures = daemon.Configures;
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("宿主策略拒绝", StringComparison.Ordinal), "retention bound rejects 120");
        Check(daemon.Configures == boundConfigures, "out-of-bound retention dispatched nothing");
        WaitIdle(root);
        Find<TextBox>(root, "ChrixCaptureRetention").Text = "60";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("保留 60 s", StringComparison.Ordinal), "bounded retention accepted");
        WaitIdle(root);
        _ = h.Store.ClearProject(ChrixEventWire.RetentionKey);

        Find<TextBox>(root, "ChrixCapturePrefixes").Text = "/work/../bad";
        Dispatcher.UIThread.RunJobs();
        int invalidConfigures = daemon.Configures;
        Click(root, "ChrixApplyCapture");
        Wait(() => Label(root, "ChrixCaptureState").Contains("无效的写入前缀", StringComparison.Ordinal), "non-canonical prefix rejected locally");
        Check(daemon.Configures == invalidConfigures, "invalid prefix never reached the daemon");
        Find<TextBox>(root, "ChrixCapturePrefixes").Text = "/work/out";
        Dispatcher.UIThread.RunJobs();

        // 9. Budget display and modification.
        Wait(() => Label(root, "ChrixBudgetState").Contains("未设置机器预算", StringComparison.Ordinal), "initial budget read reports no machine budget");
        Wait(() => Label(root, "ChrixMetricsState").Contains("计量 · machine", StringComparison.Ordinal), "metrics sample rendered");
        Wait(() => Find<Button>(root, "ChrixApplyBudget").IsEnabled, "budget controls enabled with resourceBudgets advertised");
        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "1000000000";
        Find<TextBox>(root, "ChrixBudgetMemoryBytes").Text = "536870912";
        Find<ComboBox>(root, "ChrixBudgetAction").SelectedItem = "terminate";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("预算已设置", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("r1", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("cpuTimeNs=1000000000", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("memoryBytes=536870912", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("terminate", StringComparison.Ordinal),
            "budget.set applied with the exact limits and action echo");
        var setRequest = daemon.BudgetSetsHistory().Last();
        Check(Text(setRequest, "expectedId") == h.Owner.InstanceId && Text(setRequest, "action") == "terminate" &&
            setRequest.GetProperty("limits").GetProperty("cpuTimeNs").GetString() == "1000000000",
            "budget.set carried the guarded expectedId");
        WaitIdle(root);
        Click(root, "ChrixReadBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("预算 r1", StringComparison.Ordinal), "budget.get re-read shows the stored budget");
        WaitIdle(root);

        Check(h.Store.SetProject(ChrixEventWire.BudgetKey("cpuTimeNs"), new(PermissionLockState.Bounded, Element(new { minimum = 1000, maximum = 2000 }))).Success,
            "bound budget cpuTimeNs 1000..2000");
        Click(root, "ChrixReadHostLocks");
        WaitIdle(root);
        Wait(() => SecurityLocks(root).Any(x => x.Contains("chrix.budget.cpuTimeNs", StringComparison.Ordinal) &&
            x.Contains("min 1000", StringComparison.Ordinal) && x.Contains("max 2000", StringComparison.Ordinal)),
            "budget lock row displayed from the host observation");
        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "1000000000";
        Find<TextBox>(root, "ChrixBudgetMemoryBytes").Text = "";
        Dispatcher.UIThread.RunJobs();
        int budgetSets = daemon.BudgetSets;
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("宿主策略拒绝", StringComparison.Ordinal), "out-of-bound budget rejected by the host lock");
        Check(daemon.BudgetSets == budgetSets, "rejected budget dispatched nothing");
        WaitIdle(root);
        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "1500";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("预算已设置", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("r2", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("cpuTimeNs=1500", StringComparison.Ordinal), "in-bound budget accepted and echoed");
        Check(daemon.BudgetSets > budgetSets, "bounded budget reached the daemon");
        WaitIdle(root);

        Check(h.Store.SetProject(ChrixEventWire.BudgetActionKey, new(PermissionLockState.Bounded, Element(new { @enum = new[] { "pause" } }))).Success,
            "bound onExceed to pause");
        Click(root, "ChrixReadHostLocks");
        WaitIdle(root);
        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "1500";
        Find<ComboBox>(root, "ChrixBudgetAction").SelectedItem = "terminate";
        Dispatcher.UIThread.RunJobs();
        budgetSets = daemon.BudgetSets;
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("宿主策略拒绝", StringComparison.Ordinal), "bound onExceed rejects terminate");
        Check(daemon.BudgetSets == budgetSets, "rejected action dispatched nothing");
        WaitIdle(root);
        Find<ComboBox>(root, "ChrixBudgetAction").SelectedItem = "pause";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("预算已设置", StringComparison.Ordinal) &&
            Label(root, "ChrixBudgetState").Contains("pause", StringComparison.Ordinal), "pause allowed under the enum bound");
        WaitIdle(root);
        _ = h.Store.ClearProject(ChrixEventWire.BudgetActionKey);

        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "0";
        Dispatcher.UIThread.RunJobs();
        budgetSets = daemon.BudgetSets;
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("无效的预算上限", StringComparison.Ordinal), "zero budget value rejected locally");
        Check(daemon.BudgetSets == budgetSets, "invalid budget never reached the daemon");
        Find<TextBox>(root, "ChrixBudgetCpuTimeNs").Text = "";
        Dispatcher.UIThread.RunJobs();
        Click(root, "ChrixApplyBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("至少需要一项预算上限", StringComparison.Ordinal), "empty budget rejected locally");
        Check(daemon.BudgetSets == budgetSets, "empty budget never reached the daemon");

        // 10. Resume and clear are guarded as well; clearing needs unconstrained metric locks.
        Click(root, "ChrixResumeBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("已恢复运行", StringComparison.Ordinal), "budget.resume guarded and confirmed");
        Check(daemon.BudgetResumes == 1, "resume dispatched once");
        WaitIdle(root);
        _ = h.Store.ClearProject(ChrixEventWire.BudgetKey("cpuTimeNs"));
        Click(root, "ChrixReadHostLocks");
        WaitIdle(root);
        Click(root, "ChrixClearBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("预算已清除", StringComparison.Ordinal), "budget.clear guarded and confirmed");
        Check(daemon.BudgetClears == 1, "clear dispatched once");
        WaitIdle(root);
        Click(root, "ChrixReadBudget");
        Wait(() => Label(root, "ChrixBudgetState").Contains("未设置机器预算", StringComparison.Ordinal), "budget re-read after clear reports none");
    }

    static void CapabilityGapFlow(string scratch, string registeredData)
    {
        using (var daemon = new EventDaemon("chrix-g8-" + Guid.NewGuid().ToString("N"), ["guestFs", "workspaceProjection", "machineRevision"]))
        {
            using var h = new SecurityHarness(scratch, "cap-none", daemon, registeredData);
            Wait(() => HasMachine(h.Root, h.Owner.Name), "binding available without the events capability");
            Wait(() => Label(h.Root, "ChrixSecurityState").Contains("不可用", StringComparison.Ordinal) &&
                Label(h.Root, "ChrixSecurityState").Contains("events", StringComparison.Ordinal),
                "missing events capability reported instead of hidden");
            Check(daemon.Subscribes == 0, "no subscription attempted without the events capability");
            WaitIdle(h.Root);
            Check(!Find<Button>(h.Root, "ChrixApplyCapture").IsEnabled && !Find<Button>(h.Root, "ChrixApplyBudget").IsEnabled,
                "capture and budget controls disabled when capabilities are missing");
            Wait(() => Label(h.Root, "ChrixBudgetState").Contains("未宣告", StringComparison.Ordinal), "budget read reports the missing capability");
        }
        using (var daemon = new EventDaemon("chrix-g8-" + Guid.NewGuid().ToString("N"), ["guestFs", "workspaceProjection", "machineRevision", "events"]))
        {
            using var h = new SecurityHarness(scratch, "cap-events-only", daemon, registeredData);
            Wait(() => HasMachine(h.Root, h.Owner.Name), "binding available with events only");
            Wait(() => Label(h.Root, "ChrixSecurityState").Contains("不可用", StringComparison.Ordinal) &&
                Label(h.Root, "ChrixSecurityState").Contains("kernelEvents", StringComparison.Ordinal),
                "events without kernel/budget families reported unavailable");
            Check(daemon.History().All(s => !s.Kinds.Contains("kernel.exec") && !s.Kinds.Contains("meter.sample")),
                "feed does not subscribe to kernel or budget kinds without the family capabilities");
            WaitIdle(h.Root);
            Check(!Find<Button>(h.Root, "ChrixApplyCapture").IsEnabled && !Find<Button>(h.Root, "ChrixApplyBudget").IsEnabled,
                "controls stay disabled without the family capabilities");
        }
    }
}
