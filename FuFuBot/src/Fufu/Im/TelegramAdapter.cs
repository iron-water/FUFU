using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Fufu.Im;

/// <summary>Telegram 官方 Bot API 文本渠道；授权由上层统一处理。</summary>
public sealed class TelegramAdapter : IImAdapter
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly HttpClient _client;
    private readonly bool _enabled;
    private readonly string? _tokenEnvironmentVariable;
    private long? _offset;
    private DateTimeOffset _lastUpdateAt;
    private int _running;

    public string Platform => "telegram";

    public TelegramAdapter(ImChannelOptions options) : this(options, Client) { }

    internal TelegramAdapter(ImChannelOptions options, HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _enabled = options.Enabled;
        options.Settings.TryGetValue("tokenEnvironmentVariable", out _tokenEnvironmentVariable);
    }

    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        ct.ThrowIfCancellationRequested();
        if (!_enabled) return;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("Telegram polling is already running on this adapter.");
        try
        {
            var token = GetToken();
            var failures = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Telegram may choose a smaller random update_id after a week without updates.
                // Do not retain a high-water mark indefinitely and hide all subsequent messages.
                if (_offset.HasValue && DateTimeOffset.UtcNow - _lastUpdateAt >= TimeSpan.FromDays(7))
                    _offset = null;

                JsonDocument response;
                try
                {
                    response = await RequestAsync(token, "getUpdates", new
                    {
                        offset = _offset,
                        timeout = 30,
                        limit = 100,
                        allowed_updates = new[] { "message" }
                    }, ct).ConfigureAwait(false);
                    failures = 0;
                }
                catch (TelegramRequestException ex) when (ex.Retryable)
                {
                    var seconds = ex.RetryAfter ?? Math.Min(60, Math.Pow(2, Math.Min(failures++, 6)));
                    await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble()), ct).ConfigureAwait(false);
                    continue;
                }

                using (response)
                {
                    if (!response.RootElement.TryGetProperty("result", out var updates) || updates.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException("Telegram returned an invalid update list.");
                    // Telegram returns updates in order; sort defensively before advancing the cursor.
                    var ordered = updates.EnumerateArray()
                        .Where(u => TryInt64(u, "update_id", out _))
                        .OrderBy(u => u.GetProperty("update_id").GetInt64());
                    foreach (var update in ordered)
                    {
                        ct.ThrowIfCancellationRequested();
                        var id = update.GetProperty("update_id").GetInt64();
                        if (id < 0 || id == long.MaxValue || (_offset.HasValue && id < _offset.Value)) continue;
                        var message = ParseMessage(update);
                        if (message is not null)
                            await onMessage(message, ct).ConfigureAwait(false);
                        // A callback failure exits without acknowledging this update. The host decides
                        // when to restart; previously completed updates remain skipped on this instance.
                        _offset = id + 1;
                        _lastUpdateAt = DateTimeOffset.UtcNow;
                    }
                }
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    public async Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(text);
        ct.ThrowIfCancellationRequested();
        if (!_enabled) return;
        if (message.Platform != Platform)
            throw new ArgumentException("Message belongs to a different platform.", nameof(message));
        if (!long.TryParse(message.ConversationId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId) || chatId == 0)
            throw new ArgumentException("Telegram conversation ID must be a nonzero numeric chat ID.", nameof(message));
        // Reply when the source is a real Telegram message; otherwise still deliver to the chat.
        int? replyId = int.TryParse(message.MessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedReplyId) && parsedReplyId > 0
            ? parsedReplyId : null;
        if (text.Length == 0) return;
        var token = GetToken();
        foreach (var part in SplitText(text))
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var response = await RequestAsync(token, "sendMessage", new
                    {
                        chat_id = chatId,
                        text = part,
                        reply_parameters = replyId is null ? null : new
                        {
                            message_id = replyId.Value,
                            allow_sending_without_reply = true
                        }
                    }, ct).ConfigureAwait(false);
                    break;
                }
                catch (TelegramRequestException ex) when (ex.Code == 429 && attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds((ex.RetryAfter ?? 1) + Random.Shared.NextDouble()), ct).ConfigureAwait(false);
                }
                // No retry for an ambiguous network/5xx failure: sendMessage has no idempotency key.
            }
        }
    }

    private string GetToken()
    {
        if (string.IsNullOrWhiteSpace(_tokenEnvironmentVariable))
            throw new InvalidOperationException("Telegram requires Settings.tokenEnvironmentVariable.");
        string? token;
        try { token = Environment.GetEnvironmentVariable(_tokenEnvironmentVariable); }
        catch (ArgumentException) { throw new InvalidOperationException("Telegram token environment variable name is invalid."); }
        // Validate before putting credentials in the URL. Never include the value in an exception.
        var colon = token?.IndexOf(':') ?? -1;
        if (token is null || colon <= 0 || colon == token.Length - 1 ||
            !token[..colon].All(c => c is >= '0' and <= '9') ||
            !token[(colon + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new InvalidOperationException("Telegram token environment variable is missing or invalid.");
        return token;
    }

    private static ImMessage? ParseMessage(JsonElement update)
    {
        if (!update.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            message.TryGetProperty("sender_chat", out _) ||
            !message.TryGetProperty("from", out var sender) || sender.ValueKind != JsonValueKind.Object ||
            !sender.TryGetProperty("is_bot", out var isBot) || isBot.ValueKind != JsonValueKind.False ||
            !TryInt64(sender, "id", out var senderId) ||
            !message.TryGetProperty("chat", out var chat) || !TryInt64(chat, "id", out var chatId) ||
            !TryInt64(message, "message_id", out var messageId) || messageId <= 0 ||
            !message.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
            string.IsNullOrEmpty(text.GetString())) return null;
        string? replyToId = null;
        if (message.TryGetProperty("reply_to_message", out var reply) && TryInt64(reply, "message_id", out var replyId))
            replyToId = replyId.ToString(CultureInfo.InvariantCulture);
        return new ImMessage("telegram", chatId.ToString(CultureInfo.InvariantCulture),
            senderId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture),
            text.GetString()!, replyToId);
    }

    private static bool TryInt64(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value);
    }

    private static IEnumerable<string> SplitText(string text)
    {
        // Conservative UTF-16 budget also meets Telegram's character limit. Preserve surrogate pairs.
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(4096, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]) && char.IsLowSurrogate(text[start + length]))
                length--;
            yield return text.Substring(start, length);
            start += length;
        }
    }

    private async Task<JsonDocument> RequestAsync(string token, string method, object body, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.telegram.org/bot{token}/{method}")
            {
                Content = JsonContent.Create(body, options: JsonOptions)
            };
            using var response = await _client.SendAsync(request, deadline.Token).ConfigureAwait(false);
            JsonDocument document;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new TelegramRequestException((int)response.StatusCode, IsRetryable((int)response.StatusCode));
            }
            if (response.IsSuccessStatusCode && document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return document;
            using (document)
            {
                var code = TryInt64(document.RootElement, "error_code", out var errorCode) && errorCode is >= 100 and <= 599
                    ? (int)errorCode : (int)response.StatusCode;
                double? retryAfter = null;
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("parameters", out var parameters) &&
                    TryInt64(parameters, "retry_after", out var seconds) && seconds >= 0)
                    retryAfter = Math.Min(seconds, 86400); // Bounded, cancellation-aware wait.
                throw new TelegramRequestException(code, IsRetryable(code), retryAfter);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) { throw new TelegramRequestException(0, true); }
        catch (HttpRequestException) { throw new TelegramRequestException(0, true); }
        catch (IOException) { throw new TelegramRequestException(0, true); }
    }

    private static bool IsRetryable(int code) => code is 408 or 429 || code >= 500;

    // Deliberately discard remote descriptions, request URLs and inner exceptions (token in URL).
    private sealed class TelegramRequestException(int code, bool retryable, double? retryAfter = null)
        : Exception($"Telegram Bot API request failed (code {code}).")
    {
        public int Code { get; } = code;
        public bool Retryable { get; } = retryable;
        public double? RetryAfter { get; } = retryAfter;
    }
}
