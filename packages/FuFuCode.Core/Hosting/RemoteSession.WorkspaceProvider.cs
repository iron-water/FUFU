using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Hosting;

public sealed partial class RemoteSession
{
    /// <summary>Use this subscribed connection only; no startup, global focus lookup, or fallback.</summary>
    public Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, CancellationToken ct = default) =>
        ReadWorkspaceProviderAsync(extensionId, scope: null, ct);

    public async Task<HostWorkspaceProviderState?> ReadWorkspaceProviderAsync(string extensionId, string? scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (client, epoch) = CaptureWorkspaceChannel();
        if (!client.Welcome.WorkspaceProviderSettings || !IsCurrentWorkspaceChannel(client, epoch)) return null;
        try
        {
            var result = await client.RequestAsync<HostWorkspaceProviderReadResult>(HostProtocol.Ops.WorkspaceProviderRead,
                new HostWorkspaceProviderReadArgs(Id, epoch, extensionId) { Scope = scope }, ct).ConfigureAwait(false);
            return IsCurrentWorkspaceChannel(client, epoch) && result.State is { } state && state.SessionEpoch == epoch &&
                state.SessionId == Id && state.ExtensionId == extensionId && (scope is null || state.Scope == scope) ? state : null;
        }
        catch (Exception error) when (error is HostUnavailableException or HostRequestException or InvalidDataException or JsonException or ObjectDisposedException)
        { return null; }
    }

    /// <summary>The owner evaluates the proposal and performs any supported guarded setting change.
    /// Do not automatically repeat an interrupted request, even if a new subscription succeeds.</summary>
    public async Task<PolicyMutationResult> ApplyWorkspaceProviderSettingsAsync(HostWorkspaceProviderState expected,
        IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (client, epoch) = CaptureWorkspaceChannel();
        if (!client.Welcome.WorkspaceProviderSettings || !IsCurrentWorkspaceChannel(client, epoch) ||
            expected.SessionId != Id || expected.SessionEpoch != epoch || expected.ObservationRevision is not { Length: > 0 } revision)
            return new(false, "No current observed workspace settings. Refresh before editing.");
        var args = new HostWorkspaceProviderApplyArgs(Id, epoch, expected.ProviderId, expected.ExtensionId, expected.TargetId,
            expected.Scope, expected.SubscriptionStamp, revision, requested);
        try
        {
            var result = await client.RequestAsync<PolicyMutationResult>(HostProtocol.Ops.WorkspaceProviderApply, args, ct).ConfigureAwait(false);
            return IsCurrentWorkspaceChannel(client, epoch) ? result : new(false, UnverifiedWorkspaceMutation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Canceling the response wait does not cancel a host operation already sent.
            await DiscardWorkspaceProviderObservationAsync(client, epoch).ConfigureAwait(false);
            return new(false, UnverifiedWorkspaceMutation);
        }
        catch (Exception error) when (error is HostUnavailableException or HostRequestException or InvalidDataException or JsonException or ObjectDisposedException)
        { return new(false, error is HostRequestException host ? host.Error + " Refresh actual state; do not retry automatically." : UnverifiedWorkspaceMutation); }
    }

    /// <summary>Invalidate this view's provider observations without dropping its chat subscription.
    /// Does not undo dispatch, start a connection, or replay on reconnect.</summary>
    public Task DiscardWorkspaceProviderObservationAsync()
    {
        var (client, epoch) = CaptureWorkspaceChannel();
        return DiscardWorkspaceProviderObservationAsync(client, epoch);
    }

    private async Task DiscardWorkspaceProviderObservationAsync(FumoHostClient client, string epoch)
    {
        if (!client.Welcome.WorkspaceProviderSettings || !IsCurrentWorkspaceChannel(client, epoch)) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await client.RequestAsync(HostProtocol.Ops.WorkspaceProviderDiscard, new HostWorkspaceProviderDiscardArgs(Id, epoch), deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is HostUnavailableException or HostRequestException or InvalidDataException or JsonException or ObjectDisposedException or OperationCanceledException)
        { /* The discarded view cannot use this observation again locally. */ }
    }

    private const string UnverifiedWorkspaceMutation = "The settings result is unverified. Refresh actual state; do not retry automatically.";

    private (FumoHostClient Client, string Epoch) CaptureWorkspaceChannel()
    {
        lock (_gate) return (_client, _epoch);
    }

    private bool IsCurrentWorkspaceChannel(FumoHostClient client, string epoch)
    {
        lock (_gate)
            return Volatile.Read(ref _disposed) == 0 && !client.Completion.IsCompleted && ReferenceEquals(_client, client) && _epoch == epoch;
    }
}
