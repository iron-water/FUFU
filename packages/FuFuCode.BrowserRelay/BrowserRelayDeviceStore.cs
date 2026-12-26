using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using Fumo.Kernel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fumo.Protocols;

namespace FuFuCode.BrowserRelay;

/// <summary>扩展与手机共用一次性配对码及限速。持久凭据只存摘要，旧 PIN 由服务端限定在回环。</summary>
public sealed class BrowserRelayDeviceStore
{
    private const int MaxFailedAttempts = 5;
    private const string MobilePrefix = "fcm1_";
    private static readonly string[] DefaultScopes =
        [MobilePeerWire.Scopes.Read, MobilePeerWire.Scopes.Control, MobilePeerWire.Scopes.Approve, MobilePeerWire.Scopes.Teams];
    private static readonly TimeSpan PairingCodeTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record ActiveCode(string Code, DateTimeOffset ExpiresUtc, bool AllowBrowser, string[]? MobileScopes);

    // A v1 reader ignores MobileDevices. A mobile digest must never appear in the old Devices array.
    private sealed record PersistedLedger(int Version, List<BrowserRelayDeviceRecord> Devices,
        List<BrowserRelayDeviceRecord>? MobileDevices = null);

    private readonly Lock _gate = new();
    private readonly string _lockPath;
    private ActiveCode? _activeCode;
    private int _failedAttempts;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;
    private string _legacyPin = string.Empty;
    private string _legacyToken = string.Empty;

    public BrowserRelayDeviceStore(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var dir = Path.Combine(layout.Root, "browser-relay");
        PlatformFs.EnsurePrivateDirectory(dir);
        LedgerPath = Path.Combine(dir, "devices.json");
        _lockPath = Path.Combine(dir, "devices.lock");
        using var lease = AcquireLedger();
        var identityPath = Path.Combine(dir, "host-id");
        try
        {
            var text = File.ReadAllText(identityPath, Encoding.UTF8);
            if (text.Length != 32 || !Guid.TryParseExact(text, "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("宿主标识损坏，已停止配对。");
            HostId = id.ToString("N");
        }
        catch (FileNotFoundException)
        {
            HostId = Guid.NewGuid().ToString("N");
            PlatformFs.WritePrivateTextAtomic(identityPath, HostId);
        }
    }

    public string LedgerPath { get; }
    public string HostId { get; }
    public event Action<string>? DeviceRevoked;

    public void ConfigureLegacyCredentials(string? pin, string? token)
    {
        lock (_gate)
        {
            _legacyPin = IsCode(pin, 4) ? pin! : string.Empty;
            var value = token?.Trim() ?? string.Empty;
            _legacyToken = IsMobileToken(value) ? string.Empty : value;
        }
    }

    public string LegacyPin
    {
        get { lock (_gate) return _legacyPin; }
    }

    /// <summary>宿主通用配对码，手机默认不含导出权限。</summary>
    public (string Code, DateTimeOffset ExpiresUtc) GeneratePairingCode(TimeSpan? ttl = null) =>
        IssueCode(ttl ?? PairingCodeTtl, allowBrowser: true, DefaultScopes);

    /// <summary>扩展自身申请的配对码不能用于签发手机凭据。</summary>
    public (string Code, DateTimeOffset ExpiresUtc) GenerateBrowserPairingCode() =>
        IssueCode(PairingCodeTtl, allowBrowser: true, null);

    /// <summary>本机宿主签发的通用码，扩展和手机只能由一方兑换，手机权限在签发时固定。</summary>
    public (string Code, DateTimeOffset ExpiresUtc) GenerateHostPairingCode(string[] mobileScopes) =>
        IssueCode(PairingCodeTtl, allowBrowser: true, SnapshotScopes(mobileScopes));

    public string GenerateMobilePairingCode(string[] scopes) =>
        IssueCode(PairingCodeTtl, allowBrowser: false, SnapshotScopes(scopes)).Code;

    private static string[] SnapshotScopes(string[] scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var selected = new List<string>(MobilePeerWire.AllowedScopes.Count) { MobilePeerWire.Scopes.Read };
        foreach (var scope in scopes)
        {
            if (!IsScope(scope)) throw new ArgumentException("不支持的手机权限。", nameof(scopes));
            if (!selected.Contains(scope, StringComparer.Ordinal)) selected.Add(scope);
        }
        return selected.ToArray();
    }

    private (string Code, DateTimeOffset ExpiresUtc) IssueCode(TimeSpan ttl, bool allowBrowser, string[]? mobileScopes)
    {
        lock (_gate)
        {
            string code;
            do { code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture); }
            while (code == _activeCode?.Code);
            var expires = DateTimeOffset.UtcNow + ttl;
            _activeCode = new(code, expires, allowBrowser, mobileScopes);
            _failedAttempts = 0;
            _lockedUntil = DateTimeOffset.MinValue;
            return (code, expires);
        }
    }

    public enum PairOutcomeKind { Success, LockedOut, InvalidCode }

    public sealed record PairOutcome(PairOutcomeKind Kind, string? Token, string? DeviceId, string? Error)
    {
        public string[]? Scopes { get; init; }
        public override string ToString() => $"PairOutcome {{ Kind = {Kind}, DeviceId = {DeviceId} }}";
    }

    public PairOutcome TryPair(string? rawCode, string? label, string? userAgent, bool allowLegacy = true) =>
        Pair(rawCode, label, userAgent, mobile: false, allowLegacy);

    public PairOutcome TryPairMobile(string? rawCode, string? label, string? userAgent) =>
        Pair(rawCode, label, userAgent, mobile: true, allowLegacy: false);

    private PairOutcome Pair(string? rawCode, string? label, string? userAgent, bool mobile, bool allowLegacy)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _lockedUntil) return LockedOut();
            if (_activeCode is { } current && now < current.ExpiresUtc &&
                (mobile ? current.MobileScopes is not null : current.AllowBrowser) &&
                IsCode(rawCode, 6) && FixedEquals(rawCode!, current.Code))
            {
                // Consume the code before I/O. A failed write cannot issue a credential or enable replay.
                _activeCode = null;
                using var lease = AcquireLedger();
                var devices = ReadLedger();
                var token = (mobile ? MobilePrefix : string.Empty) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                string deviceId;
                do { deviceId = Guid.NewGuid().ToString("N")[..12]; }
                while (devices.Any(d => d.DeviceId == deviceId));
                var record = new BrowserRelayDeviceRecord(deviceId,
                    CleanMetadata(label, 100, current.Code) ?? (mobile ? "Mobile" : "Browser Extension"),
                    CleanMetadata(userAgent, 200, current.Code), HashToken(token), now, now)
                {
                    DeviceType = mobile ? "mobile" : "browser",
                    Scopes = mobile ? current.MobileScopes : null,
                };
                devices.Add(record);
                SaveLedger(devices);
                _failedAttempts = 0;
                return new(PairOutcomeKind.Success, token, deviceId, null) { Scopes = record.Scopes?.ToArray() };
            }

