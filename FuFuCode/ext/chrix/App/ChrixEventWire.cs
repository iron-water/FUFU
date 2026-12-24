// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using System.Text.Json;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>One event item after the shared wire validation. Every field is already bounded
/// and typed; no caller-supplied string is ever placed into a label unvalidated.</summary>
internal readonly record struct ChrixParsedEvent(string Epoch, ulong Seq, string Kind, string Name, string Detail,
    bool Gap, bool Unknown)
{
    internal ChrixFeedEvent ToEvent() => new(Seq, Epoch, Kind, Name, Detail, Gap, Unknown);
}

/// <summary>Strict readers for the frozen P7 events-v1 / Machine API v1 wire shapes the P7
/// surfaces consume: event items, subscription/query results, capture echoes, budgets and
/// metrics. Duplicate or unknown object members and out-of-range numbers are rejected so a
/// malformed reply can never be projected as authoritative display data.</summary>
internal static class ChrixEventWire
{
    internal const string EnabledKey = "chrix.events.enabled";
    internal const string PrefixesKey = "chrix.events.writePrefixes";
    internal const string RetentionKey = "chrix.events.retentionSeconds";
    internal const string BudgetActionKey = "chrix.budget.onExceed";
    internal static readonly string[] BudgetMetrics =
        ["cpuTimeNs", "retiredInstructions", "memoryBytes", "diskWriteBytes", "networkRxBytes", "networkTxBytes"];
    internal static readonly string[] KernelKinds = ["kernel.exec", "kernel.fileWrite", "kernel.connect"];
    internal static readonly string[] BudgetKinds = ["meter.sample", "budget.exceeded", "budget.unavailable"];
    private static readonly string[] LifecycleKinds =
    [
        "machine.created", "machine.configured", "machine.started", "machine.paused", "machine.resumed",
        "machine.stopped", "machine.failed", "machine.deleted",
        "exec.started", "exec.exited", "exec.lost",
        "snapshot.created", "snapshot.restored", "snapshot.forked", "snapshot.dropped",
    ];
    private const long MaxSafeInteger = 9007199254740991;

    internal static string BudgetKey(string metric) => "chrix.budget." + metric;

    internal static bool IsPositiveOpaqueId(string? value) => IsHex32(value) && value!.Any(c => c != '0');

    internal static bool IsHex32(string? value) => value is { Length: 32 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsCanonicalId(string? value) => IsHex32(value) && value!.Any(c => c != '0');

    /// <summary>Canonical unsigned 64-bit decimal string: no sign, no padding, no leading zero.</summary>
    internal static bool TryCanonicalU64(string? text, out ulong value)
    {
        value = 0;
        if (text is not { Length: >= 1 and <= 20 } || !text.All(char.IsAsciiDigit)) return false;
        if (text.Length > 1 && text[0] == '0') return false;
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TrySafeInteger(JsonElement item, out long value)
    {
        value = 0;
        return item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value) && value is >= 0 and <= MaxSafeInteger;
    }

    private static bool TryReadExactObject(JsonElement value, string[] allowed, out Dictionary<string, JsonElement> map)
    {
        map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) return false;
        foreach (var member in value.EnumerateObject())
            if (!allowed.Contains(member.Name, StringComparer.Ordinal) || !map.TryAdd(member.Name, member.Value)) return false;
        return true;
    }

