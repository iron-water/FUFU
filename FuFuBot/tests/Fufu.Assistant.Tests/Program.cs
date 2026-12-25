using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Fufu.Assistant;

var root = Path.Combine(Path.GetTempPath(), "fufu-assistant-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = 0;
try
{
    var store = new AssistantRunStore(root);
    var tracker = new AssistantRunTracker(store, "test-session");
    var fake = new BlockingClient();
    using var session = new NativeCSharpChatSession(fake, sessionId: "test-session", modelId: "fake");
    session.Event += (_, e) => tracker.OnSessionEvent(e);

    var first = tracker.RegisterSubmission("same");
    await session.SendAsync("same");
    await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Check(Find(first).State == AssistantRunState.Running, "actual native user event starts the first turn");
    tracker.OnApprovalOpened("approval-1");
    Check(Find(first).State == AssistantRunState.AwaitingApproval, "approval marks current run as awaiting");
    tracker.OnApprovalClosed("unrelated");
    Check(Find(first).State == AssistantRunState.AwaitingApproval, "unrelated approval cannot resume it");
    tracker.OnApprovalClosed("approval-1");
    Check(Find(first).State == AssistantRunState.Running, "closing actual approval resumes it");
    var second = tracker.RegisterSubmission("same");
    await session.SendAsync("same");
    var third = tracker.RegisterSubmission("same");
    await session.SendAsync("same");
    Check(Find(second).State == AssistantRunState.Queued && Find(third).State == AssistantRunState.Queued,
        "identical pending prompts retain separate ids");
    fake.Release.TrySetResult();
    await WaitFor(() => Find(first).State == AssistantRunState.Completed && Find(third).State == AssistantRunState.Completed);
    Check(Find(first).Result == "answer-1" && Find(second).Result == "answer-2" && Find(third).Result == "answer-3",
        "native FIFO turns and duplicate texts map to the correct results");
    Check(Find(first).Owner == "fufu" && Find(first).Source == "local", "local ownership and source recorded");
    Check(new AssistantRunStore(root).Runs.Count == 3, "settled results persist independently of any window");

    fake.BlockAgain();
    var running = tracker.RegisterSubmission("running");
    await session.SendAsync("running");
    await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    var queuedA = tracker.RegisterSubmission("duplicate");
    await session.SendAsync("duplicate");
    var queuedB = tracker.RegisterSubmission("duplicate");
    await session.SendAsync("duplicate");
    await session.StopAsync();
    Check(Find(running).State == AssistantRunState.Cancelled, "real native cancellation settles active run as cancelled");
    Check(Find(queuedA).State == AssistantRunState.Cancelled && Find(queuedB).State == AssistantRunState.Cancelled,
        "queue-cleared cancels each duplicate without starting it");

    var rejected = tracker.RegisterSubmission("rejected");
    tracker.RejectSubmission(rejected, "not accepted");
    Check(Find(rejected).State == AssistantRunState.Failed && Find(rejected).Result == "not accepted", "rejected send is recorded");
    var orphan = tracker.RegisterSubmission("unfinished");
    var restarted = new AssistantRunStore(root);
    Check(restarted.Runs.Single(r => r.Id == orphan).State == AssistantRunState.Unknown,
        "restart marks unfinished run unknown, never replays it");
    Check(fake.Calls == 4, "restart made no model calls");
    Check(new AssistantRunStore(root).Runs.Single(r => r.Id == orphan).State == AssistantRunState.Unknown,
        "recovery transition itself is persisted");

    var invalidRoot = Path.Combine(root, "invalid");
    Directory.CreateDirectory(Path.Combine(invalidRoot, "assistant"));
    var invalidFile = Path.Combine(invalidRoot, "assistant", "runs.json");
    const string invalid = "{ not valid json";
    File.WriteAllText(invalidFile, invalid);
    var badStore = new AssistantRunStore(invalidRoot);
    var badTracker = new AssistantRunTracker(badStore, "s");
    badTracker.RegisterSubmission("do not overwrite");
    Check(badStore.StorageDiagnostic is not null && File.ReadAllText(invalidFile) == invalid,
        "corrupt file is preserved and saving is disabled with diagnosis");
    Check(badStore.Runs.Count == 1, "tracking remains available in memory after storage failure");

    var futureRoot = Path.Combine(root, "future");
    Directory.CreateDirectory(Path.Combine(futureRoot, "assistant"));
    var futureFile = Path.Combine(futureRoot, "assistant", "runs.json");
    const string future = "{\"version\":42,\"runs\":[]}";
    File.WriteAllText(futureFile, future);
    var futureStore = new AssistantRunStore(futureRoot);
    new AssistantRunTracker(futureStore, "s").RegisterSubmission("new");
    Check(futureStore.StorageDiagnostic is not null && File.ReadAllText(futureFile) == future,
        "future schema is never overwritten");

    var fixtureRoot = Path.Combine(root, "fixture");
    var fixture = new AssistantRunStore(fixtureRoot);
    var projected = new AssistantRunTracker(fixture, "s");
    var f = projected.RegisterSubmission("turn");
    projected.OnSessionEvent(UserMessage("m", "turn"));
    projected.OnSessionEvent(new SessionEvent.TurnSettled(SessionOutcome.Truncated, "budget"));
    Check(fixture.Runs.Single(r => r.Id == f).State == AssistantRunState.Unknown,
        "budget truncation is not declared completed");
    var interrupted = projected.RegisterSubmission("interrupt");
    projected.OnSessionEvent(UserMessage("m2", "interrupt"));
    projected.OnSessionEvent(new SessionEvent.TurnSettled(SessionOutcome.Interrupted, "connection lost"));
    Check(fixture.Runs.Single(r => r.Id == interrupted).State == AssistantRunState.Unknown,
        "interruption without observed stop is not claimed cancelled");
    var failed = projected.RegisterSubmission("fail");
    projected.OnSessionEvent(UserMessage("m3", "fail"));
    projected.OnSessionEvent(new SessionEvent.SessionError(SessionErrorKind.ModelFailed, "broken", null));
    projected.OnSessionEvent(new SessionEvent.TurnSettled(SessionOutcome.Failed, null));
    Check(fixture.Runs.Single(r => r.Id == failed).State == AssistantRunState.Failed && fixture.Runs.Single(r => r.Id == failed).Result == "broken",
        "failed turn retains actual error");
    var earlyActive = projected.RegisterSubmission("repeat");
    var earlyQueued = projected.RegisterSubmission("repeat");
    projected.OnSessionEvent(new SessionEvent.QueueCleared(["repeat"]));
    projected.OnSessionEvent(UserMessage("m4", "repeat"));
    projected.OnSessionEvent(new SessionEvent.ActivityChanged(SessionActivity.Cancelling));
    projected.OnSessionEvent(new SessionEvent.TurnSettled(SessionOutcome.Interrupted, "stopped"));
    Check(fixture.Runs.Single(r => r.Id == earlyQueued).Result!.Contains("尚未执行") &&
          fixture.Runs.Single(r => r.Id == earlyActive).State == AssistantRunState.Cancelled,
        "queue clear before active replay does not confuse duplicate prompts");

    var retainedActive = projected.RegisterSubmission("keep queued");
    for (var i = 0; i < 205; i++)
    {
        var id = projected.RegisterSubmission("reject " + i);
        projected.RejectSubmission(id, "rejected");
    }
    Check(fixture.Runs.Count(r => r.State == AssistantRunState.Failed) <= 200 &&
        fixture.Runs.Any(r => r.Id == retainedActive && r.State == AssistantRunState.Queued),
        "terminal retention is bounded without removing queued work");

    Console.WriteLine($"{checks} assistant checks passed");

    AssistantRun Find(string id) => store.Runs.Single(r => r.Id == id);
    void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
        checks++;
        Console.WriteLine("PASS: " + message);
    }
}
finally
{
    // Only the explicitly created unique test directory is removed.
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
}

static SessionEvent.MessageFinished UserMessage(string id, string text) =>
    new(id, new ChatMessage(id, MessageRole.User, null, [new TextBlock(text)], null, true), null);

static async Task WaitFor(Func<bool> condition)
{
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (!condition())
    {
        if (DateTime.UtcNow >= deadline) throw new TimeoutException("run state not reached");
        await Task.Delay(10);
    }
}

sealed class BlockingClient : IPureModelClient
{
    public TaskCompletionSource Entered { get; private set; } = NewSignal();
    public TaskCompletionSource Release { get; private set; } = NewSignal();
    public int Calls;
    public void BlockAgain() { Entered = NewSignal(); Release = NewSignal(); }
    public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
    {
        var number = Interlocked.Increment(ref Calls);
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return PureModelResponse.FromText("answer-" + number);
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
