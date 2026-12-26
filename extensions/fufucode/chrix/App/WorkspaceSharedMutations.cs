// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Reader for the exact camelCase wire object a shared-view mutation will dispatch.
/// Every deviation is an <see cref="UnauthorizedAccessException"/> so the shared view shows the
/// single host-policy refusal path and no half-validated request can reach the SDK.</summary>
internal sealed class SharedWire
{
    private readonly JsonElement value;
    private readonly HashSet<string> names = new(StringComparer.Ordinal);

    internal SharedWire(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        this.value = value;
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) throw Invalid();
    }

    internal static UnauthorizedAccessException Invalid() =>
        new("The shared-view request does not match the registered Chrix wire shape.");

    internal bool Has(string name) => names.Contains(name);

    internal void Allow(params string[] allowed)
    {
        foreach (var name in names)
            if (!allowed.Contains(name, StringComparer.Ordinal)) throw Invalid();
    }

    internal string RequiredString(string name, int max = 4096)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String) throw Invalid();
        var text = item.GetString();
        if (text is null || text.Length is 0 or > 4096 || text.Length > max || text.Any(c => c < ' ' || c == '\x7f')) throw Invalid();
        return text;
    }

    internal string? OptionalString(string name, int max = 4096) => Has(name) ? RequiredString(name, max) : null;

    internal int RequiredInt(string name, int minimum, int maximum)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number ||
            !item.TryGetInt32(out int number) || number < minimum || number > maximum) throw Invalid();
        return number;
    }

    internal int? OptionalInt(string name, int minimum, int maximum) => Has(name) ? RequiredInt(name, minimum, maximum) : null;

    internal bool RequiredBool(string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
        return item.GetBoolean();
    }

    internal bool? OptionalBool(string name) => Has(name) ? RequiredBool(name) : null;
}

/// <summary>A single candidate value evaluated against the host observation and the durable
/// lock layers. <see cref="Value"/> is null when only "no constraint" could be proven.</summary>
internal sealed record SharedLockCheck(string Key, JsonElement? Value, string Signature);

/// <summary>Typed lock evaluation shared by the workspace session observation
/// (<see cref="PolicyEntry"/>) and the durable <see cref="PermissionLockStore"/> layers.
/// Nothing here mints authority: a candidate passes only when both the host observation
/// (already merged with session/agent layers) and a fresh durable resolution allow it.</summary>
internal static class SharedMutationRules
{
    internal const string Arch = "chrix.machine.arch", Image = "chrix.machine.image", Cpus = "chrix.machine.cpus",
        RamMiB = "chrix.machine.ramMiB", Live = "chrix.machine.live";

    /// <summary>Workspace-created machines request no host authority; these are the declared
    /// empty defaults evaluated with every newMachine candidate.</summary>
    internal static readonly string[] NewMachineAuthorityKeys =
    [
        "chrix.network.egress", "chrix.hostCommands", "chrix.shares",
        "chrix.ports", "chrix.sharedMemory", "chrix.computeBridge",
    ];

    internal static bool IsName(string? value) => value is { Length: >= 1 and <= 40 } && value[0] is >= 'a' and <= 'z' &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        value is not ("con" or "prn" or "aux" or "nul") &&
        !(value.Length == 4 && value[3] is >= '1' and <= '9' && value[..3] is "com" or "lpt");

    internal static bool IsImage(string? value) => value is { Length: >= 1 and <= 128 } &&
        (char.IsAsciiDigit(value[0]) || value[0] is >= 'a' and <= 'z') &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or ':' or '-');

    internal static bool IsStream(string? value) => value is { Length: >= 1 and <= 128 } && value.All(c => c > ' ' && c != '\x7f');

    internal static string Signature(PermissionLockResolution resolution) =>
        $"{resolution.State}|{resolution.Layer}|{resolution.SetBy}|{resolution.Bound?.GetRawText()}";

    internal static SharedLockCheck Demand(IReadOnlyList<PolicyEntry> settings, IManagementRoutes routes, ManagementRoute route,
        string key, JsonElement value, string scope)
    {
        var entry = Single(settings, key, scope);
        if (entry.Locked) throw Deny($"The host session locked '{key}'.");
        if (entry.Bound is { } bound && !BoundAllows(entry.Schema, bound, value))
            throw Deny($"The host session bound rejected '{key}'.");
        var durable = routes.ResolveLock(route, key);
        if (!durable.Allows(value)) throw Deny($"The workspace lock layers rejected '{key}'.");
        return new(key, value.Clone(), Signature(durable));
    }

    /// <summary>For values that are not visible before dispatch (for example a checkpoint's
    /// captured topology): allowed only while neither the session decision nor a durable
    /// layer constrains the key at all.</summary>
    internal static SharedLockCheck DemandUnconstrained(IReadOnlyList<PolicyEntry> settings, IManagementRoutes routes,
        ManagementRoute route, string key, string scope)
    {
        var entry = Single(settings, key, scope);
        if (entry.Locked || entry.Bound is not null) throw Deny($"The host session constrains '{key}' for this request.");
        var durable = routes.ResolveLock(route, key);
        if (!durable.IsFree) throw Deny($"The workspace lock layers constrain '{key}' for this request.");
        return new(key, null, Signature(durable));
    }

    private static PolicyEntry Single(IReadOnlyList<PolicyEntry> settings, string key, string scope)
    {
        var matches = settings.Where(entry => entry.Key == key).Take(2).ToArray();
        if (matches.Length != 1) throw Deny($"The host observation does not describe '{key}'.");
        var entry = matches[0];
        if (entry.ValueScopes is not { } scopes || !scopes.Contains(scope, StringComparer.Ordinal))
            throw Deny($"'{key}' is not a registered '{scope}' setting.");
        return entry;
    }

    internal static bool BoundAllows(JsonElement? schema, JsonElement bound, JsonElement value)
    {
        if (bound.ValueKind != JsonValueKind.Object) return false;
        bool hasEnum = bound.TryGetProperty("enum", out var choices), hasMin = bound.TryGetProperty("minimum", out var minimum),
            hasMax = bound.TryGetProperty("maximum", out var maximum);
        if (!hasEnum && !hasMin && !hasMax) return false;
        foreach (var member in bound.EnumerateObject())
            if (member.Name is not ("enum" or "minimum" or "maximum")) return false;
        bool array = schema is { ValueKind: JsonValueKind.Object } shape &&
            shape.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "array";
        if (array)
        {
            if (value.ValueKind != JsonValueKind.Array || !hasEnum || choices.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in value.EnumerateArray())
                if (!choices.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, item))) return false;
            return !hasMin && !hasMax;
        }
        if (hasEnum && (choices.ValueKind != JsonValueKind.Array ||
            !choices.EnumerateArray().Any(choice => JsonElement.DeepEquals(choice, value)))) return false;
        if (hasMin)
        {
            if (!Number(value, out var lower) || !Number(minimum, out var lo) || lower < lo) return false;
        }
        if (hasMax)
        {
            if (!Number(value, out var upper) || !Number(maximum, out var hi) || upper > hi) return false;
        }
        return true;
    }

    private static bool Number(JsonElement item, out decimal number)
    {
        number = 0;
        return item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out number);
    }

    internal static UnauthorizedAccessException Deny(string message) => new(message);
}
