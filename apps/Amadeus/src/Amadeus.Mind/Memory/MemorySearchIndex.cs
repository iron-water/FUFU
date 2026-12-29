using System.Globalization;
using System.Text;
using System.Text.Json;
using Fumo.Kernel;
using Microsoft.Data.Sqlite;

namespace Amadeus.Mind;

public sealed record MemorySearchQuery(
    string? Text = null,
    DateTimeOffset? FromTime = null,
    DateTimeOffset? ToTime = null,
    string? Speaker = null,
    string? Kind = null,
    long? MaxSequence = null,
    int Limit = 5,
    double MinScore = 0.0,
    double MinTopTokenRarity = 0.0);

public sealed record MemorySearchHit(
    long Sequence,
    long Generation,
    string Kind,
    string Role,
    string Speaker,
    DateTimeOffset Timestamp,
    string Content,
    string Spoken,
    double Score,
    IReadOnlyList<string> MatchedTokens)
{
    public string FormatAsSurfacing(int maxExcerptChars = 80)
    {
        var raw = !string.IsNullOrWhiteSpace(Spoken) ? Spoken : Content;
        var date = Timestamp.ToLocalTime().ToString("M月d日", CultureInfo.InvariantCulture);
        return $"想起：{date} {Who}“{Excerpt(raw, maxExcerptChars)}”（#{Sequence}）";
    }

    /// <summary>是谁的话。没说出口的那部分只能算她想过。</summary>
    internal string Who => Kind != "message" ? "记过" : Role != "assistant" ? $"{Speaker}说过" : string.IsNullOrWhiteSpace(Spoken) ? "你想过" : "你说过";

    // 长文本从最罕见的命中词附近截取，不总是截开头。
    private string Excerpt(string raw, int max)
    {
        var single = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (single.Length <= max) return single;
        var hit = MatchedTokens.Select(t => single.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).First();
        var start = Math.Clamp(hit - max / 4, 0, single.Length - max);
        return (start > 0 ? "…" : "") + single.Substring(start, max) + (start + max < single.Length ? "…" : "");
    }
}

/// <summary>
/// 基于 SQLite 的双字分词 + 罕见度（IDF²）记忆搜索索引：
/// - 只是可丢弃派生物，删掉数据库文件后可随时从 FUMO 事件日志全量重建；
/// - 得分按罕见度计，并按篇幅折算（BM25），长文不会因为什么词都沾一点而总排第一；
/// - 支撑「浮现」（按词有多罕见找最相关的一条往事）与「回想」（remember 工具 + recall 展开前后文）。
/// </summary>
public sealed class MemorySearchIndex : IDisposable
{
    public const string RememberToolName = "remember";
    private const string SchemaVersion = "2";
    private const string MaterialKind = AmadeusMind.MaterialEventKind;

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private readonly string _primaryHumanName;
    private readonly string _selfName;
    private readonly Dictionary<string, KernelInbound> _inbound = new(StringComparer.Ordinal);
    private long _entryCount;
    private long _totalLength;
    private bool _primed;
    private bool _disposed;

    public string? DatabasePath { get; }

