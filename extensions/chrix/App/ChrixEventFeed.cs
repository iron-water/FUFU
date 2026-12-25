// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using System.Text.Json;
using Chrix.Sdk;

namespace FuFuCode.Extensions.Chrix.App;

internal enum ChrixEventFeedState
{
    Idle,
    Connecting,
    Subscribed,
    Reconnecting,
    Unavailable,
    Revoked,
}

internal sealed record ChrixFeedEvent(ulong Seq, string Epoch, string Kind, string Name, string Detail, bool Gap, bool Unknown);

internal sealed record ChrixFeedSnapshot(
    ChrixEventFeedState State,
    string Message,
    bool KernelEvents,
    bool Budgets,
    IReadOnlyList<ChrixFeedEvent> Events,
    int Accepted,
    int Duplicates,
    int Gaps,
    int Invalid,
    int Dropped,
    int UnknownKinds)
{
    internal static ChrixFeedSnapshot Idle { get; } =
        new(ChrixEventFeedState.Idle, "尚未绑定已核验的 Chrix 会话。", false, false, [], 0, 0, 0, 0, 0, 0);
}

/// <summary>P7 event subscription over the .NET Machine API SDK. It subscribes for the exact
/// bound machine with only the kinds whose capabilities are advertised, de-duplicates by the
/// ordered journal cursor (same epoch: seq must increase), accepts synthetic stream gaps as
/// cursor advances, re-subscribes with the last processed cursor after a disconnect, and
/// stops without automatic retry when the daemon revokes the capability. Every failure mode
/// leaves an explicit state visible to the security center instead of pretending success.</summary>
internal sealed class ChrixEventFeed : IAsyncDisposable
{
    internal const int MaxEvents = 200;
    internal static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromMilliseconds(1200);

    private readonly object gate = new();
    private readonly List<ChrixFeedEvent> events = [];
    private readonly List<string> retired = [];
    private readonly TimeSpan heartbeat;
    private CancellationTokenSource? lifetime;
    private Task? loop;
    private int generation;
    private bool disposed;
    private string? targetName, targetInstance;
    private ChrixEventFeedState state = ChrixEventFeedState.Idle;
    private string message = "尚未绑定已核验的 Chrix 会话。";
    private bool kernelCapability, budgetCapability;
    private string epoch = "";
    private ulong seq;
    private int accepted, duplicates, gaps, invalid, dropped, unknown;
    private string? subscription;

    internal ChrixEventFeed(TimeSpan? heartbeat = null) => this.heartbeat = heartbeat ?? DefaultHeartbeat;

    internal event Action? Changed;

    /// <summary>Latest immutable snapshot. All fields are copies under the feed lock.</summary>
    internal ChrixFeedSnapshot Snapshot()
    {
        lock (gate)
            return new(state, message, kernelCapability, budgetCapability, events.ToArray(),
                accepted, duplicates, gaps, invalid, dropped, unknown);
    }

    internal (string Epoch, ulong Seq) Cursor
    {
        get { lock (gate) return (epoch, seq); }
    }

    internal string? SubscriptionId
    {
        get { lock (gate) return subscription; }
    }

    /// <summary>Start (or keep) the subscription for one verified bound machine. A different
    /// name or instance always retires the previous subscription; the same binding keeps the
    /// live subscription untouched.</summary>
    internal void Start(string name, string instanceId, Func<CancellationToken, Task<MachineClient>> connect, CancellationToken stopping)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentNullException.ThrowIfNull(connect);
        CancellationTokenSource? previous;
        int myGeneration;
        lock (gate)
        {
            if (disposed) return;
            if (targetName == name && targetInstance == instanceId && loop is { IsCompleted: false }) return;
            previous = lifetime;
            myGeneration = ++generation;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            targetName = name;
            targetInstance = instanceId;
            ClearLocked();
            kernelCapability = budgetCapability = false;
            state = ChrixEventFeedState.Connecting;
            message = "正在连接 Chrix 事件流…";
            var token = lifetime.Token;
            loop = Task.Run(() => RunAsync(myGeneration, name, connect, token));
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        Raise();
    }

