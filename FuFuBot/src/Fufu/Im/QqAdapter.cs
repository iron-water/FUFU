using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace FuFuCode.Fufu.Im;

/// <summary>QQ official Webhook/OpenAPI adapter, not a personal-account/OneBot client.</summary>
public sealed class QqAdapter : IImAdapter, IDisposable
{
    private const int MaxBodyBytes = 1024 * 1024;
    private const int CacheCapacity = 4096;
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private readonly string _appId;
    private readonly string _secret;
    private readonly string _listenPrefix;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly SemaphoreSlim _tokenRefresh = new(1, 1);
    private readonly object _tokenLock = new();
    private readonly object _inboxLock = new();
    private readonly Dictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReplyState> _replies = new(StringComparer.Ordinal);
    private string? _token;
    private DateTimeOffset _refreshAt;
    private int _running;
    private int _disposed;

    public string Platform => "qq";

    public QqAdapter(ImChannelOptions options)
        : this(options, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20) }, TimeProvider.System) { }

    // The verification harness supplies an HTTP handler and clock; production endpoints stay fixed.
    internal QqAdapter(ImChannelOptions options, HttpClient http, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _clock = clock;
        _appId = Required(options, "appId");
        var variable = Required(options, "appSecretEnvironmentVariable");
        _secret = Environment.GetEnvironmentVariable(variable)
            ?? throw new InvalidOperationException($"QQ secret environment variable '{variable}' is not set.");
        if (string.IsNullOrWhiteSpace(_secret))
            throw new InvalidOperationException("QQ AppSecret must not be empty.");
        _listenPrefix = options.Settings.GetValueOrDefault("webhookListenPrefix")
            ?? "http://127.0.0.1:18183/qq/";
        if (!Uri.TryCreate(_listenPrefix, UriKind.Absolute, out var uri) ||
            uri.Scheme != "http" || !uri.IsLoopback || uri.Port == 0 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !_listenPrefix.EndsWith('/'))
            throw new ArgumentException("QQ webhookListenPrefix must be a loopback HTTP URL ending in '/'; expose it through an HTTPS reverse proxy.");

        // Official algorithm: repeat secret UTF-8 bytes, then take the first 32 bytes (not a hash).
        var secretBytes = Encoding.UTF8.GetBytes(_secret);
        var seed = new byte[32];
        for (var i = 0; i < seed.Length; i++) seed[i] = secretBytes[i % secretBytes.Length];
        _privateKey = new Ed25519PrivateKeyParameters(seed, 0);
        _publicKey = _privateKey.GeneratePublicKey();
        CryptographicOperations.ZeroMemory(seed);
        CryptographicOperations.ZeroMemory(secretBytes);
    }

    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("A QQ adapter instance can only run once.");
        ct.ThrowIfCancellationRequested();
        var inbox = Channel.CreateBounded<ImMessage>(new BoundedChannelOptions(64)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new HttpListener();
        listener.Prefixes.Add(_listenPrefix);
        listener.Start();
        using var registration = stop.Token.Register(listener.Stop);
        var delivery = DeliverAsync(inbox.Reader, onMessage, stop.Token);
        // Four accept/read workers cap concurrent bodies and slow-client resource use.
        var workers = Enumerable.Range(0, 4)
            .Select(_ => ReceiveAsync(listener, inbox.Writer, stop.Token)).ToArray();
        try
        {
            // Callback/accept failures must surface, not leave an apparently healthy listener running.
            var first = await Task.WhenAny(workers.Append(delivery)).ConfigureAwait(false);
            await first.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            inbox.Writer.TryComplete();
            try { await Task.WhenAll(workers.Append(delivery)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task DeliverAsync(ChannelReader<ImMessage> reader,
        Func<ImMessage, CancellationToken, Task> callback, CancellationToken ct)
    {
        await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try { await callback(message, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { /* One failed turn must not stop the transport; the host owns user-visible errors. */ }
        }
    }

    private async Task ReceiveAsync(HttpListener listener, ChannelWriter<ImMessage> inbox, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { return; }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await HandleAsync(context, inbox, timeout.Token).ConfigureAwait(false); }
            catch (JsonException) { context.Response.StatusCode = 400; }
            catch (InvalidDataException) { context.Response.StatusCode = 413; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            catch (IOException) { /* Peer disconnected; no payload or secrets are logged. */ }
            catch (HttpListenerException) { /* Peer disconnected during response. */ }
            finally { context.Response.Close(); }
        }
    }

    private async Task HandleAsync(HttpListenerContext context, ChannelWriter<ImMessage> inbox, CancellationToken ct)
    {
        var request = context.Request;
        if (request.HttpMethod != "POST") { context.Response.StatusCode = 405; return; }
        if (request.ContentLength64 > MaxBodyBytes) { context.Response.StatusCode = 413; return; }
        var bytes = await ReadBoundedAsync(request.InputStream, MaxBodyBytes, ct).ConfigureAwait(false);
        var timestamp = request.Headers["X-Signature-Timestamp"];
        var signature = request.Headers["X-Signature-Ed25519"];
        var appId = request.Headers["X-Bot-Appid"];
        if ((appId is not null && appId != _appId) || !Verify(bytes, timestamp, signature))
        { context.Response.StatusCode = 401; return; }
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var op) ||
            op.ValueKind != JsonValueKind.Number || !op.TryGetInt32(out var opcode))
        { context.Response.StatusCode = 400; return; }
        if (opcode == 13)
        {
            if (!root.TryGetProperty("d", out var data) || data.ValueKind != JsonValueKind.Object ||
                String(data, "plain_token") is not { Length: > 0 } plainToken ||
                Scalar(data, "event_ts") is not { Length: > 0 } eventTs)
            { context.Response.StatusCode = 400; return; }
            var signer = new Ed25519Signer();
            signer.Init(true, _privateKey);
            var challenge = Encoding.UTF8.GetBytes(eventTs + plainToken);
            signer.BlockUpdate(challenge, 0, challenge.Length);
            await RespondAsync(context.Response, new
            { plain_token = plainToken, signature = Convert.ToHexString(signer.GenerateSignature()).ToLowerInvariant() }, ct).ConfigureAwait(false);
            return;
        }
        if (opcode != 0)
        { context.Response.StatusCode = 400; return; }
        var accepted = Accept(root, inbox);
        await RespondAsync(context.Response, new { op = 12, d = accepted ? 0 : 1 }, ct).ConfigureAwait(false);
    }

    private bool Verify(byte[] body, string? timestamp, string? hex)
    {
        if (timestamp is null || hex?.Length != 128 ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        if (seconds < now - (long)ReplayWindow.TotalSeconds || seconds > now + (long)ReplayWindow.TotalSeconds) return false;
        byte[] signature;
        try { signature = Convert.FromHexString(hex); }
        catch (FormatException) { return false; }
        if ((signature[63] & 0xe0) != 0) return false;
        var verifier = new Ed25519Signer();
        verifier.Init(false, _publicKey);
        var prefix = Encoding.UTF8.GetBytes(timestamp);
        verifier.BlockUpdate(prefix, 0, prefix.Length);
        verifier.BlockUpdate(body, 0, body.Length);
        return verifier.VerifySignature(signature);
    }

    private bool Accept(JsonElement root, ChannelWriter<ImMessage> inbox)
    {
        var type = String(root, "t");
        if (type is not ("GROUP_AT_MESSAGE_CREATE" or "C2C_MESSAGE_CREATE")) return true;
        if (!root.TryGetProperty("d", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("author", out var author) || author.ValueKind != JsonValueKind.Object) return true;
        if (author.TryGetProperty("bot", out var bot) && bot.ValueKind == JsonValueKind.True) return true;
        // Ignore media/card/forwarded-only events rather than pretending their JSON is text.
        if (String(data, "content") is not { } text || string.IsNullOrWhiteSpace(text) ||
            String(data, "id") is not { Length: > 0 } id) return true;
        var group = type == "GROUP_AT_MESSAGE_CREATE";
        var sender = String(author, group ? "member_openid" : "user_openid") ?? String(author, "id");
        var target = group ? String(data, "group_openid") : sender;
        if (string.IsNullOrEmpty(sender) || string.IsNullOrEmpty(target)) return true;
        var conversation = (group ? "group:" : "c2c:") + target;
        var message = new ImMessage(Platform, conversation, sender, id, text);
        // Prefer the stable message index/sequence where supplied. Do not include the outer
        // delivery id: retries may have a different envelope id. Older payloads fall back to d.id.
        var index = MessageIndex(data) ?? Scalar(data, "msg_seq") ?? "";
        var key = type + "\n" + conversation + "\n" + id + "\n" + index;
        var replyKey = conversation + "\n" + id;
        var now = _clock.GetUtcNow();
        lock (_inboxLock)
        {
            foreach (var expired in _seen.Where(p => p.Value <= now - CacheLifetime).Select(p => p.Key).ToArray())
                _seen.Remove(expired);
            foreach (var expired in _replies.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToArray())
                _replies.Remove(expired);
            if (_seen.ContainsKey(key)) return true;
            if (_seen.Count >= CacheCapacity || (!_replies.ContainsKey(replyKey) && _replies.Count >= CacheCapacity)) return false;
            var addedReply = false;
            if (!_replies.ContainsKey(replyKey))
            {
                var received = DateTimeOffset.TryParse(String(data, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed) && parsed < now ? parsed : now;
                _replies[replyKey] = new ReplyState(received + ReplayWindow, group ? 5 : 4);
                addedReply = true;
            }
            // Queue insertion and duplicate reservation are atomic; a full queue is retryable.
            if (!inbox.TryWrite(message))
            {
                if (addedReply) _replies.Remove(replyKey);
                return false;
            }
            _seen[key] = now;
            return true;
        }
    }

    public async Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ct.ThrowIfCancellationRequested();
        if (message.Platform != Platform) throw new ArgumentException("Message is not from QQ.", nameof(message));
        var group = message.ConversationId.StartsWith("group:", StringComparison.Ordinal);
        if (!group && !message.ConversationId.StartsWith("c2c:", StringComparison.Ordinal))
            throw new ArgumentException("QQ conversation must be group:<openid> or c2c:<openid>.", nameof(message));
        var target = message.ConversationId[(group ? 6 : 4)..];
        if (target.Length == 0 || string.IsNullOrEmpty(message.MessageId))
            throw new ArgumentException("QQ passive replies require a conversation and source message id.", nameof(message));
        int sequence;
        lock (_inboxLock)
        {
            if (!_replies.TryGetValue(message.ConversationId + "\n" + message.MessageId, out var state) ||
                state.ExpiresAt <= _clock.GetUtcNow())
                throw new InvalidOperationException("QQ passive reply is absent or expired; no proactive-send fallback is permitted.");
            if (state.Sequence >= state.Limit)
                throw new InvalidOperationException("QQ passive reply count limit reached.");
            sequence = ++state.Sequence; // A failed/ambiguous send consumes its slot, never reuses it with different text.
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        { content = text, msg_type = 0, msg_id = message.MessageId, msg_seq = sequence });
        var uri = new Uri($"https://api.bot.qq.com/v2/{(group ? "groups" : "users")}/{Uri.EscapeDataString(target)}/messages");
        var refreshed = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = await GetTokenAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);
            request.Content = JsonContent(body);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var error = await ReadResultAsync(response, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode && (error.Code is null or "0") && error.HasId) return;
                // Retrying an ambiguous network failure with the SAME msg_id/msg_seq may be suppressed.
                if (error.Code == "40054005" && attempt > 0) return;
                if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
                {
                    lock (_tokenLock) { if (_token == token) _token = null; }
                    refreshed = true;
                    continue;
                }
                if (attempt == 2 || (!IsTransient(response.StatusCode) && error.Code is not ("50055001" or "50055002")))
                    throw new InvalidOperationException($"QQ send failed (HTTP {(int)response.StatusCode}, code {error.Code ?? "unknown"}).");
                await BackoffAsync(response, attempt, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 2)
            { await BackoffAsync(null, attempt, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < 2)
            { await BackoffAsync(null, attempt, ct).ConfigureAwait(false); }
        }
        throw new InvalidOperationException("QQ send retry budget exhausted.");
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        lock (_tokenLock)
            if (_token is not null && _refreshAt > _clock.GetUtcNow()) return _token;
        await _tokenRefresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_tokenLock)
                if (_token is not null && _refreshAt > _clock.GetUtcNow()) return _token;
            var body = JsonSerializer.SerializeToUtf8Bytes(new { appId = _appId, clientSecret = _secret });
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.bot.qq.com/app/getAppAccessToken")
                { Content = JsonContent(body) };
                try
                {
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (attempt == 2 || !IsTransient(response.StatusCode))
                            throw new InvalidOperationException($"QQ token request failed (HTTP {(int)response.StatusCode}).");
                        await BackoffAsync(response, attempt, ct).ConfigureAwait(false);
                        continue;
                    }
                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var json = JsonDocument.Parse(await ReadBoundedAsync(stream, 65536, ct).ConfigureAwait(false));
                    var value = String(json.RootElement, "access_token");
                    if (string.IsNullOrEmpty(value) ||
                        !int.TryParse(Scalar(json.RootElement, "expires_in"), NumberStyles.None, CultureInfo.InvariantCulture, out var expires) || expires <= 0)
                        throw new InvalidOperationException($"QQ token response invalid (code {Scalar(json.RootElement, "code") ?? "unknown"}).");
                    lock (_tokenLock)
                    {
                        _token = value;
                        _refreshAt = _clock.GetUtcNow().AddSeconds(Math.Max(1, expires - Math.Min(60, expires / 2)));
                    }
                    return value;
                }
                catch (HttpRequestException) when (attempt < 2)
                { await BackoffAsync(null, attempt, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < 2)
                { await BackoffAsync(null, attempt, ct).ConfigureAwait(false); }
            }
            throw new InvalidOperationException("QQ token retry budget exhausted.");
        }
        finally { _tokenRefresh.Release(); }
    }

    private static async Task<(string? Code, bool HasId)> ReadResultAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = await ReadBoundedAsync(stream, 65536, ct).ConfigureAwait(false);
        if (bytes.Length == 0) return (null, false);
        try
        {
            using var json = JsonDocument.Parse(bytes);
            return (Scalar(json.RootElement, "code"), String(json.RootElement, "id") is not null);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode) { return (null, false); }
    }

    private async Task BackoffAsync(HttpResponseMessage? response, int attempt, CancellationToken ct)
    {
        var retry = response?.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - _clock.GetUtcNow() : TimeSpan.FromMilliseconds(250 * (1 << attempt) + Random.Shared.Next(100)));
        await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 0, 10000)), ct).ConfigureAwait(false);
    }

    private static bool IsTransient(HttpStatusCode status) => status == HttpStatusCode.TooManyRequests || (int)status >= 500;
    private static ByteArrayContent JsonContent(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }
    private static async Task RespondAsync(HttpListenerResponse response, object body, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }
    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > maximum) throw new InvalidDataException("QQ HTTP body exceeds configured bound.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
    private static string Required(ImChannelOptions options, string key) =>
        options.Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"QQ setting '{key}' is required.");
    private static string? String(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? Scalar(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null : null;
    private static string? MessageIndex(JsonElement data)
    {
        if (data.TryGetProperty("message_scene", out var scene) && scene.ValueKind == JsonValueKind.Object &&
            scene.TryGetProperty("ext", out var ext) && ext.ValueKind == JsonValueKind.Array)
            foreach (var entry in ext.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } text && text.StartsWith("msg_idx=", StringComparison.Ordinal))
                    return text[8..];
        return null;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _http.Dispose();
        // RunAsync must be cancelled/awaited before disposal; the refresh semaphore may have waiters.
    }
    private sealed class ReplyState(DateTimeOffset expiresAt, int limit)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public int Limit { get; } = limit;
        public int Sequence { get; set; }
    }
}
