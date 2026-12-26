// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using FuFuCode.Extensions.Chrix;
using FuFuCode.Extensions.Chrix.App;

internal static partial class Program
{
    internal const string P7Capabilities =
        "guestFs,workspaceProjection,machineRevision,events,kernelEvents,resourceBudgets";

    /// <summary>Minimal in-process Machine API v1 control daemon for the P7 event/budget flow.
    /// It speaks the real wire framing to the real .NET SDK, keeps an ordered journal with
    /// per-daemon epoch/seq and delivers contract-shaped events.item notifications. Test hooks
    /// emit kernel/budget events, synthetic gaps, duplicates, disconnects and revocations that
    /// the Python fake server does not produce.</summary>
    sealed class EventDaemon : IDisposable
    {
        private readonly object gate = new();
        private readonly List<Connection> connections = [];
        private readonly List<JournalEntry> journal = [];
        private readonly List<SubscriptionRecord> history = [];
        private readonly List<JsonElement> configures = [];
        private readonly List<JsonElement> budgetSets = [];
        private readonly HashSet<string> capabilities;
        private readonly CancellationTokenSource stop = new();
        private readonly Task acceptLoop;
        private readonly string pipe;
        private readonly MachineRecord machine;
        private string epoch = NewId();
        private ulong seq;
        private int nextConnection, subscribes, unsubscribes, configureCount, budgetSetCount, budgetClearCount, budgetResumeCount;
        private int? failSubscribe;

        internal EventDaemon(string pipe, string[] capabilities)
        {
            this.pipe = pipe;
            this.capabilities = new HashSet<string>(capabilities, StringComparer.Ordinal);
            machine = new MachineRecord("sec-bound", NewId(), 1, 512, new string('a', 64));
            acceptLoop = Task.Run(AcceptAsync);
        }

        internal string Pipe => pipe;
        internal MachineRecord Machine { get { lock (gate) return machine; } }
        internal string RunId { get; } = NewId();
        internal int Subscribes { get { lock (gate) return subscribes; } }
        internal int Unsubscribes { get { lock (gate) return unsubscribes; } }
        internal int Configures { get { lock (gate) return configureCount; } }
        internal int BudgetSets { get { lock (gate) return budgetSetCount; } }
        internal int BudgetClears { get { lock (gate) return budgetClearCount; } }
        internal int BudgetResumes { get { lock (gate) return budgetResumeCount; } }
        internal string Epoch { get { lock (gate) return epoch; } }
        internal ulong Seq { get { lock (gate) return seq; } }

        internal List<SubscriptionRecord> History()
        {
            lock (gate) return [.. history];
        }

        internal List<JsonElement> ConfiguresHistory()
        {
            lock (gate) return [.. configures];
        }

        internal List<JsonElement> BudgetSetsHistory()
        {
            lock (gate) return [.. budgetSets];
        }

        internal void SkipSeq(ulong to)
        {
            lock (gate) { if (to > seq) seq = to; }
        }

        internal void SetCapabilities(params string[] next)
        {
            lock (gate)
            {
                capabilities.Clear();
                foreach (string item in next) capabilities.Add(item);
            }
        }

        internal void FailNextSubscribe(int code)
        {
            lock (gate) failSubscribe = code;
        }

        internal static string NewId() => Guid.NewGuid().ToString("N");

        private static JsonElement Empty() => JsonSerializer.SerializeToElement(new { });

        internal JsonElement Emit(string kind, string name, object data)
        {
            JsonElement item;
            lock (gate)
            {
                ulong assigned = ++seq;
                item = BuildItem(epoch, assigned, kind, name, RunId, data);
                journal.Add(new JournalEntry(assigned, item));
            }
            Deliver(item, kind, name);
            return item;
        }

        internal JsonElement EmitKernelExec(string name, int pid = 42, int vcpu = 0, string? capture = "1") =>
            Emit("kernel.exec", name, new { vcpuId = vcpu, pid, captureRevision = capture ?? "1" });

        internal JsonElement EmitKernelWrite(string name, int prefixIndex = 0, int bytes = 64, int pid = 42, int vcpu = 0) =>
            Emit("kernel.fileWrite", name, new { vcpuId = vcpu, pid, captureRevision = "1", prefixIndex, bytesWritten = bytes });

        internal JsonElement EmitKernelConnect(string name, string family = "ipv4", string peerScope = "other", int pid = 42, int vcpu = 0) =>
            Emit("kernel.connect", name, new { vcpuId = vcpu, pid, captureRevision = "1", family, peerScope });

