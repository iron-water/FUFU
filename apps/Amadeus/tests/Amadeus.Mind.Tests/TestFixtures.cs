using Fumo.Kernel;

namespace Amadeus.Mind.Tests;

internal sealed class VirtualMindClock(DateTimeOffset start) : IMindClock
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = start;
    private readonly List<(DateTimeOffset WakeAt, TaskCompletionSource Tcs)> _waiters = [];
    private TaskCompletionSource _waiterRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DateTimeOffset Now { get { lock (_gate) return _now; } }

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
        TaskCompletionSource? notify = null;
        lock (_gate)
        {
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

internal sealed class RecordingOutputSink : IMindOutputSink
{
    private readonly Lock _gate = new();
    public List<(string TurnId, int Segment, Utterance Delta)> Deltas { get; } = [];
    public List<(string TurnId, int Segment, Utterance Utterance)> CompletedSegments { get; } = [];
    public List<MindTurnResult> CompletedTurns { get; } = [];
    public Func<string, string, string?>? InterruptResolver { get; set; }

    public void OnSayDelta(string turnId, int segmentIndex, Utterance delta)
    {
        lock (_gate) Deltas.Add((turnId, segmentIndex, delta));
    }

    public void OnSayCompleted(string turnId, int segmentIndex, Utterance utterance)
    {
        lock (_gate) CompletedSegments.Add((turnId, segmentIndex, utterance));
    }

    public void OnTurnCompleted(MindTurnResult result)
    {
        lock (_gate) CompletedTurns.Add(result);
    }

    public string? ResolveInterruptedSpeech(string generatedRaw, string streamedSpoken) =>
        InterruptResolver?.Invoke(generatedRaw, streamedSpoken);
}

internal static class TestPaths
{
    public static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"amadeus-test-{prefix}-{Guid.NewGuid():N}");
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
