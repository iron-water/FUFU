using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;

namespace FuFuCode.Host.Tests;

internal static class MobileDuplexTests
{
    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("mobile-duplex-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = timeout.Token;
            var layout = new AppDataLayout(temp.FullName);
            var devices = new BrowserRelayDeviceStore(layout);
            await using var server = new BrowserRelayServer(layout, devices);
            Check(await server.StartAsync(0, IPAddress.Loopback), "loopback listener");
            var pair = devices.TryPairMobile(devices.GenerateMobilePairingCode(["read"]), "test", null);
            var device = pair.DeviceId ?? throw new InvalidOperationException("mobile pairing failed");
            var token = pair.Token ?? throw new InvalidOperationException("no test token");

            async Task<ClientWebSocket> ConnectAsync()
            {
                var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol("fufucode.mobile.v1");
                ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                using var timeoutConnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutConnect.CancelAfter(TimeSpan.FromSeconds(3));
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/mobile"), timeoutConnect.Token);
                return ws;
            }

            Task<JsonElement> CallAsync(string method, CancellationToken cancel) =>
                server.CallMobilePeerAsync(device, "phone", method, new { }, cancel);

            async Task NegotiateAsync(WebSocket ws)
            {
                await SendAsync(ws, new { type = "request", id = "start", method = "hello", @params = new
                {
                    major = 1, minor = 0, capabilities = new[] { "host.overview", "session.send", "tool.invoke" },
                    phoneHostId = "phone", reverseCapabilities = new[] { "host.overview", "session.send", "tool.invoke",
                        "session.send", "session.respond", "session.subscribe", "arbitrary" }
                } }, ct);
                var hello = (await ReadAsync(ws, ct)).GetProperty("result");
                Check(hello.GetProperty("phoneHostId").GetString() == "phone", "hello must echo the selected phone");
                Check(hello.GetProperty("capabilities").GetArrayLength() == 1, "read-only forward scopes");
                Check(hello.GetProperty("reverseCapabilities").GetArrayLength() == 3, "filtered reverse methods");
                while (server.GetMobilePeers().Length == 0) await Task.Delay(5, ct);
                var peer = server.GetMobilePeers().Single();
                Check(peer.DeviceId == device && peer.PhoneHostId == "phone", "authenticated peer identity");
                Check(peer.Capabilities.ToHashSet().SetEquals(["host.overview", "session.send", "tool.invoke"]), "reverse allowlist");
                peer.Capabilities[0] = "session.respond";
                Check(!server.GetMobilePeers().Single().Capabilities.Contains("session.respond"), "peer snapshot is isolated");
            }

            using (var legacy = await ConnectAsync())
            {
                Check(server.GetMobilePeers().Length == 0, "not visible before hello");
                await ExpectAsync<IOException>(() => CallAsync("host.overview", ct));
                await SendAsync(legacy, new { type = "request", id = "old", method = "hello",
                    @params = new { major = 1, minor = 0, capabilities = new[] { "host.overview" } } }, ct);
                var old = (await ReadAsync(legacy, ct)).GetProperty("result");
                Check(!old.TryGetProperty("phoneHostId", out _) && !old.TryGetProperty("reverseCapabilities", out _), "legacy shape");
                Check(server.GetMobilePeers().Length == 0, "no implicit reverse grant");
            }
            using (var partial = await ConnectAsync())
            {
                await SendAsync(partial, new { type = "request", id = "partial", method = "hello",
                    @params = new { major = 1, minor = 0, capabilities = Array.Empty<string>(), phoneHostId = "phone" } }, ct);
                Check((await ReadAsync(partial, ct)).GetProperty("error").GetString() == "invalid_request", "partial offer rejected");
                Check(server.GetMobilePeers().Length == 0, "partial offer unpublished");
            }
            using var socket = await ConnectAsync();
            await NegotiateAsync(socket);
            await ExpectAsync<UnauthorizedAccessException>(() => CallAsync("session.respond", ct));
            await ExpectAsync<UnauthorizedAccessException>(() => CallAsync("session.stop", ct));
            await ExpectAsync<UnauthorizedAccessException>(() => server.CallMobilePeerAsync(device, "other", "session.send", new { }, ct));
            await ExpectAsync<IOException>(() => server.CallMobilePeerAsync("other", "phone", "session.send", new { }, ct));
            await ExpectAsync<InvalidOperationException>(() => server.CallMobilePeerAsync(device, "phone", "tool.invoke", new { deviceId = "other" }, ct));

            var first = CallAsync("host.overview", ct);
            var a = await ReadAsync(socket, ct);
            var second = CallAsync("session.send", ct);
            var b = await ReadAsync(socket, ct);
            Check(Id(a) != Id(b) && b.GetProperty("method").GetString() == "session.send", "independent grants and ids");
            Check(b.GetProperty("deviceId").GetString() == device && b.GetProperty("phoneHostId").GetString() == "phone", "single target");
            await SendAsync(socket, new { type = "request", id = Id(a), method = "host.overview", @params = new { } }, ct);
            var forward = await ReadAsync(socket, ct);
            Check(Id(forward) == Id(a) && forward.GetProperty("result").GetProperty("hostId").GetString() == server.HostId,
                "same id in opposite directions");
            await SendAsync(socket, new { type = "result", id = Id(b), result = new { ok = true } }, ct);
            Check((await second).GetProperty("ok").GetBoolean() && !first.IsCompleted, "out of order replies");
            await SendAsync(socket, new { type = "result", id = Id(a), result = new { hostId = "phone" } }, ct);
            Check((await first).GetProperty("hostId").GetString() == "phone", "overview identity");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var cancelled = CallAsync("tool.invoke", cancel.Token);
            var request = await ReadAsync(socket, ct);
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => cancelled);
            var stop = await ReadAsync(socket, ct);
            Check(stop.GetProperty("type").GetString() == "cancel" && Id(stop) == Id(request), "cancel sent on original socket");
            await SendAsync(socket, new { type = "result", id = Id(request), result = new { stale = true } }, ct);
            var failed = CallAsync("session.send", ct);
            var next = await ReadAsync(socket, ct);
            await SendAsync(socket, new { type = "error", id = Id(next), error = "private content" }, ct);
            var failure = await ExpectAsync<InvalidOperationException>(() => failed);
            Check(failure.Message == "failed", "raw peer error not exposed");

