using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fumo.Security;

public sealed class SecurityPolicyStore
{
    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

    private sealed class SharedCache
    {
        public readonly object Gate = new();
        public long InProcessVersion;
        public FileStamp Stamp;
        public SecuritySettings? Settings;
        public string Revision = "unread";
        public bool HasCache;
    }

    private static readonly ConcurrentDictionary<string, SharedCache> Caches = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SharedCache _cache;
    private bool _observedFile;
    public string FilePath { get; }
    public string Revision => Volatile.Read(ref _cache.Revision);

    public SecurityPolicyStore(string dataRoot)
    {
        FilePath = Path.Combine(Path.GetFullPath(dataRoot), "security.json");
        _cache = Caches.GetOrAdd(FilePath, _ => new SharedCache());
        lock (_cache.Gate)
        {
            if (!File.Exists(FilePath))
            {
                var initial = new SecuritySettings().Validate();
                SaveLocked(initial);
            }
            _observedFile = true;
        }
    }

    public SecuritySettings Current
    {
        get { lock (_cache.Gate) return LoadLocked(); }
    }

    public SecuritySettings Update(Func<SecuritySettings, SecuritySettings> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_cache.Gate)
        {
            // A user can repair a malformed file from the settings UI, but tools remain blocked until saved.
            SecuritySettings before;
            try { before = LoadLocked(forceReload: true); }
            catch (SecurityPolicyException) { before = new SecuritySettings(); }
            var next = (update(before) ?? throw new ArgumentException("Policy cannot be null.")).Validate();
            SaveLocked(next);
            return next;
        }
    }

    private SecuritySettings LoadLocked(bool forceReload = false)
    {
        try
        {
            var stamp = ReadStamp(FilePath);
            if (!stamp.Exists && _observedFile) throw new IOException("Policy removed.");
            if (!forceReload && _cache.HasCache && _cache.Settings is { } cached && stamp == _cache.Stamp)
                return cached;

            if (stamp.Length > 1024 * 1024) throw new IOException("Policy too large.");
            var bytes = File.ReadAllBytes(FilePath);
            var settings = JsonSerializer.Deserialize<SecuritySettings>(bytes, Json) ?? throw new JsonException();
            // Older security files kept dispatch ceilings under Subagents. Do not silently grant
            // broader access on upgrade. A mixed file uses the intersection, never last-key-wins.
            using var document = JsonDocument.Parse(bytes);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("Subagents", StringComparison.OrdinalIgnoreCase))
                {
                    var legacy = property.Value.Deserialize<Fumo.Kernel.DispatchPolicy>(Json)?.Validate() ?? throw new JsonException();
                    settings = settings with { Dispatch = settings.Dispatch?.Intersect(legacy) ?? throw new JsonException() };
                }
            settings = settings.Validate();
            var revision = Convert.ToHexString(SHA256.HashData(bytes))[..16];
            _cache.Settings = settings;
            _cache.Stamp = ReadStamp(FilePath);
            _cache.HasCache = true;
            Volatile.Write(ref _cache.Revision, revision);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _cache.HasCache = false;
            _cache.Settings = null;
            Volatile.Write(ref _cache.Revision, "unreadable");
            throw new SecurityPolicyException("安全策略不可读或无效；原生工具已停止。请在安全防护设置中重新保存或重置策略。", ex);
        }
    }

    private void SaveLocked(SecuritySettings value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        PlatformFs.WritePrivateBytesAtomic(FilePath, bytes);
        _cache.InProcessVersion++;
        _cache.Settings = value;
        _cache.Stamp = ReadStamp(FilePath);
        _cache.HasCache = true;
        Volatile.Write(ref _cache.Revision, Convert.ToHexString(SHA256.HashData(bytes))[..16]);
    }

    private static FileStamp ReadStamp(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            var info = new FileInfo(path);
            return new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }
}

public sealed class SecurityPolicyException(string message, Exception? inner = null) : Exception(message, inner);
