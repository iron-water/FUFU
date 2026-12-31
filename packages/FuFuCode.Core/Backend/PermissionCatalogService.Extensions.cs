using Fumo.Extensions;
using Fumo.Kernel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

public sealed partial class PermissionCatalogService
{
    private readonly ExtensionPermissionKeys _extensionKeys;
    private readonly Func<ExtensionPermissionTarget?>? _extensionTarget;
    private readonly IExtensionPermissionDispatcher? _extensionDispatcher;
    private readonly ConditionalWeakTable<PreparedElevation, ExtensionApproval> _extensionApprovals = new();

    private sealed record ExtensionEpoch(string Locks, long SelfLocks, string Security, string Agent, ToolEffect Effects);
    private sealed record ExtensionApproval(ExtensionPermissionTarget Target, ExtensionEpoch Epoch, string Revision,
        JsonElement? Value, JsonElement? Bound);

    private RegistryEntry? ExtensionKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : _extensionKeys.TryResolve(key.Trim());

    private ExtensionPermissionTarget? CurrentExtensionTarget()
    {
        try
        {
            return _extensionTarget?.Invoke() is { } target && !string.IsNullOrWhiteSpace(target.ExtensionId) &&
                !string.IsNullOrWhiteSpace(target.SessionId) && !string.IsNullOrWhiteSpace(target.TargetId) &&
                !string.IsNullOrWhiteSpace(target.Scope) && target.Workspace is { } workspace &&
                PlatformFs.PathComparer.Equals(_projectRoot, Path.GetFullPath(workspace.ProjectPath)) &&
                target.Binding.ValueKind == JsonValueKind.Object ? target : null;
        }
        catch (Exception ex) when (IsExtensionFailure(ex)) { return null; }
    }

    private static bool SameTarget(ExtensionPermissionTarget a, ExtensionPermissionTarget? b) =>
        b is not null && a.ExtensionId == b.ExtensionId && a.SessionId == b.SessionId && a.Workspace == b.Workspace &&
        a.TargetId == b.TargetId && a.Scope == b.Scope && ExtensionPermissionRules.Equal(a.Binding, b.Binding);

    private bool IsHandlerAvailable(string extensionId)
    {
        try { return _extensionDispatcher?.IsAvailable(extensionId) == true; }
        catch (Exception ex) when (IsExtensionFailure(ex)) { return false; }
    }

    private PolicyEntry ProjectExtensionEntry(RegistryEntry def, ExtensionPermissionTarget? target,
        ExtensionPermissionSnapshot? snapshot, bool subordinate)
    {
        var key = def.ExtensionPermission!;
        var available = target is not null && target.ExtensionId == def.Ref && key.ValueScopes.Contains(target.Scope, StringComparer.Ordinal) &&
            IsHandlerAvailable(target.ExtensionId);
        JsonElement? value = null;
        if (available && snapshot is not null && snapshot.Values.TryGetValue(def.Key, out var observed)) value = observed;
        return ProjectFromDef(def, value, CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate) with
        {
            ValueStatus = !available ? "unavailable" : value.HasValue ? "observed" : "unknown",
            Feature = key.Feature,
            ValueScopes = key.ValueScopes,
        };
    }

