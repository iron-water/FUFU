using Fumo.Kernel;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Backend;

/// <summary>Trusted installed-manifest metadata only; no live values, grant payloads or session identity.</summary>
public sealed record ExtensionPermissionKey(
    [property: JsonRequired] string Key,
    [property: JsonRequired] string Title,
    [property: JsonRequired] JsonElement Schema,
    [property: JsonRequired] JsonElement DefaultValue,
    [property: JsonRequired] string BoundMode,
    [property: JsonRequired] string Feature,
    [property: JsonRequired] IReadOnlyList<string> ValueScopes,
    string? Description = null,
    bool ModelExposed = true,
    bool PromptVisible = false,
    EntryUiBinding? Ui = null);

/// <summary>The one data-root-scoped extension key resolver. Registers metadata from trusted package
/// manifests, never a project or tool request. The private index outlives activation and uninstall.
/// Values are not written here: global/project decisions remain in PermissionLockStore, and runtime
/// data must be read/applied under the responsible extension's service lease.</summary>
public sealed class ExtensionPermissionKeys : IEntrySource
{
    private const int Version = 1;
    private const int MaxIndexBytes = 4 * 1024 * 1024;
    private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Index([property: JsonRequired] int Version,
        [property: JsonRequired] Dictionary<string, ExtensionPermissionKey[]> Owners);
    private readonly record struct Stamp(bool Exists, long Length, long Ticks);
    private readonly string _path;
    private readonly Lock _gate = new();
    private Stamp? _stamp;
    private Dictionary<string, RegistryEntry> _entries = new(KeyComparer);
    private Dictionary<string, ExtensionPermissionKey[]> _owners = new(KeyComparer);
    private long _generation;
    private string? _error;

    public ExtensionPermissionKeys(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _path = Path.Combine(Path.GetFullPath(dataRoot), "extension-permission-keys.json");
    }

    public string Prefix => "";

