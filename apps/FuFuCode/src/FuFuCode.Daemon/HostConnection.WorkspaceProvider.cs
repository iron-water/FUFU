using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HostConnection
{
    private sealed class WorkspaceProviderSubscription(HubSession session)
    {
        public HubSession Session { get; } = session;
        public long Generation;
        // Only the settings gate accesses Observation. Discard advances Generation without
        // waiting behind a slow observer/handler. No setting values are retained here.
        public (long Generation, HostWorkspaceProviderState State)? Observation;
    }

    private readonly ConcurrentDictionary<string, WorkspaceProviderSubscription> _workspaceProviderSubscriptions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _workspaceProviderGate = new(1, 1);

    private object DiscardWorkspaceProviderObservation(HostRequest request)
    {
        ValidateWorkspaceProviderFields(request);
        var args = Args<HostWorkspaceProviderDiscardArgs>(request);
        if (!ValidWorkspaceField(args.SessionId, 128) || !IsWorkspaceStamp(args.SessionEpoch))
            throw new ArgumentException("Invalid workspace-provider context.");
        if (_workspaceProviderSubscriptions.TryGetValue(args.SessionId, out var attached) && attached.Session.Epoch == args.SessionEpoch)
            Interlocked.Increment(ref attached.Generation);
        // A discard never rolls back a call that already reached its dispatch point.
        return new { accepted = true };
    }

    private async Task<object> DispatchWorkspaceProviderAsync(HostRequest request, CancellationToken token)
    {
        var read = request.Op == HostProtocol.Ops.WorkspaceProviderRead;
        ValidateWorkspaceProviderFields(request);
        var query = read ? Args<HostWorkspaceProviderReadArgs>(request) : null;
        var proposal = read ? null : Args<HostWorkspaceProviderApplyArgs>(request);
        var sessionId = query?.SessionId ?? proposal?.SessionId;
        var sessionEpoch = query?.SessionEpoch ?? proposal?.SessionEpoch;
        var extensionId = query?.ExtensionId ?? proposal?.ExtensionId;
        if (!ValidWorkspaceField(sessionId, 128) || !IsWorkspaceStamp(sessionEpoch) || !ValidWorkspaceField(extensionId, 80) ||
            (query?.Scope is { } scope && (!ValidWorkspaceField(scope, 80) || scope == "newMachine")) ||
            (proposal is not null && (!IsWorkspaceStamp(proposal.SubscriptionStamp) || !ValidWorkspaceField(proposal.ProviderId, 40) ||
                !ValidWorkspaceField(proposal.TargetId, 256) || !ValidWorkspaceField(proposal.Scope, 80) ||
                !ValidWorkspaceField(proposal.ObservationRevision, 512))))
            throw new ArgumentException("Invalid workspace-provider request.");

        if (!await _workspaceProviderGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("A workspace-provider request is already in progress on this connection.");
        try
        {
            WorkspaceProviderSubscription attached;
            long generation;
            IReadOnlyList<string> observedWritable = [];
            IDisposable pin;
            await _subscriptionGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_workspaceProviderSubscriptions.TryGetValue(sessionId!, out var found))
                    throw new InvalidOperationException("No current subscribed workspace session; refresh before editing.");
                attached = found;
                generation = Volatile.Read(ref attached.Generation);
                Verify();
                if (proposal is not null)
                {
                    if (attached.Observation is not { } observed || observed.Generation != generation || !MatchesObservation(observed.State, proposal))
                        throw new InvalidOperationException("No matching workspace observation on this subscription; refresh before editing.");
                    observedWritable = observed.State.WritableKeys;
                }
                attached.Observation = null; // An admitted proposal is one-shot, even when rejected later.
                pin = attached.Session.Pin();
            }
            finally { _subscriptionGate.Release(); }

            // Never acquire/load by arbitrary ID or consult global focus. Retained chat subscriptions
            // need not be closed on window switch: the observation generation is independently revoked.
            void Verify()
            {
                token.ThrowIfCancellationRequested();
                if (_closed || _serverClosing || attached.Session.Epoch != sessionEpoch ||
                    Volatile.Read(ref attached.Generation) != generation ||
                    !_workspaceProviderSubscriptions.TryGetValue(sessionId!, out var current) || !ReferenceEquals(current, attached) ||
                    !ReferenceEquals(runtime.Hub.FindLive(sessionId!), attached.Session))
                    throw new InvalidOperationException("The subscribed workspace context changed; refresh before editing.");
            }

            using (pin)
            {
                Verify();
                if (attached.Session.Session.Chat is not NativeCSharpChatSession native)
                    return read ? new HostWorkspaceProviderReadResult(null) : new PolicyMutationResult(false, "This backend has no workspace provider.");
                if (query is not null)
                {
                    var stamp = Guid.NewGuid().ToString("N");
                    var state = await native.ReadWorkspaceProviderAsync(query.ExtensionId, query.Scope, sessionEpoch!, stamp, Verify, token)
                        .ConfigureAwait(false);
                    Verify();
                    if (state?.ObservationRevision is { } revision && ValidWorkspaceField(revision, 512) && state.WritableKeys.Count > 0)
                        attached.Observation = (generation, state with { Settings = [] });
                    return new HostWorkspaceProviderReadResult(state);
                }
                return await attached.Session.RunForegroundAsync(() =>
                {
                    Verify();
                    return native.ApplyWorkspaceProviderSettingsAsync(proposal!, observedWritable, Verify, token).AsTask();
                }, token).ConfigureAwait(false);
            }
        }
        finally { _workspaceProviderGate.Release(); }
    }

    private static bool MatchesObservation(HostWorkspaceProviderState state, HostWorkspaceProviderApplyArgs proposal) =>
        state.SessionId == proposal.SessionId && state.SessionEpoch == proposal.SessionEpoch && state.ProviderId == proposal.ProviderId &&
        state.ExtensionId == proposal.ExtensionId && state.TargetId == proposal.TargetId && state.Scope == proposal.Scope &&
        state.SubscriptionStamp == proposal.SubscriptionStamp && state.ObservationRevision == proposal.ObservationRevision;

    private static bool ValidWorkspaceField(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static bool IsWorkspaceStamp(string? value) => value is { Length: 32 } &&
        value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static void ValidateWorkspaceProviderFields(HostRequest request)
    {
        if (request.Args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Invalid workspace-provider request.");
        HashSet<string> fields = request.Op switch
        {
            HostProtocol.Ops.WorkspaceProviderRead => ["sessionId", "sessionEpoch", "extensionId", "scope"],
            HostProtocol.Ops.WorkspaceProviderDiscard => ["sessionId", "sessionEpoch"],
            _ => ["sessionId", "sessionEpoch", "providerId", "extensionId", "targetId", "scope", "subscriptionStamp", "observationRevision", "requested"],
        };
        foreach (var field in request.Args.EnumerateObject())
        {
            if (!fields.Remove(field.Name)) throw new ArgumentException("Unexpected or repeated workspace-provider field.");
            if (field.Name != "requested")
            {
                if (field.Value.ValueKind != JsonValueKind.String && !(field.Name == "scope" &&
                    request.Op == HostProtocol.Ops.WorkspaceProviderRead && field.Value.ValueKind == JsonValueKind.Null))
                    throw new ArgumentException("Invalid workspace-provider field.");
                continue;
            }
            if (field.Value.ValueKind != JsonValueKind.Object || field.Value.GetRawText().Length > 64 * 1024)
                throw new ArgumentException("Invalid workspace settings proposal.");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in field.Value.EnumerateObject())
                if (keys.Count == 128 || !ValidWorkspaceField(change.Name, 160) || !keys.Add(change.Name))
                    throw new ArgumentException("The proposed settings must be bounded and unique.");
            if (keys.Count == 0) throw new ArgumentException("The proposed settings are empty.");
        }
        if (request.Op == HostProtocol.Ops.WorkspaceProviderRead) fields.Remove("scope"); // Optional on older clients.
        if (fields.Count != 0) throw new ArgumentException("Missing workspace-provider fields.");
    }
}
