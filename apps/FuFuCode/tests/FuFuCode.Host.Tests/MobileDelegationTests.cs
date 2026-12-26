using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class MobileDelegationTests
{
    private const string Tool = "fixture_mobile_read";
    private const string Owner = "fixture:owner";
    private const string Other = "fixture:diagnostic-identity";
    private const string Secret = "private-delegated-argument";
    private static readonly PureToolCall Call = new("reused-model-id", Tool, "{\"value\":\"" + Secret + "\"}");

    public static async Task RunAsync()
    {
        var checks = new Checks();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fixture = await Fixture.CreateAsync();
        await RoutingAsync(fixture, checks, deadline.Token);
        await ReloadAsync(fixture, checks, deadline.Token);
        await RemoteAsync(fixture, checks, deadline.Token);
    }

    private static HostCreateArgs Create(Fixture fixture) => new(fixture.ProjectDirectory, Trust: true,
        Environment: new Dictionary<string, string> { ["F9_OLD"] = "volatile" },
        Execution: new HostExecutionSpec(Identity: Other, AllowedEffects: ToolEffect.Read,
            DelegatedTools: [new HostToolSpec(Tool, "fixture read", "{\"type\":\"object\"}", ToolEffect.Read)]));

    private static Capability Provider(HubSession session)
    {
        var host = ((NativeCSharpChatSession)session.Session.Chat).Host!;
        return host.CapabilityProviders!().SelectMany(p => p.Capabilities).Single(c => c.Descriptor.Name == Tool);
    }

    private static Task<HostSubscribeResult> SubscribeAsync(FumoHostClient client, string id, CancellationToken ct,
        string? epoch = null, long since = 0) => client.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe,
            new HostSubscribeArgs(id, epoch, since), ct);

    private static async Task<HostFrame> NextAsync(FumoHostClient client, string session, CancellationToken ct, long? seq = null)
    {
        while (true)
        {
            var frame = await client.Frames.ReadAsync(ct);
            if (frame.Session != session) continue;
            if (seq is null ? frame.Type == HostProtocol.Frames.ToolCall : frame.Seq == seq) return frame;
            if (seq is not null && frame.Seq > seq) throw new CheckFailed("lost a delegation cursor");
        }
    }

    private static async Task<bool> ReplyAsync(FumoHostClient client, HostToolCallResultArgs result, CancellationToken ct) =>
        (await client.RequestAsync<HostToolCallReceipt>(HostProtocol.Ops.ToolResult, result, ct)).Accepted;

    private static async Task RoutingAsync(Fixture fixture, Checks checks, CancellationToken ct)
    {
        await using var owner = await fixture.ConnectAsync(Owner);
        await using var observer = await fixture.ConnectAsync(Other);
        await using var sameName = await fixture.ConnectAsync(Owner);
        var sid = (await owner.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, Create(fixture), ct)).Id;
        var live = fixture.Runtime.Hub.FindLive(sid)!;
        var tool = Provider(live);
        var view = await SubscribeAsync(observer, sid, ct);
        checks.Check(owner.Welcome.Protocol == 3 && !(await tool.Execute(Call, ct).WaitAsync(ct)).Success,
            "v3 cannot route an absent delegated provider to a subscriber named after Execution.Identity");
        var before = await SubscribeAsync(owner, sid, ct);
        await SubscribeAsync(sameName, sid, ct);
        var pending = tool.Execute(Call, ct);
        var opened = await NextAsync(owner, sid, ct);
        var request = HostProtocol.Read<HostToolCallRequest>(opened.Payload);
        checks.Check(request.Target == Owner && request.ToolName == Tool && request.ArgumentsJson == Call.ArgumentsJson &&
            request.CallId != Call.Id && !pending.IsCompleted, "only the originating connection receives the private dispatch");
        foreach (var bystander in new[] { observer, sameName })
        {
            var other = await NextAsync(bystander, sid, ct, opened.Seq);
            checks.Check(other.Type == HostProtocol.Frames.State && !other.Payload.GetRawText().Contains(Secret) &&
                (await SubscribeAsync(bystander, sid, ct)).Snapshot!.PendingToolCalls.Count == 0 &&
                !await ReplyAsync(bystander, new(sid, request.CallId, true, "forged"), ct) && !pending.IsCompleted,
                "an observer, even with the same hello label, gets a continuous cursor and cannot inspect or claim a pending call");
        }
        var active = await SubscribeAsync(owner, sid, ct, before.Epoch, before.Seq);
        checks.Check(active.Snapshot?.PendingToolCalls.Single() == request && active.Replayed == 0,
            "a target missing the private frame receives a pending snapshot instead of re-executing a tool");
        await using var catchup = await fixture.ConnectAsync("late-observer");
        var replay = await SubscribeAsync(catchup, sid, ct, view.Epoch, view.Seq);
        checks.Check(replay.Snapshot is null && replay.Replayed == replay.Seq - view.Seq && replay.Replayed > 0,
            "ordinary subscriber resumes via the v3 ring");
        for (var i = 1; i <= replay.Replayed; i++)
        {
            var frame = await catchup.Frames.ReadAsync(ct);
            if (frame.Seq != view.Seq + i || frame.Type == HostProtocol.Frames.ToolCall || frame.Payload.GetRawText().Contains(Secret))
                throw new CheckFailed("foreign delegation leaked into a replay");
        }
        var image = new PureImageAttachment("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aFZkAAAAASUVORK5CYII=", "image/png");
        var valid = new HostToolCallResultArgs(sid, request.CallId, true, "delivered", [image], 0);
        checks.Check(!await ReplyAsync(owner, valid with { SessionId = "missing" }, ct) &&
            !await ReplyAsync(owner, valid with { Images = [image with { FilePath = Path.Combine(fixture.Root, "external.png") }] }, ct) &&
            !await ReplyAsync(owner, valid with { Images = [image with { FilePath = "../secret.png" }] }, ct) &&
            !await ReplyAsync(owner, valid with { Images = [image with { AttachmentId = "untrusted-reference" }] }, ct) &&
            !await ReplyAsync(owner, valid with { Images = [image with { Base64Data = "not-base64" }] }, ct) && !pending.IsCompleted,
            "external references and malformed images never consume a valid outstanding request");
        await observer.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(sid), ct);
        checks.Check(!pending.IsCompleted && await ReplyAsync(owner, valid, ct) && !await ReplyAsync(owner, valid, ct),
            "unrelated unsubscribe leaves the owner active and its answer succeeds only once");
        var result = await pending.WaitAsync(ct);
        checks.Check(result.Id == Call.Id && result.Success && result.Content == "delivered" && !result.Cancelled &&
            result.ExitCode == 0 && result.Images?.Single() == image &&
            (await SubscribeAsync(owner, sid, ct)).Snapshot!.PendingToolCalls.Count == 0,
            "result restores the original model id and carries inline image and exit status");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = tool.Execute(Call, stop.Token);
        var old = HostProtocol.Read<HostToolCallRequest>((await NextAsync(owner, sid, ct)).Payload);
        stop.Cancel();
        checks.Check((await cancelled.WaitAsync(ct)).Cancelled && !await ReplyAsync(owner, valid with { CallId = old.CallId }, ct),
            "model cancellation closes the request before late replies");
        var first = tool.Execute(Call, ct);
        var second = tool.Execute(Call, ct);
        var a = HostProtocol.Read<HostToolCallRequest>((await NextAsync(owner, sid, ct)).Payload);
        var b = HostProtocol.Read<HostToolCallRequest>((await NextAsync(owner, sid, ct)).Payload);
        checks.Check(a.CallId != b.CallId && !await ReplyAsync(owner, valid, ct) && !first.IsCompleted && !second.IsCompleted,
            "parallel uses of a repeated model id get distinct dispatch ids and ignore old results");
        await owner.DisposeAsync();
        var cutoff = await Task.WhenAll(first, second).WaitAsync(ct);
        checks.Check(cutoff.All(r => r.Cancelled && !r.Success && r.Id == Call.Id) &&
            !await ReplyAsync(sameName, valid with { CallId = a.CallId }, ct),
            "socket loss cancels all calls bound to the departed connection without transferring them to a namesake");
    }

    private static async Task ReloadAsync(Fixture fixture, Checks checks, CancellationToken ct)
    {
        await using var owner = await fixture.ConnectAsync(Owner);
        var hub = fixture.Runtime.Hub;
        var sid = (await owner.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, Create(fixture), ct)).Id;
        var first = await SubscribeAsync(owner, sid, ct);
        var old = hub.FindLive(sid)!;
        var call = Provider(old).Execute(Call, ct);
        var request = HostProtocol.Read<HostToolCallRequest>((await NextAsync(owner, sid, ct)).Payload);
        await owner.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(sid), ct);
        checks.Check((await call.WaitAsync(ct)).Cancelled, "explicit owner unsubscribe releases the waiting kernel");
        await hub.UnloadIfIdleAsync(sid);
        checks.Check(hub.FindLive(sid) is null && !await ReplyAsync(owner, new(sid, request.CallId, true, "late"), ct) &&
            hub.FindLive(sid) is null, "a late reply never reloads an idle session");
        var resumed = await owner.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe,
            new HostSubscribeArgs(sid, first.Epoch, first.Seq, new Dictionary<string, string> { ["F9_NEW"] = "fresh" }), ct);
        var live = hub.FindLive(sid)!;
        var host = ((NativeCSharpChatSession)live.Session.Chat).Host!;
        checks.Check(resumed.Epoch != first.Epoch && resumed.Snapshot?.PendingToolCalls.Count == 0 &&
            host.Allowed == ToolEffect.Read && host.ProcessEnvironment is { } env && env["F9_NEW"] == "fresh" && !env.ContainsKey("F9_OLD"),
            "idle reload preserves policy, refreshes process environment and restores no stale calls");
        var current = Provider(live).Execute(Call, ct);
        var next = HostProtocol.Read<HostToolCallRequest>((await NextAsync(owner, sid, ct)).Payload);
        var legacy = await owner.RequestAsync<HostToolCallReceipt>(HostProtocol.Ops.ToolResult,
            JsonSerializer.SerializeToElement(new { sessionId = sid, callId = next.CallId, success = true, output = "legacy" }), ct);
        checks.Check(next.Target == Owner && next.CallId != request.CallId && legacy.Accepted &&
            await current.WaitAsync(ct) is { Success: true, Content: "legacy", ExitCode: null, Cancelled: false, Images: null },
            "reloaded delegated capability accepts an unchanged four-field v3 result");
        var project = live.Session.Project;
        var record = live.Session.Session;
        await owner.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(sid), ct);
        var slow = new LaggingSink();
        await live.SubscribeAsync(slow, null, 0, _ => true, ct);
        var dropped = await Provider(live).Execute(Call, ct).WaitAsync(ct);
        checks.Check(slow.Dropped && dropped.Cancelled && live.SubscriberCount == 0 && !live.Busy,
            "a full outbound queue terminates the affected delegation even before socket teardown");
        await hub.UnloadIfIdleAsync(sid);
        await ((IBrowserSessionHost)hub).DeleteAsync(sid);
        checks.Check(hub.Manager.Metadata.TryGetSession(sid) is null &&
            hub.Manager.BindKernel(project, record).Host.CapabilityProviders is null,
            "successful deletion removes retained delegation routing and capability declarations");
    }

    private sealed class LaggingSink : IFrameSink
    {
        public string Client => Owner;
        public Guid ConnectionId { get; } = Guid.NewGuid();
        public bool Dropped { get; private set; }
        public bool TryDeliver(byte[] message) =>
            JsonSerializer.Deserialize<HostMessage>(message, HostProtocol.Json)?.Frame?.Type != HostProtocol.Frames.ToolCall;
        public void Lagged() => Dropped = true;
    }

    private static async Task RemoteAsync(Fixture fixture, Checks checks, CancellationToken ct)
    {
        var options = fixture.RemoteOptions("delegate") with { ClientId = "window" };
        await using var remote = await RemoteSession.CreateAsync(options, Create(fixture), ct);
        var task = Provider(fixture.Runtime.Hub.FindLive(remote.Id)!).Execute(Call, ct);
        RemoteUpdate update;
        do { update = await remote.Updates.ReadAsync(ct); } while (update is not RemoteUpdate.ToolCall);
        var request = ((RemoteUpdate.ToolCall)update).Value;
        checks.Check(request.Target == options.ClientName && remote.PendingToolCalls.Single() == request,
            "RemoteSession binds creation and subscription connections by the actual client name");
        var answer = new HostToolCallResultArgs(remote.Id, request.CallId, false, "cancelled", ExitCode: 130, Cancelled: true);
        checks.Check(await remote.RespondToolCallAsync(answer, ct) && !await remote.RespondToolCallAsync(answer, ct) &&
            remote.PendingToolCalls.Count == 0 && await task.WaitAsync(ct) is { Success: false, ExitCode: 130, Cancelled: true },
            "remote view withdraws the call at the response watermark and propagates cancellation with exit code");

        var closing = Provider(fixture.Runtime.Hub.FindLive(remote.Id)!).Execute(Call, ct);
        do { update = await remote.Updates.ReadAsync(ct); } while (update is not RemoteUpdate.ToolCall);
        await remote.DisposeAsync();
        checks.Check((await closing.WaitAsync(ct)).Cancelled && remote.PendingToolCalls.Count == 0,
            "remote session disposal clears both the host waiter and the local pending view");
    }
}
