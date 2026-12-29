using System.Buffers.Binary;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Plugins;
using FuFuCode.Fufu.Integration.ComputerUse;

var passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
async Task Cancelled(Func<Task> action, string name)
{
    try { await action(); throw new Exception("Expected cancellation: " + name); }
    catch (OperationCanceledException) { passed++; Console.WriteLine("PASS " + name); }
}
var desktop = new ScreenArea(-1920, -200, 3840, 1280);
Check(ComputerUseCoordinates.NormalizeAbsolute(new(-1920,-200), desktop) == new ScreenPoint(0,0), "negative virtual origin");
Check(ComputerUseCoordinates.NormalizeAbsolute(new(1919,1079), desktop) == new ScreenPoint(65535,65535), "absolute endpoint normalization");
Check(ComputerUseCoordinates.DipToPixels(100, 1.5) == 150, "mixed DPI size conversion");
foreach (var p in new[] {new ScreenPoint(-1920,0), new ScreenPoint(-1,1079), new ScreenPoint(-1000,500)})
{
    var placement = ComputerUseCoordinates.PlaceBeside(p, new(-1920,0,1920,1080), 200,300);
    Check(placement is { } q && !new ScreenArea(q.X,q.Y,200,300).Contains(p), "edge target avoidance " + p);
}
Check(ComputerUseCoordinates.PlaceBeside(new(5,5),new(0,0,10,10),10,10) is null, "no room fails closed");

var log = new List<string>();
var backend = new FakeBackend(log);
var motion = new FakeMotion(log);
var guard = new FakeGuard(log);
var decorated = new PetComputerUseBackend(backend,motion,guard);
var context = new ComputerUseActionContext(ComputerUseDeliveryMode.Foreground, Route: ComputerUseRouteMode.Win32);
var click = new ComputerUseMouseRequest("click",100,100,0,context);
var pending = decorated.MouseAsync(click);
await motion.Started.Task;
Check(backend.Clicks == 0, "no click before movement completes");
motion.Arrived.SetResult();
Check((await pending).Success, "click succeeds after arrival");
Check(string.Join(",",log) == "observe,move,arrived,recheck,click,restore", "observe move recheck click restore order");
Check(backend.Clicks == 1, "exactly one backend click");

log.Clear(); motion = new FakeMotion(log); guard = new FakeGuard(log) { Current = false };
decorated = new(backend,motion,guard);
pending = decorated.MouseAsync(click); await motion.Started.Task; motion.Arrived.SetResult();
Check(!(await pending).Success && backend.Clicks == 1 && log.Contains("restore"), "stale target restores without click");

log.Clear(); motion = new FakeMotion(log); guard = new FakeGuard(log); decorated = new(backend,motion,guard);
using (var cancel = new CancellationTokenSource())
{
    pending = decorated.MouseAsync(click,cancel.Token); await motion.Started.Task; cancel.Cancel();
    await Cancelled(async () => await pending, "cancel during movement");
    Check(backend.Clicks == 1 && log.Contains("cancel-restore"), "cancel restores and emits no input");
}
Check(!(await decorated.MouseAsync(click with { Context = new() })).Success && backend.Clicks == 1, "background never promoted");
using (var cancel = new CancellationTokenSource())
{
    cancel.Cancel(); await Cancelled(() => decorated.MouseAsync(click,cancel.Token), "pre-cancelled action");
}
using (var lifetime = new ComputerUseLifetime())
{
    Check(!lifetime.Enabled, "disabled by default");
    try { lifetime.Enter(default); throw new Exception("disabled entry allowed"); } catch (InvalidOperationException) { passed++; }
    lifetime.Enable(); using var operation = lifetime.Enter(default); lifetime.Stop();
    Check(operation.IsCancellationRequested && !lifetime.Enabled, "stop cancels outstanding generation");
    lifetime.Enable(); using var next = lifetime.Enter(default);
    Check(!next.IsCancellationRequested, "explicit re-enable creates fresh generation");
}