        internal JsonElement EmitBudgetExceeded(string name, string metric = "cpuTimeNs", string limit = "100", string observed = "150",
            string action = "pause", string outcome = "applied") =>
            Emit("budget.exceeded", name, new
            {
                scope = "machine", budgetRevision = "1", metric, limit, observed, action, outcome,
            });

        internal JsonElement EmitMeterSample(string name) =>
            Emit("meter.sample", name, new
            {
                scope = "machine", elapsedMs = "1500", counters = new Dictionary<string, string> { ["cpuTimeNs"] = "1500", ["memoryBytes"] = "1048576" },
            });

        /// <summary>Synthetic same-epoch journal gap at an explicit cursor (no new seq).</summary>
        internal JsonElement EmitGapAt(ulong atSeq, string reason = "sourceLoss", string? lost = "3")
        {
            JsonElement item;
            lock (gate)
            {
                var data = new Dictionary<string, object?> { ["reason"] = reason };
                if (lost is not null) data["lost"] = lost;
                item = BuildItem(epoch, atSeq, "stream.gap", null, null, data);
            }
            DeliverGap(item);
            return item;
        }

        /// <summary>Rotate the daemon journal epoch (drops the old journal) and deliver the
        /// contract-required epochChanged gap as a synthetic item.</summary>
        internal JsonElement RotateEpoch()
        {
            JsonElement item;
            lock (gate)
            {
                epoch = NewId();
                seq = 0;
                journal.Clear();
                item = BuildItem(epoch, 0, "stream.gap", null, null, new { reason = "epochChanged" });
            }
            DeliverGap(item);
            return item;
        }

        /// <summary>Re-deliver an already emitted item on its live subscription (duplicate).</summary>
        internal void DeliverDuplicate(string subscriptionId, JsonElement item)
        {
            List<Connection> targets = [];
            lock (gate)
            {
                foreach (var conn in connections)
                    if (conn.Subscriptions.ContainsKey(subscriptionId)) targets.Add(conn);
            }
            foreach (var conn in targets) _ = SendNotificationAsync(conn, subscriptionId, item);
        }

        internal JsonElement CraftKernelExecAt(ulong atSeq, string forEpoch, int pid = 43) =>
            BuildItem(forEpoch, atSeq, "kernel.exec", machine.Name, RunId, new { vcpuId = 0, pid, captureRevision = "1" });

        internal void DropFeedConnections()
        {
            List<Connection> targets = [];
            lock (gate)
            {
                foreach (var conn in connections)
                    if (conn.Subscriptions.Values.Any(s => s.Kinds is { } kinds && kinds.Contains("kernel.exec"))) targets.Add(conn);
            }
            foreach (var conn in targets)
            {
                try { conn.Pipe.Dispose(); } catch (Exception) { }
            }
        }

        private JsonElement BuildItem(string forEpoch, ulong atSeq, string kind, string? name, string? runId, object data)
        {
            var item = new Dictionary<string, object?>
            {
                ["cursor"] = new Dictionary<string, object?> { ["epoch"] = forEpoch, ["seq"] = atSeq.ToString(CultureInfo.InvariantCulture) },
                ["timeUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["kind"] = kind,
                ["data"] = data,
            };
            if (!string.IsNullOrEmpty(name)) item["name"] = name;
            if (!string.IsNullOrEmpty(runId)) item["runId"] = runId;
            return JsonSerializer.SerializeToElement(item);
        }

        private static bool RequiresRunId(string kind) => kind is "kernel.exec" or "kernel.fileWrite" or "kernel.connect"
            or "meter.sample" or "budget.exceeded" or "budget.unavailable" or "machine.started" or "machine.stopped"
            or "machine.paused" or "machine.resumed" or "machine.failed" or "exec.started" or "exec.exited" or "exec.lost";

        private void Deliver(JsonElement item, string kind, string? name)
        {
            List<(Connection Conn, string Sub)> targets = [];
            lock (gate)
            {
                foreach (var conn in connections)
                    foreach (var sub in conn.Subscriptions.Values)
                        if ((sub.Name is null || sub.Name == name) && (sub.Kinds is null || sub.Kinds.Contains(kind)))
                            targets.Add((conn, sub.Id));
            }
            foreach (var (conn, subId) in targets) _ = SendNotificationAsync(conn, subId, item);
        }

        private void DeliverGap(JsonElement item)
        {
            List<(Connection Conn, string Sub)> targets = [];
            lock (gate)
            {
                foreach (var conn in connections)
                    foreach (var sub in conn.Subscriptions.Values)
                        targets.Add((conn, sub.Id));
            }
            foreach (var (conn, subId) in targets) _ = SendNotificationAsync(conn, subId, item);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                    Connection conn;
                    lock (gate)
                    {
                        conn = new Connection(++nextConnection, server);
                        connections.Add(conn);
                    }
                    _ = Task.Run(() => ServeAsync(conn));
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(Connection conn)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    byte[]? payload = await ReadFrameAsync(conn.Pipe, stop.Token).ConfigureAwait(false);
                    if (payload is null) break;
                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    long id = root.TryGetProperty("id", out var idValue) && idValue.TryGetInt64(out long parsedId) ? parsedId : 0;
                    string method = root.TryGetProperty("method", out var methodValue) ? methodValue.GetString() ?? "" : "";
                    JsonElement parameters = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                        ? p.Clone() : Empty();
                    await HandleRequestAsync(conn, id, method, parameters).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidOperationException) { }
            finally
            {
                lock (gate) { connections.Remove(conn); }
                try { conn.Pipe.Dispose(); } catch (Exception) { }
            }
        }

