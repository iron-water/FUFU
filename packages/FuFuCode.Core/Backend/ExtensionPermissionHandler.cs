using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>Only the host can issue/re-resolve this tuple. The target id is a stable instance or
/// a host-reserved create plan, never a model name; the workspace carries the attributed task.
/// Binding comes from the verified host workspace/plan, not tool arguments.</summary>
public sealed record ExtensionPermissionTarget(string ExtensionId, string SessionId, WorkspaceIdentity Workspace,
    string TargetId, string Scope, JsonElement Binding);

/// <summary>Daemon-observed values at an opaque revision/precondition. Omit unobservable keys;
/// a JSON null is a real observed value, unlike an absent key or null snapshot.</summary>
public sealed record ExtensionPermissionSnapshot(string Revision, IReadOnlyDictionary<string, JsonElement> Values);

/// <summary>Publish in a collection slot via IExtensionScope.Provide. Plan/Read have no effects,
/// verify the exact target and current feature support, and must not invent defaults or authority.
/// Apply is one SDK atomic operation, with the exact target and server-checked revision. After any
/// await/check that can invalidate the plan, invoke beforeDispatch immediately before sending the
/// same candidate. If the daemon cannot check the precondition, fail without sending. Do not
/// re-plan, retry an uncertain effect, or use a host/local fallback.</summary>
public interface IExtensionPermissionHandler
{
    string ExtensionId { get; }
    ValueTask<ExtensionPermissionSnapshot?> ReadAsync(ExtensionPermissionTarget target, CancellationToken ct);
    ValueTask<IReadOnlyDictionary<string, JsonElement>> PlanAsync(ExtensionPermissionTarget target, string expectedRevision,
        IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct);
    ValueTask<PolicyMutationResult> ApplyAsync(ExtensionPermissionTarget target, string expectedRevision,
        IReadOnlyDictionary<string, JsonElement> candidate, Action beforeDispatch, CancellationToken ct);
}

/// <summary>Host-only bridge to the extension service table. CallAsync must select a single exact
/// id from one published snapshot and hold its lifetime lease (including linked stopping token)
/// through the callback. IsAvailable is read-only; its answer alone never authorizes a call.</summary>
public interface IExtensionPermissionDispatcher
{
    bool IsAvailable(string extensionId);
    ValueTask<TResult> CallAsync<TResult>(string extensionId,
        Func<IExtensionPermissionHandler, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct);
}
