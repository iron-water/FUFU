using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// 一个窗口共用一条团队连接。命令可并发，断线不重发；重连时只恢复窗口当前对话和当前所需模式的团队投影。
/// 观察者不占用会话订阅，也不影响团队寿命；空闲窗口按 Alerts 模式零抖动订阅，打开拓扑/收件箱按需升至 Full 模式。
/// </summary>
public sealed class RemoteTeamClient(RemoteSessionOptions options) : IAsyncDisposable
{
    private sealed class WatcherEntry(Channel<TeamResult> channel, TeamWatchMode mode)
    {
        public Channel<TeamResult> Channel { get; } = channel;
        public TeamWatchMode Mode { get; set; } = mode;
    }

    private readonly RemoteSessionOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly Guid _windowId = Guid.NewGuid();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<WatcherEntry> _watchers = [];
    private FumoHostClient? _client;
    private HostTeamSubscription? _subscription;
    private TeamWatchMode? _subscribedMode;

    // Publish intent before waiting on connection I/O. A queued, superseded switch must never
    // restore an older conversation after a reconnect. Only the gate holder updates acknowledgments.
    private sealed class HookIntent(string? session)
    {
        public string? Session { get; } = session;
        public HostRequestException? Rejection;
    }
    private HookIntent _requested = new(null);
    private string? _confirmed;
    private string? _applied;
    private Task? _driver;
    private int _disposed;

    public string? LastConnectionError { get; private set; }

