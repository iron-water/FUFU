using System.Reflection;
using System.Threading;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamHookTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private readonly List<FakeTimer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            var target = _ticks + duration.Ticks;
            while (true)
            {
                FakeTimer? due = null;
                lock (_timers)
                {
                    foreach (var timer in _timers)
                    {
                        if (timer.Disposed || timer.DueTicks > target) continue;
                        if (due is null || timer.DueTicks < due.DueTicks) due = timer;
                    }
                    if (due is null) break;
                    if (due.DueTicks > _ticks) _ticks = due.DueTicks;
                    if (due.PeriodTicks > 0)
                        due.DueTicks += due.PeriodTicks;
                    else
                    {
                        due.Disposed = true;
                        _timers.Remove(due);
                    }
                }
                due.Fire();
            }
            if (target > _ticks) _ticks = target;
        }

        private sealed class FakeTimer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            internal long DueTicks { get; set; } = long.MaxValue;
            internal long PeriodTicks { get; private set; }
            internal bool Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._timers)
                {
                    if (Disposed) return false;
                    DueTicks = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue
                        : clock._ticks + Math.Max(0, dueTime.Ticks);
                    PeriodTicks = period == Timeout.InfiniteTimeSpan ? 0 : Math.Max(0, period.Ticks);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (clock._timers)
                {
                    if (Disposed) return;
                    Disposed = true;
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            internal void Fire() => callback(state);
        }
    }

    public static async Task LifecycleAsync()
    {
        var clock = new Clock();
        var actions = new List<string>();
        TeamSnapshot[] teams = [];
        var hooks = new TeamHooks(() => teams, (team, action) =>
        {
            actions.Add(team + "/" + action);
            return Task.CompletedTask;
        }, clock);
        var first = new object();
        var second = new object();
        var replacement = new object();
        void Expect(params string[] expected)
        {
            if (!actions.SequenceEqual(expected)) throw new InvalidOperationException("Unexpected hook transitions: " + string.Join(", ", actions));
            actions.Clear();
        }
        TeamSnapshot Snapshot(string state) => new("team", "goal", DateTimeOffset.UnixEpoch,
            [new("root", "root", "", "idle", null, "shared_rw"), new("child", "child", "", state, "root", "shared_rw")],
            [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));

        await hooks.SubscribeAsync(first, "one", "root", true);
        teams = [Snapshot("running")];
        await hooks.SubscribeAsync(second, "two", "child", new HostSubscribeArgs("child").ConversationHook);
        await hooks.DisconnectAsync(second, "two");
        await hooks.SubscribeAsync(first, "one", "child", true);
        await hooks.SubscribeAsync(first, "one", "root", false);
        await hooks.SubscribeAsync(replacement, "one", "child", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        await hooks.DisconnectAsync(replacement, "one");
        await hooks.DisconnectAsync(replacement, "one");
        Expect("team/cancel");

        // A reconnect reuses the window ID, never a closed transport's owner token.
        first = new object();
        second = new object();
        await hooks.SubscribeAsync(first, "one", "root", true);
        await hooks.SubscribeAsync(second, "two", "child", true);
        await hooks.DisconnectAsync(first, "one");
        Expect();
        clock.Advance(TimeSpan.FromMinutes(5));
        await hooks.SubscribeAsync(second, "two", "child", false);
        Expect("team/suspend");
        teams = [Snapshot("suspended")];
        first = new object();
        await hooks.SubscribeAsync(first, "one", "child", true);
        await hooks.SubscribeAsync(first, "one", "child", true);
        Expect("team/resume");
        teams = [Snapshot("running")];
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1));
        await hooks.DisconnectAsync(first, "one");
        Expect("team/cancel");
        async Task OpenAndCloseAsync(bool stopping = false)
        {
            var owner = new object();
            await hooks.SubscribeAsync(owner, "one", "root", true);
            await hooks.DisconnectAsync(owner, "one", stopping);
        }
        await OpenAndCloseAsync(stopping: true);
        Expect();
        teams = [Snapshot("running") with { KeepAlive = "suspend" }];
        await OpenAndCloseAsync();
        Expect("team/suspend");
        teams = [Snapshot("running") with { KeepAlive = "finish" }];
        await OpenAndCloseAsync();
        Expect();
        teams = [Snapshot("running") with { KeepAlive = "cancel", Headless = true }];
        await OpenAndCloseAsync();
        Expect("team/cancel");
        teams = [Snapshot("running") with { Headless = true }];
        await OpenAndCloseAsync();
        Expect();

        teams = [Snapshot("idle") with { KeepAlive = "suspend" }];
        await OpenAndCloseAsync();
        Expect();
        teams = [teams[0] with { Inbox = [new("pending", "child", "root", "question", "ask", DateTimeOffset.UnixEpoch)] }];
        await OpenAndCloseAsync();
        Expect("team/suspend"); // An idle nonblocking question may still wake its sender on expiry.

        var barrier = false;
        var raced = new TeamHooks(() => teams, (team, action) =>
        {
            barrier = action == "suspend";
            actions.Add(team + "/" + action);
            return Task.CompletedTask;
        }, clock, isPaused: _ => barrier);
        teams = [Snapshot("running") with { KeepAlive = "suspend" }];
        var before = new object();
        await raced.MoveAsync(before, "window", "root");
        await raced.DisconnectAsync(before, "window");
        teams = [Snapshot("idle")]; // settlement won the race with the per-member suspension
        var after = new object();
        await raced.MoveAsync(after, "window", "child");
        await raced.MoveAsync(after, "window", "root");
        await raced.DisconnectAsync(after, "window");
        await raced.MoveAsync(new object(), "window", "root");
        Expect("team/suspend", "team/resume");

        var source = Snapshot("running");
        var destination = Snapshot("suspended") with
        {
            Id = "next",
            Members = [new("next-root", "operator", "", "idle", null, "none"),
                new("next-child", "member", "", "suspended", "next-root", "none")],
        };
        await FirstSummonAsync(source);
        await ReplacementAsync(source, destination);
        await QueuedCloseAsync(source, destination);
        await MobileRelayAsync();
    }

    private static async Task FirstSummonAsync(TeamSnapshot team)
    {
        using var creation = new SemaphoreSlim(1, 1);
        var checks = new Checks();
        var owner = new object();
        var observed = new List<bool>();
        var effects = new List<string>();
        TeamSnapshot[] committed = [];
        TeamHooks? hooks = null;
        hooks = new TeamHooks(() =>
        {
            observed.Add(hooks!.HasInteractiveSubscriber("root"));
            return committed;
        }, (id, effect) =>
        {
            checks.Check(creation.CurrentCount == 1, "lifetime callbacks can acquire creation themselves");
            effects.Add(id + "/" + effect);
            return Task.CompletedTask;
        }, new Clock(), creation);

        await hooks.MoveAsync(owner, "window", "root");
        checks.Check(observed is [true], "publish the hook before resolving membership for the first time");
        // Reproduce SummonAsync's gate, headless read, delayed admission and single journal commit.
        await creation.WaitAsync();
        var headless = !hooks.HasInteractiveSubscriber("root");
        var closing = hooks.DisconnectAsync(owner, "window");
        checks.Check(!headless && !closing.IsCompleted && observed.Count == 1,
            "a close between first headless classification and commit cannot miss the new team");
        committed = [team with { Headless = headless }];
        creation.Release();
        await closing;
        checks.Check(observed is [true, false] && effects is ["team/cancel"],
            "last window closure applies to the first committed roster exactly once");
    }

    private static async Task ReplacementAsync(TeamSnapshot source, TeamSnapshot destination)
    {
        var checks = new Checks();
        var effects = new List<string>();
        var hooks = new TeamHooks(() => [destination, source], (team, action) =>
        {
            effects.Add(team + "/" + action);
            return Task.CompletedTask;
        }, new Clock());
        var slow = new object();
        var first = new object();
        var fresh = new object();
        hooks.BindConnection(slow, "window", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(first, "window", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(fresh, "window", TeamHooks.NextConnectionOrder());
        checks.Check(!hooks.HasInteractiveSubscriber("root"), "binding a transport before session load is not a hook");
        await hooks.MoveAsync(first, "window", "root");
        await hooks.MoveAsync(fresh, "window", "next-child");
        checks.Check(effects is ["team/cancel", "next/resume"], "a cross-team move leaves before entering regardless of list order");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(first, "window", "next-child"),
            "a displaced transport cannot take ownership back even for the same target");
        await hooks.MoveAsync(first, "window", null);
        await hooks.DisconnectAsync(first, "window");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(first, "window", "root"),
            "a late callback from a disconnected transport cannot acquire a new generation");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.SubscribeAsync(slow, "window", "root", true),
            "a delayed first subscription cannot move the replacement back across teams");
        checks.Check(!hooks.HasInteractiveSubscriber("root") && hooks.HasInteractiveSubscriber("next-child") && effects.Count == 2,
            "stale positive and negative signals do not affect either team");
        await hooks.MoveAsync(fresh, "window", null);
        await hooks.DisconnectAsync(fresh, "window");
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.MoveAsync(slow, "window", "root"),
            "a superseded connection cannot resurrect the window after its replacement leaves");
        await hooks.DisconnectAsync(slow, "window");
        checks.Check(effects is ["team/cancel", "next/resume", "next/cancel"], "only the actual owner can close the replacement");

        var pending = new object();
        var release = new object();
        hooks.BindConnection(pending, "empty", TeamHooks.NextConnectionOrder());
        hooks.BindConnection(release, "empty", TeamHooks.NextConnectionOrder());
        await hooks.MoveAsync(release, "empty", null);
        await checks.ThrowsAsync<InvalidOperationException>(() => hooks.SubscribeAsync(pending, "empty", "root", true),
            "explicit release also fences an earlier session load before the first hook");
    }

    private static async Task QueuedCloseAsync(TeamSnapshot source, TeamSnapshot destination)
    {
        var checks = new Checks();
        var clock = new Clock();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new List<string>();
        var hooks = new TeamHooks(() => [source, destination], (id, action) =>
        {
            effects.Add(id + "/" + action);
            return action == "resume" ? resume.Task : Task.CompletedTask;
        }, clock);
        var first = new object();
        var second = new object();
        await hooks.MoveAsync(first, "first", "root");
        await hooks.MoveAsync(second, "second", "child");
        await hooks.DisconnectAsync(first, "first");
        var blocked = hooks.MoveAsync(new object(), "third", "next-root");
        clock.Advance(TimeSpan.FromMinutes(4));
        var close = hooks.DisconnectAsync(second, "second");
        clock.Advance(TimeSpan.FromMinutes(2));
        resume.SetResult();
        await Task.WhenAll(blocked, close);
        checks.Check(effects is ["next/resume", "team/suspend"],
            "five-minute lookback uses window event time, not time spent waiting behind a slow resume");
    }

    private static async Task MobileRelayAsync()
    {
        await MobileGraceAsync();
        await MobileReconnectAsync();
        await MobileUnsubscribeAsync();
        await MobileRevokeAsync();
        await MobileRevocationRaceAsync();
        await MobileHostWindowAsync();
        await MobileDeviceWindowsAsync();
        await MobileBookkeepingAsync();
        await MobileDisposeAsync();
    }

    private static TeamSnapshot MobileSnapshot(string state = "running", string keepAlive = "auto", bool headless = false) =>
        new("team", "goal", DateTimeOffset.UnixEpoch,
            [new("root", "root", "", "idle", null, "shared_rw"), new("child", "child", "", state, "root", "shared_rw")],
            [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0), Headless: headless, KeepAlive: keepAlive);

    private static async Task MobileGraceAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-grace", connection, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "mobile subscribe hooks the host window");
        await mobile.ChangeAsync("phone-grace", connection, null, true);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "brief network interruption retains the mobile hook while grace runs");
        await mobile.ChangeAsync("phone-grace", connection, null, true);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "duplicate interruption keeps the hook without an immediate lifetime transition");
        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "mobile hook is still retained just before five minutes");
        clock.Advance(TimeSpan.FromSeconds(1));
        checks.Check(!hooks.HasInteractiveSubscriber("root"),
            "five-minute grace expiry releases the mobile hook");
        checks.Check(effects is ["team/cancel"], "grace expiry applies the host window lifetime rule once");
        checks.Check(ReadPrivateCount(mobile, "_devices") == 0,
            "grace expiry drops the released device entry");
        clock.Advance(TimeSpan.FromMinutes(10));
        checks.Check(effects is ["team/cancel"], "expired grace timer cannot release a second time");
        var fresh = Guid.NewGuid();
        await mobile.ChangeAsync("phone-grace", fresh, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "expired device can reconnect with a fresh connection after release");
        await checks.ThrowsAsync<InvalidOperationException>(
            () => mobile.ChangeAsync("phone-grace", connection, "root", false),
            "retired connection cannot resubscribe after grace release");
    }

    private static async Task MobileReconnectAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await mobile.ChangeAsync("phone-reconnect", first, "root", false);
        await mobile.ChangeAsync("phone-reconnect", first, null, true);
        clock.Advance(TimeSpan.FromMinutes(2));
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "mobile hook retained before reconnect");
        await mobile.ChangeAsync("phone-reconnect", second, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "reconnect replaces the device connection without a lifetime transition");
        await mobile.ChangeAsync("phone-reconnect", first, null, true);
        await mobile.ChangeAsync("phone-reconnect", first, null, false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "late disconnect and unsubscribe from the displaced connection are ignored");
        await checks.ThrowsAsync<InvalidOperationException>(
            () => mobile.ChangeAsync("phone-reconnect", first, "child", false),
            "displaced connection cannot acquire the device window again");
        clock.Advance(TimeSpan.FromMinutes(4));
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "old grace timer cannot release the replacement hook past its deadline");
        await mobile.ChangeAsync("phone-reconnect", second, null, true);
        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "replacement hook keeps its own fresh five-minute grace");
        clock.Advance(TimeSpan.FromSeconds(1));
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "replacement hook releases after its own grace expires");
    }

    private static async Task MobileUnsubscribeAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-unsub", connection, "root", false);
        await mobile.ChangeAsync("phone-unsub", connection, null, false);
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "explicit unsubscribe releases the mobile hook immediately");
        effects.Clear();
        await mobile.ChangeAsync("phone-unsub", connection, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "same connection can subscribe again after explicit unsubscribe");
        await mobile.ChangeAsync("phone-unsub", connection, null, false);
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "repeated unsubscribe releases the same connection again");
        effects.Clear();
        await mobile.ChangeAsync("phone-unsub", connection, "child", false);
        checks.Check(hooks.HasInteractiveSubscriber("child") && effects.Count == 0,
            "the same live connection can switch session after explicit release");
        await mobile.ChangeAsync("phone-unsub", connection, null, true);
        checks.Check(hooks.HasInteractiveSubscriber("child") && effects.Count == 0,
            "network interruption retains the resubscribed hook");
        await mobile.ChangeAsync("phone-unsub", connection, null, false);
        checks.Check(!hooks.HasInteractiveSubscriber("child") && effects is ["team/cancel"],
            "explicit unsubscribe during grace releases immediately without waiting");
        effects.Clear();
        await mobile.ChangeAsync("phone-unsub", connection, "child", false);
        checks.Check(hooks.HasInteractiveSubscriber("child") && effects.Count == 0,
            "same connection can subscribe again after grace unsubscribe");
        clock.Advance(TimeSpan.FromMinutes(10));
        checks.Check(hooks.HasInteractiveSubscriber("child") && effects.Count == 0,
            "unsubscribe invalidates the pending grace timer and resubscribe stays live");
    }

    private static async Task MobileRevokeAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-revoke", connection, "root", false);
        await mobile.ChangeAsync("phone-revoke", connection, null, true);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "hook retained in grace before revocation");
        await mobile.RevokeAsync("phone-revoke");
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "credential revocation releases the hook immediately");
        clock.Advance(TimeSpan.FromMinutes(10));
        checks.Check(effects is ["team/cancel"], "revocation cancels the grace timer");
        await mobile.ChangeAsync("phone-revoke", connection, null, true);
        await mobile.ChangeAsync("phone-revoke", connection, null, false);
        checks.Check(effects is ["team/cancel"], "late events from the revoked connection are ignored");
        await checks.ThrowsAsync<InvalidOperationException>(
            () => mobile.ChangeAsync("phone-revoke", connection, "root", false),
            "revoked connection cannot resubscribe the device window");
        await mobile.RevokeAsync("phone-revoke");
        checks.Check(effects is ["team/cancel"], "repeated revocation is idempotent");
        await mobile.RevokeAsync("phone-never-seen");
        await checks.ThrowsAsync<InvalidOperationException>(
            () => mobile.ChangeAsync("phone-never-seen", Guid.NewGuid(), "root", false),
            "revocation fences a late subscribe that arrives before the first subscribe");
        checks.Check(!hooks.HasInteractiveSubscriber("root"), "no hook leaks for a revoked unseen device");

        var activeClock = new Clock();
        var activeEffects = new List<string>();
        TeamSnapshot[] activeTeams = [MobileSnapshot()];
        var activeHooks = new TeamHooks(() => activeTeams, (id, action) =>
        {
            activeEffects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, activeClock);
        await using var activeMobile = new MobileRelayHooks(activeHooks, activeClock);
        await activeMobile.ChangeAsync("phone-active", Guid.NewGuid(), "root", false);
        await activeMobile.RevokeAsync("phone-active");
        checks.Check(!activeHooks.HasInteractiveSubscriber("root") && activeEffects is ["team/cancel"],
            "active (non-grace) revocation also releases immediately");
        await checks.ThrowsAsync<InvalidOperationException>(
            () => activeMobile.ChangeAsync("phone-active", Guid.NewGuid(), "root", false),
            "revoked device rejects a late subscribe from a fresh connection id");
        checks.Check(!activeHooks.HasInteractiveSubscriber("root"),
            "revoked device late subscribe cannot leak a hook");
    }

    private static async Task MobileRevocationRaceAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return action == "cancel" ? resume.Task : Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        await mobile.ChangeAsync("phone-race", Guid.NewGuid(), "root", false);
        var revoking = mobile.RevokeAsync("phone-race");
        var lateSubscribe = mobile.ChangeAsync("phone-race", Guid.NewGuid(), "root", false);
        resume.SetResult();
        await revoking;
        await checks.ThrowsAsync<InvalidOperationException>(() => lateSubscribe,
            "late subscribe racing with revocation is fenced");
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "revocation race cannot leak a hook or repeat the lifetime transition");
    }

    private static async Task MobileHostWindowAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var host = new object();
        await hooks.SubscribeAsync(host, "host-window", "child", true);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-shared", connection, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && hooks.HasInteractiveSubscriber("child") && effects.Count == 0,
            "mobile device is a stable host window alongside a browser host window");
        await hooks.DisconnectAsync(host, "host-window");
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "phone window keeps the team alive when the host window leaves");
        await mobile.ChangeAsync("phone-shared", connection, null, true);
        clock.Advance(TimeSpan.FromMinutes(5));
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/suspend"],
            "phone grace expiry still uses the host five-minute window lookback semantics");
    }

    private static async Task MobileDeviceWindowsAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot(keepAlive: "cancel")];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        await using var mobile = new MobileRelayHooks(hooks, clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await mobile.ChangeAsync("phone-a", first, "root", false);
        await mobile.ChangeAsync("phone-b", second, "root", false);
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "two phone devices each hold a stable interactive window");
        await mobile.ChangeAsync("phone-a", first, null, true);
        clock.Advance(TimeSpan.FromMinutes(5));
        checks.Check(hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "one phone's grace expiry does not release another phone's window");
        await mobile.ChangeAsync("phone-b", second, null, true);
        clock.Advance(TimeSpan.FromMinutes(5));
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects is ["team/cancel"],
            "last phone window leaving applies the host lifetime rule");
    }

    private static async Task MobileBookkeepingAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        var mobile = new MobileRelayHooks(hooks, clock);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-cap", connection, "root", false);
        for (var i = 0; i < MobileRelayHooks.MaxRetiredConnections + 5; i++)
        {
            connection = Guid.NewGuid();
            await mobile.ChangeAsync("phone-cap", connection, "root", false);
        }
        checks.Check(ReadPrivateCount(mobile, "_retired") == MobileRelayHooks.MaxRetiredConnections,
            "retired connection tombstones stay bounded");
        checks.Check(ReadPrivateCount(mobile, "_devices") == 1,
            "only the active device stays in the device table");
        await mobile.RevokeAsync("phone-cap");
        checks.Check(ReadPrivateCount(mobile, "_devices") == 0,
            "revocation drops the device state immediately");
        for (var i = 0; i < MobileRelayHooks.MaxRevokedDevices + 5; i++)
            await mobile.RevokeAsync("revoked-" + i);
        checks.Check(ReadPrivateCount(mobile, "_revoked") == MobileRelayHooks.MaxRevokedDevices,
            "revoked device tombstones stay bounded");
        await mobile.DisposeAsync();
        checks.Check(ReadPrivateCount(mobile, "_retired") == 0 && ReadPrivateCount(mobile, "_revoked") == 0,
            "dispose clears mobile relay bookkeeping");
    }

    private static int ReadPrivateCount(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing field " + fieldName);
        var collection = field.GetValue(target) ?? throw new InvalidOperationException("Null field " + fieldName);
        var property = collection.GetType().GetProperty("Count")
            ?? throw new InvalidOperationException("Missing Count on " + fieldName);
        return (int)property.GetValue(collection)!;
    }

    private static async Task MobileDisposeAsync()
    {
        var checks = new Checks();
        var clock = new Clock();
        var effects = new List<string>();
        TeamSnapshot[] teams = [MobileSnapshot()];
        var hooks = new TeamHooks(() => teams, (id, action) =>
        {
            effects.Add(id + "/" + action);
            return Task.CompletedTask;
        }, clock);
        var mobile = new MobileRelayHooks(hooks, clock);
        var connection = Guid.NewGuid();
        await mobile.ChangeAsync("phone-dispose", connection, "root", false);
        await mobile.ChangeAsync("phone-dispose", connection, null, true);
        await mobile.DisposeAsync();
        checks.Check(!hooks.HasInteractiveSubscriber("root") && effects.Count == 0,
            "dispose releases a retained hook without a shutdown lifetime transition");
        clock.Advance(TimeSpan.FromMinutes(10));
        checks.Check(effects.Count == 0, "dispose cancels the retained grace timer");
        await mobile.DisposeAsync();
        await checks.ThrowsAsync<ObjectDisposedException>(
            () => mobile.ChangeAsync("phone-dispose", Guid.NewGuid(), "root", false),
            "disposed mobile relay rejects further changes");
    }
}
