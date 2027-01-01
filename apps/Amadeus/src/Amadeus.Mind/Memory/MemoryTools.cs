using System.Globalization;
using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 新记忆系统的两个工具：
/// 1. remember(query, level=1..3) 或 remember(around=序号) — 逐层回想并取代独立 recall；
/// 2. mark(id|what, op, due?, instead?) — 当场记下、钉住、放下、办完、改时间。
/// </summary>
public static class MemoryTools
{
    public const string RememberToolName = "remember";
    public const string MarkToolName = "mark";

    public static PureToolDefinition RememberToolDefinition { get; } = BuildRememberToolDefinition(MindTuning.Default);

    public static PureToolDefinition MarkToolDefinition { get; } = BuildMarkToolDefinition(MindTuning.Default);

    public static PureToolDefinition BuildRememberToolDefinition(MindTuning tuning) => new(
        RememberToolName,
        $"翻旧事或展开某处原话。传 query 时按层搜（level 1：普通和钉住的，最多 {Math.Max(1, tuning.RememberLevel1Limit)} 件；level 2：含久远、放下、过时的，最多 {Math.Max(1, tuning.RememberLevel2Limit)} 件；level 3：搜原话，带前后各两句）；传 around（事件序号）时展开那一处前后原话。",
        """{"type":"object","properties":{"query":{"type":"string","description":"要回想的关键词或话题"},"level":{"type":"integer","minimum":1,"maximum":3,"description":"搜索深度（1–3，默认 1）"},"around":{"type":"integer","description":"事件序号：展开该序号前后的原话（取代独立 recall）"}}}""");

    public static PureToolDefinition BuildMarkToolDefinition(MindTuning tuning)
    {
        var pinText = MindTuning.NormalizeOptionalLimit(tuning.MaxPinnedThings) is { } cap
            ? $"钉住上限 {cap} 件，满时用 instead 指定换下哪一件。"
            : "钉住不设数量上限。";
        return new(
            MarkToolName,
            $"当场记下一件事或修改已有事的状态（钉住、放下、恢复普通、办完、改时间）。{pinText}",
            """{"type":"object","properties":{"id":{"type":"integer","description":"已有事的编号（修改已有事时填）"},"what":{"type":"string","description":"新写下一件事的内容（当场记下时填）"},"op":{"type":"string","enum":["note","pin","let_go","normal","done","due"],"description":"操作：note（普通记下）、pin（钉住）、let_go（放下）、normal（恢复普通）、done（办完清空到期）、due（设置到期时间）"},"due":{"type":["string","null"],"description":"可选：到期时间（ISO-8601）"},"instead":{"type":"integer","description":"可选：钉住名额满时，指定换下哪一件的编号"}},"required":["op"]}""");
    }

