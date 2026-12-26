// SPDX-License-Identifier: GPL-2.0-or-later
using FuFuCode.Extensions.Sdk;
using Fumo.Extensions;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>App face only; does not register or replace the headless execution provider.</summary>
public sealed class ChrixAppExtension : IExtension
{
    public IReadOnlyList<Type> Optional =>
    [
        typeof(IExtensionHostEnvironment),
        typeof(IWorkspaceSessionBridge),
    ];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = scope.Context;
        var stopping = scope.Stopping;
        var environment = scope.Get<IExtensionHostEnvironment>();
        // The topology hub is the P7 subscription feed other views (for example a Labmem
        // topology view or the declarative sidebar panel) read through the existing panel
        // extension point; only the verified owning page publishes into it.
        var hub = new ChrixTopologyHub();
        if (scope.Get<Contributions<ExtensionPanel>>() is not null) scope.AddPanel(hub.CreatePanel());
        scope.AddPage(new(ChrixWorkspacePage.Id, "Chrix", "AppsList", () =>
        {
            // The App calls the factory inside its creating window's binding. Capture once;
            // do not use the most recently focused window after an await. The P6 Wayland
            // presentation host is composed by the page, not supplied as a host service.
            bool isolated = environment?.IsSelfTestMode == true;
            return new ChrixWorkspacePage(new WorkspaceMachineRoutes(context.DataRoot, context.DataDirectory), stopping, isolated,
                isolated ? null : scope.Get<IWorkspaceSessionBridge>()?.ForOwningWindow(), isolated ? null : hub);
        }, SidebarZone.Right, Order: 90, ShortTitle: "Chrix"));
        return Task.CompletedTask;
    }
}
