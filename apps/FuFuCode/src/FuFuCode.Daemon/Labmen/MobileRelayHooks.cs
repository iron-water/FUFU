namespace FuFuCode.Daemon;

/// <summary>
/// F7：手机中继的团队窗口挂钩。每台手机设备固定映射到一个稳定窗口（<c>mobile:{deviceId}</c>），
/// 短暂网络中断时保留窗口挂钩五分钟；同一设备的新连接顶替旧连接后，旧连接的迟到断开与旧定时器失效；
/// 明确取消订阅与凭证吊销立即释放窗口挂钩。所有时间判断使用 <see cref="TimeProvider"/>，可直接用假时钟测试。
/// 服务正常停止由宿主最终调用 <see cref="DisposeAsync"/> 处理（不启动五分钟保留，不作为断网事件）。
/// </summary>
internal sealed class MobileRelayHooks(TeamHooks hooks, TimeProvider clock) : IAsyncDisposable
{
    internal static readonly TimeSpan DisconnectRetention = TimeSpan.FromMinutes(5);
    internal const int MaxRetiredConnections = 2048;
    internal const int MaxRevokedDevices = 1024;
    private static readonly TimeSpan IdleDeviceRetention = TimeSpan.FromMinutes(5);

    private sealed class Device(string id)
    {
        public string Id { get; } = id;
        public string Window { get; } = "mobile:" + id;
        public Guid? ConnectionId;
        public object? Owner;
        public string? Session;
        public bool Disconnected;
        public long DisconnectedAt;
        public long LastSeen;
        public long Generation;
        public ITimer? Timer;
    }

    private sealed record GraceExpiry(Device Device, long Generation, Guid ConnectionId);

    private readonly SemaphoreSlim _gate = new(1, 1);
    // Only devices with an active connection/window or a pending grace timer stay here; released devices
    // are removed immediately and stale connection IDs move to the bounded tombstone below.
    private readonly Dictionary<string, Device> _devices = new(StringComparer.Ordinal);
    // Bounded recent connection tombstones (oldest evicted) so long-lived hosts do not retain every
    // historical transport forever while late callbacks from just-replaced connections stay fenced.
    private readonly HashSet<Guid> _retired = [];
    private readonly Queue<Guid> _retiredOrder = [];
    // Bounded revoked-device tombstones: revocation must also fence a late subscribe that arrives
    // with a fresh connection id after the revoke call (e.g. an in-flight request from a just-paired socket).
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private readonly Queue<string> _revokedOrder = [];
    private int _disposed;