    public static Capability CreateRememberCapability(
        MemoryStore store,
        KernelEventLog log,
        IMindClock clock,
        MindTuning? tuning = null,
        Action<IReadOnlyList<long>>? onThingsSurfacedOrSearched = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(clock);
        var cfg = tuning ?? MindTuning.Default;

        return new Capability(
            CapabilityDescriptor.Meta(BuildRememberToolDefinition(cfg), ToolEffect.Read) with { MaxResultChars = 32 * 1024 },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数必须是 JSON 对象。"));

                store.SyncFromLog(log);

                if (TryLong(args, "around") is > 0 and var aroundSeq)
                {
                    var text = FormatAround(log, aroundSeq, radius: Math.Max(1, cfg.RememberAroundRadius));
                    return Task.FromResult(new PureToolResult(call.Id, true, text));
                }

                var query = TryString(args, "query");
                if (string.IsNullOrWhiteSpace(query))
                    return Task.FromResult(new PureToolResult(call.Id, false, "请提供 query（搜索词）或 around（事件序号）。"));

                var level = TryInt(args, "level") is { } l ? Math.Clamp(l, 1, 3) : 1;
                var now = clock.Now;

                if (level == 3)
                {
                    var rawResult = FormatLevel3(store, log, query.Trim(), Math.Max(1, cfg.RememberLevel3Limit));
                    return Task.FromResult(new PureToolResult(call.Id, true, rawResult));
                }

                var found = MemorySelector.SearchThings(store, query.Trim(), level, now, cfg);
                if (found.Items.Count > 0)
                    onThingsSurfacedOrSearched?.Invoke(found.Items.Select(x => x.Thing.Id).ToArray());

                return Task.FromResult(new PureToolResult(call.Id, true, FormatThingSearchResult(found, now)));
            });
    }

    public static Capability CreateMarkCapability(
        MemoryStore store,
        KernelEventLog log,
        IMindClock clock,
        Func<ChatPlace> currentPlaceProvider,
        MindTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(currentPlaceProvider);
        var cfg = tuning ?? MindTuning.Default;

        return new Capability(
            new CapabilityDescriptor(BuildMarkToolDefinition(cfg), ToolEffect.Session),
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数必须是 JSON 对象。"));

                var op = TryString(args, "op")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(op))
                    return Task.FromResult(new PureToolResult(call.Id, false, "缺少必需参数 op。"));

                var id = TryLong(args, "id");
                var what = TryString(args, "what")?.Trim();
                var instead = TryLong(args, "instead");
                var dueRaw = TryString(args, "due");
                DateTimeOffset? due = null;
                if (!string.IsNullOrWhiteSpace(dueRaw))
                {
                    if (!DateTimeOffset.TryParse(dueRaw.Trim(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsedDue))
                    {
                        return Task.FromResult(new PureToolResult(call.Id, false, $"到期时间格式无效：{dueRaw}"));
                    }
                    due = parsedDue;
                }

                if (id is > 0 and var targetId)
                {
                    if (op == "note")
                        return Task.FromResult(new PureToolResult(call.Id, false, "对已有编号修改状态请用 pin / let_go / normal / done / due。"));

                    var res = store.MarkThing(log, targetId, op, due, by: "self", insteadOfPinId: instead, timestamp: clock.Now);
                    return Task.FromResult(new PureToolResult(call.Id, res.Success, res.Message));
                }

                if (string.IsNullOrWhiteSpace(what))
                    return Task.FromResult(new PureToolResult(call.Id, false, "需要提供已有事的 id，或提供新事的 what。"));

                var weight = op switch
                {
                    "pin" => Weight.Pinned,
                    "let_go" => Weight.LetGo,
                    "note" or "normal" or "due" => Weight.Normal,
                    _ => Weight.Normal,
                };
                if (op == "due" && due is null)
                    return Task.FromResult(new PureToolResult(call.Id, false, "设置到期时间需要提供 due 参数。"));

                var currentSeq = Math.Max(1, log.Count);
                var created = store.WriteThing(log, new ThingDraft(
                    What: what,
                    Weight: weight,
                    From: currentSeq,
                    To: currentSeq,
                    Place: currentPlaceProvider(),
                    Due: due,
                    By: "self",
                    InsteadOfPinId: instead,
                    Timestamp: clock.Now));
                return Task.FromResult(new PureToolResult(call.Id, created.Success, created.Message));
            });
    }

    public static string FormatAround(KernelEventLog log, long centerSequence, int radius = 10)
    {
        var total = log.Count;
        if (total == 0) return "当前尚无原话记录。";
        var from = Math.Max(1, centerSequence - radius);
        var to = Math.Min(total, centerSequence + radius);
        if (from > total) return $"序号 #{centerSequence} 超出当前日志范围（1..{total}）。";

        var slice = log.ReadRange(from, to);
        var sb = new StringBuilder();
        sb.AppendLine($"展开 #{centerSequence} 前后原话（#{from}..#{to}）：");
        var written = 0;
        foreach (var e in slice)
        {
            if (e.Kind == "message" && e.Message is { } msg)
            {
                if (msg.Role is PureAgentRole.System or PureAgentRole.Tool || PromptSectionEngine.IsKernelNote(msg))
                    continue;
                var ts = e.Timestamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;
                sb.Append("- #").Append(e.Sequence).Append(' ');
                if (ts.Length > 0) sb.Append('[').Append(ts).Append("] ");
                sb.Append(msg.Role == PureAgentRole.User ? "对方" : "你").Append("：")
                    .AppendLine(msg.Content.Replace('\r', ' ').Replace('\n', ' ').Trim());
                written++;
            }
            else if (e.Kind == MemoryStore.MemoryEventKind && !string.IsNullOrWhiteSpace(e.Detail))
            {
                sb.Append("- #").Append(e.Sequence).Append(" [记忆] ").AppendLine(e.Detail.Trim());
                written++;
            }
        }
        return written == 0 ? $"#{from}..#{to} 区间内没有可读的对话原话。" : sb.ToString().TrimEnd();
    }

    private static string FormatThingSearchResult(ThingSearchResult result, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        if (result.Items.Count == 0)
        {
            sb.AppendLine($"第 {result.Level} 层没有找到相关的事。");
        }
        else
        {
            sb.AppendLine($"第 {result.Level} 层找到 {result.Items.Count} 件事：");
            foreach (var item in result.Items)
            {
                var t = item.Thing;
                var age = MemorySelector.FormatRelativeAge(t.At, now);
                var tags = new List<string> { $"#{t.Id}", age };
                if (t.Place.Kind == PlaceKind.Private) tags.Add("私聊");
                else tags.Add($"群「{t.Place.Name}」");
                if (t.Weight == Weight.Pinned) tags.Add("已钉住");
                if (t.Weight == Weight.LetGo) tags.Add("已放下");
                if (t.ReplacedBy is { } rep) tags.Add($"已被 #{rep} 取代");
                if (item.BeforePersonaChange) tags.Add("改人设之前");
                if (t.From > 0) tags.Add($"原话 #{t.From}..#{t.To}");

                sb.Append("- ").Append(t.What)
                    .Append("（").Append(string.Join("，", tags)).AppendLine("）");
            }
        }

        if (result.Level == 1)
        {
            if (result.DeeperThingCount > 0)
                sb.Append($"好像还有 {result.DeeperThingCount} 件更久或放下的事，可用 remember(query, level=2) 继续找。");
            else if (result.HasDeeperRawEntries)
                sb.Append("更早的原话里还有相关记录，可用 remember(query, level=3) 搜原话。");
            else
                sb.Append("没有更深的相关记录了。");
        }
        else
        {
            sb.Append(result.HasDeeperRawEntries
                ? "原话记录里还有匹配内容，可用 remember(query, level=3) 查原话。"
                : "没有更深的原话记录了。");
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatLevel3(MemoryStore store, KernelEventLog log, string query, int limit = 5)
    {
        var hits = store.SearchEntries(new MemorySearchQuery(Text: query, Limit: Math.Max(1, limit)));
        if (hits.Count == 0)
            return "第 3 层原话里没有找到相关记录。";

        var total = log.Count;
        var sb = new StringBuilder();
        sb.AppendLine($"第 3 层原话找到 {hits.Count} 处（每处附前后各两句）：");
        foreach (var hit in hits)
        {
            var ts = hit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            sb.AppendLine($"### 命中 #{hit.Sequence} [{ts} · {hit.Speaker}]");
            var from = Math.Max(1, hit.Sequence - 4);
            var to = Math.Min(total, hit.Sequence + 4);
            var contextEvents = log.ReadRange(from, to)
                .Where(e => e.Kind == "message" && e.Message is { } m && m.Role is PureAgentRole.User or PureAgentRole.Assistant && !PromptSectionEngine.IsKernelNote(m))
                .ToList();
            var idx = contextEvents.FindIndex(e => e.Sequence == hit.Sequence);
            if (idx >= 0)
            {
                var start = Math.Max(0, idx - 2);
                var end = Math.Min(contextEvents.Count - 1, idx + 2);
                for (var i = start; i <= end; i++)
                {
                    var ce = contextEvents[i];
                    var mark = ce.Sequence == hit.Sequence ? ">>" : "  ";
                    var who = ce.Message!.Role == PureAgentRole.User ? "对方" : "你";
                    sb.Append(mark).Append(" #").Append(ce.Sequence).Append(' ').Append(who).Append("：")
                        .AppendLine(ce.Message.Content.Replace('\r', ' ').Replace('\n', ' ').Trim());
                }
            }
            else
            {
                sb.Append(">> #").Append(hit.Sequence).Append(' ').Append(hit.Speaker).Append("：")
                    .AppendLine(hit.Content.Replace('\r', ' ').Replace('\n', ' ').Trim());
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static int? TryInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out var v) ? v : null;

    private static long? TryLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out var v) ? v : null;
}
