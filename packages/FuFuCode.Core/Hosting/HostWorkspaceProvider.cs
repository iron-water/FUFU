using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Hosting;

/// <summary>Display state of the provider attached to this live session. TargetId is a stable
/// provider-defined identity, never a display name. The observation stamp is single-use and bound
/// to this subscription. Neither the stamp nor the revision grants permission. A null observation
/// revision means no verified setting change can be submitted.</summary>
public sealed record HostWorkspaceProviderState(string SessionId, string SessionEpoch, string ProviderId,
    string ExtensionId, string TargetId, string Scope, string SubscriptionStamp, string? ObservationRevision,
    IReadOnlyList<PolicyEntry> Settings)
{
    /// <summary>Provider support at this observation, not permission to edit; the Guard still
    /// checks the full candidate, current locks and target. Empty means read-only.</summary>
    public IReadOnlyList<string> WritableKeys { get; init; } = [];
}

public sealed record HostWorkspaceProviderReadArgs(string SessionId, string SessionEpoch, string ExtensionId)
{
    /// <summary>Ask for an explicitly attested settings scope of the same session-owned instance.</summary>
    public string? Scope { get; init; }
}
public sealed record HostWorkspaceProviderReadResult(HostWorkspaceProviderState? State);
public sealed record HostWorkspaceProviderDiscardArgs(string SessionId, string SessionEpoch);

/// <summary>A settings proposal only. No caller-supplied target binding, machine name, RPC method,
/// effective candidate, or approval receipt is accepted by the host.</summary>
public sealed record HostWorkspaceProviderApplyArgs(string SessionId, string SessionEpoch, string ProviderId,
    string ExtensionId, string TargetId, string Scope, string SubscriptionStamp, string ObservationRevision,
    IReadOnlyDictionary<string, JsonElement> Requested);
