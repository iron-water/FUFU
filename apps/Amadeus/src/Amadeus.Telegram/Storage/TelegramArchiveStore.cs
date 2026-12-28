using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Amadeus.Telegram;

public sealed record ArchivedMessageRow(
    long ChatId,
    long MessageId,
    long DateUnix,
    long? ThreadId,
    bool IsTopicMessage,
    long? SenderId,
    string? DisplayName,
    string? Username,
    string? SenderTag,
    string? SenderChatJson,
    bool IsBot,
    string? Text,
    string? Caption,
    string? EntitiesJson,
    string? RichMessageJson,
    long? ReplyToMessageId,
    long? ReplyToSenderId,
    string? ReplySnapshotJson,
    string? QuoteJson,
    string? ForwardOriginJson,
    long? EditDateUnix,
    string? MediaJson,
    string? MediaGroupId,
    bool IsDeleted);

public sealed record PendingDispatchItem(
    long UpdateId,
    string Kind,
    long ChatId,
    long MessageId,
    long ReceivedAtMs,
    string RawJson);

public sealed record ArchiveMessageQuery(
    long ChatId,
    string? TextContains = null,
    long? SenderId = null,
    string? SenderFilter = null,
    long? SinceUnix = null,
    long? UntilUnix = null,
    long? BeforeMessageId = null,
    long? AfterMessageId = null,
    long? ReplyToMessageId = null,
    bool? HasMedia = null,
    bool IncludeDeleted = false,
    int Limit = 20);

public sealed record ArchiveQueryResult(
    IReadOnlyList<ArchivedMessageRow> Rows,
    long? NextBeforeMessageId,
    long? NextAfterMessageId);

public enum IngestOutcomeKind
{
    Inserted,
    Edited,
    Duplicate,
    Ignored,
    Quarantined,
}

public sealed record IngestOutcome(IngestOutcomeKind Kind, long ChatId, long MessageId);

/// <summary>
/// SQLite 归档与持久化交接层（骨架源自 pi-extension-telegram-agent schema.sql，融合其余 6 家增强）：
/// - 单事务原子写入 raw_updates + messages + pending_telegram_dispatch + update_offset（崩了不丢不重）；
/// - failed_updates 毒消息隔离表（原子推进 offset，避免坏包卡死轮询）；
/// - telegram_control_messages 永久排除出上下文与检索；
/// - 数值型 INTEGER message_id（修复 jingmei TEXT 排序 "100" &lt; "99" bug）；
/// - FTS5 trigram（&gt;=3 字符）+ 短词 ESCAPE LIKE（&lt;3 字符）；
/// - 7 天游标过期检测、bot_id 变化清 file_id/offset、topic 名称缓存、outbound_ledger 出站幂等账本、button_callbacks 绑定注册表。
/// </summary>
public sealed class TelegramArchiveStore : IDisposable
{
    private static readonly TimeSpan CursorExpiry = TimeSpan.FromDays(7);

    private readonly Lock _gate = new();
    private readonly SqliteConnection _db;
    private readonly Func<DateTimeOffset> _now;
    private long _boundBotId;
    private bool _disposed;

    public string? DatabasePath { get; }

