namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>
/// UI adapter implements this contract. Begin must acquire roaming/input-transparency state;
/// Restore must run even if MoveAsync throws, including cancellation before arrival.
/// </summary>
public interface IPetMotionSurface
{
    Task BeginAsync(CancellationToken cancellationToken);
    Task MoveAsync(ScreenPoint target,CancellationToken cancellationToken);
    Task RestoreAsync();
}

/// <summary>Owns one movement at a time and restores UI state before releasing the movement lock.</summary>
public sealed class ComputerUseMotionCoordinator(IPetMotionSurface surface) : IComputerUseMotion
{
    private readonly SemaphoreSlim _serial = new(1,1);
    public async Task<IAsyncDisposable> MoveBesideAsync(ScreenPoint target,CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        var lease = new Lease(surface,_serial);
        try
        {
            await surface.BeginAsync(cancellationToken).ConfigureAwait(false);
            await surface.MoveAsync(target,cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
    private sealed class Lease(IPetMotionSurface surface,SemaphoreSlim serial) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed,1) != 0) return;
            try { await surface.RestoreAsync().ConfigureAwait(false); }
            finally { serial.Release(); }
        }
    }
}