    public MemorySearchIndex(
        string? databasePath = null,
        string primaryHumanName = "他",
        string selfName = "Amadeus")
    {
        _primaryHumanName = string.IsNullOrWhiteSpace(primaryHumanName) ? "他" : primaryHumanName.Trim();
        _selfName = string.IsNullOrWhiteSpace(selfName) ? "Amadeus" : selfName.Trim();

        if (!string.IsNullOrWhiteSpace(databasePath))
        {
            var full = Path.GetFullPath(databasePath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DatabasePath = full;
            _connection = new SqliteConnection($"Data Source={full};Pooling=False");
        }
        else
        {
            _connection = new SqliteConnection("Data Source=:memory:");
        }

        _connection.Open();
        InitializeSchema();
    }

    public long IndexedSequence
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return ReadLastSequenceLocked();
            }
        }
    }

    public long EntryCount
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM entries";
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>增量同步 FUMO 事件日志的新事件；若索引为空（如删库后重启），自动全量重建。</summary>
    public int SyncFromLog(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (_gate)
        {
            ThrowIfDisposed();
            var lastSeq = ReadLastSequenceLocked();
            if (lastSeq > log.Count)
                return RebuildFromLogLocked(log);

            // 来信只在进程启动时补一次：当前代，加上换代时还没处理的。之后随新事件增量记下。
            if (!_primed)
            {
                foreach (var entry in log.ReadWindow())
                {
                    TrackInbound(entry);
                    foreach (var open in entry.Carry?.Open ?? []) TrackInbound(open);
                }
                _primed = true;
            }
            var pending = lastSeq == 0 ? log.ReadFull() : log.Read(lastSeq);
            if (pending.Count == 0) return 0;
            return IndexEventsLocked(pending, lastSeq);
        }
    }

    /// <summary>清空索引并从 FUMO 事件日志完整重建。</summary>
    public int RebuildFromLog(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (_gate)
        {
            ThrowIfDisposed();
            return RebuildFromLogLocked(log);
        }
    }

    private int RebuildFromLogLocked(KernelEventLog log)
    {
        var all = log.ReadFull();

        using var tx = _connection.BeginTransaction();
        using (var clear = _connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = """
                DELETE FROM bigrams;
                DELETE FROM token_df;
                DELETE FROM entries;
                INSERT OR REPLACE INTO meta(key, value) VALUES ('last_sequence', '0');
                """;
            clear.ExecuteNonQuery();
        }
        tx.Commit();
        LoadTotals();

        return IndexEventsLocked(all, 0);
    }

    private int IndexEventsLocked(
        IReadOnlyList<KernelEvent> events,
        long currentLastSequence)
    {
        var indexed = 0;
        var maxSeq = currentLastSequence;

        using var tx = _connection.BeginTransaction();
        using var insertEntry = _connection.CreateCommand();
        insertEntry.Transaction = tx;
        insertEntry.CommandText = """
            INSERT OR REPLACE INTO entries(seq, generation, kind, role, speaker, timestamp_utc, content, spoken, len)
            VALUES ($seq, $gen, $kind, $role, $speaker, $ts, $content, $spoken, $len)
            """;
        var pSeq = insertEntry.Parameters.Add("$seq", SqliteType.Integer);
        var pGen = insertEntry.Parameters.Add("$gen", SqliteType.Integer);
        var pKind = insertEntry.Parameters.Add("$kind", SqliteType.Text);
        var pRole = insertEntry.Parameters.Add("$role", SqliteType.Text);
        var pSpeaker = insertEntry.Parameters.Add("$speaker", SqliteType.Text);
        var pTs = insertEntry.Parameters.Add("$ts", SqliteType.Text);
        var pContent = insertEntry.Parameters.Add("$content", SqliteType.Text);
        var pSpoken = insertEntry.Parameters.Add("$spoken", SqliteType.Text);
        var pLen = insertEntry.Parameters.Add("$len", SqliteType.Integer);

        using var insertBigram = _connection.CreateCommand();
        insertBigram.Transaction = tx;
        insertBigram.CommandText = "INSERT OR IGNORE INTO bigrams(token, seq, tf) VALUES ($tok, $seq, $tf)";
        var bTok = insertBigram.Parameters.Add("$tok", SqliteType.Text);
        var bSeq = insertBigram.Parameters.Add("$seq", SqliteType.Integer);
        var bTf = insertBigram.Parameters.Add("$tf", SqliteType.Integer);

        using var upsertDf = _connection.CreateCommand();
        upsertDf.Transaction = tx;
        upsertDf.CommandText = """
            INSERT INTO token_df(token, df) VALUES ($tok, 1)
            ON CONFLICT(token) DO UPDATE SET df = df + 1
            """;
        var dTok = upsertDf.Parameters.Add("$tok", SqliteType.Text);

        foreach (var entry in events)
        {
            if (entry.Sequence <= currentLastSequence) continue;
            if (entry.Sequence > maxSeq) maxSeq = entry.Sequence;
            TrackInbound(entry);

            if (!TryExtractIndexable(entry, out var role, out var speaker, out var content, out var spoken))
                continue;

            pSeq.Value = entry.Sequence;
            pGen.Value = entry.Generation;
            pKind.Value = entry.Kind;
            pRole.Value = role;
            pSpeaker.Value = speaker;
            pTs.Value = (entry.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            pContent.Value = content;
            pSpoken.Value = spoken;
            var tokens = BigramTokenizer.Tokenize(content);
            pLen.Value = tokens.Count;
            insertEntry.ExecuteNonQuery();
            _entryCount++;
            _totalLength += tokens.Count;

            foreach (var (token, tf) in tokens)
            {
                bTok.Value = token;
                bSeq.Value = entry.Sequence;
                bTf.Value = tf;
                if (insertBigram.ExecuteNonQuery() > 0)
                {
                    dTok.Value = token;
                    upsertDf.ExecuteNonQuery();
                }
            }

            indexed++;
        }

        if (maxSeq > currentLastSequence)
        {
            using var metaCmd = _connection.CreateCommand();
            metaCmd.Transaction = tx;
            metaCmd.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES ('last_sequence', $v)";
            metaCmd.Parameters.AddWithValue("$v", maxSeq.ToString(CultureInfo.InvariantCulture));
            metaCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return indexed;
    }

    public IReadOnlyList<MemorySearchHit> Search(MemorySearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            ThrowIfDisposed();
            var limit = Math.Clamp(query.Limit, 1, 50);

            if (string.IsNullOrWhiteSpace(query.Text))
                return SearchMetadataOnlyLocked(query, limit);

            var queryTokens = BigramTokenizer.Tokenize(query.Text);
            if (queryTokens.Count == 0)
                return SearchMetadataOnlyLocked(query, limit);

            var totalDocs = _entryCount;
            if (totalDocs == 0) return [];

            // 1. 查出每个查询 bigram 的文档频次 df，并按罕见度平方加权（罕见词远重于高频口语词）
            var tokenWeights = new Dictionary<string, (double Weight, double Rarity)>(StringComparer.Ordinal);
            var dfMap = QueryDocumentFrequenciesLocked(queryTokens.Keys);
            foreach (var token in queryTokens.Keys)
            {
                if (!dfMap.TryGetValue(token, out var df) || df <= 0) continue;
                var rarity = Math.Max(0.0, Math.Log((totalDocs + 1.0) / (df + 0.5)));
                var weight = rarity * rarity;
                if (weight > 0)
                    tokenWeights[token] = (weight, rarity);
            }

            if (tokenWeights.Count == 0) return [];

            // 2. 拉取命中文档并聚合稀有度得分
            var scores = new Dictionary<long, (double Score, double MaxRarity, List<string> Tokens)>();
            var tokenList = tokenWeights.Keys.ToArray();
            var averageLength = Math.Max(1.0, _totalLength / (double)totalDocs);
            var placeholders = string.Join(",", tokenList.Select((_, idx) => $"$t{idx}"));

            using (var cmd = _connection.CreateCommand())
            {
                var sql = new StringBuilder();
                sql.Append("SELECT b.seq, b.token, b.tf, e.len FROM bigrams b ");
                sql.Append("INNER JOIN entries e ON e.seq = b.seq ");
                sql.Append("WHERE b.token IN (").Append(placeholders).Append(')');
                AppendFilters(sql, cmd, query, alias: "e.");
                cmd.CommandText = sql.ToString();
                for (var i = 0; i < tokenList.Length; i++)
                    cmd.Parameters.AddWithValue($"$t{i}", tokenList[i]);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var seq = reader.GetInt64(0);
                    var tok = reader.GetString(1);
                    var tf = reader.GetInt32(2);
                    var (weight, rarity) = tokenWeights[tok];
                    // 主导项是罕见度平方；词频增益按篇幅折算（BM25，k1=1.2，b=0.75）
                    var contribution = weight * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * reader.GetInt64(3) / averageLength));
                    if (!scores.TryGetValue(seq, out var acc))
                    {
                        acc = (0.0, 0.0, []);
                    }
                    acc.Score += contribution;
                    if (rarity > acc.MaxRarity) acc.MaxRarity = rarity;
                    acc.Tokens.Add(tok);
                    scores[seq] = acc;
                }
            }

            if (scores.Count == 0) return [];

            var topSeqs = scores
                .Where(kv => kv.Value.Score >= query.MinScore && kv.Value.MaxRarity >= query.MinTopTokenRarity)
                .OrderByDescending(kv => kv.Value.Score)
                .ThenByDescending(kv => kv.Key)
                .Take(limit)
                .ToArray();

            if (topSeqs.Length == 0) return [];
            foreach (var (_, hit) in topSeqs)
                hit.Tokens.Sort((a, b) => tokenWeights[b].Weight.CompareTo(tokenWeights[a].Weight));

            return LoadEntriesBySequenceLocked(topSeqs);
        }
    }

    /// <summary>浮现：每次有人说话时，用这句话搜往事，把最相关且够罕见的一条放到眼前。</summary>
    /// <remarks>只从说过、想过的原话里找：交接、材料和手的结果是二手的，留给 remember。</remarks>
    /// <param name="skip">已经在她眼前的内容不必再“想起”。</param>
    public MemorySearchHit? SurfaceBest(
        string utterance,
        Func<MemorySearchHit, bool>? skip = null,
        long? maxSequence = null,
        double minScore = 1.0,
        double minRarity = 0.85)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var hits = Search(new MemorySearchQuery(
            Text: utterance,
            Kind: "message",
            MaxSequence: maxSequence,
            Limit: 8,
            MinScore: minScore,
            MinTopTokenRarity: minRarity));
        return hits.FirstOrDefault(hit => skip?.Invoke(hit) != true);
    }

    /// <summary>随便想起一件往事：没有新鲜东西可看时，走神用。只取较长的原话。</summary>
    public MemorySearchHit? RandomPast(long beforeSequence, int minLength = 8)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT seq, generation, kind, role, speaker, timestamp_utc, content, spoken FROM entries
                WHERE kind = 'message' AND seq < $before AND len >= $len ORDER BY RANDOM() LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$before", beforeSequence);
            cmd.Parameters.AddWithValue("$len", minLength);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadHit(reader, 0.0, []) : null;
        }
    }

    private static MemorySearchHit ReadHit(SqliteDataReader reader, double score, IReadOnlyList<string> tokens) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        reader.GetString(6),
        reader.GetString(7),
        score,
        tokens);

    public static PureToolDefinition RememberToolDefinition { get; } = new(
        RememberToolName,
        "按文字、时间区间、人物或类型搜索往事，或传 around（事件序号）展开前后原话。",
        """{"type":"object","properties":{"query":{"type":"string","description":"搜索关键词或句子（可选）"},"around":{"type":"integer","description":"事件序号：展开该处前后原话（可选）"},"speaker":{"type":"string","description":"按说话人筛选（可选）"},"kind":{"type":"string","description":"按事件类型筛选（message/note/handover/material/hand-result，可选）"},"from_time":{"type":"string","description":"起始时间 ISO-8601（可选）"},"to_time":{"type":"string","description":"结束时间 ISO-8601（可选）"},"limit":{"type":"integer","description":"返回条数（1–20，默认 5）"}}}""");

    public Capability CreateRememberCapability(KernelEventLog log) =>
        new(
            new CapabilityDescriptor(RememberToolDefinition, ToolEffect.Read),
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数必须是 JSON 对象。"));

                SyncFromLog(log);

                if (args.TryGetProperty("around", out var aroundElem) && aroundElem.ValueKind == JsonValueKind.Number && aroundElem.TryGetInt64(out var aroundSeq) && aroundSeq > 0)
                    return Task.FromResult(new PureToolResult(call.Id, true, MemoryTools.FormatAround(log, aroundSeq)));

                var queryText = TryString(args, "query");
                var speaker = TryString(args, "speaker");
                var kind = TryString(args, "kind");
                var fromTime = TryTime(args, "from_time");
                var toTime = TryTime(args, "to_time");
                var limit = args.TryGetProperty("limit", out var lElem) && lElem.ValueKind == JsonValueKind.Number && lElem.TryGetInt32(out var l)
                    ? Math.Clamp(l, 1, 20)
                    : 5;

                var hits = Search(new MemorySearchQuery(
                    Text: queryText,
                    FromTime: fromTime,
                    ToTime: toTime,
                    Speaker: speaker,
                    Kind: kind,
                    Limit: limit));

                if (hits.Count == 0)
                    return Task.FromResult(new PureToolResult(call.Id, true, "没有找到相关的往事记录。"));

                var sb = new StringBuilder();
                sb.AppendLine($"找到 {hits.Count} 条相关记录（可用 recall(from, to) 展开某条前后的完整上下文）：");
                foreach (var hit in hits)
                {
                    var ts = hit.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    var preview = hit.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (preview.Length > 240) preview = preview[..240] + "…";
                    sb.Append("- #").Append(hit.Sequence)
                        .Append(" [").Append(ts).Append(" · ").Append(hit.Speaker).Append(" · ").Append(hit.Kind).Append("] ")
                        .AppendLine(preview);
                }
                return Task.FromResult(new PureToolResult(call.Id, true, sb.ToString().TrimEnd()));
            });

    private IReadOnlyList<MemorySearchHit> SearchMetadataOnlyLocked(MemorySearchQuery query, int limit)
    {
        using var cmd = _connection.CreateCommand();
        var sql = new StringBuilder("SELECT seq, generation, kind, role, speaker, timestamp_utc, content, spoken FROM entries WHERE 1=1");
        AppendFilters(sql, cmd, query, alias: "");
        sql.Append(" ORDER BY seq DESC LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.CommandText = sql.ToString();

        var results = new List<MemorySearchHit>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadHit(reader, 0.0, []));
        }
        return results;
    }

    private IReadOnlyList<MemorySearchHit> LoadEntriesBySequenceLocked(
        KeyValuePair<long, (double Score, double MaxRarity, List<string> Tokens)>[] ranked)
    {
        var map = new Dictionary<long, MemorySearchHit>(ranked.Length);
        var placeholders = string.Join(",", ranked.Select((_, i) => $"$s{i}"));
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT seq, generation, kind, role, speaker, timestamp_utc, content, spoken FROM entries WHERE seq IN ({placeholders})";
        for (var i = 0; i < ranked.Length; i++)
            cmd.Parameters.AddWithValue($"$s{i}", ranked[i].Key);

        var scoreLookup = ranked.ToDictionary(kv => kv.Key, kv => kv.Value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var seq = reader.GetInt64(0);
            var info = scoreLookup[seq];
            map[seq] = ReadHit(reader, info.Score, info.Tokens.Distinct(StringComparer.Ordinal).ToArray());
        }

        return ranked.Select(kv => map[kv.Key]).ToArray();
    }

    private Dictionary<string, long> QueryDocumentFrequenciesLocked(IEnumerable<string> tokens)
    {
        var list = tokens.ToArray();
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        if (list.Length == 0) return result;
        var placeholders = string.Join(",", list.Select((_, i) => $"$p{i}"));
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT token, df FROM token_df WHERE token IN ({placeholders})";
        for (var i = 0; i < list.Length; i++)
            cmd.Parameters.AddWithValue($"$p{i}", list[i]);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(0)] = reader.GetInt64(1);
        return result;
    }

    private static void AppendFilters(StringBuilder sql, SqliteCommand cmd, MemorySearchQuery query, string alias)
    {
        if (query.FromTime is { } from)
        {
            sql.Append($" AND {alias}timestamp_utc >= $fromUtc");
            cmd.Parameters.AddWithValue("$fromUtc", from.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }
        if (query.ToTime is { } to)
        {
            sql.Append($" AND {alias}timestamp_utc <= $toUtc");
            cmd.Parameters.AddWithValue("$toUtc", to.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(query.Speaker))
        {
            sql.Append($" AND {alias}speaker = $speaker");
            cmd.Parameters.AddWithValue("$speaker", query.Speaker.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Kind))
        {
            sql.Append($" AND {alias}kind = $kind");
            cmd.Parameters.AddWithValue("$kind", query.Kind.Trim());
        }
        if (query.MaxSequence is { } maxSeq)
        {
            sql.Append($" AND {alias}seq <= $maxSeq");
            cmd.Parameters.AddWithValue("$maxSeq", maxSeq);
        }
    }

    private bool TryExtractIndexable(
        KernelEvent entry,
        out string role,
        out string speaker,
        out string content,
        out string spoken)
    {
        role = string.Empty;
        speaker = string.Empty;
        content = string.Empty;
        spoken = string.Empty;

        if (entry.Kind == "message" && entry.Message is { } msg)
        {
            if (msg.Role == PureAgentRole.System || msg.Role == PureAgentRole.Tool) return false;
            if (PromptSectionEngine.IsKernelNote(msg)) return false;
            if (string.IsNullOrWhiteSpace(msg.Content)) return false;

            if (msg.Role == PureAgentRole.User)
            {
                role = "user";
                speaker = _primaryHumanName;
                content = msg.Content.Trim();
                if (entry.ConsumedInboundId is { } id && _inbound.Remove(id, out var input))
                {
                    // 手的回报另有 hand-result，宿主提醒不是谁说的话。其余存原话，不存内核加的信封。
                    if (input.Authority is InboundAuthority.Agent or InboundAuthority.Host) return false;
                    content = input.Body.Trim();
                    if (input.Authority != InboundAuthority.Human || input.External || !string.Equals(input.From, "human", StringComparison.OrdinalIgnoreCase))
                        speaker = input.From;
                }
                spoken = content;
                return true;
            }

            if (msg.Role == PureAgentRole.Assistant)
            {
                if (msg.Content.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
                    msg.Content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal))
                    return false;
                role = "assistant";
                speaker = _selfName;
                content = msg.Content.Trim();
                spoken = SayStreamParser.Parse(content).SpokenText;
                return true;
            }
            return false;
        }

        if (entry.Kind is NoteStore.EventKind or HandoverStore.EventKind or MaterialKind or HandRunner.EventKind)
        {
            var text = entry.Detail;
            if (entry.Kind == NoteStore.EventKind &&
                entry.Payload is { ValueKind: JsonValueKind.Object } p &&
                p.TryGetProperty("what", out var w) && w.ValueKind == JsonValueKind.String)
            {
                var when = p.TryGetProperty("when", out var wh) && wh.ValueKind == JsonValueKind.String ? wh.GetString() : null;
                text = string.IsNullOrWhiteSpace(when) ? w.GetString() : $"{w.GetString()}（{when}）";
            }
            if (string.IsNullOrWhiteSpace(text)) return false;
            role = entry.Kind;
            speaker = entry.Kind == HandRunner.EventKind ? "手" : _selfName;
            content = text.Trim();
            spoken = content;
            return true;
        }

        return false;
    }

    private void TrackInbound(KernelEvent e)
    {
        if (e.Inbound is { } input) _inbound[input.Id] = input;
    }

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        // 索引随时可以重建，结构变了就整个丢掉。
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'meta'";
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
        {
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
            if (cmd.ExecuteScalar() as string != SchemaVersion)
            {
                cmd.CommandText = "DROP TABLE IF EXISTS bigrams; DROP TABLE IF EXISTS token_df; DROP TABLE IF EXISTS entries; DROP TABLE IF EXISTS meta;";
                cmd.ExecuteNonQuery();
            }
        }
        cmd.CommandText = """
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS entries (
                seq INTEGER PRIMARY KEY,
                generation INTEGER NOT NULL,
                kind TEXT NOT NULL,
                role TEXT NOT NULL,
                speaker TEXT NOT NULL,
                timestamp_utc TEXT NOT NULL,
                content TEXT NOT NULL,
                spoken TEXT NOT NULL,
                len INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS bigrams (
                token TEXT NOT NULL,
                seq INTEGER NOT NULL,
                tf INTEGER NOT NULL,
                PRIMARY KEY (token, seq)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_bigrams_token ON bigrams(token);
            CREATE TABLE IF NOT EXISTS token_df (
                token TEXT PRIMARY KEY,
                df INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_entries_time ON entries(timestamp_utc);
            CREATE INDEX IF NOT EXISTS idx_entries_speaker ON entries(speaker);
            INSERT OR IGNORE INTO meta(key, value) VALUES ('schema_version', $ver);
            INSERT OR IGNORE INTO meta(key, value) VALUES ('last_sequence', '0');
            """;
        cmd.Parameters.AddWithValue("$ver", SchemaVersion);
        cmd.ExecuteNonQuery();
        LoadTotals();
    }

    private long ReadLastSequenceLocked()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = 'last_sequence'";
        var raw = cmd.ExecuteScalar() as string;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    private void LoadTotals()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(len), 0) FROM entries";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        (_entryCount, _totalLength) = (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static DateTimeOffset? TryTime(JsonElement obj, string name)
    {
        var raw = TryString(obj, name);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed : null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
