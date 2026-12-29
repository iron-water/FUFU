using FuFuCode.Core.Backend;
using FuFuCode.Core.Plugins;
using FuFuCode.Fufu.Pet;
using FuFuCode.Plugins.ComputerUse;

namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>Wraps the computer-use handler so the model only sees tools while the feature is enabled.</summary>
public sealed class FufuComputerToolCatalog(IPluginToolHandler handler, ComputerUseLifetime lifetime)
    : IPureToolDispatcher, IPluginToolCatalog
{
    public IReadOnlyList<string> ActiveToolNames => lifetime.Enabled
        ? handler.Registrations.Select(r => r.Name).ToArray()
        : Array.Empty<string>();

    public IReadOnlyList<PluginToolRegistration> ActiveRegistrations => lifetime.Enabled
        ? handler.Registrations
        : Array.Empty<PluginToolRegistration>();

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
        handler.OwnsToolName(call.Name)
            ? handler.ExecuteAsync(call, cancellationToken)
            : Task.FromResult(new PureToolResult(call.Id, false,
                $"电脑操控工具 '{call.Name}' 当前未启用。请在 FUFU 菜单中开启电脑操控。"));
}

/// <summary>
/// Composition for FUFU's computer-control embodiment:
/// foreground screen coordinate clicks pause roaming, move beside the point, then use the
/// original plugin's permission/lock chain. Screenshot bytes never enter tool text or history.
/// </summary>
public sealed class FufuComputerUseRuntime : IDisposable
{
    public ComputerUseLifetime Lifetime { get; } = new();
    public ComputerUseCaptureScope Scope { get; } = new();
    public ComputerUseCaptureStore Captures { get; } = new();
    public IPluginToolHandler Handler { get; }
    public FufuComputerToolCatalog Catalog { get; }

    public FufuComputerUseRuntime(Func<PetWindow?> window, WanderController wander, PetBehavior behavior)
    {
        var input = new AbsoluteComputerInput(new Win32AbsoluteMouseTransport(), new Win32InputSimulator());
        var baseBackend = new Win32ComputerUseBackend(capture: null, input: input);
        var motion = new ComputerUseMotionCoordinator(new PetMotionSurface(window, wander, behavior));
        var guard = new Win32ComputerUseTargetGuard();
        var guarded = new PetComputerUseBackend(baseBackend, motion, guard);
        var recording = new RecordingComputerUseBackend(guarded, Scope, Captures, new Win32ComputerUseCaptureBounds());
        // No output directory: screenshots stay in the bounded in-memory store and are never
        // persisted to disk or written into tool text/history.
        var plugin = new ComputerUsePlugin(
            capture: null,
            input: input,
            outputDirectory: null,
            backends: [recording]);
        Handler = new ComputerUseCaptureHandler(plugin, Scope, Lifetime);
        Catalog = new FufuComputerToolCatalog(Handler, Lifetime);
    }

    public void Enable() => Lifetime.Enable();

    public void Stop()
    {
        Lifetime.Stop();
        Captures.Clear();
    }

    public void Dispose()
    {
        Lifetime.Dispose();
        Captures.Dispose();
    }
}
