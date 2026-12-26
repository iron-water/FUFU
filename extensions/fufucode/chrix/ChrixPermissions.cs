// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Extensions;
using Fumo.Kernel;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Chrix.Sdk;

namespace FuFuCode.Extensions.Chrix;

/// <summary>Projects only broker observations. Manifest defaults remain declarations in the
/// host's existing lock catalog, never reported here as live settings.</summary>
internal sealed class ChrixPermissions(WorkspaceJournal journal) : IWorkspaceSettingsPermissionHandler
{
    public string ExtensionId => ChrixApi.Id;
    internal const string Cpus = "chrix.machine.cpus", RamMiB = "chrix.machine.ramMiB";
    internal static bool ValidResource(string key, int value) => key switch
    {
        Cpus => value is >= 1 and <= 8,
        RamMiB => value is >= 48 and <= 8192,
        _ => false,
    };
    private static readonly (string Key, string Kind, int Limit)[] GrantKinds =
    [
        ("network.egress", "egress", 1), ("hostCommands", "hostCommands", 32),
        ("sharedMemory", "sharedMemory", 1), ("computeBridge", "compute", 1),
    ];
    private static readonly string[] BudgetMetrics = ["cpuTimeNs", "retiredInstructions", "memoryBytes", "diskWriteBytes", "networkRxBytes", "networkTxBytes"];

