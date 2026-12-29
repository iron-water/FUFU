using System.Collections.Concurrent;
using FuFuCode.Fufu.Im;
using System.Reflection;
using System.Text.Json;
using FuFuCode.Core.Backend;

Assert(new ImSettings().Channels.Count == 5 && new ImSettings().Channels.Values.All(c => !c.Enabled),
    "All five channels are disabled by default");
var loaderRoot = Path.Combine(Path.GetTempPath(), "fufu-im-loader-" + Guid.NewGuid().ToString("N"));
var loaderSettings = new ImSettings();
loaderSettings.Channels["wechat"] = new ImChannelOptions
{
    Enabled = true,
    Settings = new Dictionary<string, string> { ["stateDirectory"] = loaderRoot },
};
var loaded = ImAdapterLoader.Load(loaderSettings);
Assert(loaded.Count == 1 && loaded[0].Adapter is WeChatAdapter && loaded[0].Adapter.Platform == "wechat",
    "Loader discovers the ClawBot adapter under the wechat channel");
var replies = new ConcurrentQueue<ImMessage>();
var adapter = new TestAdapter();
var options = new ImChannelOptions { Enabled = true, AllowedSenders = ["owner"] };
await using var host = new ImHost([(adapter, options)], (message, ct) =>
{
    replies.Enqueue(message);
    return Task.FromResult("reply:" + message.Text);
});
host.Start();
await adapter.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
await adapter.Emit(new("test", "room", "stranger", "1", "denied"));
await adapter.Emit(new("test", "room", "Owner", "case", "denied"));
await adapter.Emit(new("spoof", "room", "owner", "spoof", "denied"));
await adapter.Emit(new("test", "room", "owner", "empty", " "));
await adapter.Emit(new("test", "room", "owner", "long", new string('x', ImHost.MaxTextLength + 1)));
await adapter.Emit(new("test", "room", "owner", "2", "hello"));
await adapter.Emit(new("test", "room", "owner", "2", "hello"));
await adapter.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
await host.StopAsync();
Assert(replies.Count == 1, "Only authorized, unique messages reach the model");
Assert(adapter.Output.Single() == "reply:hello", "Reply is sent through the source adapter");

var closed = new TestAdapter();
await using var denyHost = new ImHost([(closed, new ImChannelOptions { Enabled = true })], (_, _) =>
    throw new Exception("Empty allowlist must never invoke reply"));
denyHost.Start();
await closed.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
await closed.Emit(new("test", "room", "owner", "3", "denied"));
await denyHost.StopAsync();
Assert(closed.Output.IsEmpty, "Empty allowlist fails closed");
var client = new TestModelClient();
using var service = new ImReplyService(client, "offline");
var origin = new ImMessage("test", "room", "owner", "4", "first secret");
await service.ReplyAsync(origin, CancellationToken.None);
await service.ReplyAsync(origin with { MessageId = "5", Text = "second" }, CancellationToken.None);
Assert(client.Requests[1].Messages.Count == 4, "Same conversation retains its own history");
foreach (var isolated in new[]
{
    origin with { SenderId = "other" },
    origin with { ConversationId = "other" },
    origin with { Platform = "other" },
})
{
    await service.ReplyAsync(isolated, CancellationToken.None);
    Assert(client.Requests[^1].Messages.Count == 2, "Platform, conversation and sender isolate history");
}
Assert(client.Requests.All(r => r.ToolNames.Count == 0 && r.ToolDefinitions?.Count == 0),
    "Remote model requests expose no tools");
client.ReturnTool = true;
var refused = await service.ReplyAsync(origin with { Text = "execute forbidden command" }, CancellationToken.None);
Assert(refused.Contains("不允许工具调用"), "Unsolicited model tool calls are rejected");
client.ReturnTool = false;
await service.ReplyAsync(origin with { Text = "after rejection" }, CancellationToken.None);
Assert(!client.Requests[^1].Messages.Any(m => m.Content == "execute forbidden command"),
    "Rejected tool turn is excluded from history");
var flaky = new TestAdapter();
var handled = new ConcurrentQueue<string>();
await using var resilientHost = new ImHost([(flaky, options)], (message, _) =>
{
    if (message.Text == "boom") throw new InvalidOperationException("simulated failure");
    handled.Enqueue(message.Text);
    return Task.FromResult("ok");
});
resilientHost.Start();
await flaky.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
await flaky.Emit(new("test", "room", "owner", "6", "boom"));
await flaky.Emit(new("test", "room", "owner", "7", "next"));
await flaky.Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
await resilientHost.StopAsync();
Assert(handled.SequenceEqual(["next"]), "A failed turn does not stop the channel");
Assert(flaky.Disposed, "Adapters are disposed when the host stops");
var parseSlack = typeof(SlackAdapter).GetMethod("ParseMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
foreach (var (json, accepted) in new[]
{
    ("""{"type":"message","user":"U1","channel":"C1","ts":"1.2","text":"hello","thread_ts":"1.0"}""", true),
    ("""{"type":"message","user":"BOT","channel":"C1","ts":"1.2","text":"loop"}""", false),
    ("""{"type":"message","user":"U1","channel":"C1","ts":"1.2","text":"loop","bot_id":"B1"}""", false),
    ("""{"type":"message","user":"U1","channel":"C1","ts":"1.2","text":"edit","subtype":"message_changed"}""", false),
    ("""{"type":"message","user":"U1","channel":"C1","ts":"1.2"}""", false),
})
{
    using var jsonDocument = JsonDocument.Parse(json);
    var parsed = (ImMessage?)parseSlack.Invoke(null, [jsonDocument.RootElement, "BOT"]);
    Assert((parsed is not null) == accepted, "Slack filters bot, edited and non-text events");
    if (parsed is not null) Assert(parsed.ReplyToId == "1.0", "Slack preserves thread identity");
}
var splitSlack = typeof(SlackAdapter).GetMethod("SplitText", BindingFlags.NonPublic | BindingFlags.Static)!;
var unicode = new string('x', 3999) + "😀" + new string('y', 4100);
var pieces = ((IEnumerable<string>)splitSlack.Invoke(null, [unicode])!).ToArray();
Assert(string.Concat(pieces) == unicode && pieces.All(p => p.Length <= 4000 && !char.IsHighSurrogate(p[^1])),
    "Slack Unicode splitting preserves text and surrogate pairs");
Console.WriteLine("All IM host smoke tests passed.");

static void Assert(bool value, string description)
{
    if (!value) throw new Exception(description);
    Console.WriteLine("PASS: " + description);
}

sealed class TestModelClient : IPureModelClient
{
    public List<PureModelRequest> Requests { get; } = [];
    public bool ReturnTool { get; set; }
    public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Task.FromResult(ReturnTool
            ? new PureModelResponse(null, [new PureToolCall("1", "run_command", "{}")])
            : new PureModelResponse("offline reply", []));
    }
}

sealed class TestAdapter : IImAdapter, IAsyncDisposable
{
    private Func<ImMessage, CancellationToken, Task>? _receive;
    public string Platform => "test";
    public bool Disposed { get; private set; }
    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<string> Output { get; } = new();
    public async Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        _receive = onMessage;
        Ready.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
    }
    public Task Emit(ImMessage message) => _receive!(message, CancellationToken.None);
    public Task SendAsync(ImMessage message, string text, CancellationToken ct)
    {
        Output.Enqueue(text);
        Sent.TrySetResult();
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
