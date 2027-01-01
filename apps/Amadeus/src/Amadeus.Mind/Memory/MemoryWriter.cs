using System.Globalization;
using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>换代写事过程中用于崩溃恢复测试的可观测阶段。</summary>
internal enum MemoryWriteStage
{
    AfterDraft,
    AfterThingWritten,
    BeforeGenerationSwitch,
}

/// <summary>解析单条 JSON 行后得到的一件事草稿。</summary>
public sealed record ParsedThingItem(
    string What,
    long? From,
    long? To,
    DateTimeOffset? Due,
    long? Replaces,
    long[] Refs,
    bool Pin);

/// <summary>解析换代模型输出后的结构化结果。</summary>
public sealed record ParsedMemoryDraft(
    bool IsEmpty,
    bool IsExplicitNone,
    IReadOnlyList<ParsedThingItem> Items);

/// <summary>换代写事提交结果。</summary>
public sealed record MemoryWriteOutcome(
    bool Succeeded,
    IReadOnlyList<Thing> WrittenThings,
    IReadOnlyList<string> Notices);

/// <summary>
/// 换代写事引擎：
/// - 收集这一代带序号原话清单与最多 10 件相关旧事，通过 ForkAsync(prompt, "memory-draft") 问她一次；
/// - 逐行解析 JSON：最多 8 件、每件截断 200 字、单行坏跳过、全坏整段存一件、空/失败不换代、{"none":true} 才算无可记；
/// - 校验 replaces/refs/from/to，为 refs 记一次 memory-use(why="ref")，钉住满时按普通存并在新一代开头提醒；
/// - 支持在草稿后、写事途中、换代前任意点崩溃后幂等续写，不重新问模型；
/// - 同时负责启动时人设变更差异检测（写“原来……现在……”一件事）。
/// </summary>
public static class MemoryWriter
{
    public const string DraftEventKind = "memory-draft";