            using var replacement = await ConnectAsync();
            await NegotiateAsync(replacement);
            var calls = Enumerable.Range(0, 16).Select(_ => CallAsync("tool.invoke", ct)).ToArray();
            var ids = new HashSet<string>();
            foreach (var _ in calls) ids.Add(Id(await ReadAsync(replacement, ct)));
            Check(ids.Count == 16, "distinct ids");
            var busy = await ExpectAsync<InvalidOperationException>(() => CallAsync("tool.invoke", ct));
            Check(busy.Message == "busy", "in-flight limit");
            using var newest = await ConnectAsync();
            foreach (var call in calls) await ExpectAsync<IOException>(() => call);
            Check(server.GetMobilePeers().Length == 0, "replacement cannot inherit negotiation");
            await NegotiateAsync(newest);
            var live = CallAsync("host.overview", ct);
            var latest = await ReadAsync(newest, ct);
            await SendAsync(newest, new { type = "result", id = ids.First(), result = new { hostId = "phone" } }, ct);
            await SendAsync(newest, new { type = "result", id = Id(latest), result = new { hostId = "phone", fresh = true } }, ct);
            Check((await live).GetProperty("fresh").GetBoolean(), "late response ignored after replacement");
            var revoked = CallAsync("tool.invoke", ct);
            await ReadAsync(newest, ct);
            Check(devices.RevokeDevice(device), "revocation");
            await ExpectAsync<IOException>(() => revoked);
            Check(server.GetMobilePeers().Length == 0, "revoked device removed immediately");
            Console.WriteLine("[PASS] mobile duplex negotiation, isolation, cancellation, replacement and revocation");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static string Id(JsonElement message) => message.GetProperty("id").GetString()!;

    private static ValueTask SendAsync(WebSocket socket, object message, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonElement> ReadAsync(WebSocket socket, CancellationToken ct)
    {
        var bytes = new byte[8192];
        var count = 0;
        while (count < bytes.Length)
        {
            var part = await socket.ReceiveAsync(bytes.AsMemory(count), ct);
            Check(part.MessageType == WebSocketMessageType.Text, "expected text message");
            count += part.Count;
            if (part.EndOfMessage) return JsonElement.Parse(bytes.AsSpan(0, count));
        }
        throw new InvalidDataException("oversize test message");
    }
}
