using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace FuFuCode.Fufu.Im;

/// <summary>Slack Events API over Socket Mode; outbound messages use chat.postMessage.</summary>
public sealed class SlackAdapter : IImAdapter
{
    private const int MaxFrameBytes = 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly ImChannelOptions _options;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private DateTimeOffset _nextSend;
    private int _running;

    public SlackAdapter(ImChannelOptions options) => _options = options ?? throw new ArgumentNullException(nameof(options));
    public string Platform => "slack";

    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        if (!_options.Enabled) return;
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("Slack adapter is already running.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lifetimeToken = lifetime.Token;
        var queue = Channel.CreateBounded<ImMessage>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        Task? worker = null;
        try
        {
            var appToken = ReadToken("appTokenEnvironmentVariable");
            var botToken = ReadToken("botTokenEnvironmentVariable");
            string? ownUser = null;

            // Task.Run also isolates callbacks that do synchronous work before their first await.
            worker = Task.Run(async () =>
            {
                await foreach (var message in queue.Reader.ReadAllAsync(lifetimeToken).ConfigureAwait(false))
                {
                    try { await onMessage(message, lifetimeToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                    catch (Exception) { /* Never log callback exceptions: they may contain messages or credentials. */ }
                }
            }, CancellationToken.None);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var recent = new Queue<string>();
            var failures = 0;
            while (!ct.IsCancellationRequested)
            {
                var connectedAt = DateTimeOffset.UtcNow;
                try
                {
                    if (ownUser is null)
                    {
                        using var identity = await ApiAsync("auth.test", botToken, new { }, ct).ConfigureAwait(false);
                        ownUser = String(identity.RootElement, "user_id");
                        if (string.IsNullOrEmpty(ownUser))
                            throw new InvalidOperationException("Slack auth.test returned no bot user ID.");
                    }
                    using var opened = await ApiAsync("apps.connections.open", appToken, null, ct).ConfigureAwait(false);
                    var url = String(opened.RootElement, "url");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "wss")
                        throw new InvalidOperationException("Slack returned an invalid Socket Mode URL.");
                    using var socket = new ClientWebSocket();
                    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
                    using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connect.CancelAfter(TimeSpan.FromSeconds(30));
                        await socket.ConnectAsync(endpoint, connect.Token).ConfigureAwait(false);
                    }
                    connectedAt = DateTimeOffset.UtcNow;
                    await ReceiveAsync(socket, queue.Writer, ownUser, seen, recent, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (SlackApiException ex) when (ex.Permanent) { throw; }
                catch (Exception ex) when (ex is WebSocketException or JsonException or OperationCanceledException or IOException)
                {
                    // Deliberately suppress transport exception text (WebSocket URLs contain credentials).
                }
                if (DateTimeOffset.UtcNow - connectedAt > TimeSpan.FromMinutes(1)) failures = 0;
                var seconds = Math.Min(30, Math.Pow(2, Math.Min(failures++, 5))) + Random.Shared.NextDouble();
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            queue.Writer.TryComplete();
            if (worker is not null)
            {
                // A callback that ignores cancellation must not prevent the socket from shutting down.
                try { await worker.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (TimeoutException) { }
            }
            Volatile.Write(ref _running, 0);
        }
    }

    public async Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(text);
        if (!_options.Enabled || string.IsNullOrWhiteSpace(text)) return;
        if (!string.Equals(message.Platform, Platform, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The message belongs to another platform.", nameof(message));
        if (string.IsNullOrWhiteSpace(message.ConversationId) || string.IsNullOrWhiteSpace(message.MessageId))
            throw new ArgumentException("Slack channel and message timestamp are required.", nameof(message));
        var token = ReadToken("botTokenEnvironmentVariable");
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var part in SplitText(text))
            {
                var delay = _nextSend - DateTimeOffset.UtcNow;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                try
                {
                    using var response = await ApiAsync("chat.postMessage", token, new
                    {
                        channel = message.ConversationId,
                        thread_ts = string.IsNullOrWhiteSpace(message.ReplyToId) ? message.MessageId : message.ReplyToId,
                        text = part,
                        mrkdwn = false,
                        parse = "none",
                        unfurl_links = false,
                        unfurl_media = false
                    }, ct).ConfigureAwait(false);
                }
                finally { _nextSend = DateTimeOffset.UtcNow.AddSeconds(1); }
            }
        }
        finally { _sendGate.Release(); }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, ChannelWriter<ImMessage> writer, string ownUser,
        HashSet<string> seen, Queue<string> recent, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using var bytes = new MemoryStream();
            WebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return;
                if (frame.MessageType != WebSocketMessageType.Text || bytes.Length + frame.Count > MaxFrameBytes)
                    throw new IOException("Slack Socket Mode frame is unsupported or too large.");
                bytes.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);

            using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
            var root = document.RootElement;
            if (String(root, "type") == "disconnect")
            {
                if (String(root, "reason") == "link_disabled") throw new SlackApiException(true);
                return;
            }
            var envelopeId = String(root, "envelope_id");
            if (string.IsNullOrEmpty(envelopeId)) continue; // hello / control messages

            ImMessage? message = null;
            string? dedupKey = null;
            if (String(root, "type") == "events_api" && root.TryGetProperty("payload", out var payload)
                && payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("event", out var item))
            {
                message = ParseMessage(item, ownUser);
                if (message is not null)
                    dedupKey = String(payload, "event_id") ?? $"{message.ConversationId}:{message.MessageId}";
            }

            if (message is not null && dedupKey is not null && !seen.Contains(dedupKey))
            {
                // Reserve queue space before ACK. On overload, reconnect without ACK so Slack can retry.
                // Callback completion is never part of the receive/ACK path.
                if (!writer.TryWrite(message)) return;
                seen.Add(dedupKey);
                recent.Enqueue(dedupKey);
                if (recent.Count > 4096) seen.Remove(recent.Dequeue());
            }
            var ack = JsonSerializer.SerializeToUtf8Bytes(new { envelope_id = envelopeId });
            using var ackTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ackTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.SendAsync(new ArraySegment<byte>(ack), WebSocketMessageType.Text, true, ackTimeout.Token).ConfigureAwait(false);
        }
    }

    private static ImMessage? ParseMessage(JsonElement item, string ownUser)
    {
        if (item.ValueKind != JsonValueKind.Object || String(item, "type") != "message"
            || item.TryGetProperty("subtype", out _) || item.TryGetProperty("bot_id", out _)
            || item.TryGetProperty("bot_profile", out _)) return null;
        var user = String(item, "user");
        var channel = String(item, "channel");
        var timestamp = String(item, "ts");
        var text = String(item, "text");
        if (string.IsNullOrWhiteSpace(user) || user == ownUser || string.IsNullOrWhiteSpace(channel)
            || string.IsNullOrWhiteSpace(timestamp) || string.IsNullOrWhiteSpace(text)) return null;
        return new ImMessage("slack", channel, user, timestamp, text, String(item, "thread_ts"));
    }

    private string ReadToken(string setting)
    {
        if (!_options.Settings.TryGetValue(setting, out var variable) || string.IsNullOrWhiteSpace(variable))
            throw new InvalidOperationException($"Slack setting '{setting}' must name an environment variable.");
        var token = Environment.GetEnvironmentVariable(variable.Trim());
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException($"Slack credential for '{setting}' is missing.");
        return token.Trim();
    }

    private static string? String(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static IEnumerable<string> SplitText(string text)
    {
        // Count UTF-16 code units conservatively and never cut a surrogate pair.
        for (var offset = 0; offset < text.Length;)
        {
            var length = Math.Min(4000, text.Length - offset);
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])
                && char.IsLowSurrogate(text[offset + length])) length--;
            yield return text.Substring(offset, length);
            offset += length;
        }
    }

    private static async Task<JsonDocument> ApiAsync(string method, string token, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://slack.com/api/{method}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = body is null
                ? new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>())
                : JsonContent.Create(body);
            HttpResponseMessage response;
            try { response = await Http.SendAsync(request, ct).ConfigureAwait(false); }
            catch (HttpRequestException) { throw new IOException("Slack HTTP transport failed."); }
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
                {
                    var wait = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)
                        ?? TimeSpan.FromSeconds(5);
                    if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                    // Do not retry sooner than Retry-After; excessively long waits fail explicitly.
                    if (wait > TimeSpan.FromMinutes(5)) throw new SlackApiException(false);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new SlackApiException(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
                JsonDocument result;
                try { result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
                catch (JsonException) { throw new IOException("Slack returned an invalid API response."); }
                if (result.RootElement.ValueKind == JsonValueKind.Object
                    && result.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                    return result;
                var error = String(result.RootElement, "error");
                result.Dispose();
                throw new SlackApiException(error is "invalid_auth" or "not_authed" or "token_revoked"
                    or "account_inactive" or "missing_scope" or "not_allowed_token_type" or "app_not_enabled"
                    or "invalid_app_id");
            }
        }
    }

    private sealed class SlackApiException(bool permanent) : IOException(
        permanent ? "Slack authentication, scope, or app configuration was rejected."
            : "Slack API request failed; inspect Slack app configuration and service status.")
    {
        public bool Permanent { get; } = permanent;
    }
}