    /// <summary>
    /// 处理一条设备连接事件：
    /// <paramref name="disconnected"/> 为 true 表示网络中断（保留挂钩五分钟）；
    /// 否则 <paramref name="sessionId"/> 非空表示新增/切换订阅，为空表示明确取消订阅（立即释放）。
    /// 服务正常停止不调用本方法，由宿主调用 <see cref="DisposeAsync"/>。
    /// </summary>
    public async Task ChangeAsync(string deviceId, Guid connectionId, string? sessionId, bool disconnected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (connectionId == Guid.Empty) throw new ArgumentException("缺少设备连接标识。", nameof(connectionId));
        var session = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (RejectFenced(deviceId, connectionId, session, disconnected)) return;

            var now = clock.GetTimestamp();
            PruneIdleLocked(now);
            if (!_devices.TryGetValue(deviceId, out var device))
            {
                if (disconnected || session is null) return;
                device = new Device(deviceId) { LastSeen = now };
                _devices.Add(deviceId, device);
            }

            await ExpireIfDueLockedAsync(device).ConfigureAwait(false);

            // Lazy expiry may have released the hook, removed the device and retired its old connection ID.
            if (RejectFenced(deviceId, connectionId, session, disconnected)) return;
            if (!_devices.TryGetValue(deviceId, out device))
            {
                if (disconnected || session is null) return;
                device = new Device(deviceId) { LastSeen = now };
                _devices.Add(deviceId, device);
            }
            device.LastSeen = now;

            if (disconnected)
            {
                await DisconnectLockedAsync(device, connectionId).ConfigureAwait(false);
                return;
            }

            if (session is null)
            {
                await UnsubscribeLockedAsync(device, connectionId).ConfigureAwait(false);
                return;
            }

            await SubscribeLockedAsync(device, connectionId, session).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 凭证吊销：立即释放该设备的窗口挂钩，并废止其当前连接与待触发定时器。
    /// 即使该设备当前没有活动挂钩也会记下吊销墓碑，阻止吊销后才到达的 subscribe 重新挂钩。
    /// </summary>
    public async Task RevokeAsync(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            RememberRevoked(deviceId);
            if (_devices.TryGetValue(deviceId, out var device))
                await ReleaseHookLockedAsync(device).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 宿主正常停止时调用：注销全部定时器并清理窗口挂钩，使用 stopping 语义，不产生团队生命周期切换。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var device in _devices.Values)
            {
                device.Generation++;
                DisposeTimer(device);
                device.Disconnected = false;
                device.DisconnectedAt = 0;
                var owner = device.Owner;
                device.Owner = null;
                device.Session = null;
                device.ConnectionId = null;
                if (owner is null) continue;
                try
                {
                    await hooks.DisconnectAsync(owner, device.Window, stopping: true).ConfigureAwait(false);
                }
                catch { }
            }
            _devices.Clear();
            _retired.Clear();
            _retiredOrder.Clear();
            _revoked.Clear();
            _revokedOrder.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DisconnectLockedAsync(Device device, Guid connectionId)
    {
        // A disconnect from a connection that no longer owns the device window is a late callback:
        // it must not touch the current hook. Repeated transport errors keep the original deadline.
        if (device.ConnectionId != connectionId || device.Disconnected) return;

        if (device.Session is null || device.Owner is null)
        {
            // There is no hooked session to retain; clear the idle connection entry immediately.
            await ReleaseHookLockedAsync(device).ConfigureAwait(false);
            return;
        }

        device.Disconnected = true;
        device.DisconnectedAt = clock.GetTimestamp();
        var generation = ++device.Generation;
        DisposeTimer(device);
        device.Timer = clock.CreateTimer(OnGraceTimer, new GraceExpiry(device, generation, connectionId),
            DisconnectRetention, Timeout.InfiniteTimeSpan);
    }

    private async Task UnsubscribeLockedAsync(Device device, Guid connectionId)
    {
        // Explicit unsubscribe keeps the live connection/window entry (only the session hook is released),
        // so this connection is deliberately NOT retired and may subscribe again afterwards.
        if (device.ConnectionId != connectionId) return;

        device.Generation++;
        DisposeTimer(device);
        device.Disconnected = false;
        device.DisconnectedAt = 0;
        if (device.Session is null) return;

        var owner = device.Owner;
        device.Session = null;
        if (owner is not null)
            await hooks.MoveAsync(owner, device.Window, null).ConfigureAwait(false);
    }

    private async Task SubscribeLockedAsync(Device device, Guid connectionId, string session)
    {
        if (device.ConnectionId == connectionId)
        {
            // Same live connection: cancel any pending grace and switch/restore its subscription.
            device.Generation++;
            DisposeTimer(device);
            device.Disconnected = false;
            device.DisconnectedAt = 0;
            if (device.Owner is { } current)
            {
                await hooks.MoveAsync(current, device.Window, session).ConfigureAwait(false);
                device.Session = session;
                return;
            }
            var owner = new object();
            hooks.BindConnection(owner, device.Window, TeamHooks.NextConnectionOrder());
            await hooks.MoveAsync(owner, device.Window, session).ConfigureAwait(false);
            device.Owner = owner;
            device.Session = session;
            return;
        }

        // A different connection takes over the same stable device window. Reserve the higher
        // connection order before awaiting so the displaced connection can never regain the window.
        var previousConnection = device.ConnectionId;
        var previousOwner = device.Owner;
        device.Generation++;
        DisposeTimer(device);
        device.Disconnected = false;
        device.DisconnectedAt = 0;

        var replacement = new object();
        hooks.BindConnection(replacement, device.Window, TeamHooks.NextConnectionOrder());
        await hooks.MoveAsync(replacement, device.Window, session).ConfigureAwait(false);

        if (previousConnection is { } oldId) RetireConnection(oldId);
        device.ConnectionId = connectionId;
        device.Owner = replacement;
        device.Session = session;

        if (previousOwner is not null)
        {
            // The replacement is already the window's latest generation: closing the old
            // TeamHooks entry can only release that connection, never apply lifetime transitions.
            await hooks.DisconnectAsync(previousOwner, device.Window).ConfigureAwait(false);
        }
    }

    private async Task ExpireIfDueLockedAsync(Device device)
    {
        if (!device.Disconnected || device.Session is null || device.Owner is null) return;
        if (clock.GetElapsedTime(device.DisconnectedAt, clock.GetTimestamp()) < DisconnectRetention) return;
        await ReleaseHookLockedAsync(device).ConfigureAwait(false);
    }

    private async Task ReleaseHookLockedAsync(Device device)
    {
        var owner = device.Owner;
        var connection = device.ConnectionId;
        device.Generation++;
        DisposeTimer(device);
        device.Disconnected = false;
        device.DisconnectedAt = 0;
        device.Owner = null;
        device.Session = null;
        device.ConnectionId = null;
        if (connection is { } id) RetireConnection(id);
        if (_devices.TryGetValue(device.Id, out var current) && ReferenceEquals(current, device))
            _devices.Remove(device.Id);
        if (owner is not null)
            await hooks.DisconnectAsync(owner, device.Window).ConfigureAwait(false);
    }

    private void OnGraceTimer(object? state)
    {
        if (state is GraceExpiry expiry)
            _ = ExpireAsync(expiry);
    }

    private async Task ExpireAsync(GraceExpiry expiry)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                var device = expiry.Device;
                if (!_devices.TryGetValue(device.Id, out var current) || !ReferenceEquals(current, device)) return;
                if (device.Generation != expiry.Generation ||
                    device.ConnectionId != expiry.ConnectionId ||
                    !device.Disconnected || device.Session is null || device.Owner is null)
                    return;
                await ReleaseHookLockedAsync(device).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch
        {
            // Timer callbacks run detached; stale/disposal races must never surface as unobserved exceptions.
        }
    }

