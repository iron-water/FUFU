using System.Text.Json;

namespace FuFuCode.Core.Hosting;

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
