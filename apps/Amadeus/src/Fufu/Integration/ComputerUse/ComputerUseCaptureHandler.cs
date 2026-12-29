using System.Text.Json.Nodes;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Plugins;

namespace FuFuCode.Fufu.Integration.ComputerUse;

/// <summary>Correlates backend bytes with one authorized screenshot call, without parsing base64 text.</summary>
public sealed class ComputerUseCaptureScope
{
    internal sealed class Capture(string toolCallId)
    {
        public string ToolCallId { get; } = toolCallId;
        public string? Marker { get; set; }
    }
    internal AsyncLocal<Capture?> Current { get; } = new();
}

public interface IComputerUseCaptureBounds
{
    // Must resolve actual physical capture bounds, including negative virtual desktop origin.
    ScreenArea Resolve(ScreenRect requested);
}

public sealed class RecordingComputerUseBackend(IComputerUseBackend inner, ComputerUseCaptureScope scope,
    ComputerUseCaptureStore store, IComputerUseCaptureBounds bounds) : IComputerUseBackend
{
    public ComputerUseBackendKind Kind => inner.Kind;
    public bool IsAvailable => inner.IsAvailable;
    public string? UnavailableReason => inner.UnavailableReason;
    public bool SupportsBackground => inner.SupportsBackground;
    public bool SupportsForeground => inner.SupportsForeground;
    public Task<ComputerUseBackendResult> MouseAsync(ComputerUseMouseRequest request,CancellationToken cancellationToken=default) => inner.MouseAsync(request,cancellationToken);
    public Task<ComputerUseBackendResult> KeyboardAsync(ComputerUseKeyboardRequest request,CancellationToken cancellationToken=default) => inner.KeyboardAsync(request,cancellationToken);
    public async Task<ComputerUseBackendResult> CaptureAsync(ComputerUseCaptureRequest request,CancellationToken cancellationToken=default)
    {
        // Capture is read-only; bounds are always physical virtual-desktop pixels.
        var current = scope.Current.Value;
        if (current is null) return new(false,"Capture requires an authorized tool scope.",ErrorCode:"capture_scope_missing");
        var area = bounds.Resolve(request.Bounds);
        if (area.Width < 1 || area.Height < 1) return new(false,"Invalid capture bounds.",ErrorCode:"capture_bounds_invalid");
        var resolved = request with { Bounds = new(area.X,area.Y,area.Width,area.Height), ReturnBase64 = false };
        var result = await inner.CaptureAsync(resolved,cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success || result.PngBytes is null) return result;
        if (result.Width != area.Width || result.Height != area.Height)
            return new(false,"Capture dimensions changed; re-observe without scaling.",ErrorCode:"capture_bounds_changed");
        try
        {
            current.Marker = store.Add(current.ToolCallId,result.PngBytes,area.Width,area.Height,new(area.X,area.Y));
            return result;
        }
        catch (ArgumentException)
        {
            return new(false,"PNG exceeds capture limits or has invalid dimensions; request a smaller region.",ErrorCode:"capture_limit");
        }
    }
}

/// <summary>Wrap the original ComputerUsePlugin and register through the original permission chain.</summary>
public sealed class ComputerUseCaptureHandler(IPluginToolHandler inner, ComputerUseCaptureScope scope,
    ComputerUseLifetime lifetime) : IPluginToolHandler
{
    public IReadOnlyList<PluginToolRegistration> Registrations => inner.Registrations;
    public PluginCapability? Capability => inner.Capability;
    public async Task<PureToolResult> ExecuteAsync(PureToolCall call,CancellationToken cancellationToken=default)
    {
        if (!lifetime.Enabled) return new(call.Id,false,"Computer control is disabled; no screen or input was accessed.");
        using var operation = lifetime.Enter(cancellationToken);
        if (call.Name != "computer_screenshot") return await inner.ExecuteAsync(call,operation.Token).ConfigureAwait(false);
        JsonObject? args;
        try { args = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson) as JsonObject; }
        catch (System.Text.Json.JsonException) { return new(call.Id,false,"Invalid screenshot arguments."); }
        if (args is null) return new(call.Id,false,"Screenshot arguments must be an object.");
        args["returnBase64"] = false; // Never let the external plugin put base64 in a tool result/history.
        var previous = scope.Current.Value;
        var capture = new ComputerUseCaptureScope.Capture(call.Id);
        scope.Current.Value = capture;
        try
        {
            var result = await inner.ExecuteAsync(call with { ArgumentsJson = args.ToJsonString() },operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            return result.Success && capture.Marker is { } marker
                ? new(call.Id,true,marker)
                : new(call.Id,false,"Screenshot observation unavailable. Capture again with explicit foreground physical bounds.");
        }
        finally { scope.Current.Value = previous; }
    }
}
