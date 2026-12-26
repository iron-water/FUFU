using Fumo.Extensions;

namespace FuFuCode.Core.Backend;

/// <summary>Host-only bridge to the extension service table. CallAsync must select a single exact
/// id from one published snapshot and hold its lifetime lease (including linked stopping token)
/// through the callback. IsAvailable is read-only; its answer alone never authorizes a call.</summary>
public interface IExtensionPermissionDispatcher
{
    bool IsAvailable(string extensionId);
    ValueTask<TResult> CallAsync<TResult>(string extensionId,
        Func<IExtensionPermissionHandler, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct);
}
