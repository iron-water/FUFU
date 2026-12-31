using System.Text.Json;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Daemon;

/// <summary>轻量化团队冷目录摘要（可随时由 team.jsonl 完整重建；冷团队无需常驻完整成员/收件箱/事实板投影）。</summary>
internal sealed record TeamCatalogEntry(
    string Id,
    DateTimeOffset Updated,
    string Goal,
    TeamBill Bill,
    long LogBytes,
    long LogMtimeUtcTicks,
    int MemberCount,
    int ActiveCount,
    int AlertCount,
    bool HasPending,
    bool HasForks,
    bool HasCanceledRoot,
    bool Headless,
    string KeepAlive,
    string? DoneWhen,
    long? TokenBudget,
    string[] MemberIds)
{
    internal bool IsHot => ActiveCount > 0 || AlertCount > 0 || HasPending || HasCanceledRoot;
    internal bool RunsWithoutWindow => Headless || KeepAlive == "finish";

    internal static TeamCatalogEntry FromProjection(TeamProjection projection, long logBytes, long logMtimeUtcTicks)
    {
        var s = projection.Current ?? throw new InvalidOperationException("Team projection is empty.");
        var active = 0;
        var hasForks = false;
        var hasCanceledRoot = false;
        var memberIds = new string[s.Members.Length];
        for (var i = 0; i < s.Members.Length; i++)
        {
            var m = s.Members[i];
            memberIds[i] = m.Id;
            if (m.State is "running" or "suspended") active++;
            if (!string.IsNullOrEmpty(m.ForkKey) && m.State is "running" or "waiting" or "suspended" or "idle")
                hasForks = true;
            if (m.OperatorId == null && m.State == "canceled")
                hasCanceledRoot = true;
        }
        var alerts = 0;
        for (var i = 0; i < s.Inbox.Length; i++)
        {
            var n = s.Inbox[i];
            if (n.To == "human" && n.Delivery is "ask" or "approval" or "proposal_check" or "conflict" or "budget")
                alerts++;
        }
        return new(
            s.Id, s.Updated, s.Goal, s.Bill, logBytes, logMtimeUtcTicks,
            s.Members.Length, active, alerts, projection.HasPending, hasForks, hasCanceledRoot,
            s.Headless, s.KeepAlive, s.DoneWhen, s.TokenBudget, memberIds);
    }
}

/// <summary>
/// 增量校验的极薄冷目录索引（Schema v2）：仅存团队摘要与 member→team 映射，
/// 不再复制成员/边/收件箱整条 JSON，也不再每次启动删库重建。
/// 任意异常、损坏或与 team.jsonl 长度/mtime 不一致时，一律回退以 team.jsonl 为唯一事实源重放修复。
/// </summary>
internal sealed class TeamIndex : IDisposable
{
    internal const int SchemaVersion = 2;
    private readonly SqliteConnection _db;

    private TeamIndex(SqliteConnection db) => _db = db;

    public static TeamIndex OpenOrCreate(string path, out Dictionary<string, TeamCatalogEntry> cached)
    {
        cached = new(StringComparer.Ordinal);
        try
        {
            var existing = OpenConnection(path);
            try
            {
                if (ReadUserVersion(existing) == SchemaVersion && TryLoadCatalog(existing, cached))
                    return new TeamIndex(existing);
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidDataException)
            {
                cached.Clear();
            }
            existing.Dispose();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            cached.Clear();
        }

        // 版本变更或库损坏时才重建空表（正常重启复用现有索引，仅按 (log_bytes, log_mtime) 增量校验）。
        TryDeleteFile(path);
        TryDeleteFile(path + "-wal");
        TryDeleteFile(path + "-shm");
        var fresh = OpenConnection(path);
        try
        {
            InitializeSchema(fresh);
            return new TeamIndex(fresh);
        }
        catch
        {
            fresh.Dispose();
            throw;
        }
    }

