// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo;
using Fumo.Kernel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Chrix.Sdk;

namespace FuFuCode.Extensions.Chrix;

internal static class ChrixApi
{
    internal const string Id = "chrix";
    // The negotiated projection capability includes the daemon's offline and host-authority
    // invariants for workspace forks, mounts and the active projected instance.
    internal const string WorkspaceProjection = "workspaceProjection";
    internal const string MachineRevision = "machineRevision";
    internal const string StoppedSettingsScope = "stoppedMachine";
    internal static IReadOnlyList<string> ProjectionRequirements { get; } = Array.AsReadOnly<string>(["guestFs", WorkspaceProjection]);
    internal static IReadOnlyList<string> ForkRequirements { get; } = Array.AsReadOnly<string>(["snapshots", .. ProjectionRequirements]);
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    internal static SessionExecutionAvailability Availability => OperatingSystem.IsWindows() &&
        RuntimeInformation.OSArchitecture == Architecture.X64 && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? new(true) : new(false, "Chrix requires Windows x64 and an x64 host process.");

    internal static async Task<MachineClient> ConnectAsync(CancellationToken ct)
    {
        Require(Availability.Available, "providerUnavailable", "Chrix requires Windows x64 and an x64 host process.");
        try { return await MachineClient.ConnectAsync(cancellationToken: ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or TimeoutException or ChrixProtocolException or ChrixRpcException or ArgumentException or UnauthorizedAccessException)
        { throw Error("providerUnavailable", "The local Chrix Machine API v1 is unavailable."); }
    }

    internal static void Capabilities(MachineClient client, IReadOnlyList<string> features) =>
        Require(features.All(client.Supports), "capabilityUnavailable", "The daemon does not advertise the required Chrix workspace capabilities.");

    internal static SessionExecutionException Error(string code, string message) => new(code, message);
    internal static void Require(bool condition, string code, string message)
    {
        if (!condition) throw Error(code, message);
    }

    internal static bool IsMachineRevision(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static bool Hex(string? value, int count) => value is not null && value.Length == count &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');
    internal static bool Name(string? value) => value is { Length: >= 1 and <= 40 } && value[0] is >= 'a' and <= 'z' &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        value is not ("con" or "prn" or "aux" or "nul") &&
        !(value.Length == 4 && (value.StartsWith("com", StringComparison.Ordinal) || value.StartsWith("lpt", StringComparison.Ordinal)) && value[3] is >= '1' and <= '9');

    internal static bool PipeName(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => c is not ('/' or '\\' or < ' ' or '\x7f'));

    internal static bool CorrelationId(string? value) => value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    internal static bool GuestPath(string? value)
    {
        if (value is not { Length: > 1 and <= 4095 } || value[0] != '/' || value.Any(c => c is '\\' or < ' ' or '\x7f') ||
            value[1..].Split('/').Any(segment => segment is "" or "." or "..")) return false;
        try { return Utf8.GetByteCount(value) <= 4095; }
        catch (EncoderFallbackException) { return false; }
    }

    internal static bool CatalogImage(string value) => value.Length is >= 1 and <= 128 &&
        (char.IsAsciiDigit(value[0]) || value[0] is >= 'a' and <= 'z') &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or ':' or '-');

    internal static JsonElement Get(JsonElement value, string property)
    {
        JsonElement found = default;
        Require(value.ValueKind == JsonValueKind.Object, "bindingInvalid", "Invalid Chrix result object.");
        foreach (var member in value.EnumerateObject())
        {
            if (!member.NameEquals(property)) continue;
            Require(found.ValueKind == JsonValueKind.Undefined, "bindingInvalid", "A Chrix result member is duplicated.");
            found = member.Value;
        }
        Require(found.ValueKind != JsonValueKind.Undefined, "bindingInvalid", "A required Chrix value is missing.");
        return found;
    }
    internal static string Text(JsonElement value, string property) =>
        Get(value, property) is { ValueKind: JsonValueKind.String } item ? item.GetString()! :
            throw Error("bindingInvalid", "Invalid Chrix string value.");
    internal static int Number(JsonElement value, string property) =>
        Get(value, property) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt32(out var number) ? number :
            throw Error("bindingInvalid", "Invalid Chrix integer value.");
    internal static bool Bool(JsonElement value, string property) => Get(value, property).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Error("bindingInvalid", "Invalid Chrix boolean value."),
    };
    internal static JsonElement[] List(JsonElement value, string property, int max)
    {
        var list = Get(value, property);
        Require(list.ValueKind == JsonValueKind.Array && list.GetArrayLength() <= max, "bindingInvalid", "Invalid Chrix list value.");
        return list.EnumerateArray().ToArray();
    }
    internal static void Shape(JsonElement value, params string[] properties)
    {
        Require(value.ValueKind == JsonValueKind.Object, "bindingInvalid", "Invalid Chrix binding.");
        var allowed = new HashSet<string>(properties, StringComparer.Ordinal);
        Require(value.EnumerateObject().All(p => allowed.Remove(p.Name)) && allowed.Count == 0,
            "bindingInvalid", "Unknown, duplicate or missing Chrix binding member.");
    }
}