    public TelegramArchiveStore(string? databasePath = null, Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        if (!string.IsNullOrWhiteSpace(databasePath))
        {
            var full = Path.GetFullPath(databasePath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DatabasePath = full;
            _db = new SqliteConnection($"Data Source={full};Pooling=False");
        }
        else
        {
            _db = new SqliteConnection("Data Source=:memory:");
        }
        _db.Open();
        ApplySchema();
    }

    public long GetPollOffset()
    {
        lock (_gate)
        {
            var raw = GetStateLocked("update_offset");
            if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) || offset <= 0)
                return 0;

            var atRaw = GetStateLocked("update_offset_at");
            if (long.TryParse(atRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var atUnix) &&
                _now().ToUnixTimeSeconds() - atUnix >= (long)CursorExpiry.TotalSeconds)
            {
                // Telegram 一周无消息后可能随机重置 update_id，过期游标必须丢弃避免永久吞消息
                return 0;
            }
            return offset;
        }
    }

    public void BindBotIdentity(long botId)
    {
        lock (_gate)
        {
            _boundBotId = botId;
            var prev = GetStateLocked("bot_user_id");
            var current = botId.ToString(CultureInfo.InvariantCulture);
            if (prev is not null && prev != current)
            {
                using var tx = _db.BeginTransaction();
                ExecuteNonQuery(tx, "DELETE FROM media_file_ids; DELETE FROM bot_state WHERE key IN ('update_offset', 'update_offset_at');");
                SetStateLocked(tx, "bot_user_id", current);
                tx.Commit();
                return;
            }
            SetStateDirect("bot_user_id", current);
        }
    }

    public string? GetState(string key) { lock (_gate) return GetStateLocked(key); }
    public void SetState(string key, string value) { lock (_gate) SetStateDirect(key, value); }

    /// <summary>单事务完成 raw_updates 入档、消息写入/编辑更新、话题记录、待办登记与 offset 推进。</summary>
    public IngestOutcome IngestAtomic(long updateId, string rawJson, TelegramNormalizedEvent ev, bool enqueueDispatch)
    {
        ArgumentNullException.ThrowIfNull(ev);
        lock (_gate)
        {
            ThrowIfDisposed();
            var now = _now();
            using var tx = _db.BeginTransaction();

            var rawInserted = ExecuteNonQuery(tx,
                "INSERT OR IGNORE INTO raw_updates(update_id, received_at, json) VALUES ($id, $at, $json)",
                ("$id", updateId), ("$at", now.ToUnixTimeSeconds()), ("$json", rawJson));
            if (rawInserted == 0)
            {
                AdvanceOffsetLocked(tx, updateId + 1, now.ToUnixTimeSeconds());
                tx.Commit();
                return new IngestOutcome(IngestOutcomeKind.Duplicate, ev.ChatId, ev.MessageId);
            }

            // 话题名称同步（权威事件覆盖，reply_to_message.forum_topic_created 不覆盖已改名）
            if (ev.TopicEventName is not null && ev.ChatId != 0)
                UpsertTopicLocked(tx, ev.ChatId, ev.ThreadId ?? 0, ev.TopicEventName, ev.TopicEventIconCustomEmojiId, ev.TopicEventClearedIcon, now.ToUnixTimeSeconds());

            // 群升级迁移：迁旧 chat_id？保留记录避免丢引用
            if (ev.Kind == TelegramUpdateKind.Migration && ev.MigratedToChatId is { } newId)
                SetStateLocked(tx, $"migrated:{ev.ChatId}", newId.ToString(CultureInfo.InvariantCulture));

            var outcome = new IngestOutcome(IngestOutcomeKind.Ignored, ev.ChatId, ev.MessageId);
            if (ev.Kind is TelegramUpdateKind.Message or TelegramUpdateKind.EditedMessage or TelegramUpdateKind.ChannelPost or TelegramUpdateKind.EditedChannelPost or TelegramUpdateKind.BusinessMessage or TelegramUpdateKind.EditedBusinessMessage or TelegramUpdateKind.Service)
            {
                var isEdit = ev.Kind is TelegramUpdateKind.EditedMessage or TelegramUpdateKind.EditedChannelPost or TelegramUpdateKind.EditedBusinessMessage;
                outcome = UpsertMessageLocked(tx, ev, isEdit);
                if (enqueueDispatch && outcome.Kind is IngestOutcomeKind.Inserted or IngestOutcomeKind.Edited)
                {
                    var dispatchKind = outcome.Kind == IngestOutcomeKind.Edited ? "edited" : "inserted";
                    ExecuteNonQuery(tx,
                        "INSERT OR IGNORE INTO pending_telegram_dispatch(update_id, kind, chat_id, message_id, received_at_ms) VALUES ($uid, $k, $cid, $mid, $at)",
                        ("$uid", updateId), ("$k", dispatchKind), ("$cid", ev.ChatId), ("$mid", ev.MessageId), ("$at", now.ToUnixTimeMilliseconds()));
                }
            }
            else if (enqueueDispatch && ev.Kind is TelegramUpdateKind.MessageReaction or TelegramUpdateKind.MessageReactionCount)
            {
                ExecuteNonQuery(tx,
                    "INSERT OR IGNORE INTO pending_telegram_dispatch(update_id, kind, chat_id, message_id, received_at_ms) VALUES ($uid, 'reaction', $cid, $mid, $at)",
                    ("$uid", updateId), ("$cid", ev.ChatId), ("$mid", ev.MessageId), ("$at", now.ToUnixTimeMilliseconds()));
                outcome = new IngestOutcome(IngestOutcomeKind.Inserted, ev.ChatId, ev.MessageId);
            }

            AdvanceOffsetLocked(tx, updateId + 1, now.ToUnixTimeSeconds());
            tx.Commit();
            return outcome;
        }
    }

    /// <summary>毒消息隔离（MaiBot 经验）：异常 update 落入 failed_updates 并原子推进 offset，避免坏包卡死轮询。</summary>
    public void QuarantinePoisonUpdate(long updateId, string rawJson, Exception error)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var now = _now().ToUnixTimeSeconds();
            using var tx = _db.BeginTransaction();
            ExecuteNonQuery(tx,
                "INSERT OR IGNORE INTO failed_updates(update_id, failed_at, error_type, json) VALUES ($id, $at, $err, $json)",
                ("$id", updateId), ("$at", now), ("$err", TelegramRedactor.SanitizeExceptionType(error)), ("$json", rawJson));
            AdvanceOffsetLocked(tx, updateId + 1, now);
            tx.Commit();
        }
    }

    public PendingDispatchItem? PeekPendingDispatch()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT p.update_id, p.kind, p.chat_id, p.message_id, p.received_at_ms, r.json
                FROM pending_telegram_dispatch p
                JOIN raw_updates r ON r.update_id = p.update_id
                ORDER BY p.update_id
                LIMIT 1
                """;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new PendingDispatchItem(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5));
        }
    }

    public void CompletePendingDispatch(long updateId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM pending_telegram_dispatch WHERE update_id = $id";
            cmd.Parameters.AddWithValue("$id", updateId);
            cmd.ExecuteNonQuery();
        }
    }

    public void RecordSentMessage(TelegramNormalizedEvent sent)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var tx = _db.BeginTransaction();
            UpsertMessageLocked(tx, sent, isEdit: false);
            tx.Commit();
        }
    }

    public void MarkControlMessage(long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO telegram_control_messages(chat_id, message_id) VALUES ($cid, $mid)";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$mid", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public bool IsControlMessage(long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM telegram_control_messages WHERE chat_id = $cid AND message_id = $mid LIMIT 1";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$mid", messageId);
            return cmd.ExecuteScalar() is not null;
        }
    }

    public void MarkMessageDeleted(long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE messages SET is_deleted = 1 WHERE chat_id = $cid AND message_id = $mid";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$mid", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public ArchivedMessageRow? GetMessage(long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = SelectMessageSql + " WHERE m.chat_id = $cid AND m.message_id = $mid LIMIT 1";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$mid", messageId);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadMessageRow(reader) : null;
        }
    }

    public (long? ThreadId, bool IsTopic)? LookupMessageTopic(long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT thread_id, is_topic_message FROM messages WHERE chat_id = $cid AND message_id = $mid LIMIT 1";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$mid", messageId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetInt64(1) != 0);
        }
    }

    public string GetTopicName(long chatId, long threadId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT name FROM topics WHERE chat_id = $cid AND thread_id = $tid LIMIT 1";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$tid", threadId);
            return cmd.ExecuteScalar() as string ?? string.Empty;
        }
    }

    public void SeedTopicNameIfMissing(long chatId, long threadId, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO topics(chat_id, thread_id, name, updated_at) VALUES ($cid, $tid, $name, $at)";
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$tid", threadId);
            cmd.Parameters.AddWithValue("$name", name.Trim());
            cmd.Parameters.AddWithValue("$at", _now().ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public string GetOrCreateAlias(long chatId, long userId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var select = _db.CreateCommand();
            select.CommandText = "SELECT alias FROM aliases WHERE chat_id = $cid AND user_id = $uid";
            select.Parameters.AddWithValue("$cid", chatId);
            select.Parameters.AddWithValue("$uid", userId);
            if (select.ExecuteScalar() is string existing && existing.Length > 0)
                return existing;

            using var tx = _db.BeginTransaction();
            ExecuteNonQuery(tx, "INSERT OR IGNORE INTO aliases(chat_id, user_id, alias) VALUES ($cid, $uid, '')",
                ("$cid", chatId), ("$uid", userId));
            using var ridCmd = _db.CreateCommand();
            ridCmd.Transaction = tx;
            ridCmd.CommandText = "SELECT rowid, alias FROM aliases WHERE chat_id = $cid AND user_id = $uid";
            ridCmd.Parameters.AddWithValue("$cid", chatId);
            ridCmd.Parameters.AddWithValue("$uid", userId);
            using var reader = ridCmd.ExecuteReader();
            reader.Read();
            var rowId = reader.GetInt64(0);
            var cur = reader.GetString(1);
            reader.Close();

            var alias = cur.Length > 0 ? cur : $"u{rowId}";
            if (cur.Length == 0)
                ExecuteNonQuery(tx, "UPDATE aliases SET alias = $a WHERE rowid = $r", ("$a", alias), ("$r", rowId));
            tx.Commit();
            return alias;
        }
    }

    public string? GetStickerFileId(string shortIdOrSha256, long botId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT f.file_id
                FROM media m
                JOIN media_file_ids f ON f.file_unique_id = m.file_unique_id
                WHERE (m.short_id = $k OR m.sha256 = $k) AND f.bot_id = $bid
                ORDER BY f.rowid DESC
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$k", shortIdOrSha256);
            cmd.Parameters.AddWithValue("$bid", botId);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SaveMediaHashAndFileId(string fileUniqueId, string fileId, long botId, string sha256)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var tx = _db.BeginTransaction();
            ExecuteNonQuery(tx, "UPDATE media SET sha256 = $h WHERE file_unique_id = $u", ("$h", sha256), ("$u", fileUniqueId));
            ExecuteNonQuery(tx, "INSERT OR IGNORE INTO media_file_ids(file_id, file_unique_id, bot_id) VALUES ($f, $u, $b)",
                ("$f", fileId), ("$u", fileUniqueId), ("$b", botId));
            tx.Commit();
        }
    }

    // 出站步骤幂等账本（Diana OutboundStepLedger）
    public long? LookupLedgerMessageId(string turnId, string stepKey)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT message_id FROM outbound_ledger WHERE turn_id = $t AND step_key = $k LIMIT 1";
            cmd.Parameters.AddWithValue("$t", turnId);
            cmd.Parameters.AddWithValue("$k", stepKey);
            return cmd.ExecuteScalar() is long mid ? mid : null;
        }
    }

    public void RecordLedgerStep(string turnId, string stepKey, long chatId, long messageId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO outbound_ledger(turn_id, step_key, chat_id, message_id, created_at)
                VALUES ($t, $k, $c, $m, $at)
                """;
            cmd.Parameters.AddWithValue("$t", turnId);
            cmd.Parameters.AddWithValue("$k", stepKey);
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.Parameters.AddWithValue("$m", messageId);
            cmd.Parameters.AddWithValue("$at", _now().ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    // 紧凑回调注册表（AstrBot button_callbacks，修复缺少 chat/user 绑定漏洞）
    public void SaveButtonCallback(string token, string actionId, string payloadJson, long chatId, long userId, DateTimeOffset? expiresAt)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO button_callbacks(token, action_id, payload_json, chat_id, user_id, expires_at)
                VALUES ($tok, $act, $pay, $cid, $uid, $exp)
                """;
            cmd.Parameters.AddWithValue("$tok", token);
            cmd.Parameters.AddWithValue("$act", actionId);
            cmd.Parameters.AddWithValue("$pay", payloadJson);
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$uid", userId);
            cmd.Parameters.AddWithValue("$exp", expiresAt?.ToUnixTimeSeconds() ?? (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public (string ActionId, string PayloadJson, long ChatId, long UserId, long? ExpiresAtUnix)? LookupButtonCallback(string token)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT action_id, payload_json, chat_id, user_id, expires_at FROM button_callbacks WHERE token = $tok LIMIT 1";
            cmd.Parameters.AddWithValue("$tok", token);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return (r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4));
        }
    }

    public ArchiveQueryResult QueryMessages(ArchiveMessageQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            ThrowIfDisposed();
            var limit = Math.Clamp(query.Limit, 1, 100);
            var sql = new StringBuilder(SelectMessageSql);
            using var cmd = _db.CreateCommand();
            sql.Append(" LEFT JOIN telegram_control_messages ctrl ON ctrl.chat_id = m.chat_id AND ctrl.message_id = m.message_id");
            sql.Append(" WHERE m.chat_id = $cid AND ctrl.message_id IS NULL");
            cmd.Parameters.AddWithValue("$cid", query.ChatId);

            if (!query.IncludeDeleted) sql.Append(" AND m.is_deleted = 0");
            if (query.SenderId.HasValue)
            {
                sql.Append(" AND m.sender_id = $sid");
                cmd.Parameters.AddWithValue("$sid", query.SenderId.Value);
            }
            if (!string.IsNullOrWhiteSpace(query.SenderFilter))
            {
                var sf = query.SenderFilter.Trim();
                if (long.TryParse(sf, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedSid))
                {
                    sql.Append(" AND m.sender_id = $sfId");
                    cmd.Parameters.AddWithValue("$sfId", parsedSid);
                }
                else if (sf.StartsWith('@'))
                {
                    sql.Append(" AND m.username = $sfUser COLLATE NOCASE");
                    cmd.Parameters.AddWithValue("$sfUser", sf[1..]);
                }
                else
                {
                    sql.Append(" AND (m.display_name LIKE $sfLike ESCAPE '\\' OR EXISTS (SELECT 1 FROM aliases a WHERE a.chat_id = m.chat_id AND a.user_id = m.sender_id AND a.alias = $sfAlias))");
                    cmd.Parameters.AddWithValue("$sfLike", $"%{EscapeLike(sf)}%");
                    cmd.Parameters.AddWithValue("$sfAlias", sf);
                }
            }
            if (query.SinceUnix.HasValue)
            {
                sql.Append(" AND m.date >= $since");
                cmd.Parameters.AddWithValue("$since", query.SinceUnix.Value);
            }
            if (query.UntilUnix.HasValue)
            {
                sql.Append(" AND m.date <= $until");
                cmd.Parameters.AddWithValue("$until", query.UntilUnix.Value);
            }
            if (query.BeforeMessageId.HasValue)
            {
                sql.Append(" AND m.message_id < $before");
                cmd.Parameters.AddWithValue("$before", query.BeforeMessageId.Value);
            }
            if (query.AfterMessageId.HasValue)
            {
                sql.Append(" AND m.message_id > $after");
                cmd.Parameters.AddWithValue("$after", query.AfterMessageId.Value);
            }
            if (query.ReplyToMessageId.HasValue)
            {
                sql.Append(" AND m.reply_to_message_id = $replyTo");
                cmd.Parameters.AddWithValue("$replyTo", query.ReplyToMessageId.Value);
            }
            if (query.HasMedia is { } hm)
                sql.Append(hm ? " AND m.media IS NOT NULL" : " AND m.media IS NULL");

            if (!string.IsNullOrWhiteSpace(query.TextContains))
            {
                var term = query.TextContains.Trim();
                // FTS5 trigram 仅覆盖 >= 3 字符词；短词回退 ESCAPE LIKE（jingmei 经验）
                if (term.Length >= 3)
                {
                    sql.Append(" AND m.rowid IN (SELECT rowid FROM messages_fts WHERE messages_fts MATCH $fts)");
                    cmd.Parameters.AddWithValue("$fts", $"\"{term.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");
                }
                else
                {
                    sql.Append(" AND (m.text LIKE $like ESCAPE '\\' OR m.caption LIKE $like ESCAPE '\\')");
                    cmd.Parameters.AddWithValue("$like", $"%{EscapeLike(term)}%");
                }
            }

            // 数值型 message_id 排序（修复 TEXT 字典序 bug）
            sql.Append(query.AfterMessageId.HasValue && !query.BeforeMessageId.HasValue
                ? " ORDER BY m.message_id ASC LIMIT $lim"
                : " ORDER BY m.message_id DESC LIMIT $lim");
            cmd.Parameters.AddWithValue("$lim", limit + 1);
            cmd.CommandText = sql.ToString();

            var rows = new List<ArchivedMessageRow>(limit + 1);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add(ReadMessageRow(reader));

            var hasMore = rows.Count > limit;
            if (hasMore) rows.RemoveAt(limit);
            long? nextBefore = null, nextAfter = null;
            if (hasMore && rows.Count > 0)
            {
                if (query.AfterMessageId.HasValue && !query.BeforeMessageId.HasValue)
                    nextAfter = rows[^1].MessageId;
                else
                    nextBefore = rows[^1].MessageId;
            }
            return new ArchiveQueryResult(rows, nextBefore, nextAfter);
        }
    }

    public int RunRetention(int rawUpdateRetentionDays)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var now = _now().ToUnixTimeSeconds();
            var cutoff = now - Math.Max(1, rawUpdateRetentionDays) * 86_400L;
            var expiredCbCutoff = now - 86_400L; // 过期回调按钮保留 24 小时用于友好提示
            using var tx = _db.BeginTransaction();
            var deleted = ExecuteNonQuery(tx,
                "DELETE FROM raw_updates WHERE received_at < $cut AND update_id NOT IN (SELECT update_id FROM pending_telegram_dispatch)",
                ("$cut", cutoff));
            deleted += ExecuteNonQuery(tx, "DELETE FROM failed_updates WHERE failed_at < $cut", ("$cut", cutoff));
            deleted += ExecuteNonQuery(tx, "DELETE FROM outbound_ledger WHERE created_at < $cut", ("$cut", cutoff));
            deleted += ExecuteNonQuery(tx, "DELETE FROM button_callbacks WHERE expires_at IS NOT NULL AND expires_at < $cut", ("$cut", expiredCbCutoff));
            tx.Commit();
            return deleted;
        }
    }

    private IngestOutcome UpsertMessageLocked(SqliteTransaction tx, TelegramNormalizedEvent ev, bool isEdit)
    {
        if (ev.Media is not null && !string.IsNullOrEmpty(ev.Media.FileUniqueId))
        {
            ExecuteNonQuery(tx, """
                INSERT INTO media(file_unique_id, kind, mime, sticker_set, sticker_emoji)
                VALUES ($uid, $kind, $mime, $set, $emoji)
                ON CONFLICT(file_unique_id) DO UPDATE SET
                    mime = COALESCE(excluded.mime, media.mime),
                    sticker_set = COALESCE(excluded.sticker_set, media.sticker_set),
                    sticker_emoji = COALESCE(excluded.sticker_emoji, media.sticker_emoji)
                """,
                ("$uid", ev.Media.FileUniqueId), ("$kind", ev.Media.Kind), ("$mime", ev.Media.Mime),
                ("$set", ev.Media.StickerSet), ("$emoji", ev.Media.StickerEmoji));
            if (!string.IsNullOrEmpty(ev.Media.FileId))
                ExecuteNonQuery(tx, "INSERT OR IGNORE INTO media_file_ids(file_id, file_unique_id, bot_id) VALUES ($fid, $uid, $bid)",
                    ("$fid", ev.Media.FileId), ("$uid", ev.Media.FileUniqueId), ("$bid", _boundBotId));
            if (ev.Media.Kind == "sticker")
                ExecuteNonQuery(tx, "UPDATE media SET short_id = 's' || rowid WHERE file_unique_id = $uid AND short_id IS NULL",
                    ("$uid", ev.Media.FileUniqueId));
        }

        var entitiesJson = ev.Entities.Count > 0 ? JsonSerializer.Serialize(ev.Entities) : null;
        var mediaJson = ev.Media is not null ? JsonSerializer.Serialize(ev.Media) : null;
        var forwardJson = ev.ForwardOrigin is not null ? JsonSerializer.Serialize(ev.ForwardOrigin) : null;
        var replySnapJson = ev.Reply is { IsForumTopicRootSuppressed: false } ? JsonSerializer.Serialize(ev.Reply) : null;

        if (isEdit)
        {
            using var prev = _db.CreateCommand();
            prev.Transaction = tx;
            prev.CommandText = "SELECT text, caption, entities, rich_message, edit_date FROM messages WHERE chat_id = $cid AND message_id = $mid";
            prev.Parameters.AddWithValue("$cid", ev.ChatId);
            prev.Parameters.AddWithValue("$mid", ev.MessageId);
            using var reader = prev.ExecuteReader();
            if (reader.Read())
            {
                var pText = reader.IsDBNull(0) ? null : reader.GetString(0);
                var pCap = reader.IsDBNull(1) ? null : reader.GetString(1);
                var pEnt = reader.IsDBNull(2) ? null : reader.GetString(2);
                var pRich = reader.IsDBNull(3) ? null : reader.GetString(3);
                long? pEditDate = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                reader.Close();

                var unchanged = pText == ev.Text && pCap == ev.Caption && pEnt == entitiesJson && pRich == ev.RichMessageJson;
                if (pEditDate.HasValue && ev.EditDateUnix.HasValue &&
                    (ev.EditDateUnix.Value < pEditDate.Value || (ev.EditDateUnix.Value == pEditDate.Value && unchanged)))
                    return new IngestOutcome(IngestOutcomeKind.Duplicate, ev.ChatId, ev.MessageId);

                ExecuteNonQuery(tx, """
                    UPDATE messages SET
                        text = $text, caption = $cap, entities = $ent, rich_message = $rich,
                        reply_snapshot = COALESCE(reply_snapshot, $rsnap), edit_date = $edate
                    WHERE chat_id = $cid AND message_id = $mid
                    """,
                    ("$text", ev.Text), ("$cap", ev.Caption), ("$ent", entitiesJson), ("$rich", ev.RichMessageJson),
                    ("$rsnap", replySnapJson), ("$edate", ev.EditDateUnix), ("$cid", ev.ChatId), ("$mid", ev.MessageId));
                return new IngestOutcome(IngestOutcomeKind.Edited, ev.ChatId, ev.MessageId);
            }
            reader.Close();
        }

        var inserted = ExecuteNonQuery(tx, """
            INSERT OR IGNORE INTO messages(
                chat_id, message_id, date, thread_id, is_topic_message,
                sender_id, display_name, username, sender_tag, sender_chat, is_bot,
                text, caption, entities, rich_message,
                reply_to_message_id, reply_to_sender_id, reply_snapshot,
                quote, forward_origin, edit_date, media, media_group_id, is_deleted)
            VALUES (
                $cid, $mid, $date, $tid, $istopic,
                $sid, $dname, $uname, $stag, $schat, $isbot,
                $text, $cap, $ent, $rich,
                $rid, $rsid, $rsnap,
                $quote, $fwd, $edate, $media, $mgid, 0)
            """,
            ("$cid", ev.ChatId), ("$mid", ev.MessageId), ("$date", ev.DateUnix),
            ("$tid", ev.ThreadId), ("$istopic", ev.IsTopicMessage ? 1 : 0),
            ("$sid", ev.SenderId), ("$dname", ev.SenderDisplayName), ("$uname", ev.SenderUsername),
            ("$stag", ev.SenderTag), ("$schat", ev.SenderChatJson), ("$isbot", ev.IsBot ? 1 : 0),
            ("$text", ev.Text), ("$cap", ev.Caption), ("$ent", entitiesJson), ("$rich", ev.RichMessageJson),
            ("$rid", ev.Reply is { IsForumTopicRootSuppressed: false, ExternalKey: null } ? ev.Reply.MessageId : null),
            ("$rsid", ev.Reply is { IsForumTopicRootSuppressed: false, ExternalKey: null } ? ev.Reply.SenderId : null),
            ("$rsnap", replySnapJson), ("$quote", ev.QuoteJson), ("$fwd", forwardJson),
            ("$edate", ev.EditDateUnix), ("$media", mediaJson), ("$mgid", ev.MediaGroupId));

        if (inserted > 0)
            return new IngestOutcome(IngestOutcomeKind.Inserted, ev.ChatId, ev.MessageId);

        if (replySnapJson is not null)
            ExecuteNonQuery(tx, "UPDATE messages SET reply_snapshot = $rsnap WHERE chat_id = $cid AND message_id = $mid AND reply_snapshot IS NULL",
                ("$rsnap", replySnapJson), ("$cid", ev.ChatId), ("$mid", ev.MessageId));

        return new IngestOutcome(IngestOutcomeKind.Duplicate, ev.ChatId, ev.MessageId);
    }

    private void UpsertTopicLocked(SqliteTransaction tx, long chatId, long threadId, string name, string? icon, bool clearedIcon, long nowUnix)
    {
        ExecuteNonQuery(tx, """
            INSERT INTO topics(chat_id, thread_id, name, icon_custom_emoji_id, updated_at)
            VALUES ($cid, $tid, $name, $icon, $at)
            ON CONFLICT(chat_id, thread_id) DO UPDATE SET
                name = COALESCE(excluded.name, topics.name),
                icon_custom_emoji_id = CASE WHEN $cleared = 1 THEN NULL ELSE COALESCE(excluded.icon_custom_emoji_id, topics.icon_custom_emoji_id) END,
                updated_at = excluded.updated_at
            """,
            ("$cid", chatId), ("$tid", threadId), ("$name", name), ("$icon", icon), ("$cleared", clearedIcon ? 1 : 0), ("$at", nowUnix));
    }

    private void AdvanceOffsetLocked(SqliteTransaction tx, long nextOffset, long nowUnix)
    {
        var prevRaw = GetStateLocked("update_offset", tx);
        if (long.TryParse(prevRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prev) && nextOffset <= prev)
            return;
        SetStateLocked(tx, "update_offset", nextOffset.ToString(CultureInfo.InvariantCulture));
        SetStateLocked(tx, "update_offset_at", nowUnix.ToString(CultureInfo.InvariantCulture));
    }

    private string? GetStateLocked(string key, SqliteTransaction? tx = null)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM bot_state WHERE key = $k LIMIT 1";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SetStateDirect(string key, string value)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO bot_state(key, value) VALUES ($k, $v)";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private void SetStateLocked(SqliteTransaction tx, string key, string value) =>
        ExecuteNonQuery(tx, "INSERT OR REPLACE INTO bot_state(key, value) VALUES ($k, $v)", ("$k", key), ("$v", value));

    private int ExecuteNonQuery(SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private const string SelectMessageSql = """
        SELECT m.chat_id, m.message_id, m.date, m.thread_id, m.is_topic_message,
               m.sender_id, m.display_name, m.username, m.sender_tag, m.sender_chat, m.is_bot,
               m.text, m.caption, m.entities, m.rich_message,
               m.reply_to_message_id, m.reply_to_sender_id, m.reply_snapshot,
               m.quote, m.forward_origin, m.edit_date, m.media, m.media_group_id, m.is_deleted
        FROM messages m
        """;

    private static ArchivedMessageRow ReadMessageRow(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetInt64(2),
        r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt64(4) != 0,
        r.IsDBNull(5) ? null : r.GetInt64(5),
        r.IsDBNull(6) ? null : r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7),
        r.IsDBNull(8) ? null : r.GetString(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.GetInt64(10) != 0,
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12),
        r.IsDBNull(13) ? null : r.GetString(13),
        r.IsDBNull(14) ? null : r.GetString(14),
        r.IsDBNull(15) ? null : r.GetInt64(15),
        r.IsDBNull(16) ? null : r.GetInt64(16),
        r.IsDBNull(17) ? null : r.GetString(17),
        r.IsDBNull(18) ? null : r.GetString(18),
        r.IsDBNull(19) ? null : r.GetString(19),
        r.IsDBNull(20) ? null : r.GetInt64(20),
        r.IsDBNull(21) ? null : r.GetString(21),
        r.IsDBNull(22) ? null : r.GetString(22),
        r.GetInt64(23) != 0);

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private void ApplySchema()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS raw_updates (
                update_id INTEGER PRIMARY KEY,
                received_at INTEGER NOT NULL,
                json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_raw_updates_received_at ON raw_updates(received_at);

            CREATE TABLE IF NOT EXISTS failed_updates (
                update_id INTEGER PRIMARY KEY,
                failed_at INTEGER NOT NULL,
                error_type TEXT NOT NULL,
                json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS telegram_control_messages (
                chat_id INTEGER NOT NULL,
                message_id INTEGER NOT NULL,
                PRIMARY KEY (chat_id, message_id)
            );

            CREATE TABLE IF NOT EXISTS pending_telegram_dispatch (
                update_id INTEGER PRIMARY KEY REFERENCES raw_updates(update_id),
                kind TEXT NOT NULL CHECK (kind IN ('inserted', 'edited', 'reaction', 'service')),
                chat_id INTEGER NOT NULL,
                message_id INTEGER NOT NULL,
                received_at_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                chat_id INTEGER NOT NULL,
                message_id INTEGER NOT NULL,
                date INTEGER NOT NULL,
                thread_id INTEGER,
                is_topic_message INTEGER NOT NULL DEFAULT 0,
                sender_id INTEGER,
                display_name TEXT,
                username TEXT,
                sender_tag TEXT,
                sender_chat TEXT,
                is_bot INTEGER NOT NULL DEFAULT 0,
                text TEXT,
                caption TEXT,
                entities TEXT,
                rich_message TEXT,
                reply_to_message_id INTEGER,
                reply_to_sender_id INTEGER,
                reply_snapshot TEXT,
                quote TEXT,
                forward_origin TEXT,
                edit_date INTEGER,
                media TEXT,
                media_group_id TEXT,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (chat_id, message_id)
            );
            CREATE INDEX IF NOT EXISTS idx_messages_media_identity
                ON messages(CAST(json_extract(media, '$.FileUniqueId') AS TEXT)) WHERE media IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_messages_chat_sender_id
                ON messages(chat_id, sender_id, message_id) WHERE sender_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_messages_chat_reply_to
                ON messages(chat_id, reply_to_message_id, message_id) WHERE reply_to_message_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_messages_chat_date
                ON messages(chat_id, date, message_id);

            CREATE TABLE IF NOT EXISTS media (
                file_unique_id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                mime TEXT,
                local_path TEXT,
                vision TEXT,
                sticker_set TEXT,
                sticker_emoji TEXT,
                short_id TEXT UNIQUE,
                sha256 TEXT
            );
            CREATE TABLE IF NOT EXISTS media_file_ids (
                file_id TEXT PRIMARY KEY,
                file_unique_id TEXT NOT NULL,
                bot_id INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_media_file_ids_unique ON media_file_ids(file_unique_id);

            CREATE TABLE IF NOT EXISTS aliases (
                chat_id INTEGER NOT NULL,
                user_id INTEGER NOT NULL,
                alias TEXT NOT NULL,
                PRIMARY KEY (chat_id, user_id)
            );
            CREATE INDEX IF NOT EXISTS idx_aliases_chat_alias ON aliases(chat_id, alias);

            CREATE TABLE IF NOT EXISTS topics (
                chat_id INTEGER NOT NULL,
                thread_id INTEGER NOT NULL,
                name TEXT,
                icon_custom_emoji_id TEXT,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (chat_id, thread_id)
            );

            CREATE TABLE IF NOT EXISTS bot_state (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS outbound_ledger (
                turn_id TEXT NOT NULL,
                step_key TEXT NOT NULL,
                chat_id INTEGER NOT NULL,
                message_id INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                PRIMARY KEY (turn_id, step_key)
            );

            CREATE TABLE IF NOT EXISTS button_callbacks (
                token TEXT PRIMARY KEY,
                action_id TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                chat_id INTEGER NOT NULL,
                user_id INTEGER NOT NULL,
                expires_at INTEGER
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
                text, caption, content='messages', content_rowid='rowid', tokenize='trigram case_sensitive 0'
            );
            CREATE TRIGGER IF NOT EXISTS messages_fts_insert AFTER INSERT ON messages BEGIN
                INSERT INTO messages_fts(rowid, text, caption) VALUES (new.rowid, new.text, new.caption);
            END;
            CREATE TRIGGER IF NOT EXISTS messages_fts_delete AFTER DELETE ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, text, caption) VALUES ('delete', old.rowid, old.text, old.caption);
            END;
            CREATE TRIGGER IF NOT EXISTS messages_fts_update AFTER UPDATE OF text, caption ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, text, caption) VALUES ('delete', old.rowid, old.text, old.caption);
                INSERT INTO messages_fts(rowid, text, caption) VALUES (new.rowid, new.text, new.caption);
            END;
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
