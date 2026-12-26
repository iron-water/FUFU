// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Globalization;
using System.Text.Json;
using Chrix.Ui;
using FuFuCode.App.Features.Extensions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Display metadata plus the exact transient host observation, never a mutation guard.</summary>
internal sealed record WorkspaceLockObservation(HostWorkspaceProviderState State, IReadOnlyList<ChrixLockState> Locks, bool CanPropose);

internal static class WorkspaceSessionLocks
{
    internal static async Task<WorkspaceLockObservation?> ReadLocksAsync(IWorkspaceSessionBridge? session,
        ManagementRoute route, CancellationToken ct)
    {
        if (session == null || route.Owner == null || !OwnsProject(session, route.PageProject) ||
            session.SessionId is not { Length: > 0 } sessionId) return null;

        // There is one latest observation per window/provider. Do not read the ordinary
        // scope after a successful stopped-scope read: it would retire that stamp.
        var state = await session.ReadWorkspaceProviderAsync(ChrixApi.Id, ChrixApi.StoppedSettingsScope, ct).WaitAsync(ct);
        bool scoped = state?.Scope == ChrixApi.StoppedSettingsScope;
        ct.ThrowIfCancellationRequested();
        if (state == null && session.SessionId == sessionId && OwnsProject(session, route.PageProject))
            state = await session.ReadWorkspaceProviderAsync(ChrixApi.Id, ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return state is not null && state.SessionId == sessionId && Matches(session, route, state)
            ? new(state, ProjectLocks(state.Settings), scoped && ChrixApi.IsMachineRevision(state.ObservationRevision) && state.WritableKeys.Count > 0)
            : null;
    }

    internal static bool Matches(IWorkspaceSessionBridge session, ManagementRoute route, HostWorkspaceProviderState state) =>
        state.ProviderId == ChrixApi.Id && state.ExtensionId == ChrixApi.Id &&
        route.Owner?.InstanceId is { } ownerId && state.TargetId == ownerId &&
        state.SessionId is { Length: > 0 } && state.SessionId == session.SessionId &&
        state.SessionEpoch is { Length: > 0 } && ChrixApi.Hex(state.SubscriptionStamp, 32) &&
        state.Scope is ("machine" or ChrixApi.StoppedSettingsScope or "task") && OwnsProject(session, route.PageProject);

    private static bool OwnsProject(IWorkspaceSessionBridge session, string project) => !session.IsMock &&
        session.ProjectPath is { } path && Path.IsPathFullyQualified(path) &&
        PlatformPath.Equals(project, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));

    internal static IReadOnlyList<ChrixLockState> ProjectLocks(IEnumerable<PolicyEntry> entries) => entries
        .Where(e => e.Key.StartsWith("chrix.", StringComparison.Ordinal) && e.Key.Length <= 160 &&
            e.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        .Take(128).OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new ChrixLockState(
            e.Key, e.Locked ? "Locked" : e.Bound.HasValue ? "Bounded" : "Free",
            e.LockLayer is "global" or "project" or "session" or "agent" or "host" or "registry" or "readonly" ? e.LockLayer : null,
            BoundSummary(e.Bound))).ToArray();

    internal static string? BoundSummary(JsonElement? bound)
    {
        if (bound is not { ValueKind: JsonValueKind.Object } value) return null;
        var summary = new List<string>(3);
        foreach (var (key, label) in new[] { ("minimum", "min"), ("maximum", "max") })
            if (value.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetDecimal(out var n))
                summary.Add(label + " " + n.ToString(CultureInfo.InvariantCulture));
        if (value.TryGetProperty("enum", out var items) && items.ValueKind == JsonValueKind.Array)
            summary.Add($"{items.GetArrayLength()} permitted value(s)");
        return summary.Count == 0 ? "restricted" : string.Join(" · ", summary);
    }
}
