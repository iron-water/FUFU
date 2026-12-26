// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Extensions;
using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.Chrix.App;

public sealed class TestApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}

internal static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 3)
        { Console.Error.WriteLine("usage: CHRIX_ROOT APP_BUILD_OUTPUT ISOLATED_ARTIFACTS_DIRECTORY"); return 2; }
        string repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
        var builtSource = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "ChrixRoot").Value!;
        if (!string.Equals(repository, Path.TrimEndingDirectorySeparator(builtSource), StringComparison.OrdinalIgnoreCase))
        { Console.Error.WriteLine("The fixture must use the same ChrixRoot as the built SDK and UI."); return 2; }
        string appOutput = Path.GetFullPath(args[1]);
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(args[2]), "ui-fixture-" + Guid.NewGuid().ToString("N"))).FullName;
        string data = Directory.CreateDirectory(Path.Combine(scratch, "data")).FullName;
        string project = Directory.CreateDirectory(Path.Combine(scratch, "project")).FullName;
        Environment.SetEnvironmentVariable("FUFUCODE_DATA_ROOT", data);
        AppBuilder.Configure<TestApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        AvaloniaSynchronizationContext.InstallIfNeeded();
        try
        {
            LoadFace(appOutput, scratch, data, project);
            using (var fixture = new Fixture(repository, scratch))
                Flow(fixture, data, project);
            string shared = Directory.CreateDirectory(Path.Combine(scratch, "shared")).FullName;
            using (var fixture = new Fixture(repository, shared, SharedCapabilities))
                SharedFlow(fixture, data, project);
            string p7 = Directory.CreateDirectory(Path.Combine(scratch, "p7")).FullName;
            EventsAndBudgetFlow(p7, data);
            CapabilityGapFlow(p7, data);
            Console.WriteLine("PASS Chrix App: P5 shared view via P6 WaylandWorkspaceHost, P7 event subscription, " +
                "policy-filtered locks/workspace mask, host-CAS settings, broker display lease and foreign refusal (Headless/isolated)");
            Console.WriteLine("PASS Chrix App shared-view mutations: bound creation, guest terminal, cold/live checkpoint, fork, " +
                "fork-tree switching, dual-end observation refresh and real session lock/CAS enforcement (Headless/isolated)");
            Console.WriteLine("PASS Chrix App P7 security center: kernel-event subscription/dedupe/gap/reconnect/revocation, " +
                "capture and budget host locks, topology subscription panel and capability gaps (Headless/isolated)");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static void LoadFace(string build, string scratch, string data, string project)
    {
        string modules = Path.Combine(scratch, "extensions");
        string package = Directory.CreateDirectory(Path.Combine(modules, "chrix")).FullName;
        foreach (var file in new[] { "manifest.json", "FuFuCode.Extensions.Chrix.App.dll", "FuFuCode.Extensions.Chrix.dll", "Chrix.Ui.dll", "Chrix.Sdk.dll", "Chrix.Wayland.Avalonia.dll", "Chrix.Wayland.Protocol.dll" })
            File.Copy(Path.Combine(build, file), Path.Combine(package, file));
        var registry = new Contributions<ExtensionPage>();
        var runtime = new ExtensionRuntime(new() { DataRoot = data, Face = ExtensionFaces.App, Roots = [modules], LoadFumoParts = false, WatchState = false });
        runtime.Register(registry);
        try
        {
            Await(runtime.StartAsync(project));
            Check(registry.Items.Count == 0, "disabled by default");
            Await(runtime.SetEnabledAsync("chrix", true));
            var item = registry.For("chrix").SingleOrDefault();
            Check(item?.PageId == "chrix", "manifest app face loaded: " + runtime.List().Single().Error);
            Check(runtime.Panels.For("chrix").Any(p => p.PanelId == "chrix-topology" && p.IsSidebarPanel),
                "topology subscription panel registered as a sidebar panel");
            using var page = (IWorkspacePage)item!.Create();
            page.SetProject(project, useMock: true);
            var window = new Window { Content = page.View };
            window.Show();
            Check(Find<TextBlock>(page.View, "ChrixWorkspaceRoute").Text?.Contains("模拟") == true, "mock never connects");
            Await(runtime.SetEnabledAsync("chrix", false));
            Check(registry.Items.Count == 0, "unload withdraws contribution");
            Check(runtime.Panels.For("chrix").Count == 0, "unload withdraws the topology panel");
            window.Close();
        }
        finally { Await(runtime.DisposeAsync().AsTask()); }
    }

    sealed class Routes(ManagementRoute initial, Func<CancellationToken, Task<MachineClient>> connect, IManagementRoutes locks) : IManagementRoutes
    {
        internal volatile ManagementRoute Active = initial;
        internal volatile bool Projected = true;
        internal int Connects;
        public ManagementRoute Resolve(string project) => Active;
        public void Verify(ManagementRoute route) { if (route != Active) throw new UnauthorizedAccessException(); }
        public void VerifyProjection(ManagementRoute route) { if (!Projected) throw new IOException("fixture projection disconnected"); }
        public Task<MachineClient> ConnectAsync(ManagementRoute route, CancellationToken cancellation)
        {
            Verify(route);
            VerifyProjection(route);
            Interlocked.Increment(ref Connects);
            return connect(cancellation);
        }
        public IReadOnlyList<ChrixLockState> PersistentLocks(ManagementRoute route) => locks.PersistentLocks(route);
        public PermissionLockResolution ResolveLock(ManagementRoute route, string key) => locks.ResolveLock(route, key);
    }

    sealed class Observation : IExtensionPermissionDispatcher
    {
        public bool IsAvailable(string id) => id == "chrix";
        public ValueTask<T> CallAsync<T>(string id, Func<IExtensionPermissionHandler, CancellationToken, ValueTask<T>> invoke,
            CancellationToken ct) => ValueTask.FromResult(default(T)!); // no value read/source is needed to exercise actual host locks
    }

    sealed class Fixture : IDisposable
    {
        internal readonly string Pipe = "chrix-app-test-" + Guid.NewGuid().ToString("N");
        internal MachineClient Observer { get; }
        readonly Process server;
        readonly string log;
        internal Fixture(string root, string scratch,
            string capabilities = "guestFs,workspaceProjection,machineRevision,events,kernelEvents,resourceBudgets,wayland")
        {
            log = Path.Combine(scratch, "machine-api.log");
            var start = new ProcessStartInfo("python") { WorkingDirectory = scratch, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-E", "-s", "-B", "-u", Path.Combine(root, "tests/machine-v1/fake_server.py"), "--pipe", Pipe,
                "--capabilities", capabilities,
                "--openrpc", Path.Combine(root, "api/machine-v1/openrpc.json"), "--log", log }) start.ArgumentList.Add(arg);
            server = Process.Start(start) ?? throw new IOException("Cannot start isolated fixture.");
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                Observer = Await(Connect(limit.Token));
            }
            catch { Stop(); throw; }
        }
        // Observe actual lifecycle notifications on the page's connections. The P7 security
        // feed only requests kernel/budget events, so polling cannot satisfy this assertion.
        readonly ConcurrentDictionary<(string Kind, string Name), byte> lifecycle = new();
        internal bool Received(string kind, string name) => lifecycle.ContainsKey((kind, name));
        internal async Task<MachineClient> Connect(CancellationToken token)
        {
            var client = await MachineClient.ConnectAsync(Pipe, token).ConfigureAwait(false);
            client.Notification += (method, payload) =>
            {
                if (method == "events.item" && payload.TryGetProperty("item", out var item) &&
                    item.TryGetProperty("kind", out var kind) && kind.GetString() is string topic &&
                    topic.StartsWith("machine.", StringComparison.Ordinal) && item.TryGetProperty("name", out var name) &&
                    name.GetString() is string machine)
                    lifecycle.TryAdd((topic, machine), 0);
            };
            return client;
        }
        public void Dispose() { try { Await(Observer.DisposeAsync().AsTask()); } finally { Stop(); } }
        void Stop()
        {
            if (!server.HasExited) { server.Kill(entireProcessTree: true); server.WaitForExit(2500); }
            server.Dispose();
            if (File.Exists(log)) Check(!File.ReadAllText(log).Contains("SCHEMA VIOLATION", StringComparison.Ordinal), "fixture contract validation");
        }
    }

    static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);
    static string Text(JsonElement result, string field) => result.GetProperty(field).GetString()!;
    static int Cpus(MachineClient rpc, string name) => Await(rpc.CallAsync("machine.get", new { name })).GetProperty("cpus").GetInt32();
    static T Find<T>(Control view, string name) where T : Control => view.GetVisualDescendants().Concat(view.GetLogicalDescendants().OfType<Visual>())
        .OfType<T>().First(c => c.Name == name);
    static string Label(Control view, string name) => Find<TextBlock>(view, name).Text ?? "";
    // Denial and lock status have no structured result in the shared view. Use its public
    // resource lookup when present. The pinned UI predates localization and has no UiStrings.
    static readonly Func<string, string>? Translate = typeof(ChrixManagementView).Assembly.GetType("Chrix.Ui.UiStrings")
        ?.GetMethod("T", [typeof(string)])?.CreateDelegate<Func<string, string>>();
    static string UiStatus(string key) => Translate?.Invoke(key) ?? (key switch
    {
        "err.denied" => "Host policy did not authorize this action.",
        "settings.locks_present" => "Current host lock decisions (read-only).",
        "settings.locks_none" => "The host did not report locks for this target.",
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    });

    static void ExpectDenied(Control root, string button, string assertion, string status = "OperationState")
    {
        var message = Find<TextBlock>(root, status);
        var denied = UiStatus("err.denied");
        bool changed = false;
        void OnChange(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBlock.TextProperty && message.Text == denied) changed = true;
        }
        message.PropertyChanged += OnChange;
        try
        {
            Click(root, button);
            Wait(() => changed && message.Text == denied, assertion);
        }
        finally { message.PropertyChanged -= OnChange; }
    }

    static bool HasMachine(Control view, string name) => Find<ListBox>(view, "MachineList").Items.Any(x => x?.ToString()?.StartsWith(name + " ", StringComparison.Ordinal) == true);
    static void Select(Control view, string name)
    {
        var list = Find<ListBox>(view, "MachineList");
        list.SelectedItem = list.Items.Single(x => x?.ToString()?.StartsWith(name + " ", StringComparison.Ordinal) == true);
        Dispatcher.UIThread.RunJobs();
    }
    static void Click(Control view, string name)
    {
        var button = Find<Button>(view, name);
        Wait(() => button.IsEnabled, "disabled: " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    static void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); }
    static void Wait(Func<bool> done, string label, int milliseconds = 5250)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            Thread.Sleep(8);
        } while (watch.ElapsedMilliseconds < milliseconds);
        throw new TimeoutException(label);
    }
    static void Await(Task task) { Wait(() => task.IsCompleted, "fixture task", 7000); task.GetAwaiter().GetResult(); }
    static T Await<T>(Task<T> task) { Await((Task)task); return task.GetAwaiter().GetResult(); }
}
