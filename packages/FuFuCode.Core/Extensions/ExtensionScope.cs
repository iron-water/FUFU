using Fumo;
using Fumo.Extensions;
using Fumo.Kernel;
using FuFuCode.Core.Backend;
using Fumo.Kernel.Services;

namespace FuFuCode.Core.Extensions;

internal sealed class ExtensionScope(ExtensionContext context, ServiceLifetime lifetime, Func<Type, object?> fallback) : IExtensionScope
{
    public ExtensionContext Context { get; } = context;

    public CancellationToken Stopping => lifetime.Token;

    public T? Get<T>() where T : class => lifetime.Get<T>() ?? fallback(typeof(T)) as T;

    public void Provide<T>(T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (typeof(T) == typeof(ISandboxExecutionService) && value is ISessionSandboxExecutionService)
            throw new ArgumentException("A session execution provider cannot replace the legacy host launcher.");
        if (typeof(T) == typeof(ISessionSandboxExecutionService) && value is ISessionSandboxExecutionService exec &&
            !SessionExecutionProviderIds.IsValid(exec.ProviderId))
            throw new ArgumentException("Invalid session execution provider id.");
        if (typeof(T) == typeof(IWorkspaceForkProvider) && value is IWorkspaceForkProvider fork &&
            (!SessionExecutionProviderIds.IsValid(fork.Name) || WorkspaceService.IsBuiltinProviderName(fork.Name) || fork.Name == "snapshot"))
            throw new ArgumentException("Invalid or reserved workspace materializer name.");
        if (typeof(T) == typeof(IExtensionPermissionHandler) && value is IExtensionPermissionHandler handler &&
            !string.Equals(handler.ExtensionId, Context.Id, StringComparison.Ordinal))
            throw new ArgumentException("The permission handler must belong to its publishing extension.");
        lifetime.Provide(value);
    }

    public void OnDispose(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lifetime.OnDispose(cleanup);
    }
}
