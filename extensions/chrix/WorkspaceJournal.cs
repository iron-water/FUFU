// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Extensions.Chrix;

internal sealed record OwnedView(string View, string Pipe, string Name, string GuestRoot, string WitnessId,
    string Phase, string? InstanceId = null, ProjectionStamp? Projection = null)
{
    // Internal computed values are not serialized (the planned record has no instance yet).
    internal string Witness => ".fumo-chrix-" + WitnessId;
    internal ChrixBinding Binding => new(MachineKey.Checked(Name, InstanceId ?? ""), GuestRoot);
}

internal sealed record BranchSource(ChrixBinding Binding, string Mode, OwnedView? Owned = null);

/// <summary>Private host lifecycle journal, not a grant/lock store. It survives unload. Before
/// either irreversible call journal intent, and only acquire ownership from a checked receipt.</summary>
internal sealed class WorkspaceJournal(string dataDirectory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly string directory = Path.GetFullPath(dataDirectory);
    private string Root => Path.Join(directory, "workspaces-v1");
    private static string ViewId(string view)
    {
        var id = Path.GetFileName(CloudProjection.HostPath(view));
        ChrixApi.Require(id.Length == 10 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "bindingInvalid", "Invalid managed view ID.");
        return id;
    }
    private string RecordPath(string view) => Path.Join(Root, ViewId(view) + ".json");

    private static JsonDocument Read(string path, int limit)
    {
        using var pins = new CloudProjection.Pins();
        pins.Root(Path.GetDirectoryName(path)!, cloud: false);
        pins.Pin(path, directory: false, cloud: false);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ChrixApi.Require(file.Length is > 0 && file.Length <= limit, "bindingInvalid", "Invalid Chrix ownership record size.");
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
    }

    internal BranchSource SelectSource(WorkspaceBuild build)
    {
        string project = CloudProjection.HostPath(build.Request.ProjectPath);
        string repository = CloudProjection.HostPath(build.Request.Repository);
        var workspaces = new WorkspaceService(build.Pool.DataRoot);
        if (workspaces.ReadOwningIdentity(repository) is { } identity)
        {
            var view = CloudProjection.HostPath(identity.ViewRoot);
            _ = CloudProjection.RelativeParts(view, repository);
            var source = workspaces.Lookup(view);
            ChrixApi.Require(source is { Ready: true, Retired: false, Provider: ChrixApi.Id, ExecutionProviderId: ChrixApi.Id },
                "bindingInvalid", "A managed Chrix source must already have an exact live binding.");
            var binding = ChrixBinding.Read(source!.ExecutionBinding);
            var owned = Require(view, binding);
            using var pins = new CloudProjection.Pins();
            _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection);
            // A running workspace is never stopped as a side effect to make a cold source.
            return new(binding, "adaptive", owned);
        }
        // The template is chosen by the operator in the HOST data directory, never by repo/UI
        // settings, tool arguments, inventory selection or a lookup that adopts the current name.
        var file = Path.Join(directory, "sources.json");
        ChrixApi.Require(File.Exists(file), "workspaceNotReady", "No operator-pinned Chrix template for this project.");
        using var doc = Read(file, 64 * 1024);
        ChrixApi.Shape(doc.RootElement, "version", "sources");
        ChrixApi.Require(ChrixApi.Number(doc.RootElement, "version") == 1, "bindingInvalid", "Unsupported Chrix template table version.");
        BranchSource? selected = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ChrixApi.List(doc.RootElement, "sources", 128))
        {
            ChrixApi.Shape(item, "projectPath", "binding", "mode");
            var declared = CloudProjection.HostPath(ChrixApi.Text(item, "projectPath"));
            var binding = ChrixBinding.Read(ChrixApi.Get(item, "binding"));
            var mode = ChrixApi.Text(item, "mode");
            ChrixApi.Require(seen.Add(declared) && mode is "adaptive" or "cold" or "live", "bindingInvalid", "Duplicate or invalid Chrix template entry.");
            if (declared == project) selected = new(binding, mode);
        }
        return selected ?? throw ChrixApi.Error("workspaceNotReady", "No operator-pinned Chrix template for this project.");
    }

    internal void Begin(OwnedView entry)
    {
        string path = RecordPath(entry.View);
        PlatformFs.EnsurePrivateDirectory(Root);
        using var pins = new CloudProjection.Pins();
        pins.Root(Root, cloud: false);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        file.Write(JsonSerializer.SerializeToUtf8Bytes(entry, Json));
        file.Flush(flushToDisk: true);
    }

    private OwnedView Load(string view)
    {
        using var doc = Read(RecordPath(view), 24 * 1024);
        var raw = doc.RootElement;
        ChrixApi.Shape(raw, "view", "pipe", "name", "guestRoot", "witnessId", "phase", "instanceId", "projection");
        var entry = raw.Deserialize<OwnedView>(Json) ?? throw ChrixApi.Error("bindingInvalid", "Missing Chrix ownership record.");
        ChrixApi.Require(entry.View == CloudProjection.HostPath(view) && ChrixApi.Name(entry.Name) && ChrixApi.GuestPath(entry.GuestRoot) &&
            ChrixApi.Hex(entry.WitnessId, 32) && ChrixApi.PipeName(entry.Pipe), "bindingInvalid", "The Chrix ownership record does not match the view.");
        var phaseValid = entry.Phase switch
        {
            "planned" => entry.InstanceId is null && entry.Projection is null,
            "child" or "mounting" => ChrixApi.Hex(entry.InstanceId, 32) && entry.Projection is null,
            "projected" or "detached" => ChrixApi.Hex(entry.InstanceId, 32) && entry.Projection is
                { Root: { Volume: > 0, Low: > 0, High: 0 }, Witness: { Volume: > 0, Low: > 0, High: 0 } } stamp &&
                stamp.Root.Volume == stamp.Witness.Volume && stamp.Root != stamp.Witness,
            _ => false,
        };
        ChrixApi.Require(phaseValid, "bindingInvalid", "Invalid phase or identity in the Chrix ownership record.");
        if (entry.Projection is not null)
        {
            var stamp = ChrixApi.Get(raw, "projection");
            ChrixApi.Shape(stamp, "root", "witness");
            ChrixApi.Shape(ChrixApi.Get(stamp, "root"), "volume", "low", "high");
            ChrixApi.Shape(ChrixApi.Get(stamp, "witness"), "volume", "low", "high");
        }
        return entry;
    }

    internal void Save(OwnedView prior, OwnedView next)
    {
        using var pins = new CloudProjection.Pins();
        pins.Root(Root, cloud: false);
        bool transition = (prior.Phase, next.Phase) is ("planned", "child") or ("child", "mounting") or
            ("mounting", "projected") or ("projected", "detached");
        ChrixApi.Require(transition && Load(prior.View) == prior && next.View == prior.View && prior.Name == next.Name && prior.Pipe == next.Pipe &&
            prior.GuestRoot == next.GuestRoot && prior.WitnessId == next.WitnessId && (prior.InstanceId is null || prior.InstanceId == next.InstanceId) &&
            (prior.Projection is null || prior.Projection == next.Projection), "bindingInvalid", "The Chrix ownership record changed.");
        PlatformFs.WritePrivateBytesAtomic(RecordPath(prior.View), JsonSerializer.SerializeToUtf8Bytes(next, Json));
    }

    internal OwnedView Require(string view, ChrixBinding binding, bool retiring = false)
    {
        var current = Load(view);
        ChrixApi.Require(current.Binding == binding && (current.Phase == "projected" && current.Projection is not null ||
            retiring && current.Phase == "detached"), "bindingInvalid", "The Chrix projection is not owned or is no longer verified.");
        return current;
    }

    internal void Forget(OwnedView entry)
    {
        using var pins = new CloudProjection.Pins();
        pins.Root(Root, cloud: false);
        ChrixApi.Require(Load(entry.View) == entry, "bindingInvalid", "The Chrix ownership record changed before retiring it.");
        File.Delete(RecordPath(entry.View));
    }
}
