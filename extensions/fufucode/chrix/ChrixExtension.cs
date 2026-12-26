// SPDX-License-Identifier: GPL-2.0-or-later
using FuFuCode.Extensions.Sdk;
using Fumo;
using Fumo.Extensions;
using Fumo.Kernel;
using Chrix.Sdk;
using Fumo.Kernel.Services;

namespace FuFuCode.Extensions.Chrix;

public sealed class ChrixExtension : IExtension
{
    public IReadOnlyList<ServiceSlot> ProvidedSlots =>
    [
        new(typeof(IWorkspaceForkProvider), ServiceCardinality.Collection),
        new(typeof(ISessionSandboxExecutionService), ServiceCardinality.Collection),
        new(typeof(IExtensionPermissionHandler), ServiceCardinality.Collection),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journal = new WorkspaceJournal(scope.Context.DataDirectory);
        scope.Provide<IWorkspaceForkProvider>(new ChrixWorkspaceProvider(journal));
        scope.Provide<ISessionSandboxExecutionService>(new ChrixCommandProvider(journal));
        scope.Provide<IExtensionPermissionHandler>(new ChrixPermissions(journal));
        if (scope.Get<Contributions<ExtensionPanel>>() is not null)
        {
            var page = new ChrixStatusPage(scope.Stopping);
            scope.AddPanel(new("chrix-status", "Chrix", page.Snapshot));
        }
        return Task.CompletedTask;
    }
}

// Registered once per activation, available in the extension details page on App/FUI.
// Read-only and explicitly refreshed; never selects a command target or starts a daemon.
internal sealed class ChrixStatusPage(CancellationToken stopping)
{
    private volatile Status status = new("Not checked", []);
    private sealed record Status(string Connection, string[] Features);
    public ExtensionPanelSnapshot Snapshot()
    {
        var current = status;
        return new("Chrix",
            [new("Platform", ChrixApi.Availability.Available ? "Windows x64" : "Unavailable"),
             new("Machine API", current.Connection)],
            ["Executes only for verified Chrix workspaces. Other sessions keep their existing launcher.",
             "workspaceProjection requires an offline guest; a handshake alone does not verify a workspace.",
             "Settings writes require a server-checked revision.", .. current.Features],
            [new("check-daemon", "Check local daemon", RefreshAsync)]);
    }

    private async ValueTask<string> RefreshAsync(CancellationToken ct)
    {
        if (!ChrixApi.Availability.Available) return "Chrix requires Windows x64 and an x64 host process.";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await using var client = await ChrixApi.ConnectAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            var essentials = ChrixApi.ForkRequirements;
            status = new(essentials.All(client.Supports) ? "v1 connected" : "v1 connected; workspace prerequisites absent",
                essentials.Concat(["liveFork", "arch.arm64", "hostPermissions", "hostShares", "portForward", "kernelEvents", "resourceBudgets"])
                    .Select(id => id + (client.Supports(id) ? ": advertised" : ": not advertised")).ToArray());
        }
        catch (Exception e) when (!ct.IsCancellationRequested && !stopping.IsCancellationRequested &&
            (e is SessionExecutionException or ChrixRpcException or OperationCanceledException))
        {
            status = new("Unavailable", []);
        }
        return status.Connection;
    }
}