        private async Task HandleRequestAsync(Connection conn, long id, string method, JsonElement p)
        {
            try
            {
                switch (method)
                {
                    case "initialize":
                    {
                        int major = p.TryGetProperty("major", out var m) && m.TryGetInt32(out int v) ? v : 0;
                        if (major != 1) throw new DaemonRpc(-32002, "unsupported protocol major");
                        string[] caps;
                        lock (gate) caps = capabilities.Order(StringComparer.Ordinal).ToArray();
                        await ReplyAsync(conn, id, new { major = 1, capabilities = caps }).ConfigureAwait(false);
                        return;
                    }
                    case "machine.get":
                    {
                        var reply = ResolveMachine(p);
                        await ReplyAsync(conn, id, reply).ConfigureAwait(false);
                        return;
                    }
                    case "machine.list":
                    {
                        await ReplyAsync(conn, id, new { machines = new[] { MachineRecordJson(machine) } }).ConfigureAwait(false);
                        return;
                    }
                    case "events.subscribe":
                    {
                        var (result, backfill, subId) = Subscribe(conn, p);
                        await ReplyAsync(conn, id, result).ConfigureAwait(false);
                        foreach (var item in backfill) await SendNotificationAsync(conn, subId, item).ConfigureAwait(false);
                        return;
                    }
                    case "events.unsubscribe":
                    {
                        string subId = Str(p, "subscriptionId") ?? "";
                        lock (gate)
                        {
                            if (!conn.Subscriptions.Remove(subId)) throw new DaemonRpc(-32004, "subscription not found");
                            unsubscribes++;
                        }
                        await ReplyAsync(conn, id, new { }).ConfigureAwait(false);
                        return;
                    }
                    case "events.query":
                    {
                        await ReplyAsync(conn, id, Query(p)).ConfigureAwait(false);
                        return;
                    }
                    case "events.configure":
                    {
                        await ReplyAsync(conn, id, Configure(p)).ConfigureAwait(false);
                        return;
                    }
                    case "budget.set":
                    {
                        await ReplyAsync(conn, id, BudgetSet(p)).ConfigureAwait(false);
                        return;
                    }
                    case "budget.get":
                    {
                        await ReplyAsync(conn, id, BudgetGet(p)).ConfigureAwait(false);
                        return;
                    }
                    case "budget.clear":
                    {
                        await ReplyAsync(conn, id, BudgetClear(p)).ConfigureAwait(false);
                        return;
                    }
                    case "budget.resume":
                    {
                        await ReplyAsync(conn, id, BudgetResume(p)).ConfigureAwait(false);
                        return;
                    }
                    case "metrics.get":
                    {
                        RequireCapability("resourceBudgets");
                        var m = ResolveMachine(p);
                        await ReplyAsync(conn, id, new
                        {
                            name = m["name"], runId = RunId,
                            sample = new
                            {
                                scope = "machine", elapsedMs = "1234",
                                counters = new Dictionary<string, string> { ["cpuTimeNs"] = "5678", ["memoryBytes"] = "1048576" },
                            },
                        }).ConfigureAwait(false);
                        return;
                    }
                    default:
                        throw new DaemonRpc(-32601, "method not found");
                }
            }
            catch (DaemonRpc error)
            {
                await ErrorAsync(conn, id, error.Code, error.Message).ConfigureAwait(false);
            }
        }