    private static SqliteConnection OpenConnection(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        db.Open();
        try
        {
            // synchronous 为连接级属性，每次打开已有索引库也须保持 NORMAL，避免回退 FULL 引发冗余 fsync。
            using var pragma = db.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=2000;";
            pragma.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static int ReadUserVersion(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void InitializeSchema(SqliteConnection db)
    {
        using var init = db.CreateCommand();
        init.CommandText = $"""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE teams(
                id TEXT PRIMARY KEY,
                updated INTEGER NOT NULL,
                goal TEXT NOT NULL,
                bill TEXT NOT NULL,
                log_bytes INTEGER NOT NULL,
                log_mtime INTEGER NOT NULL,
                member_count INTEGER NOT NULL,
                active_count INTEGER NOT NULL,
                alert_count INTEGER NOT NULL,
                has_pending INTEGER NOT NULL,
                has_forks INTEGER NOT NULL,
                has_canceled_root INTEGER NOT NULL,
                headless INTEGER NOT NULL,
                keep_alive TEXT NOT NULL,
                done_when TEXT,
                token_budget INTEGER
            );
            CREATE INDEX recent ON teams(updated DESC, id);
            CREATE TABLE member_teams(
                member_id TEXT PRIMARY KEY,
                team_id TEXT NOT NULL,
                position INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX member_teams_by_team ON member_teams(team_id, position);
            PRAGMA user_version={SchemaVersion};
            """;
        init.ExecuteNonQuery();
    }

    private static bool TryLoadCatalog(SqliteConnection db, Dictionary<string, TeamCatalogEntry> target)
    {
        var membersByTeam = new Dictionary<string, List<(int Pos, string MemberId)>>(StringComparer.Ordinal);
        using (var mCmd = db.CreateCommand())
        {
            mCmd.CommandText = "SELECT team_id, position, member_id FROM member_teams ORDER BY team_id, position";
            using var reader = mCmd.ExecuteReader();
            while (reader.Read())
            {
                var teamId = reader.GetString(0);
                var pos = reader.GetInt32(1);
                var memberId = reader.GetString(2);
                if (!membersByTeam.TryGetValue(teamId, out var list))
                    membersByTeam[teamId] = list = [];
                list.Add((pos, memberId));
            }
        }

        using (var tCmd = db.CreateCommand())
        {
            tCmd.CommandText = """
                SELECT id, updated, goal, bill, log_bytes, log_mtime, member_count, active_count, alert_count,
                       has_pending, has_forks, has_canceled_root, headless, keep_alive, done_when, token_budget
                FROM teams
                """;
            using var reader = tCmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var updated = new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero);
                var goal = reader.GetString(2);
                var bill = JsonSerializer.Deserialize<TeamBill>(reader.GetString(3))
                    ?? throw new InvalidDataException("Corrupt bill in TeamIndex.");
                var logBytes = reader.GetInt64(4);
                var logMtime = reader.GetInt64(5);
                var memberCount = reader.GetInt32(6);
                var activeCount = reader.GetInt32(7);
                var alertCount = reader.GetInt32(8);
                var hasPending = reader.GetInt32(9) != 0;
                var hasForks = reader.GetInt32(10) != 0;
                var hasCanceledRoot = reader.GetInt32(11) != 0;
                var headless = reader.GetInt32(12) != 0;
                var keepAlive = reader.GetString(13);
                var doneWhen = reader.IsDBNull(14) ? null : reader.GetString(14);
                long? tokenBudget = reader.IsDBNull(15) ? null : reader.GetInt64(15);

                string[] memberIds;
                if (membersByTeam.TryGetValue(id, out var list))
                {
                    if (list.Count != memberCount) return false;
                    memberIds = new string[list.Count];
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i].Pos != i) return false;
                        memberIds[i] = list[i].MemberId;
                    }
                }
                else if (memberCount == 0)
                {
                    memberIds = [];
                }
                else
                {
                    return false;
                }

                target[id] = new TeamCatalogEntry(
                    id, updated, goal, bill, logBytes, logMtime,
                    memberCount, activeCount, alertCount, hasPending, hasForks, hasCanceledRoot,
                    headless, keepAlive, doneWhen, tokenBudget, memberIds);
            }
        }
        return true;
    }

    public void Upsert(TeamCatalogEntry entry, bool membersChanged = true)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO teams(
                id, updated, goal, bill, log_bytes, log_mtime, member_count, active_count, alert_count,
                has_pending, has_forks, has_canceled_root, headless, keep_alive, done_when, token_budget)
            VALUES (
                $id, $updated, $goal, $bill, $log_bytes, $log_mtime, $member_count, $active_count, $alert_count,
                $has_pending, $has_forks, $has_canceled_root, $headless, $keep_alive, $done_when, $token_budget)
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id);
        cmd.Parameters.AddWithValue("$updated", entry.Updated.UtcTicks);
        cmd.Parameters.AddWithValue("$goal", entry.Goal);
        cmd.Parameters.AddWithValue("$bill", JsonSerializer.Serialize(entry.Bill));
        cmd.Parameters.AddWithValue("$log_bytes", entry.LogBytes);
        cmd.Parameters.AddWithValue("$log_mtime", entry.LogMtimeUtcTicks);
        cmd.Parameters.AddWithValue("$member_count", entry.MemberCount);
        cmd.Parameters.AddWithValue("$active_count", entry.ActiveCount);
        cmd.Parameters.AddWithValue("$alert_count", entry.AlertCount);
        cmd.Parameters.AddWithValue("$has_pending", entry.HasPending ? 1 : 0);
        cmd.Parameters.AddWithValue("$has_forks", entry.HasForks ? 1 : 0);
        cmd.Parameters.AddWithValue("$has_canceled_root", entry.HasCanceledRoot ? 1 : 0);
        cmd.Parameters.AddWithValue("$headless", entry.Headless ? 1 : 0);
        cmd.Parameters.AddWithValue("$keep_alive", entry.KeepAlive);
        cmd.Parameters.AddWithValue("$done_when", (object?)entry.DoneWhen ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$token_budget", (object?)entry.TokenBudget ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        if (membersChanged)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM member_teams WHERE team_id=$id";
            cmd.Parameters.AddWithValue("$id", entry.Id);
            cmd.ExecuteNonQuery();

            if (entry.MemberIds.Length > 0)
            {
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT OR REPLACE INTO member_teams(member_id, team_id, position) VALUES ($mid, $tid, $pos)";
                var pMid = cmd.Parameters.Add("$mid", SqliteType.Text);
                cmd.Parameters.AddWithValue("$tid", entry.Id);
                var pPos = cmd.Parameters.Add("$pos", SqliteType.Integer);
                for (var i = 0; i < entry.MemberIds.Length; i++)
                {
                    pMid.Value = entry.MemberIds[i];
                    pPos.Value = i;
                    cmd.ExecuteNonQuery();
                }
            }
        }
        tx.Commit();
    }

    public void Remove(string id)
    {
        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM member_teams WHERE team_id=$id; DELETE FROM teams WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void Dispose() => _db.Dispose();
}
