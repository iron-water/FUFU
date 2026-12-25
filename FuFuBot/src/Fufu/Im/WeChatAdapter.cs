using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace FuFuCode.Fufu.Im;

/// <summary>
/// 微信 ClawBot 个人号文本渠道。协议与腾讯官方
/// <c>@tencent-weixin/openclaw-weixin</c> 的 iLink 实现对齐：
/// 扫码取得 bot_token，getupdates 长轮询收消息，sendmessage 必须回传 context_token。
/// 仅支持文本；不接管桌面会话、工具或本地记忆。
/// </summary>
public sealed class WeChatAdapter : IImAdapter
{
    private const string DefaultBaseUrl = "https://ilinkai.weixin.qq.com/";
    private const string ChannelVersion = "2.4.10";
    private const string ILinkAppId = "bot";
    // 0x00MMNNPP for 2.4.10.
    private const int ILinkAppClientVersion = (2 << 16) | (4 << 8) | 10;
    private const int LongPollTimeoutMs = 40_000;
    private const int SendTimeoutMs = 20_000;
    private const int QrRequestTimeoutMs = 40_000;
    private const int LoginSessionMs = 8 * 60_000;
    private const int MaxTextChars = 2000;
    private const int MaxContexts = 512;
    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly bool _enabled;
    private readonly string _stateDirectory;
    private readonly string _credentialsPath;
    private readonly string _cursorPath;
    private readonly string _qrPath;
    private readonly string _loginTextPath;
    private readonly string _accountPath;
    private readonly string _verifyCodePath;
    private readonly string? _tokenEnvironmentVariable;
    private readonly string? _baseUrlOverride;
    private readonly string _ilinkBotId;
    private readonly string _ilinkUserId;
    private readonly string _botAgent;
    private readonly Action<string, string>? _qrPresenter;
    private readonly Dictionary<string, string> _contextTokens = new(StringComparer.Ordinal);
    private readonly Queue<string> _contextOrder = new();
    private readonly object _contextGate = new();
    private Credentials? _credentials;
    private string _cursor = "";
    private int _running;

    public string Platform => "wechat";

    public WeChatAdapter(ImChannelOptions options) : this(options, SharedHttp, null) { }

    /// <summary>Offline-test seam: caller owns the client and can suppress QR window display.</summary>
    internal WeChatAdapter(ImChannelOptions options, HttpClient httpClient, Action<string, string>? qrPresenter)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        _http = httpClient;
        _qrPresenter = qrPresenter;
        _enabled = options.Enabled;
        string Get(string name, string fallback = "") =>
            options.Settings.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value.Trim() : fallback;

