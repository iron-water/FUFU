// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Chrix.Ui;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Chrix security center: the P7 kernel-event stream and machine budget surface
/// inside the verified workspace page. Every mutation is a guarded host-policy request on
/// the page partial (`ChrixWorkspacePage.Security.cs`); this class only renders state and
/// forwards explicit operator actions. Capability gaps, disconnects and revocations are
/// visible states, never silent success.</summary>
internal sealed class ChrixSecurityCenter : IDisposable
{
    private readonly ChrixWorkspacePage owner;
    private readonly CancellationToken stopping;
    private readonly ChrixTopologyHub? hub;
    private readonly ChrixEventFeed feed;
    private readonly Expander card;
    private readonly TextBlock securityState = Text("ChrixSecurityState");
    private readonly Button retryEvents = new() { Name = "ChrixRetryEvents", Content = "重新订阅事件流" };
    private readonly ListBox eventsBox = new() { Name = "ChrixSecurityEvents", MaxHeight = 180 };
    private readonly ListBox securityLocks = new() { Name = "ChrixSecurityLocks", MaxHeight = 90 };
    private readonly CheckBox captureEnabled = new() { Name = "ChrixCaptureEnabled", Content = "启用内核事件捕获" };
    private readonly TextBox capturePrefixes = new()
        { Name = "ChrixCapturePrefixes", PlaceholderText = "每行一个客体绝对路径前缀，如 /work/out", AcceptsReturn = true, MinHeight = 44 };
    private readonly TextBox captureRetention = new() { Name = "ChrixCaptureRetention", PlaceholderText = "保留秒数", Width = 90, MaxLength = 5 };
    private readonly Button applyCapture = new() { Name = "ChrixApplyCapture", Content = "应用捕获策略" };
    private readonly TextBlock captureState = Text("ChrixCaptureState");
    private readonly TextBox budgetCpu = BudgetBox("ChrixBudgetCpuTimeNs", "cpuTimeNs");
    private readonly TextBox budgetRetired = BudgetBox("ChrixBudgetRetiredInstructions", "retiredInstructions");
    private readonly TextBox budgetMemory = BudgetBox("ChrixBudgetMemoryBytes", "memoryBytes");
    private readonly TextBox budgetDisk = BudgetBox("ChrixBudgetDiskWriteBytes", "diskWriteBytes");
    private readonly TextBox budgetRx = BudgetBox("ChrixBudgetNetworkRxBytes", "networkRxBytes");
    private readonly TextBox budgetTx = BudgetBox("ChrixBudgetNetworkTxBytes", "networkTxBytes");
    private readonly ComboBox budgetAction = new()
        { Name = "ChrixBudgetAction", ItemsSource = new[] { "pause", "terminate" }, SelectedIndex = 0, MinWidth = 110 };
    private readonly Button applyBudget = new() { Name = "ChrixApplyBudget", Content = "应用预算" };
    private readonly Button clearBudget = new() { Name = "ChrixClearBudget", Content = "清除预算" };
    private readonly Button resumeBudget = new() { Name = "ChrixResumeBudget", Content = "恢复运行" };
    private readonly Button readBudget = new() { Name = "ChrixReadBudget", Content = "读取预算与计量" };
    private readonly TextBlock budgetState = Text("ChrixBudgetState");
    private readonly TextBlock metricsState = Text("ChrixMetricsState");
    private ChrixMachineIdentity? currentBound;
    private ManagementRoute? lastRoute;
    private CancellationTokenSource? lastSource;
    private string[] lastLockRows = [];
    private bool busy, disposed;

    internal ChrixSecurityCenter(ChrixWorkspacePage owner, CancellationToken stopping, ChrixTopologyHub? hub, TimeSpan? heartbeat)
    {
        Dispatcher.UIThread.VerifyAccess();
        this.owner = owner;
        this.stopping = stopping;
        this.hub = hub;
        feed = new ChrixEventFeed(heartbeat);
        feed.Changed += OnFeedChanged;

        var panel = new StackPanel { Spacing = 4 };
        var eventsHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        eventsHeader.Children.AddRange([retryEvents, readBudget]);
        panel.Children.AddRange([
            securityState, eventsHeader, eventsBox, securityLocks,
            captureEnabled, capturePrefixes, captureRetention, applyCapture, captureState,
            Row("vCPU ns", budgetCpu), Row("退休指令", budgetRetired), Row("内存字节", budgetMemory),
            Row("磁盘写入字节", budgetDisk), Row("网络 RX 字节", budgetRx), Row("网络 TX 字节", budgetTx),
            Row("越界动作", budgetAction), applyBudget, clearBudget, resumeBudget, budgetState, metricsState,
        ]);
        card = new Expander { Name = "ChrixSecurityCard", Header = "Chrix 安全中心 · 内核事件与预算", Content = panel };
        card.PropertyChanged += OnCardChanged;
        retryEvents.Click += (_, _) => Restart();
        applyCapture.Click += (_, _) => _ = ApplyCaptureAsync();
        applyBudget.Click += (_, _) => _ = ApplyBudgetAsync();
        clearBudget.Click += (_, _) => _ = ClearBudgetAsync();
        resumeBudget.Click += (_, _) => _ = ResumeBudgetAsync();
        readBudget.Click += (_, _) => _ = RefreshBudgetAsync();
        RefreshFromFeed();
    }

