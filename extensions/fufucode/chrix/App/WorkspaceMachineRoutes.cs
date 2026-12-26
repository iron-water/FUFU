// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo;
using Fumo.Kernel;
using System.Collections.Concurrent;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.Core.Backend;

namespace FuFuCode.Extensions.Chrix.App;

internal sealed record ManagementRoute(string PageProject, string PolicyProject, string Pipe, WorkspaceIdentity? Workspace = null, OwnedView? Owner = null)
{
    internal ChrixMachineIdentity? Machine => Owner?.Binding.Machine is { } m ? new(m.Name, m.InstanceId) : null;
}

internal interface IManagementRoutes
{
    ManagementRoute Resolve(string project);
    void Verify(ManagementRoute route);
    void VerifyProjection(ManagementRoute route);
    Task<MachineClient> ConnectAsync(ManagementRoute route, CancellationToken cancellation);
    IReadOnlyList<ChrixLockState> PersistentLocks(ManagementRoute route);

    /// <summary>Fresh durable (global + project) lock resolution for one registered key.
    /// Only the permission lock layers are read; session/agent decisions come from the host observation.</summary>
    PermissionLockResolution ResolveLock(ManagementRoute route, string key);
}

internal sealed class WorkspaceMachineRoutes(string dataRoot, string extensionData) : IManagementRoutes
{
    private readonly WorkspaceJournal journal = new(extensionData);
    private readonly Lazy<WorkspaceService> workspaces = new(() => new(dataRoot));
    private readonly ConcurrentDictionary<string, PermissionLockStore> lockStores = new(StringComparer.OrdinalIgnoreCase);

    private PermissionLockStore LockStore(ManagementRoute route) =>
        lockStores.GetOrAdd(route.PolicyProject, project => new PermissionLockStore(dataRoot, project));

    public ManagementRoute Resolve(string project)
    {
        if (!ChrixApi.Availability.Available) throw new PlatformNotSupportedException();
        var lookup = workspaces.Value;
        string pipe = MachineClient.ResolvePipeName();
        ChrixApi.Require(ChrixApi.PipeName(pipe), "bindingInvalid", "The local Chrix endpoint is invalid.");
        if (lookup.ReadOwningIdentity(project) is not { } identity)
        {
            lookup.PinExecution(project).VerifyLocal();
            return new(project, project, pipe);
        }
        // App ProjectPath is the persistent chat view for a native fork, not the
        // original repository path. Validate the metadata sibling, never the repo.
        ChrixApi.Require(PlatformPath.Equals(project, identity.ViewRoot), "bindingInvalid", "The page does not own this workspace root.");
        var record = lookup.Lookup(project) ?? throw ChrixApi.Error("bindingInvalid", "Managed workspace record is missing.");
        ChrixApi.Require(record.Identity == identity && record.Ready && !record.Retired, "bindingInvalid", "The workspace record is not ready or changed.");
        if (record.Provider != ChrixApi.Id)
        {
            lookup.PinExecution(project, identity).VerifyLocal();
            return new(project, identity.ProjectPath, pipe, identity);
        }
        var ownership = new ChrixWorkspaceProvider(journal).VerifySettingsAttachment(record);
        ChrixApi.Require(ownership.Pipe == pipe, "bindingInvalid", "The App route's Chrix endpoint changed.");
        return new(project, identity.ProjectPath, pipe, identity, ownership);
    }

    public void Verify(ManagementRoute route)
    {
        ChrixApi.Require(Resolve(route.PageProject) == route, "bindingInvalid", "The page's Chrix route changed; reopen the page.");
    }

    public void VerifyProjection(ManagementRoute route)
    {
        if (route.Owner is not { } owner) return;
        using var pins = new CloudProjection.Pins();
        _ = CloudProjection.Verify(pins, owner.View, owner.Witness, owner.Projection);
    }

    public async Task<MachineClient> ConnectAsync(ManagementRoute route, CancellationToken cancellation)
    {
        Verify(route);
        VerifyProjection(route);
        // Connect to the endpoint pinned by P2.
        var client = await MachineClient.ConnectAsync(route.Pipe, cancellation).ConfigureAwait(false);
        try
        {
            DemandPipe(client, route);
            if (route.Owner is { } owner)
            {
                ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
                _ = await owner.Binding.Machine.ReadAsync(client, cancellation).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            Verify(route);
            VerifyProjection(route);
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal static void DemandPipe(MachineClient client, ManagementRoute route) =>
        ChrixApi.Require(client.PipeName == route.Pipe, "bindingInvalid", "The Chrix endpoint changed.");

    public IReadOnlyList<ChrixLockState> PersistentLocks(ManagementRoute route)
    {
        var store = LockStore(route);
        return store.ExtensionKeys.List().Where(x => x.Ref == ChrixApi.Id).Select(x =>
        {
            var item = store.Resolve(x.Key);
            return new ChrixLockState(item.Key, item.State.ToString(), item.Layer, WorkspaceSessionLocks.BoundSummary(item.Bound));
        }).ToArray();
    }

    public PermissionLockResolution ResolveLock(ManagementRoute route, string key) => LockStore(route).Resolve(key);
}

internal static class PlatformPath
{
    internal static bool Equals(string? a, string? b) => string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