        private void RequireCapability(string capability)
        {
            lock (gate)
                if (!capabilities.Contains(capability)) throw new DaemonRpc(-32003, "capability unavailable: " + capability);
        }

        private Dictionary<string, object?> MachineRecordJson(MachineRecord m) => new()
        {
            ["name"] = m.Name, ["instanceId"] = m.InstanceId, ["arch"] = "amd64", ["cpus"] = m.Cpus,
            ["ramMiB"] = m.RamMiB, ["image"] = "default", ["live"] = false, ["state"] = m.State, ["revision"] = m.Revision,
        };

        private Dictionary<string, object?> ResolveMachine(JsonElement p)
        {
            string name = Str(p, "name") ?? "";
            lock (gate)
            {
                if (name != machine.Name) throw new DaemonRpc(-32004, "machine not found");
                if (Str(p, "expectedId") is { } expected && expected != machine.InstanceId)
                    throw new DaemonRpc(-32005, "instance id mismatch");
                return MachineRecordJson(machine);
            }
        }

        private (object Result, List<JsonElement> Backfill, string SubId) Subscribe(Connection conn, JsonElement p)
        {
            RequireCapability("events");
            string? name = Str(p, "name");
            string[]? kinds = Strings(p, "kinds");
            lock (gate)
            {
                if (kinds is not null)
                    foreach (string kind in kinds)
                    {
                        string? needed = kind switch
                        {
                            "kernel.exec" or "kernel.fileWrite" or "kernel.connect" => "kernelEvents",
                            "meter.sample" or "budget.exceeded" or "budget.unavailable" => "resourceBudgets",
                            _ => null,
                        };
                        if (needed is not null && !capabilities.Contains(needed))
                            throw new DaemonRpc(-32003, "event kind capability missing");
                    }
                if (failSubscribe is { } code)
                {
                    failSubscribe = null;
                    throw new DaemonRpc(code, "fixture revoked subscription");
                }
                string subId = NewId();
                var sub = new Subscription(subId, name, kinds is null ? null : new HashSet<string>(kinds, StringComparer.Ordinal));
                conn.Subscriptions[subId] = sub;
                subscribes++;
                string? afterEpoch = null;
                ulong afterSeq = 0;
                var backfill = new List<JsonElement>();
                if (p.TryGetProperty("after", out var after))
                {
                    afterEpoch = Str(after, "epoch");
                    afterSeq = ParseU64(Str(after, "seq"));
                    if (afterEpoch == epoch && afterSeq > seq) throw new DaemonRpc(-32602, "after is ahead of head");
                    if (afterEpoch != epoch)
                    {
                        backfill.Add(BuildItem(epoch, 0, "stream.gap", null, null, new { reason = "epochChanged" }));
                        afterSeq = 0;
                        afterEpoch = epoch;
                    }
                    foreach (var entry in journal)
                    {
                        if (entry.Seq <= afterSeq) continue;
                        if (name is not null && ItemName(entry.Item) != name) continue;
                        if (kinds is not null && !kinds.Contains(ItemKind(entry.Item))) continue;
                        backfill.Add(entry.Item);
                        if (backfill.Count >= 64) break;
                    }
                }
                history.Add(new SubscriptionRecord(conn.Id, subId, name, kinds ?? [], afterEpoch, afterSeq));
                return (new Dictionary<string, object?>
                {
                    ["subscriptionId"] = subId,
                    ["head"] = new Dictionary<string, object?> { ["epoch"] = epoch, ["seq"] = seq.ToString(CultureInfo.InvariantCulture) },
                }, backfill, subId);
            }
        }

