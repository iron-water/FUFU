using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace FuFuCode.Fufu.Im;

/// <summary>Official Feishu application bot, encrypted HTTP event subscription (not a custom webhook bot).</summary>
public sealed class FeishuAdapter : IImAdapter
{
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxRememberedMessages = 10000;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly string _appId;
    private readonly string _appSecret;
    private readonly string _encryptKey;
    private readonly string _verificationToken;
    private readonly string _listenPrefix;
    private readonly string _listenPath;
    private readonly Uri _apiBase;
    private readonly int _clockSkewSeconds;
    private readonly bool _replyInThread;
    private readonly TimeSpan _requestTimeout;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly object _dedupeGate = new();
    private readonly Dictionary<string, DateTimeOffset> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Signature, DateTimeOffset Expires)> _nonces = new(StringComparer.Ordinal);
    private string? _tenantToken;
    private DateTimeOffset _tokenRefreshAt;
    private int _running;

    public string Platform => "feishu";

    public FeishuAdapter(ImChannelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Settings;
        string Setting(string name, string fallback = "") =>
            settings.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;
        string Secret(string setting, string fallback)
        {
            var variable = Setting(setting, fallback);
            var value = Environment.GetEnvironmentVariable(variable);
            return !string.IsNullOrWhiteSpace(value) ? value :
                throw new InvalidOperationException($"Feishu requires environment variable '{variable}'.");
        }
        _appId = Setting("appId");
        if (string.IsNullOrEmpty(_appId)) throw new ArgumentException("Feishu requires appId.", nameof(options));
        _appSecret = Secret("appSecretEnvironmentVariable", "FUFU_FEISHU_APP_SECRET");
        _encryptKey = Secret("encryptKeyEnvironmentVariable", "FUFU_FEISHU_ENCRYPT_KEY");
        _verificationToken = Secret("verificationTokenEnvironmentVariable", "FUFU_FEISHU_VERIFICATION_TOKEN");
        _listenPrefix = Setting("listenPrefix", "http://127.0.0.1:8787/feishu/events/");
        if (!Uri.TryCreate(_listenPrefix, UriKind.Absolute, out var listenUri) ||
            listenUri.Scheme != "http" || listenUri.Host != "127.0.0.1" || listenUri.IsDefaultPort ||
            !string.IsNullOrEmpty(listenUri.UserInfo) || !string.IsNullOrEmpty(listenUri.Query) ||
            !string.IsNullOrEmpty(listenUri.Fragment) || !_listenPrefix.EndsWith('/'))
            throw new ArgumentException("Feishu listenPrefix must be http://127.0.0.1:<port>/<path>/.", nameof(options));
        _listenPath = listenUri.AbsolutePath;
        var apiBase = Setting("apiBase", "https://open.feishu.cn");
        if (apiBase != "https://open.feishu.cn" && apiBase != "https://open.larksuite.com")
            throw new ArgumentException("Feishu apiBase must be https://open.feishu.cn or https://open.larksuite.com.", nameof(options));
        _apiBase = new Uri(apiBase);
        _clockSkewSeconds = ParseInt(Setting("clockSkewSeconds", "300"), 30, 600, "clockSkewSeconds");
        _requestTimeout = TimeSpan.FromSeconds(ParseInt(Setting("requestTimeoutSeconds", "10"), 1, 30, "requestTimeoutSeconds"));
        if (!bool.TryParse(Setting("replyInThread", "false"), out _replyInThread))
            throw new ArgumentException("Feishu replyInThread must be true or false.", nameof(options));
    }

    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("Feishu adapter is already running.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new HttpListener();
        var queue = Channel.CreateBounded<ImMessage>(new BoundedChannelOptions(64)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        var requests = new List<Task>();
        Task worker = Task.CompletedTask;
        try
        {
            listener.Prefixes.Add(_listenPrefix);
            listener.Start();
            using var registration = lifetime.Token.Register(listener.Stop);
            worker = ProcessMessagesAsync(queue.Reader, onMessage, lifetime.Token);
            while (!lifetime.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (HttpListenerException) when (lifetime.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { break; }
                requests.RemoveAll(task => task.IsCompleted);
                if (requests.Count >= 16)
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }
                requests.Add(HandleRequestAsync(context, queue.Writer, lifetime.Token));
            }
        }
        finally
        {
            lifetime.Cancel();
            listener.Close();
            queue.Writer.TryComplete();
            try { await Task.WhenAll(requests.Append(worker)).ConfigureAwait(false); }
            catch (Exception ex) when (lifetime.IsCancellationRequested &&
                ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException) { }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private static async Task ProcessMessagesAsync(ChannelReader<ImMessage> reader,
        Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try { await onMessage(message, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Do not log credentials, message bodies, or potentially sensitive exception text.
                Trace.TraceError("Feishu message callback failed ({0}).", ex.GetType().Name);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, ChannelWriter<ImMessage> queue, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var request = context.Request;
            if (request.Url?.AbsolutePath != _listenPath)
            {
                await RespondAsync(context, 404, new { }, deadline.Token).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod != "POST")
            {
                await RespondAsync(context, 405, new { }, deadline.Token).ConfigureAwait(false);
                return;
            }
            if (request.ContentLength64 > MaxBodyBytes)
            {
                await RespondAsync(context, 413, new { }, deadline.Token).ConfigureAwait(false);
                return;
            }
            var body = await ReadBodyAsync(request.InputStream, deadline.Token).ConfigureAwait(false);
            // A URL verification request may omit signature headers (official SDK special case).
            // It must still be encrypted and authenticated by the Verification Token.
            var signed = request.Headers["X-Lark-Signature"] is not null;
            if (signed && !VerifySignature(request, body)) throw new AuthenticationException();
            using var envelope = JsonDocument.Parse(body);
            var encrypted = String(envelope.RootElement, "encrypt");
            if (string.IsNullOrEmpty(encrypted)) throw new AuthenticationException();
            using var payload = JsonDocument.Parse(Decrypt(encrypted));
            var root = payload.RootElement;
            if (String(root, "type") == "url_verification")
            {
                if (!SecretEquals(String(root, "token"), _verificationToken)) throw new AuthenticationException();
                var challenge = String(root, "challenge");
                if (string.IsNullOrEmpty(challenge)) throw new JsonException();
                await RespondAsync(context, 200, new { challenge }, deadline.Token).ConfigureAwait(false);
                return;
            }
            if (!signed || String(root, "schema") != "2.0") throw new AuthenticationException();
            var header = root.GetProperty("header");
            if (!SecretEquals(String(header, "token"), _verificationToken) || String(header, "app_id") != _appId)
                throw new AuthenticationException();
            if (String(header, "event_type") != "im.message.receive_v1")
            {
                await RespondAsync(context, 200, new { code = 0 }, deadline.Token).ConfigureAwait(false);
                return;
            }
            var message = ParseMessage(root.GetProperty("event"));
            var status = 200;
            if (message is not null)
            {
                lock (_dedupeGate)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var key in _messages.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                        _messages.Remove(key);
                    foreach (var key in _nonces.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                        _nonces.Remove(key);
                    var nonce = request.Headers["X-Lark-Request-Timestamp"] + ":" + request.Headers["X-Lark-Request-Nonce"];
                    var signature = request.Headers["X-Lark-Signature"]!;
                    if (_nonces.TryGetValue(nonce, out var prior) && !SecretEquals(signature, prior.Signature))
                        throw new AuthenticationException();
                    // Deduplicate by message_id, not event_id: the platform may generate several event IDs.
                    if (!_messages.ContainsKey(message.MessageId))
                    {
                        // Never evict unexpired IDs: overload must fail closed, allowing upstream retry.
                        if (_messages.Count >= MaxRememberedMessages || _nonces.Count >= MaxRememberedMessages || !queue.TryWrite(message)) status = 503;
                        else
                        {
                            _messages.Add(message.MessageId, now.AddHours(24));
                            _nonces[nonce] = (signature, now.AddSeconds(_clockSkewSeconds * 2));
                        }
                    }
                }
            }
            await RespondAsync(context, status, new { code = status == 200 ? 0 : 1 }, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or CryptographicException or FormatException)
        {
            await TryRespondAsync(context, 401, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            await TryRespondAsync(context, 400, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException)
        {
            // A timed-out/disconnected request is not allowed to bring down the listener.
        }
        catch (Exception ex)
        {
            Trace.TraceError("Feishu webhook request failed ({0}).", ex.GetType().Name);
            await TryRespondAsync(context, 500, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            try { context.Response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }
    }

    private bool VerifySignature(HttpListenerRequest request, byte[] body)
    {
        var timestamp = request.Headers["X-Lark-Request-Timestamp"];
        var nonce = request.Headers["X-Lark-Request-Nonce"];
        var signature = request.Headers["X-Lark-Signature"];
        if (string.IsNullOrEmpty(nonce) || nonce.Length > 256 || signature?.Length != 64 ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            Math.Abs((decimal)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > _clockSkewSeconds)
            return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(timestamp + nonce + _encryptKey));
        hash.AppendData(body);
        return CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(signature));
    }

    private byte[] Decrypt(string encrypted)
    {
        var bytes = Convert.FromBase64String(encrypted);
        if (bytes.Length < 32 || bytes.Length % 16 != 0) throw new CryptographicException();
        using var aes = Aes.Create();
        aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes(_encryptKey));
        return aes.DecryptCbc(bytes.AsSpan(16), bytes.AsSpan(0, 16), PaddingMode.PKCS7);
    }

    private ImMessage? ParseMessage(JsonElement @event)
    {
        var sender = @event.GetProperty("sender");
        // Official receive-event sender_type is user/bot; accepting only user also excludes app/unknown.
        if (String(sender, "sender_type") != "user") return null;
        var message = @event.GetProperty("message");
        if (String(message, "message_type") != "text") return null;
        var senderId = String(sender.GetProperty("sender_id"), "open_id");
        var chatId = String(message, "chat_id");
        var messageId = String(message, "message_id");
        if (string.IsNullOrEmpty(senderId) || string.IsNullOrEmpty(chatId) || string.IsNullOrEmpty(messageId))
            throw new JsonException();
        using var content = JsonDocument.Parse(String(message, "content") ?? throw new JsonException());
        var text = String(content.RootElement, "text");
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Keep mention placeholders: removing every mention could silently alter the user's request.
        return new ImMessage(Platform, chatId, senderId, messageId, text, String(message, "parent_id"));
    }

    public async Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(text);
        if (message.Platform != Platform) throw new ArgumentException("Wrong platform for Feishu adapter.", nameof(message));
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Encoding.UTF8.GetByteCount(text) > 100000) throw new ArgumentException("Feishu text is too large.", nameof(text));
        // Reply to the received message, NOT its parent. ReplyToId is incoming conversation metadata.
        var replyId = !string.IsNullOrEmpty(message.MessageId) ? message.MessageId : message.ReplyToId;
        if (string.IsNullOrEmpty(replyId) && string.IsNullOrEmpty(message.ConversationId))
            throw new ArgumentException("Feishu requires a message ID or chat ID.", nameof(message));
        var path = !string.IsNullOrEmpty(replyId)
            ? "/open-apis/im/v1/messages/" + Uri.EscapeDataString(replyId) + "/reply"
            : "/open-apis/im/v1/messages?receive_id_type=chat_id";
        var content = JsonSerializer.Serialize(new { text });
        var uuid = Guid.NewGuid().ToString("N");
        object data = !string.IsNullOrEmpty(replyId)
            ? new { msg_type = "text", content, reply_in_thread = _replyInThread, uuid }
            : new { receive_id = message.ConversationId, msg_type = "text", content, uuid };
        var json = JsonSerializer.Serialize(data);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetTokenAsync(ct).ConfigureAwait(false);
            using var response = await PostAsync(path, json, token, ct).ConfigureAwait(false);
            var code = ApiCode(response.RootElement);
            if (code == 0) return;
            // Only explicit invalid/expired token errors are safe to retry; UUID remains identical.
            if (attempt == 0 && code is 99991661 or 99991663 or 99991668)
            {
                await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
                try { if (_tenantToken == token) _tokenRefreshAt = DateTimeOffset.MinValue; }
                finally { _tokenGate.Release(); }
                continue;
            }
            throw new InvalidOperationException($"Feishu send failed (API code {code}).");
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tenantToken is not null && DateTimeOffset.UtcNow < _tokenRefreshAt) return _tenantToken;
            var started = DateTimeOffset.UtcNow;
            using var response = await PostAsync("/open-apis/auth/v3/tenant_access_token/internal",
                JsonSerializer.Serialize(new { app_id = _appId, app_secret = _appSecret }), null, ct).ConfigureAwait(false);
            var root = response.RootElement;
            var code = ApiCode(root);
            if (code != 0) throw new InvalidOperationException($"Feishu tenant token failed (API code {code}).");
            var token = String(root, "tenant_access_token");
            if (string.IsNullOrEmpty(token) || !root.TryGetProperty("expire", out var expiry) ||
                !expiry.TryGetInt32(out var seconds) || seconds <= 0)
                throw new InvalidOperationException("Feishu returned an invalid tenant token response.");
            _tenantToken = token;
            _tokenRefreshAt = started.AddSeconds(seconds - Math.Min(300, Math.Max(1, seconds / 10)));
            return token;
        }
        finally { _tokenGate.Release(); }
    }

    private async Task<JsonDocument> PostAsync(string path, string json, string? token, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_requestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_apiBase, path));
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        var bytes = await ReadBodyAsync(await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false), deadline.Token).ConfigureAwait(false);
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes); }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Feishu HTTP request failed ({(int)response.StatusCode}).", null, response.StatusCode);
        }
        // Feishu returns useful API error codes with HTTP 400 as well as HTTP 200.
        if (!response.IsSuccessStatusCode &&
            (!document.RootElement.TryGetProperty("code", out var code) || !code.TryGetInt32(out var value) || value == 0))
        {
            document.Dispose();
            throw new HttpRequestException($"Feishu HTTP request failed ({(int)response.StatusCode}).", null, response.StatusCode);
        }
        return document;
    }

    private static async Task<byte[]> ReadBodyAsync(Stream stream, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > MaxBodyBytes) throw new InvalidDataException("Feishu body exceeds limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    private static async Task RespondAsync(HttpListenerContext context, int status, object body, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task TryRespondAsync(HttpListenerContext context, int status, CancellationToken ct)
    {
        try { await RespondAsync(context, status, new { }, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static string? String(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    private static bool SecretEquals(string? left, string right) => left is not null &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(left)), SHA256.HashData(Encoding.UTF8.GetBytes(right)));

    private static int ApiCode(JsonElement root) => root.TryGetProperty("code", out var code) && code.TryGetInt32(out var value)
        ? value : throw new InvalidOperationException("Feishu API response has no valid code.");

    private static int ParseInt(string value, int min, int max, string name) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) && result >= min && result <= max
            ? result : throw new ArgumentException($"Feishu {name} must be between {min} and {max}.");

    private sealed class AuthenticationException : Exception;
}