    internal Control View => card;

    private static TextBlock Text(string name) => new() { Name = name, TextWrapping = Avalonia.Media.TextWrapping.Wrap };

    private static TextBox BudgetBox(string name, string watermark) =>
        new() { Name = name, PlaceholderText = watermark, Width = 170, MaxLength = 17 };

    private static StackPanel Row(string label, Control control)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = label, Width = 96, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(control);
        return row;
    }

    private static string StateLabel(ChrixEventFeedState state) => state switch
    {
        ChrixEventFeedState.Idle => "未订阅",
        ChrixEventFeedState.Connecting => "连接中",
        ChrixEventFeedState.Subscribed => "已订阅",
        ChrixEventFeedState.Reconnecting => "重连中",
        ChrixEventFeedState.Unavailable => "不可用",
        ChrixEventFeedState.Revoked => "已撤销",
        _ => "未知",
    };

    private void OnCardChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (disposed || e.Property != Expander.IsExpandedProperty) return;
        if (card.IsExpanded) _ = RefreshBudgetAsync();
        UpdateControls();
    }

    /// <summary>Called by the page after a verified host observation. A null binding retires
    /// the subscription; the same binding keeps the live stream.</summary>
    internal void Sync(ChrixMachineIdentity? bound, ManagementRoute route, CancellationTokenSource source)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        if (bound is null)
        {
            Reset("未绑定已核验的 Chrix 会话。");
            return;
        }
        bool changed = currentBound != bound;
        currentBound = bound;
        lastRoute = route;
        lastSource = source;
        feed.Start(bound.Name, bound.InstanceId, owner.FeedConnector(route, source), stopping);
        if (changed)
        {
            captureState.Text = "捕获状态未知（events.configure 应答后才回显）。";
            budgetState.Text = "";
            metricsState.Text = "";
        }
        UpdateControls();
        if (changed || card.IsExpanded)
            Dispatcher.UIThread.Post(() => { if (!disposed && currentBound == bound) _ = RefreshBudgetAsync(); },
                DispatcherPriority.Background);
    }

    /// <summary>Retire the subscription and every projection (hide, session change, route
    /// loss, unload). No subscription survives an unverified binding.</summary>
    internal void Reset(string reason)
    {
        if (disposed) return;
        currentBound = null;
        lastRoute = null;
        lastSource = null;
        feed.Reset(reason);
        eventsBox.ItemsSource = null;
        securityLocks.ItemsSource = null;
        lastLockRows = [];
        captureState.Text = "";
        budgetState.Text = "";
        metricsState.Text = "";
        hub?.Publish(ChrixTopologySnapshot.Empty);
        UpdateControls();
    }

    private void Restart()
    {
        if (disposed || currentBound is not { } bound || lastRoute is not { } route || lastSource is not { } source) return;
        feed.Reset("手动重新订阅…");
        feed.Start(bound.Name, bound.InstanceId, owner.FeedConnector(route, source), stopping);
    }

    private void OnFeedChanged()
    {
        if (disposed) return;
        Dispatcher.UIThread.Post(RefreshFromFeed, DispatcherPriority.Background);
    }

    private void RefreshFromFeed()
    {
        if (disposed) return;
        var snap = feed.Snapshot();
        securityState.Text = $"{StateLabel(snap.State)} · {snap.Message} · 接受 {snap.Accepted} · 重复 {snap.Duplicates} · " +
            $"缺口 {snap.Gaps} · 丢弃 {snap.Dropped} · 无效 {snap.Invalid}" +
            (snap.UnknownKinds > 0 ? $" · 未知类型 {snap.UnknownKinds}" : "");
        eventsBox.ItemsSource = snap.Events.Select(FormatRow).ToArray();
        PublishTopology(snap);
        UpdateControls();
    }

    private static string FormatRow(ChrixFeedEvent item) => item.Gap
        ? $"缺口 #{item.Seq} · {item.Detail}"
        : item.Name.Length > 0
            ? $"#{item.Seq} · {item.Kind} · {item.Name} · {item.Detail}"
            : $"#{item.Seq} · {item.Kind} · {item.Detail}";

    private void PublishTopology(ChrixFeedSnapshot snap)
    {
        if (hub is null) return;
        if (currentBound is not { } bound)
        {
            hub.Publish(ChrixTopologySnapshot.Empty);
            return;
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int gaps = 0;
        ulong lastSeq = 0;
        foreach (var item in snap.Events)
        {
            if (item.Gap) { gaps++; continue; }
            counts[item.Kind] = counts.GetValueOrDefault(item.Kind) + 1;
            lastSeq = item.Seq;
        }
        var nodes = new List<string> { $"● {bound.Name} · {StateLabel(snap.State)} · 游标 #{lastSeq}" };
        foreach (string kind in ChrixEventWire.KernelKinds.Concat(ChrixEventWire.BudgetKinds))
            if (counts.TryGetValue(kind, out int count) && count > 0) nodes.Add($"  {kind} ×{count}");
        if (gaps > 0) nodes.Add($"  缺口 ×{gaps}");
        hub.Publish(new ChrixTopologySnapshot(StateLabel(snap.State), bound.Name, nodes, snap.Accepted, snap.Gaps, snap.Duplicates),
            Restart);
    }

    internal void UpdateControls()
    {
        if (disposed) return;
        var snap = feed.Snapshot();
        bool operable = !busy && owner.SecurityOperable;
        bool kernel = operable && snap.KernelEvents;
        bool budgets = operable && snap.Budgets;
        captureEnabled.IsEnabled = capturePrefixes.IsEnabled = captureRetention.IsEnabled = applyCapture.IsEnabled = kernel;
        budgetCpu.IsEnabled = budgetRetired.IsEnabled = budgetMemory.IsEnabled = budgetDisk.IsEnabled = budgetRx.IsEnabled =
            budgetTx.IsEnabled = budgetAction.IsEnabled = applyBudget.IsEnabled = clearBudget.IsEnabled = resumeBudget.IsEnabled =
            readBudget.IsEnabled = budgets;
        retryEvents.IsEnabled = !busy && currentBound != null &&
            snap.State is not (ChrixEventFeedState.Subscribed or ChrixEventFeedState.Connecting);
        var rows = currentBound is { } bound
            ? owner.SecurityLockRows(bound).Select(x => $"{x.Key} · {x.State}" +
                (x.Scope is null ? "" : $" · {x.Scope}") + (x.Bound is null ? "" : $" · {x.Bound}")).ToArray()
            : [];
        if (!rows.SequenceEqual(lastLockRows, StringComparer.Ordinal))
        {
            lastLockRows = rows;
            securityLocks.ItemsSource = rows;
        }
    }

    private Dictionary<string, string?> BudgetInputs() => new(StringComparer.Ordinal)
    {
        ["cpuTimeNs"] = budgetCpu.Text,
        ["retiredInstructions"] = budgetRetired.Text,
        ["memoryBytes"] = budgetMemory.Text,
        ["diskWriteBytes"] = budgetDisk.Text,
        ["networkRxBytes"] = budgetRx.Text,
        ["networkTxBytes"] = budgetTx.Text,
    };

    private async Task ApplyCaptureAsync()
    {
        if (busy || !owner.SecurityOperable) return;
        busy = true;
        UpdateControls();
        captureState.Text = "等待宿主裁决…";
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await owner.ConfigureCaptureAsync(captureEnabled.IsChecked == true,
                capturePrefixes.Text, captureRetention.Text, deadline.Token);
            if (!disposed) captureState.Text = result.Message;
        }
        finally
        {
            busy = false;
            if (!disposed) UpdateControls();
        }
    }

    private async Task ApplyBudgetAsync()
    {
        if (busy || !owner.SecurityOperable) return;
        busy = true;
        UpdateControls();
        budgetState.Text = "等待宿主裁决…";
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await owner.SetBudgetAsync(BudgetInputs(), budgetAction.SelectedItem as string ?? "pause", deadline.Token);
            if (!disposed) budgetState.Text = result.Message;
        }
        finally
        {
            busy = false;
            if (!disposed) UpdateControls();
        }
    }

    private async Task ClearBudgetAsync()
    {
        if (busy || !owner.SecurityOperable) return;
        busy = true;
        UpdateControls();
        budgetState.Text = "等待宿主裁决…";
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await owner.ClearBudgetAsync(deadline.Token);
            if (!disposed) budgetState.Text = result.Message;
        }
        finally
        {
            busy = false;
            if (!disposed) UpdateControls();
        }
    }

    private async Task ResumeBudgetAsync()
    {
        if (busy || !owner.SecurityOperable) return;
        busy = true;
        UpdateControls();
        budgetState.Text = "等待宿主裁决…";
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await owner.ResumeBudgetAsync(deadline.Token);
            if (!disposed) budgetState.Text = result.Message;
        }
        finally
        {
            busy = false;
            if (!disposed) UpdateControls();
        }
    }

    private async Task RefreshBudgetAsync()
    {
        if (busy || disposed || currentBound is not { } bound || !owner.SecurityOperable) return;
        busy = true;
        UpdateControls();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var (success, message, snapshot) = await owner.ReadBudgetStateAsync(deadline.Token);
            if (disposed || currentBound != bound) return;
            if (snapshot is not null)
            {
                budgetState.Text = snapshot.Budget;
                metricsState.Text = snapshot.Metrics;
            }
            else if (!success)
            {
                budgetState.Text = message;
            }
        }
        finally
        {
            busy = false;
            if (!disposed) UpdateControls();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        feed.Changed -= OnFeedChanged;
        card.PropertyChanged -= OnCardChanged;
        feed.Reset("安全中心已卸载。");
        _ = feed.DisposeAsync();
        hub?.Publish(ChrixTopologySnapshot.Empty);
    }
}
