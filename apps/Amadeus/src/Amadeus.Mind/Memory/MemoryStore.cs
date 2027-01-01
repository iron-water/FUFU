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
    IReadOnlyList<string> MatchedTokens);

/// <summary>
/// Amadeus 记忆投影存储（memory.db）：
/// - 日志（events.jsonl）是唯一事实，本数据库只是可随时删掉重建的投影；
/// - 承载三种新事件（memory / memory-use / memory-mark）对应的 things、uses、thing_tokens 表，
///   同时并入原 MemorySearchIndex 的原话索引（entries、bigrams、token_df）；
/// - 重建时严格按序号分段读（ReadRange，每段 2000 条），绝不一次 ReadFull 塞爆内存；
/// - 一次写入多件事时在同一个 SQLite 事务里落库。
/// </summary>
public sealed class MemoryStore : IDisposable
{
    public const string MemoryEventKind = "memory";
    public const string MemoryUseEventKind = "memory-use";
    public const string MemoryMarkEventKind = "memory-mark";
    public const string PersonaChangedEventKind = "persona-changed";

    private const string SchemaVersion = "3";

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private readonly MindTuning _tuning;
    private readonly string _primaryHumanName;
    private readonly string _selfName;
    private readonly Dictionary<string, KernelInbound> _inbound = new(StringComparer.Ordinal);
    private long _entryCount;
    private long _totalLength;
    private bool _primed;
    private bool _disposed;

    public string? DatabasePath { get; }