    public async ValueTask<ExtensionPermissionSnapshot?> ReadAsync(ExtensionPermissionTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChrixApi.Availability.Available || target.Scope is not ("machine" or ChrixApi.StoppedSettingsScope or "task")) return null;
        try
        {
            var owned = RequireAttachment(target);
            var binding = owned.Binding;
            bool stoppedSettings = target.Scope == ChrixApi.StoppedSettingsScope;
            using var pins = new CloudProjection.Pins();
            Pin(pins, owned, stoppedSettings);
            using var deadline = Deadline(ct);
            var token = deadline.Token;
            await using var client = await MachineClient.ConnectAsync(owned.Pipe, token).ConfigureAwait(false);
            ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
            var key = binding.Machine;
            var current = await key.ReadAsync(client, token).ConfigureAwait(false);
            var values = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            string? budgetRevision = null;
            if (stoppedSettings)
            {
                if (current.State != "stopped") return null;
                values[Cpus] = ChrixApi.Element(current.Cpus);
                values[RamMiB] = ChrixApi.Element(current.RamMiB);
                values["chrix.machine.live"] = ChrixApi.Element(current.Live);
            }
            if (target.Scope == "machine")
            {
                if (client.Supports("hostPermissions"))
                    ReadGrants(values, await client.CallAsync("permissions.get", key.Args(), token).ConfigureAwait(false));
                if (client.Supports("hostShares"))
                {
                    var shares = await ReadPages(client, key, "share.list", "shares", 16, token).ConfigureAwait(false);
                    if (shares is not null && ReferenceList(shares.Select(s => ChrixApi.Text(s, "shareId")), 16) is { } ids)
                        values["chrix.shares"] = ChrixApi.Element(ids);
                }
                if (client.Supports("portForward"))
                {
                    var rows = await ReadPages(client, key, "port.list", "ports", 256, token).ConfigureAwait(false);
                    if (rows is not null && Ports(rows) is { } allowed) values["chrix.ports"] = allowed;
                }
            }
            if (client.Supports("resourceBudgets") && target.Scope is "machine" or "task")
            {
                string? taskId = target.Scope == "task" ? target.Workspace.TaskId : null;
                if (target.Scope != "task" || ChrixApi.CorrelationId(taskId))
                {
                    try
                    {
                        var budget = await client.CallAsync("budget.get", taskId is null ? key.Args() : key.Args(("taskId", taskId)), token).ConfigureAwait(false);
                        budgetRevision = ReadBudget(values, budget, key.Name, target.Scope, taskId);
                    }
                    catch (ChrixRpcException e) when (e.Code is -32003 or -32004) { /* No authoritative observed values for this scope. */ }
                }
            }
            // The exact server revision is usable only on the negotiated stopped-topology path.
            // Preserve display observations for other scopes/older daemons without permitting writes.
            if (await key.ReadAsync(client, token).ConfigureAwait(false) != current || RequireAttachment(target) != owned) return null;
            using var again = new CloudProjection.Pins();
            Pin(again, owned, stoppedSettings);
            token.ThrowIfCancellationRequested();
            string revision = stoppedSettings && client.Supports(ChrixApi.MachineRevision) ? current.Revision! :
                "observation:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { instanceId = key.InstanceId, target.Scope, current.State, budgetRevision, values })));
            return new(revision, new ReadOnlyDictionary<string, JsonElement>(values));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or ChrixRpcException or
            ChrixProtocolException or JsonException or TimeoutException or ArgumentException or System.Security.SecurityException)
        { return null; }
    }

    public IReadOnlyList<string> GetAtomicallyWritableSettings(ExtensionPermissionTarget target, ExtensionPermissionSnapshot observation) =>
        target.ExtensionId == ExtensionId && target.Scope == ChrixApi.StoppedSettingsScope && ChrixApi.IsMachineRevision(observation.Revision)
            ? new[] { Cpus, RamMiB }.Where(key => observation.Values.TryGetValue(key, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && ValidResource(key, number)).ToArray()
            : [];

    public async ValueTask<IReadOnlyDictionary<string, JsonElement>> PlanAsync(ExtensionPermissionTarget target, string expectedRevision,
        IReadOnlyDictionary<string, JsonElement> requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var patch = ResourcePatch(target, expectedRevision, requested) ??
            throw new InvalidOperationException("Only revision-checked CPU and RAM settings are writable.");
        var snapshot = await ReadAsync(target, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.Revision != expectedRevision || patch.Keys.Any(k => !snapshot.Values.ContainsKey(k)))
            throw new InvalidOperationException("The verified Chrix observation changed; refresh before editing.");
        // Omitted keys are unchanged at the daemon's compare-and-set; no defaults or other fields
        // can be introduced. The host evaluates all keys of exactly this immutable candidate.
        return patch;
    }

    public async ValueTask<PolicyMutationResult> ApplyAsync(ExtensionPermissionTarget target, string expectedRevision,
        IReadOnlyDictionary<string, JsonElement> candidate, Action beforeDispatch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ChrixApi.Availability.Available || beforeDispatch is null || ResourcePatch(target, expectedRevision, candidate) is not { } patch)
            return new(false, "Chrix cannot atomically apply these settings. No mutation was sent.");
        try { return await ApplyResourcesAsync(target, expectedRevision, patch, beforeDispatch, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is ChrixRpcException or ChrixProtocolException)
        {
            // Do not leak peer data or mistake an interrupted response for rollback.
            throw new IOException("Chrix did not return a verified settings result. Refresh; do not replay.", e);
        }
    }

    private async ValueTask<PolicyMutationResult> ApplyResourcesAsync(ExtensionPermissionTarget target, string expectedRevision,
        IReadOnlyDictionary<string, JsonElement> patch, Action beforeDispatch, CancellationToken ct)
    {
        var owned = RequireAttachment(target);
        using var pins = new CloudProjection.Pins();
        CloudProjection.PinSettingsRoot(pins, owned);
        using var deadline = Deadline(ct);
        var token = deadline.Token;
        await using var client = await MachineClient.ConnectAsync(owned.Pipe, token).ConfigureAwait(false);
        ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
        if (!client.Supports(ChrixApi.MachineRevision)) return new(false, "The Chrix endpoint has no atomic machine revision support.");
        var key = owned.Binding.Machine;
        var current = await key.ReadAsync(client, token).ConfigureAwait(false);
        if (current.State != "stopped" || current.Revision != expectedRevision)
            return new(false, "The stopped machine or its revision changed. Refresh actual state.");
        var (setting, resource) = patch.Single();
        int value = resource.GetInt32();
        bool cpu = setting == Cpus;
        if (value == (cpu ? current.Cpus : current.RamMiB)) return new(false, "The observed resource already has this value.");
        var args = key.Args(("expectedRevision", expectedRevision), (cpu ? "cpus" : "ramMiB", value));
        var effective = cpu ? current with { Cpus = value } : current with { RamMiB = value };
        ChrixApi.Require(RequireAttachment(target) == owned, "bindingInvalid", "The Chrix settings attachment changed.");
        token.ThrowIfCancellationRequested();
        beforeDispatch(); // FumoHost's one-shot target, observation, lock and policy recheck.
        JsonElement response;
        try { response = await client.CallAsync("machine.configure", args, token).ConfigureAwait(false); }
        catch (ChrixRpcException e) when (e.Code is -32003 or -32004 or -32005 or -32602)
        { return new(false, "Chrix rejected the guarded settings update. Refresh actual state; do not replay it."); }
        var receipt = MachineState.Parse(response);
        ChrixApi.Require(receipt.Key == key && receipt.State == "stopped" && receipt.Matches(effective) &&
            receipt.Revision is not null && receipt.Revision != expectedRevision,
            "bindingInvalid", "Chrix did not confirm the exact settings update.");
        return new(true, "Chrix confirmed the stopped-machine resource settings.");
    }

    private static IReadOnlyDictionary<string, JsonElement>? ResourcePatch(ExtensionPermissionTarget target, string revision,
        IReadOnlyDictionary<string, JsonElement> input)
    {
        if (target.ExtensionId != ChrixApi.Id || target.Scope != ChrixApi.StoppedSettingsScope ||
            !ChrixApi.IsMachineRevision(revision) || input.Count != 1) return null;
        var patch = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, item) in input)
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var number) || !ValidResource(key, number) ||
                !patch.TryAdd(key, ChrixApi.Element(number))) return null;
        }
        return new ReadOnlyDictionary<string, JsonElement>(patch);
    }

    private OwnedView RequireAttachment(ExtensionPermissionTarget target)
    {
        var binding = ChrixBinding.Read(target.Binding);
        ChrixApi.Require(target.ExtensionId == ExtensionId && target.TargetId == binding.Machine.InstanceId,
            "bindingInvalid", "Settings are not scoped to the owning Chrix instance.");
        var owned = journal.Require(target.Workspace.ViewRoot, binding);
        ChrixApi.Require(owned.Pipe == MachineClient.ResolvePipeName(), "bindingInvalid", "The Chrix endpoint changed.");
        return owned;
    }

    private static void Pin(CloudProjection.Pins pins, OwnedView owned, bool stoppedSettings)
    {
        if (stoppedSettings) CloudProjection.PinSettingsRoot(pins, owned);
        else _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection);
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(TimeSpan.FromSeconds(5));
        return source;
    }

    private static async Task<List<JsonElement>?> ReadPages(MachineClient client, MachineKey key, string method, string field, int maximum, CancellationToken ct)
    {
        List<JsonElement> results = [];
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var receipt = await client.CallAsync(method, cursor is null ? key.Args() : key.Args(("cursor", cursor)), ct).ConfigureAwait(false);
            results.AddRange(ChrixApi.List(receipt, field, maximum));
            if (results.Count > maximum) return null;
            cursor = receipt.TryGetProperty("cursor", out _) ? ChrixApi.Text(receipt, "cursor") : null;
            if (cursor is not null && (cursor.Length is 0 or > 512 || cursors.Count >= 8 || !cursors.Add(cursor))) return null;
        } while (cursor is not null);
        return results;
    }

    private static string[]? ReferenceList(IEnumerable<string> source, int max)
    {
        var refs = source.Order(StringComparer.Ordinal).ToArray();
        return refs.Length <= max && refs.All(s => ChrixApi.Hex(s, 32)) && refs.Distinct(StringComparer.Ordinal).Count() == refs.Length ? refs : null;
    }

    private static void ReadGrants(SortedDictionary<string, JsonElement> values, JsonElement reply)
    {
        var grants = ChrixApi.List(reply, "grants", 256).Select(g => (Kind: ChrixApi.Text(g, "kind"), Ref: ChrixApi.Text(g, "grantRef"))).ToArray();
        if (grants.Any(g => !GrantKinds.Any(k => k.Kind == g.Kind))) return;
        foreach (var (key, kind, limit) in GrantKinds)
            if (ReferenceList(grants.Where(g => g.Kind == kind).Select(g => g.Ref), limit) is { } ids)
                values["chrix." + key] = ChrixApi.Element(ids);
    }

    private sealed record Port(string Protocol, string HostIp, int HostPort, int GuestPort);
    internal static JsonElement? Ports(IEnumerable<JsonElement> rows)
    {
        var ports = rows.Select(row => new Port(ChrixApi.Text(row, "protocol"), ChrixApi.Text(row, "hostIp"),
            ChrixApi.Number(row, "hostPort"), ChrixApi.Number(row, "guestPort"))).ToArray();
        // Do not project a filtered subset as the actual complete policy.
        if (ports.Any(p => p.Protocol is not ("tcp" or "udp") || p.HostIp != "127.0.0.1" || p.HostPort is < 1024 or > 65535 || p.GuestPort is < 1 or > 65535) ||
            ports.Select(p => (p.Protocol, p.HostPort)).Distinct().Count() != ports.Length) return null;
        return ChrixApi.Element(ports.OrderBy(p => p.Protocol, StringComparer.Ordinal).ThenBy(p => p.HostPort).ToArray());
    }

    internal static string? ReadBudget(IDictionary<string, JsonElement> values, JsonElement budget, string name, string scope, string? task)
    {
        if (ChrixApi.Text(budget, "name") != name || ChrixApi.Text(budget, "scope") != scope ||
            (task is not null && ChrixApi.Text(budget, "taskId") != task) || (task is null && budget.TryGetProperty("taskId", out _))) return null;
        string revision = ChrixApi.Text(budget, "budgetRevision");
        if (!U64(revision, out _)) return null;
        var limits = ChrixApi.Get(budget, "limits");
        string action = ChrixApi.Text(budget, "action");
        if (limits.ValueKind != JsonValueKind.Object || action is not ("pause" or "terminate")) return null;
        var fields = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var p in limits.EnumerateObject())
        {
            if (!BudgetMetrics.Contains(p.Name, StringComparer.Ordinal) || p.Value.ValueKind != JsonValueKind.String ||
                !U64(p.Value.GetString()!, out ulong limit) || !fields.TryAdd(p.Name, limit)) return null;
        }
        if (fields.Count == 0) return null;
        foreach (var metric in BudgetMetrics)
            if (!fields.TryGetValue(metric, out var ceiling)) values["chrix.budget." + metric] = ChrixApi.Element<int?>(null);
            else if (ceiling <= 9007199254740991) values["chrix.budget." + metric] = ChrixApi.Element(ceiling);
        values["chrix.budget.onExceed"] = ChrixApi.Element(action);
        return revision;
    }

    private static bool U64(string text, out ulong value)
    {
        if (text is { Length: > 0 and <= 20 } && text[0] is >= '1' and <= '9' && text.All(char.IsAsciiDigit))
            return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        value = 0;
        return false;
    }
}
