using System.Threading.Channels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>
/// 每个窗口只有一个读者。默认以轻量化 Alerts 模式订阅（无人工待办时零活动唤醒）；
/// 仅在打开 /team 拓扑或收件箱侧栏时按需升至 Full 模式，离开即降回 Alerts。
/// </summary>
internal sealed class FuiLabmemFeed : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Channel<string?> _hooks = Channel.CreateBounded<string?>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Lock _modeGate = new();
    private CancellationTokenSource? _watchStepCts;
    private volatile bool _fullWatch;
    private readonly Task _pump;
    private readonly Action? _wake;
    private string? _conversation;
    private TeamResult? _pending;
    private string? _error;

    internal RemoteTeamClient Client { get; }

    internal FuiLabmemFeed(RemoteTeamClient client, Action? wake, CancellationToken ct)
    {
        Client = client;
        _wake = wake;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pump = Task.Run(() => Task.WhenAll(WatchAsync(_lifetime.Token), HooksAsync(_lifetime.Token)));
    }

    internal TeamResult? TakeSnapshot() => Interlocked.Exchange(ref _pending, null);
    internal string? TakeError() => Interlocked.Exchange(ref _error, null);

    internal void SetFullWatch(bool full)
    {
        CancellationTokenSource? toCancel = null;
        lock (_modeGate)
        {
            if (_fullWatch == full) return;
            _fullWatch = full;
            toCancel = _watchStepCts;
        }
        try { toCancel?.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal void SetConversation(string? id)
    {
        if (_conversation == id) return;
        _conversation = id;
        _hooks.Writer.TryWrite(id);
    }

    private void Report(Exception ex)
    {
        Interlocked.Exchange(ref _error, ex.GetBaseException().Message);
        _wake?.Invoke();
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        var reported = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var mode = _fullWatch ? TeamWatchMode.Full : TeamWatchMode.Alerts;
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_modeGate)
                {
                    if ((_fullWatch ? TeamWatchMode.Full : TeamWatchMode.Alerts) != mode)
                        continue;
                    _watchStepCts = stepCts;
                }
                try
                {
                    await foreach (var result in Client.WatchAsync(mode, stepCts.Token).ConfigureAwait(false))
                    {
                        reported = false;
                        Interlocked.Exchange(ref _pending, result);
                        _wake?.Invoke();
                    }
                    if (!ct.IsCancellationRequested && (_fullWatch ? TeamWatchMode.Full : TeamWatchMode.Alerts) == mode)
                        return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && stepCts.IsCancellationRequested)
                {
                    // 模式切换（Alerts <-> Full），立即按新模式无缝续订。
                }
                catch (HostUnavailableException ex) when (!ct.IsCancellationRequested)
                {
                    // 首次订阅未建立时还没有自动重连的观察者。只重试订阅，不重放任何操作。
                    if (!reported) Report(ex);
                    reported = true;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
                finally
                {
                    lock (_modeGate)
                    {
                        if (ReferenceEquals(_watchStepCts, stepCts)) _watchStepCts = null;
                    }
                }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    private async Task HooksAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var id in _hooks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await Client.SetConversationHookAsync(id, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Report(ex); }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Report(ex); }
    }

    public async ValueTask DisposeAsync()
    {
        _hooks.Writer.TryComplete();
        _lifetime.Cancel();
        try { await _pump.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); } // 最后一个标签释放运行时，由共享客户端关闭连接并撤钩。
    }
}
