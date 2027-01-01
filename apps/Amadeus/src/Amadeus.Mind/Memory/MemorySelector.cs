using System.Globalization;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>一次浮现或检索命中的“事”。</summary>
public sealed record ScoredThing(
    Thing Thing,
    double Score,
    double Relevance,
    string? BestToken,
    IReadOnlyList<string> MatchedTokens,
    bool BeforePersonaChange = false)
{
    /// <summary>浮现文案：想起：3 个月前，……（#203，私聊[，改人设之前]）</summary>
    public string FormatAsSurfacing(DateTimeOffset now)
    {
        var age = MemorySelector.FormatRelativeAge(Thing.At, now);
        var placeTag = Thing.Place.Kind == PlaceKind.Private
            ? "私聊"
            : $"群「{Thing.Place.Name}」";
        var suffix = BeforePersonaChange
            ? $"#{Thing.Id}，{placeTag}，改人设之前"
            : $"#{Thing.Id}，{placeTag}";
        return $"想起：{age}，{Thing.What}（{suffix}）";
    }
}

/// <summary>分层检索（level 1 / 2）结果与下一层提示。</summary>
public sealed record ThingSearchResult(
    int Level,
    IReadOnlyList<ScoredThing> Items,
    int DeeperThingCount,
    bool HasDeeperRawEntries);

/// <summary>
/// 记忆浮现、分层检索与自动“用上了”判定器：
/// - 浮现：每次有人说话最多浮现 1 件分 >= 3 的事；跳过钉住/眼前已有/本代已浮现/过时/放下，群聊中跳过私聊来的事；
/// - 逐层回想：level 1（普通+钉住，分 >= 0，最多 5 件）→ level 2（含久远/放下/过时，最多 10 件）→ level 3（原话 ±2 行）；
/// - 自动用上判定：浮现或被搜到的事，若她这一轮输出含该事的罕见词（m >= 4）且不在对方刚说的话里，记录 memory-use。
/// </summary>
public static class MemorySelector
{
    public static ScoredThing? SurfaceBest(
        MemoryStore store,
        string utterance,
        ChatPlace currentPlace,
        DateTimeOffset now,
        IReadOnlySet<long>? excludeIds = null,
        MindTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(currentPlace);
        if (string.IsNullOrWhiteSpace(utterance)) return null;

        var cfg = tuning ?? MindTuning.Default;
        var queryTokens = BigramTokenizer.TokenizeForMemory(utterance);
        if (queryTokens.Count == 0) return null;

        var candidates = store.QueryThingCandidates(queryTokens);
        if (candidates.Things.Count == 0) return null;

        var personaChangeSeq = store.LastPersonaChangeSequence;
        ScoredThing? best = null;

        foreach (var thing in candidates.Things)
        {
            if (thing.Weight is Weight.Pinned or Weight.LetGo) continue;
            if (thing.ReplacedBy is not null) continue;
            if (excludeIds is not null && excludeIds.Contains(thing.Id)) continue;
            if (currentPlace.Kind == PlaceKind.Group && thing.Place.Kind == PlaceKind.Private) continue;

            if (!candidates.MatchedTokensByThing.TryGetValue(thing.Id, out var matched) || matched.Count == 0)
                continue;

            candidates.UsesByThing.TryGetValue(thing.Id, out var uses);
            var scored = MemoryScore.Score(thing, uses, now, candidates.TotalThings, matched, candidates.TokenDf, cfg);
            if (scored is null || scored.Value.Score < cfg.SurfacingThreshold) continue;

            if (best is null ||
                scored.Value.Score > best.Score ||
                (Math.Abs(scored.Value.Score - best.Score) < 1e-9 && thing.Id > best.Thing.Id))
            {
                best = new ScoredThing(
                    thing,
                    scored.Value.Score,
                    scored.Value.Relevance,
                    scored.Value.BestToken,
                    matched,
                    BeforePersonaChange: personaChangeSeq is { } pc && thing.Id < pc);
            }
        }

        return best;
    }

    public static ThingSearchResult SearchThings(
        MemoryStore store,
        string query,
        int level,
        DateTimeOffset now,
        MindTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var cfg = tuning ?? MindTuning.Default;
        var clampedLevel = Math.Clamp(level, 1, 2);

        var queryTokens = BigramTokenizer.TokenizeForMemory(query);
        if (queryTokens.Count == 0)
        {
            var rawExists = !string.IsNullOrWhiteSpace(query) &&
                            store.SearchEntries(new MemorySearchQuery(Text: query, Limit: 1)).Count > 0;
            return new ThingSearchResult(clampedLevel, [], 0, rawExists);
        }

        var candidates = store.QueryThingCandidates(queryTokens);
        var personaChangeSeq = store.LastPersonaChangeSequence;
        var level1All = new List<ScoredThing>();
        var level2All = new List<ScoredThing>();

        foreach (var thing in candidates.Things)
        {
            if (!candidates.MatchedTokensByThing.TryGetValue(thing.Id, out var matched) || matched.Count == 0)
                continue;

            candidates.UsesByThing.TryGetValue(thing.Id, out var uses);
            var scored = MemoryScore.Score(thing, uses, now, candidates.TotalThings, matched, candidates.TokenDf, cfg);
            if (scored is null) continue;

            var item = new ScoredThing(
                thing,
                scored.Value.Score,
                scored.Value.Relevance,
                scored.Value.BestToken,
                matched,
                BeforePersonaChange: personaChangeSeq is { } pc && thing.Id < pc);

            level2All.Add(item);
            if (thing.Weight is Weight.Normal or Weight.Pinned &&
                thing.ReplacedBy is null &&
                item.Score >= 0.0)
            {
                level1All.Add(item);
            }
        }

        level1All.Sort(CompareScoredDescending);
        level2All.Sort(CompareScoredDescending);

        var hasRaw = store.SearchEntries(new MemorySearchQuery(Text: query, Limit: 1)).Count > 0;

        if (clampedLevel == 1)
        {
            var shown = level1All.Take(Math.Max(1, cfg.RememberLevel1Limit)).ToArray();
            var shownIds = shown.Select(s => s.Thing.Id).ToHashSet();
            var deeperCount = level2All.Count(s => !shownIds.Contains(s.Thing.Id));
            return new ThingSearchResult(1, shown, deeperCount, hasRaw);
        }
        else
        {
            var shown = level2All.Take(Math.Max(1, cfg.RememberLevel2Limit)).ToArray();
            return new ThingSearchResult(2, shown, 0, hasRaw);
        }
    }

