using System.Threading.Channels;

namespace FuFuCode.Fufu.Im;

/// <summary>One bounded, serial worker per platform. No desktop session or command dispatch is exposed.</summary>
public sealed class ImHost : IAsyncDisposable
{
    public const int MaxTextLength = 16_000;
    public const int MaxIdLength = 512;

    /// <summary>Exact, case-sensitive sender match. An empty/null allowlist denies everyone.</summary>
    public static bool IsSenderAllowed(ImChannelOptions options, string? senderId)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(senderId) || senderId.Length > MaxIdLength) return false;
        return options.AllowedSenders?.Contains(senderId, StringComparer.Ordinal) == true;
    }
    private readonly List<ChannelState> _channels = [];
    private readonly Func<ImMessage, CancellationToken, Task<string>> _reply;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycle = new();
    private Task[] _tasks = [];
    private Task? _shutdown;
    private bool _started;

    public ImHost(IEnumerable<(IImAdapter Adapter, ImChannelOptions Options)> channels,
        Func<ImMessage, CancellationToken, Task<string>> reply, Action<string>? log = null,
        int queueCapacity = 64)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (queueCapacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        _reply = reply;
        _log = log;
        var platforms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (adapter, options) in channels)
        {
            if (!options.Enabled) continue;
            if (!platforms.Add(adapter.Platform)) throw new ArgumentException("Duplicate IM platform");
            _channels.Add(new ChannelState(adapter, options, queueCapacity));
        }
    }

    public void Start()
    {
        lock (_lifecycle)
        {
            if (_shutdown is not null) throw new ObjectDisposedException(nameof(ImHost));
            if (_started) return;
            _started = true;
            _tasks = _channels.SelectMany(channel => new[]
            {
                Task.Run(() => ReceiveAsync(channel, _stop.Token)),
                Task.Run(() => ConsumeAsync(channel, _stop.Token)),
            }).ToArray();
        }
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        lock (_lifecycle)
        {
            _shutdown ??= ShutdownAsync();
            return _shutdown.WaitAsync(ct);
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task ShutdownAsync()
    {
        // Cancellation is issued even when Start was never called.
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* A faulty cancellation callback must not prevent other channels stopping. */ }
        foreach (var channel in _channels) channel.Queue.Writer.TryComplete();
        try { await Task.WhenAll(_tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var channel in _channels)
            {
                try
                {
                    if (channel.Adapter is IAsyncDisposable asyncDisposable)
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    else if (channel.Adapter is IDisposable disposable)
                        disposable.Dispose();
                }
                catch (Exception ex) { Log(channel, "dispose", ex); }
            }
            _stop.Dispose();
        }
    }

    private async Task ReceiveAsync(ChannelState channel, CancellationToken ct)
    {
        var delaySeconds = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await channel.Adapter.RunAsync((message, callbackToken) =>
                {
                    if (!ct.IsCancellationRequested && !callbackToken.IsCancellationRequested)
                        channel.TryEnqueue(message);
                    return Task.CompletedTask;
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Log(channel, "receive", ex); }
            // A returning/failing adapter cannot spin or take down another channel.
            if (ct.IsCancellationRequested) break;
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false);
            delaySeconds = Math.Min(delaySeconds * 2, 60);
        }
    }

    private async Task ConsumeAsync(ChannelState channel, CancellationToken ct)
    {
        await foreach (var message in channel.Queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
                turn.CancelAfter(TimeSpan.FromSeconds(90));
                var response = await _reply(message, turn.Token).ConfigureAwait(false);
                turn.Token.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(response))
                    await channel.Adapter.SendAsync(message, response, turn.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // No retry after an ambiguous send, and no sensitive exception body in IM/logs.
                Log(channel, "message", ex);
            }
        }
    }

    private void Log(ChannelState channel, string operation, Exception exception)
    {
        try { _log?.Invoke($"IM {channel.Adapter.Platform} {operation} failed ({exception.GetType().Name})"); }
        catch { /* Diagnostics must never break an adapter's lifecycle. */ }
    }

    private sealed class ChannelState
    {
        private const int DedupCapacity = 4096;
        private readonly HashSet<string> _allowed;
        private readonly HashSet<(string Conversation, string Sender, string Message)> _seen = [];
        private readonly Queue<((string Conversation, string Sender, string Message) Key, long Tick)> _recent = [];
        private readonly object _gate = new();
        public IImAdapter Adapter { get; }
        public Channel<ImMessage> Queue { get; }

        public ChannelState(IImAdapter adapter, ImChannelOptions options, int capacity)
        {
            Adapter = adapter;
            _allowed = new HashSet<string>(options.AllowedSenders ?? [], StringComparer.Ordinal);
            Queue = Channel.CreateBounded<ImMessage>(new BoundedChannelOptions(capacity)
            {
                SingleReader = true, SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
        }

        public void TryEnqueue(ImMessage message)
        {
            if (message is null || !string.Equals(message.Platform, Adapter.Platform, StringComparison.Ordinal)
                || !ValidId(message.ConversationId) || !ValidId(message.SenderId) || !ValidId(message.MessageId)
                || !_allowed.Contains(message.SenderId)
                || string.IsNullOrWhiteSpace(message.Text) || message.Text.Length > MaxTextLength
                || (message.ReplyToId is not null && !ValidId(message.ReplyToId))) return;
            var key = (message.ConversationId, message.SenderId, message.MessageId);
            lock (_gate)
            {
                var now = Environment.TickCount64;
                while (_recent.TryPeek(out var oldest) && now - oldest.Tick >= 3_600_000)
                {
                    _recent.Dequeue();
                    _seen.Remove(oldest.Key);
                }
                if (_seen.Contains(key)) return;
                // Reject newest when full. Rejected messages are not marked as processed.
                if (!Queue.Writer.TryWrite(message)) return;
                if (_recent.Count >= DedupCapacity) _seen.Remove(_recent.Dequeue().Key);
                _seen.Add(key);
                _recent.Enqueue((key, now));
            }
        }

        private static bool ValidId(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxIdLength;
    }
}
