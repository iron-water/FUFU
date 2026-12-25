using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Fufu.Im;

const string appId = "cli_test";
const string secret = "test-secret";
const string encryptKey = "test-encrypt-key";
const string token = "test-verification-token";
var eventPort = FreePort();
var apiPort = FreePort();
while (apiPort == eventPort) apiPort = FreePort();
var prefix = $"http://127.0.0.1:{eventPort}/feishu/events/";
Environment.SetEnvironmentVariable("FUFU_FEISHU_APP_SECRET", secret);
Environment.SetEnvironmentVariable("FUFU_FEISHU_ENCRYPT_KEY", encryptKey);
Environment.SetEnvironmentVariable("FUFU_FEISHU_VERIFICATION_TOKEN", token);

var options = new ImChannelOptions
{
    Enabled = true,
    Settings = new()
    {
        ["appId"] = appId,
        ["listenPrefix"] = prefix,
        ["clockSkewSeconds"] = "300"
    }
};
var adapter = new FeishuAdapter(options);
var received = new List<ImMessage>();
var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var cts = new CancellationTokenSource();
var running = adapter.RunAsync((message, _) =>
{
    lock (received) received.Add(message);
    signal.TrySetResult();
    return Task.CompletedTask;
}, cts.Token);
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
var failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    if (!ok) failures++;
}

async Task<(HttpStatusCode Status, string Body)> PostAsync(byte[] body, bool sign = true, string? ts = null, string? nonce = null)
{
    var timestamp = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
    nonce ??= Guid.NewGuid().ToString("N");
    using var request = new HttpRequestMessage(HttpMethod.Post, prefix) { Content = new ByteArrayContent(body) };
    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    if (sign) request.Headers.Add("X-Lark-Signature", Sign(timestamp, nonce, body));
    request.Headers.Add("X-Lark-Request-Timestamp", timestamp);
    request.Headers.Add("X-Lark-Request-Nonce", nonce);
    using var response = await client.SendAsync(request);
    return (response.StatusCode, await response.Content.ReadAsStringAsync());
}

await Task.Delay(300);
var challengePlain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
{
    challenge = "challenge-value", token, type = "url_verification"
}));
var challengeResult = await PostAsync(Encrypt(challengePlain), sign: false);
Check(challengeResult.Status == HttpStatusCode.OK && challengeResult.Body.Contains("challenge-value"), "encrypted URL challenge without signature");

var tampered = Encrypt(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
{
    challenge = "x", token = "wrong", type = "url_verification"
})));
var badChallenge = await PostAsync(tampered, sign: false);
Check(badChallenge.Status == HttpStatusCode.Unauthorized, "challenge token rejection");

string EventJson(string messageId, string senderType = "user", string text = "hello", string eventId = "evt_1", string? headerToken = null) =>
    JsonSerializer.Serialize(new
    {
        schema = "2.0",
        header = new { @event_id = eventId, @event_type = "im.message.receive_v1", @create_time = "1700000000000", @token = headerToken ?? token, @app_id = appId, @tenant_key = "tenant" },
        @event = new
        {
            sender = new { sender_id = new { open_id = "ou_user" }, sender_type = senderType },
            message = new { message_id = messageId, message_type = "text", chat_id = "oc_chat", chat_type = "p2p", content = JsonSerializer.Serialize(new { text }) }
        }
    });

var eventBody = Encrypt(Encoding.UTF8.GetBytes(EventJson("om_1")));
var eventResult = await PostAsync(eventBody);
Check(eventResult.Status == HttpStatusCode.OK, "signed encrypted text event accepted");
await signal.Task.WaitAsync(TimeSpan.FromSeconds(3));
lock (received)
{
    Check(received.Count == 1 && received[0].Platform == "feishu" && received[0].Text == "hello" &&
          received[0].ConversationId == "oc_chat" && received[0].SenderId == "ou_user" && received[0].MessageId == "om_1", "ImMessage mapping");
}

var duplicate = await PostAsync(Encrypt(Encoding.UTF8.GetBytes(EventJson("om_1"))));
await Task.Delay(200);
lock (received) Check(duplicate.Status == HttpStatusCode.OK && received.Count == 1, "message_id deduplication");

var bot = await PostAsync(Encrypt(Encoding.UTF8.GetBytes(EventJson("om_bot", senderType: "bot"))));
await Task.Delay(200);
lock (received) Check(bot.Status == HttpStatusCode.OK && received.Count == 1, "bot message filtered");

var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
var nonce = "fixed-nonce";
var firstReplayBody = Encrypt(Encoding.UTF8.GetBytes(EventJson("om_replay_a", eventId: "e_a")));
var firstReplay = await PostAsync(firstReplayBody, ts: ts, nonce: nonce);
var conflicting = await PostAsync(Encrypt(Encoding.UTF8.GetBytes(EventJson("om_replay_b", eventId: "e_b"))), ts: ts, nonce: nonce);
Check(firstReplay.Status == HttpStatusCode.OK && conflicting.Status == HttpStatusCode.Unauthorized, "nonce replay with different content rejected");

var stale = await PostAsync(Encrypt(Encoding.UTF8.GetBytes(EventJson("om_stale"))),
    ts: (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600).ToString());