    /// <summary>换代写事时，挑出和这一代最相关的最多 maxCount 件旧事（默认 10 件），并合并本代浮现过的。</summary>
    public static IReadOnlyList<Thing> SelectRelatedOldThings(
        MemoryStore store,
        string generationTranscript,
        IReadOnlyCollection<long> surfacedIds,
        DateTimeOffset now,
        int? maxCount = 10,
        MindTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var cfg = tuning ?? MindTuning.Default;
        var cap = MindTuning.NormalizeOptionalLimit(maxCount);
        var picked = new Dictionary<long, Thing>();

        foreach (var id in surfacedIds)
        {
            if (store.GetThing(id) is { ReplacedBy: null } t)
                picked[id] = t;
        }

        var queryTokens = BigramTokenizer.TokenizeForMemory(generationTranscript);
        if (queryTokens.Count > 0 && (cap is null || picked.Count < cap.Value))
        {
            var candidates = store.QueryThingCandidates(queryTokens);
            var scoredList = new List<ScoredThing>();
            foreach (var thing in candidates.Things)
            {
                if (thing.ReplacedBy is not null || thing.Weight == Weight.LetGo) continue;
                if (picked.ContainsKey(thing.Id)) continue;
                if (!candidates.MatchedTokensByThing.TryGetValue(thing.Id, out var matched) || matched.Count == 0)
                    continue;
                candidates.UsesByThing.TryGetValue(thing.Id, out var uses);
                var s = MemoryScore.Score(thing, uses, now, candidates.TotalThings, matched, candidates.TokenDf, cfg);
                if (s is not null)
                    scoredList.Add(new ScoredThing(thing, s.Value.Score, s.Value.Relevance, s.Value.BestToken, matched));
            }
            scoredList.Sort(CompareScoredDescending);
            foreach (var item in scoredList)
            {
                if (cap is not null && picked.Count >= cap.Value) break;
                picked[item.Thing.Id] = item.Thing;
            }
        }

        return picked.Values.OrderBy(t => t.Id).ToArray();
    }

    /// <summary>
    /// 自动判断某批浮现/被搜到的事是否“用上了”：
    /// 她这一轮的输出里出现了该事的某个罕见词（m >= 4），且这个词不在对方刚说的话里。
    /// 返回本次实际新记下 memory-use 的事编号列表。
    /// </summary>
    public static IReadOnlyList<long> DetectAndRecordUsedThings(
        MemoryStore store,
        KernelEventLog log,
        IEnumerable<long> candidateThingIds,
        string? incomingUtterance,
        string? herOutput,
        DateTimeOffset now,
        MindTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(herOutput)) return [];

        var cfg = tuning ?? MindTuning.Default;
        var outputTokens = BigramTokenizer.TokenizeForMemory(herOutput);
        if (outputTokens.Count == 0) return [];

        var incomingTokens = BigramTokenizer.TokenizeForMemory(incomingUtterance);
        var day = DateOnly.FromDateTime(now.DateTime);
        var recorded = new List<long>();

        foreach (var id in candidateThingIds.Distinct())
        {
            var (totalThings, tokenDf) = store.GetThingTokenDocumentFrequencies(id);
            if (totalThings <= 0 || tokenDf.Count == 0) continue;

            var usedRareToken = false;
            foreach (var (token, df) in tokenDf)
            {
                if (!outputTokens.Contains(token)) continue;
                if (incomingTokens.Contains(token)) continue;
                var m = MemoryScore.TokenRelevance(totalThings, df, cfg.RelevanceScale);
                if (m >= cfg.UsedRareTokenThreshold)
                {
                    usedRareToken = true;
                    break;
                }
            }

            if (usedRareToken && store.RecordUse(log, id, day, "said", now))
                recorded.Add(id);
        }

        return recorded;
    }

    public static string FormatRelativeAge(DateTimeOffset at, DateTimeOffset now)
    {
        var elapsed = now - at;
        if (elapsed.TotalMinutes < 60) return "刚才";
        if (elapsed.TotalHours < 24) return $"{Math.Max(1, (int)Math.Round(elapsed.TotalHours))} 小时前";
        var days = elapsed.TotalDays;
        if (days < 30) return $"{Math.Max(1, (int)Math.Round(days))} 天前";
        if (days < 365) return $"{Math.Max(1, (int)Math.Round(days / 30.0))} 个月前";
        return $"{Math.Max(1, (int)Math.Round(days / 365.0))} 年前";
    }

    private static int CompareScoredDescending(ScoredThing a, ScoredThing b)
    {
        var cmp = b.Score.CompareTo(a.Score);
        return cmp != 0 ? cmp : b.Thing.Id.CompareTo(a.Thing.Id);
    }
}