    /// <summary>Retire the current subscription and clear every projection. Used when the
    /// verified binding is lost (hide, session change, route loss, unload): the stream is
    /// revoked locally and never keeps a subscription for an unverified target.</summary>
    internal void Reset(string reason = "工作区绑定已失效。")
    {
        CancellationTokenSource? prior;
        lock (gate)
        {
            generation++;
            prior = lifetime;
            lifetime = null;
            loop = null;
            targetName = targetInstance = null;
            ClearLocked();
            kernelCapability = budgetCapability = false;
            state = ChrixEventFeedState.Idle;
            message = reason;
        }
        try { prior?.Cancel(); } catch (ObjectDisposedException) { }
        Raise();
    }

    public ValueTask DisposeAsync()
    {
        bool changed;
        lock (gate) { changed = !disposed; disposed = true; }
        if (changed) Reset("已卸载。");
        Changed = null;
        return ValueTask.CompletedTask;
    }

    private void ClearLocked()
    {
        events.Clear();
        retired.Clear();
        epoch = "";
        seq = 0;
        accepted = duplicates = gaps = invalid = dropped = unknown = 0;
        subscription = null;
    }

    private void Raise() => Changed?.Invoke();

    private async Task RunAsync(int gen, string name, Func<CancellationToken, Task<MachineClient>> connect, CancellationToken token)
    {
        int attempt = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                MachineClient? client = null;
                string? subscriptionId = null;
                Action<string, JsonElement>? handler = null;
                try
                {
                    if (attempt > 0)
                        SetState(gen, ChrixEventFeedState.Reconnecting, $"事件流已断开，正在重连（第 {attempt} 次）…");
                    using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    connectDeadline.CancelAfter(TimeSpan.FromSeconds(8));
                    client = await connect(connectDeadline.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (!client.Supports("events"))
                    {
                        SetState(gen, ChrixEventFeedState.Unavailable, "daemon 未宣告 events 能力；事件订阅不可用。", false, false);
                        await client.DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                    bool kernel = client.Supports("kernelEvents");
                    bool budgets = client.Supports("resourceBudgets");
                    if (!kernel && !budgets)
                    {
                        SetState(gen, ChrixEventFeedState.Unavailable,
                            "daemon 未宣告 kernelEvents / resourceBudgets；没有可订阅的事件类型。", false, false);
                        await client.DisposeAsync().ConfigureAwait(false);
                        return;
                    }
                    var kinds = new List<string>();
                    if (kernel) kinds.AddRange(ChrixEventWire.KernelKinds);
                    if (budgets) kinds.AddRange(ChrixEventWire.BudgetKinds);
                    var parameters = new Dictionary<string, object?> { ["name"] = name, ["kinds"] = kinds };
                    (string Epoch, ulong Seq)? after = null;
                    lock (gate)
                    {
                        if (generation != gen) return;
                        if (epoch.Length != 0 && seq > 0) after = (epoch, seq);
                    }
                    if (after is { } cursor)
                        parameters["after"] = new Dictionary<string, object?>
                        {
                            ["epoch"] = cursor.Epoch,
                            ["seq"] = cursor.Seq.ToString(CultureInfo.InvariantCulture),
                        };
                    var reply = await client.CallAsync("events.subscribe", parameters, connectDeadline.Token).ConfigureAwait(false);
                    subscriptionId = ChrixEventWire.ParseSubscriptionId(reply)
                        ?? throw new InvalidDataException("Invalid events.subscribe result.");
                    var opened = subscriptionId;
                    handler = (method, payload) => OnNotification(gen, opened, method, payload);
                    client.Notification += handler;
                    lock (gate)
                    {
                        if (generation != gen) return;
                        subscription = opened;
                        kernelCapability = kernel;
                        budgetCapability = budgets;
                        state = ChrixEventFeedState.Subscribed;
                        message = $"已订阅 · 内核 {(kernel ? "开启" : "不可用")} · 预算 {(budgets ? "开启" : "不可用")}" +
                            (after is null ? "" : " · 已带游标续传");
                    }
                    Raise();
                    attempt = 0;

                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(heartbeat, token).ConfigureAwait(false);
                        using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        probeDeadline.CancelAfter(TimeSpan.FromSeconds(6));
                        // The light query doubles as a liveness probe and as reconciliation for a
                        // missed notification: only its head cursor is inspected here.
                        var query = await client.CallAsync("events.query",
                            new Dictionary<string, object?> { ["name"] = name, ["limit"] = 1 }, probeDeadline.Token).ConfigureAwait(false);
                        if (!ChrixEventWire.TryReadQueryHead(query, out var headEpoch, out var headSeq))
                            throw new InvalidDataException("Invalid events.query result.");
                        bool behind;
                        lock (gate)
                        {
                            if (generation != gen) return;
                            behind = !string.Equals(headEpoch, epoch, StringComparison.Ordinal) || headSeq > seq;
                        }
                        if (behind) await ReconcileAsync(client, name, gen, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (ChrixRpcException rpc) when (rpc.Code == -32003)
                {
                    SetState(gen, ChrixEventFeedState.Revoked,
                        "daemon 拒绝了事件订阅（能力被撤销或不可用）；已停止，不自动重试。", false, false);
                    break;
                }
                catch (ChrixRpcException rpc) when (rpc.Code == -32602)
                {
                    SetState(gen, ChrixEventFeedState.Revoked, "事件订阅参数被 daemon 拒绝；已停止。");
                    break;
                }
                catch (ChrixRpcException rpc) when (rpc.Code == -32004)
                {
                    if (subscriptionId == null) break;
                    attempt++;
                    SetState(gen, ChrixEventFeedState.Reconnecting, "订阅已被 daemon 撤销，正在重新订阅…");
                }
                catch (Exception error) when (IsRecoverable(error))
                {
                    if (token.IsCancellationRequested) break;
                    attempt++;
                    SetState(gen, ChrixEventFeedState.Reconnecting, $"事件流已断开（{error.GetType().Name}），正在重连…");
                }
                finally
                {
                    if (client != null)
                    {
                        if (handler != null) client.Notification -= handler;
                        if (subscriptionId != null) await TryUnsubscribeAsync(client, subscriptionId).ConfigureAwait(false);
                        try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                    }
                    lock (gate) { if (generation == gen) subscription = null; }
                }
                if (token.IsCancellationRequested) break;
                var backoff = TimeSpan.FromMilliseconds(Math.Min(2000, 200 * Math.Max(1, attempt)));
                try { await Task.Delay(backoff, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            bool changed = false;
            lock (gate)
            {
                if (generation == gen && state is ChrixEventFeedState.Connecting or ChrixEventFeedState.Subscribed or ChrixEventFeedState.Reconnecting)
                {
                    state = ChrixEventFeedState.Idle;
                    message = "事件流已停止。";
                    subscription = null;
                    changed = true;
                }
            }
            if (changed) Raise();
        }
    }

    private async Task ReconcileAsync(MachineClient client, string name, int gen, CancellationToken token)
    {
        for (int page = 0; page < 4 && !token.IsCancellationRequested; page++)
        {
            var parameters = new Dictionary<string, object?> { ["name"] = name, ["limit"] = 64 };
            lock (gate)
            {
                if (generation != gen) return;
                if (epoch.Length != 0 && seq > 0)
                    parameters["after"] = new Dictionary<string, object?>
                    {
                        ["epoch"] = epoch,
                        ["seq"] = seq.ToString(CultureInfo.InvariantCulture),
                    };
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var reply = await client.CallAsync("events.query", parameters, deadline.Token).ConfigureAwait(false);
            if (!ChrixEventWire.TryReadQuery(reply, out var items, out var more, out var headEpoch, out var headSeq))
                throw new InvalidDataException("Invalid events.query result.");
            foreach (var item in items) AcceptItem(gen, item);
            Raise();
            bool behind;
            lock (gate)
            {
                if (generation != gen) return;
                behind = !string.Equals(headEpoch, epoch, StringComparison.Ordinal) || headSeq > seq;
            }
            if (!more || !behind) return;
        }
    }

    private void OnNotification(int gen, string subscriptionId, string method, JsonElement parameters)
    {
        if (method != "events.item" || parameters.ValueKind != JsonValueKind.Object) return;
        if (!parameters.TryGetProperty("subscriptionId", out var id) || id.ValueKind != JsonValueKind.String ||
            !string.Equals(id.GetString(), subscriptionId, StringComparison.Ordinal)) return;
        if (!parameters.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
        {
            lock (gate) { if (generation == gen) invalid++; }
            Raise();
            return;
        }
        AcceptItem(gen, item);
        Raise();
    }

    private void AcceptItem(int gen, JsonElement item)
    {
        if (!ChrixEventWire.TryParseItem(item, out var parsed))
        {
            lock (gate) { if (generation == gen) invalid++; }
            return;
        }
        lock (gate)
        {
            if (generation != gen) return;
            // An item from a replaced epoch is a duplicate from a retired journal generation,
            // never a reason to move the cursor backwards.
            if (parsed.Epoch != epoch && retired.Contains(parsed.Epoch, StringComparer.Ordinal))
            {
                duplicates++;
                return;
            }
            if (parsed.Gap)
            {
                if (string.Equals(parsed.Epoch, epoch, StringComparison.Ordinal) && parsed.Seq <= seq)
                {
                    duplicates++;
                    return;
                }
                RetireLocked(parsed.Epoch);
                epoch = parsed.Epoch;
                seq = parsed.Seq;
                gaps++;
                Append(parsed.ToEvent());
                return;
            }
            if (string.Equals(parsed.Epoch, epoch, StringComparison.Ordinal))
            {
                if (parsed.Seq <= seq)
                {
                    duplicates++;
                    return;
                }
            }
            else
            {
                // The daemon must send a gap before a new epoch; tolerate a missing gap by
                // resetting the cursor and counting the discontinuity (except for the very
                // first item of a fresh subscription, which only establishes the epoch).
                if (epoch.Length != 0)
                {
                    RetireLocked(parsed.Epoch);
                    gaps++;
                }
                epoch = parsed.Epoch;
                seq = 0;
            }
            seq = parsed.Seq;
            accepted++;
            if (parsed.Unknown) unknown++;
            Append(parsed.ToEvent());
        }
    }

    private void RetireLocked(string keep)
    {
        if (epoch.Length == 0 || string.Equals(epoch, keep, StringComparison.Ordinal)) return;
        if (!retired.Contains(epoch, StringComparer.Ordinal)) retired.Add(epoch);
        if (retired.Count > 8) retired.RemoveAt(0);
    }

    private void Append(ChrixFeedEvent item)
    {
        events.Add(item);
        if (events.Count > MaxEvents)
        {
            events.RemoveAt(0);
            dropped++;
        }
    }

    private void SetState(int gen, ChrixEventFeedState next, string text, bool? kernel = null, bool? budgets = null)
    {
        lock (gate)
        {
            if (generation != gen) return;
            state = next;
            message = text;
            if (kernel is { } k) kernelCapability = k;
            if (budgets is { } b) budgetCapability = b;
        }
        Raise();
    }

    private static bool IsRecoverable(Exception error) => error is IOException or ChrixRpcException or ChrixProtocolException
        or TimeoutException or OperationCanceledException or InvalidDataException or ObjectDisposedException
        or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException;

    private static async Task TryUnsubscribeAsync(MachineClient client, string subscriptionId)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            _ = await client.CallAsync("events.unsubscribe",
                new Dictionary<string, object?> { ["subscriptionId"] = subscriptionId }, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ChrixRpcException or ChrixProtocolException or TimeoutException
            or OperationCanceledException or ObjectDisposedException or InvalidOperationException or ArgumentException) { }
    }
}
