namespace Amadeus.Mind;

/// <summary>
/// 记忆激活度纯函数（ACT-R 基础激活 + 权重 + 最高罕见度共同词相关度），不依赖数据库或时钟。
/// 公式：A = ln(sum_j t_j^(-0.5)) + w + m，m = S * max_k (ln((N+1)/(df_k+0.5)) / ln(N+1))。
/// </summary>
public static class MemoryScore
{
    public const double MinAgeDays = 1.0 / 24.0;

    /// <summary>计算第一项基础激活：ln(sum_j max(t_j, 1/24)^(-0.5))。</summary>
    public static double BaseLevelActivation(ReadOnlySpan<double> agesInDays)
    {
        if (agesInDays.IsEmpty)
            return Math.Log(Math.Pow(MinAgeDays, -0.5));

        var sum = 0.0;
        for (var i = 0; i < agesInDays.Length; i++)
        {
            var t = agesInDays[i] < MinAgeDays ? MinAgeDays : agesInDays[i];
            sum += 1.0 / Math.Sqrt(t);
        }
        return Math.Log(sum);
    }

    /// <summary>从写下时间与额外用上日期推导每次使用距今的天数列表（写下那天算第一次，最小取 1/24）。</summary>
    public static double[] ComputeAgesInDays(
        DateTimeOffset createdAt,
        IReadOnlyList<DateOnly>? useDays,
        DateTimeOffset now)
    {
        var createdLocal = createdAt.ToOffset(now.Offset);
        var createdDay = DateOnly.FromDateTime(createdLocal.DateTime);
        var nowDay = DateOnly.FromDateTime(now.DateTime);

        var createdAge = Math.Max(MinAgeDays, (now - createdAt).TotalDays);
        if (useDays is null || useDays.Count == 0)
            return [createdAge];

        var ages = new List<double>(useDays.Count + 1) { createdAge };
        var seenDays = new HashSet<DateOnly> { createdDay };
        foreach (var day in useDays)
        {
            if (!seenDays.Add(day)) continue;
            var diffDays = nowDay.DayNumber - day.DayNumber;
            ages.Add(diffDays <= 0 ? MinAgeDays : Math.Max(MinAgeDays, diffDays));
        }
        return ages.ToArray();
    }

    /// <summary>权重项 w：普通/钉住为 0，放下为 -3（由 MindTuning 控制）。</summary>
    public static double WeightBonus(Weight weight, MindTuning? tuning = null) =>
        weight == Weight.LetGo ? (tuning ?? MindTuning.Default).LetGoWeight : 0.0;

    /// <summary>单个共同词的相关度贡献 m_k = S * ln((N+1)/(df_k+0.5)) / ln(N+1)。</summary>
    public static double TokenRelevance(int totalThings, int documentFrequency, double relevanceScale = 8.0)
    {
        if (totalThings <= 0 || documentFrequency <= 0) return 0.0;
        var denom = Math.Log(totalThings + 1.0);
        if (denom <= 0.0) return 0.0;
        var numer = Math.Log((totalThings + 1.0) / (documentFrequency + 0.5));
        if (numer <= 0.0) return 0.0;
        return relevanceScale * (numer / denom);
    }

    /// <summary>计算多词中的最大相关度 m 与最罕见词。</summary>
    public static (double Relevance, string? BestToken) MaxRelevance(
        int totalThings,
        IReadOnlyList<string> matchedTokens,
        IReadOnlyDictionary<string, int> tokenDf,
        double relevanceScale = 8.0)
    {
        if (totalThings <= 0 || matchedTokens.Count == 0)
            return (0.0, null);

        var best = 0.0;
        string? bestToken = null;
        for (var i = 0; i < matchedTokens.Count; i++)
        {
            var token = matchedTokens[i];
            if (!tokenDf.TryGetValue(token, out var df) || df <= 0) continue;
            var r = TokenRelevance(totalThings, df, relevanceScale);
            if (r > best)
            {
                best = r;
                bestToken = token;
            }
        }
        return (best, bestToken);
    }

    /// <summary>计算一件事的综合激活分 A = B + w + m；无共同词时返回 null（不参加打分）。</summary>
    public static (double Score, double Relevance, string? BestToken)? Score(
        Thing thing,
        IReadOnlyList<DateOnly>? useDays,
        DateTimeOffset now,
        int totalThings,
        IReadOnlyList<string> matchedTokens,
        IReadOnlyDictionary<string, int> tokenDf,
        MindTuning? tuning = null)
    {
        if (matchedTokens.Count == 0 || totalThings <= 0)
            return null;

        var cfg = tuning ?? MindTuning.Default;
        var (relevance, bestToken) = MaxRelevance(totalThings, matchedTokens, tokenDf, cfg.RelevanceScale);
        if (bestToken is null) return null;

        var ages = ComputeAgesInDays(thing.At, useDays, now);
        var baseActivation = BaseLevelActivation(ages);
        var weight = WeightBonus(thing.Weight, cfg);
        return (baseActivation + weight + relevance, relevance, bestToken);
    }
}