    private static bool TryUInt(JsonElement value, int minimum, int maximum, out int number)
    {
        number = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out number)) return false;
        return number >= minimum && number <= maximum;
    }

    private static bool TryCursor(JsonElement value, out string epoch, out ulong seq)
    {
        epoch = "";
        seq = 0;
        if (!TryReadExactObject(value, ["epoch", "seq"], out var map)) return false;
        if (!map.TryGetValue("epoch", out var e) || e.ValueKind != JsonValueKind.String) return false;
        epoch = e.GetString() ?? "";
        if (!IsHex32(epoch)) return false;
        if (!map.TryGetValue("seq", out var s) || s.ValueKind != JsonValueKind.String) return false;
        return TryCanonicalU64(s.GetString(), out seq);
    }

    internal static string? ParseSubscriptionId(JsonElement reply)
    {
        if (!TryReadExactObject(reply, ["subscriptionId", "head"], out var map)) return null;
        if (!map.TryGetValue("subscriptionId", out var id) || id.ValueKind != JsonValueKind.String) return null;
        string value = id.GetString() ?? "";
        if (!IsPositiveOpaqueId(value)) return null;
        if (!map.TryGetValue("head", out var head) || !TryCursor(head, out _, out _)) return null;
        return value;
    }

    internal static bool TryReadQueryHead(JsonElement reply, out string epoch, out ulong seq)
    {
        epoch = "";
        seq = 0;
        if (reply.ValueKind != JsonValueKind.Object) return false;
        return reply.TryGetProperty("head", out var head) && TryCursor(head, out epoch, out seq);
    }

    internal static bool TryReadQuery(JsonElement reply, out List<JsonElement> items, out bool hasMore,
        out string epoch, out ulong seq)
    {
        items = [];
        hasMore = false;
        epoch = "";
        seq = 0;
        if (!TryReadExactObject(reply, ["items", "next", "head", "hasMore"], out var map)) return false;
        if (!map.TryGetValue("items", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 64) return false;
        if (!map.TryGetValue("hasMore", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        hasMore = more.GetBoolean();
        if (!map.TryGetValue("head", out var head) || !TryCursor(head, out epoch, out seq)) return false;
        if (!map.TryGetValue("next", out var next) || !TryCursor(next, out _, out _)) return false;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            items.Add(item.Clone());
        }
        return true;
    }

    /// <summary>Validates one event item against the v1 shapes this extension understands.
    /// Unknown kinds with a legal cursor are accepted for cursor advance only; every other
    /// deviation returns false so the item is counted as invalid and never displayed.</summary>
    internal static bool TryParseItem(JsonElement item, out ChrixParsedEvent parsed)
    {
        parsed = default;
        if (!TryReadExactObject(item, ["cursor", "timeUnixMs", "kind", "name", "runId", "data"], out var map)) return false;
        if (!map.TryGetValue("cursor", out var cursor) || !TryCursor(cursor, out var epoch, out var seq)) return false;
        if (!map.TryGetValue("kind", out var kindValue) || kindValue.ValueKind != JsonValueKind.String) return false;
        string kind = kindValue.GetString() ?? "";
        if (kind.Length is < 1 or > 64 || !kind.All(c => char.IsAsciiLetterOrDigit(c) || c == '.')) return false;
        if (!map.TryGetValue("timeUnixMs", out var timeValue) || !TrySafeInteger(timeValue, out _)) return false;
        string name = "";
        if (map.TryGetValue("name", out var nameValue))
        {
            if (nameValue.ValueKind != JsonValueKind.String) return false;
            name = nameValue.GetString() ?? "";
            if (!ChrixApi.Name(name)) return false;
        }
        if (map.TryGetValue("runId", out var runValue))
        {
            if (runValue.ValueKind != JsonValueKind.String || !IsPositiveOpaqueId(runValue.GetString())) return false;
        }
        if (!map.TryGetValue("data", out var data) || data.ValueKind != JsonValueKind.Object) return false;

        if (kind == "stream.gap") return TryParseGap(data, epoch, seq, name, out parsed);
        if (name.Length == 0 || seq == 0) return false;
        if (kind is "kernel.exec" or "kernel.fileWrite" or "kernel.connect" or "meter.sample"
            or "budget.exceeded" or "budget.unavailable")
        {
            string? detail = kind switch
            {
                "kernel.exec" => KernelExec(data),
                "kernel.fileWrite" => KernelWrite(data),
                "kernel.connect" => KernelConnect(data),
                "meter.sample" => MeterSample(data),
                "budget.exceeded" => BudgetExceeded(data),
                _ => BudgetUnavailable(data),
            };
            if (detail is null) return false;
            parsed = new(epoch, seq, kind, name, detail, false, false);
            return true;
        }
        if (LifecycleKinds.Contains(kind, StringComparer.Ordinal))
        {
            parsed = new(epoch, seq, kind, name, "", false, false);
            return true;
        }
        // Future same-major kind: advance the cursor, never interpret the payload.
        parsed = new(epoch, seq, kind, name, "未识别的事件类型（仅推进游标）", false, true);
        return true;
    }

    private static bool TryParseGap(JsonElement data, string epoch, ulong seq, string name, out ChrixParsedEvent parsed)
    {
        parsed = default;
        if (!TryReadExactObject(data, ["reason", "vcpuId", "captureRevision", "lost"], out var map)) return false;
        if (!map.TryGetValue("reason", out var reasonValue) || reasonValue.ValueKind != JsonValueKind.String) return false;
        string reason = reasonValue.GetString() ?? "";
        if (reason is not ("retention" or "epochChanged" or "sourceLoss" or "ownerLoss")) return false;
        string detail = reason switch
        {
            "retention" => "日志缺口 · retention（保留窗口已淘汰旧记录）",
            "epochChanged" => "日志缺口 · epochChanged（daemon 日志代次变化）",
            "sourceLoss" => "来源缺口 · sourceLoss",
            _ => "所有者缺口 · ownerLoss",
        };
        if (map.TryGetValue("lost", out var lost) && lost.ValueKind == JsonValueKind.String &&
            TryCanonicalU64(lost.GetString(), out _)) detail += " · 丢失 " + lost.GetString();
        if (map.TryGetValue("captureRevision", out var revision) && revision.ValueKind == JsonValueKind.String &&
            TryCanonicalU64(revision.GetString(), out ulong cap) && cap > 0)
        {
            detail += " · 捕获 r" + revision.GetString();
            if (map.TryGetValue("vcpuId", out var vcpu) && TryUInt(vcpu, 0, 7, out int v)) detail += " · vCPU" + v;
        }
        parsed = new(epoch, seq, "stream.gap", name, detail, true, false);
        return true;
    }

    private static bool TryVcpuPid(JsonElement data, out string head)
    {
        head = "";
        if (!data.TryGetProperty("vcpuId", out var vcpu) || !TryUInt(vcpu, 0, 7, out int v)) return false;
        if (!data.TryGetProperty("pid", out var pid) || !TryUInt(pid, 1, int.MaxValue, out int p)) return false;
        if (!data.TryGetProperty("captureRevision", out var revision) || revision.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(revision.GetString(), out ulong cap) || cap == 0) return false;
        head = $"vCPU{v} · pid {p} · 捕获 r{revision.GetString()}";
        return true;
    }

    private static string? KernelExec(JsonElement data)
    {
        if (!TryReadExactObject(data, ["vcpuId", "pid", "captureRevision"], out _)) return null;
        return TryVcpuPid(data, out var head) ? head : null;
    }

    private static string? KernelWrite(JsonElement data)
    {
        if (!TryReadExactObject(data, ["vcpuId", "pid", "captureRevision", "prefixIndex", "bytesWritten"], out var map)) return null;
        if (!TryVcpuPid(data, out var head)) return null;
        if (!map.TryGetValue("prefixIndex", out var index) || !TryUInt(index, 0, 7, out int prefix)) return null;
        if (!map.TryGetValue("bytesWritten", out var written) || !TryUInt(written, 1, int.MaxValue, out int bytes)) return null;
        return $"{head} · 前缀 #{prefix} · {bytes} 字节";
    }

    private static string? KernelConnect(JsonElement data)
    {
        if (!TryReadExactObject(data, ["vcpuId", "pid", "captureRevision", "family", "peerScope"], out var map)) return null;
        if (!TryVcpuPid(data, out var head)) return null;
        if (!map.TryGetValue("family", out var family) || family.ValueKind != JsonValueKind.String ||
            family.GetString() is not ("ipv4" or "ipv6")) return null;
        if (!map.TryGetValue("peerScope", out var scope) || scope.ValueKind != JsonValueKind.String ||
            scope.GetString() is not ("loopback" or "linkLocal" or "private" or "other")) return null;
        return $"{head} · {family.GetString()} {scope.GetString()}";
    }

    private static string? MeterSample(JsonElement data)
    {
        if (!TryReadExactObject(data, ["scope", "taskId", "accountingId", "elapsedMs", "counters"], out var map)) return null;
        if (!TryBudgetScope(map, out var scope, out _)) return null;
        if (!map.TryGetValue("elapsedMs", out var elapsed) || elapsed.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(elapsed.GetString(), out _)) return null;
        if (!map.TryGetValue("counters", out var counters) || counters.ValueKind != JsonValueKind.Object) return null;
        var seenCounters = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>(3);
        int count = 0;
        foreach (var member in counters.EnumerateObject())
        {
            if (!BudgetMetrics.Contains(member.Name, StringComparer.Ordinal) || member.Value.ValueKind != JsonValueKind.String ||
                !TryCanonicalU64(member.Value.GetString(), out _) || !seenCounters.Add(member.Name)) return null;
            count++;
            if (parts.Count < 3) parts.Add($"{member.Name}={member.Value.GetString()}");
        }
        if (count == 0) return null;
        return $"{scope} · elapsed {elapsed.GetString()} ms · " + string.Join(" · ", parts);
    }

    private static string? BudgetExceeded(JsonElement data)
    {
        if (!TryReadExactObject(data,
                ["scope", "taskId", "accountingId", "budgetRevision", "metric", "limit", "observed", "action", "outcome"], out var map))
            return null;
        if (!TryBudgetScope(map, out var scope, out _)) return null;
        if (!TryBudgetCommon(map, out var metric, out var action, out var outcome)) return null;
        if (!map.TryGetValue("limit", out var limit) || limit.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(limit.GetString(), out ulong ceiling) || ceiling == 0) return null;
        if (!map.TryGetValue("observed", out var observed) || observed.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(observed.GetString(), out _)) return null;
        return $"{scope} · {metric} {limit.GetString()} → {observed.GetString()} · {action} {outcome}";
    }

    private static string? BudgetUnavailable(JsonElement data)
    {
        if (!TryReadExactObject(data, ["scope", "taskId", "accountingId", "budgetRevision", "metric", "action", "outcome"], out var map))
            return null;
        if (!TryBudgetScope(map, out var scope, out _)) return null;
        if (!TryBudgetCommon(map, out var metric, out var action, out var outcome)) return null;
        return $"{scope} · {metric} 无法计量 · {action} {outcome}";
    }

    private static bool TryBudgetScope(Dictionary<string, JsonElement> map, out string scope, out string task)
    {
        scope = "";
        task = "";
        if (!map.TryGetValue("scope", out var value) || value.ValueKind != JsonValueKind.String) return false;
        scope = value.GetString() ?? "";
        if (scope is not ("machine" or "task")) return false;
        bool hasTask = map.TryGetValue("taskId", out var taskValue), hasAccounting = map.TryGetValue("accountingId", out var accountingValue);
        if (scope == "task")
        {
            if (!hasTask || taskValue.ValueKind != JsonValueKind.String || taskValue.GetString() is not { Length: > 0 and <= 128 }) return false;
            if (taskValue.GetString()!.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))) return false;
            if (!hasAccounting || accountingValue.ValueKind != JsonValueKind.String || !IsCanonicalId(accountingValue.GetString())) return false;
            task = " · task " + taskValue.GetString();
            return true;
        }
        return !hasTask && !hasAccounting;
    }

    private static bool TryBudgetCommon(Dictionary<string, JsonElement> map, out string metric, out string action, out string outcome)
    {
        metric = "";
        action = "";
        outcome = "";
        if (!map.TryGetValue("budgetRevision", out var revision) || revision.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(revision.GetString(), out ulong rev) || rev == 0) return false;
        if (!map.TryGetValue("metric", out var metricValue) || metricValue.ValueKind != JsonValueKind.String) return false;
        metric = metricValue.GetString() ?? "";
        if (!BudgetMetrics.Contains(metric, StringComparer.Ordinal)) return false;
        if (!map.TryGetValue("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String ||
            actionValue.GetString() is not ("pause" or "terminate")) return false;
        if (!map.TryGetValue("outcome", out var outcomeValue) || outcomeValue.ValueKind != JsonValueKind.String ||
            outcomeValue.GetString() is not ("applied" or "failed")) return false;
        action = actionValue.GetString()!;
        outcome = outcomeValue.GetString()!;
        return true;
    }

    /// <summary>Parses the capture policy text (one guest path per line). An empty text is the
    /// explicit empty prefix list; duplicates and non-canonical paths reject the whole input.</summary>
    internal static bool TryParsePrefixes(string? text, out string[] prefixes)
    {
        prefixes = [];
        var lines = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > 8) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!ValidPrefix(line) || !seen.Add(line)) return false;
        }
        prefixes = lines;
        return true;
    }

    internal static bool ValidPrefix(string? value)
    {
        if (value == "/") return true;
        if (!ChrixApi.GuestPath(value)) return false;
        try { return ChrixApi.Utf8.GetByteCount(value!) <= 256; }
        catch (System.Text.EncoderFallbackException) { return false; }
    }

    internal static bool TryParseCaptureResult(JsonElement reply, string expectedName, out bool enabled,
        out string[] prefixes, out int retention)
    {
        enabled = false;
        prefixes = [];
        retention = 0;
        if (!TryReadExactObject(reply, ["name", "enabled", "writePrefixes", "retentionSeconds"], out var map)) return false;
        if (!map.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != expectedName) return false;
        if (!map.TryGetValue("enabled", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        enabled = flag.GetBoolean();
        if (!map.TryGetValue("writePrefixes", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 8) return false;
        var parsed = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            string value = item.GetString() ?? "";
            if (!ValidPrefix(value) || parsed.Contains(value, StringComparer.Ordinal)) return false;
            parsed.Add(value);
        }
        prefixes = parsed.ToArray();
        if (!map.TryGetValue("retentionSeconds", out var seconds) || !TryUInt(seconds, 1, 86400, out retention)) return false;
        return true;
    }

    internal static bool TryReadBudget(JsonElement reply, string expectedName, out string revision,
        out Dictionary<string, string> limits, out string action)
    {
        revision = "";
        limits = new Dictionary<string, string>(StringComparer.Ordinal);
        action = "";
        if (!TryReadExactObject(reply, ["name", "taskId", "scope", "accountingId", "budgetRevision", "limits", "action"], out var map)) return false;
        if (!map.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != expectedName) return false;
        if (!map.TryGetValue("scope", out var scope) || scope.ValueKind != JsonValueKind.String || scope.GetString() != "machine") return false;
        if (map.ContainsKey("taskId") || map.ContainsKey("accountingId")) return false;
        if (!map.TryGetValue("budgetRevision", out var budgetRevision) || budgetRevision.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(budgetRevision.GetString(), out ulong rev) || rev == 0) return false;
        if (!map.TryGetValue("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String ||
            actionValue.GetString() is not ("pause" or "terminate")) return false;
        if (!map.TryGetValue("limits", out var limitMap) || limitMap.ValueKind != JsonValueKind.Object) return false;
        foreach (var member in limitMap.EnumerateObject())
        {
            if (!BudgetMetrics.Contains(member.Name, StringComparer.Ordinal) || member.Value.ValueKind != JsonValueKind.String ||
                !TryCanonicalU64(member.Value.GetString(), out ulong limit) || limit == 0 || !limits.TryAdd(member.Name, member.Value.GetString()!))
                return false;
        }
        if (limits.Count == 0) return false;
        revision = budgetRevision.GetString()!;
        action = actionValue.GetString()!;
        return true;
    }

    internal static string? FormatBudget(JsonElement reply, string expectedName)
    {
        if (!TryReadBudget(reply, expectedName, out var revision, out var limits, out var action)) return null;
        string summary = string.Join(" · ", BudgetMetrics.Where(limits.ContainsKey).Select(m => $"{m}={limits[m]}"));
        return $"预算 r{revision} · {action} · {summary}";
    }

    internal static bool TryReadRemoved(JsonElement reply) =>
        TryReadExactObject(reply, ["removed"], out var map) && map.TryGetValue("removed", out var value) && value.ValueKind == JsonValueKind.True;

    internal static bool TryReadResumed(JsonElement reply) =>
        TryReadExactObject(reply, ["resumed"], out var map) && map.TryGetValue("resumed", out var value) && value.ValueKind == JsonValueKind.True;


    internal static string? FormatMetrics(JsonElement reply)
    {
        if (!TryReadExactObject(reply, ["name", "runId", "sample"], out var map)) return null;
        if (!map.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String || !ChrixApi.Name(name.GetString())) return null;
        if (!map.TryGetValue("runId", out var run) || run.ValueKind != JsonValueKind.String || !IsCanonicalId(run.GetString())) return null;
        if (!map.TryGetValue("sample", out var sample) || !TryReadExactObject(sample, ["scope", "taskId", "accountingId", "elapsedMs", "counters"], out var fields)) return null;
        if (!TryBudgetScope(fields, out var scope, out _)) return null;
        if (!fields.TryGetValue("elapsedMs", out var elapsed) || elapsed.ValueKind != JsonValueKind.String ||
            !TryCanonicalU64(elapsed.GetString(), out _)) return null;
        if (!fields.TryGetValue("counters", out var counters) || counters.ValueKind != JsonValueKind.Object) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in counters.EnumerateObject())
        {
            if (!BudgetMetrics.Contains(member.Name, StringComparer.Ordinal) || member.Value.ValueKind != JsonValueKind.String ||
                !TryCanonicalU64(member.Value.GetString(), out _) || !values.TryAdd(member.Name, member.Value.GetString()!))
                return null;
        }
        if (values.Count == 0) return null;
        string summary = string.Join(" · ", BudgetMetrics.Where(values.ContainsKey).Take(4).Select(m => $"{m}={values[m]}"));
        return $"计量 · {scope} · elapsed {elapsed.GetString()} ms · {summary}";
    }
}