    public async Task<TeamResult> TeamAsync(TeamCommand command, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        Task<TeamResult> pending;
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
            // Enter the transport's send queue before a subsequent window move can overtake us.
            pending = client.TeamAsync(command, linked.Token);
        }
        finally { _gate.Release(); }
        // A wait must not block a concurrent reply, stop or window transition.
        return await pending.ConfigureAwait(false);
    }

    /// <summary>切换对话直接传新 ID。临时查看拓扑、遮罩或最小化不撤钩；仅真正解除窗口对话时传 null。</summary>
    public async Task SetConversationHookAsync(string? sessionId, CancellationToken ct = default)
    {
        if (sessionId != null) ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ct.ThrowIfCancellationRequested();
        var token = _lifetime.Token;
        token.ThrowIfCancellationRequested();
        var intent = new HookIntent(sessionId);
        Interlocked.Exchange(ref _requested, intent);
        // Once published, only a newer window intent or disposal can revoke it. Canceling the wait
        // must not discard a reply to a move already in flight and confuse the next restoration.
        await CommitHookAsync(intent, token).WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task CommitHookAsync(HookIntent intent, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(intent, Volatile.Read(ref _requested)))
            {
                if (intent.Session == null && _client is not { Completion.IsCompleted: false })
                    _confirmed = null;
                else
                {
                    // A first hook may itself encounter a restarting host, with no watch yet.
                    _driver ??= Task.Run(DriveAsync);
                    await ConnectLockedAsync(token).ConfigureAwait(false);
                }
            }
            if (intent.Rejection != null) throw intent.Rejection;
        }
        finally { _gate.Release(); }
    }

    private async Task SyncHookLockedAsync(FumoHostClient client)
    {
        while (true)
        {
            var intent = Volatile.Read(ref _requested);
            if (intent.Session != _applied)
            {
                try
                {
                    await client.RequestAsync(HostProtocol.Ops.TeamHook,
                        new HostTeamHookArgs(_windowId, intent.Session), _lifetime.Token).ConfigureAwait(false);
                    _applied = intent.Session;
                    LastConnectionError = null;
                }
                catch (HostRequestException error)
                {
                    // A rejected switch leaves the previous confirmed hook intact. If that hook
                    // itself vanished during a restart, drop it without poisoning the read-only feed.
                    intent.Rejection = error;
                    LastConnectionError = error.Message;
                    var fallback = intent.Session == _confirmed ? null : _confirmed;
                    Interlocked.CompareExchange(ref _requested, new HookIntent(fallback), intent);
                    continue;
                }
            }
            _confirmed = _applied;
            if (ReferenceEquals(intent, Volatile.Read(ref _requested))) return;
        }
    }

    private TeamWatchMode DesiredModeLocked() =>
        _watchers.Any(w => w.Mode == TeamWatchMode.Full) ? TeamWatchMode.Full : TeamWatchMode.Alerts;

    /// <summary>每个观察者立即收到最新完整投影；慢读者只保留最新一份。最后一个观察者离开后退订。</summary>
    public IAsyncEnumerable<TeamResult> WatchAsync(CancellationToken ct = default) =>
        WatchAsync(TeamWatchMode.Full, ct);

    /// <summary>按需指定订阅模式（Alerts 仅收人工待办/目录变更，Full 含拓扑与活动微帧）；多观察者自动取最宽模式。</summary>
    public async IAsyncEnumerable<TeamResult> WatchAsync(TeamWatchMode mode, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateBounded<TeamResult>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest,
        });
        var entry = new WatcherEntry(channel, mode);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            _watchers.Add(entry);
            try
            {
                var client = await ConnectLockedAsync(linked.Token).ConfigureAwait(false);
                var desired = DesiredModeLocked();
                if (_subscription is null || _subscribedMode != desired)
                {
                    try
                    {
                        var sub = await SubscribeLockedAsync(client, desired, linked.Token).ConfigureAwait(false);
                        PublishLocked(sub, activityOnly: false);
                    }
                    catch (OperationCanceledException)
                    {
                        _watchers.Remove(entry);
                        if (_watchers.Count == 0)
                            await UnsubscribeLockedAsync().ConfigureAwait(false);
                        throw;
                    }
                }
                else
                {
                    channel.Writer.TryWrite(_subscription.Snapshot);
                }
            }
            catch
            {
                _watchers.Remove(entry);
                throw;
            }
        }
        finally { _gate.Release(); }
        try
        {
            await foreach (var update in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return update;
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_watchers.Remove(entry))
                {
                    if (_watchers.Count == 0)
                    {
                        await UnsubscribeLockedAsync().ConfigureAwait(false);
                    }
                    else if (_client is { Completion.IsCompleted: false } liveClient)
                    {
                        var desired = DesiredModeLocked();
                        if (_subscribedMode != desired)
                        {
                            try
                            {
                                var sub = await SubscribeLockedAsync(liveClient, desired, _lifetime.Token).ConfigureAwait(false);
                                _subscription = sub;
                            }
                            catch (HostUnavailableException) { }
                            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
                        }
                    }
                }
            }
            finally { _gate.Release(); }
        }
    }

    private async Task UnsubscribeLockedAsync()
    {
        _subscription = null;
        _subscribedMode = null;
        if (_client is not { Completion.IsCompleted: false } client) return;
        try { await client.RequestAsync(HostProtocol.Ops.TeamUnsubscribe, null, _lifetime.Token).ConfigureAwait(false); }
        catch (HostUnavailableException) { /* The connection has already abandoned its subscription. */ }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task<HostTeamSubscription> SubscribeLockedAsync(FumoHostClient client, TeamWatchMode mode, CancellationToken token)
    {
        var args = mode == TeamWatchMode.Alerts ? new HostTeamSubscribeArgs("alerts") : new HostTeamSubscribeArgs("full");
        var snapshot = await client.RequestAsync<HostTeamSubscription>(HostProtocol.Ops.TeamSubscribe, args, token).ConfigureAwait(false);
        _subscribedMode = mode;
        // A switch may have arrived while the initial snapshot was in flight.
        await SyncHookLockedAsync(client).ConfigureAwait(false);
        return snapshot;
    }

    private async Task<FumoHostClient> ConnectLockedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_client is { Completion.IsCompleted: false } live)
        {
            await SyncHookLockedAsync(live).ConfigureAwait(false);
            return live;
        }
        await DisconnectLockedAsync().ConfigureAwait(false);
        var client = await RemoteSession.ConnectAsync(_options, token).ConfigureAwait(false);
        try
        {
            LastConnectionError = null;
            await SyncHookLockedAsync(client).ConfigureAwait(false);
            if (_watchers.Count != 0)
                PublishLocked(await SubscribeLockedAsync(client, DesiredModeLocked(), _lifetime.Token).ConfigureAwait(false), activityOnly: false);
            _client = client;
            _driver ??= Task.Run(DriveAsync);
            return client;
        }
        catch
        {
            _applied = null;
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void PublishLocked(HostTeamSubscription current, bool activityOnly)
    {
        _subscription = current;
        var payload = activityOnly ? current.Snapshot with { IsActivityOnly = true } : current.Snapshot;
        foreach (var watcher in _watchers)
        {
            if (activityOnly && watcher.Mode == TeamWatchMode.Alerts) continue;
            watcher.Channel.Writer.TryWrite(payload);
        }
    }

    private static TeamResult MergeDelta(TeamResult previous, TeamDeltaPayload delta)
    {
        var map = new Dictionary<string, TeamSnapshot>(previous.Teams.Length + delta.Upserted.Length, StringComparer.Ordinal);
        foreach (var t in previous.Teams) map[t.Id] = t;
        foreach (var id in delta.Removed) map.Remove(id);
        foreach (var t in delta.Upserted) map[t.Id] = t;
        var ordered = map.Values
            .OrderByDescending(t => t.Updated)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToArray();
        return new TeamResult(ordered);
    }

    private static TeamResult? ApplyActivity(TeamResult previous, TeamActivityPayload activity)
    {
        if (activity.Updates.Length == 0 || previous.Teams.Length == 0) return null;
        var byTeam = activity.Updates.GroupBy(u => u.TeamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        TeamSnapshot[]? updatedTeams = null;
        for (var t = 0; t < previous.Teams.Length; t++)
        {
            var team = previous.Teams[t];
            if (!byTeam.TryGetValue(team.Id, out var ticks)) continue;
            TeamMember[]? updatedMembers = null;
            long? nextTeamTokens = null;
            foreach (var tick in ticks)
            {
                if (tick.TeamTokens is { } tt) nextTeamTokens = tt;
                for (var m = 0; m < team.Members.Length; m++)
                {
                    var cur = (updatedMembers ?? team.Members)[m];
                    if (cur.Id != tick.MemberId) continue;
                    var nextTokens = tick.MemberTokens ?? cur.Tokens;
                    if (string.Equals(cur.Activity, tick.Activity, StringComparison.Ordinal) && cur.Tokens == nextTokens)
                        break;
                    updatedMembers ??= team.Members.ToArray();
                    updatedMembers[m] = cur with { Activity = tick.Activity, Tokens = nextTokens };
                    break;
                }
            }
            var billChanged = nextTeamTokens is { } nt && nt != team.Bill.Tokens;
            if (updatedMembers != null || billChanged)
            {
                updatedTeams ??= previous.Teams.ToArray();
                updatedTeams[t] = team with
                {
                    Members = updatedMembers ?? team.Members,
                    Bill = billChanged ? team.Bill with { Tokens = nextTeamTokens!.Value } : team.Bill,
                };
            }
        }
        return updatedTeams == null ? null : new TeamResult(updatedTeams) { IsActivityOnly = true };
    }

    private async Task DriveAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            FumoHostClient? client = null;
            try
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_client == null && _watchers.Count == 0 && Volatile.Read(ref _requested).Session == null)
                    {
                        _driver = null;
                        return;
                    }
                    client = await ConnectLockedAsync(token).ConfigureAwait(false);
                }
                finally { _gate.Release(); }
                await foreach (var frame in client.Frames.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (frame.Type is not (HostProtocol.Frames.Team or HostProtocol.Frames.TeamDelta or HostProtocol.Frames.TeamActivity))
                        continue;
                    await _gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (_client != client) break;
                        if (_subscription is not { } current || frame.Epoch != current.Epoch || frame.Seq <= current.Seq) continue;
                        if (frame.Type == HostProtocol.Frames.Team)
                        {
                            PublishLocked(new(frame.Epoch, frame.Seq, HostProtocol.Read<TeamResult>(frame)), activityOnly: false);
                        }
                        else if (frame.Type == HostProtocol.Frames.TeamDelta)
                        {
                            var merged = MergeDelta(current.Snapshot, HostProtocol.Read<TeamDeltaPayload>(frame));
                            PublishLocked(new(frame.Epoch, frame.Seq, merged), activityOnly: false);
                        }
                        else
                        {
                            var updated = ApplyActivity(current.Snapshot, HostProtocol.Read<TeamActivityPayload>(frame));
                            if (updated is not null)
                                PublishLocked(new(frame.Epoch, frame.Seq, updated), activityOnly: true);
                            else
                                _subscription = current with { Seq = frame.Seq };
                        }
                    }
                    finally { _gate.Release(); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { LastConnectionError = error.Message; }

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_client != client) continue;
                await DisconnectLockedAsync().ConfigureAwait(false);
            }
            finally { _gate.Release(); }
            await Task.Delay(_options.ReconnectDelay, token).ConfigureAwait(false);
        }
    }

    private async Task DisconnectLockedAsync()
    {
        var client = _client;
        _client = null;
        _applied = null;
        _subscription = null;
        _subscribedMode = null;
        if (client != null) await client.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var watcher in _watchers) watcher.Channel.Writer.TryComplete();
            _watchers.Clear();
            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        if (_driver != null)
        {
            try { await _driver.ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        }
        _lifetime.Dispose();
    }
}