    public async ValueTask<IReadOnlyList<PolicyEntry>> ListEntriesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var target = CurrentExtensionTarget();
        var snapshot = target is null ? null : await ObserveExtensionAsync(target, ct).ConfigureAwait(false);
        if (target is not null && !SameTarget(target, CurrentExtensionTarget()))
        {
            target = null;
            snapshot = null;
        }
        var subordinate = IsSubordinate(CurrentAgent());
        return ListEntries().Select(entry => ExtensionKey(entry.Key) is { } def
            ? ProjectExtensionEntry(def, target, snapshot, subordinate) : entry).ToArray();
    }

    public async ValueTask<PolicyEntry?> FindEntryAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ExtensionKey(key) is not { } def) return FindEntry(key);
        var target = CurrentExtensionTarget();
        var snapshot = target is not null && target.ExtensionId == def.Ref
            ? await ObserveExtensionAsync(target, ct).ConfigureAwait(false) : null;
        if (target is not null && !SameTarget(target, CurrentExtensionTarget()))
        {
            target = null;
            snapshot = null;
        }
        return ProjectExtensionEntry(def, target, snapshot, IsSubordinate(CurrentAgent()));
    }

    private IExtensionPermissionDispatcher RequireDispatcher(ExtensionPermissionTarget target) =>
        _extensionDispatcher is { } dispatcher && IsHandlerAvailable(target.ExtensionId) ? dispatcher :
            throw new InvalidOperationException("The extension handler is unavailable or ambiguous.");

    private async ValueTask<ExtensionPermissionSnapshot?> ObserveExtensionAsync(ExtensionPermissionTarget target, CancellationToken ct)
    {
        try
        {
            return await RequireDispatcher(target).CallAsync<ExtensionPermissionSnapshot?>(target.ExtensionId,
                async (handler, lease) =>
                {
                    RequireOwner(handler, target);
                    return await ReadSnapshotAsync(handler, target, lease).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (IsExtensionFailure(ex)) { return null; }
    }

    private async ValueTask<ExtensionPermissionSnapshot?> ReadSnapshotAsync(IExtensionPermissionHandler handler,
        ExtensionPermissionTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SameTarget(target, CurrentExtensionTarget())) throw new UnauthorizedAccessException("The permission target changed.");
        var snapshot = await handler.ReadAsync(target, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!SameTarget(target, CurrentExtensionTarget())) throw new UnauthorizedAccessException("The permission target changed.");
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Revision) || snapshot.Revision.Length > 512 ||
            snapshot.Values is null || snapshot.Values.Count > 128) return null;
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in snapshot.Values)
        {
            var def = RequireExtensionKey(target, key);
            if (!ExtensionPermissionRules.ValidValue(def.ExtensionPermission!, value) || !values.TryAdd(def.Key, value.Clone()))
                throw new ArgumentException("Invalid values in the extension observation.");
        }
        return new(snapshot.Revision, new ReadOnlyDictionary<string, JsonElement>(values));
    }

    private static void RequireOwner(IExtensionPermissionHandler handler, ExtensionPermissionTarget target)
    {
        if (!string.Equals(handler.ExtensionId, target.ExtensionId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The selected extension does not own this setting target.");
    }

    private RegistryEntry RequireExtensionKey(ExtensionPermissionTarget target, string key)
    {
        if (ExtensionKey(key) is not { ExtensionPermission: { } spec } def || key != def.Key ||
            def.Ref != target.ExtensionId || !spec.ValueScopes.Contains(target.Scope, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("Unregistered extension permission key or wrong owner/value scope.");
        return def;
    }

    private ExtensionEpoch CaptureExtensionEpoch(ExtensionPermissionTarget target, bool requireRoot)
    {
        if (_locks is not PermissionLockStore store || !SameTarget(target, CurrentExtensionTarget()) ||
            _projectTrusted?.Invoke() != true || _isPlanMode?.Invoke() == true ||
            !IsHandlerAvailable(target.ExtensionId))
            throw new UnauthorizedAccessException("No live, verified target with a trusted permission scope.");
        var agent = CurrentAgent() ?? throw new UnauthorizedAccessException("The host cannot verify the session agent.");
        var effective = _host!.EffectiveAllowed;
        var security = _security.Current;
        if ((!agent.Permissions.Dispatch.AllowExtensions || _host!.EffectiveDispatch?.AllowExtensions == false ||
                !security.Dispatch.AllowExtensions) || (requireRoot && (IsSubordinate(agent) || !effective.HasFlag(ToolEffect.Write))))
            throw new UnauthorizedAccessException("The agent ceiling does not allow this extension permission operation.");
        return new(store.ReadPolicyGeneration(), _sessionLocks?.PolicySequence ?? 0, _security.Revision,
            JsonSerializer.Serialize(agent), effective);
    }

    /// <summary>Common gate for typed settings and provider lifecycle operations, including implicit
    /// and inherited effects. Supply the complete normalized effective candidate for one SDK
    /// operation, not the user patch. Only the host pins the target and issues this policy receipt.
    /// Call the returned one-shot recheck after the final await, immediately before a server-guarded
    /// dispatch of the exact same immutable candidate. A receipt is not a daemon precondition.</summary>
    public Action AuthorizeExtensionMutation(ExtensionPermissionTarget target, IReadOnlyDictionary<string, JsonElement> candidate)
    {
        var epoch = CaptureExtensionEpoch(target, requireRoot: true);
        var complete = CopyCandidate(target, candidate);
        return PrepareMutationGuard(target, complete, epoch, approvedKey: null, approvedValue: null);
    }

    private IReadOnlyDictionary<string, JsonElement> CopyCandidate(ExtensionPermissionTarget target,
        IReadOnlyDictionary<string, JsonElement> candidate)
    {
        if (candidate is null || candidate.Count is < 1 or > 128)
            throw new ArgumentException("A complete, nonempty extension permission candidate is required.");
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in candidate)
        {
            var def = RequireExtensionKey(target, name);
            if (!def.ModelExposed || !ExtensionPermissionRules.ValidValue(def.ExtensionPermission!, value) || !copy.TryAdd(def.Key, value.Clone()))
                throw new ArgumentException($"Invalid value for extension permission '{def.Key}'.");
        }
        return new ReadOnlyDictionary<string, JsonElement>(copy);
    }

    private Action PrepareMutationGuard(ExtensionPermissionTarget target, IReadOnlyDictionary<string, JsonElement> candidate,
        ExtensionEpoch epoch, string? approvedKey, JsonElement? approvedValue)
    {
        void Demand()
        {
            if (epoch != CaptureExtensionEpoch(target, requireRoot: true))
                throw new UnauthorizedAccessException("The permission policy changed; recalculate the whole operation.");
            foreach (var (name, value) in candidate)
            {
                var def = RequireExtensionKey(target, name);
                var resolution = ResolveLock(def.Key);
                if (approvedKey == name && approvedValue is { } approved &&
                    ExtensionPermissionRules.Equal(approved, value) && !IsInvalidDecision(resolution)) continue;
                if (!resolution.Allows(value)) throw new UnauthorizedAccessException($"Permission lock denied '{def.Key}'.");
            }
            if (epoch != CaptureExtensionEpoch(target, requireRoot: true))
                throw new UnauthorizedAccessException("The permission policy changed during evaluation.");
        }

        Demand();
        var used = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("This permission receipt was already consumed.");
            Demand();
        };
    }

    private static bool IsInvalidDecision(PermissionLockResolution r) => r.Layer == "registry" ||
        r.SetBy is "invalid-lock-event" or "invalid-bound" or "invalid-lock-state" ||
        r.SetBy?.StartsWith("corrupt-locks-file:", StringComparison.Ordinal) == true;

    public async ValueTask<PolicyMutationResult> SetValueAsync(string key, JsonElement value, CancellationToken ct = default) =>
        await SetValueAsync(key, value, scope: null, ct).ConfigureAwait(false);

    public async ValueTask<PolicyMutationResult> SetValueAsync(string key, JsonElement value, string? scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ExtensionKey(key) is not { } def) return SetValue(key, value, human: false, scope);
        try
        {
            var target = CurrentExtensionTarget() ?? throw new UnauthorizedAccessException("No verified extension setting target.");
            var epoch = CaptureExtensionEpoch(target, requireRoot: true);
            return await ApplyExtensionValueAsync(def, target, epoch, value, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, "The extension handler stopped; do not replay a dispatched mutation."); }
        catch (Exception ex) when (IsExtensionFailure(ex)) { return new(false, ExtensionFailureMessage(ex)); }
    }

    private ValueTask<PolicyMutationResult> ApplyExtensionValueAsync(RegistryEntry def, ExtensionPermissionTarget target,
        ExtensionEpoch epoch, JsonElement requestedValue, ExtensionApproval? approval, CancellationToken ct) =>
        RequireDispatcher(target).CallAsync<PolicyMutationResult>(target.ExtensionId, async (handler, lease) =>
        {
            RequireOwner(handler, target);
            var requested = CopyCandidate(target, new Dictionary<string, JsonElement> { [def.Key] = requestedValue });
            var snapshot = await ReadSnapshotAsync(handler, target, lease).ConfigureAwait(false);
            if (snapshot is null || !snapshot.Values.ContainsKey(def.Key) || (approval is not null && approval.Revision != snapshot.Revision))
                return new(false, "The extension value is unavailable or the approved daemon revision changed.");
            var plan = await handler.PlanAsync(target, snapshot.Revision, requested, lease).ConfigureAwait(false);
            lease.ThrowIfCancellationRequested();
            var candidate = CopyCandidate(target, plan);
            if (!candidate.TryGetValue(def.Key, out var effective) ||
                (approval?.Value is { } approved && !ExtensionPermissionRules.Equal(effective, approved)))
                return new(false, "The proposed operation no longer matches the approved value.");
            var demand = PrepareMutationGuard(target, candidate, epoch, approval is null ? null : def.Key, approval?.Value);
            var dispatched = 0;
            var guardActive = 1;
            PolicyMutationResult? result;
            try
            {
                result = await handler.ApplyAsync(target, snapshot.Revision, candidate, () =>
                {
                    lease.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref guardActive) == 0) throw new InvalidOperationException("The handler lease ended.");
                    demand();
                    Volatile.Write(ref dispatched, 1);
                }, lease).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref guardActive, 0); }
            if (result is null || (result.Success && Volatile.Read(ref dispatched) == 0))
                return new(false, "No authorized application receipt; inspect actual state, do not replay the operation.");
            // A handler never publishes model-facing catalog entries. Observations come from ReadAsync only.
            return result with { Entry = ProjectExtensionEntry(def, CurrentExtensionTarget(), null, subordinate: false) };
        }, ct);

    public async ValueTask<PolicyMutationResult> LockByModelAsync(string key, JsonElement? bound = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ExtensionKey(key) is not { ExtensionPermission: { } typed } def) return LockByModel(key, bound);
        if (_sessionLocks is null || !def.ModelExposed) return new(false, "This session cannot self-lock that extension permission.");
        try
        {
            var target = CurrentExtensionTarget() ?? throw new UnauthorizedAccessException("No verified extension setting target.");
            _ = RequireExtensionKey(target, def.Key);
            var epoch = CaptureExtensionEpoch(target, requireRoot: false);
            JsonElement? normalized = null;
            JsonElement? current = null;
            if (bound is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } incoming)
            {
                var observation = await ObserveExtensionAsync(target, ct).ConfigureAwait(false);
                if (observation is null || !observation.Values.TryGetValue(def.Key, out var value))
                    return new(false, "A model bound needs the verified current value, not a default.");
                current = value;
                var prior = ResolveLock(def.Key);
                if (prior.IsLocked) return new(false, "This extension permission is already locked.");
                if (prior.Bound is { } priorBound) ExtensionPermissionRules.EnsureNotWidening(typed, priorBound, incoming);
                normalized = ExtensionPermissionRules.Intersect(typed, prior.Bound, incoming);
                if (normalized is null || !ExtensionPermissionRules.Allows(typed, normalized, value))
                    return new(false, "The narrower bound would exclude the observed current value.");
            }
            if (epoch != CaptureExtensionEpoch(target, requireRoot: false) || ResolveLock(def.Key).IsLocked)
                return new(false, "The permission policy changed; retry the observation.");
            _sessionLocks.AppendModelLock(def.Key, normalized is null ? PermissionLockState.Locked : PermissionLockState.Bounded, normalized, current);
            return new(true, $"Session lock tightened for '{def.Key}'.", FindEntry(def.Key));
        }
        catch (Exception ex) when (IsExtensionFailure(ex)) { return new(false, ExtensionFailureMessage(ex)); }
    }

    public async ValueTask<PreparedElevation> PrepareElevationAsync(string id, string key, string action, string? requestedValue,
        string? requestedBound, string? reason, string? suggestedScope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ExtensionKey(key) is not { ExtensionPermission: { } typed } def)
            return PrepareElevation(id, key, action, requestedValue, requestedBound, reason, suggestedScope);
        action = action.Trim().ToLowerInvariant();
        var request = PrepareElevation(id, key, action, requestedValue, requestedBound, reason, suggestedScope);
        try
        {
            if (!def.ModelExposed || action is not ("grant" or "unlock" or "widen")) return request;
            var target = CurrentExtensionTarget() ?? throw new UnauthorizedAccessException("No verified extension setting target.");
            _ = RequireExtensionKey(target, def.Key);
            var epoch = CaptureExtensionEpoch(target, requireRoot: true);
            JsonElement? value = null;
            JsonElement? bound = null;
            if (action == "grant")
            {
                if (string.IsNullOrWhiteSpace(requestedValue) || requestedBound is not null)
                    throw new ArgumentException("An extension grant requires one exact value, not a standing unlock or bound.");
                try { using var doc = JsonDocument.Parse(requestedValue); value = doc.RootElement.Clone(); }
                catch (JsonException) { value = JsonSerializer.SerializeToElement(requestedValue); }
                if (!ExtensionPermissionRules.ValidValue(typed, value.Value)) throw new ArgumentException("Invalid requested setting value.");
            }
            else if (action == "widen")
            {
                if (requestedValue is not null || requestedBound is null ||
                    !PermissionLockBound.TryParseHumanSpecForEntry(requestedBound, def, out var state, out bound, out _) ||
                    state != PermissionLockState.Bounded)
                    throw new ArgumentException("An extension widen requires an explicit valid bound.");
            }
            else if (requestedValue is not null || requestedBound is not null)
                throw new ArgumentException("Unlock cannot carry a value or bound.");

            var snapshot = await ObserveExtensionAsync(target, ct).ConfigureAwait(false);
            if (snapshot is null || !snapshot.Values.TryGetValue(def.Key, out var current) || epoch != CaptureExtensionEpoch(target, requireRoot: true))
                throw new UnauthorizedAccessException("No current value for the verified extension target.");
            var resolution = ResolveLock(def.Key);
            if (IsInvalidDecision(resolution)) throw new UnauthorizedAccessException("Invalid permission state cannot be elevated.");
            // An exact grant authorizes only this one application. A project/global decision only
            // changes that lock layer, not any machine value or the other lock layers.
            string[] scopes = action == "grant" ? ["deny", "session"] :
                (_locks is PermissionLockStore { ProjectFilePath: not null } && resolution.Layer != "global")
                    ? ["deny", "project", "global"] : ["deny", "global"];
            request = request with
            {
                Supported = true, UnsupportedReason = null, AllowedScopes = Array.AsReadOnly(scopes),
                SuggestedScope = scopes.Contains(request.SuggestedScope, StringComparer.Ordinal) ? request.SuggestedScope : scopes[1],
                CurrentValue = current.GetRawText(), RequestedValue = value?.GetRawText(), RequestedBound = bound?.GetRawText(),
                LockState = resolution.State.ToString(), LockLayer = resolution.Layer, LockSetBy = resolution.SetBy,
                CurrentBound = resolution.Bound?.GetRawText(),
            };
            _extensionApprovals.Add(request, new(target, epoch, snapshot.Revision, value, bound));
            return request;
        }
        catch (Exception ex) when (IsExtensionFailure(ex))
        {
            return request with { UnsupportedReason = ExtensionFailureMessage(ex) };
        }
    }

    public async ValueTask<ElevationApplyResult> ApplyHumanElevationAsync(PreparedElevation request, ElevationDecisionScope decision,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ExtensionKey(request.Key) is not { } def)
        {
            var result = ApplyHumanElevation(request, decision);
            if (result.Applied &&
                decision == ElevationDecisionScope.Global &&
                request.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase) &&
                _extensions is not null)
            {
                await _extensions.ReloadStateAsync(ct).ConfigureAwait(false);
                result = result with { Entry = FindEntry(request.Key) };
            }
            return result;
        }
        if (!_extensionApprovals.TryGetValue(request, out var approval) || !_extensionApprovals.Remove(request) ||
            !request.Supported || decision == ElevationDecisionScope.Deny ||
            !request.AllowedScopes.Contains(decision.ToString().ToLowerInvariant(), StringComparer.Ordinal))
            return new(request.Id, def.Key, decision, false, "The exact live approval is missing, stale, denied or out of scope.");
        try
        {
            if (approval.Epoch != CaptureExtensionEpoch(approval.Target, requireRoot: true))
                throw new UnauthorizedAccessException("The target or policy changed after the operator was asked.");
            if (decision == ElevationDecisionScope.Session && request.Action == "grant" && approval.Value is { } value)
            {
                var result = await ApplyExtensionValueAsync(def, approval.Target, approval.Epoch, value, approval, ct).ConfigureAwait(false);
                return new(request.Id, def.Key, decision, result.Success, result.Message, result.Entry);
            }
            if (decision is not (ElevationDecisionScope.Global or ElevationDecisionScope.Project) || request.Action == "grant" ||
                _locks is not PermissionLockStore store)
                throw new UnauthorizedAccessException("The approval cannot modify this lock layer.");
            var current = await ObserveExtensionAsync(approval.Target, ct).ConfigureAwait(false);
            if (current?.Revision != approval.Revision || approval.Epoch != CaptureExtensionEpoch(approval.Target, requireRoot: true))
                throw new UnauthorizedAccessException("The target observation or policy changed after approval.");
            var resultLock = store.ApplyExtensionLayerDecision(def.Key, decision, approval.Bound, approval.Epoch.Locks);
            return new(request.Id, def.Key, decision, resultLock.Success, resultLock.Message, FindEntry(def.Key));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(request.Id, def.Key, decision, false, "Handler stopped; a dispatched mutation must not be replayed."); }
        catch (Exception ex) when (IsExtensionFailure(ex))
        { return new(request.Id, def.Key, decision, false, ExtensionFailureMessage(ex)); }
    }

    private static bool IsExtensionFailure(Exception error) => error is ArgumentException or InvalidOperationException or
        InvalidDataException or IOException or UnauthorizedAccessException or FormatException or TimeoutException;

    private static string ExtensionFailureMessage(Exception error) => error is IOException
        ? "Extension I/O failed; an already dispatched operation may have unknown effects and must not be replayed."
        : error.Message;
}