    public MemoryStore(
        string? databasePath = null,
        string primaryHumanName = "他",
        string selfName = "Amadeus",
        MindTuning? tuning = null)
    {
        _primaryHumanName = string.IsNullOrWhiteSpace(primaryHumanName) ? "他" : primaryHumanName.Trim();
        _selfName = string.IsNullOrWhiteSpace(selfName) ? "Amadeus" : selfName.Trim();
        _tuning = tuning ?? MindTuning.Default;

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

    public long IndexedSequence { get { lock (_gate) { ThrowIfDisposed(); return ReadLastSequenceLocked(); } } }

    public long EntryCount
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _entryCount;
            }
        }
    }

    public int ThingCount
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM things";
                return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>增量同步日志新事件（按 ReadRange 每段 2000 条推进）；若索引落后于删库或被截断则重建。</summary>
    public int SyncFromLog(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        lock (_gate)
        {
            ThrowIfDisposed();
            var total = log.Count;
            var lastSeq = ReadLastSequenceLocked();
            if (lastSeq > total)
                return RebuildFromLogLocked(log);

            if (lastSeq == total) return 0;

            if (!_primed && lastSeq > 0)
            {
                foreach (var entry in log.ReadWindow())
                {
                    TrackInbound(entry);
                    foreach (var open in entry.Carry?.Open ?? []) TrackInbound(open);
                }
                _primed = true;
            }

            return SyncRangeChunkedLocked(log, lastSeq + 1, total);
        }
    }

    /// <summary>清空全部投影表并按 ReadRange 分段（每段 2000 条）重建。</summary>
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
        _inbound.Clear();
        _primed = true;

        using (var tx = _connection.BeginTransaction())
        using (var clear = _connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = """
                DELETE FROM thing_tokens;
                DELETE FROM uses;
                DELETE FROM things;
                DELETE FROM bigrams;
                DELETE FROM token_df;
                DELETE FROM entries;
                DELETE FROM generations;
                INSERT OR REPLACE INTO meta(key, value) VALUES ('last_sequence', '0');
                DELETE FROM meta WHERE key = 'last_persona_change_seq';
                """;
            clear.ExecuteNonQuery();
            tx.Commit();
        }
        LoadTotals();

        var total = log.Count;
        if (total <= 0) return 0;
        return SyncRangeChunkedLocked(log, 1, total);
    }

    private int SyncRangeChunkedLocked(KernelEventLog log, long startSeq, long endSeq)
    {
        var chunkSize = Math.Max(1, _tuning.RebuildChunkSize);
        var processed = 0;
        for (var from = startSeq; from <= endSeq; from += chunkSize)
        {
            var to = Math.Min(endSeq, from + chunkSize - 1);
            var slice = log.ReadRange(from, to);
            if (slice.Count == 0) continue;
            processed += ApplyBatchLocked(slice, from - 1);
        }
        return processed;
    }

    // ==================== 写入接口（写日志 + 同事务投影） ====================

    /// <summary>写下一件新“事”（带钉住上限 20 检查与 instead 替换支持，绝不自动挤掉）。</summary>
    public MemoryOpResult WriteThing(KernelEventLog log, ThingDraft draft)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(draft);
        var batch = WriteThings(log, [draft]);
        return batch[0];
    }

    /// <summary>批量写入多件事：日志按序追加，SQLite 在单个事务中一起提交。</summary>
    public IReadOnlyList<MemoryOpResult> WriteThings(KernelEventLog log, IReadOnlyList<ThingDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(drafts);
        if (drafts.Count == 0) return [];

        SyncFromLog(log);
        var results = new List<MemoryOpResult>(drafts.Count);
        var pendingEvents = new List<KernelEvent>(drafts.Count * 2);

        lock (_gate)
        {
            ThrowIfDisposed();
            var pinned = GetPinnedThingsLocked().ToDictionary(t => t.Id);
            var existingById = GetAllThingsMapLocked();

            foreach (var draft in drafts)
            {
                var what = (draft.What ?? string.Empty).Trim();
                if (what.Length == 0)
                {
                    results.Add(MemoryOpResult.Fail("事的内容不能为空。"));
                    continue;
                }

                var isOwner = IsOwnerActor(draft.By);
                var weight = draft.Weight;
                long? swapPinId = null;

                if (weight == Weight.Pinned)
                {
                    if (MindTuning.NormalizeOptionalLimit(_tuning.MaxPinnedThings) is { } pinCap && pinned.Count >= pinCap)
                    {
                        if (draft.InsteadOfPinId is { } candidateSwap)
                        {
                            if (!pinned.TryGetValue(candidateSwap, out var toUnpin))
                            {
                                results.Add(MemoryOpResult.Fail($"#{candidateSwap} 目前没有钉住，无法用来腾出名额。"));
                                continue;
                            }
                            if (toUnpin.ByOwner && !isOwner)
                            {
                                results.Add(MemoryOpResult.Fail($"#{candidateSwap} 是主人钉住的，不能换下。"));
                                continue;
                            }
                            swapPinId = candidateSwap;
                        }
                        else
                        {
                            results.Add(MemoryOpResult.Fail(FormatPinnedFullError(pinned.Values)));
                            continue;
                        }
                    }
                }

                long? replaces = draft.Replaces;
                if (replaces is { } oldId)
                {
                    if (!existingById.TryGetValue(oldId, out var targetOld))
                    {
                        replaces = null;
                    }
                    else if (targetOld.ByOwner && !isOwner)
                    {
                        results.Add(MemoryOpResult.Fail($"#{oldId} 是主人钉住的，不能标成过时。"));
                        continue;
                    }
                }

                var cleanRefs = draft.Refs is { Length: > 0 }
                    ? draft.Refs.Where(r => r > 0 && existingById.ContainsKey(r)).Distinct().Order().ToArray()
                    : [];

                if (swapPinId is { } unpinId)
                {
                    var unpinEvent = log.Append(new KernelEvent(MemoryMarkEventKind, Detail: $"normal:#{unpinId}")
                    {
                        Timestamp = draft.Timestamp,
                        Payload = JsonSerializer.SerializeToElement(new
                        {
                            id = unpinId,
                            op = "normal",
                            due = (string?)null,
                            by = NormalizeActor(draft.By),
                        }),
                    });
                    pendingEvents.Add(unpinEvent);
                    pinned.Remove(unpinId);
                }

                var payload = JsonSerializer.SerializeToElement(new
                {
                    what,
                    weight = WeightToString(weight),
                    from = draft.From,
                    to = draft.To,
                    place = new
                    {
                        id = draft.Place.Id,
                        kind = PlaceKindToString(draft.Place.Kind),
                        name = draft.Place.Name,
                    },
                    due = draft.Due?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    replaces,
                    by = NormalizeActor(draft.By),
                });

                var memEvent = log.Append(new KernelEvent(MemoryEventKind, Detail: what)
                {
                    Timestamp = draft.Timestamp,
                    Refs = cleanRefs.Length > 0 ? cleanRefs : null,
                    Payload = payload,
                });
                pendingEvents.Add(memEvent);

                var createdThing = new Thing(
                    Id: memEvent.Sequence,
                    What: what,
                    Weight: weight,
                    ByOwner: weight == Weight.Pinned && isOwner,
                    At: memEvent.Timestamp ?? draft.Timestamp ?? DateTimeOffset.UtcNow,
                    From: draft.From,
                    To: draft.To,
                    Place: draft.Place,
                    Due: draft.Due,
                    Fired: false,
                    ReplacedBy: null,
                    Refs: cleanRefs)
                {
                    Generation = memEvent.Generation,
                };
                existingById[createdThing.Id] = createdThing;
                if (weight == Weight.Pinned) pinned[createdThing.Id] = createdThing;
                results.Add(MemoryOpResult.Ok(createdThing, $"已记下 #{createdThing.Id}。"));
            }

            if (pendingEvents.Count > 0)
            {
                var lastSeq = ReadLastSequenceLocked();
                ApplyBatchLocked(pendingEvents, lastSeq);
            }
        }

        return results;
    }

    /// <summary>
    /// 修改一件事的权重/到期/完成/提醒状态（op: pin / let_go / normal / done / due / fired）。
    /// 不改 What 原文；强制执行钉住 20 上限与主人钉住保护。
    /// </summary>
    public MemoryOpResult MarkThing(
        KernelEventLog log,
        long id,
        string op,
        DateTimeOffset? due = null,
        string by = "self",
        long? insteadOfPinId = null,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(op))
            return MemoryOpResult.Fail("操作 op 不能为空。");

        var normalizedOp = op.Trim().ToLowerInvariant();
        if (normalizedOp is not ("pin" or "let_go" or "normal" or "done" or "due" or "fired"))
            return MemoryOpResult.Fail($"不支持的操作 '{op}'；支持 pin / let_go / normal / done / due / fired。");

        SyncFromLog(log);
        lock (_gate)
        {
            ThrowIfDisposed();
            var target = GetThingLocked(id);
            if (target is null)
                return MemoryOpResult.Fail($"找不到编号 #{id} 的事。");

            var isOwner = IsOwnerActor(by);
            if (target.ByOwner && !isOwner && normalizedOp is "normal" or "let_go")
                return MemoryOpResult.Fail($"#{id} 是主人钉住的，不能取下或放下。");

            if (normalizedOp == "due" && due is null)
                return MemoryOpResult.Fail("修改到期时间需要提供有效的 due 时间。");

            var eventsToProject = new List<KernelEvent>(2);
            if (normalizedOp == "pin" && target.Weight != Weight.Pinned)
            {
                var pinned = GetPinnedThingsLocked();
                if (MindTuning.NormalizeOptionalLimit(_tuning.MaxPinnedThings) is { } pinCap && pinned.Count >= pinCap)
                {
                    if (insteadOfPinId is { } swapId)
                    {
                        var swapTarget = pinned.FirstOrDefault(p => p.Id == swapId);
                        if (swapTarget is null)
                            return MemoryOpResult.Fail($"#{swapId} 目前没有钉住，无法换下。");
                        if (swapTarget.ByOwner && !isOwner)
                            return MemoryOpResult.Fail($"#{swapId} 是主人钉住的，不能换下。");

                        var unpinEv = log.Append(new KernelEvent(MemoryMarkEventKind, Detail: $"normal:#{swapId}")
                        {
                            Timestamp = timestamp,
                            Payload = JsonSerializer.SerializeToElement(new
                            {
                                id = swapId,
                                op = "normal",
                                due = (string?)null,
                                by = NormalizeActor(by),
                            }),
                        });
                        eventsToProject.Add(unpinEv);
                    }
                    else
                    {
                        return MemoryOpResult.Fail(FormatPinnedFullError(pinned));
                    }
                }
            }

            var markEv = log.Append(new KernelEvent(MemoryMarkEventKind, Detail: $"{normalizedOp}:#{id}")
            {
                Timestamp = timestamp,
                Payload = JsonSerializer.SerializeToElement(new
                {
                    id,
                    op = normalizedOp,
                    due = normalizedOp == "due" ? due!.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null,
                    by = NormalizeActor(by),
                }),
            });
            eventsToProject.Add(markEv);

            var lastSeq = ReadLastSequenceLocked();
            ApplyBatchLocked(eventsToProject, lastSeq);
            var updated = GetThingLocked(id)!;
            return MemoryOpResult.Ok(updated, $"已更新 #{id}（{normalizedOp}）。");
        }
    }

    /// <summary>记录某件事某天用上了（why = "said" | "ref"）；每件事每天最多一条，重复直接跳过。</summary>
    public bool RecordUse(KernelEventLog log, long thingId, DateOnly day, string why, DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var normalizedWhy = string.Equals(why, "ref", StringComparison.OrdinalIgnoreCase) ? "ref" : "said";
        SyncFromLog(log);

        lock (_gate)
        {
            ThrowIfDisposed();
            if (GetThingLocked(thingId) is null) return false;
            var dayStr = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (HasUseOnDayLocked(thingId, dayStr)) return false;

            var ev = log.Append(new KernelEvent(MemoryUseEventKind, Detail: $"#{thingId} {dayStr} ({normalizedWhy})")
            {
                Timestamp = timestamp,
                Payload = JsonSerializer.SerializeToElement(new
                {
                    id = thingId,
                    day = dayStr,
                    why = normalizedWhy,
                }),
            });
            ApplyBatchLocked([ev], ReadLastSequenceLocked());
            return true;
        }
    }

    // ==================== 查询接口（供前缀、打分、浮现、工具与测试使用） ====================

    public Thing? GetThing(long id)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return GetThingLocked(id);
        }
    }

    public IReadOnlyList<Thing> GetAllThings()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return QueryThingsLocked("ORDER BY id ASC");
        }
    }

    public IReadOnlyList<Thing> GetPinnedThings()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return GetPinnedThingsLocked();
        }
    }

    public IReadOnlyList<Thing> GetRecentThings(int limit = 20)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = SelectThingSql + " ORDER BY id DESC LIMIT $lim";
            cmd.Parameters.AddWithValue("$lim", Math.Max(1, limit));
            return ReadThings(cmd);
        }
    }

    /// <summary>查出在 [now, now + horizon] 内到期或已过期但尚未办完、未过时的事。</summary>
    public IReadOnlyList<Thing> GetDueThingsWithin(DateTimeOffset now, TimeSpan horizon)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var cutoffUtc = (now + horizon).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = SelectThingSql + " WHERE due_utc IS NOT NULL AND due_utc <= $cutoff AND replaced_by IS NULL AND weight != 'let_go' ORDER BY due_utc ASC, id ASC";
            cmd.Parameters.AddWithValue("$cutoff", cutoffUtc);
            return ReadThings(cmd);
        }
    }

    /// <summary>查出已经到点且尚未提醒过（fired == 0）的事。</summary>
    public IReadOnlyList<Thing> GetUnfiredDueThings(DateTimeOffset now)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var nowUtc = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = SelectThingSql + " WHERE due_utc IS NOT NULL AND due_utc <= $now AND fired = 0 AND replaced_by IS NULL AND weight != 'let_go' ORDER BY due_utc ASC, id ASC";
            cmd.Parameters.AddWithValue("$now", nowUtc);
            return ReadThings(cmd);
        }
    }

    /// <summary>查出下一个尚未提醒的到期时间（供常驻循环定闹钟用）。</summary>
    public DateTimeOffset? GetNextUnfiredDueTime()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT MIN(due_utc) FROM things WHERE due_utc IS NOT NULL AND fired = 0 AND replaced_by IS NULL AND weight != 'let_go'";
            var raw = cmd.ExecuteScalar() as string;
            return !string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? dt
                : null;
        }
    }

    /// <summary>
    /// 取最近 N 代（有人说过话的 N 代 + 其后最近一代独处）写下的事，按时间正序返回（跳过已过时与已放下）。
    /// </summary>
    public IReadOnlyList<Thing> GetThingsFromRecentGenerations(int recentTalkedCount)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var selectedGens = new HashSet<long>();
            var talkedGens = new List<long>();
            long? latestQuietGen = null;

            using (var gcmd = _connection.CreateCommand())
            {
                gcmd.CommandText = """
                    SELECT DISTINCT t.generation, COALESCE(g.talked, 1)
                    FROM things t
                    LEFT JOIN generations g ON g.generation = t.generation
                    WHERE t.replaced_by IS NULL AND t.weight != 'let_go'
                    ORDER BY t.generation ASC
                    """;
                using var reader = gcmd.ExecuteReader();
                while (reader.Read())
                {
                    var gen = reader.GetInt64(0);
                    var talked = reader.GetInt64(1) != 0;
                    if (talked) talkedGens.Add(gen);
                    else latestQuietGen = gen;
                }
            }

            foreach (var g in talkedGens.TakeLast(Math.Max(0, recentTalkedCount)))
                selectedGens.Add(g);
            if (latestQuietGen is { } qg && (talkedGens.Count == 0 || qg > talkedGens[^1]))
                selectedGens.Add(qg);

            if (selectedGens.Count == 0) return [];

            var placeholders = string.Join(",", selectedGens.Select((_, i) => $"$g{i}"));
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = SelectThingSql + $" WHERE generation IN ({placeholders}) AND replaced_by IS NULL AND weight != 'let_go' ORDER BY id ASC";
            var idx = 0;
            foreach (var g in selectedGens)
                cmd.Parameters.AddWithValue($"$g{idx++}", g);
            return ReadThings(cmd);
        }
    }

    public IReadOnlyList<ThingUse> GetUses(long thingId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, day, why FROM uses WHERE id = $id ORDER BY day ASC";
            cmd.Parameters.AddWithValue("$id", thingId);
            var list = new List<ThingUse>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ThingUse(
                    r.GetInt64(0),
                    DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    r.GetString(2)));
            }
            return list;
        }
    }

    public IReadOnlyList<ThingUse> GetAllUses()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT id, day, why FROM uses ORDER BY id ASC, day ASC";
            var list = new List<ThingUse>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ThingUse(
                    r.GetInt64(0),
                    DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    r.GetString(2)));
            }
            return list;
        }
    }

    public IReadOnlyList<(string Token, long ThingId)> GetAllThingTokens()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT token, id FROM thing_tokens ORDER BY token ASC, id ASC";
            var list = new List<(string, long)>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1)));
            return list;
        }
    }

    /// <summary>最近一次人设改动事件序号（用于给更早浮现的事加“改人设之前”标注）。</summary>
    public long? LastPersonaChangeSequence
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key = 'last_persona_change_seq' LIMIT 1";
                var raw = cmd.ExecuteScalar() as string;
                return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq) && seq > 0 ? seq : null;
            }
        }
    }

    /// <summary>按查询词高效查出候选事及其每个词的文档频次 df_k 与每件事的全部使用日期（供 MemorySelector 毫秒级打分）。</summary>
    internal ThingCandidates QueryThingCandidates(IReadOnlyCollection<string> queryTokens)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (queryTokens.Count == 0)
                return new ThingCandidates(0, new Dictionary<string, int>(), [], new Dictionary<long, List<string>>(), new Dictionary<long, List<DateOnly>>());

            int totalThings;
            using (var cnt = _connection.CreateCommand())
            {
                cnt.CommandText = "SELECT COUNT(*) FROM things";
                totalThings = Convert.ToInt32(cnt.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            if (totalThings == 0)
                return new ThingCandidates(0, new Dictionary<string, int>(), [], new Dictionary<long, List<string>>(), new Dictionary<long, List<DateOnly>>());

            var tokens = queryTokens.Distinct(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(",", tokens.Select((_, i) => $"$t{i}"));

            var tokenDf = new Dictionary<string, int>(tokens.Length, StringComparer.Ordinal);
            var matchedTokensByThing = new Dictionary<long, List<string>>();

            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = $"SELECT token, id FROM thing_tokens WHERE token IN ({placeholders})";
                for (var i = 0; i < tokens.Length; i++)
                    cmd.Parameters.AddWithValue($"$t{i}", tokens[i]);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var tok = reader.GetString(0);
                    var id = reader.GetInt64(1);
                    tokenDf[tok] = tokenDf.TryGetValue(tok, out var df) ? df + 1 : 1;
                    if (!matchedTokensByThing.TryGetValue(id, out var list))
                        matchedTokensByThing[id] = list = [];
                    list.Add(tok);
                }
            }

            if (matchedTokensByThing.Count == 0)
                return new ThingCandidates(totalThings, tokenDf, [], matchedTokensByThing, new Dictionary<long, List<DateOnly>>());

            var ids = matchedTokensByThing.Keys.ToArray();
            var things = LoadThingsByIdsLocked(ids);
            var usesByThing = LoadUsesByIdsLocked(ids);
            return new ThingCandidates(totalThings, tokenDf, things, matchedTokensByThing, usesByThing);
        }
    }

    /// <summary>查询某件事对应的全部索引词及其全局 df（用于判断“输出中是否出现了该事的罕见词 m >= 4”）。</summary>
    internal (int TotalThings, Dictionary<string, int> TokenDf) GetThingTokenDocumentFrequencies(long thingId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int totalThings;
            using (var cnt = _connection.CreateCommand())
            {
                cnt.CommandText = "SELECT COUNT(*) FROM things";
                totalThings = Convert.ToInt32(cnt.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            if (totalThings == 0) return (0, map);

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT tt.token, COUNT(all_tt.id)
                FROM thing_tokens tt
                JOIN thing_tokens all_tt ON all_tt.token = tt.token
                WHERE tt.id = $id
                GROUP BY tt.token
                """;
            cmd.Parameters.AddWithValue("$id", thingId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                map[reader.GetString(0)] = reader.GetInt32(1);
            return (totalThings, map);
        }
    }

    // ==================== 原话索引检索（原 MemorySearchIndex 能力无损并入） ====================

    public IReadOnlyList<MemorySearchHit> SearchEntries(MemorySearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            ThrowIfDisposed();
            var limit = Math.Clamp(query.Limit, 1, 50);

            if (string.IsNullOrWhiteSpace(query.Text))
                return SearchEntriesMetadataOnlyLocked(query, limit);

            var queryTokens = BigramTokenizer.Tokenize(query.Text);
            if (queryTokens.Count == 0)
                return SearchEntriesMetadataOnlyLocked(query, limit);

            var totalDocs = _entryCount;
            if (totalDocs == 0) return [];

            var tokenWeights = new Dictionary<string, (double Weight, double Rarity)>(StringComparer.Ordinal);
            var dfMap = QueryEntryDocumentFrequenciesLocked(queryTokens.Keys);
            foreach (var token in queryTokens.Keys)
            {
                if (!dfMap.TryGetValue(token, out var df) || df <= 0) continue;
                var rarity = Math.Max(0.0, Math.Log((totalDocs + 1.0) / (df + 0.5)));
                var weight = rarity * rarity;
                if (weight > 0)
                    tokenWeights[token] = (weight, rarity);
            }

            if (tokenWeights.Count == 0) return [];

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
                AppendEntryFilters(sql, cmd, query, alias: "e.");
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
                    var contribution = weight * tf * 2.2 / (tf + 1.2 * (0.25 + 0.75 * reader.GetInt64(3) / averageLength));
                    if (!scores.TryGetValue(seq, out var acc))
                        acc = (0.0, 0.0, []);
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

    public MemorySearchHit? RandomPastEntry(long beforeSequence, int minLength = 8)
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
            return reader.Read() ? ReadEntryHit(reader, 0.0, []) : null;
        }
    }

    /// <summary>读出原话条目表全部内容（供删库重建一致性验证）。</summary>
    public IReadOnlyList<MemorySearchHit> GetAllEntries()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT seq, generation, kind, role, speaker, timestamp_utc, content, spoken FROM entries ORDER BY seq ASC";
            var list = new List<MemorySearchHit>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadEntryHit(reader, 0.0, []));
            return list;
        }
    }

    // ==================== 内部批投影引擎 ====================

    private int ApplyBatchLocked(IReadOnlyList<KernelEvent> events, long currentLastSequence)
    {
        var applied = 0;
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

        using var insertThing = _connection.CreateCommand();
        insertThing.Transaction = tx;
        insertThing.CommandText = """
            INSERT OR IGNORE INTO things(
                id, generation, what, weight, by_owner, at_utc,
                from_seq, to_seq, place_id, place_kind, place_name,
                due_utc, fired, replaced_by, refs_json)
            VALUES (
                $id, $gen, $what, $weight, $byOwner, $at,
                $fromSeq, $toSeq, $pid, $pkind, $pname,
                $due, 0, NULL, $refs)
            """;
        var tId = insertThing.Parameters.Add("$id", SqliteType.Integer);
        var tGen = insertThing.Parameters.Add("$gen", SqliteType.Integer);
        var tWhat = insertThing.Parameters.Add("$what", SqliteType.Text);
        var tWeight = insertThing.Parameters.Add("$weight", SqliteType.Text);
        var tByOwner = insertThing.Parameters.Add("$byOwner", SqliteType.Integer);
        var tAt = insertThing.Parameters.Add("$at", SqliteType.Text);
        var tFrom = insertThing.Parameters.Add("$fromSeq", SqliteType.Integer);
        var tTo = insertThing.Parameters.Add("$toSeq", SqliteType.Integer);
        var tPid = insertThing.Parameters.Add("$pid", SqliteType.Text);
        var tPkind = insertThing.Parameters.Add("$pkind", SqliteType.Text);
        var tPname = insertThing.Parameters.Add("$pname", SqliteType.Text);
        var tDue = insertThing.Parameters.Add("$due", SqliteType.Text);
        var tRefs = insertThing.Parameters.Add("$refs", SqliteType.Text);

        using var insertThingTok = _connection.CreateCommand();
        insertThingTok.Transaction = tx;
        insertThingTok.CommandText = "INSERT OR IGNORE INTO thing_tokens(token, id) VALUES ($tok, $id)";
        var ttTok = insertThingTok.Parameters.Add("$tok", SqliteType.Text);
        var ttId = insertThingTok.Parameters.Add("$id", SqliteType.Integer);

        using var insertUse = _connection.CreateCommand();
        insertUse.Transaction = tx;
        insertUse.CommandText = "INSERT OR IGNORE INTO uses(id, day, why) VALUES ($id, $day, $why)";
        var uId = insertUse.Parameters.Add("$id", SqliteType.Integer);
        var uDay = insertUse.Parameters.Add("$day", SqliteType.Text);
        var uWhy = insertUse.Parameters.Add("$why", SqliteType.Text);

        using var upsertGen = _connection.CreateCommand();
        upsertGen.Transaction = tx;
        upsertGen.CommandText = """
            INSERT INTO generations(generation, talked) VALUES ($g, $talked)
            ON CONFLICT(generation) DO UPDATE SET talked = MAX(generations.talked, excluded.talked)
            """;
        var gGen = upsertGen.Parameters.Add("$g", SqliteType.Integer);
        var gTalked = upsertGen.Parameters.Add("$talked", SqliteType.Integer);

        foreach (var entry in events)
        {
            if (entry.Sequence <= currentLastSequence) continue;
            if (entry.Sequence > maxSeq) maxSeq = entry.Sequence;
            TrackInbound(entry);

            if (entry.Kind == "generation")
            {
                gGen.Value = entry.Generation;
                gTalked.Value = 0;
                upsertGen.ExecuteNonQuery();
            }
            else if (entry.Kind == PersonaChangedEventKind)
            {
                using var metaP = _connection.CreateCommand();
                metaP.Transaction = tx;
                metaP.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES ('last_persona_change_seq', $v)";
                metaP.Parameters.AddWithValue("$v", entry.Sequence.ToString(CultureInfo.InvariantCulture));
                metaP.ExecuteNonQuery();
            }
            else if (entry.Kind == MemoryEventKind)
            {
                if (TryApplyMemoryEventLocked(tx, entry, insertThing, tId, tGen, tWhat, tWeight, tByOwner, tAt, tFrom, tTo, tPid, tPkind, tPname, tDue, tRefs, insertThingTok, ttTok, ttId))
                    applied++;
                continue;
            }
            else if (entry.Kind == MemoryUseEventKind)
            {
                if (TryApplyMemoryUseLocked(entry, insertUse, uId, uDay, uWhy))
                    applied++;
                continue;
            }
            else if (entry.Kind == MemoryMarkEventKind)
            {
                if (TryApplyMemoryMarkLocked(tx, entry))
                    applied++;
                continue;
            }

            if (TryExtractIndexable(entry, out var role, out var speaker, out var content, out var spoken, out var isHumanSpeech))
            {
                if (isHumanSpeech)
                {
                    gGen.Value = entry.Generation;
                    gTalked.Value = 1;
                    upsertGen.ExecuteNonQuery();
                }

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
                applied++;
            }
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
        return applied;
    }

    private bool TryApplyMemoryEventLocked(
        SqliteTransaction tx,
        KernelEvent entry,
        SqliteCommand insertThing,
        SqliteParameter tId, SqliteParameter tGen, SqliteParameter tWhat, SqliteParameter tWeight,
        SqliteParameter tByOwner, SqliteParameter tAt, SqliteParameter tFrom, SqliteParameter tTo,
        SqliteParameter tPid, SqliteParameter tPkind, SqliteParameter tPname, SqliteParameter tDue, SqliteParameter tRefs,
        SqliteCommand insertThingTok, SqliteParameter ttTok, SqliteParameter ttId)
    {
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } p) return false;
        var what = TryString(p, "what") ?? entry.Detail;
        if (string.IsNullOrWhiteSpace(what)) return false;
        what = what.Trim();

        var weight = ParseWeight(TryString(p, "weight"));
        var by = TryString(p, "by") ?? "self";
        var isOwner = IsOwnerActor(by);
        var fromSeq = TryLong(p, "from") ?? entry.Sequence;
        var toSeq = TryLong(p, "to") ?? entry.Sequence;
        var place = ParsePlace(p);
        var dueRaw = TryString(p, "due");
        DateTimeOffset? due = !string.IsNullOrWhiteSpace(dueRaw) &&
                              DateTimeOffset.TryParse(dueRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var parsedDue)
            ? parsedDue
            : null;
        var replaces = TryLong(p, "replaces");
        var refs = entry.Refs?.Where(r => r > 0).Distinct().Order().ToArray() ?? [];

        tId.Value = entry.Sequence;
        tGen.Value = entry.Generation;
        tWhat.Value = what;
        tWeight.Value = WeightToString(weight);
        tByOwner.Value = weight == Weight.Pinned && isOwner ? 1 : 0;
        tAt.Value = (entry.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        tFrom.Value = fromSeq;
        tTo.Value = toSeq;
        tPid.Value = place.Id;
        tPkind.Value = PlaceKindToString(place.Kind);
        tPname.Value = place.Name;
        tDue.Value = due.HasValue ? due.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value;
        tRefs.Value = JsonSerializer.Serialize(refs);

        if (insertThing.ExecuteNonQuery() > 0)
        {
            foreach (var token in BigramTokenizer.TokenizeForMemory(what))
            {
                ttTok.Value = token;
                ttId.Value = entry.Sequence;
                insertThingTok.ExecuteNonQuery();
            }
        }

        if (replaces is > 0 and var oldId)
        {
            // 主人钉住的事不能由非主人标成过时
            using var rep = _connection.CreateCommand();
            rep.Transaction = tx;
            rep.CommandText = isOwner
                ? "UPDATE things SET replaced_by = $newId WHERE id = $oldId AND replaced_by IS NULL"
                : "UPDATE things SET replaced_by = $newId WHERE id = $oldId AND replaced_by IS NULL AND by_owner = 0";
            rep.Parameters.AddWithValue("$newId", entry.Sequence);
            rep.Parameters.AddWithValue("$oldId", oldId);
            rep.ExecuteNonQuery();
        }

        return true;
    }

    private static bool TryApplyMemoryUseLocked(
        KernelEvent entry,
        SqliteCommand insertUse,
        SqliteParameter uId,
        SqliteParameter uDay,
        SqliteParameter uWhy)
    {
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } p) return false;
        var id = TryLong(p, "id");
        var day = TryString(p, "day");
        var why = TryString(p, "why") ?? "said";
        if (id is not (> 0) || string.IsNullOrWhiteSpace(day)) return false;

        uId.Value = id.Value;
        uDay.Value = day.Trim();
        uWhy.Value = why.Trim();
        insertUse.ExecuteNonQuery();
        return true;
    }

    private bool TryApplyMemoryMarkLocked(SqliteTransaction tx, KernelEvent entry)
    {
        if (entry.Payload is not { ValueKind: JsonValueKind.Object } p) return false;
        var id = TryLong(p, "id");
        var op = TryString(p, "op")?.Trim().ToLowerInvariant();
        if (id is not (> 0) || string.IsNullOrEmpty(op)) return false;

        var by = TryString(p, "by") ?? "self";
        var isOwner = IsOwnerActor(by);

        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id.Value);

        switch (op)
        {
            case "pin":
                cmd.CommandText = isOwner
                    ? "UPDATE things SET weight = 'pinned', by_owner = 1 WHERE id = $id"
                    : "UPDATE things SET weight = 'pinned' WHERE id = $id";
                break;
            case "normal":
                cmd.CommandText = isOwner
                    ? "UPDATE things SET weight = 'normal', by_owner = 0 WHERE id = $id"
                    : "UPDATE things SET weight = 'normal' WHERE id = $id AND by_owner = 0";
                break;
            case "let_go":
                cmd.CommandText = isOwner
                    ? "UPDATE things SET weight = 'let_go', by_owner = 0 WHERE id = $id"
                    : "UPDATE things SET weight = 'let_go' WHERE id = $id AND by_owner = 0";
                break;
            case "done":
                cmd.CommandText = "UPDATE things SET due_utc = NULL WHERE id = $id";
                break;
            case "fired":
                cmd.CommandText = "UPDATE things SET fired = 1 WHERE id = $id";
                break;
            case "due":
                var dueRaw = TryString(p, "due");
                if (string.IsNullOrWhiteSpace(dueRaw) ||
                    !DateTimeOffset.TryParse(dueRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var parsedDue))
                    return false;
                cmd.CommandText = "UPDATE things SET due_utc = $due, fired = 0 WHERE id = $id";
                cmd.Parameters.AddWithValue("$due", parsedDue.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                break;
            default:
                return false;
        }

        cmd.ExecuteNonQuery();
        return true;
    }

    private bool TryExtractIndexable(
        KernelEvent entry,
        out string role,
        out string speaker,
        out string content,
        out string spoken,
        out bool isHumanSpeech)
    {
        role = string.Empty;
        speaker = string.Empty;
        content = string.Empty;
        spoken = string.Empty;
        isHumanSpeech = false;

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
                    if (input.Authority is InboundAuthority.Agent or InboundAuthority.Host) return false;
                    content = input.Body.Trim();
                    if (input.Authority != InboundAuthority.Human || input.External || !string.Equals(input.From, "human", StringComparison.OrdinalIgnoreCase))
                        speaker = input.From;
                }
                isHumanSpeech = true;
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

        if (entry.Kind is AmadeusMind.MaterialEventKind or HandRunner.EventKind)
        {
            var text = entry.Detail;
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
        if (e.Inbound is { } input)
        {
            // 防止超长历史重建时未消费入站占内存
            if (_inbound.Count > 1024) _inbound.Clear();
            _inbound[input.Id] = input;
        }
    }

    // ==================== SQLite 读取辅助 ====================

    private Thing? GetThingLocked(long id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = SelectThingSql + " WHERE id = $id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        var list = ReadThings(cmd);
        return list.Count > 0 ? list[0] : null;
    }

    private List<Thing> GetPinnedThingsLocked() =>
        QueryThingsLocked("WHERE weight = 'pinned' AND replaced_by IS NULL ORDER BY id ASC");

    private Dictionary<long, Thing> GetAllThingsMapLocked()
    {
        var all = QueryThingsLocked("ORDER BY id ASC");
        var map = new Dictionary<long, Thing>(all.Count);
        foreach (var t in all) map[t.Id] = t;
        return map;
    }

    private List<Thing> QueryThingsLocked(string tailSql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = SelectThingSql + " " + tailSql;
        return ReadThings(cmd);
    }

    private List<Thing> LoadThingsByIdsLocked(long[] ids)
    {
        var result = new List<Thing>(ids.Length);
        const int batchLimit = 500;
        for (var start = 0; start < ids.Length; start += batchLimit)
        {
            var count = Math.Min(batchLimit, ids.Length - start);
            var placeholders = string.Join(",", Enumerable.Range(0, count).Select(i => $"$i{i}"));
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = SelectThingSql + $" WHERE id IN ({placeholders})";
            for (var i = 0; i < count; i++)
                cmd.Parameters.AddWithValue($"$i{i}", ids[start + i]);
            result.AddRange(ReadThings(cmd));
        }
        return result;
    }

    private Dictionary<long, List<DateOnly>> LoadUsesByIdsLocked(long[] ids)
    {
        var map = new Dictionary<long, List<DateOnly>>(ids.Length);
        const int batchLimit = 500;
        for (var start = 0; start < ids.Length; start += batchLimit)
        {
            var count = Math.Min(batchLimit, ids.Length - start);
            var placeholders = string.Join(",", Enumerable.Range(0, count).Select(i => $"$u{i}"));
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT id, day FROM uses WHERE id IN ({placeholders})";
            for (var i = 0; i < count; i++)
                cmd.Parameters.AddWithValue($"$u{i}", ids[start + i]);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var day = DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!map.TryGetValue(id, out var list))
                    map[id] = list = [];
                list.Add(day);
            }
        }
        return map;
    }

    private bool HasUseOnDayLocked(long id, string dayStr)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM uses WHERE id = $id AND day = $day LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$day", dayStr);
        return cmd.ExecuteScalar() is not null;
    }

    private IReadOnlyList<MemorySearchHit> SearchEntriesMetadataOnlyLocked(MemorySearchQuery query, int limit)
    {
        using var cmd = _connection.CreateCommand();
        var sql = new StringBuilder("SELECT seq, generation, kind, role, speaker, timestamp_utc, content, spoken FROM entries WHERE 1=1");
        AppendEntryFilters(sql, cmd, query, alias: "");
        sql.Append(" ORDER BY seq DESC LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.CommandText = sql.ToString();

        var results = new List<MemorySearchHit>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(ReadEntryHit(reader, 0.0, []));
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
            map[seq] = ReadEntryHit(reader, info.Score, info.Tokens.Distinct(StringComparer.Ordinal).ToArray());
        }

        return ranked.Select(kv => map[kv.Key]).ToArray();
    }

    private Dictionary<string, long> QueryEntryDocumentFrequenciesLocked(IEnumerable<string> tokens)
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

    private static void AppendEntryFilters(StringBuilder sql, SqliteCommand cmd, MemorySearchQuery query, string alias)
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

    private string FormatPinnedFullError(IEnumerable<Thing> pinned)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"钉住的事已经满了（当前上限 {_tuning.MaxPinnedThings} 件），不能自动挤掉。请指定 instead 换下其中一件：");
        foreach (var t in pinned.OrderBy(x => x.Id))
        {
            var tag = t.ByOwner ? "（主人钉住，不可换下）" : string.Empty;
            sb.Append("- #").Append(t.Id).Append(tag).Append(' ').AppendLine(t.What);
        }
        return sb.ToString().TrimEnd();
    }

    private const string SelectThingSql = """
        SELECT id, generation, what, weight, by_owner, at_utc,
               from_seq, to_seq, place_id, place_kind, place_name,
               due_utc, fired, replaced_by, refs_json
        FROM things
        """;

    private static List<Thing> ReadThings(SqliteCommand cmd)
    {
        var list = new List<Thing>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var place = new ChatPlace(
                r.GetString(8),
                ParsePlaceKind(r.GetString(9)),
                r.GetString(10));
            var due = r.IsDBNull(11)
                ? (DateTimeOffset?)null
                : DateTimeOffset.Parse(r.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            long? replacedBy = r.IsDBNull(13) ? null : r.GetInt64(13);
            var refs = JsonSerializer.Deserialize<long[]>(r.GetString(14)) ?? [];

            list.Add(new Thing(
                Id: r.GetInt64(0),
                What: r.GetString(2),
                Weight: ParseWeight(r.GetString(3)),
                ByOwner: r.GetInt32(4) != 0,
                At: DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                From: r.GetInt64(6),
                To: r.GetInt64(7),
                Place: place,
                Due: due,
                Fired: r.GetInt32(12) != 0,
                ReplacedBy: replacedBy,
                Refs: refs)
            {
                Generation = r.GetInt64(1),
            });
        }
        return list;
    }

    private static MemorySearchHit ReadEntryHit(SqliteDataReader reader, double score, IReadOnlyList<string> tokens) => new(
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

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'meta'";
        if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
        {
            cmd.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
            if (cmd.ExecuteScalar() as string != SchemaVersion)
            {
                cmd.CommandText = """
                    DROP TABLE IF EXISTS thing_tokens;
                    DROP TABLE IF EXISTS uses;
                    DROP TABLE IF EXISTS things;
                    DROP TABLE IF EXISTS generations;
                    DROP TABLE IF EXISTS bigrams;
                    DROP TABLE IF EXISTS token_df;
                    DROP TABLE IF EXISTS entries;
                    DROP TABLE IF EXISTS meta;
                    """;
                cmd.ExecuteNonQuery();
            }
        }

        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS things (
                id INTEGER PRIMARY KEY,
                generation INTEGER NOT NULL,
                what TEXT NOT NULL,
                weight TEXT NOT NULL,
                by_owner INTEGER NOT NULL,
                at_utc TEXT NOT NULL,
                from_seq INTEGER NOT NULL,
                to_seq INTEGER NOT NULL,
                place_id TEXT NOT NULL,
                place_kind TEXT NOT NULL,
                place_name TEXT NOT NULL,
                due_utc TEXT,
                fired INTEGER NOT NULL DEFAULT 0,
                replaced_by INTEGER,
                refs_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_things_weight ON things(weight);
            CREATE INDEX IF NOT EXISTS idx_things_due ON things(due_utc) WHERE due_utc IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_things_gen ON things(generation);

            CREATE TABLE IF NOT EXISTS uses (
                id INTEGER NOT NULL,
                day TEXT NOT NULL,
                why TEXT NOT NULL,
                PRIMARY KEY (id, day)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS thing_tokens (
                token TEXT NOT NULL,
                id INTEGER NOT NULL,
                PRIMARY KEY (token, id)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS generations (
                generation INTEGER PRIMARY KEY,
                talked INTEGER NOT NULL DEFAULT 0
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

    private static bool IsOwnerActor(string? by) =>
        string.Equals(by?.Trim(), "owner", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeActor(string? by) =>
        IsOwnerActor(by) ? "owner" : "self";

    private static string WeightToString(Weight w) => w switch
    {
        Weight.Pinned => "pinned",
        Weight.LetGo => "let_go",
        _ => "normal",
    };

    private static Weight ParseWeight(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "pinned" => Weight.Pinned,
        "let_go" => Weight.LetGo,
        _ => Weight.Normal,
    };

    private static string PlaceKindToString(PlaceKind kind) => kind == PlaceKind.Group ? "group" : "private";
    private static PlaceKind ParsePlaceKind(string? raw) =>
        string.Equals(raw, "group", StringComparison.OrdinalIgnoreCase) ? PlaceKind.Group : PlaceKind.Private;

    private static ChatPlace ParsePlace(JsonElement payload)
    {
        if (payload.TryGetProperty("place", out var pe) && pe.ValueKind == JsonValueKind.Object)
        {
            var id = TryString(pe, "id") ?? ChatPlaceRules.DefaultOwnerPlace.Id;
            var kind = ParsePlaceKind(TryString(pe, "kind"));
            var name = TryString(pe, "name") ?? (kind == PlaceKind.Group ? "群聊" : "私聊");
            return new ChatPlace(id, kind, name);
        }
        return ChatPlaceRules.DefaultOwnerPlace;
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static long? TryLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out var val) ? val : null;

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

internal sealed record ThingCandidates(
    int TotalThings,
    Dictionary<string, int> TokenDf,
    IReadOnlyList<Thing> Things,
    Dictionary<long, List<string>> MatchedTokensByThing,
    Dictionary<long, List<DateOnly>> UsesByThing);
