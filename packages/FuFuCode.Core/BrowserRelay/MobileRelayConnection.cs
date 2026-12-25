using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>One authenticated device, one reader, serialized writes and one resumable session stream.</summary>
internal sealed partial class MobileRelayConnection(BrowserRelayServer server, WebSocket socket, string deviceId,
    string[] scopes, CancellationToken shutdown)
{
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxInFlight = 16;
    private static readonly Dictionary<string, string> RequiredScope = new(StringComparer.Ordinal)
    {
        ["host.overview"] = "read", ["workspace.list"] = "read", ["session.snapshot"] = "read",
        ["session.subscribe"] = "read", ["session.unsubscribe"] = "read", ["session.send"] = "control",
        ["session.stop"] = "control", ["session.respond"] = "approve", ["session.events"] = "export",
        ["session.asset"] = "export"
    };
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => _done.Task;
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly SemaphoreSlim _switch = new(1, 1);
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _negotiated = new(StringComparer.Ordinal);
    private sealed class Pending(CancellationToken ct) : IDisposable
    {
        internal readonly CancellationTokenSource Source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Cancel() { try { Source.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() { Source.Dispose(); Finished.TrySetResult(); }
    }
    private sealed class RpcError(string code) : Exception(code);
    private sealed record Subscription(string Session, IDisposable Lease, CancellationTokenSource Stop, Task Pump);
    private Subscription? _subscription;
    private bool CanApprove => _negotiated.Contains("session.respond");
    private CancellationToken Lifetime => _lifetime.Token;

    internal void Close()
    {
        EndDuplex();
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
        try { socket.Abort(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task RunAsync()
    {
        try { await RunCoreAsync().ConfigureAwait(false); }
        finally { _done.TrySetResult(); }
    }

    private async Task RunCoreAsync()
    {
        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(Lifetime))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                var first = await ReceiveAsync(handshake.Token).ConfigureAwait(false);
                if (first is null || !await HelloAsync(first.Value).ConfigureAwait(false)) return;
            }
            while (!Lifetime.IsCancellationRequested && await ReceiveAsync(Lifetime).ConfigureAwait(false) is { } message)
            {
                var id = Text(message, "id", 128);
                var type = Text(message, "type", 16);
                if (type == "cancel")
                {
                    if (_pending.TryGetValue(id, out var request)) request.Cancel();
                    continue;
                }
                if (type is "result" or "error")
                {
                    CompletePeerCall(id, type, message);
                    continue;
                }
                if (type != "request") { await ErrorAsync(id, "invalid_request"); continue; }
                if (_pending.Count >= MaxInFlight) { await ErrorAsync(id, "busy"); continue; }
                var pending = new Pending(Lifetime);
                if (!_pending.TryAdd(id, pending))
                {
                    pending.Dispose();
                    throw new RpcError("duplicate_id");
                }
                _ = DispatchAsync(id, message, pending);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or JsonException
            or RpcError or ObjectDisposedException or ChannelClosedException) { }
        finally
        {
            EndDuplex();
            // A slow in-flight command must not extend a phone's five-minute disconnect grace.
            var cancellation = _lifetime.CancelAsync();
            await _switch.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_subscription is not null)
                {
                    try { await UnsubscribeAsync().ConfigureAwait(false); }
                    finally
                    {
                        if (server.MobileSubscriptionChanged is { } change)
                            await change(deviceId, _connectionId, null, !shutdown.IsCancellationRequested).ConfigureAwait(false);
                    }
                }
            }
            finally { _switch.Release(); }
            await cancellation.ConfigureAwait(false);
            await Task.WhenAll(_pending.Values.Select(request => request.Finished.Task)).ConfigureAwait(false);
            await DrainPeerWritesAsync().ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
            }
            _lifetime.Dispose();
            _write.Dispose();
            _switch.Dispose();
        }
    }

    private async Task<bool> HelloAsync(JsonElement message)
    {
        var id = Text(message, "id", 128);
        try
        {
            if (Text(message, "type", 16) != "request" || Text(message, "method", 80) != "hello")
                throw new RpcError("not_negotiated");
            var args = Parameters(message);
            if (Number(args, "major", -1) != 1 || Number(args, "minor", -1) < 0)
                throw new RpcError("unsupported_version");
            if (!args.TryGetProperty("capabilities", out var methods) || methods.ValueKind != JsonValueKind.Array
                || methods.GetArrayLength() > 128) throw new RpcError("invalid_request");
            foreach (var item in methods.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw new RpcError("invalid_request");
                var method = item.GetString()!;
                if (RequiredScope.TryGetValue(method, out var scope) && scopes.Contains(scope, StringComparer.Ordinal))
                    _negotiated.Add(method);
            }
            var offer = ReadPeerOffer(args);
            if (offer is null)
                await ResultAsync(id, new { major = 1, minor = 0, hostId = server.HostId, deviceId, scopes, capabilities = _negotiated });
            else
            {
                await ResultAsync(id, new { major = 1, minor = 0, hostId = server.HostId, deviceId, scopes,
                    capabilities = _negotiated, phoneHostId = offer.PhoneHostId, reverseCapabilities = offer.Capabilities });
                PublishPeer(offer);
            }
            return true;
        }
        catch (RpcError ex) { await ErrorAsync(id, ex.Message); return false; }
    }

    private async Task DispatchAsync(string id, JsonElement request, Pending pending)
    {
        // A slow history lookup or tool call must never block the socket reader or cancellation.
        await Task.Yield();
        try
        {
            object? result = null;
            string? error = null;
            try
            {
                var method = Text(request, "method", 80);
                if (!RequiredScope.TryGetValue(method, out var scope)) throw new RpcError("unsupported_method");
                if (!scopes.Contains(scope, StringComparer.Ordinal)) throw new RpcError("forbidden");
                if (!_negotiated.Contains(method)) throw new RpcError("not_negotiated");
                var ct = pending.Source.Token;
                ct.ThrowIfCancellationRequested();
                result = await InvokeAsync(method, Parameters(request), ct).ConfigureAwait(false);
            }
            catch (RpcError ex) { error = ex.Message; }
            catch (OperationCanceledException) { error = "cancelled"; }
            catch (Exception ex) when (ex is KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException) { error = "not_found"; }
            catch (UnauthorizedAccessException) { error = "forbidden"; }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or JsonException) { error = "invalid_request"; }
            catch (InvalidOperationException) { error = "conflict"; }
            catch (Exception) { error = "failed"; }
            if (error is not null) await ErrorAsync(id, error).ConfigureAwait(false);
            else
            {
                try { await ResultAsync(id, result!).ConfigureAwait(false); }
                catch (RpcError ex) { await ErrorAsync(id, ex.Message).ConfigureAwait(false); }
            }
        }
        catch (Exception) { Close(); }
        finally { _pending.TryRemove(id, out _); pending.Dispose(); }
    }

    private async Task<object> InvokeAsync(string method, JsonElement args, CancellationToken ct)
    {
        if (method == "host.overview")
        {
            var teams = scopes.Contains("teams") ? server.MobileTeamOverview?.Invoke() ?? [] : [];
            return new { hostId = server.HostId, name = Environment.MachineName, platform = Environment.OSVersion.Platform.ToString(), teams };
        }
        var sessions = server.Sessions ?? throw new RpcError("unavailable");
        if (method == "workspace.list") return Parse(sessions.WorkspaceTreeJson());
        var session = Text(args, "sessionId", 128);
        if (session is "." or ".." || session.Any(c => c is '/' or '\\' or ':' || char.IsControl(c)))
            throw new RpcError("invalid_request");
        switch (method)
        {
            case "session.snapshot":
                return Parse(await sessions.GetMobileSnapshotJsonAsync(session, CanApprove, ct).ConfigureAwait(false));
            case "session.subscribe":
            case "session.unsubscribe":
                await _switch.WaitAsync(ct).ConfigureAwait(false);
                try { return await SwitchAsync(sessions, session, method == "session.subscribe", args, ct).ConfigureAwait(false); }
                finally { _switch.Release(); }
            case "session.send":
                await sessions.SendMobilePromptAsync(session, deviceId, Text(args, "text", 512 * 1024), ct).ConfigureAwait(false);
                return new { ok = true };
            case "session.stop":
                await sessions.StopAsync(session, ct).ConfigureAwait(false);
                return new { ok = true };
            case "session.respond":
                var decision = Text(args, "decision", 16);
                if (decision is not ("approve" or "deny" or "value" or "cancel")) throw new RpcError("forbidden");
                return Parse(await sessions.RespondMobileUiJsonAsync(session, deviceId, Text(args, "requestId", 256), decision,
                    OptionalText(args, "value", 512 * 1024), decision == "cancel" || (args.TryGetProperty("cancelled", out var cancelled)
                        && cancelled.ValueKind == JsonValueKind.True), ct).ConfigureAwait(false));
            case "session.events":
                return Parse(await sessions.ExportEventsJsonAsync(session, Cursor(args, "after"),
                    checked((int)Number(args, "limit", 64)), ct).ConfigureAwait(false));
            case "session.asset":
                return Parse(await sessions.ExportAssetJsonAsync(session, Text(args, "name", 255), Cursor(args, "offset"),
                    checked((int)Number(args, "count", 65536)), ct).ConfigureAwait(false));
            default: throw new RpcError("unsupported_method");
        }
    }

    private async Task<object> SwitchAsync(BrowserRelaySessionService sessions, string session, bool subscribe, JsonElement args, CancellationToken ct)
    {
        if (!subscribe)
        {
            if (_subscription is { } active && active.Session != session) throw new RpcError("conflict");
            await UnsubscribeAsync().ConfigureAwait(false);
            if (server.MobileSubscriptionChanged is { } leave) await leave(deviceId, _connectionId, null, false).ConfigureAwait(false);
            return new { ok = true };
        }
        var epoch = OptionalText(args, "epoch", 128);
        long? after = args.TryGetProperty("after", out var prop) && prop.ValueKind != JsonValueKind.Null ? Cursor(args, "after") : null;
        var stream = await sessions.SubscribeMobileAsync(session, epoch, after, ct, CanApprove).ConfigureAwait(false);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (server.MobileSubscriptionChanged is { } change)
                await change(deviceId, _connectionId, session, false).ConfigureAwait(false);
            await UnsubscribeAsync().ConfigureAwait(false);
            _subscription = new(session, stream.Subscription, stop,
                PumpAsync(session, stream.Epoch, stream.Catchup, stream.Live, stop.Token));
            return new { epoch = stream.Epoch, seq = stream.Seq, resync = stream.NeedSnapshot };
        }
        catch { stream.Subscription.Dispose(); stop.Dispose(); throw; }
    }

    private async Task UnsubscribeAsync()
    {
        if (_subscription is not { } previous) return;
        _subscription = null;
        await previous.Stop.CancelAsync().ConfigureAwait(false);
        previous.Lease.Dispose();
        await previous.Pump.ConfigureAwait(false);
        previous.Stop.Dispose();
    }

    private async Task PumpAsync(string sessionId, string epoch, IReadOnlyList<BrowserRelayStreamFrame> replay,
        ChannelReader<BrowserRelayStreamFrame> live, CancellationToken ct)
    {
        // Only transmit invalidation and the cursor. Session data and approval UI come from the scoped snapshot.
        async Task Publish(BrowserRelayStreamFrame frame)
        {
            ct.ThrowIfCancellationRequested();
            var method = frame.Type is "uiRequest" or "uiRequestClosed" or "snapshot" ? "uiChanged" : frame.Type;
            await WriteAsync(new { type = "event", hostId = server.HostId, sessionId, epoch, seq = frame.Seq, method, payload = new { } }).ConfigureAwait(false);
        }
        try
        {
            foreach (var frame in replay) await Publish(frame).ConfigureAwait(false);
            await foreach (var frame in live.ReadAllAsync(ct).ConfigureAwait(false)) await Publish(frame).ConfigureAwait(false);
            if (!ct.IsCancellationRequested) Close(); // A dropped stream must resubscribe, never become silently stale.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { Close(); }
    }

    private async Task<JsonElement?> ReceiveAsync(CancellationToken ct)
    {
        using var data = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var frame = await socket.ReceiveAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > MaxFrameBytes)
                throw new RpcError("invalid_frame");
            data.Write(chunk, 0, frame.Count);
            if (frame.EndOfMessage) break;
        }
        using var doc = JsonDocument.Parse(data.GetBuffer().AsMemory(0, checked((int)data.Length)),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new RpcError("invalid_request");
        return doc.RootElement.Clone();
    }

    private Task ResultAsync(string id, object result) => WriteAsync(new { type = "result", id, result });
    private Task ErrorAsync(string id, string error) => WriteAsync(new { type = "error", id, error });
    private async Task WriteAsync(object frame, CancellationToken admission = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > MaxFrameBytes) throw new RpcError("too_large");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var waiting = admission.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, admission) : null;
        await _write.WaitAsync(waiting?.Token ?? timeout.Token).ConfigureAwait(false);
        try
        {
            // A caller may cancel while queued. Cancelling a live socket write would abort unrelated RPCs.
            admission.ThrowIfCancellationRequested();
            if (!server.IsCurrentMobile(deviceId, this)) throw new IOException("disconnected");
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        }
        finally { _write.Release(); }
    }

    private static JsonElement Parse(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static JsonElement Parameters(JsonElement obj) => obj.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
        ? p : throw new RpcError("invalid_request");
    private static string? OptionalText(JsonElement obj, string key, int max)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.Length <= max
            ? text : throw new RpcError("invalid_request");
    }
    private static string Text(JsonElement obj, string key, int max) => OptionalText(obj, key, max) is { } text && !string.IsNullOrWhiteSpace(text)
        ? text : throw new RpcError("invalid_request");
    private static long Number(JsonElement obj, string key, long fallback) => !obj.TryGetProperty(key, out var value) ? fallback
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : throw new RpcError("invalid_request");
    private static long Cursor(JsonElement obj, string key)
    {
        var n = Number(obj, key, 0);
        return n >= 0 ? n : throw new RpcError("invalid_cursor");
    }
}
