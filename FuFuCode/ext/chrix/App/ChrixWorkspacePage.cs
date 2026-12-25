// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using Chrix.Wayland;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Chrix.App;

internal sealed partial class ChrixWorkspacePage : IWorkspacePage
{
    internal const string Id = "chrix";
    internal static readonly TimeSpan RevalidatePeriod = TimeSpan.FromSeconds(2);
    private readonly IManagementRoutes routes;
    private readonly CancellationToken stopping;
    private readonly CancellationTokenRegistration onStopping;
    private readonly bool isolated;
    private readonly IWorkspaceSessionBridge? session;
    private readonly WaylandWorkspaceHost host;
    private readonly DockPanel root = new();
    private readonly TextBlock status = new() { Name = "ChrixWorkspaceRoute", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Expander lockCard;
    private readonly TextBlock lockStatus = new() { Name = "ChrixLockSource", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ListBox lockRows = new() { Name = "ChrixHostLocks", MaxHeight = 150 };
    private readonly Button refreshLocks = new() { Name = "ChrixReadHostLocks", Content = "重新核验" };
    private readonly TextBlock writeStatus = new() { Name = "ChrixSettingsResult", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly WorkspaceResourceEditor editor;
    private readonly ChrixSecurityCenter security;
    private ChrixMachineIdentity? visibleOwner;
    private HostWorkspaceProviderState? observation;
    private bool canPropose;
    private long sessionVersion, observationVersion, reconcileNotBefore;
    private bool readNext = true, reading, submitting, occluded;
    private ManagementRoute? pin;
    private CancellationTokenSource? watcher;
    private string? project;
    private bool mock = true, attached, disposed, ready, inventoryReady;

    internal ChrixWorkspacePage(IManagementRoutes routes, CancellationToken stopping, bool isolated,
        IWorkspaceSessionBridge? session = null, ChrixTopologyHub? hub = null, TimeSpan? feedHeartbeat = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        this.routes = routes;
        this.stopping = stopping;
        this.isolated = isolated;
        this.session = session;
        // The P6 Wayland workspace host composes the P5 shared management view with its own
        // display presenter. The policy adapter exposes only host-observed locks of the
        // bound instance and refuses shared-view writes; the resource editor makes the only
        // typed settings proposals to the owning host.
        host = new WaylandWorkspaceHost(Connect, new WorkspaceHostPolicy(this), DisplayApproved);
        host.View.IsVisible = false;
        editor = new((state, patch) => _ = Submit(state, patch));
        refreshLocks.Click += (_, _) => RequestObservation();
        var content = new StackPanel { Spacing = 4 };
        content.Children.AddRange([lockStatus, refreshLocks, lockRows, editor.View, writeStatus]);
        lockCard = new Expander { Name = "ChrixLockCard", Header = "宿主锁与停机资源设置", Content = content };
        lockCard.PropertyChanged += OnLockCardChanged;
        // P7 security center: kernel-event stream, capture policy and machine budgets.
        security = new ChrixSecurityCenter(this, stopping, hub, feedHeartbeat);
        var header = new StackPanel { Spacing = 4, Margin = new Thickness(8, 6) };
        header.Children.AddRange([status, lockCard, security.View]);
        ResetLocks();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.AddRange([header, host.View]);
        root.AttachedToVisualTree += OnAttach;
        root.DetachedFromVisualTree += OnDetach;
        if (session != null) session.ContextChanged += OnSessionChanged;
        onStopping = stopping.UnsafeRegister(_ => Dispatcher.UIThread.Post(Dispose), null);
    }

    public string PageId => Id;
    public Control View => root;
    public bool IsVisible { get; private set; } = true;
    public event EventHandler? StateChanged;

    public void Show()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        bool changed = !IsVisible;
        IsVisible = true;
        Resume();
        if (changed) StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Hide()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed || !IsVisible) return;
        IsVisible = false;
        Suspend();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetProject(string? projectPath, bool useMock)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        string? next = null;
        if (!isolated && !useMock && Path.IsPathFullyQualified(projectPath ?? ""))
        {
            try { next = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath!)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        if (PlatformPath.Equals(project, next) && mock == useMock) return;
        Suspend();
        if (!PlatformPath.Equals(project, next)) pin = null;
        project = next;
        mock = useMock;
        Resume();
    }

    public void SetOccluded(bool occluded)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        this.occluded = occluded;
        host.SetOccluded(occluded);
        UpdateEditor();
    }

    private void OnAttach(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) { attached = true; Resume(); }
    private void OnDetach(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) { attached = false; Suspend(); }

    private void OnSessionChanged()
    {
        var version = Interlocked.Increment(ref sessionVersion);
        void Invalidate()
        {
            if (disposed || version != Volatile.Read(ref sessionVersion)) return;
            var awaitingResult = submitting;
            Suspend();
            if (awaitingResult) writeStatus.Text = "会话已变，旧提交结果未核实；不会重试。";
            Resume();
        }
        if (Dispatcher.UIThread.CheckAccess()) Invalidate();
        else Dispatcher.UIThread.Post(Invalidate);
    }

    private void OnLockCardChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Expander.IsExpandedProperty) UpdateEditor();
    }

    private void RequestObservation()
    {
        if (!ready || reading || submitting) return;
        readNext = true;
        ResetLocks();
    }

    private void ResetLocks()
    {
        reconcileNotBefore = 0;
        observation = null;
        canPropose = false;
        lockRows.ItemsSource = null;
        lockStatus.Text = "等待核验宿主锁；观察结果不授予操作权限。";
        editor.SetObservation(null);
        UpdateEditor();
    }

    private void UpdateEditor()
    {
        editor.SetActive(canPropose && ready && !occluded && !reading && !submitting && lockCard.IsExpanded &&
            observationVersion == Volatile.Read(ref sessionVersion));
        refreshLocks.IsEnabled = ready && !readNext && !reading && !submitting;
        security.UpdateControls();
    }

    private void ShowBinding(ChrixMachineIdentity? identity)
    {
        if (visibleOwner == identity) return;
        visibleOwner = identity;
        host.SetMachines(identity == null ? [] : [identity]);
    }

    private void Resume()
    {
        if (disposed || stopping.IsCancellationRequested || !IsVisible || !attached || watcher != null) return;
        if (isolated || mock || project is not { } current)
        {
            status.Text = "无真实工作区连接（预览/模拟/项目未就绪）。";
            return;
        }
        var local = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        watcher = local;
        status.Text = "正在核验当前工作区…";
        _ = Watch(current, local);
    }

    private void Suspend()
    {
        var prior = watcher;
        watcher = null;
        prior?.Cancel();
        Clear();
    }

    private void Clear()
    {
        ready = inventoryReady = false;
        host.Hide();
        host.View.IsVisible = false;
        visibleOwner = null;
        host.SetMachines([]);
        security.Reset("工作区绑定已失效。");
        reading = submitting = false;
        readNext = true;
        writeStatus.Text = "";
        ResetLocks();
    }

    private async Task Watch(string path, CancellationTokenSource source)
    {
        var ct = source.Token;
        try
        {
            using var timer = new PeriodicTimer(RevalidatePeriod);
            do
            {
                if (submitting) continue; // The exact settings observation is reserved until the host returns.
                try
                {
                    var existing = pin;
                    var (route, connected) = await Task.Run(() =>
                    {
                        var candidate = existing ?? routes.Resolve(path);
                        if (existing != null) routes.Verify(candidate);
                        try { routes.VerifyProjection(candidate); return (candidate, true); }
                        catch (Exception e) when (RouteFailure(e)) { return (candidate, false); }
                    }, ct);
                    if (!Current(source)) return;
                    if (submitting) continue;
                    pin ??= route;
                    if (!ready || inventoryReady != connected)
                    {
                        ready = true;
                        inventoryReady = connected;
                        if (connected) host.Show(); else host.Hide();
                        host.View.IsVisible = connected;
                        ShowBinding(null);
                        readNext = true;
                        ResetLocks();
                        status.Text = connected ? "正在核验当前窗口的机器。" : "工作区投影已断开。正在核验停机资源设置。";
                    }
                    if (readNext && Environment.TickCount64 >= reconcileNotBefore) await ReadLocks(route, source);
                }
                catch (Exception e) when (RouteFailure(e))
                {
                    if (!Current(source)) return;
                    if (submitting) continue; // The host guard independently owns the final route check.
                    Clear();
                    status.Text = e is PlatformNotSupportedException ? "Chrix 需要 Windows x64。"
                        : "工作区记录或端点不可核验。不改用其他机器或宿主执行。";
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(watcher, source)) watcher = null;
            source.Dispose();
        }
    }

    private async Task ReadLocks(ManagementRoute route, CancellationTokenSource source)
    {
        long version = Volatile.Read(ref sessionVersion);
        var ct = source.Token;
        readNext = false;
        reading = true;
        UpdateEditor();
        WorkspaceLockObservation? verified = null;
        IReadOnlyList<ChrixLockState>? locks = null;
        string origin = "当前窗口未返回这台机器的会话锁。不使用持久锁替代会话裁决。";
        try
        {
            if (route.Owner == null)
            {
                locks = await Task.Run(() => routes.PersistentLocks(route), ct);
                origin = "仅全局/项目持久锁；当前工作区没有绑定会话目标。";
            }
            else
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                verified = await WorkspaceSessionLocks.ReadLocksAsync(session, route, deadline.Token);
                locks = verified?.Locks;
                if (verified != null)
                    origin = $"{route.Machine!.Name} · 当前窗口的宿主锁观察（含会话层）。" +
                        (verified.CanPropose ? "每次提交一项停机资源，宿主重新裁决。" : "无可用的原子停机设置，当前只读。");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception e) when (RouteFailure(e)) { origin = "无法读取宿主锁裁决；不推定授予任何权限。"; }
        if (!Current(source) || version != Volatile.Read(ref sessionVersion)) return;
        // The ownership journal alone does not bind the current window's default inventory.
        // A mismatched or absent TargetId leaves the mask empty, regardless of Show All.
        ShowBinding(verified != null && inventoryReady ? route.Machine : null);
        status.Text = inventoryReady
            ? verified != null ? "当前工作区已核验。" : "当前窗口无已核验的 Chrix 绑定。"
            : verified != null ? "工作区投影已断开。已核验停机资源设置。" : "工作区投影已断开。当前窗口无已核验的停机资源设置。";
        observationVersion = version;
        observation = verified?.State;
        canPropose = verified?.CanPropose == true;
        editor.SetObservation(observation);
        lockStatus.Text = origin;
        lockRows.ItemsSource = locks?.Select(x => $"{x.Key} · {x.State}" +
            (x.Scope == null ? "" : $" · {x.Scope}") + (x.Bound == null ? "" : $" · {x.Bound}")).ToArray();
        security.Sync(verified != null && inventoryReady ? route.Machine : null, route, source);
        reading = false;
        UpdateEditor();
    }

    private async Task Submit(HostWorkspaceProviderState expected, IReadOnlyDictionary<string, JsonElement> requested)
    {
        long version = Volatile.Read(ref sessionVersion);
        if (session == null || !canPropose || requested.Count != 1 || !ready || occluded || reading || submitting || !lockCard.IsExpanded ||
            watcher is not { } source || pin is not { } route || version != observationVersion ||
            !ReferenceEquals(expected, observation) || expected.Scope != ChrixApi.StoppedSettingsScope ||
            !ChrixApi.IsMachineRevision(expected.ObservationRevision)) return;
        // Consume locally before any await. Polling/refresh cannot replace the host observation
        // during this submission. The bridge consumes its independent subscription stamp.
        submitting = true;
        observation = null;
        UpdateEditor();
        writeStatus.Text = "等待宿主重新裁决…";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        try
        {
            await Task.Run(() => routes.Verify(route), ct);
            ct.ThrowIfCancellationRequested();
            if (!Current(source) || version != Volatile.Read(ref sessionVersion)) return;
            if (occluded || !lockCard.IsExpanded || !WorkspaceSessionLocks.Matches(session, route, expected))
            {
                writeStatus.Text = "观测或视图已失效，未向宿主提交。";
                return;
            }
            var result = await session.ApplyWorkspaceProviderSettingsAsync(expected, requested, ct).WaitAsync(ct);
            if (Current(source) && version == Volatile.Read(ref sessionVersion))
                writeStatus.Text = result.Success ? "宿主已确认停机资源设置。" : "宿主未确认设置；正在核验实际状态，不会重试。";
        }
        catch (Exception e) when (RouteFailure(e) || e is OperationCanceledException)
        {
            if (Current(source) && version == Volatile.Read(ref sessionVersion))
                writeStatus.Text = "结果未核实；正在核验实际状态，不会重试。";
        }
        finally
        {
            if (Current(source) && version == Volatile.Read(ref sessionVersion))
            {
                submitting = false;
                readNext = true;
                ResetLocks();
            }
        }
    }

    private static bool RouteFailure(Exception e) => e is IOException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or System.Text.Json.JsonException or PlatformNotSupportedException or System.ComponentModel.Win32Exception or
        TimeoutException or System.Security.SecurityException;

    private bool Current(CancellationTokenSource source) => !disposed && !source.IsCancellationRequested && ReferenceEquals(watcher, source);

    private ManagementRoute RequireRoute()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!inventoryReady || !IsVisible || !attached || disposed || stopping.IsCancellationRequested || pin == null || watcher == null)
            throw new UnauthorizedAccessException();
        return pin;
    }

    /// <summary>Host-observed lock projection for the shared Settings page. Only the current
    /// verified observation of the exact bound instance is visible; a foreign selection, an
    /// unbound route or a retired observation yields no decisions and never starts an extra
    /// host bridge read that would retire the pending observation.</summary>
    internal IReadOnlyList<ChrixLockState> HostLocks(ChrixMachineIdentity? machine)
    {
        if (disposed || isolated || !ready || !inventoryReady || stopping.IsCancellationRequested ||
            machine is null || observation is not { } observed || visibleOwner is not { } bound ||
            machine != bound || observationVersion != Volatile.Read(ref sessionVersion)) return [];
        return WorkspaceSessionLocks.ProjectLocks(observed.Settings);
    }

    // Called on the Avalonia UI thread before and while the P6 presenter holds a display
    // lease. Only the exact instance bound by the current verified route is approved.
    private bool DisplayApproved(ChrixMachineIdentity machine)
    {
        if (disposed || isolated || !ready || !inventoryReady || !attached || occluded || stopping.IsCancellationRequested) return false;
        if (watcher is null || machine is null || pin is not { } route || route.Machine is not { } bound) return false;
        return machine.InstanceId == bound.InstanceId && machine.Name == bound.Name;
    }

    private async Task<MachineClient> Connect(CancellationToken cancellation)
    {
        var route = RequireRoute();
        var epoch = watcher!;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, epoch.Token);
        // Host metadata/projection verification must not block the Avalonia thread.
        var client = await Task.Run(() => routes.ConnectAsync(route, linked.Token), linked.Token);
        if (Current(epoch) && inventoryReady && !linked.IsCancellationRequested) return client;
        await client.DisposeAsync();
        throw new OperationCanceledException();
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        disposed = true;
        onStopping.Dispose();
        if (session != null) session.ContextChanged -= OnSessionChanged;
        lockCard.PropertyChanged -= OnLockCardChanged;
        root.AttachedToVisualTree -= OnAttach;
        root.DetachedFromVisualTree -= OnDetach;
        Suspend();
        security.Dispose();
        host.Dispose();
        StateChanged = null;
    }

}