        private Dictionary<string, object?> Query(JsonElement p)
        {
            RequireCapability("events");
            string? name = Str(p, "name");
            string[]? kinds = Strings(p, "kinds");
            int limit = p.TryGetProperty("limit", out var l) && l.TryGetInt32(out int lim) ? Math.Clamp(lim, 1, 64) : 32;
            lock (gate)
            {
                var items = new List<object?>();
                var head = new Dictionary<string, object?> { ["epoch"] = epoch, ["seq"] = seq.ToString(CultureInfo.InvariantCulture) };
                string cursorEpoch = epoch;
                ulong next = 0;
                if (p.TryGetProperty("after", out var after))
                {
                    string? ae = Str(after, "epoch");
                    ulong aseq = ParseU64(Str(after, "seq"));
                    if (aseq > seq && ae == epoch) throw new DaemonRpc(-32602, "after is ahead of head");
                    if (ae != epoch)
                    {
                        items.Add(BuildItem(epoch, 0, "stream.gap", null, null, new { reason = "epochChanged" }));
                        next = 0;
                    }
                    else next = aseq;
                }
                bool truncated = false;
                foreach (var entry in journal)
                {
                    if (entry.Seq <= next) continue;
                    if (name is not null && ItemName(entry.Item) != name) { next = entry.Seq; continue; }
                    if (kinds is not null && !kinds.Contains(ItemKind(entry.Item))) { next = entry.Seq; continue; }
                    if (items.Count >= limit) { truncated = true; break; }
                    items.Add(entry.Item);
                    next = entry.Seq;
                }
                ulong finalNext = truncated ? next : seq;
                return new Dictionary<string, object?>
                {
                    ["items"] = items,
                    ["next"] = new Dictionary<string, object?> { ["epoch"] = cursorEpoch, ["seq"] = finalNext.ToString(CultureInfo.InvariantCulture) },
                    ["head"] = head,
                    ["hasMore"] = finalNext < seq,
                };
            }
        }

