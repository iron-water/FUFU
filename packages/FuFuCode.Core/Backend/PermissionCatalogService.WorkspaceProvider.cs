using Fumo.Extensions;
using Fumo.Kernel;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

// Native UI uses the very same typed catalog/epoch/candidate guard as tools; it cannot issue a
// detached approval, widen locks, or route a caller-provided machine/instance to an extension.
public sealed partial class PermissionCatalogService
{
    internal sealed record WorkspaceSettings(string? Revision, IReadOnlyList<PolicyEntry> Entries, IReadOnlyList<string> WritableKeys);

    // Isolate the scoped target resolver, not the policy: both views use the same stores,
    // session self-locks, security state, agent and leased dispatcher.
    internal PermissionCatalogService ForWorkspaceSettingsScope(Func<ExtensionPermissionTarget?> resolve) =>
        new(_settings, _security, _host, _projectRoot, _extensions, _projectTrusted, locks: _locks,
            sessionLocks: _sessionLocks, isPlanMode: _isPlanMode, sessionElevations: _sessionElevations,
            extensionTarget: resolve, extensionDispatcher: _extensionDispatcher);

    internal async ValueTask<WorkspaceSettings?> ReadWorkspaceSettingsAsync(ExtensionPermissionTarget target,
        Action verifySession, CancellationToken ct)
    {
        try
        {
            verifySession();
            VerifyWorkspaceRead(target);
            return await RequireDispatcher(target).CallAsync<WorkspaceSettings?>(target.ExtensionId, async (handler, lease) =>
            {
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                var snapshot = await ReadSnapshotAsync(handler, target, lease).ConfigureAwait(false);
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                VerifyWorkspaceRead(target);
                var subordinate = IsSubordinate(CurrentAgent());
                var entries = _extensionKeys.List().Where(def => def.Ref == target.ExtensionId)
                    .Select(def => ProjectExtensionEntry(def, target, snapshot, subordinate)).ToArray();
                var writable = WorkspaceWritableKeys(handler, target, snapshot).Order(StringComparer.Ordinal).ToArray();
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                VerifyWorkspaceRead(target);
                return new(snapshot?.Revision, entries, writable);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception error) when (IsExtensionFailure(error) || error is JsonException) { return null; }
    }

    internal async ValueTask<PolicyMutationResult> ApplyWorkspaceSettingsAsync(ExtensionPermissionTarget target,
        string observationRevision, IReadOnlyDictionary<string, JsonElement> requested, IReadOnlyList<string> observedWritable,
        Action verifySession, CancellationToken ct)
    {
        var dispatched = 0;
        try
        {
            ct.ThrowIfCancellationRequested();
            verifySession();
            VerifyWorkspaceRead(target);
            var epoch = CaptureExtensionEpoch(target, requireRoot: true);
            var request = CopyCandidate(target, requested);
            return await RequireDispatcher(target).CallAsync<PolicyMutationResult>(target.ExtensionId, async (handler, lease) =>
            {
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                var snapshot = await ReadSnapshotAsync(handler, target, lease).ConfigureAwait(false);
                if (snapshot is null || snapshot.Revision != observationRevision || request.Keys.Any(key => !snapshot.Values.ContainsKey(key)))
                    return new(false, "The observed settings changed or are unavailable. Refresh before editing.");
                var writable = WorkspaceWritableKeys(handler, target, snapshot);
                writable.IntersectWith(observedWritable);
                if (request.Keys.Any(key => !writable.Contains(key)))
                    return new(false, "The provider cannot write these settings atomically in the observed scope.");
                var planned = await handler.PlanAsync(target, snapshot.Revision, request, lease).ConfigureAwait(false);
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                var candidate = CopyCandidate(target, planned);
                if (request.Any(pair => !candidate.TryGetValue(pair.Key, out var value) || !ExtensionPermissionRules.Equal(pair.Value, value)) ||
                    candidate.Keys.Any(key => !writable.Contains(key)))
                    return new(false, "The plan changed the requested values or includes an unobserved or non-atomic setting.");
                var guard = PrepareMutationGuard(target, candidate, epoch, approvedKey: null, approvedValue: null);
                var guardActive = 1;
                PolicyMutationResult? result;
                try
                {
                    result = await handler.ApplyAsync(target, snapshot.Revision, candidate, () =>
                    {
                        if (Volatile.Read(ref guardActive) == 0) throw new InvalidOperationException("The dispatch lease ended.");
                        VerifyWorkspaceHandler(handler, target, verifySession, lease);
                        guard();
                        VerifyWorkspaceHandler(handler, target, verifySession, lease);
                        Volatile.Write(ref dispatched, 1);
                    }, lease).ConfigureAwait(false);
                }
                finally { Volatile.Write(ref guardActive, 0); }
                if (result is null || (result.Success && Volatile.Read(ref dispatched) == 0))
                    return new(false, "No verified settings receipt. Inspect actual state; do not replay the operation.");
                VerifyWorkspaceHandler(handler, target, verifySession, lease);
                if (epoch != CaptureExtensionEpoch(target, requireRoot: true))
                    throw new UnauthorizedAccessException("The settings policy changed during dispatch.");
                return result with { Entry = null };
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref dispatched) != 0 || !ct.IsCancellationRequested)
        {
            return new(false, Volatile.Read(ref dispatched) != 0 ? UnknownWorkspaceMutation : "The settings operation stopped before dispatch.");
        }
        catch (Exception error) when (IsExtensionFailure(error) || error is JsonException)
        {
            return new(false, Volatile.Read(ref dispatched) != 0 ? UnknownWorkspaceMutation : ExtensionFailureMessage(error));
        }
    }

    private HashSet<string> WorkspaceWritableKeys(IExtensionPermissionHandler handler, ExtensionPermissionTarget target,
        ExtensionPermissionSnapshot? snapshot)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (snapshot is null || handler is not IWorkspaceSettingsPermissionHandler supported) return keys;
        var claimed = supported.GetAtomicallyWritableSettings(target, snapshot);
        if (claimed is null || claimed.Count > 128) throw new ArgumentException("Invalid provider write capabilities.");
        foreach (var key in claimed)
        {
            if (string.IsNullOrEmpty(key) || !snapshot.Values.ContainsKey(key) ||
                !RequireExtensionKey(target, key).ModelExposed || !keys.Add(key))
                throw new ArgumentException("Invalid or unobserved provider write capability.");
        }
        return keys;
    }

    private const string UnknownWorkspaceMutation = "A settings operation may have been dispatched. Refresh actual state; do not retry automatically.";

    private void VerifyWorkspaceRead(ExtensionPermissionTarget target)
    {
        if (!SameTarget(target, CurrentExtensionTarget()) || _projectTrusted?.Invoke() != true || _host is not { } host ||
            !host.EffectiveAllowed.HasFlag(ToolEffect.Read) || host.EffectiveDispatch?.AllowExtensions == false ||
            !_security.Current.Dispatch.AllowExtensions || CurrentAgent()?.Permissions.Dispatch.AllowExtensions != true)
            throw new UnauthorizedAccessException("No verified settings read scope for this workspace session.");
    }

    private void VerifyWorkspaceHandler(IExtensionPermissionHandler handler, ExtensionPermissionTarget target,
        Action verifySession, CancellationToken lease)
    {
        lease.ThrowIfCancellationRequested();
        RequireOwner(handler, target);
        if (_extensionDispatcher is ScopedExtensionPermissionDispatcher scoped) scoped.RequireCurrent(handler);
        if (!SameTarget(target, CurrentExtensionTarget()))
            throw new UnauthorizedAccessException("The verified workspace setting target changed.");
        verifySession();
        lease.ThrowIfCancellationRequested();
    }
}