Check(stale.Status == HttpStatusCode.Unauthorized, "stale timestamp rejected");

using var badSigRequest = new HttpRequestMessage(HttpMethod.Post, prefix) { Content = new ByteArrayContent(eventBody) };
badSigRequest.Headers.Add("X-Lark-Signature", new string('0', 64));
badSigRequest.Headers.Add("X-Lark-Request-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
badSigRequest.Headers.Add("X-Lark-Request-Nonce", "bad");
using var badSigResponse = await client.SendAsync(badSigRequest);
Check(badSigResponse.StatusCode == HttpStatusCode.Unauthorized, "invalid signature rejected");

var tamperedEvent = EventJson("om_token", headerToken: "wrong");
var badToken = await PostAsync(Encrypt(Encoding.UTF8.GetBytes(tamperedEvent)));
Check(badToken.Status == HttpStatusCode.Unauthorized, "verification token rejection");

var plainResponse = await PostAsync(Encoding.UTF8.GetBytes(EventJson("om_plain")));
Check(plainResponse.Status == HttpStatusCode.Unauthorized, "plaintext event rejected");

cts.Cancel();
await running.WaitAsync(TimeSpan.FromSeconds(5));
Check(cts.IsCancellationRequested, "cancellation stopped adapter");

// Substitute the private API origin ONLY in this external harness; production configuration
// deliberately forbids arbitrary origins to prevent credential exfiltration.
using var api = new HttpListener();
api.Prefixes.Add($"http://127.0.0.1:{apiPort}/");
api.Start();
typeof(FeishuAdapter).GetField("_apiBase", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
    .SetValue(adapter, new Uri($"http://127.0.0.1:{apiPort}"));
var tokenRequests = 0;
var sendRequests = 0;
var replyUuids = new List<string>();
var validWire = true;
var apiWorker = Task.Run(async () =>
{
    for (var i = 0; i < 6; i++)
    {
        var ctx = await api.GetContextAsync();
        using var reader = new StreamReader(ctx.Request.InputStream);
        using var data = JsonDocument.Parse(await reader.ReadToEndAsync());
        object result;
        if (ctx.Request.Url!.AbsolutePath == "/open-apis/auth/v3/tenant_access_token/internal")
        {
            tokenRequests++;
            validWire &= data.RootElement.GetProperty("app_id").GetString() == appId &&
                         data.RootElement.GetProperty("app_secret").GetString() == secret;
            result = new { code = 0, tenant_access_token = "token" + tokenRequests, expire = 7200 };
        }
        else
        {
            sendRequests++;
            replyUuids.Add(data.RootElement.GetProperty("uuid").GetString()!);
            using var content = JsonDocument.Parse(data.RootElement.GetProperty("content").GetString()!);
            validWire &= content.RootElement.GetProperty("text").GetString() == "reply text" &&
                         data.RootElement.GetProperty("msg_type").GetString() == "text" &&
                         ctx.Request.Headers["Authorization"] == "Bearer token" + tokenRequests;
            if (sendRequests <= 3)
                validWire &= ctx.Request.Url.AbsolutePath == "/open-apis/im/v1/messages/om_1/reply" &&
                             !data.RootElement.GetProperty("reply_in_thread").GetBoolean();
            else
                validWire &= ctx.Request.Url.PathAndQuery == "/open-apis/im/v1/messages?receive_id_type=chat_id" &&
                             data.RootElement.GetProperty("receive_id").GetString() == "oc_chat";
            if (sendRequests == 1)
            {
                ctx.Response.StatusCode = 400;
                result = new { code = 99991663 };
            }
            else result = new { code = 0 };
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }
});
await adapter.SendAsync(new("feishu", "oc_chat", "ou_user", "om_1", "hello"), "reply text", CancellationToken.None);
await adapter.SendAsync(new("feishu", "oc_chat", "ou_user", "om_1", "hello"), "reply text", CancellationToken.None);
await adapter.SendAsync(new("feishu", "oc_chat", "ou_user", "", "hello"), "reply text", CancellationToken.None);
await apiWorker.WaitAsync(TimeSpan.FromSeconds(5));
api.Stop();
Check(validWire, "official token/reply/create wire contracts");
Check(tokenRequests == 2 && sendRequests == 4, "token cache and HTTP400 expired-token refresh");
Check(replyUuids[0] == replyUuids[1] && replyUuids[1] != replyUuids[2], "retry preserves API idempotency uuid");

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures;

static int FreePort()
{
    using var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    return ((IPEndPoint)probe.LocalEndpoint).Port;
}

static byte[] Encrypt(byte[] plaintext)
{
    var key = SHA256.HashData(Encoding.UTF8.GetBytes(encryptKey));
    var iv = RandomNumberGenerator.GetBytes(16);
    using var aes = Aes.Create();
    aes.Key = key;
    var cipher = aes.EncryptCbc(plaintext, iv, PaddingMode.PKCS7);
    return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { encrypt = Convert.ToBase64String(iv.Concat(cipher).ToArray()) }));
}

static string Sign(string timestamp, string nonce, byte[] body)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(Encoding.UTF8.GetBytes(timestamp + nonce + encryptKey));
    hash.AppendData(body);
    return Convert.ToHexStringLower(hash.GetHashAndReset());
}