// Minimal PNG header fixture; tests do not capture the desktop or decode an image.
byte[] Png(int width, int height)
{
    var b = new byte[24]; new byte[] {137,80,78,71,13,10,26,10}.CopyTo(b,0);
    "IHDR"u8.CopyTo(b.AsSpan(12)); BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(16),width);
    BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(20),height); return b;
}
var clock = new FakeClock();
using var store = new ComputerUseCaptureStore(new(MaxImageBytes:100,MaxTotalBytes:200,MaxCount:2,TimeToLive:TimeSpan.FromSeconds(10)),clock);
var png = Png(2,3);
var marker = store.Add("shot",png,2,3,new(-1920,-200));
Check(!marker.Contains(Convert.ToBase64String(png)), "marker contains no base64");
png[0] = 0;
Check(store.Resolve("shot",marker)![0] == 137, "store owns defensive copy");
Check(store.Resolve("forged",marker) is null && store.Resolve("shot",marker + " ") is null, "exact call and marker authentication");
var client = new FakeClient(); var bridge = new ComputerUseImageBridge(client,store);
var messages = new PureAgentMessage[] {
    new(PureAgentRole.Assistant,"",ToolCalls:[new("shot","computer_screenshot","{}"),new("other","read_file","{}")]),
    new(PureAgentRole.Tool,marker,"shot"),new(PureAgentRole.Tool,"ok","other") };
var request = new PureModelRequest(messages,[]);
var converted = bridge.Transform(request);
Check(converted.Messages.Count == 4 && converted.Messages[^1].Role == PureAgentRole.User && converted.Messages[^1].Images?.Count == 1, "completed batch gets User+Images");
Check(messages.Length == 3 && messages.All(m => m.Images is null), "history remains image-free");
Check(bridge.Transform(request).Messages[^1].Images?.Count == 1, "stateless retry receives image again");
Check(bridge.Transform(request with { Messages = messages.Take(2).ToArray() }).Messages.Count == 2, "incomplete tool batch not interrupted");
await bridge.GenerateAsync(request);
Check(client.Last?.Messages[^1].Images?.Count == 1, "non-streaming bridge delegates image");
var callbacks = new ModelStreamCallbacks(); await bridge.GenerateStreamingAsync(request,callbacks);
Check(ReferenceEquals(client.Callbacks,callbacks), "streaming callbacks preserved");
clock.Now += TimeSpan.FromSeconds(11);
Check(ReferenceEquals(bridge.Transform(request),request), "expired observation not reconstructed from history");
store.Add("a",Png(1,1),1,1,new());store.Add("b",Png(1,1),1,1,new());store.Add("c",Png(1,1),1,1,new());
store.Clear(); Check(store.Resolve("shot",marker) is null, "clear invalidates images");
try { store.Add("bad",Png(1,1),2,2,new()); throw new Exception("invalid dimensions accepted"); }
catch (ArgumentException) { passed++; }
var transport = new FakeTransport();
var input = new AbsoluteComputerInput(transport,UnsupportedInput.Instance);
Check(input.Click(-1920,-200,MouseButton.Left), "fake absolute click accepted");
Check(transport.Packets.Count == 3 && transport.Packets[0].Flags == 0xC001 && transport.Packets[0].X == 0 && transport.Packets[0].Y == 0,
    "click has one normalized ABSOLUTE VIRTUALDESK move");
Check(transport.Packets[1].Flags == 2 && transport.Packets[2].Flags == 4, "one down/up pair");
input.DoubleClick(1919,1079);
Check(transport.Packets.Count == 5 && transport.Packets[0].X == 65535 && transport.Packets[0].Y == 65535, "double click uses corrected move once");
var surface = new FakeSurface();
var coordinator = new ComputerUseMotionCoordinator(surface);
try { await coordinator.MoveBesideAsync(new(),default); throw new Exception("Expected failed movement"); }
catch (InvalidOperationException) { Check(surface.Restored == 1, "failed movement restores acquired UI state"); }
surface.Fail = false;
await using (await coordinator.MoveBesideAsync(new(),default)) { Check(surface.Restored == 1, "lease retains pause until input completes"); }
Check(surface.Restored == 2, "lease restores after input");
Console.WriteLine($"{passed} assertions passed; no native input, screen capture, network or desktop UI invoked.");

