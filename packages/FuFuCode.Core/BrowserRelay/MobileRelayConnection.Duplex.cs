using System.Net.WebSockets;
using System.Text.Json;

namespace FuFuCode.Core.BrowserRelay;

internal sealed partial class MobileRelayConnection
{
    // The phone grants these methods independently of the scopes this server issued to the device.
    private static bool IsPeerMethod(string method) => method is "host.overview" or "workspace.list"
        or "session.snapshot" or "session.send" or "session.stop" or "session.events" or "session.asset" or "tool.invoke";

    private sealed class PeerCall(string method)
    {
        internal string Method => method;
        internal readonly TaskCompletionSource<JsonElement> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _peerGate = new();
    private readonly Dictionary<string, PeerCall> _peerCalls = new(StringComparer.Ordinal);
    private MobilePeerInfo? _peer;
    private bool _peerStopped;

    private MobilePeerInfo? ReadPeerOffer(JsonElement args)
    {
        var hasHost = args.TryGetProperty("phoneHostId", out _);
        var hasMethods = args.TryGetProperty("reverseCapabilities", out var methods);
        if (!hasHost && !hasMethods) return null;
        if (!hasHost || !hasMethods || methods.ValueKind != JsonValueKind.Array || methods.GetArrayLength() > 128)
            throw new RpcError("invalid_request");
        var host = Text(args, "phoneHostId", 128);
        if (host == server.HostId || host.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\'))
            throw new RpcError("invalid_request");
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in methods.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 80 } method)
                throw new RpcError("invalid_request");
            if (IsPeerMethod(method)) allowed.Add(method);
        }
        return new(deviceId, host, allowed.ToArray());
    }

    private bool Online => !_peerStopped && !_lifetime.IsCancellationRequested && server.IsCurrentMobile(deviceId, this)
        && socket.State == WebSocketState.Open;

    private void PublishPeer(MobilePeerInfo info)
    {
        lock (_peerGate)
            if (Online && info.Capabilities.Length > 0) _peer = info;
    }

    internal MobilePeerInfo? SnapshotPeer()
    {
        lock (_peerGate)
            return _peer is { } peer && Online ? peer with { Capabilities = [.. peer.Capabilities] } : null;
    }

    internal Task<JsonElement> CallPeerAsync(string phoneHostId, string method, object parameters, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var call = new PeerCall(method);
        lock (_peerGate)
        {
            ct.ThrowIfCancellationRequested();
            if (!Online || _peer is null) throw new IOException("unavailable");
            if (_peer.PhoneHostId != phoneHostId || !_peer.Capabilities.Contains(method, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("forbidden");
            if (_peerCalls.Count >= MaxInFlight) throw new InvalidOperationException("busy");
            _peerCalls.Add(id, call);
        }
        _ = SendPeerCallAsync(id, call, phoneHostId, parameters, ct);
        return call.Reply.Task;
    }

    private async Task SendPeerCallAsync(string id, PeerCall call, string phoneHostId, object parameters, CancellationToken ct)
    {
        // Keep cancelled sends counted until the write (and, if needed, the cancel frame) has drained.
        using var registration = ct.Register(() => call.Reply.TrySetCanceled(ct));
        try
        {
            if (call.Reply.Task.IsCompleted) return;
            var args = JsonSerializer.SerializeToElement(parameters);
            if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any(p =>
                p.Name is "deviceId" or "phoneHostId" or "hostId" or "targetDeviceId" or "targetHostId"))
                throw new RpcError("invalid_request");
            await WriteAsync(new { type = "request", id, deviceId, phoneHostId, method = call.Method, @params = args }, ct)
                .ConfigureAwait(false);
            try { await call.Reply.Task.ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await WriteAsync(new { type = "cancel", id }).ConfigureAwait(false);
            }
            catch (Exception) { /* The caller observes the protocol error or disconnect. */ }
        }
        catch (RpcError ex) { call.Reply.TrySetException(new InvalidOperationException(ex.Message)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { call.Reply.TrySetCanceled(ct); }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            call.Reply.TrySetException(new IOException("disconnected"));
            Close();
        }
        catch (Exception) { call.Reply.TrySetException(new InvalidOperationException("invalid_request")); }
        finally
        {
            lock (_peerGate) _peerCalls.Remove(id);
            call.Finished.TrySetResult();
        }
    }

    private void CompletePeerCall(string id, string type, JsonElement frame)
    {
        lock (_peerGate)
        {
            if (_peer is null || !Online || !_peerCalls.TryGetValue(id, out var call) || call.Reply.Task.IsCompleted) return;
            if (type == "error")
            {
                var error = Text(frame, "error", 64);
                var code = error is "unsupported_method" or "not_negotiated" or "invalid_request" or "not_found"
                    or "conflict" or "cancelled" or "forbidden" or "too_large" or "busy" or "unavailable" ? error : "failed";
                call.Reply.TrySetException(new InvalidOperationException(code));
                return;
            }
            if (!frame.TryGetProperty("result", out var result) || (call.Method == "host.overview" &&
                (result.ValueKind != JsonValueKind.Object || Text(result, "hostId", 128) != _peer.PhoneHostId)))
                throw new RpcError("invalid_request");
            call.Reply.TrySetResult(result);
        }
    }

    private void EndDuplex()
    {
        lock (_peerGate)
        {
            _peerStopped = true;
            _peer = null;
            foreach (var call in _peerCalls.Values) call.Reply.TrySetException(new IOException("disconnected"));
        }
    }

    private Task DrainPeerWritesAsync()
    {
        lock (_peerGate) return Task.WhenAll(_peerCalls.Values.Select(call => call.Finished.Task));
    }
}