    /// <summary>构造换代写事提示词（带编号原话 + 最多 10 件相关旧事 + MindTuning.MemoryWriteInstruction）。</summary>
    public static string BuildPrompt(
        KernelEventLog log,
        MemoryStore store,
        IReadOnlyCollection<long> surfacedIds,
        DateTimeOffset now,
        MindTuning? tuning = null,
        string? instructionOverride = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(store);
        var cfg = tuning ?? MindTuning.Default;

        var window = log.ReadWindow();
        var transcriptSb = new StringBuilder();
        var plainSb = new StringBuilder();
        foreach (var e in window)
        {
            if (e.Kind == "message" && e.Message is { } msg)
            {
                if (msg.Role is PureAgentRole.System or PureAgentRole.Tool || PromptSectionEngine.IsKernelNote(msg))
                    continue;
                var who = msg.Role == PureAgentRole.User ? "对方" : "你";
                var clean = msg.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (clean.Length == 0) continue;
                transcriptSb.Append('#').Append(e.Sequence).Append(' ').Append(who).Append("：").AppendLine(clean);
                plainSb.AppendLine(clean);
            }
            else if (e.Kind == AmadeusMind.MaterialEventKind && !string.IsNullOrWhiteSpace(e.Detail))
            {
                var clean = e.Detail.Replace('\r', ' ').Replace('\n', ' ').Trim();
                transcriptSb.Append('#').Append(e.Sequence).Append(" [眼前] ").AppendLine(clean);
                plainSb.AppendLine(clean);
            }
        }

        var oldThings = MemorySelector.SelectRelatedOldThings(
            store,
            plainSb.ToString(),
            surfacedIds,
            now,
            cfg.MemoryWriteMaxCandidateOldThings,
            cfg);

        var sb = new StringBuilder();
        var instruction = string.IsNullOrWhiteSpace(instructionOverride)
            ? cfg.MemoryWriteInstruction
            : instructionOverride.Trim();
        sb.AppendLine(instruction);

        if (transcriptSb.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("这一代的原话（带序号）：");
            sb.Append(transcriptSb);
        }

        if (oldThings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("相关的旧事：");
            foreach (var t in oldThings)
            {
                var placeTag = t.Place.Kind == PlaceKind.Private ? "私聊" : $"群「{t.Place.Name}」";
                sb.Append("- #").Append(t.Id).Append("（").Append(placeTag).Append("）").AppendLine(t.What);
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>按规则逐行解析模型返回的草稿文本。</summary>
    public static ParsedMemoryDraft ParseDraft(string? raw, MindTuning? tuning = null)
    {
        var cfg = tuning ?? MindTuning.Default;
        if (string.IsNullOrWhiteSpace(raw))
            return new ParsedMemoryDraft(IsEmpty: true, IsExplicitNone: false, Items: []);

        var trimmedAll = StripOuterCodeFence(raw.Trim());
        if (string.IsNullOrWhiteSpace(trimmedAll))
            return new ParsedMemoryDraft(IsEmpty: true, IsExplicitNone: false, Items: []);

        var lines = trimmedAll
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("```", StringComparison.Ordinal))
            .ToArray();

        if (lines.Length == 0)
            return new ParsedMemoryDraft(IsEmpty: true, IsExplicitNone: false, Items: []);

        var items = new List<ParsedThingItem>();
        var sawExplicitNone = false;

        var maxItems = MindTuning.NormalizeOptionalLimit(cfg.MaxThingsPerGeneration);
        foreach (var line in lines)
        {
            if (TryParseLine(line, cfg.MaxThingLength, out var isNone, out var item))
            {
                if (isNone)
                {
                    sawExplicitNone = true;
                    continue;
                }
                if (item is not null && (maxItems is null || items.Count < maxItems.Value))
                    items.Add(item);
            }
        }

        if (items.Count > 0)
            return new ParsedMemoryDraft(IsEmpty: false, IsExplicitNone: false, Items: items);

        if (sawExplicitNone)
            return new ParsedMemoryDraft(IsEmpty: false, IsExplicitNone: true, Items: []);

        // 全部行都格式损坏：把整段截断到 200 字存成一件普通的事
        var fallback = Truncate(trimmedAll.Replace('\r', ' ').Replace('\n', ' ').Trim(), cfg.MaxThingLength);
        return new ParsedMemoryDraft(
            IsEmpty: false,
            IsExplicitNone: false,
            Items: [new ParsedThingItem(fallback, null, null, null, null, [], false)]);
    }

    /// <summary>
    /// 把已落盘的草稿提交为 memory 事件（支持从崩溃点续写，跳过 draftSeq 之后已写出的前 alreadyWrittenCount 件）。
    /// </summary>
    internal static MemoryWriteOutcome CommitDraft(
        KernelEventLog log,
        MemoryStore store,
        string? rawDraft,
        long genFromSeq,
        long genToSeq,
        ChatPlace defaultPlace,
        Func<long, long, ChatPlace>? resolvePlaceForRange,
        DateTimeOffset now,
        MindTuning? tuning = null,
        int alreadyWrittenCount = 0,
        Action<MemoryWriteStage, int>? onStage = null)
    {
        var cfg = tuning ?? MindTuning.Default;
        var parsed = ParseDraft(rawDraft, cfg);
        if (parsed.IsEmpty)
            return new MemoryWriteOutcome(Succeeded: false, [], []);

        if (parsed.IsExplicitNone)
            return new MemoryWriteOutcome(Succeeded: true, [], []);

        store.SyncFromLog(log);
        var notices = new List<string>();
        var written = new List<Thing>();
        var today = DateOnly.FromDateTime(now.DateTime);
        var safeGenFrom = Math.Max(1, genFromSeq);
        var safeGenTo = Math.Max(safeGenFrom, genToSeq);

        for (var i = 0; i < parsed.Items.Count; i++)
        {
            if (i < alreadyWrittenCount) continue;

            var item = parsed.Items[i];
            var from = item.From is { } f && f >= safeGenFrom && f <= safeGenTo ? f : safeGenFrom;
            var to = item.To is { } t && t >= from && t <= safeGenTo ? t : safeGenTo;
            var place = resolvePlaceForRange?.Invoke(from, to) ?? defaultPlace;

            // 校验 replaces / refs：指向不存在编号或主人钉住的则去掉
            long? validReplaces = null;
            if (item.Replaces is > 0 and var repId &&
                store.GetThing(repId) is { } oldThing &&
                !oldThing.ByOwner)
            {
                validReplaces = repId;
            }

            var validRefs = item.Refs
                .Where(r => r > 0 && store.GetThing(r) is not null)
                .Distinct()
                .Order()
                .ToArray();

            var desiredWeight = item.Pin ? Weight.Pinned : Weight.Normal;
            if (desiredWeight == Weight.Pinned &&
                MindTuning.NormalizeOptionalLimit(cfg.MaxPinnedThings) is { } pinCap &&
                store.GetPinnedThings().Count >= pinCap)
            {
                desiredWeight = Weight.Normal;
                notices.Add($"换代时你想钉住「{item.What}」，但钉住名额已满（{pinCap} 件），已先按普通记下；若要钉住请用 mark 指定 instead 换下一件。");
            }

            var res = store.WriteThing(log, new ThingDraft(
                What: item.What,
                Weight: desiredWeight,
                From: from,
                To: to,
                Place: place,
                Due: item.Due,
                Replaces: validReplaces,
                Refs: validRefs,
                By: "self",
                Timestamp: now));

            if (res.Success && res.Thing is not null)
            {
                written.Add(res.Thing);
                foreach (var refId in validRefs)
                    store.RecordUse(log, refId, today, "ref", now);
                onStage?.Invoke(MemoryWriteStage.AfterThingWritten, i + 1);
            }
        }

        return new MemoryWriteOutcome(Succeeded: true, written, notices);
    }

    /// <summary>通过 ForkAsync 问她一次，把草稿落盘为 memory-draft 事件后逐件提交。</summary>
    internal static async Task<MemoryWriteOutcome> WriteViaForkAsync(
        PureCSharpAgentEngine engine,
        MemoryStore store,
        IReadOnlyCollection<long> surfacedIds,
        long genFromSeq,
        long genToSeq,
        ChatPlace defaultPlace,
        Func<long, long, ChatPlace>? resolvePlaceForRange,
        DateTimeOffset now,
        MindTuning? tuning = null,
        string? instructionOverride = null,
        Action<MemoryWriteStage, int>? onStage = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (engine.Events.Frame is null)
            return new MemoryWriteOutcome(Succeeded: true, [], []);

        var prompt = BuildPrompt(engine.Events, store, surfacedIds, now, tuning, instructionOverride);
        var response = await engine.ForkAsync(prompt, DraftEventKind, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(response.Text))
            return new MemoryWriteOutcome(Succeeded: false, [], []);

        onStage?.Invoke(MemoryWriteStage.AfterDraft, 0);

        return CommitDraft(
            engine.Events,
            store,
            response.Text,
            genFromSeq,
            genToSeq,
            defaultPlace,
            resolvePlaceForRange,
            now,
            tuning,
            alreadyWrittenCount: 0,
            onStage: onStage);
    }

    /// <summary>
    /// 启动时检测当前代里是否有未完成换代的 memory-draft：
    /// 若存在非空草稿且其后尚未出现 generation 切换事件，则跳过已写出的件数补完剩余件数（不重新问模型）。
    /// 返回是否发现并续写了未完成的草稿。
    /// </summary>
    internal static (bool FoundPendingDraft, MemoryWriteOutcome Outcome) TryResumePendingDraft(
        KernelEventLog log,
        MemoryStore store,
        ChatPlace defaultPlace,
        Func<long, long, ChatPlace>? resolvePlaceForRange,
        DateTimeOffset now,
        MindTuning? tuning = null)
    {
        var window = log.ReadWindow();
        var draftIdx = -1;
        for (var i = window.Count - 1; i >= 0; i--)
        {
            if (window[i].Kind == "generation") break;
            if (window[i].Kind == DraftEventKind && !string.IsNullOrWhiteSpace(window[i].Detail))
            {
                draftIdx = i;
                break;
            }
        }

        if (draftIdx < 0)
            return (false, new MemoryWriteOutcome(true, [], []));

        var draftEvent = window[draftIdx];
        var alreadyWritten = 0;
        for (var i = draftIdx + 1; i < window.Count; i++)
        {
            if (window[i].Kind == MemoryStore.MemoryEventKind)
                alreadyWritten++;
        }

        var genFrom = window.Count > 0 ? window[0].Sequence : 1;
        var genTo = draftEvent.Sequence;
        var outcome = CommitDraft(
            log,
            store,
            draftEvent.Detail,
            genFrom,
            genTo,
            defaultPlace,
            resolvePlaceForRange,
            now,
            tuning,
            alreadyWrittenCount: alreadyWritten);
        return (true, outcome);
    }

    /// <summary>比对上次与本次人设正文，输出“原来……现在……”改动说明；未改返回 null。</summary>
    public static string? BuildPersonaChangeSummary(string? previousPersona, string currentPersona, int? maxChars = null)
    {
        if (string.IsNullOrWhiteSpace(previousPersona)) return null;
        var prevNorm = NormalizeLines(previousPersona);
        var currNorm = NormalizeLines(currentPersona);
        if (prevNorm.SequenceEqual(currNorm, StringComparer.Ordinal)) return null;

        var prevSet = prevNorm.ToHashSet(StringComparer.Ordinal);
        var currSet = currNorm.ToHashSet(StringComparer.Ordinal);
        var removed = prevNorm.Where(l => !currSet.Contains(l)).ToArray();
        var added = currNorm.Where(l => !prevSet.Contains(l)).ToArray();

        var sb = new StringBuilder("人设被主人改过：");
        if (removed.Length > 0)
            sb.Append("原来「").Append(string.Join(" / ", removed)).Append("」");
        if (removed.Length > 0 && added.Length > 0)
            sb.Append("，");
        if (added.Length > 0)
            sb.Append("现在「").Append(string.Join(" / ", added)).Append("」");
        if (removed.Length == 0 && added.Length == 0)
            sb.Append("顺序或结构有调整");
        sb.Append('。');
        return Truncate(sb.ToString(), maxChars);
    }

    private static string[] NormalizeLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool TryParseLine(string line, int? maxLen, out bool isNone, out ParsedThingItem? item)
    {
        isNone = false;
        item = null;

        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("none", out var noneEl) && noneEl.ValueKind == JsonValueKind.True)
            {
                isNone = true;
                return true;
            }

            if (!root.TryGetProperty("what", out var whatEl) || whatEl.ValueKind != JsonValueKind.String)
                return false;
            var what = whatEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(what)) return false;
            what = Truncate(what, maxLen);

            var from = TryLong(root, "from");
            var to = TryLong(root, "to");
            var replaces = TryLong(root, "replaces");
            var pin = root.TryGetProperty("pin", out var pinEl) && pinEl.ValueKind == JsonValueKind.True;

            DateTimeOffset? due = null;
            if (root.TryGetProperty("due", out var dueEl) && dueEl.ValueKind == JsonValueKind.String)
            {
                var dueStr = dueEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(dueStr) &&
                    !string.Equals(dueStr, "null", StringComparison.OrdinalIgnoreCase) &&
                    DateTimeOffset.TryParse(dueStr, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsedDue))
                {
                    due = parsedDue;
                }
            }

            var refs = new List<long>();
            if (root.TryGetProperty("refs", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in refsEl.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var rv) && rv > 0)
                        refs.Add(rv);
                }
            }

            item = new ParsedThingItem(what, from, to, due, replaces, refs.ToArray(), pin);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string StripOuterCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        var firstNl = text.IndexOf('\n');
        if (firstNl < 0) return text;
        var inner = text[(firstNl + 1)..];
        var lastFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        return lastFence >= 0 ? inner[..lastFence].Trim() : inner.Trim();
    }

    private static string Truncate(string text, int? maxLen) =>
        maxLen is > 0 and var cap && text.Length > cap ? text[..cap] : text;

    private static long? TryLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : null;
}