internal sealed record MachineKey(string Name, string InstanceId)
{
    internal static MachineKey Checked(string name, string instanceId)
    {
        ChrixApi.Require(ChrixApi.Name(name) && ChrixApi.Hex(instanceId, 32), "bindingInvalid", "Invalid Chrix machine identity.");
        return new(name, instanceId);
    }

    internal Dictionary<string, object> Args(params (string Key, object Value)[] fields)
    {
        Dictionary<string, object> result = new(StringComparer.Ordinal) { ["name"] = Name, ["expectedId"] = InstanceId };
        foreach (var (key, value) in fields) result.Add(key, value);
        return result;
    }

    internal async Task<MachineState> ReadAsync(MachineClient client, CancellationToken ct)
    {
        var state = MachineState.Parse(await client.CallAsync("machine.get", Args(), ct).ConfigureAwait(false));
        ChrixApi.Require(state.Key == this, "bindingInvalid", "The machine registration changed.");
        ChrixApi.Require(!client.Supports(ChrixApi.MachineRevision) || state.Revision != null,
            "bindingInvalid", "The daemon did not return the negotiated machine revision.");
        return state;
    }
}

internal sealed record ChrixBinding(MachineKey Machine, string GuestRoot)
{
    internal const int Version = 1;
    internal JsonElement Value => ChrixApi.Element(new { version = Version, Machine.Name, Machine.InstanceId, GuestRoot });

    internal static ChrixBinding Read(JsonElement? value)
    {
        if (value is not { } item) throw ChrixApi.Error("bindingInvalid", "Missing Chrix binding.");
        ChrixApi.Shape(item, "version", "name", "instanceId", "guestRoot");
        var root = ChrixApi.Text(item, "guestRoot");
        ChrixApi.Require(ChrixApi.Number(item, "version") == Version && ChrixApi.GuestPath(root), "bindingInvalid", "Invalid Chrix binding version or guest root.");
        return new(MachineKey.Checked(ChrixApi.Text(item, "name"), ChrixApi.Text(item, "instanceId")), root);
    }
}

internal sealed record MachineState(MachineKey Key, string Arch, string Image, int Cpus, int RamMiB, bool Live, string State, string? Revision = null)
{
    internal static MachineState Parse(JsonElement e)
    {
        string? revision = null;
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("revision", out _))
        {
            ChrixApi.Shape(e, "name", "instanceId", "arch", "image", "cpus", "ramMiB", "live", "state", "revision");
            revision = ChrixApi.Text(e, "revision");
            ChrixApi.Require(ChrixApi.IsMachineRevision(revision), "bindingInvalid", "Invalid machine revision.");
        }
        else ChrixApi.Shape(e, "name", "instanceId", "arch", "image", "cpus", "ramMiB", "live", "state");
        var key = MachineKey.Checked(ChrixApi.Text(e, "name"), ChrixApi.Text(e, "instanceId"));
        var arch = ChrixApi.Text(e, "arch");
        var image = ChrixApi.Text(e, "image");
        var cpus = ChrixApi.Number(e, "cpus");
        var ram = ChrixApi.Number(e, "ramMiB");
        var state = ChrixApi.Text(e, "state");
        ChrixApi.Require(arch is "amd64" or "arm64" && ChrixApi.CatalogImage(image) &&
            cpus is >= 1 and <= 8 && ram is >= 48 and <= 8192 && state is "stopped" or "starting" or "running" or "paused" or "stopping" or "failed",
            "bindingInvalid", "Invalid or unsupported machine receipt.");
        return new(key, arch, image, cpus, ram, ChrixApi.Bool(e, "live"), state, revision);
    }

    internal Dictionary<string, JsonElement> Configuration() => new(StringComparer.Ordinal)
    {
        ["chrix.machine.arch"] = ChrixApi.Element(Arch), ["chrix.machine.image"] = ChrixApi.Element(Image),
        ["chrix.machine.cpus"] = ChrixApi.Element(Cpus), ["chrix.machine.ramMiB"] = ChrixApi.Element(RamMiB),
        ["chrix.machine.live"] = ChrixApi.Element(Live),
    };

    internal bool Matches(MachineState other) => (Arch, Image, Cpus, RamMiB, Live) == (other.Arch, other.Image, other.Cpus, other.RamMiB, other.Live);
}
