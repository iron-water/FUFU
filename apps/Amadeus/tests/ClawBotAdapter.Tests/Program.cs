using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FuFuCode.Fufu.Im;

var root = Path.Combine(Path.GetTempPath(), "fufu-clawbot-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var handler = new FakeHandler();
    var received = new TaskCompletionSource<ImMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.QrStatuses.Enqueue("""{"status":"scaned"}""");
    handler.QrStatuses.Enqueue("""{"status":"confirmed","bot_token":"tok-1","ilink_bot_id":"bot-1","ilink_user_id":"user-1","baseurl":"https://ilink.example/"}""");
    handler.Updates.Enqueue("""
    {"ret":0,"get_updates_buf":"cursor-1","msgs":[
      {"message_type":1,"from_user_id":"user-1","message_id":"m-1","context_token":"ctx-1","item_list":[{"type":1,"text_item":{"text":"你好"}}]},
      {"message_type":2,"from_user_id":"user-1","message_id":"bot-1","context_token":"ctx-bot","item_list":[{"type":1,"text_item":{"text":"我是机器人"}}]},
      {"message_type":1,"from_user_id":"user-1","message_id":"m-2","context_token":"ctx-2","item_list":[{"type":2,"image_item":{}}]}
    ]}
    """);

    var adapter = new WeChatAdapter(Options(root), handler.Client, (content, png) =>
    {
        Assert(content == "https://weixin.example/qr", "QR content is shown to the presenter");
        Assert(png.Length > 0 && File.Exists(png), "QR PNG is rendered locally");
    });
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var run = adapter.RunAsync((message, _) =>
    {
        received.TrySetResult(message);
        return Task.CompletedTask;
    }, cts.Token);

    var message = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Assert(message.Platform == "wechat", "ClawBot reports the wechat platform");
    Assert(message.ConversationId == "user-1" && message.SenderId == "user-1", "Direct conversation maps to the sender");
    Assert(message.MessageId == "m-1" && message.Text == "你好", "Text item is parsed");
    Assert(File.Exists(Path.Combine(root, "credentials.json")), "Confirmed QR credentials are persisted");
    Assert(File.Exists(Path.Combine(root, "sync.json")), "Update cursor is persisted");
    Assert(File.ReadAllText(Path.Combine(root, "account.txt")).Contains("ilink_user_id=user-1"),
        "Account diagnostics expose the allowlist ID");

    var qrRequest = handler.Requests.First(r => r.Path.EndsWith("get_bot_qrcode"));
    Assert(qrRequest.Request.Method == HttpMethod.Post && qrRequest.Body.Contains("local_token_list"),
        "QR login uses the official POST request shape");
    Assert(Header(qrRequest.Request, "iLink-App-Id") == "bot", "iLink app header is present");
    Assert(Header(qrRequest.Request, "iLink-App-ClientVersion") == "132106", "iLink client version is present");
    Assert(Header(qrRequest.Request, "X-WECHAT-UIN") is { Length: > 0 }, "Replay token header is present");

    var longPoll = handler.Requests.First(r => r.Path.EndsWith("getupdates"));
    Assert(Header(longPoll.Request, "Authorization") == "Bearer tok-1", "Long poll uses the bot token");
    Assert(longPoll.Body.Contains("get_updates_buf"), "Long poll sends the opaque cursor");

    var splitText = new string('x', 1999) + "😀" + new string('y', 2500);
    handler.SendResponses.Enqueue("""{"ret":0,"message_id":"server-1"}""");
    handler.SendResponses.Enqueue("""{"ret":0,"message_id":"server-2"}""");
    await adapter.SendAsync(message, splitText, CancellationToken.None);
    var sends = handler.Requests.Where(r => r.Path.EndsWith("sendmessage")).ToList();
    var chunks = sends.Select(send => JsonDocument.Parse(send.Body).RootElement.GetProperty("msg"))
        .Select(msg => msg.GetProperty("item_list").EnumerateArray().First()
            .GetProperty("text_item").GetProperty("text").GetString()!).ToList();
    Assert(sends.Count == 3, "Long replies are split into bounded messages");
    Assert(string.Concat(chunks) == splitText, "Splitting preserves the complete reply");
    Assert(chunks.All(chunk => chunk.Length <= 2000 && !char.IsHighSurrogate(chunk[^1])),
        "Chunks never split a surrogate pair");
    var first = JsonDocument.Parse(sends[0].Body).RootElement.GetProperty("msg");
    Assert(first.GetProperty("to_user_id").GetString() == "user-1", "Reply targets the source user");
    Assert(first.GetProperty("context_token").GetString() == "ctx-1", "Reply echoes the inbound context_token");
    Assert(first.GetProperty("message_type").GetInt32() == 2, "Reply is marked as a bot message");
    Assert(Header(sends[0].Request, "Authorization") == "Bearer tok-1", "Send uses the bot token");

    cts.Cancel();
    try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (OperationCanceledException) { }
    catch (TimeoutException) { throw new Exception("RunAsync did not stop after cancellation"); }

    var expiredRoot = Path.Combine(root, "expired");
    Directory.CreateDirectory(expiredRoot);
    File.WriteAllText(Path.Combine(expiredRoot, "credentials.json"),
        """{"botToken":"tok-exp","botId":"bot-exp","userId":"user-exp","baseUrl":"https://ilink.example/"}""");
    var expiredHandler = new FakeHandler { AlwaysUpdates = """{"ret":-14}""" };
    var expired = new WeChatAdapter(Options(expiredRoot), expiredHandler.Client, (_, _) => { });
    await AssertThrowsAsync<InvalidOperationException>(() =>
        expired.RunAsync((_, _) => Task.CompletedTask, CancellationToken.None));
    Assert(!File.Exists(Path.Combine(expiredRoot, "credentials.json")), "Session expiry deletes the token");

    Console.WriteLine("PASS: ClawBot offline adapter checks");
}
finally
{
    try { Directory.Delete(root, true); } catch (Exception) { }
}