        private Dictionary<string, object?> Configure(JsonElement p)
        {
            RequireCapability("kernelEvents");
            var m = ResolveMachine(p);
            lock (gate)
            {
                var stored = p.TryGetProperty("writePrefixes", out var prefixes) && prefixes.ValueKind == JsonValueKind.Array
                    ? prefixes.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
                int retention = p.TryGetProperty("retentionSeconds", out var r) && r.TryGetInt32(out int rv) ? rv : 3600;
                bool enabled = p.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
                if (stored.Any(x => x.Length is 0 or > 256) || retention is < 1 or > 86400)
                    throw new DaemonRpc(-32602, "invalid capture parameters");
                configureCount++;
                var echo = new Dictionary<string, object?>
                {
                    ["name"] = m["name"], ["enabled"] = enabled, ["writePrefixes"] = stored, ["retentionSeconds"] = retention,
                };
                configures.Add(JsonSerializer.SerializeToElement(echo));
                hostConfigures.Add(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["name"] = p.TryGetProperty("name", out var n) ? n.GetString() : null,
                    ["expectedId"] = p.TryGetProperty("expectedId", out var eid) ? eid.GetString() : null,
                    ["enabled"] = enabled, ["writePrefixes"] = stored, ["retentionSeconds"] = retention,
                }));
                return echo;
            }
        }

        private readonly List<JsonElement> hostConfigures = [];

        internal List<JsonElement> ConfigureRequests()
        {
            lock (gate) return [.. hostConfigures];
        }

        private Dictionary<string, object?> BudgetSet(JsonElement p)
        {
            RequireCapability("resourceBudgets");
            var m = ResolveMachine(p);
            lock (gate)
            {
                if (!p.TryGetProperty("limits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
                    !limits.EnumerateObject().Any()) throw new DaemonRpc(-32602, "limits required");
                string action = Str(p, "action") ?? "";
                if (action is not ("pause" or "terminate")) throw new DaemonRpc(-32602, "invalid action");
                int revision = budgetSetCount + 1;
                var echoed = new Dictionary<string, string>();
                foreach (var member in limits.EnumerateObject())
                    echoed[member.Name] = member.Value.GetString() ?? "";
                budgetSetCount++;
                var budget = new Dictionary<string, object?>
                {
                    ["name"] = m["name"], ["scope"] = "machine", ["budgetRevision"] = revision.ToString(CultureInfo.InvariantCulture),
                    ["limits"] = echoed, ["action"] = action,
                };
                budgets[machine.Name] = budget;
                budgetSets.Add(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["name"] = p.TryGetProperty("name", out var n) ? n.GetString() : null,
                    ["expectedId"] = p.TryGetProperty("expectedId", out var eid) ? eid.GetString() : null,
                    ["action"] = action, ["limits"] = echoed,
                }));
                return budget;
            }
        }

        private readonly Dictionary<string, Dictionary<string, object?>> budgets = [];

        private Dictionary<string, object?> BudgetGet(JsonElement p)
        {
            RequireCapability("resourceBudgets");
            var m = ResolveMachine(p);
            lock (gate)
            {
                if (!budgets.TryGetValue(machine.Name, out var budget)) throw new DaemonRpc(-32004, "budget not configured");
                return budget;
            }
        }

        private Dictionary<string, object?> BudgetClear(JsonElement p)
        {
            RequireCapability("resourceBudgets");
            _ = ResolveMachine(p);
            lock (gate)
            {
                if (!budgets.Remove(machine.Name)) throw new DaemonRpc(-32004, "budget not configured");
                budgetClearCount++;
                return new Dictionary<string, object?> { ["removed"] = true };
            }
        }

        private Dictionary<string, object?> BudgetResume(JsonElement p)
        {
            RequireCapability("resourceBudgets");
            _ = ResolveMachine(p);
            lock (gate)
            {
                if (!budgets.ContainsKey(machine.Name)) throw new DaemonRpc(-32004, "budget not configured");
                budgetResumeCount++;
                return new Dictionary<string, object?> { ["resumed"] = true };
            }
        }

        private static string? Str(JsonElement p, string name) =>
            p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string[]? Strings(JsonElement p, string name)
        {
            if (!p.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
            return v.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        }

        private static ulong ParseU64(string? text) =>
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? value : 0;

        private static string ItemKind(JsonElement item) => item.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";

        private static string ItemName(JsonElement item) => item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";

        private async Task ReplyAsync(Connection conn, long id, object result) =>
            await SendFrameAsync(conn, new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }).ConfigureAwait(false);

        private async Task ErrorAsync(Connection conn, long id, int code, string message) =>
            await SendFrameAsync(conn, new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message },
            }).ConfigureAwait(false);

        private async Task SendNotificationAsync(Connection conn, string subscriptionId, JsonElement item)
        {
            try
            {
                await SendFrameAsync(conn, new Dictionary<string, object?>
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "events.item",
                    ["params"] = new Dictionary<string, object?> { ["subscriptionId"] = subscriptionId, ["item"] = item },
                }).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }

        private static async Task SendFrameAsync(Connection conn, object frame)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(frame);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
            await conn.Write.WaitAsync().ConfigureAwait(false);
            try
            {
                await conn.Pipe.WriteAsync(header).ConfigureAwait(false);
                await conn.Pipe.WriteAsync(payload).ConfigureAwait(false);
                await conn.Pipe.FlushAsync().ConfigureAwait(false);
            }
            finally { conn.Write.Release(); }
        }

        private static async Task<byte[]?> ReadFrameAsync(Stream pipe, CancellationToken ct)
        {
            byte[] header = new byte[4];
            int read = await ReadAtMostAsync(pipe, header, ct).ConfigureAwait(false);
            if (read == 0) return null;
            if (read < 4) return null;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length is 0 or > 262144) throw new IOException("invalid fixture frame length");
            byte[] payload = new byte[length];
            int got = await ReadAtMostAsync(pipe, payload, ct).ConfigureAwait(false);
            return got == length ? payload : null;
        }

        private static async Task<int> ReadAtMostAsync(Stream pipe, byte[] buffer, CancellationToken ct)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await pipe.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        public void Dispose()
        {
            stop.Cancel();
            lock (gate)
            {
                foreach (var conn in connections.ToArray())
                    try { conn.Pipe.Dispose(); } catch (Exception) { }
                connections.Clear();
            }
            try { acceptLoop.Wait(2000); } catch (Exception) { }
            stop.Dispose();
        }

        internal sealed record MachineRecord(string Name, string InstanceId, int Cpus, int RamMiB, string Revision, string State = "stopped");
        private sealed record JournalEntry(ulong Seq, JsonElement Item);
        internal sealed record SubscriptionRecord(int Connection, string Id, string? Name, string[] Kinds, string? AfterEpoch, ulong AfterSeq);

        private sealed class Subscription(string id, string? name, HashSet<string>? kinds)
        {
            internal string Id { get; } = id;
            internal string? Name { get; } = name;
            internal HashSet<string>? Kinds { get; } = kinds;
        }

        private sealed class Connection(int id, NamedPipeServerStream pipe)
        {
            internal int Id { get; } = id;
            internal NamedPipeServerStream Pipe { get; } = pipe;
            internal Dictionary<string, Subscription> Subscriptions { get; } = new(StringComparer.Ordinal);
            internal SemaphoreSlim Write { get; } = new(1, 1);
        }

        private sealed class DaemonRpc(int code, string message) : Exception(message)
        {
            internal int Code { get; } = code;
        }
    }
}
