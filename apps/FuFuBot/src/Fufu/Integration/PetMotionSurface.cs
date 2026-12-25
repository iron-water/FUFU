using Avalonia;
using Avalonia.Threading;
using FuFuCode.Fufu.Pet;

namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>Moves the pet beside a physical screen point, pausing roaming for the duration.</summary>
public sealed class PetMotionSurface : IPetMotionSurface
{
    private readonly Func<PetWindow?> _window;
    private readonly WanderController _wander;
    private readonly PetBehavior _behavior;
    private bool _previousPaused;
    private PetState _previousState = PetState.Idle;

    public PetMotionSurface(Func<PetWindow?> window, WanderController wander, PetBehavior behavior)
    {
        _window = window;
        _wander = wander;
        _behavior = behavior;
    }

    public async Task BeginAsync(CancellationToken cancellationToken) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _previousPaused = _behavior.MovementPaused;
            _previousState = _behavior.State;
            _behavior.MovementPaused = true;
            _behavior.Notify(PetState.Working);
        });

    public async Task MoveAsync(ScreenPoint target, CancellationToken cancellationToken) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var window = _window() ?? throw new InvalidOperationException("Pet window is not available.");
            cancellationToken.ThrowIfCancellationRequested();
            var screen = window.Screens.ScreenFromPoint(new PixelPoint(target.X, target.Y))
                         ?? window.Screens.Primary
                         ?? throw new InvalidOperationException("No display contains the target point.");
            var workArea = screen.WorkingArea;
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1;
            var pixelWidth = (int)Math.Ceiling(window.Width * scaling);
            var pixelHeight = (int)Math.Ceiling(window.Height * scaling);
            var placement = ComputerUseCoordinates.PlaceBeside(target,
                new ScreenArea(workArea.X, workArea.Y, workArea.Width, workArea.Height),
                pixelWidth, pixelHeight)
                ?? throw new InvalidOperationException("No free space beside the target; refusing to cover the click point.");
            await _wander.MoveToAsync(new PixelPoint(placement.X, placement.Y), cancellationToken).ConfigureAwait(true);
            _behavior.Notify(PetState.Interact);
        });

    public async Task RestoreAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _behavior.MovementPaused = _previousPaused;
            _behavior.Notify(_previousState);
        });
}