sealed class FakeBackend(List<string> log) : IComputerUseBackend
{
    public int Clicks;
    public ComputerUseBackendKind Kind => ComputerUseBackendKind.Win32;
    public bool IsAvailable => true; public string? UnavailableReason => null;
    public bool SupportsBackground => false; public bool SupportsForeground => true;
    public Task<ComputerUseBackendResult> MouseAsync(ComputerUseMouseRequest request,CancellationToken cancellationToken=default)
    { cancellationToken.ThrowIfCancellationRequested(); Clicks++;log.Add("click");return Task.FromResult(new ComputerUseBackendResult(true,"ok")); }
    public Task<ComputerUseBackendResult> CaptureAsync(ComputerUseCaptureRequest request,CancellationToken cancellationToken=default) => throw new NotSupportedException();
    public Task<ComputerUseBackendResult> KeyboardAsync(ComputerUseKeyboardRequest request,CancellationToken cancellationToken=default) => throw new NotSupportedException();
}
sealed class FakeMotion(List<string> log) : IComputerUseMotion
{
    public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<IAsyncDisposable> MoveBesideAsync(ScreenPoint target,CancellationToken cancellationToken)
    {
        log.Add("move");Started.SetResult();
        try { await Arrived.Task.WaitAsync(cancellationToken); log.Add("arrived");return new Lease(log); }
        catch { log.Add("cancel-restore");throw; }
    }
    sealed class Lease(List<string> log) : IAsyncDisposable { public ValueTask DisposeAsync() { log.Add("restore");return ValueTask.CompletedTask; } }
}
sealed class FakeGuard(List<string> log) : IComputerUseTargetGuard
{
    public bool Current = true;
    public Task<object?> ObserveAsync(ScreenPoint target,ComputerUseActionContext context,CancellationToken cancellationToken)
    { log.Add("observe");return Task.FromResult<object?>(new object()); }
    public Task<bool> IsCurrentAsync(object snapshot,ScreenPoint target,ComputerUseActionContext context,CancellationToken cancellationToken)
    { log.Add("recheck");return Task.FromResult(Current); }
}
sealed class FakeClock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
sealed class FakeTransport : IAbsoluteMouseTransport
{
    public ScreenArea VirtualDesktop => new(-1920,-200,3840,1280);
    public IReadOnlyList<MousePacket> Packets = [];
    public bool Send(IReadOnlyList<MousePacket> packets) { Packets = packets; return true; }
}
sealed class FakeSurface : IPetMotionSurface
{
    public int Restored; public bool Fail = true;
    public Task BeginAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task MoveAsync(ScreenPoint target,CancellationToken cancellationToken) => Fail
        ? Task.FromException(new InvalidOperationException("fake unavailable target")) : Task.CompletedTask;
    public Task RestoreAsync() { Restored++; return Task.CompletedTask; }
}
sealed class FakeClient : IPureModelClient,IStreamingModelClient
{
    public PureModelRequest? Last; public ModelStreamCallbacks? Callbacks;
    public Task<PureModelResponse> GenerateAsync(PureModelRequest request,CancellationToken cancellationToken=default)
    { Last=request;return Task.FromResult(PureModelResponse.FromText("ok")); }
    public Task<PureModelResponse> GenerateStreamingAsync(PureModelRequest request,ModelStreamCallbacks? callbacks=null,CancellationToken cancellationToken=default)
    { Callbacks=callbacks;return GenerateAsync(request,cancellationToken); }
}