    private bool RejectFenced(string deviceId, Guid connectionId, string? session, bool disconnected)
    {
        if (!_revoked.Contains(deviceId) && !_retired.Contains(connectionId)) return false;
        // Positive signals from a revoked/replaced connection are invalid operations; negative or
        // network-drop notifications from stale connections are harmless no-ops.
        if (!disconnected && session is not null)
            throw new InvalidOperationException("该设备连接已失效或凭证已吊销。");
        return true;
    }

    private void RetireConnection(Guid connectionId)
    {
        if (!_retired.Add(connectionId)) return;
        _retiredOrder.Enqueue(connectionId);
        while (_retired.Count > MaxRetiredConnections)
            _retired.Remove(_retiredOrder.Dequeue());
    }

    private void RememberRevoked(string deviceId)
    {
        if (!_revoked.Add(deviceId)) return;
        _revokedOrder.Enqueue(deviceId);
        while (_revoked.Count > MaxRevokedDevices)
            _revoked.Remove(_revokedOrder.Dequeue());
    }

    private void PruneIdleLocked(long now)
    {
        List<string>? idle = null;
        foreach (var (id, device) in _devices)
        {
            if (device.Owner is not null || device.Timer is not null || device.Disconnected ||
                device.ConnectionId is not null)
                continue;
            if (clock.GetElapsedTime(device.LastSeen, now) <= IdleDeviceRetention) continue;
            (idle ??= []).Add(id);
        }
        if (idle is null) return;
        foreach (var id in idle) _devices.Remove(id);
    }

    private static void DisposeTimer(Device device)
    {
        device.Timer?.Dispose();
        device.Timer = null;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(MobileRelayHooks));
    }
}
