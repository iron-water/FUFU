using Fumo.Extensions;
using Fumo;
using Fumo.Kernel;
using Fumo.Kernel.Services;

namespace FuFuCode.Core.Backend;

internal sealed class ScopedExtensionPermissionDispatcher(KernelServices services,
    WorkspaceService.WorkspaceExecutionRoute? workspace = null) : IExtensionPermissionDispatcher
{
    public bool IsAvailable(string extensionId) => services.HasSingle<IExtensionPermissionHandler>(
        handler => string.Equals(handler.ExtensionId, extensionId, StringComparison.Ordinal));

    internal void RequireCurrent(IExtensionPermissionHandler expected) => services.RequireSelected<IExtensionPermissionHandler>(
        handler => string.Equals(handler.ExtensionId, expected.ExtensionId, StringComparison.Ordinal), expected);

    public ValueTask<TResult> CallAsync<TResult>(string extensionId,
        Func<IExtensionPermissionHandler, CancellationToken, ValueTask<TResult>> invoke, CancellationToken ct)
    {
        ValueTask<TResult> Dispatch(CancellationToken token) => services.CallSelectedAsync(handler =>
            string.Equals(handler.ExtensionId, extensionId, StringComparison.Ordinal), invoke, token);
        return workspace is null ? Dispatch(ct) : workspace.WithAttachedLeaseAsync(Dispatch, ct);
    }
}
