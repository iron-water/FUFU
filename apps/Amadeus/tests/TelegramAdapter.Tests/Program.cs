namespace FuFuCode.Fufu.Im;

public sealed record ImMessage(string Platform, string ConversationId, string SenderId, string MessageId, string Text, string? ReplyToId = null);

public interface IImAdapter
{
    string Platform { get; }
    Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct);
    Task SendAsync(ImMessage message, string text, CancellationToken ct);
}

public sealed class ImChannelOptions
{
    public bool Enabled { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();
    public List<string> AllowedSenders { get; set; } = new();
}

internal static class Program
{
    private static async Task Main()
    {
        var count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            count++;
        }
        static TelegramAdapter Create(ImChannelOptions options, HttpClient client) =>
            (TelegramAdapter)Activator.CreateInstance(typeof(TelegramAdapter),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                null, new object[] { options, client }, null)!;
        var type = typeof(TelegramAdapter);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var parse = type.GetMethod("ParseMessage", flags)!;
        ImMessage? Parse(string message)
        {
            using var doc = System.Text.Json.JsonDocument.Parse("{\"message\":" + message + "}");
            return (ImMessage?)parse.Invoke(null, new object[] { doc.RootElement });
        }
        const string valid = "{\"message_id\":42,\"from\":{\"id\":123,\"is_bot\":false},\"chat\":{\"id\":-456},\"text\":\"hello\",\"reply_to_message\":{\"message_id\":40}}";
        var received = Parse(valid)!;
        Check(received == new ImMessage("telegram", "-456", "123", "42", "hello", "40"), "mapping");
        Check(Parse(valid.Replace("\"is_bot\":false", "\"is_bot\":true")) is null, "bot rejected");
        Check(Parse(valid.Replace("\"text\":\"hello\"", "\"caption\":\"hello\"")) is null, "caption rejected");
        Check(Parse(valid.Replace("\"text\":\"hello\"", "\"text\":\"\"")) is null, "empty rejected");
        Check(Parse(valid.Replace("\"message_id\":42", "\"message_id\":0")) is null, "zero message rejected");
        Check(Parse(valid.Replace("\"from\":", "\"sender_chat\":{},\"from\":")) is null, "anonymous rejected");
        Check(Parse(valid.Replace("\"from\":", "\"not_from\":")) is null, "missing sender rejected");
        var split = type.GetMethod("SplitText", flags)!;
        string[] Split(string text) => ((IEnumerable<string>)split.Invoke(null, new object[] { text })!).ToArray();
        Check(Split("").Length == 0, "empty split");
        Check(Split(new string('x',4096)).Length == 1, "exact limit");
        var unicode = new string('x',4095) + "😀" + new string('y',4096);
        var parts = Split(unicode);
        Check(string.Concat(parts) == unicode && parts.All(p => p.Length <= 4096), "lossless bounded split");
        Check(parts.All(p => !char.IsHighSurrogate(p[^1]) && !char.IsLowSurrogate(p[0])), "surrogate boundaries");
        var disabled = new TelegramAdapter(new ImChannelOptions());
        await disabled.RunAsync((_, _) => throw new Exception("disabled callback"), default);
        await disabled.SendAsync(received, "hello", default);
        Check(disabled.Platform == "telegram", "disabled no credentials");
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        try { await disabled.RunAsync((_, _) => Task.CompletedTask, canceled.Token); throw new Exception("missing cancellation"); }
        catch (OperationCanceledException) { count++; }
        var enabled = new TelegramAdapter(new ImChannelOptions { Enabled = true });
        try { await enabled.RunAsync((_, _) => Task.CompletedTask, default); throw new Exception("missing token accepted"); }
        catch (InvalidOperationException ex) { Check(!ex.ToString().Contains("https://"), "sanitized token configuration error"); }
        var opts = (System.Text.Json.JsonSerializerOptions)type.GetField("JsonOptions", flags)!.GetValue(null)!;
        Check(System.Text.Json.JsonSerializer.Serialize(new { offset = (long?)null, timeout = 30 }, opts) == "{\"timeout\":30}", "null cursor omitted");
        Environment.SetEnvironmentVariable("FUFU_TELEGRAM_TEST_TOKEN", "123:ABC_def-123");
        var liveOptions = new ImChannelOptions { Enabled = true, Settings = new() { ["tokenEnvironmentVariable"] = "FUFU_TELEGRAM_TEST_TOKEN" } };
        static HttpResponseMessage Reply(string json, int status = 200) => new((System.Net.HttpStatusCode)status) { Content = new StringContent(json) };
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodies = new List<string>();
        using var pollClient = new HttpClient(new FakeHandler(async (request, token) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(token));
            if (bodies.Count == 1)
                return Reply("{\"ok\":true,\"result\":[{\"update_id\":10,\"message\":" + valid + "},{\"update_id\":11,\"message\":" + valid.Replace("\"is_bot\":false", "\"is_bot\":true") + "}]}");
            secondPoll.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply("{\"ok\":true,\"result\":[]}");
        }));
        var polling = Create(liveOptions,pollClient);
        var delivered = 0;
        using var pollingCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pollingTask = polling.RunAsync((_, _) => { delivered++; return Task.CompletedTask; }, pollingCancellation.Token);
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await polling.RunAsync((_, _) => Task.CompletedTask, default); throw new Exception("concurrent polling accepted"); }
        catch (InvalidOperationException) { count++; }
        pollingCancellation.Cancel();
        try { await pollingTask; throw new Exception("poll cancellation ignored"); }
        catch (OperationCanceledException) { count++; }
        using (var firstBody = System.Text.Json.JsonDocument.Parse(bodies[0]))
            Check(!firstBody.RootElement.TryGetProperty("offset", out _), "first request no offset");
        using (var secondBody = System.Text.Json.JsonDocument.Parse(bodies[1]))
            Check(secondBody.RootElement.GetProperty("offset").GetInt64() == 12 && delivered == 1, "cursor advances ignored update");
        var sendBodies = new List<string>();
        using var sendClient = new HttpClient(new FakeHandler(async (request, token) =>
        {
            sendBodies.Add(await request.Content!.ReadAsStringAsync(token));
            return Reply("{\"ok\":true,\"result\":{}}");
        }));
        await Create(liveOptions,sendClient).SendAsync(received, new string('x', 4097), default);
        Check(sendBodies.Count == 2, "chunk HTTP requests");
        using (var sent = System.Text.Json.JsonDocument.Parse(sendBodies[0]))
            Check(sent.RootElement.GetProperty("chat_id").GetInt64() == -456 && sent.RootElement.GetProperty("reply_parameters").GetProperty("message_id").GetInt32() == 42 && !sent.RootElement.TryGetProperty("parse_mode", out _), "plain text reply payload");
        var fallbackBodies = new List<string>();
        using var fallbackClient = new HttpClient(new FakeHandler(async (request, token) =>
        {
            fallbackBodies.Add(await request.Content!.ReadAsStringAsync(token));
            return Reply("{\"ok\":true,\"result\":{}}");
        }));
        await Create(liveOptions, fallbackClient).SendAsync(received with { MessageId = "external-id" }, "proactive", default);
        using (var sent = System.Text.Json.JsonDocument.Parse(fallbackBodies.Single()))
            Check(!sent.RootElement.TryGetProperty("reply_parameters", out _), "send without reply when source ID is not numeric");
        var rateCalls = 0;
        using var rateClient = new HttpClient(new FakeHandler((_, _) => Task.FromResult(++rateCalls == 1
            ? Reply("{\"ok\":false,\"error_code\":429,\"parameters\":{\"retry_after\":0}}", 429)
            : Reply("{\"ok\":true,\"result\":{}}"))));
        await Create(liveOptions,rateClient).SendAsync(received, "retry", default);
        Check(rateCalls == 2, "429 retry");
        using var forbiddenClient = new HttpClient(new FakeHandler((_, _) => Task.FromResult(Reply("{\"ok\":false,\"error_code\":401,\"description\":\"secret 123:ABC_def-123 https://sensitive\"}", 401))));
        try { await Create(liveOptions,forbiddenClient).SendAsync(received, "deny", default); throw new Exception("401 accepted"); }
        catch (Exception ex) when (ex.Message.Contains("code 401"))
        {
            Check(!ex.ToString().Contains("ABC_def") && !ex.ToString().Contains("https://sensitive"), "API error sanitized");
        }
        using var networkClient = new HttpClient(new FakeHandler((_, _) => throw new HttpRequestException("https://api.telegram.org/bot123:ABC_def-123/sendMessage")));
        try { await Create(liveOptions,networkClient).SendAsync(received, "deny", default); throw new Exception("network failure accepted"); }
        catch (Exception ex) when (ex.Message.Contains("code 0"))
        {
            Check(!ex.ToString().Contains("ABC_def") && ex.InnerException is null, "network error sanitized");
        }
        Environment.SetEnvironmentVariable("FUFU_TELEGRAM_TEST_TOKEN", null);
        Console.WriteLine($"PASS: {count} offline adapter checks");
    }
}

internal sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}