            if (allowLegacy && IsCode(rawCode, 4) && _legacyToken.Length > 0 && FixedEquals(rawCode!, _legacyPin))
                return new(PairOutcomeKind.Success, _legacyToken, "legacy-local", null);

            if (++_failedAttempts >= MaxFailedAttempts)
            {
                _lockedUntil = now + LockoutDuration;
                _failedAttempts = 0;
                return LockedOut();
            }
            return new(PairOutcomeKind.InvalidCode, null, null, "配对码或 PIN 不正确或已过期。");
        }

        static PairOutcome LockedOut() => new(PairOutcomeKind.LockedOut, null, null, "配对尝试过多，请稍后再试。");
    }

    public bool AuthorizeToken(string? bearerToken, out string? deviceId, bool allowLegacy = true)
    {
        deviceId = null;
        var token = bearerToken?.Trim();
        if (string.IsNullOrEmpty(token) || IsMobileToken(token)) return false;
        lock (_gate)
        {
            if (_legacyToken.Length > 0 && FixedEquals(token, _legacyToken))
            {
                if (!allowLegacy) return false;
                deviceId = "legacy-local";
                return true;
            }
        }
        var record = FindDevice(token, "browser");
        deviceId = record?.DeviceId;
        return record is not null;
    }

    public bool AuthorizeMobile(string? bearerToken, out BrowserRelayDeviceRecord? device)
    {
        device = null;
        if (bearerToken is null || bearerToken.Length != MobilePrefix.Length + 64 || !IsMobileToken(bearerToken))
            return false;
        device = FindDevice(bearerToken, "mobile")?.Redacted();
        return device is not null;
    }

    private BrowserRelayDeviceRecord? FindDevice(string token, string type)
    {
        var hash = HashToken(token);
        try
        {
            using var lease = AcquireLedger();
            var devices = ReadLedger();
            var index = devices.FindIndex(d => d.DeviceType == type && FixedEquals(hash, d.TokenSha256));
            if (index < 0) return null;
            var now = DateTimeOffset.UtcNow;
            if (now - devices[index].LastSeenUtc > TimeSpan.FromMinutes(1))
            {
                devices[index] = devices[index] with { LastSeenUtc = now };
                SaveLedger(devices);
            }
            return devices[index];
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<BrowserRelayDeviceRecord> ListDevices()
    {
        using var lease = AcquireLedger();
        return ReadLedger().Select(d => d.Redacted()).ToArray();
    }

    public bool RevokeDevice(string deviceId) => Revoke(d => d.DeviceId == deviceId) != 0;

    public int RevokeAll() => Revoke(static _ => true);

    private int Revoke(Predicate<BrowserRelayDeviceRecord> matches)
    {
        List<BrowserRelayDeviceRecord> removed;
        using (var lease = AcquireLedger())
        {
            var devices = ReadLedger();
            removed = devices.FindAll(matches);
            if (removed.Count == 0) return 0;
            devices.RemoveAll(matches);
            SaveLedger(devices);
        }
        // A socket close may re-enter this store. A broken observer must not skip other revocations.
        var handlers = DeviceRevoked?.GetInvocationList();
        if (handlers is not null)
            foreach (var device in removed)
                foreach (Action<string> handler in handlers)
                    try { handler(device.DeviceId); } catch (Exception) { }
        return removed.Count;
    }

    // Keep the lease separate from the atomically replaced ledger. Every transaction reads the
    // committed file so another CLI/daemon instance cannot resurrect a revoked credential.
    private FileStream AcquireLedger()
    {
        var start = Environment.TickCount64;
        while (true)
        {
            try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Environment.TickCount64 - start < 2000) { Thread.Sleep(5); }
        }
    }

    private List<BrowserRelayDeviceRecord> ReadLedger()
    {
        PersistedLedger? ledger;
        try { ledger = JsonSerializer.Deserialize<PersistedLedger>(File.ReadAllText(LedgerPath, Encoding.UTF8), JsonOptions); }
        catch (FileNotFoundException) { return []; }
        catch (JsonException) { throw InvalidLedger(); }
        if (ledger?.Devices is null || ledger.Version is not (1 or 2) ||
            (ledger.Version == 2) != (ledger.MobileDevices is not null)) throw InvalidLedger();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new List<BrowserRelayDeviceRecord>();
        Add(ledger.Devices, "browser");
        if (ledger.MobileDevices is not null) Add(ledger.MobileDevices, "mobile");
        return all;

        void Add(List<BrowserRelayDeviceRecord> records, string type)
        {
            foreach (var d in records)
            {
                if (d is null || d.DeviceType != type || string.IsNullOrWhiteSpace(d.DeviceId) ||
                    d.DeviceId == "legacy-local" || !ids.Add(d.DeviceId) || d.TokenSha256 is not { Length: 64 } ||
                    !d.TokenSha256.All(char.IsAsciiHexDigit) || !hashes.Add(d.TokenSha256)) throw InvalidLedger();
                if (type == "browser" ? d.Scopes is not null : !ValidMobileScopes(d.Scopes)) throw InvalidLedger();
                all.Add(d);
            }
        }

        static InvalidDataException InvalidLedger() => new("配对账本损坏或版本不支持。");
    }

    private void SaveLedger(List<BrowserRelayDeviceRecord> devices)
    {
        var ledger = new PersistedLedger(2, devices.FindAll(d => d.DeviceType == "browser"),
            devices.FindAll(d => d.DeviceType == "mobile"));
        PlatformFs.WritePrivateTextAtomic(LedgerPath, JsonSerializer.Serialize(ledger, JsonOptions));
    }

    private static bool IsMobileToken(string token) => token.StartsWith(MobilePrefix, StringComparison.Ordinal);
    private static bool IsScope(string? scope) => scope is not null && MobilePeerWire.AllowedScopes.Contains(scope);
    private static bool ValidMobileScopes(string[]? scopes) => scopes is { Length: > 0 } &&
        scopes.Length <= MobilePeerWire.AllowedScopes.Count &&
        scopes.Contains(MobilePeerWire.Scopes.Read, StringComparer.Ordinal) && scopes.All(IsScope) &&
        scopes.Distinct(StringComparer.Ordinal).Count() == scopes.Length;

    private string? CleanMetadata(string? value, int limit, string code)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Contains(code, StringComparison.Ordinal) || text.Contains(MobilePrefix, StringComparison.Ordinal) ||
            (_legacyToken.Length > 0 && text.Contains(_legacyToken, StringComparison.Ordinal)) ||
            (_legacyPin.Length > 0 && text.Contains(_legacyPin, StringComparison.Ordinal)) ||
            text.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) || text.Any(char.IsControl)) return null;
        // Extension tokens and token digests are both 64 hex characters.
        var hexRun = 0;
        foreach (var ch in text)
        {
            hexRun = char.IsAsciiHexDigit(ch) ? hexRun + 1 : 0;
            if (hexRun == 64) return null;
        }
        if (text.Length <= limit) return text;
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
    }

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static bool IsCode(string? value, int length) => value?.Length == length && value.All(char.IsAsciiDigit);
    private static bool FixedEquals(string left, string right) => left.Length == right.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
