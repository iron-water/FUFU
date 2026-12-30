using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HostConnection
{
    private enum ConnectionRole { Unbound, Control, External }
    // Allocate before hello or any asynchronous session load; completion order is not connection order.
    private readonly long _hookOrder = TeamHooks.NextConnectionOrder();
    private ConnectionRole _role;
    private string? _window;
    private bool _explicitHook;
    private CancellationTokenSource? _teamWatch;
    private Task _teamPump = Task.CompletedTask;

    // The read loop binds the connection before dispatching concurrent calls. The MCP adapter may
    // create its origin session, but never gets the local control stream or its human-only commands.
    // Hello.Client is a display/routing label only, not an authorization credential.
    private bool BindChannel(string op)
    {
        if (op == HostProtocol.Ops.Create) return true;
        var requested = op == HostProtocol.Ops.TeamExternal ? ConnectionRole.External : ConnectionRole.Control;
        if (_role == ConnectionRole.Unbound) _role = requested;
        return _role == requested;
    }

    private string BindWindow(Guid? id)
    {
        if (id == Guid.Empty) throw new ArgumentException("缺少窗口标识。");
        var key = id?.ToString("N") ?? _window ?? Guid.NewGuid().ToString("N");
        if (_window != null && _window != key) throw new InvalidOperationException("一条连接仅能管理一个对话窗口。");
        if (_window == null) runtime.Hub.Teams.Hooks.BindConnection(_hookOwner, key, _hookOrder);
        return _window = key;
    }

    private async Task<object> TeamSubscriptionAsync(HostRequest request, CancellationToken token)
    {
        await _subscriptionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) return Responded;
            var hub = runtime.Hub;
            if (request.Op == HostProtocol.Ops.TeamHook)
            {
                var args = Args<HostTeamHookArgs>(request);
                if (args.SessionId is { } id && (string.IsNullOrWhiteSpace(id) ||
                    hub.FindLive(id) == null && hub.Manager.Metadata.TryGetSession(id) == null))
                    throw new ArgumentException("找不到要挂钩的对话。");
                var window = BindWindow(args.WindowId);
                _explicitHook = true;
                await hub.Teams.Hooks.MoveAsync(_hookOwner, window, args.SessionId).ConfigureAwait(false);
                return args;
            }

            var subscribed = _teamWatch != null;
            await StopTeamWatchAsync().ConfigureAwait(false);
            if (request.Op == HostProtocol.Ops.TeamUnsubscribe) return subscribed;

            var subArgs = request.TypedArgs is HostTeamSubscribeArgs typed
                ? typed
                : request.HasRawArgs && request.Args.ValueKind == System.Text.Json.JsonValueKind.Object
                    ? HostProtocol.Read<HostTeamSubscribeArgs>(request)
                    : null;
            var alertsOnly = string.Equals(subArgs?.Mode, "alerts", StringComparison.OrdinalIgnoreCase);

            var seenVersions = new Dictionary<string, long>(StringComparer.Ordinal);
            var seenActivities = new Dictionary<string, (string? Activity, long Tokens)>(StringComparer.Ordinal);
            var seenAlertFingerprints = alertsOnly ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
            var fullRegistration = alertsOnly ? null : hub.Teams.EnterFullWatch();
            try
            {
                var (snapshot, changed, journalVersion) = hub.Teams.CaptureTeamWatchInitial(
                    alertsOnly, seenVersions, seenActivities, seenAlertFingerprints);
                var epoch = Guid.NewGuid().ToString("N");
                Reply(request.Id, new HostTeamSubscription(epoch, 0, snapshot));
                _teamWatch = CancellationTokenSource.CreateLinkedTokenSource(token);
                _teamPump = PumpTeamsAsync(epoch, alertsOnly, changed, journalVersion,
                    seenVersions, seenActivities, seenAlertFingerprints, fullRegistration, _teamWatch.Token);
                fullRegistration = null;
                return Responded;
            }
            finally
            {
                fullRegistration?.Dispose();
            }
        }
        finally { _subscriptionGate.Release(); }
    }

    private static readonly TimeSpan TransientTeamActivityCoalesce = TimeSpan.FromMilliseconds(200);

    private async Task PumpTeamsAsync(
        string epoch,
        bool alertsOnly,
        Task changed,
        long lastJournalVersion,
        Dictionary<string, long> seenVersions,
        Dictionary<string, (string? Activity, long Tokens)> seenActivities,
        Dictionary<string, string>? seenAlertFingerprints,
        IDisposable? fullWatchRegistration,
        CancellationToken token)
    {
        long seq = 0;
        var lastSentTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (!token.IsCancellationRequested)
            {
                await changed.WaitAsync(token).ConfigureAwait(false);
                // 持久化日志变化立即推送（0ms）；纯瞬态活动阶段抖动在 200ms 窗口内合并，且仅发送几十字节微帧。
                if (!alertsOnly && runtime.Hub.Teams.JournalWatchVersion == lastJournalVersion)
                {
                    var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(lastSentTicks);
                    if (elapsed < TransientTeamActivityCoalesce)
                    {
                        var delay = Task.Delay(TransientTeamActivityCoalesce - elapsed, token);
                        var journal = runtime.Hub.Teams.WaitJournalWatchChange(lastJournalVersion);
                        await Task.WhenAny(delay, journal).WaitAsync(token).ConfigureAwait(false);
                    }
                }
                var (delta, activity, nextChanged, nextVersion) = runtime.Hub.Teams.CaptureTeamWatchDelta(
                    alertsOnly, lastJournalVersion, seenVersions, seenActivities, seenAlertFingerprints);
                changed = nextChanged;
                lastJournalVersion = nextVersion;

                ReadOnlyMemory<byte>[]? chunks = null;
                if (delta is not null)
                    chunks = HostProtocol.SerializeTeamDeltaFrameChunks(epoch, ++seq, delta);
                else if (activity is not null)
                    chunks = HostProtocol.SerializeTeamActivityFrameChunks(epoch, ++seq, activity);

                if (chunks is null) continue;
                var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!TryDeliverChunks(chunks, flushed)) { Lagged(); return; }
                await flushed.Task.WaitAsync(token).ConfigureAwait(false);
                lastSentTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            runtime.Log.Write("team stream failed: " + error.Message);
            await _aborted.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            fullWatchRegistration?.Dispose();
        }
    }

    // Serialized with subscription changes and connection cleanup. The pump never takes this gate.
    private async Task StopTeamWatchAsync()
    {
        if (_teamWatch is not { } watch) return;
        _teamWatch = null;
        await watch.CancelAsync().ConfigureAwait(false);
        await _teamPump.ConfigureAwait(false);
        watch.Dispose();
    }
}
