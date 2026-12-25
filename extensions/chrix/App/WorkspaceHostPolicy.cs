// SPDX-License-Identifier: GPL-2.0-or-later
using Chrix.Ui;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Policy adapter handed to the P6 workspace host. Lock reads project only the
/// current verified host observation of the exact bound instance (never persisted locks
/// or another machine). Shared-view mutations are evaluated against the same verified
/// session observation and durable lock layers; the returned guard revalidates the exact
/// target and lock revision synchronously before the SDK dispatch. Stopped-machine and
/// machine settings stay with the owning window host bridge (P2) and are never dispatched
/// from the shared view.</summary>
internal sealed class WorkspaceHostPolicy(ChrixWorkspacePage owner) : IChrixWorkspacePolicy
{
    public ValueTask<IReadOnlyList<ChrixLockState>> ReadLocksAsync(ChrixMachineIdentity? machine, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<IReadOnlyList<ChrixLockState>>(cancellationToken)
            : ValueTask.FromResult(owner.HostLocks(machine));

    public ValueTask<Action> AuthorizeAsync(ChrixUiMutation mutation, CancellationToken cancellationToken) =>
        new(owner.AuthorizeSharedMutationAsync(mutation, cancellationToken));
}
