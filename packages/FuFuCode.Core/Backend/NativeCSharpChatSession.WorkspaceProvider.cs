using Fumo.Extensions;
using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    internal Func<string?, (string ProviderId, ExtensionPermissionTarget Target)?>? WorkspaceProviderTarget { get; init; }

    // Internal to the FUMO owner/daemon; UI receives only the redacted state and never a callable guard.
    internal async ValueTask<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, string? scope,
        string sessionEpoch, string subscriptionStamp, Action verifySession, CancellationToken ct)
    {
        if (Governance is not PermissionCatalogService policy || FindWorkspaceProvider(extensionId, scope) is not { } attached)
            return null;
        var (providerId, target) = attached;
        var scopedPolicy = scope is null ? policy : policy.ForWorkspaceSettingsScope(() => FindWorkspaceProvider(extensionId, scope)?.Target);
        var settings = await scopedPolicy.ReadWorkspaceSettingsAsync(target, verifySession, ct).ConfigureAwait(false);
        if (settings is null || (scope is not null && settings.Revision is null)) return null;
        verifySession();
        return new(target.SessionId, sessionEpoch, providerId, target.ExtensionId, target.TargetId, target.Scope,
            subscriptionStamp, settings.Revision, settings.Entries) { WritableKeys = settings.WritableKeys };
    }

    internal ValueTask<PolicyMutationResult> ApplyWorkspaceProviderSettingsAsync(HostWorkspaceProviderApplyArgs proposal,
        IReadOnlyList<string> observedWritable, Action verifySession, CancellationToken ct)
    {
        if (Governance is not PermissionCatalogService policy || FindWorkspaceProvider(proposal.ExtensionId, proposal.Scope) is not { } attached ||
            attached.ProviderId != proposal.ProviderId || attached.Target.SessionId != proposal.SessionId ||
            attached.Target.TargetId != proposal.TargetId)
            return ValueTask.FromResult(new PolicyMutationResult(false, "The verified workspace provider changed. Refresh before editing."));
        var scopedPolicy = policy.ForWorkspaceSettingsScope(() => FindWorkspaceProvider(proposal.ExtensionId, proposal.Scope)?.Target);
        return scopedPolicy.ApplyWorkspaceSettingsAsync(attached.Target, proposal.ObservationRevision, proposal.Requested,
            observedWritable, verifySession, ct);
    }

    private (string ProviderId, ExtensionPermissionTarget Target)? FindWorkspaceProvider(string extensionId, string? scope)
    {
        try
        {
            return WorkspaceProviderTarget?.Invoke(scope) is { } attached && attached.Target.ExtensionId == extensionId &&
                attached.Target.SessionId == SessionId && !string.IsNullOrWhiteSpace(attached.Target.TargetId) &&
                !string.IsNullOrWhiteSpace(attached.Target.Scope) && (scope is null || attached.Target.Scope == scope) ? attached : null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException or TimeoutException)
        { return null; }
    }
}
