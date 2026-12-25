using FuFuCode.Core.Plugins;

namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>A lease pauses roaming and keeps the pet clear of the target until the input completes.</summary>
public interface IComputerUseMotion
{
    Task<IAsyncDisposable> MoveBesideAsync(ScreenPoint target, CancellationToken cancellationToken);
}

/// <summary>Snapshot must include window identity, rectangle, visibility and display layout.</summary>
public interface IComputerUseTargetGuard
{
    Task<object?> ObserveAsync(ScreenPoint target, ComputerUseActionContext context, CancellationToken cancellationToken);
    Task<bool> IsCurrentAsync(object snapshot, ScreenPoint target, ComputerUseActionContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Installed inside ComputerUsePlugin's existing permission and input-lock chain, not outside it.
/// Does not grant permission or change a background request into foreground input.
/// </summary>
public sealed class PetComputerUseBackend(
    IComputerUseBackend inner, IComputerUseMotion motion, IComputerUseTargetGuard targets) : IComputerUseBackend
{
    public ComputerUseBackendKind Kind => inner.Kind;
    public bool IsAvailable => inner.IsAvailable;
    public string? UnavailableReason => inner.UnavailableReason;
    public bool SupportsBackground => false;
    public bool SupportsForeground => inner.SupportsForeground;

    // Screenshots are read-only and use physical screen bounds; they do not move the pet.
    public Task<ComputerUseBackendResult> CaptureAsync(ComputerUseCaptureRequest request, CancellationToken cancellationToken = default) =>
        inner.CaptureAsync(request, cancellationToken);

    // Keyboard behavior is inherited unchanged; the Win32 backend itself refuses background keys.
    public Task<ComputerUseBackendResult> KeyboardAsync(ComputerUseKeyboardRequest request, CancellationToken cancellationToken = default) =>
        inner.KeyboardAsync(request, cancellationToken);

    public async Task<ComputerUseBackendResult> MouseAsync(ComputerUseMouseRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Context.DeliveryMode != ComputerUseDeliveryMode.Foreground) return BackgroundUnavailable();
        if (request.Action is not ("click" or "right_click" or "double_click"))
            return await inner.MouseAsync(request, cancellationToken).ConfigureAwait(false);
        if (request.X is not { } x || request.Y is not { } y)
            return new(false, "Click requires physical screen coordinates.", ErrorCode: "target_required");
        var point = new ScreenPoint(x, y);
        var snapshot = await targets.ObserveAsync(point, request.Context, cancellationToken).ConfigureAwait(false);
        if (snapshot is null) return Stale();
        await using var movement = await motion.MoveBesideAsync(point, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!await targets.IsCurrentAsync(snapshot, point, request.Context, cancellationToken).ConfigureAwait(false)) return Stale();
        cancellationToken.ThrowIfCancellationRequested();
        return await inner.MouseAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static ComputerUseBackendResult BackgroundUnavailable() => new(false,
        "FUFU cannot resolve background coordinates; request was not promoted to foreground.", ErrorCode: "background_unavailable");
    private static ComputerUseBackendResult Stale() => new(false,
        "Target window or display layout is unavailable or changed. Take a new screenshot before retrying.", ErrorCode: "target_stale");
}

/// <summary>Session-local opt-in and stop generation. Enabling is not a tool permission grant.</summary>
public sealed class ComputerUseLifetime : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource _stop = new();
    private bool _enabled;
    private bool _disposed;
    public bool Enabled { get { lock (_gate) return _enabled && !_disposed; } }
    public void Enable()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _enabled = true;
        }
    }
    public CancellationTokenSource Enter(CancellationToken token)
    {
        lock (_gate)
        {
            if (!_enabled || _disposed) throw new InvalidOperationException("Computer control is disabled. Explicit privacy consent is required.");
            return CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        }
    }
    public void Stop()
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            _enabled = false;
            previous = _stop;
            _stop = new();
        }
        try { previous.Cancel(); } finally { previous.Dispose(); }
    }
    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        Stop();
        lock (_gate) _stop.Dispose();
    }
}
