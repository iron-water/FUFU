using System.Globalization;
using Amadeus.Mind;
using Microsoft.Data.Sqlite;

namespace Amadeus.Host;

/// <summary>
/// 宿主 IM 收件箱与轮询游标存储（落在 im/archive.db，与 TelegramArchiveStore 共享同一 WAL 数据库）。
/// 保证“先入档，再推进 offset，Mind 处理完才标已读”三步幂等且崩溃可恢复。
/// </summary>
public sealed class HostInboxStore : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SqliteConnection _db;
    private bool _disposed;

    public string DatabasePath { get; }

    public HostInboxStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var full = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DatabasePath = full;
        _db = new SqliteConnection($"Data Source={full};Pooling=False");
        _db.Open();
        ApplySchema();
    }

    public long GetPollOffset()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT value FROM host_state WHERE key = 'poll_offset' LIMIT 1";
            var raw = cmd.ExecuteScalar() as string;
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;
        }
    }

    public void AdvancePollOffset(long nextOffset)
    {
        if (nextOffset <= 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            using var tx = _db.BeginTransaction();
            var current = GetPollOffsetLocked(tx);
            if (nextOffset > current)
            {
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO host_state(key, value) VALUES ('poll_offset', $v)";
                cmd.Parameters.AddWithValue("$v", nextOffset.ToString(CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public string? GetState(string key)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT value FROM host_state WHERE key = $k LIMIT 1";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetState(string key, string value)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO host_state(key, value) VALUES ($k, $v)";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 幂等归档一条待处理消息（按 id 去重）。返回 true 表示新写入，false 表示此前已入档。
    /// </summary>
    public bool ArchiveIncoming(ChatLine line, long? updateId = null)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO host_inbox(
                    id, update_id, place_id, place_kind, place_name, member_count,
                    sender_id, sender_name, is_owner, to_her, text, at_unix_ms, reply_to_id, read_at_ms)
                VALUES (
                    $id, $uid, $pid, $pkind, $pname, $mcount,
                    $sid, $sname, $owner, $toher, $text, $at, $reply, NULL)
                """;
            cmd.Parameters.AddWithValue("$id", line.Id);
            cmd.Parameters.AddWithValue("$uid", updateId.HasValue ? updateId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$pid", line.Place.Id);
            cmd.Parameters.AddWithValue("$pkind", (int)line.Place.Kind);
            cmd.Parameters.AddWithValue("$pname", line.Place.Name);
            cmd.Parameters.AddWithValue("$mcount", line.Place.MemberCount.HasValue ? line.Place.MemberCount.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$sid", line.SenderId);
            cmd.Parameters.AddWithValue("$sname", line.SenderName);
            cmd.Parameters.AddWithValue("$owner", line.IsOwner ? 1 : 0);
            cmd.Parameters.AddWithValue("$toher", line.ToHer ? 1 : 0);
            cmd.Parameters.AddWithValue("$text", line.Text);
            cmd.Parameters.AddWithValue("$at", line.At.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$reply", (object?)line.ReplyToId ?? DBNull.Value);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>批量标记已读（仅在 Mind 处理完对应轮次后调用）。</summary>
    public void MarkRead(IEnumerable<string> ids, DateTimeOffset readAt)
    {
        var list = ids.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
        if (list.Length == 0) return;

        lock (_gate)
        {
            ThrowIfDisposed();
            var ms = readAt.ToUnixTimeMilliseconds();
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE host_inbox SET read_at_ms = COALESCE(read_at_ms, $at) WHERE id = $id";
            var atParam = cmd.Parameters.Add("$at", SqliteType.Integer);
            var idParam = cmd.Parameters.Add("$id", SqliteType.Text);
            atParam.Value = ms;
            foreach (var id in list)
            {
                idParam.Value = id;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public IReadOnlyList<ChatLine> GetUnread(PlaceKind? kind = null, string? placeId = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            var where = "WHERE read_at_ms IS NULL";
            if (kind.HasValue)
            {
                where += " AND place_kind = $kind";
                cmd.Parameters.AddWithValue("$kind", (int)kind.Value);
            }
            if (!string.IsNullOrWhiteSpace(placeId))
            {
                where += " AND place_id = $pid";
                cmd.Parameters.AddWithValue("$pid", placeId);
            }
            cmd.CommandText = SelectColumnsSql + " " + where + " ORDER BY seq ASC";
            return ReadLines(cmd);
        }
    }

    /// <summary>按场合/发送者翻看历史归档消息（供 read_archive 工具读取漏看或潜伏期间的消息）。</summary>
    public IReadOnlyList<ChatLine> QueryArchive(string? placeId = null, string? senderId = null, int? limit = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            var clauses = new List<string>();
            if (!string.IsNullOrWhiteSpace(placeId))
            {
                clauses.Add("place_id = $pid");
                cmd.Parameters.AddWithValue("$pid", placeId.Trim());
            }
            if (!string.IsNullOrWhiteSpace(senderId))
            {
                clauses.Add("sender_id = $sid");
                cmd.Parameters.AddWithValue("$sid", senderId.Trim());
            }
            var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
            var cap = MindTuning.NormalizeOptionalLimit(limit);
            if (cap is { } n)
            {
                cmd.CommandText = $"SELECT id, place_id, place_kind, place_name, member_count, sender_id, sender_name, is_owner, to_her, text, at_unix_ms, reply_to_id FROM (SELECT seq, id, place_id, place_kind, place_name, member_count, sender_id, sender_name, is_owner, to_her, text, at_unix_ms, reply_to_id FROM host_inbox {where} ORDER BY seq DESC LIMIT $lim) ORDER BY seq ASC";
                cmd.Parameters.AddWithValue("$lim", n);
            }
            else
            {
                cmd.CommandText = $"{SelectColumnsSql} {where} ORDER BY seq ASC";
            }
            return ReadLines(cmd);
        }
    }

    public IReadOnlyList<ChatLine> GetByIds(IEnumerable<string> ids)
    {
        var list = ids.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToArray();
        if (list.Length == 0) return [];

        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            var names = new string[list.Length];
            for (var i = 0; i < list.Length; i++)
            {
                names[i] = $"$p{i}";
                cmd.Parameters.AddWithValue(names[i], list[i]);
            }
            cmd.CommandText = $"{SelectColumnsSql} WHERE id IN ({string.Join(", ", names)}) ORDER BY seq ASC";
            return ReadLines(cmd);
        }
    }

    public int Count(bool unreadOnly = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = unreadOnly
                ? "SELECT COUNT(*) FROM host_inbox WHERE read_at_ms IS NULL"
                : "SELECT COUNT(*) FROM host_inbox";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    private long GetPollOffsetLocked(SqliteTransaction tx)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM host_state WHERE key = 'poll_offset' LIMIT 1";
        var raw = cmd.ExecuteScalar() as string;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;
    }

    private const string SelectColumnsSql = """
        SELECT id, place_id, place_kind, place_name, member_count,
               sender_id, sender_name, is_owner, to_her, text, at_unix_ms, reply_to_id
        FROM host_inbox
        """;

    private static List<ChatLine> ReadLines(SqliteCommand cmd)
    {
        var result = new List<ChatLine>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var place = new ChatPlace(
                reader.GetString(1),
                (PlaceKind)reader.GetInt32(2),
                reader.GetString(3))
            {
                MemberCount = reader.IsDBNull(4) ? null : reader.GetInt32(4),
            };
            result.Add(new ChatLine(
                Id: reader.GetString(0),
                Place: place,
                SenderId: reader.GetString(5),
                SenderName: reader.GetString(6),
                IsOwner: reader.GetInt32(7) != 0,
                ToHer: reader.GetInt32(8) != 0,
                Text: reader.GetString(9),
                At: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
                ReplyToId: reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        return result;
    }

    private void ApplySchema()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS host_state (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS host_inbox (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                update_id INTEGER,
                place_id TEXT NOT NULL,
                place_kind INTEGER NOT NULL,
                place_name TEXT NOT NULL,
                member_count INTEGER,
                sender_id TEXT NOT NULL,
                sender_name TEXT NOT NULL,
                is_owner INTEGER NOT NULL,
                to_her INTEGER NOT NULL,
                text TEXT NOT NULL,
                at_unix_ms INTEGER NOT NULL,
                reply_to_id TEXT,
                read_at_ms INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_host_inbox_unread ON host_inbox(read_at_ms, place_kind, seq);
            """;
        cmd.ExecuteNonQuery();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
        }
    }
}
