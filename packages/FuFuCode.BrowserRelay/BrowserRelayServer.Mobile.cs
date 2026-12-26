using FuFuCode.Core;
using Fumo.Protocols;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace FuFuCode.BrowserRelay;

public sealed record MobilePeerInfo(string DeviceId, string PhoneHostId, string[] Capabilities);

public sealed partial class BrowserRelayServer
{
    private const string MobileProtocol = MobilePeerWire.Protocol;
    private readonly ConcurrentDictionary<string, MobileRelayConnection> _phones = new(StringComparer.Ordinal);
    public string HostId => _devices.HostId;
    public Func<object[]>? MobileTeamOverview { get; init; }
    public Func<string, Guid, string?, bool, Task>? MobileSubscriptionChanged { get; init; }
    public Func<string, Task>? MobileDeviceRevoked { get; init; }

    public MobilePeerInfo[] GetMobilePeers() => _phones.Values.Select(peer => peer.SnapshotPeer())
        .OfType<MobilePeerInfo>().OrderBy(peer => peer.DeviceId, StringComparer.Ordinal).ToArray();

    public async Task<JsonElement> CallMobilePeerAsync(string deviceId, string phoneHostId, string method,
        object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_phones.TryGetValue(deviceId, out var connection)) throw new IOException("unavailable");
        // Capture this connection once. A replacement must never inherit an outstanding command.
        return await connection.CallPeerAsync(phoneHostId, method, parameters, ct).ConfigureAwait(false);
    }

    internal bool IsCurrentMobile(string deviceId, MobileRelayConnection connection) =>
        _phones.TryGetValue(deviceId, out var current) && ReferenceEquals(current, connection);

    private void RevokeMobileDevice(string id)
    {
        if (_phones.TryRemove(id, out var connection)) connection.Close();
        // A suspended device can still own a team hook during the reconnect window.
        if (MobileDeviceRevoked is { } release) _ = ReleaseAsync(release, id);
        static async Task ReleaseAsync(Func<string, Task> release, string id)
        {
            try { await release(id).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
        }
    }

    private async Task HandleMobileAsync(NetworkStream stream, HttpReq request, CancellationToken shutdown)
    {
        var headers = request.Headers;
        Task Reject(int status, string code) => WriteJsonAsync(stream, status, Error(code), null, shutdown);
        // Native clients never send Origin or cookies. Do not inherit browser CORS or query-token fallbacks.
        if (headers.ContainsKey("origin") || headers.ContainsKey("cookie"))
        { await Reject(403, "forbidden"); return; }
        if (request.Path == "/api/mobile/pair")
        {
            if (request.Method != "POST" || IsWebSocketUpgrade(request)) { await Reject(405, "invalid_request"); return; }
            BrowserRelayDeviceStore.PairOutcome outcome;
            try
            {
                outcome = _devices.TryPairMobile(ReadString(request.Body, "code"), ReadString(request.Body, "label"),
                    headers.GetValueOrDefault("user-agent"));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { await Reject(500, "device_store_unavailable"); return; }
            if (outcome.Kind == BrowserRelayDeviceStore.PairOutcomeKind.LockedOut) { await Reject(429, "rate_limited"); return; }
            if (outcome.Kind != BrowserRelayDeviceStore.PairOutcomeKind.Success) { await Reject(401, "invalid_code"); return; }
            var body = JsonSerializer.Serialize(new
            {
                ok = true, hostId = HostId, deviceId = outcome.DeviceId, token = outcome.Token, scopes = outcome.Scopes
            });
            await WriteJsonAsync(stream, 200, body, null, shutdown).ConfigureAwait(false);
            return;
        }
        if (!headers.TryGetValue("authorization", out var auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || !_devices.AuthorizeMobile(auth[7..], out var device) || device is null || device.Scopes is not { } scopes)
        { await Reject(401, "unauthorized"); return; }
        if (request.Method != "GET" || !IsWebSocketUpgrade(request) || request.Body.Length != 0
            || headers.GetValueOrDefault("sec-websocket-version") != "13"
            || headers.GetValueOrDefault("sec-websocket-protocol") != MobileProtocol
            || !headers.TryGetValue("connection", out var connectionHeader)
            || !connectionHeader.Split(',', StringSplitOptions.TrimEntries).Contains("Upgrade", StringComparer.OrdinalIgnoreCase)
            || !headers.TryGetValue("sec-websocket-key", out var key) || key.Length != 24
            || !Convert.TryFromBase64String(key, new byte[16], out var keySize) || keySize != 16)
        { await Reject(400, "invalid_upgrade"); return; }

        await AcceptWebSocketUpgradeAsync(stream, key, MobileProtocol, shutdown).ConfigureAwait(false);
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true, SubProtocol = MobileProtocol,
            KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(15)
        });
        var id = device.DeviceId;
        var peer = new MobileRelayConnection(this, socket, id, scopes, shutdown);
        // Swap by instance so a late disconnect can never remove its replacement.
        while (!_phones.TryAdd(id, peer))
        {
            if (_phones.TryGetValue(id, out var old) && _phones.TryUpdate(id, peer, old))
            {
                old.Close();
                break;
            }
        }
        try
        {
            if (!_devices.AuthorizeMobile(auth[7..], out var current) || current?.DeviceId != id) peer.Close();
            await peer.RunAsync().ConfigureAwait(false);
        }
        finally { _phones.TryRemove(new(id, peer)); }
    }
}