static ImChannelOptions Options(string root) => new()
{
    Enabled = true,
    AllowedSenders = ["user-1"],
    Settings = new Dictionary<string, string>
    {
        ["stateDirectory"] = root,
        ["baseUrl"] = "https://ilink.example/",
    },
};

static string? Header(HttpRequestMessage request, string name) =>
    request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

static async Task AssertThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Assert(bool value, string description)
{
    if (!value) throw new Exception(description);
    Console.WriteLine("PASS: " + description);
}

sealed class FakeHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    public Queue<string> QrStatuses { get; } = new();
    public Queue<string> Updates { get; } = new();
    public Queue<string> SendResponses { get; } = new();
    public string? AlwaysUpdates { get; init; }
    public ConcurrentQueue<CapturedRequest> Requests { get; } = new();
    public HttpClient Client { get; }
    public FakeHandler() => Client = new HttpClient(this) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new CapturedRequest(path, body, request));
        if (path.EndsWith("get_bot_qrcode", StringComparison.Ordinal))
            return Json("""{"qrcode":"q-1","qrcode_img_content":"https://weixin.example/qr"}""");
        if (path.EndsWith("get_qrcode_status", StringComparison.Ordinal))
        {
            lock (_gate)
                return Json(QrStatuses.Count > 0 ? QrStatuses.Dequeue() : """{"status":"wait"}""");
        }
        if (path.EndsWith("getupdates", StringComparison.Ordinal))
        {
            if (AlwaysUpdates is not null) return Json(AlwaysUpdates);
            lock (_gate)
                if (Updates.Count > 0) return Json(Updates.Dequeue());
            // Simulate the server holding the long poll until the test cancels it.
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (path.EndsWith("sendmessage", StringComparison.Ordinal))
        {
            lock (_gate)
                return Json(SendResponses.Count > 0 ? SendResponses.Dequeue() : """{"ret":0}""");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}

sealed record CapturedRequest(string Path, string Body, HttpRequestMessage Request);