        var configuredState = Get("stateDirectory");
        if (configuredState.Length == 0)
            configuredState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FufuPet", "clawbot");
        _stateDirectory = Path.GetFullPath(configuredState);
        _credentialsPath = Path.Combine(_stateDirectory, "credentials.json");
        _cursorPath = Path.Combine(_stateDirectory, "sync.json");
        _qrPath = Path.Combine(_stateDirectory, "login-qr.png");
        _loginTextPath = Path.Combine(_stateDirectory, "login.txt");
        _accountPath = Path.Combine(_stateDirectory, "account.txt");
        _verifyCodePath = Path.Combine(_stateDirectory, Get("verifyCodeFile", "verify-code.txt"));
        _tokenEnvironmentVariable = NullIfEmpty(Get("botTokenEnvironmentVariable"));
        _baseUrlOverride = NullIfEmpty(Get("baseUrl"));
        _ilinkBotId = Get("ilinkBotId");
        _ilinkUserId = Get("ilinkUserId");
        _botAgent = Limit(Get("botAgent", "FUFU/1.0"), 256);
    }

    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        if (!_enabled) return;
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("ClawBot adapter is already running.");
        try
        {
            _credentials ??= LoadCredentials();
            _credentials ??= await LoginAsync(ct).ConfigureAwait(false);
            await ReceiveAsync(_credentials, onMessage, ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    public async Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(text);
        if (!_enabled) return;
        if (!string.Equals(message.Platform, Platform, StringComparison.Ordinal))
            throw new ArgumentException("The message belongs to another platform.", nameof(message));
        if (string.IsNullOrWhiteSpace(text)) return;
        if (string.IsNullOrWhiteSpace(message.ConversationId) || message.ConversationId.Length > ImHost.MaxIdLength)
            throw new ArgumentException("ClawBot conversation ID is invalid.", nameof(message));
        var credentials = _credentials ?? LoadCredentials()
            ?? throw new InvalidOperationException("ClawBot is not logged in.");
        var contextToken = ContextFor(message.ConversationId);
        foreach (var part in SplitText(text))
        {
            var msg = new Dictionary<string, object?>
            {
                ["from_user_id"] = "",
                ["to_user_id"] = message.ConversationId,
                ["client_id"] = "fufu-" + Guid.NewGuid().ToString("N"),
                ["message_type"] = 2,
                ["message_state"] = 2,
                ["item_list"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = 1,
                        ["text_item"] = new Dictionary<string, object?> { ["text"] = part }
                    }
                }
            };
            if (contextToken is not null) msg["context_token"] = contextToken;
            var body = new Dictionary<string, object?>
            {
                ["msg"] = msg,
                ["base_info"] = BuildBaseInfo()
            };
            using var response = await PostAsync(credentials.BaseUrl, "ilink/bot/sendmessage", body,
                credentials.BotToken, SendTimeoutMs, ct).ConfigureAwait(false)
                ?? throw new IOException("ClawBot returned an empty send response.");
            var ret = Int(response.RootElement, "ret");
            var errcode = Int(response.RootElement, "errcode");
            if (ret == -14 || errcode == -14)
            {
                ExpireCredentials();
                throw new InvalidOperationException("ClawBot session expired; scan a new QR code.");
            }
            if (ret != 0 || errcode != 0)
                throw new IOException($"ClawBot send failed (ret={ret}, errcode={errcode}).");
        }
    }

    private async Task<Credentials> LoginAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(LoginSessionMs);
        for (var attempt = 0; attempt < 3 && DateTimeOffset.UtcNow < deadline; attempt++)
        {
            var baseUrl = NormalizeBaseUrl(_baseUrlOverride ?? DefaultBaseUrl);
            var (qrcode, content) = await RequestQrAsync(baseUrl, ct).ConfigureAwait(false);
            ShowQr(content);
            var credentials = await PollQrAsync(baseUrl, qrcode, deadline, ct).ConfigureAwait(false);
            if (credentials is not null)
            {
                SaveCredentials(credentials);
                return credentials;
            }
        }
        throw new InvalidOperationException("ClawBot login expired or was not confirmed; a new QR code is required.");
    }

    private async Task<(string QrCode, string Content)> RequestQrAsync(string baseUrl, CancellationToken ct)
    {
        using var document = await PostAsync(baseUrl, "ilink/bot/get_bot_qrcode?bot_type=3",
            new { local_token_list = Array.Empty<string>() }, null, QrRequestTimeoutMs, ct).ConfigureAwait(false)
            ?? throw new IOException("ClawBot returned an empty QR response.");
        var qrcode = String(document.RootElement, "qrcode");
        var content = String(document.RootElement, "qrcode_img_content");
        if (string.IsNullOrWhiteSpace(qrcode) || string.IsNullOrWhiteSpace(content))
            throw new IOException("ClawBot QR response is missing fields.");
        return (qrcode, content);
    }

    private async Task<Credentials?> PollQrAsync(string baseUrl, string qrcode, DateTimeOffset deadline,
        CancellationToken ct)
    {
        var verifyCode = ReadVerifyCode();
        while (DateTimeOffset.UtcNow < deadline)
        {
            var endpoint = "ilink/bot/get_qrcode_status?qrcode=" + Uri.EscapeDataString(qrcode);
            if (!string.IsNullOrEmpty(verifyCode))
                endpoint += "&verify_code=" + Uri.EscapeDataString(verifyCode);
            JsonDocument? document;
            try
            {
                document = await GetAsync(baseUrl, endpoint, QrRequestTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The status endpoint may hold the request; a client timeout is a normal wait.
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                continue;
            }

            using (document)
            {
                if (document is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    continue;
                }

                var root = document.RootElement;
                switch (String(root, "status"))
                {
                    case "confirmed":
                    {
                        var token = String(root, "bot_token");
                        var botId = String(root, "ilink_bot_id");
                        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(botId))
                            throw new IOException("ClawBot login confirmation is missing credentials.");
                        var confirmedBase = String(root, "baseurl");
                        var credentials = new Credentials(token, botId, String(root, "ilink_user_id") ?? "",
                            NormalizeBaseUrl(string.IsNullOrWhiteSpace(confirmedBase) ? baseUrl : confirmedBase));
                        SaveAccount(credentials);
                        return credentials;
                    }
                    case "expired":
                    case "verify_code_blocked":
                        return null;
                    case "binded_redirect":
                        throw new InvalidOperationException(
                            "This ClawBot account is already bound; reset the channel first.");
                    case "scaned_but_redirect":
                    {
                        var host = String(root, "redirect_host");
                        if (!string.IsNullOrWhiteSpace(host))
                            baseUrl = NormalizeBaseUrl("https://" + host);
                        break;
                    }
                    case "need_verifycode":
                        // A new prompt invalidates the previous code (wrong or expired).
                        verifyCode = ReadVerifyCode();
                        if (verifyCode is null)
                            WriteLoginInstruction("手机微信显示了验证码。请把数字写入 " + _verifyCodePath +
                                "，再等待连接。");
                        break;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        return null;
    }

    private async Task ReceiveAsync(Credentials credentials, Func<ImMessage, CancellationToken, Task> onMessage,
        CancellationToken ct)
    {
        _cursor = LoadCursor();
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            JsonDocument? document;
            try
            {
                document = await PostAsync(credentials.BaseUrl, "ilink/bot/getupdates",
                    new
                    {
                        get_updates_buf = _cursor,
                        base_info = BuildBaseInfo()
                    }, credentials.BotToken, LongPollTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The server holds the long poll for ~35 s; a client timeout is normal.
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                failures++;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures, 5))), ct)
                    .ConfigureAwait(false);
                continue;
            }

            if (document is null) continue;
            using (document)
            {
                var root = document.RootElement;
                var ret = Int(root, "ret");
                var errcode = Int(root, "errcode");
                if (ret == -14 || errcode == -14)
                {
                    ExpireCredentials();
                    throw new InvalidOperationException("ClawBot session expired; scan a new QR code.");
                }
                if (ret != 0 || errcode != 0)
                {
                    failures++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures, 5))), ct)
                        .ConfigureAwait(false);
                    continue;
                }

                failures = 0;
                if (String(root, "get_updates_buf") is { Length: > 0 } cursor)
                {
                    _cursor = cursor;
                    SaveCursor(cursor);
                }
                if (!root.TryGetProperty("msgs", out var messages) || messages.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in messages.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var message = ParseMessage(item);
                    if (message is null) continue;
                    await onMessage(message, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private ImMessage? ParseMessage(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Int(item, "message_type") == 2) return null;
        var from = String(item, "from_user_id");
        if (string.IsNullOrWhiteSpace(from) || from.Length > ImHost.MaxIdLength) return null;
        var messageId = StringOrNumber(item, "message_id")
            ?? FirstItemId(item)
            ?? String(item, "msg_id")
            ?? StringOrNumber(item, "svr_id")
            ?? StringOrNumber(item, "seq");
        if (string.IsNullOrWhiteSpace(messageId) || messageId.Length > ImHost.MaxIdLength) return null;
        if (!item.TryGetProperty("item_list", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;
        var text = new StringBuilder();
        foreach (var element in items.EnumerateArray())
        {
            if (Int(element, "type") != 1 || !element.TryGetProperty("text_item", out var textItem)) continue;
            var value = String(textItem, "text");
            if (!string.IsNullOrEmpty(value)) text.Append(value);
        }
        if (text.Length == 0) return null;
        var contextToken = String(item, "context_token");
        if (!string.IsNullOrWhiteSpace(contextToken)) CacheContext(from, contextToken);
        return new ImMessage(Platform, from, from, messageId, text.ToString());
    }

    private static string? FirstItemId(JsonElement item)
    {
        if (!item.TryGetProperty("item_list", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        foreach (var element in items.EnumerateArray())
        {
            var id = String(element, "msg_id");
            if (!string.IsNullOrWhiteSpace(id)) return id;
        }
        return null;
    }

    private async Task<JsonDocument?> PostAsync(string baseUrl, string endpoint, object body, string? token,
        int timeoutMs, CancellationToken ct)
    {
        using var request = BuildRequest(HttpMethod.Post, Url(baseUrl, endpoint), token);
        request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8,
            "application/json");
        return await SendAsync(request, timeoutMs, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument?> GetAsync(string baseUrl, string endpoint, int timeoutMs,
        CancellationToken ct)
    {
        using var request = BuildRequest(HttpMethod.Get, Url(baseUrl, endpoint), null);
        return await SendAsync(request, timeoutMs, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument?> SendAsync(HttpRequestMessage request, int timeoutMs,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw;
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new IOException($"ClawBot HTTP {(int)response.StatusCode}.");
            var text = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                throw new IOException("ClawBot returned invalid JSON.");
            }
        }
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string url, string? token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("AuthorizationType", "ilink_bot_token");
        request.Headers.TryAddWithoutValidation("X-WECHAT-UIN", RandomWechatUin());
        request.Headers.TryAddWithoutValidation("iLink-App-Id", ILinkAppId);
        request.Headers.TryAddWithoutValidation("iLink-App-ClientVersion",
            ILinkAppClientVersion.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private object BuildBaseInfo() => new { channel_version = ChannelVersion, bot_agent = _botAgent };

    private Credentials? LoadCredentials()
    {
        if (!string.IsNullOrEmpty(_tokenEnvironmentVariable))
        {
            var token = Environment.GetEnvironmentVariable(_tokenEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("ClawBot bot token environment variable is missing.");
            return new Credentials(token.Trim(), _ilinkBotId, _ilinkUserId,
                NormalizeBaseUrl(_baseUrlOverride ?? DefaultBaseUrl));
        }

        try
        {
            if (!File.Exists(_credentialsPath)) return null;
            if (new FileInfo(_credentialsPath).Length > 64 * 1024) return null;
            var stored = JsonSerializer.Deserialize<StoredCredentials>(File.ReadAllText(_credentialsPath), JsonOptions);
            if (stored is null || string.IsNullOrWhiteSpace(stored.BotToken)) return null;
            return new Credentials(stored.BotToken,
                stored.BotId ?? "", stored.UserId ?? "",
                NormalizeBaseUrl(_baseUrlOverride ?? stored.BaseUrl ?? DefaultBaseUrl));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveCredentials(Credentials credentials)
    {
        Directory.CreateDirectory(_stateDirectory);
        var json = JsonSerializer.Serialize(new StoredCredentials
        {
            BotToken = credentials.BotToken,
            BotId = credentials.BotId,
            UserId = credentials.UserId,
            BaseUrl = credentials.BaseUrl
        }, JsonOptions);
        var temporary = _credentialsPath + ".tmp";
        File.WriteAllText(temporary, json, new UTF8Encoding(false));
        File.Move(temporary, _credentialsPath, true);
    }

    private void ExpireCredentials()
    {
        _credentials = null;
        _cursor = "";
        lock (_contextGate)
        {
            _contextTokens.Clear();
            _contextOrder.Clear();
        }
        DeleteQuietly(_credentialsPath);
        DeleteQuietly(_cursorPath);
    }

    private string LoadCursor()
    {
        try
        {
            if (!File.Exists(_cursorPath)) return "";
            if (new FileInfo(_cursorPath).Length > 1024 * 1024) return "";
            var stored = JsonSerializer.Deserialize<CursorState>(File.ReadAllText(_cursorPath), JsonOptions);
            return stored?.GetUpdatesBuf ?? "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    private void SaveCursor(string cursor)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(_cursorPath,
                JsonSerializer.Serialize(new CursorState { GetUpdatesBuf = cursor }, JsonOptions),
                new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed cursor save only causes a replayed long-poll; never fail the channel.
        }
    }

    private void CacheContext(string conversationId, string contextToken)
    {
        lock (_contextGate)
        {
            _contextTokens[conversationId] = contextToken;
            _contextOrder.Enqueue(conversationId);
            while (_contextTokens.Count > MaxContexts && _contextOrder.Count > 0)
                _contextTokens.Remove(_contextOrder.Dequeue());
        }
    }

    private string? ContextFor(string conversationId)
    {
        lock (_contextGate)
        {
            return _contextTokens.TryGetValue(conversationId, out var token) ? token : null;
        }
    }

    private void ShowQr(string content)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(_loginTextPath, content, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        string? pngPath = null;
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            File.WriteAllBytes(_qrPath, png.GetGraphic(10));
            pngPath = _qrPath;
        }
        catch (Exception)
        {
            // Fall back to login.txt if QR rendering is unavailable.
        }

        if (_qrPresenter is not null)
        {
            _qrPresenter(content, pngPath ?? "");
            return;
        }
        if (pngPath is not null) OpenQuietly(pngPath);
    }

    private void WriteLoginInstruction(string text)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(Path.Combine(_stateDirectory, "verify-code-instructions.txt"),
                text + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort user instruction.
        }
    }

    private string? ReadVerifyCode()
    {
        try
        {
            if (!File.Exists(_verifyCodePath)) return null;
            var code = File.ReadAllText(_verifyCodePath).Trim();
            if (code.Length is > 0 and <= 32)
            {
                File.Delete(_verifyCodePath);
                return code;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retry next poll.
        }
        return null;
    }

    private void SaveAccount(Credentials credentials)
    {
        try
        {
            Directory.CreateDirectory(_stateDirectory);
            File.WriteAllText(_accountPath,
                $"ilink_bot_id={credentials.BotId}{Environment.NewLine}" +
                $"ilink_user_id={credentials.UserId}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-secret diagnostics only.
        }
    }

    private static void OpenQuietly(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // The login.txt fallback remains available.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static IEnumerable<string> SplitText(string text)
    {
        for (var offset = 0; offset < text.Length;)
        {
            var length = Math.Min(MaxTextChars, text.Length - offset);
            if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])
                && char.IsLowSurrogate(text[offset + length])) length--;
            yield return text.Substring(offset, length);
            offset += length;
        }
    }

    private static string NormalizeBaseUrl(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new InvalidOperationException("ClawBot baseUrl must be an absolute https URL.");
        return uri.GetLeftPart(UriPartial.Authority) + "/";
    }

    private static string Url(string baseUrl, string endpoint) =>
        new Uri(new Uri(NormalizeBaseUrl(baseUrl)), endpoint).ToString();

    private static string RandomWechatUin()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Limit(string value, int max) => value.Length <= max ? value : value[..max];

    private static string? String(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static string? StringOrNumber(JsonElement element, string name) => String(element, name);

    private static int Int(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return 0;
    }

    private sealed record Credentials(string BotToken, string BotId, string UserId, string BaseUrl);

    private sealed class StoredCredentials
    {
        public string? BotToken { get; set; }
        public string? BotId { get; set; }
        public string? UserId { get; set; }
        public string? BaseUrl { get; set; }
    }

    private sealed class CursorState
    {
        public string? GetUpdatesBuf { get; set; }
    }
}