    /// <summary>Called by the host with an installed catalog package before any handler can publish.
    /// The same declaration is idempotent. An issued key's spelling and semantics cannot be rebound,
    /// including after uninstall. No running extension or user project may register itself here.</summary>
    public void Register(ExtensionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.PermissionKeys.Count == 0) return;
        var declarations = Validate(manifest.Id, manifest.PermissionKeys);
        PermissionLockStore.WithFileMutex(_path, () =>
        {
            lock (_gate)
            {
                Refresh(force: true);
                if (_error is not null) throw new InvalidDataException("Cannot update extension key index: " + _error);
                var merged = new Dictionary<string, ExtensionPermissionKey[]>(_owners, KeyComparer);
                var keys = new Dictionary<string, ExtensionPermissionKey>(KeyComparer);
                if (merged.TryGetValue(manifest.Id, out var existing))
                    foreach (var old in existing) keys.Add(old.Key, old);
                var changed = false;
                foreach (var key in declarations)
                {
                    if (keys.TryGetValue(key.Key, out var old))
                    {
                        if (!SameDefinition(old, key))
                            throw new InvalidDataException($"Cannot redefine issued extension permission key '{key.Key}'. Use a new key for a new schema.");
                        continue;
                    }
                    if (_entries.ContainsKey(key.Key)) throw new InvalidDataException($"Duplicate extension permission key '{key.Key}'.");
                    keys.Add(key.Key, key);
                    changed = true;
                }
                if (!changed) return;
                merged[manifest.Id] = keys.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                var entries = BuildEntries(merged);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Index(Version, merged), Json);
                if (bytes.Length > MaxIndexBytes) throw new InvalidDataException("Extension permission metadata index is full.");
                PlatformFs.EnsurePrivateDirectory(Path.GetDirectoryName(_path)!);
                PlatformFs.WritePrivateBytesAtomic(_path, bytes);
                _owners = merged;
                _entries = entries;
                _stamp = GetStamp();
                _generation++;
            }
        });
    }

    public RegistryEntry? TryResolve(string canonicalKey)
    {
        lock (_gate)
        {
            Refresh();
            return _entries.GetValueOrDefault(canonicalKey);
        }
    }

    public IEnumerable<RegistryEntry> List()
    {
        lock (_gate)
        {
            Refresh();
            return _entries.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        }
    }

    internal long Generation
    {
        get { lock (_gate) { Refresh(); return _generation; } }
    }

    internal static IReadOnlyList<ExtensionPermissionKey> ParseManifest(string extensionId, JsonElement root)
    {
        var fields = root.EnumerateObject().Where(p => p.NameEquals("permissionKeys")).ToArray();
        if (fields.Length == 0) return [];
        if (fields.Length != 1 || fields[0].Value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Manifest permissionKeys must be a single array.");
        try
        {
            var array = fields[0].Value;
            if (array.GetArrayLength() > 128 || !UniqueMembers(array, 0))
                throw new ArgumentException("Too many extension keys, or duplicate metadata fields.");
            return Array.AsReadOnly(Validate(extensionId, array.Deserialize<ExtensionPermissionKey[]>(Json) ?? []));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid manifest permissionKeys: " + e.Message, e);
        }
    }

    private static bool UniqueMembers(JsonElement value, int depth)
    {
        if (depth > 32) return false;
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(v => UniqueMembers(v, depth + 1));
        if (value.ValueKind != JsonValueKind.Object) return true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => seen.Add(p.Name) && UniqueMembers(p.Value, depth + 1));
    }

    private static ExtensionPermissionKey[] Validate(string id, IReadOnlyList<ExtensionPermissionKey> keys)
    {
        if (keys.Count == 0) return [];
        if (!Token(id, 40) || id != id.ToLowerInvariant() || id is "ext" or "ui" ||
            CapabilityRegistry.StaticEntries.Any(e => e.Key.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase) ||
                e.Aliases.Any(a => a.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException($"Extension permission namespace '{id}' is invalid or reserved.");
        if (keys.Count > 128) throw new ArgumentException("Too many permission keys in this namespace.");
        var seen = new HashSet<string>(KeyComparer);
        var result = new List<ExtensionPermissionKey>(keys.Count);
        foreach (var key in keys)
        {
            if (key is null || key.Key is null || key.Key.Length > 160 || !key.Key.StartsWith(id + ".", StringComparison.Ordinal) ||
                !key.Key.Split('.').All(part => Token(part, 48)) || !seen.Add(key.Key) ||
                key.Key.EndsWith(".locked", StringComparison.OrdinalIgnoreCase) || key.Key.EndsWith(".bound", StringComparison.OrdinalIgnoreCase) ||
                CapabilityRegistry.TryResolve(key.Key, out _))
                throw new ArgumentException("Duplicate, reserved or non-canonical extension permission key.");
            if (string.IsNullOrWhiteSpace(key.Title) || key.Title.Length > 160 || key.Description is { Length: > 1024 } ||
                !Token(key.Feature, 64) || key.ValueScopes is not { Count: > 0 and <= 16 } ||
                key.ValueScopes.Any(s => !Token(s, 64)) || key.ValueScopes.Distinct(StringComparer.Ordinal).Count() != key.ValueScopes.Count)
                throw new ArgumentException($"Invalid metadata for extension permission '{key.Key}'.");
            ExtensionPermissionRules.ValidateDeclaration(key);
            result.Add(key with
            {
                Schema = key.Schema.Clone(), DefaultValue = key.DefaultValue.Clone(),
                ValueScopes = Array.AsReadOnly(key.ValueScopes.ToArray()),
                Ui = key.Ui is { ChoiceItems: { } choices } ui ? ui with { ChoiceItems = Array.AsReadOnly(choices.ToArray()) } : key.Ui,
            });
        }
        return [.. result];
    }

    private static bool Token(string? text, int max) => text is { Length: > 0 } && text.Length <= max &&
        char.IsAsciiLetter(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool SameDefinition(ExtensionPermissionKey a, ExtensionPermissionKey b) =>
        a.Key == b.Key && a.BoundMode == b.BoundMode && a.Feature == b.Feature &&
        a.ModelExposed == b.ModelExposed && a.PromptVisible == b.PromptVisible &&
        a.ValueScopes.ToHashSet(StringComparer.Ordinal).SetEquals(b.ValueScopes) &&
        ExtensionPermissionRules.Equal(a.Schema, b.Schema) && ExtensionPermissionRules.Equal(a.DefaultValue, b.DefaultValue);

    private static Dictionary<string, RegistryEntry> BuildEntries(Dictionary<string, ExtensionPermissionKey[]> owners)
    {
        var entries = new Dictionary<string, RegistryEntry>(KeyComparer);
        var seenOwners = new HashSet<string>(KeyComparer);
        foreach (var (id, keys) in owners)
        {
            if (!seenOwners.Add(id) || keys is null || keys.Length == 0)
                throw new InvalidDataException("Invalid extension permission index owner.");
            foreach (var key in Validate(id, keys))
            {
                var entry = new RegistryEntry(key.Key, [], EntryKind.Setting, id, key.Title, key.Description,
                    "extension:" + id, key.Schema, key.DefaultValue, CapabilityRegistry.StoreExtensionPermission,
                    ApplyMode.Live, key.ModelExposed, key.PromptVisible, Lockable: true, Advisory: PolicyAdvisory.AskHuman, Ui: key.Ui)
                { ExtensionPermission = key, Ref = id };
                if (!entries.TryAdd(entry.Key, entry)) throw new InvalidDataException("Duplicate extension permission index key.");
            }
        }
        return entries;
    }

    private void Refresh(bool force = false)
    {
        try
        {
            var stamp = GetStamp();
            if (!force && stamp == _stamp) return;
            var previous = _stamp;
            _stamp = stamp;
            if (!stamp.Exists)
            {
                // Missing on first startup is normal. Disappearance after loading cannot be used
                // to forget ownership and reassign an already-issued key in this process.
                if (_owners.Count != 0) throw new InvalidDataException("Extension permission index disappeared.");
                _error = null;
                return;
            }
            if (stamp.Length is <= 0 or > MaxIndexBytes) throw new InvalidDataException("Invalid extension permission index size.");
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxIndexBytes) throw new InvalidDataException("Invalid extension permission index size.");
            using var document = JsonDocument.Parse(stream);
            if (!UniqueMembers(document.RootElement, 0)) throw new InvalidDataException("Invalid extension permission index members.");
            var data = document.RootElement.Deserialize<Index>(Json);
            if (data is not { Version: Version, Owners: not null }) throw new InvalidDataException("Unrecognized extension permission index.");
            var loaded = BuildEntries(data.Owners);
            if (_owners.Any(pair => pair.Value.Any(key => !loaded.TryGetValue(key.Key, out var current) ||
                current.ExtensionPermission is not { } definition || !SameDefinition(key, definition))))
                throw new InvalidDataException("Issued extension permission metadata changed or disappeared.");
            _owners = data.Owners;
            _entries = loaded;
            if (previous != stamp || _error is not null) _generation++;
            _error = null;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (_error is null) _generation++;
            _error = e.Message;
            _entries = new(KeyComparer);
        }
    }

    private Stamp GetStamp()
    {
        try
        {
            var attributes = File.GetAttributes(_path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Extension permission index is not a regular file.");
            var info = new FileInfo(_path);
            return new(true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }
}
