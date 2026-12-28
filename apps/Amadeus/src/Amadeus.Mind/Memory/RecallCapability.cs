using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 纯基于 Fumo.Kernel 事件日志的 recall 能力，配合 remember 搜到的事件序号展开前后文原文。
/// </summary>
public static class RecallCapability
{
    public const string ToolName = CapabilityNames.Recall;

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "按事件序号区间（from..to）或最近条数（last）展开事件日志的前后文原文。",
        """{"type":"object","properties":{"from":{"type":"integer","description":"起始事件序号（1 起）"},"to":{"type":"integer","description":"结束事件序号（含）"},"last":{"type":"integer","description":"最近事件条数（省略 from/to 时使用，默认 20）"},"kind":{"type":["string","array"],"items":{"type":"string"},"description":"按事件类型筛选（如 message/note/handover/solitude）"},"offset":{"type":"integer","description":"起始字符偏移，默认 0"},"limit":{"type":"integer","description":"单页字符数（1–32000，默认 16000）"}}}""");

    public static Capability For(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        return new Capability(
            CapabilityDescriptor.Meta(ToolDefinition, ToolEffect.Read) with { MaxResultChars = 48 * 1024 },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));

                var total = log.Count;
                if (total == 0)
                    return Task.FromResult(new PureToolResult(call.Id, false, "当前尚无事件记录。"));

                var from = TryPositiveInt(args, "from");
                var to = TryPositiveInt(args, "to");
                var last = TryPositiveInt(args, "last") ?? 20;
                var offset = Math.Max(0, TryInt(args, "offset") ?? 0);
                var limit = Math.Clamp(TryInt(args, "limit") ?? 16_000, 1, 32_000);
                var kinds = TryKinds(args);

                var (first, end) = (from, to) switch
                {
                    ({ } f, { } t) => (f, t),
                    ({ } f, null) => (f, Math.Min(total, f + last - 1)),
                    (null, { } t) => (Math.Max(1, t - last + 1), t),
                    (null, null) => (Math.Max(1, total - last + 1), total),
                };

                if (first < 1 || end < first || end > total)
                    return Task.FromResult(new PureToolResult(call.Id, false, $"事件范围 {first}..{end} 无效（可用范围 1..{total}）。"));

                var slice = log.ReadFull(first - 1).Take(end - first + 1).ToArray();
                if (kinds is { Count: > 0 })
                    slice = slice.Where(e => kinds.Contains(e.Kind)).ToArray();

                var sb = new StringBuilder();
                foreach (var e in slice)
                {
                    var ts = e.Timestamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
                    sb.Append('#').Append(e.Sequence).Append(" [Gen ").Append(e.Generation).Append("] ");
                    if (ts.Length > 0) sb.Append(ts).Append(' ');
                    sb.Append(e.Kind);
                    if (e.Message is { } msg)
                    {
                        sb.Append(' ').Append(msg.Role);
                        if (msg.Interrupted) sb.Append("(interrupted)");
                        sb.Append(": ").AppendLine(msg.Content);
                    }
                    else if (!string.IsNullOrWhiteSpace(e.Detail))
                    {
                        sb.Append(": ").AppendLine(e.Detail);
                    }
                    else
                    {
                        sb.AppendLine();
                    }
                }

                var full = sb.ToString();
                if (offset >= full.Length)
                    return Task.FromResult(new PureToolResult(call.Id, true, $"（区间 #{first}..#{end} 无更多内容）"));
                var page = full.Substring(offset, Math.Min(limit, full.Length - offset));
                if (offset + page.Length < full.Length)
                    page += $"\n...（已截断，剩余 {full.Length - offset - page.Length} 字符，可传 offset={offset + page.Length} 继续）";
                return Task.FromResult(new PureToolResult(call.Id, true, page));
            });
    }

    private static int? TryInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out var v)
            ? v : null;

    private static int? TryPositiveInt(JsonElement obj, string name) =>
        TryInt(obj, name) is > 0 and var v ? v : null;

    private static HashSet<string>? TryKinds(JsonElement obj)
    {
        if (!obj.TryGetProperty("kind", out var elem)) return null;
        if (elem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(elem.GetString()))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase) { elem.GetString()!.Trim() };
        if (elem.ValueKind == JsonValueKind.Array)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in elem.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    set.Add(item.GetString()!.Trim());
            }
            return set.Count > 0 ? set : null;
        }
        return null;
    }
}
