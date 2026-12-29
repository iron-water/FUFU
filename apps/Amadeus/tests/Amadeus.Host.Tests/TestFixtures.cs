using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Amadeus.Mind;
using Fumo.Kernel;

namespace Amadeus.Host.Tests;

internal sealed class VirtualHostClock(DateTimeOffset start) : IMindClock
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;
    private readonly List<(DateTimeOffset WakeAt, TaskCompletionSource Tcs)> _waiters = [];
    private readonly List<TimeSpan> _recordedDelays = [];
    private TaskCompletionSource _waiterRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DateTimeOffset Now { get { lock (_gate) return _now; } }
    public IReadOnlyList<TimeSpan> RecordedDelays { get { lock (_gate) return _recordedDelays.ToArray(); } }

    public async Task WaitForPendingDelayAsync(TimeSpan timeout)
    {
        Task waitTask;
        lock (_gate)
        {
            if (_waiters.Count > 0) return;
            waitTask = _waiterRegistered.Task;
        }
        await waitTask.WaitAsync(timeout);
    }

    /// <summary>等待一个不超过 maxDelay 的短定时（例如 2 秒合并防抖），避免被 10 分钟闹钟误唤醒。</summary>
    public async Task WaitForDelayAtMostAsync(TimeSpan maxDelay, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            Task waitTask;
            lock (_gate)
            {
                if (_waiters.Any(w => w.WakeAt - _now <= maxDelay))
                    return;
                if (_waiterRegistered.Task.IsCompleted)
                    _waiterRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _waiterRegistered.Task;
            }
            var rem = deadline - DateTimeOffset.UtcNow;
            if (rem <= TimeSpan.Zero)
                throw new TimeoutException($"Timed out waiting for delay <= {maxDelay}.");
            await waitTask.WaitAsync(rem);
        }
    }

    public void Advance(TimeSpan delta)
    {
        List<TaskCompletionSource> toWake = [];
        lock (_gate)
        {
            _now += delta;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].WakeAt <= _now)
                {
                    toWake.Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }
            if (_waiters.Count == 0 && _waiterRegistered.Task.IsCompleted)
                _waiterRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        foreach (var tcs in toWake) tcs.TrySetResult();
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource notify;
        lock (_gate)
        {
            _recordedDelays.Add(delay);
            var wakeAt = _now + delay;
            _waiters.Add((wakeAt, tcs));
            notify = _waiterRegistered;
        }
        notify.TrySetResult();
        var reg = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
                if (_waiters.Count == 0 && _waiterRegistered.Task.IsCompleted)
                    _waiterRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            tcs.TrySetCanceled(cancellationToken);
        });
        return tcs.Task.ContinueWith(t =>
        {
            reg.Dispose();
            t.GetAwaiter().GetResult();
        }, TaskScheduler.Default);
    }
}

internal sealed class ScriptedModelClient(
    Func<PureModelRequest, ModelStreamCallbacks?, CancellationToken, Task<PureModelResponse>> handler)
    : IPureModelClient, IStreamingModelClient
{
    private readonly Lock _gate = new();
    private readonly List<PureModelRequest> _requests = [];

    public IReadOnlyList<PureModelRequest> Requests { get { lock (_gate) return _requests.ToArray(); } }

    public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        => InvokeAsync(request, null, cancellationToken);

    public Task<PureModelResponse> GenerateStreamingAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync(request, callbacks, cancellationToken);

    private Task<PureModelResponse> InvokeAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        lock (_gate) _requests.Add(request);
        return handler(request, callbacks, cancellationToken);
    }
}

internal sealed class FakeChatChannel : IChatChannel
{
    private readonly Channel<ChatLine> _incoming = Channel.CreateUnbounded<ChatLine>();
    private readonly Lock _gate = new();
    public List<(ChatPlace Place, string Text, string? ReplyToId)> Sent { get; } = [];
    public List<ChatPlace> Typings { get; } = [];
    public Func<ChatPlace, string, string?, Task>? SendOverride { get; set; }

    public void Push(ChatLine line) => _incoming.Writer.TryWrite(line);
    public void Complete() => _incoming.Writer.TryComplete();

    public async IAsyncEnumerable<ChatLine> ReceiveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var line in _incoming.Reader.ReadAllAsync(ct))
            yield return line;
    }

    public async Task SendAsync(ChatPlace place, string text, string? replyToId, CancellationToken ct)
    {
        if (SendOverride is not null)
            await SendOverride(place, text, replyToId);
        lock (_gate) Sent.Add((place, text, replyToId));
    }

    public Task ShowTypingAsync(ChatPlace place, CancellationToken ct)
    {
        lock (_gate) Typings.Add(place);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeTelegramHttpHandler(
    Func<string, JsonElement, HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    private readonly Lock _gate = new();
    public List<(string Method, string Body, string Url)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.ToString() ?? string.Empty;
        var method = url[(url.LastIndexOf('/') + 1)..];
        var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : "{}";
        lock (_gate) Calls.Add((method, body, url));

        using var doc = string.IsNullOrWhiteSpace(body) ? JsonDocument.Parse("{}") : JsonDocument.Parse(body);
        return respond(method, doc.RootElement.Clone(), request);
    }

    public static HttpResponseMessage JsonOk(object result) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result }), Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage JsonError(HttpStatusCode status, int errorCode, string description, int? retryAfter = null)
    {
        object payload = retryAfter.HasValue
            ? new { ok = false, error_code = errorCode, description, parameters = new { retry_after = retryAfter.Value } }
            : new { ok = false, error_code = errorCode, description };
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }
}

internal static class HostTestPaths
{
    public static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"amadeus-host-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static void DeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
