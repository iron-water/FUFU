using Fumo.Kernel;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class MobileApprovalTests
{
    private const string Question = """{"title":"private-choice","questions":[{"question":"pick-a-plan","options":["red","blue"]}]}""";
    private const string Answer = """{"answers":[{"questionId":"q1","selected":["blue"]}]}""";

    public static async Task RunAsync()
    {
        var checks = new Checks();
        await ApprovalAsync(checks);
        await DialogueAsync(checks);
        await StreamLifetimeAsync(checks);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static bool Accepted(string json) => Parse(json).GetProperty("accepted").GetBoolean();

    private static async Task<BrowserRelayStreamFrame> NextChangeAsync(ChannelReader<BrowserRelayStreamFrame> reader,
        long after, CancellationToken ct)
    {
        while (true)
        {
            var frame = await reader.ReadAsync(ct);
            if (frame.Payload.GetRawText() != "{}") throw new CheckFailed("mobile event revealed a payload");
            if (frame.Type == "uiChanged" && frame.Seq > after) return frame;
        }
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(10, ct);
    }

    private static async Task ApprovalAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var desktop = await fixture.ConnectAsync("desktop");
        var sid = (await fixture.CreateSessionAsync(desktop)).Id;
        await desktop.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(sid));
        var hub = fixture.Runtime.Hub;
        var live = hub.FindLive(sid)!;
        var native = (NativeCSharpChatSession)live.Session.Chat;
        await using var relay = new BrowserRelaySessionService(fixture.Layout, hub.Manager)
        {
            Host = hub, ShouldDeliverUiToExtension = _ => false
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var one = await relay.SubscribeMobileAsync(sid, null, null, ct, true);
        using var first = one.Subscription;
        var two = await relay.SubscribeMobileAsync(sid, null, null, ct, true);
        using var second = two.Subscription;
        var pending = native.ConfirmExternalActionAsync("private-title", "private-body", "test", "{}", ct);
        var request = native.PendingExtensionUiRequests.Single();
        var id = $"{request.Generation:N}:{request.Id}";
        var opened = await NextChangeAsync(one.Live, one.Seq, ct);
        checks.Equal(opened.Seq, (await NextChangeAsync(two.Live, two.Seq, ct)).Seq, "both approvers see a body-free opening even when the extension is suppressed");
        var snapshot = Parse(await relay.GetMobileSnapshotJsonAsync(sid, true, ct));
        var item = snapshot.GetProperty("pendingUi").EnumerateArray().Single();
        checks.Check(item.GetProperty("id").GetString() == id && !item.GetProperty("allowSession").GetBoolean() &&
            item.GetProperty("payload").GetProperty("message").GetString() == "private-body" &&
            live.PendingInteractionSnapshot().Approvals.Single().ApprovalId == id,
            "desktop and mobile share one generation-qualified approval");
        var reader = await relay.GetMobileSnapshotJsonAsync(sid, false, ct);
        checks.Check(Parse(reader).GetProperty("pendingUi").GetArrayLength() == 0 && !reader.Contains("private-body") &&
            Parse(await relay.GetSnapshotJsonAsync(sid, ct)).GetProperty("pendingUi").GetArrayLength() == 0 &&
            !Accepted(await relay.RespondUiJsonAsync(sid, id, "approve", null, false, ct)),
            "read-only and owner-suppressed extension projections cannot see the request");

        Task<string> Respond(string key, string? decision, string? value = null, bool cancelled = false, string device = "one") =>
            relay.RespondMobileUiJsonAsync(sid, device, key, decision, value, cancelled, ct);
        checks.Check(!Accepted(await Respond(request.Id, "approve")) &&
            !Accepted(await Respond($"{Guid.NewGuid():N}:{request.Id}", "approve")) &&
            !Accepted(await Respond(id, "approve-session")) && !Accepted(await Respond(id, "value", "session")) &&
            !Accepted(await Respond(id, "approve", cancelled: true)) && !Accepted(await Respond(id, null)) &&
            !Accepted(await Respond(id, "approve", device: "")) && !pending.IsCompleted,
            "invalid device, stale or bare id, contradictory and persistent decisions leave the waiter intact");

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> RaceAsync(string device, string choice)
        {
            await start.Task;
            return Accepted(await Respond(id, choice, device: device));
        }
        var approve = RaceAsync("one", "approve");
        var deny = RaceAsync("two", "deny");
        start.SetResult();
        var wins = await Task.WhenAll(approve, deny);
        checks.Check(wins[0] != wins[1] && await pending.WaitAsync(ct) == wins[0], "simultaneous responses make exactly one real decision");
        HostFrame frame;
        do { frame = await desktop.Frames.ReadAsync(ct); } while (frame.Type != HostProtocol.Frames.ApprovalClosed);
        var closed = HostProtocol.Read<HostApprovalClosed>(frame.Payload);
        checks.Check(closed.ApprovalId == id && closed.Source == (wins[0] ? "mobile:one" : "mobile:two") && closed.Approved == wins[0],
            "local closure records the authenticated mobile winner");
        var closeSeq = (await NextChangeAsync(one.Live, opened.Seq, ct)).Seq;
        checks.Check((await NextChangeAsync(two.Live, opened.Seq, ct)).Seq == closeSeq &&
            Parse(await relay.GetMobileSnapshotJsonAsync(sid, true, ct)).GetProperty("pendingUi").GetArrayLength() == 0 &&
            !Accepted(await Respond(id, "approve")), "both phones withdraw immediately and reject a replay");
        await checks.ThrowsAsync<InvalidOperationException>(() => live.ApproveAsync("desktop", id, "approve", ct),
            "the local client cannot decide again");

        var replay = await relay.SubscribeMobileAsync(sid, one.Epoch, one.Seq, ct, false);
        using var replayLease = replay.Subscription;
        checks.Check(!replay.NeedSnapshot && replay.Catchup.Any(f => f.Seq == closeSeq) &&
            replay.Catchup.All(f => f.Payload.GetRawText() == "{}") && replay.Catchup.Last().Seq == replay.Seq,
            "mobile replay preserves the cursor and never returns extension payloads");
        var stale = await relay.SubscribeMobileAsync(sid, "previous-epoch", replay.Seq, ct, true);
        using var staleLease = stale.Subscription;
        checks.Check(stale.NeedSnapshot && stale.Catchup.Count == 0, "old epoch cannot replay a new session");

        var local = native.ConfirmExternalActionAsync("desktop", "decide here", "test", "{}", ct);
        var nextId = live.PendingInteractionSnapshot().Approvals.Single().ApprovalId;
        await live.ApproveAsync("desktop", nextId, "deny", ct);
        checks.Check(!await local.WaitAsync(ct) && !Accepted(await Respond(nextId, "approve")) &&
            Parse(await relay.GetMobileSnapshotJsonAsync(sid, true, ct)).GetProperty("pendingUi").GetArrayLength() == 0,
            "desktop denial withdraws a mobile approval");
        relay.ShouldDeliverUiToExtension = _ => true;
        var extension = native.ConfirmExternalActionAsync("extension", "confirm here", "test", "{}", ct);
        var extensionId = live.PendingInteractionSnapshot().Approvals.Single().ApprovalId;
        checks.Check(Accepted(await relay.RespondUiJsonAsync(sid, extensionId, "approve", null, false, ct)) &&
            await extension.WaitAsync(ct) && !Accepted(await Respond(extensionId, "deny")),
            "a permitted extension still participates in first-answer arbitration");
    }

    private static async Task StreamLifetimeAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var client = await fixture.ConnectAsync("stream-test");
        var sid = (await fixture.CreateSessionAsync(client)).Id;
        var hub = fixture.Runtime.Hub;
        await using var relay = new BrowserRelaySessionService(fixture.Layout, hub.Manager) { Host = hub };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var slow = await relay.SubscribeMobileAsync(sid, null, null, ct, false);
        using var slowLease = slow.Subscription;
        var fast = await relay.SubscribeMobileAsync(sid, slow.Epoch, slow.Seq, ct, true);
        using var fastLease = fast.Subscription;
        var live = hub.FindLive(sid)!;
        var native = (NativeCSharpChatSession)live.Session.Chat;
        checks.Check(slow.NeedSnapshot && !fast.NeedSnapshot && fast.Catchup.Count == fast.Seq - slow.Seq &&
            fast.Catchup.Select((frame, i) => frame.Seq == slow.Seq + i + 1).All(matches => matches),
            "initial mobile connection needs a snapshot and replay ends exactly at the subscription cursor");

        // Each real opening and cancellation contributes an invalidation, enough to exceed the 512-frame ring.
        var cursor = fast.Seq;
        for (var i = 0; i < 257; i++)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var wait = native.ConfirmExternalActionAsync("test", "private", "test", "{}", stop.Token);
            stop.Cancel();
            await wait.WaitAsync(ct);
            while (fast.Live.TryRead(out var frame))
            {
                if (frame.Seq != ++cursor || frame.Payload.GetRawText() != "{}")
                    throw new CheckFailed("live cursor gap or payload disclosure");
            }
        }
        await slow.Live.Completion.WaitAsync(ct);
        checks.Check(!slow.Live.TryRead(out _) && !fast.Live.Completion.IsCompleted && cursor - slow.Seq > 512,
            "overflow immediately completes only the stalled mobile channel without a stale backlog");
        slowLease.Dispose();
        slowLease.Dispose();
        var gap = await relay.SubscribeMobileAsync(sid, slow.Epoch, slow.Seq, ct, false);
        using var gapLease = gap.Subscription;
        while (cursor < gap.Seq)
        {
            var frame = await fast.Live.ReadAsync(ct);
            if (frame.Seq != ++cursor) throw new CheckFailed("lost cursor during resubscription");
        }
        checks.Check(gap.NeedSnapshot && gap.Catchup.Count == 0 && gap.Seq == cursor,
            "a cursor older than the ring requires a fresh snapshot at the subscription boundary");
        fastLease.Dispose();
        checks.Check(live.HasBrowserSubscribers, "read-only mobile subscription alone keeps the session loaded");
        await fixture.StopAsync();
        await gap.Live.Completion.WaitAsync(ct);
        checks.Check(!live.HasBrowserSubscribers, "host shutdown closes the channel and releases mobile ownership exactly once");
    }

    private static async Task DialogueAsync(Checks checks)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var desktop = await fixture.ConnectAsync("desktop");
        var sid = (await fixture.CreateSessionAsync(desktop)).Id;
        await desktop.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(sid));
        var hub = fixture.Runtime.Hub;
        var live = hub.FindLive(sid)!;
        var log = (KernelEventLog)((NativeCSharpChatSession)live.Session.Chat).KernelEvents;
        await using var relay = new BrowserRelaySessionService(fixture.Layout, hub.Manager)
        {
            Host = hub, ShouldDeliverUiToExtension = _ => live.OnlineTurnOwner is null or HubSession.BrowserExtensionClient
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var phone = await relay.SubscribeMobileAsync(sid, null, null, ct, true);
        using var phoneLease = phone.Subscription;
        var observer = await relay.SubscribeMobileAsync(sid, null, null, ct, false);
        using var observerLease = observer.Subscription;
        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        await desktop.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(sid, "ask on desktop"));
        await NextChangeAsync(phone.Live, phone.Seq, ct);
        var prompt = live.PendingInteractionSnapshot().Dialogs.Single();
        var snapshot = Parse(await relay.GetMobileSnapshotJsonAsync(sid, true, ct));
        var reader = await relay.GetMobileSnapshotJsonAsync(sid, false, ct);
        checks.Check(prompt.Target == "desktop" && snapshot.GetProperty("pendingUi")[0].GetProperty("id").GetString() == prompt.DialogId &&
            !reader.Contains("pick-a-plan") && !reader.Contains("private-choice"),
            "an authorized phone can answer a local question while read-only tool blocks omit its text");
        Task<string> AnswerAsync(string id, string decision, string? value = null) =>
            relay.RespondMobileUiJsonAsync(sid, "one", id, decision, value, decision == "cancel", ct);
        const string grant = """{"elevationDecisions":[{"id":"e1","scope":"global"}]}""";
        checks.Check(!Accepted(await AnswerAsync(prompt.DialogId, "approve")) &&
            !Accepted(await AnswerAsync(prompt.DialogId, "value", grant)) &&
            Accepted(await AnswerAsync(prompt.DialogId, "value", Answer)) && !Accepted(await AnswerAsync(prompt.DialogId, "cancel")),
            "a dialog accepts one value and cannot grant privileges via structured input");
        await checks.ThrowsAsync<InvalidOperationException>(() => live.RespondDialogAsync(new(sid, prompt.DialogId,
            PiExtensionUiResponseKind.Value, Answer), ct), "local replay of mobile dialog result is rejected");
        await UntilAsync(() => !live.State.Busy && fixture.Model.Requests.Last().Contains("answered"), ct);

        await desktop.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(sid));
        fixture.Model.ToolCalls.Enqueue(("ask_user", Question));
        await relay.SendMobilePromptAsync(sid, "one", "mobile turn", ct);
        await UntilAsync(() => live.PendingInteractionSnapshot().Dialogs.Count == 1, ct);
        var previous = live.PendingInteractionSnapshot().Dialogs.Single().DialogId;
        checks.Check(live.TurnOwner == "mobile:one" && live.OnlineTurnOwner != HubSession.BrowserExtensionClient && !log.IsBlocked,
            "a mobile-only approver keeps a live prompt without claiming browser ownership");
        var browser = await relay.SubscribeSessionAsync(sid, null, ct);
        using var browserLease = browser.Subscription;
        checks.Check(Parse(await relay.GetSnapshotJsonAsync(sid, ct)).GetProperty("pendingUi").GetArrayLength() == 0 &&
            !Accepted(await relay.RespondUiJsonAsync(sid, previous, null, Answer, false, ct)),
            "an extension cannot take over a mobile-origin question");
        phoneLease.Dispose();
        await UntilAsync(() => !live.State.Busy && log.IsBlocked && live.PendingInteractionSnapshot().Dialogs.Count == 1, ct);
        var restored = live.PendingInteractionSnapshot().Dialogs.Single().DialogId;
        checks.Check(restored != previous && !Accepted(await AnswerAsync(previous, "value", Answer)) &&
            Parse(await relay.GetMobileSnapshotJsonAsync(sid, false, ct)).GetProperty("pendingUi").GetArrayLength() == 0,
            "a reader alone permits transfer to a durable wait with a fresh generation");
        var rejoined = await relay.SubscribeMobileAsync(sid, null, null, ct, true);
        using var rejoinedLease = rejoined.Subscription;
        var current = Parse(await relay.GetMobileSnapshotJsonAsync(sid, true, ct));
        checks.Check(current.GetProperty("pendingUi")[0].GetProperty("id").GetString() == restored &&
            Accepted(await AnswerAsync(restored, "cancel")) && !Accepted(await AnswerAsync(restored, "value", Answer)),
            "a reconnected approver cancels the durable dialog once");
        await NextChangeAsync(rejoined.Live, rejoined.Seq, ct);
        await UntilAsync(() => !log.IsBlocked && !live.State.Busy && live.PendingInteractionSnapshot().Dialogs.Count == 0, ct);
    }
}
