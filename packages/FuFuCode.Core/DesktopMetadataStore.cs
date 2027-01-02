using Fumo.Kernel;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace FuFuCode.Core;

public sealed record ProjectRecord(string Id, string Path);
public sealed record SessionRecord(string Id, string ProjectId, string? FilePath, string? Name,
    bool WasActive, DateTimeOffset LastOpened, string? ParentSessionId = null, string? ForkEntryId = null,
    DateTimeOffset? ForkedAt = null, BackendId Backend = BackendId.NativeCSharp, string? BackendSessionId = null)
{
    /// <summary>True when this row was created by forking another managed session.</summary>
    public bool IsFork => ParentSessionId is not null;
}

public sealed record SessionImportRecord(
    string SessionId,
    string SourceAgent,
    string ExternalId,
    string BranchId,
    string SourcePath,
    string SourceFingerprint,
    string? OriginalWorkspace,
    string ImportMode,
    long ImportedEventSeq,
    DateTimeOffset ImportedUtc,
    string? SourceModel = null);

/// <summary>索引改挂的结果；FileClaimed 与 NotFound 必须区分，否则收养会把悬空行当成已修复。</summary>
internal enum SessionRepointOutcome
{
    Repointed,
    NotFound,
    FileClaimed,
}

/// <summary>共享的会话索引由更新版本写入。禁止旧客户端降级或重建该数据库。</summary>
public sealed class MetadataSchemaTooNewException(int version)
    : InvalidOperationException($"Metadata schema {version} is newer than this app.")
{
    public int Version { get; } = version;
}

/// <summary>项目与会话索引、草稿和通用偏好。对话历史以事件日志为准，不依赖旧版展示偏好。</summary>
public sealed class DesktopMetadataStore
{
    public const int SchemaVersion = 7;
    /// <summary>Read-only reports tolerate every schema that still has the session/project tables.</summary>
    public const int MinimumReadOnlySchemaVersion = 2;
    private readonly string _path;

    public DesktopMetadataStore(AppDataLayout layout)
    {
        layout.EnsureCreated();
        _path = layout.DatabasePath;
        Migrate();
    }

    public string DatabasePath => _path;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
            DefaultTimeout = 10
        }.ToString());
        connection.Open();
        try
        {
            using var pragmas = connection.CreateCommand();
            // journal_mode=WAL 是库文件级持久属性，在 Migrate() 中设置一次即可，避免每次短连接重复触发 WAL 头锁校验。
            pragmas.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
            pragmas.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Migrate()
    {
        var existed = File.Exists(_path) && new FileInfo(_path).Length > 0;
        using var connection = Open();
        using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteNonQuery();
        }
        using var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(versionCommand.ExecuteScalar());
        if (version > SchemaVersion) throw new MetadataSchemaTooNewException(version);
        if (version == SchemaVersion) return;
        if (existed)
        {
            var backup = _path + ".before-v" + SchemaVersion + "-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
            using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = backup, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            destination.Open();
            connection.BackupDatabase(destination);
        }
        using var tx = connection.BeginTransaction();
        if (version < 1)
        {
            Execute(connection, tx, """
                CREATE TABLE projects (
                  id TEXT PRIMARY KEY, path TEXT NOT NULL, path_key TEXT NOT NULL UNIQUE
                );
                CREATE TABLE sessions (
                  id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id),
                  file_path TEXT UNIQUE, name TEXT, was_active INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE drafts (
                  session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
                  text TEXT NOT NULL
                );
                CREATE TABLE preferences (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                """);
        }
        // A column may already exist while user_version still names an older schema, so every
        // step is applied only when it is actually missing.
        if (version < 2)
            AddColumn(connection, tx, "sessions", "last_opened_utc",
                "ALTER TABLE sessions ADD COLUMN last_opened_utc TEXT NOT NULL DEFAULT '1970-01-01T00:00:00+00:00';");
        if (version < 3)
        {
            // Fork lineage: a forked session keeps the parent row and records the entry it branched from.
            // No REFERENCES clause is added; validity is enforced in code so the migration stays portable.
            AddColumn(connection, tx, "sessions", "parent_session_id",
                "ALTER TABLE sessions ADD COLUMN parent_session_id TEXT;");
            AddColumn(connection, tx, "sessions", "fork_entry_id",
                "ALTER TABLE sessions ADD COLUMN fork_entry_id TEXT;");
            AddColumn(connection, tx, "sessions", "forked_at_utc",
                "ALTER TABLE sessions ADD COLUMN forked_at_utc TEXT;");
        }
        if (version < 4)
        {
            AddColumn(connection, tx, "sessions", "backend_id", "ALTER TABLE sessions ADD COLUMN backend_id TEXT NOT NULL DEFAULT 'pi';");
            AddColumn(connection, tx, "sessions", "backend_session_id", "ALTER TABLE sessions ADD COLUMN backend_session_id TEXT;");
        }
        if(version < 5) AddColumn(connection,tx,"projects","source_id","ALTER TABLE projects ADD COLUMN source_id TEXT REFERENCES projects(id)");
        if (version < 6)
        {
            Execute(connection, tx, """
                CREATE TABLE IF NOT EXISTS session_directories (
                  session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                  path TEXT NOT NULL,
                  path_key TEXT NOT NULL,
                  access TEXT NOT NULL DEFAULT 'rw',
                  alias TEXT,
                  added_utc TEXT NOT NULL,
                  PRIMARY KEY (session_id, path_key)
                );
                CREATE INDEX IF NOT EXISTS idx_session_directories_path_key ON session_directories(path_key);
                """);
        }
        if (version < 7)
        {
            Execute(connection, tx, """
                CREATE TABLE IF NOT EXISTS session_imports (
                  session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
                  source_agent TEXT NOT NULL,
                  external_id TEXT NOT NULL,
                  branch_id TEXT NOT NULL DEFAULT '',
                  source_path TEXT NOT NULL,
                  source_fingerprint TEXT NOT NULL,
                  original_workspace TEXT,
                  import_mode TEXT NOT NULL,
                  imported_event_seq INTEGER NOT NULL DEFAULT 0,
                  imported_utc TEXT NOT NULL,
                  source_model TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS idx_session_imports_origin
                  ON session_imports(source_agent, external_id, branch_id);
                CREATE INDEX IF NOT EXISTS idx_session_imports_source_agent
                  ON session_imports(source_agent);
                """);
        }
        Execute(connection, tx, $"PRAGMA user_version={SchemaVersion}");
        tx.Commit();
    }

    private static void AddColumn(SqliteConnection connection, SqliteTransaction tx, string table,
        string column, string sql)
    {
        using var probe = connection.CreateCommand();
        probe.Transaction = tx;
        probe.CommandText = $"PRAGMA table_info({table})";
        using var reader = probe.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
        Execute(connection, tx, sql);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public ProjectRecord GetOrCreateProject(string projectPath)
    {
        var full = AppDataLayout.NormalizeProjectPath(projectPath);
        var key = AppDataLayout.PathKey(full);
        using var connection = Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT OR IGNORE INTO projects(id,path,path_key) VALUES($id,$path,$key)";
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$path", full);
            command.Parameters.AddWithValue("$key", key);
            command.ExecuteNonQuery();
        }
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id,path FROM projects WHERE path_key=$key";
        select.Parameters.AddWithValue("$key", key);
        using var reader = select.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Project insertion failed.");
        return new ProjectRecord(reader.GetString(0), reader.GetString(1));
    }

    /// <summary>
    /// 以指定 id 登记项目（收养用）。id 必须沿用会话目录名，否则
    /// <c>SessionFilePath</c> 由项目 id 推导，历史仍然打不开。
    /// 该路径已有另一 id 的项目时返回 false，由调用方决定搬移。
    /// </summary>
    public bool TryInsertProjectWithId(string projectId, string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var full = AppDataLayout.NormalizeProjectPath(projectPath);
        var key = AppDataLayout.PathKey(full);
        using var connection = Open();
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM projects WHERE path_key=$key LIMIT 1";
            exists.Parameters.AddWithValue("$key", key);
            if (exists.ExecuteScalar() is not null) return false;
        }
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO projects(id,path,path_key) VALUES($id,$path,$key)";
        command.Parameters.AddWithValue("$id", projectId);
        command.Parameters.AddWithValue("$path", full);
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// 把已有会话行改挂到另一个项目并更新其文件路径（收养搬迁用）。
    /// 目标路径已被另一行占用时不做改动：宁可留着旧行，也不制造两条指向同一文件的记录。
    /// </summary>
    internal SessionRepointOutcome TryRepointSession(string sessionId, string projectId, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var full = Path.GetFullPath(filePath);
        using var connection = Open();
        using (var owner = connection.CreateCommand())
        {
            owner.CommandText = "SELECT id FROM sessions WHERE file_path=$file AND id<>$id LIMIT 1";
            owner.Parameters.AddWithValue("$file", full);
            owner.Parameters.AddWithValue("$id", sessionId);
            if (owner.ExecuteScalar() is not null) return SessionRepointOutcome.FileClaimed;
        }
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET project_id=$project, file_path=$file WHERE id=$id";
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$file", full);
        command.Parameters.AddWithValue("$id", sessionId);
        return command.ExecuteNonQuery() == 1
            ? SessionRepointOutcome.Repointed
            : SessionRepointOutcome.NotFound;
    }

    /// <summary>
    /// 目标路径是否已经属于另一条会话行。收养搬迁前先查，避免先把文件搬过去
    /// 再发现索引被占用，留下指向已搬走文件的悬挂行。
    /// </summary>
    internal bool IsSessionFileRegisteredToAnother(string filePath, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var connection = Open();
        using var owner = connection.CreateCommand();
        owner.CommandText = "SELECT id FROM sessions WHERE file_path=$file LIMIT 1";
        owner.Parameters.AddWithValue("$file", Path.GetFullPath(filePath));
        return owner.ExecuteScalar() is string ownerId &&
               !string.Equals(ownerId, sessionId, StringComparison.Ordinal);
    }

    /// <summary>单次查询列出全部已登记会话 ID（供启动期批量收养免去逐文件开关 SQLite）。</summary>
    public HashSet<string> ListSessionIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM sessions";
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>单次查询列出全部存在非空草稿的会话 ID（供启动期空会话清理批量查重）。</summary>
    public HashSet<string> ListDraftSessionIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id FROM drafts WHERE TRIM(text) <> ''";
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>收养一条会话：索引里没有同 id 的行时补一条。已存在时不动它（幂等）。</summary>
    public bool AdoptSession(string sessionId, string projectId, string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        using var connection = Open();
        using var guard = connection.CreateCommand();
        guard.CommandText = "SELECT 1 FROM sessions WHERE id=$id LIMIT 1";
        guard.Parameters.AddWithValue("$id", sessionId);
        if (guard.ExecuteScalar() is not null) return false;

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO sessions(id,project_id,file_path,name,last_opened_utc,was_active,backend_id,backend_session_id)
            VALUES($id,$project,$file,$name,$opened,0,'fumo',$id)
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$file", Path.GetFullPath(filePath));
        command.Parameters.AddWithValue("$name", (object?)DeriveSessionName(filePath) ?? DBNull.Value);
        command.Parameters.AddWithValue("$opened", DateTimeOffset.UtcNow.ToString("O"));
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>收养出来的会话名：取首条用户消息前 40 字，与新建会话时的自动命名保持一致。</summary>
    private static string? DeriveSessionName(string filePath)
    {
        try
        {
            // 必须用纯解析入口：LoadNativeMessages 遇到损坏文件会把文件改名成 .corrupt，
            // 而收养面对的正是来源不明的文件，不能因此毁掉用户唯一的副本。
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var messages = PersistentSessionManager.ParseNativeMessages(stream)?.Messages;
            if (messages is null) return null;
            foreach (var message in messages)
            {
                if (message.Role != Fumo.Kernel.PureAgentRole.User) continue;
                if (string.IsNullOrWhiteSpace(message.Content)) continue;
                if (message.Content.StartsWith("[预算提示]", StringComparison.Ordinal)) continue;
                if (Backend.NativeCSharpChatSession.IsBackgroundNotificationNote(message)) continue;
                if (Backend.NativeCSharpChatSession.IsContextDeltaNote(message)) continue;
                var text = message.Content.Trim();
                return text.Length <= 40 ? text : text[..40] + "…";
            }
        }
        catch
        {
            // 名字是装饰性的，读不出来就不填。
        }
        return null;
    }

    /// <summary>Registers the child of a fork. The parent row is kept so both branches stay reachable.</summary>
    public SessionRecord CreateForkSession(ProjectRecord project, string parentSessionId, string entryId, string? piSessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        var id = piSessionId ?? Guid.NewGuid().ToString("N");
        var opened = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions(id,project_id,name,last_opened_utc,parent_session_id,fork_entry_id,forked_at_utc,backend_id)
            SELECT $id,$project,s.name,$opened,$parent,$entry,$opened,s.backend_id FROM sessions AS s WHERE s.id=$parent
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$project", project.Id);
        command.Parameters.AddWithValue("$opened", opened.ToString("O"));
        command.Parameters.AddWithValue("$parent", parentSessionId);
        command.Parameters.AddWithValue("$entry", entryId);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Unknown parent session {parentSessionId}.");
        return new SessionRecord(id, project.Id, null, GetSession(parentSessionId).Name, false, opened,
            parentSessionId, entryId, opened, GetSession(parentSessionId).Backend);
    }

    /// <summary>Read-only project lookup. Listing sessions must never register a project as a side effect.</summary>
    public ProjectRecord? TryGetProject(string projectPath)
    {
        var full = AppDataLayout.NormalizeProjectPath(projectPath);
        return TryGetProjectByPathWithoutExistence(full);
    }

    /// <summary>按规范化路径查找已登记项目（不要求目录当前存在于磁盘上，供项目迁移/盘点使用）。</summary>
    public ProjectRecord? TryGetProjectByPathWithoutExistence(string projectPath)
    {
        var full = AppDataLayout.NormalizePathWithoutExistence(projectPath);
        using var connection = Open();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id,path FROM projects WHERE path_key=$key";
        select.Parameters.AddWithValue("$key", AppDataLayout.PathKey(full));
        using var reader = select.ExecuteReader();
        return reader.Read() ? new ProjectRecord(reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>按项目 ID 查找项目记录及其可选根项目 <c>source_id</c>。</summary>
    internal (ProjectRecord Project, string? SourceId)? TryGetProjectWithSource(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, path, source_id FROM projects WHERE id=$id";
        command.Parameters.AddWithValue("$id", projectId.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var sourceId = reader.IsDBNull(2) ? null : reader.GetString(2);
        return (new ProjectRecord(reader.GetString(0), reader.GetString(1)), sourceId);
    }

    internal (int DirectSessions, int ChildForkProjects) CountProjectChildren(string projectId)
    {
        using var connection = Open();
        using var sCmd = connection.CreateCommand();
        sCmd.CommandText = "SELECT COUNT(1) FROM sessions WHERE project_id=$id";
        sCmd.Parameters.AddWithValue("$id", projectId);
        var sessions = Convert.ToInt32(sCmd.ExecuteScalar());

        using var cCmd = connection.CreateCommand();
        cCmd.CommandText = "SELECT COUNT(1) FROM projects WHERE source_id=$id";
        cCmd.Parameters.AddWithValue("$id", projectId);
        var children = Convert.ToInt32(cCmd.ExecuteScalar());
        return (sessions, children);
    }

    internal int CountAdditionalDirectoryReferences(string projectPath)
    {
        var key = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(projectPath));
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM session_directories WHERE path_key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    internal sealed record ProjectDbRelocationSummary(
        int AdditionalDirectoryBindingsUpdated,
        int ForkProjectsUpdated,
        bool RecentProjectsUpdated,
        bool TrustPreserved);

    /// <summary>
    /// 在单个 SQLite 事务内原地更新项目路径（可选吸收同路径下的空占位项目行），
    /// 并同步更新附加目录引用（<c>session_directories</c>）与最近项目偏好（<c>app.recentProjects</c>）。
    /// </summary>
    internal ProjectDbRelocationSummary RelocateProjectInPlace(
        string projectId,
        string oldPath,
        string newPath,
        string? emptyTargetProjectIdToAbsorb)
    {
        var oldKey = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(oldPath));
        var newFull = AppDataLayout.NormalizeProjectPath(newPath);
        var newKey = AppDataLayout.PathKey(newFull);

        using var connection = Open();
        using var tx = connection.BeginTransaction();

        var trustPreserved = HasPreference(connection, tx, ProjectTrustState.PreferenceKey(projectId));
        if (!string.IsNullOrWhiteSpace(emptyTargetProjectIdToAbsorb))
        {
            // 复核目标行确实没有任何会话或分叉子项目，避免并发创建会话时被静默删除。
            using (var checkSessions = connection.CreateCommand())
            {
                checkSessions.Transaction = tx;
                checkSessions.CommandText = "SELECT COUNT(1) FROM sessions WHERE project_id=$id";
                checkSessions.Parameters.AddWithValue("$id", emptyTargetProjectIdToAbsorb);
                if (Convert.ToInt32(checkSessions.ExecuteScalar()) > 0)
                    throw new InvalidOperationException("目标项目在迁移期间新建了会话；如需合并请显式指定 --merge。");
            }
            using (var checkChildren = connection.CreateCommand())
            {
                checkChildren.Transaction = tx;
                checkChildren.CommandText = "SELECT COUNT(1) FROM projects WHERE source_id=$id";
                checkChildren.Parameters.AddWithValue("$id", emptyTargetProjectIdToAbsorb);
                if (Convert.ToInt32(checkChildren.ExecuteScalar()) > 0)
                    throw new InvalidOperationException("目标项目存在关联分叉子工作区；如需合并请显式指定 --merge。");
            }

            var targetTrustKey = ProjectTrustState.PreferenceKey(emptyTargetProjectIdToAbsorb);
            var sourceTrustKey = ProjectTrustState.PreferenceKey(projectId);
            if (!trustPreserved && ReadPreference(connection, tx, targetTrustKey) is { } targetTrust)
            {
                UpsertPreference(connection, tx, sourceTrustKey, targetTrust);
                trustPreserved = true;
            }
            DeletePreference(connection, tx, targetTrustKey);

            using var deleteTarget = connection.CreateCommand();
            deleteTarget.Transaction = tx;
            deleteTarget.CommandText = "DELETE FROM projects WHERE id=$id";
            deleteTarget.Parameters.AddWithValue("$id", emptyTargetProjectIdToAbsorb);
            deleteTarget.ExecuteNonQuery();
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE projects SET path=$path, path_key=$key WHERE id=$id";
            update.Parameters.AddWithValue("$path", newFull);
            update.Parameters.AddWithValue("$key", newKey);
            update.Parameters.AddWithValue("$id", projectId);
            if (update.ExecuteNonQuery() != 1)
                throw new KeyNotFoundException($"Unknown project {projectId}.");
        }

        var extraUpdated = RepointAdditionalDirectoriesInTransaction(connection, tx, oldKey, newFull, newKey);
        var recentUpdated = RewriteRecentProjectsInTransaction(connection, tx, oldKey, newFull);

        tx.Commit();
        return new ProjectDbRelocationSummary(extraUpdated, 0, recentUpdated, trustPreserved);
    }

    /// <summary>
    /// 在单个 SQLite 事务内将源项目（含其全部会话、分叉子项目与信任决定）合并到已有目标项目，
    /// 并同步更新附加目录引用与最近项目偏好。
    /// </summary>
    internal ProjectDbRelocationSummary MergeProjectIntoTarget(
        string oldProjectId,
        string targetProjectId,
        string oldPath,
        string newPath,
        IReadOnlyDictionary<string, string> remappedSessionFiles)
    {
        var oldKey = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(oldPath));
        var newFull = AppDataLayout.NormalizeProjectPath(newPath);
        var newKey = AppDataLayout.PathKey(newFull);

        using var connection = Open();
        using var tx = connection.BeginTransaction();

        foreach (var (sessionId, newFilePath) in remappedSessionFiles)
        {
            using var checkOwner = connection.CreateCommand();
            checkOwner.Transaction = tx;
            checkOwner.CommandText = "SELECT id FROM sessions WHERE file_path=$file AND id<>$id LIMIT 1";
            checkOwner.Parameters.AddWithValue("$file", newFilePath);
            checkOwner.Parameters.AddWithValue("$id", sessionId);
            if (checkOwner.ExecuteScalar() is not null)
                throw new IOException($"会话文件路径冲突：{newFilePath}");

            using var moveSession = connection.CreateCommand();
            moveSession.Transaction = tx;
            moveSession.CommandText = "UPDATE sessions SET project_id=$target, file_path=$file WHERE id=$id AND project_id=$old";
            moveSession.Parameters.AddWithValue("$target", targetProjectId);
            moveSession.Parameters.AddWithValue("$file", newFilePath);
            moveSession.Parameters.AddWithValue("$id", sessionId);
            moveSession.Parameters.AddWithValue("$old", oldProjectId);
            moveSession.ExecuteNonQuery();
        }

        // 其余未设置 file_path 的会话行也一并改挂到 targetProjectId。
        using (var moveRemaining = connection.CreateCommand())
        {
            moveRemaining.Transaction = tx;
            moveRemaining.CommandText = "UPDATE sessions SET project_id=$target WHERE project_id=$old";
            moveRemaining.Parameters.AddWithValue("$target", targetProjectId);
            moveRemaining.Parameters.AddWithValue("$old", oldProjectId);
            moveRemaining.ExecuteNonQuery();
        }

        int forksUpdated;
        using (var repointForks = connection.CreateCommand())
        {
            repointForks.Transaction = tx;
            repointForks.CommandText = "UPDATE projects SET source_id=$target WHERE source_id=$old";
            repointForks.Parameters.AddWithValue("$target", targetProjectId);
            repointForks.Parameters.AddWithValue("$old", oldProjectId);
            forksUpdated = repointForks.ExecuteNonQuery();
        }

        var oldTrustKey = ProjectTrustState.PreferenceKey(oldProjectId);
        var targetTrustKey = ProjectTrustState.PreferenceKey(targetProjectId);
        var targetHasTrust = HasPreference(connection, tx, targetTrustKey);
        var trustPreserved = targetHasTrust;
        if (!targetHasTrust && ReadPreference(connection, tx, oldTrustKey) is { } oldTrust)
        {
            UpsertPreference(connection, tx, targetTrustKey, oldTrust);
            trustPreserved = true;
        }
        DeletePreference(connection, tx, oldTrustKey);

        using (var deleteOld = connection.CreateCommand())
        {
            deleteOld.Transaction = tx;
            deleteOld.CommandText = "DELETE FROM projects WHERE id=$old";
            deleteOld.Parameters.AddWithValue("$old", oldProjectId);
            deleteOld.ExecuteNonQuery();
        }

        var extraUpdated = RepointAdditionalDirectoriesInTransaction(connection, tx, oldKey, newFull, newKey);
        var recentUpdated = RewriteRecentProjectsInTransaction(connection, tx, oldKey, newFull);

        tx.Commit();
        return new ProjectDbRelocationSummary(extraUpdated, forksUpdated, recentUpdated, trustPreserved);
    }

    /// <summary>
    /// 在单个 SQLite 事务内将单条会话改挂到新主项目（不影响旧项目与目标项目的其他会话）：
    /// 更新 sessions.project_id / file_path / last_opened_utc，清理目标路径原有的附加目录自绑定，
    /// 可选地将原主目录保留为附加目录。
    /// </summary>
    internal void SwitchSessionProject(
        string sessionId,
        string oldProjectId,
        string targetProjectId,
        string? newFilePath,
        string oldProjectPath,
        string targetProjectPath,
        bool keepOldAsAdditional)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldProjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProjectId);

        var oldFull = AppDataLayout.NormalizePathWithoutExistence(oldProjectPath);
        var oldKey = AppDataLayout.PathKey(oldFull);
        var targetFull = AppDataLayout.NormalizeProjectPath(targetProjectPath);
        var targetKey = AppDataLayout.PathKey(targetFull);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        using var connection = Open();
        using var tx = connection.BeginTransaction();

        if (!string.IsNullOrWhiteSpace(newFilePath))
        {
            using var checkOwner = connection.CreateCommand();
            checkOwner.Transaction = tx;
            checkOwner.CommandText = "SELECT id FROM sessions WHERE file_path=$file AND id<>$id LIMIT 1";
            checkOwner.Parameters.AddWithValue("$file", newFilePath);
            checkOwner.Parameters.AddWithValue("$id", sessionId);
            if (checkOwner.ExecuteScalar() is not null)
                throw new IOException($"目标项目已存在同路径会话文件：{newFilePath}");
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = """
                UPDATE sessions
                SET project_id=$target, file_path=$file, last_opened_utc=$now
                WHERE id=$id AND project_id=$old
                """;
            update.Parameters.AddWithValue("$target", targetProjectId);
            update.Parameters.AddWithValue("$file", (object?)newFilePath ?? DBNull.Value);
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$id", sessionId);
            update.Parameters.AddWithValue("$old", oldProjectId);
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException($"会话 {sessionId} 所属项目已变化或不存在，拒绝改挂。");
        }

        using (var pruneSelf = connection.CreateCommand())
        {
            pruneSelf.Transaction = tx;
            pruneSelf.CommandText = "DELETE FROM session_directories WHERE session_id=$id AND path_key=$targetKey";
            pruneSelf.Parameters.AddWithValue("$id", sessionId);
            pruneSelf.Parameters.AddWithValue("$targetKey", targetKey);
            pruneSelf.ExecuteNonQuery();
        }

        if (keepOldAsAdditional && !string.Equals(oldKey, targetKey, StringComparison.Ordinal))
        {
            using var insertOld = connection.CreateCommand();
            insertOld.Transaction = tx;
            insertOld.CommandText = """
                INSERT OR IGNORE INTO session_directories(session_id, path, path_key, access, alias, added_utc)
                VALUES($id, $path, $key, 'rw', NULL, $now)
                """;
            insertOld.Parameters.AddWithValue("$id", sessionId);
            insertOld.Parameters.AddWithValue("$path", oldFull);
            insertOld.Parameters.AddWithValue("$key", oldKey);
            insertOld.Parameters.AddWithValue("$now", now);
            insertOld.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static int RepointAdditionalDirectoriesInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        string oldKey,
        string newFull,
        string newKey)
    {
        var affectedSessions = new List<(string SessionId, string ProjectPathKey)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT d.session_id, p.path_key
                FROM session_directories AS d
                JOIN sessions AS s ON s.id = d.session_id
                JOIN projects AS p ON p.id = s.project_id
                WHERE d.path_key = $oldKey
                """;
            select.Parameters.AddWithValue("$oldKey", oldKey);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                affectedSessions.Add((reader.GetString(0), reader.GetString(1)));
        }

        var updated = 0;
        foreach (var (sessionId, primaryKey) in affectedSessions)
        {
            var isSelfBinding = string.Equals(primaryKey, newKey, StringComparison.Ordinal);
            var alreadyHasNew = false;
            if (!isSelfBinding)
            {
                using var check = connection.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT 1 FROM session_directories WHERE session_id=$sid AND path_key=$newKey LIMIT 1";
                check.Parameters.AddWithValue("$sid", sessionId);
                check.Parameters.AddWithValue("$newKey", newKey);
                alreadyHasNew = check.ExecuteScalar() is not null;
            }

            if (isSelfBinding || alreadyHasNew)
            {
                using var del = connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM session_directories WHERE session_id=$sid AND path_key=$oldKey";
                del.Parameters.AddWithValue("$sid", sessionId);
                del.Parameters.AddWithValue("$oldKey", oldKey);
                updated += del.ExecuteNonQuery();
            }
            else
            {
                using var upd = connection.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE session_directories SET path=$newPath, path_key=$newKey WHERE session_id=$sid AND path_key=$oldKey";
                upd.Parameters.AddWithValue("$newPath", newFull);
                upd.Parameters.AddWithValue("$newKey", newKey);
                upd.Parameters.AddWithValue("$sid", sessionId);
                upd.Parameters.AddWithValue("$oldKey", oldKey);
                updated += upd.ExecuteNonQuery();
            }
        }

        // 同时清理“原属于 oldPath 的会话此前把 newPath 绑为附加目录”在主目录迁至 newPath 后形成的冗余自绑定。
        using (var pruneSelf = connection.CreateCommand())
        {
            pruneSelf.Transaction = tx;
            pruneSelf.CommandText = """
                DELETE FROM session_directories
                WHERE path_key = $newKey
                  AND session_id IN (
                      SELECT s.id FROM sessions AS s
                      JOIN projects AS p ON p.id = s.project_id
                      WHERE p.path_key = $newKey
                  )
                """;
            pruneSelf.Parameters.AddWithValue("$newKey", newKey);
            pruneSelf.ExecuteNonQuery();
        }
        return updated;
    }

    private static bool RewriteRecentProjectsInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        string oldKey,
        string newFull)
    {
        const string recentKey = "app.recentProjects";
        var raw = ReadPreference(connection, tx, recentKey);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        List<string>? items;
        try { items = System.Text.Json.JsonSerializer.Deserialize<List<string>>(raw); }
        catch (System.Text.Json.JsonException) { return false; }
        if (items is null || items.Count == 0) return false;

        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rewritten = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            string normalized;
            try { normalized = AppDataLayout.NormalizePathWithoutExistence(item); }
            catch { normalized = item; }
            var key = AppDataLayout.PathKey(normalized);
            string effective;
            if (string.Equals(key, oldKey, StringComparison.Ordinal))
            {
                effective = newFull;
                key = AppDataLayout.PathKey(newFull);
                changed = true;
            }
            else
            {
                effective = item;
            }
            if (seen.Add(key)) rewritten.Add(effective);
            else changed = true;
        }

        if (!changed) return false;
        UpsertPreference(connection, tx, recentKey, System.Text.Json.JsonSerializer.Serialize(rewritten));
        return true;
    }

    private static bool HasPreference(SqliteConnection connection, SqliteTransaction tx, string key) =>
        ReadPreference(connection, tx, key) is not null;

    private static string? ReadPreference(SqliteConnection connection, SqliteTransaction tx, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM preferences WHERE key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void UpsertPreference(SqliteConnection connection, SqliteTransaction tx, string key, string value)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO preferences(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    private static void DeletePreference(SqliteConnection connection, SqliteTransaction tx, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM preferences WHERE key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    public SessionRecord CreateSession(ProjectRecord project, string? name = null, BackendId backend = BackendId.NativeCSharp)
    {
        var id = Guid.NewGuid().ToString("N");
        var opened = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO sessions(id,project_id,name,last_opened_utc,backend_id) VALUES($id,$project,$name,$opened,$backend)";
        command.Parameters.AddWithValue("$backend", BackendCapabilities.StorageId(backend));
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$project", project.Id);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$opened", opened.ToString("O"));
        command.ExecuteNonQuery();
        return new SessionRecord(id, project.Id, null, name, false, opened, Backend: backend);
    }

    public ProjectRecord GetProject(string projectId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,path FROM projects WHERE id=$id";
        command.Parameters.AddWithValue("$id", projectId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new KeyNotFoundException($"Unknown project {projectId}.");
        return new ProjectRecord(reader.GetString(0), reader.GetString(1));
    }

    /// <summary>
    /// 判断指定项目（或沿 <c>source_id</c> 追溯的根项目）是否归属目标工程路径。
    /// 与 <see cref="ListSessions"/> 保持一致：父工程下挂的子工作区会话同样可被父工程路径查询、导出或删除。
    /// </summary>
    public bool BelongsToProject(string projectId, string projectPath)
    {
        var targetKey = AppDataLayout.PathKey(AppDataLayout.NormalizeProjectPath(projectPath));
        using var connection = Open();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var currentId = projectId;
        while (!string.IsNullOrEmpty(currentId) && visited.Add(currentId))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path_key, source_id FROM projects WHERE id=$id";
            command.Parameters.AddWithValue("$id", currentId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return false;
            if (!reader.IsDBNull(0) && string.Equals(reader.GetString(0), targetKey, StringComparison.Ordinal))
                return true;
            currentId = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        return false;
    }

    public IReadOnlyList<ProjectRecord> ListProjects()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,path FROM projects WHERE source_id IS NULL ORDER BY path COLLATE NOCASE";
        using var reader = command.ExecuteReader();
        var projects = new List<ProjectRecord>();
        while (reader.Read()) projects.Add(new(reader.GetString(0), reader.GetString(1)));
        return projects;
    }

    public SessionRecord GetSession(string sessionId)
    {
        return TryGetSession(sessionId) ?? throw new KeyNotFoundException($"Unknown session {sessionId}.");
    }

    public SessionRecord? TryGetSession(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSessions + " WHERE id=$id";
        command.Parameters.AddWithValue("$id", sessionId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSession(reader) : null;
    }

    public IReadOnlyList<SessionRecord> ListSessions(string projectId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSessions + " WHERE project_id=$project OR project_id IN (SELECT id FROM projects WHERE source_id=$project) ORDER BY last_opened_utc DESC";
        command.Parameters.AddWithValue("$project", projectId);
        using var reader = command.ExecuteReader();
        var sessions = new List<SessionRecord>();
        while (reader.Read()) sessions.Add(ReadSession(reader));
        return sessions;
    }

    /// <summary>Lists sessions across all projects, most recently opened first.</summary>
    public IReadOnlyList<SessionRecord> ListAllSessions()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSessions + " ORDER BY last_opened_utc DESC";
        using var reader = command.ExecuteReader();
        var sessions = new List<SessionRecord>();
        while (reader.Read()) sessions.Add(ReadSession(reader));
        return sessions;
    }

    public void TouchSession(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET last_opened_utc=$opened WHERE id=$id";
        command.Parameters.AddWithValue("$opened", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", sessionId);
        command.ExecuteNonQuery();
    }

    private const string SelectSessions =
        "SELECT id,project_id,file_path,name,was_active,last_opened_utc,parent_session_id,fork_entry_id,forked_at_utc,backend_id,backend_session_id FROM sessions";

    internal void BindChatView(string id,string path,string sourceId)
    {
        using var db=Open(); using var cmd=db.CreateCommand();
        cmd.CommandText="UPDATE projects SET path=$p,path_key=$k,source_id=$s WHERE id=$id AND id<>$s";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$p",path);cmd.Parameters.AddWithValue("$k",AppDataLayout.PathKey(path));cmd.Parameters.AddWithValue("$s",sourceId);
        if(cmd.ExecuteNonQuery()!=1)throw new IOException("无法绑定 Chat 分叉身份。");
    }

    private static SessionRecord ReadSession(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4) != 0,
        DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind), BackendCapabilities.Parse(reader.GetString(9)),
        reader.IsDBNull(10) ? null : reader.GetString(10));

    public void BindBackendSession(string sessionId, string backendSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendSessionId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET backend_session_id=$backend WHERE id=$id AND (backend_session_id IS NULL OR backend_session_id=$backend)";
        command.Parameters.AddWithValue("$backend", backendSessionId);
        command.Parameters.AddWithValue("$id", sessionId);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Backend session identity cannot change.");
    }

    public void UpdateSessionFile(string sessionId, string path)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET file_path=$path,last_opened_utc=$opened WHERE id=$id";
        command.Parameters.AddWithValue("$path", Path.GetFullPath(path));
        command.Parameters.AddWithValue("$opened", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", sessionId);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException(sessionId);
    }

    public void SetSessionActive(string sessionId, bool active)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET was_active=$active WHERE id=$id";
        command.Parameters.AddWithValue("$active", active ? 1 : 0);
        command.Parameters.AddWithValue("$id", sessionId);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException(sessionId);
    }

    public void SetSessionName(string sessionId, string name)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET name=$name WHERE id=$id";
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$id", sessionId);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException(sessionId);
    }

    /// <summary>
    /// 回填会话的真实活动时间。导入外部历史时用转录自身的最后时间戳，
    /// 而不是“导入这一刻”，否则一堆历史会话会挤在列表最前面冒充新会话。
    /// </summary>
    public void SetSessionLastOpened(string sessionId, DateTimeOffset opened)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET last_opened_utc=$opened WHERE id=$id";
        command.Parameters.AddWithValue("$opened", opened.ToString("O"));
        command.Parameters.AddWithValue("$id", sessionId);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException(sessionId);
    }

    // Only SessionDeletion may remove metadata; it holds the session lease and validates its file first.
    internal void DeleteSession(SessionRecord expected)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE id=$id AND project_id=$project AND file_path IS $path";
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$project", expected.ProjectId);
        command.Parameters.AddWithValue("$path", (object?)expected.FilePath ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Session metadata changed during deletion.");
    }

    public void SetDraft(string sessionId, string text)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO drafts(session_id,text) VALUES($id,$text) ON CONFLICT(session_id) DO UPDATE SET text=excluded.text";
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$text", text);
        command.ExecuteNonQuery();
    }

    public string? GetDraft(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT text FROM drafts WHERE session_id=$id";
        command.Parameters.AddWithValue("$id", sessionId);
        return command.ExecuteScalar() as string;
    }

    public void SetPreference(string key, string value)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO preferences(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    public string? GetPreference(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM preferences WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public IReadOnlyDictionary<string, string> GetPreferencesByPrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        using var connection = Open();
        using var command = connection.CreateCommand();
        if (prefix.Length == 0)
        {
            command.CommandText = "SELECT key, value FROM preferences";
        }
        else if (prefix[^1] < char.MaxValue)
        {
            var upper = prefix[..^1] + (char)(prefix[^1] + 1);
            command.CommandText = "SELECT key, value FROM preferences WHERE key >= $prefix AND key < $upper";
            command.Parameters.AddWithValue("$prefix", prefix);
            command.Parameters.AddWithValue("$upper", upper);
        }
        else
        {
            command.CommandText = "SELECT key, value FROM preferences WHERE substr(key, 1, $len) = $prefix";
            command.Parameters.AddWithValue("$len", prefix.Length);
            command.Parameters.AddWithValue("$prefix", prefix);
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    // ── 会话附加目录绑定（Schema v6） ─────────────────────────────────

    public IReadOnlyList<SessionDirectoryBinding> ListSessionDirectories(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT path, access, alias
            FROM session_directories
            WHERE session_id=$id
            ORDER BY added_utc ASC, rowid ASC
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        using var reader = command.ExecuteReader();
        var list = new List<SessionDirectoryBinding>();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            var access = SessionDirectoryBinding.TryParseAccess(reader.IsDBNull(1) ? null : reader.GetString(1), out var parsed)
                ? parsed
                : SessionDirectoryAccess.ReadWrite;
            var alias = reader.IsDBNull(2) ? null : reader.GetString(2);
            list.Add(new SessionDirectoryBinding(path, access, alias));
        }
        return list;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<SessionDirectoryBinding>> ListSessionDirectoriesMap(IEnumerable<string> sessionIds)
    {
        var ids = sessionIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var map = new Dictionary<string, IReadOnlyList<SessionDirectoryBinding>>(StringComparer.Ordinal);
        if (ids.Length == 0) return map;

        using var connection = Open();
        var grouped = new Dictionary<string, List<SessionDirectoryBinding>>(StringComparer.Ordinal);
        const int chunkSize = 200;
        for (var offset = 0; offset < ids.Length; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, ids.Length - offset);
            using var command = connection.CreateCommand();
            var placeholders = new string[count];
            for (var i = 0; i < count; i++)
            {
                var paramName = "$id" + i;
                placeholders[i] = paramName;
                command.Parameters.AddWithValue(paramName, ids[offset + i]);
            }
            command.CommandText = $"""
                SELECT session_id, path, access, alias
                FROM session_directories
                WHERE session_id IN ({string.Join(",", placeholders)})
                ORDER BY added_utc ASC, rowid ASC
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var sid = reader.GetString(0);
                var path = reader.GetString(1);
                var access = SessionDirectoryBinding.TryParseAccess(reader.IsDBNull(2) ? null : reader.GetString(2), out var parsed)
                    ? parsed
                    : SessionDirectoryAccess.ReadWrite;
                var alias = reader.IsDBNull(3) ? null : reader.GetString(3);
                if (!grouped.TryGetValue(sid, out var list))
                {
                    list = [];
                    grouped[sid] = list;
                }
                list.Add(new SessionDirectoryBinding(path, access, alias));
            }
        }

        foreach (var pair in grouped)
            map[pair.Key] = pair.Value;
        return map;
    }

    public void SetSessionDirectories(string sessionId, IReadOnlyList<SessionDirectoryBinding> bindings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(bindings);
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var del = connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM session_directories WHERE session_id=$id";
            del.Parameters.AddWithValue("$id", sessionId);
            del.ExecuteNonQuery();
        }
        var baseUtc = DateTimeOffset.UtcNow;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in bindings)
        {
            if (string.IsNullOrWhiteSpace(item.Path)) continue;
            var full = AppDataLayout.NormalizeProjectPath(item.Path);
            var key = AppDataLayout.PathKey(full);
            if (!seen.Add(key)) continue;
            using var ins = connection.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO session_directories(session_id, path, path_key, access, alias, added_utc)
                VALUES($id, $path, $key, $access, $alias, $added)
                """;
            ins.Parameters.AddWithValue("$id", sessionId);
            ins.Parameters.AddWithValue("$path", full);
            ins.Parameters.AddWithValue("$key", key);
            ins.Parameters.AddWithValue("$access", item.AccessCode);
            ins.Parameters.AddWithValue("$alias", string.IsNullOrWhiteSpace(item.Alias) ? DBNull.Value : item.Alias.Trim());
            ins.Parameters.AddWithValue("$added", baseUtc.AddTicks(index++).ToString("O"));
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void AddSessionDirectory(string sessionId, SessionDirectoryBinding binding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(binding);
        var full = AppDataLayout.NormalizeProjectPath(binding.Path);
        var key = AppDataLayout.PathKey(full);
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_directories(session_id, path, path_key, access, alias, added_utc)
            VALUES($id, $path, $key, $access, $alias, $added)
            ON CONFLICT(session_id, path_key) DO UPDATE SET
                path = excluded.path,
                access = excluded.access,
                alias = COALESCE(excluded.alias, session_directories.alias)
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$path", full);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$access", binding.AccessCode);
        cmd.Parameters.AddWithValue("$alias", string.IsNullOrWhiteSpace(binding.Alias) ? DBNull.Value : binding.Alias.Trim());
        cmd.Parameters.AddWithValue("$added", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public bool RemoveSessionDirectory(string sessionId, string pathOrAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (string.IsNullOrWhiteSpace(pathOrAlias)) return false;
        var trimmed = pathOrAlias.Trim();
        using var connection = Open();

        using (var byAlias = connection.CreateCommand())
        {
            byAlias.CommandText = "DELETE FROM session_directories WHERE session_id=$id AND alias IS NOT NULL AND lower(alias)=lower($alias)";
            byAlias.Parameters.AddWithValue("$id", sessionId);
            byAlias.Parameters.AddWithValue("$alias", trimmed);
            if (byAlias.ExecuteNonQuery() > 0) return true;
        }

        try
        {
            var full = AppDataLayout.NormalizeProjectPath(trimmed);
            var key = AppDataLayout.PathKey(full);
            using var byKey = connection.CreateCommand();
            byKey.CommandText = "DELETE FROM session_directories WHERE session_id=$id AND path_key=$key";
            byKey.Parameters.AddWithValue("$id", sessionId);
            byKey.Parameters.AddWithValue("$key", key);
            if (byKey.ExecuteNonQuery() > 0) return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }

        return false;
    }

    /// <summary>判断会话的主项目（含 source_id 根）或已绑定附加目录是否命中目标目录。</summary>
    public bool SessionContainsDirectory(string sessionId, string projectPath)
    {
        var session = TryGetSession(sessionId);
        if (session is null) return false;
        if (BelongsToProject(session.ProjectId, projectPath)) return true;
        var targetKey = AppDataLayout.PathKey(AppDataLayout.NormalizeProjectPath(projectPath));
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM session_directories WHERE session_id=$id AND path_key=$key LIMIT 1";
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$key", targetKey);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>返回所有通过附加目录绑定了目标路径的会话（不含仅作为主项目的会话）。</summary>
    public IReadOnlyList<SessionRecord> ListSessionsByAdditionalDirectory(string projectPath)
    {
        var targetKey = AppDataLayout.PathKey(AppDataLayout.NormalizeProjectPath(projectPath));
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectSessions + " WHERE id IN (SELECT session_id FROM session_directories WHERE path_key=$key) ORDER BY last_opened_utc DESC";
        command.Parameters.AddWithValue("$key", targetKey);
        using var reader = command.ExecuteReader();
        var sessions = new List<SessionRecord>();
        while (reader.Read()) sessions.Add(ReadSession(reader));
        return sessions;
    }

    private const string SelectSessionImports =
        "SELECT session_id, source_agent, external_id, branch_id, source_path, source_fingerprint, original_workspace, import_mode, imported_event_seq, imported_utc, source_model FROM session_imports";

    private static SessionImportRecord ReadSessionImport(SqliteDataReader reader) => new(
        SessionId: reader.GetString(0),
        SourceAgent: reader.GetString(1),
        ExternalId: reader.GetString(2),
        BranchId: reader.GetString(3),
        SourcePath: reader.GetString(4),
        SourceFingerprint: reader.GetString(5),
        OriginalWorkspace: reader.IsDBNull(6) ? null : reader.GetString(6),
        ImportMode: reader.GetString(7),
        ImportedEventSeq: reader.GetInt64(8),
        ImportedUtc: DateTimeOffset.TryParse(reader.GetString(9), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var utc) ? utc : DateTimeOffset.UnixEpoch,
        SourceModel: reader.IsDBNull(10) ? null : reader.GetString(10));

    public SessionImportRecord? GetSessionImport(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SelectSessionImports + " WHERE session_id=$id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", sessionId.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSessionImport(reader) : null;
    }

    public SessionImportRecord? FindSessionImport(string sourceAgent, string externalId, string branchId = "")
    {
        if (string.IsNullOrWhiteSpace(sourceAgent) || string.IsNullOrWhiteSpace(externalId)) return null;
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SelectSessionImports +
            " WHERE source_agent=$agent AND external_id=$ext AND branch_id=$branch LIMIT 1";
        cmd.Parameters.AddWithValue("$agent", sourceAgent.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$ext", externalId.Trim());
        cmd.Parameters.AddWithValue("$branch", branchId ?? "");
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSessionImport(reader) : null;
    }

    public IReadOnlyList<SessionImportRecord> ListSessionImports(string? sourceAgent = null)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        if (string.IsNullOrWhiteSpace(sourceAgent))
        {
            cmd.CommandText = SelectSessionImports + " ORDER BY imported_utc DESC";
        }
        else
        {
            cmd.CommandText = SelectSessionImports + " WHERE source_agent=$agent ORDER BY imported_utc DESC";
            cmd.Parameters.AddWithValue("$agent", sourceAgent.Trim().ToLowerInvariant());
        }
        using var reader = cmd.ExecuteReader();
        var list = new List<SessionImportRecord>();
        while (reader.Read()) list.Add(ReadSessionImport(reader));
        return list;
    }

    public Dictionary<string, SessionImportRecord> MapSessionImportsBySessionId()
    {
        var map = new Dictionary<string, SessionImportRecord>(StringComparer.Ordinal);
        foreach (var record in ListSessionImports())
            map[record.SessionId] = record;
        return map;
    }

    /// <summary>单事务原子登记全新导入会话及其外部溯源记录（可选：duplicate 副本写入时传 <paramref name="recordOrigin"/>=false 避免冲突唯一键，或由调用方带独立 branchId）。</summary>
    public void RegisterImportedSession(
        string sessionId,
        string projectId,
        string filePath,
        string? name,
        DateTimeOffset lastOpenedUtc,
        SessionImportRecord? importRecord)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullFile = Path.GetFullPath(filePath);
        using var connection = Open();
        using var tx = connection.BeginTransaction();

        using (var ins = connection.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO sessions(id,project_id,file_path,name,last_opened_utc,was_active,backend_id,backend_session_id)
                VALUES($id,$project,$file,$name,$opened,0,'fumo',$id)
                """;
            ins.Parameters.AddWithValue("$id", sessionId);
            ins.Parameters.AddWithValue("$project", projectId);
            ins.Parameters.AddWithValue("$file", fullFile);
            ins.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim());
            ins.Parameters.AddWithValue("$opened", lastOpenedUtc.ToUniversalTime().ToString("O"));
            ins.ExecuteNonQuery();
        }

        if (importRecord is not null)
            UpsertSessionImportCore(connection, tx, importRecord with { SessionId = sessionId });

        tx.Commit();
    }

    /// <summary>单事务原地更新已导入但尚未续聊的会话（保留用户自定义标题与附加目录绑定）。</summary>
    public void UpdateImportedSession(
        string sessionId,
        string projectId,
        string filePath,
        DateTimeOffset lastOpenedUtc,
        SessionImportRecord importRecord,
        string? fallbackName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(importRecord);
        var fullFile = Path.GetFullPath(filePath);
        using var connection = Open();
        using var tx = connection.BeginTransaction();

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE sessions
                SET project_id=$project,
                    file_path=$file,
                    last_opened_utc=$opened,
                    name=CASE WHEN name IS NULL OR trim(name)='' THEN $fallback ELSE name END
                WHERE id=$id
                """;
            upd.Parameters.AddWithValue("$id", sessionId);
            upd.Parameters.AddWithValue("$project", projectId);
            upd.Parameters.AddWithValue("$file", fullFile);
            upd.Parameters.AddWithValue("$opened", lastOpenedUtc.ToUniversalTime().ToString("O"));
            upd.Parameters.AddWithValue("$fallback", string.IsNullOrWhiteSpace(fallbackName) ? DBNull.Value : fallbackName.Trim());
            if (upd.ExecuteNonQuery() != 1)
                throw new KeyNotFoundException($"Session {sessionId} does not exist.");
        }

        UpsertSessionImportCore(connection, tx, importRecord with { SessionId = sessionId });
        tx.Commit();
    }

    public void UpsertSessionImport(SessionImportRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        UpsertSessionImportCore(connection, tx, record);
        tx.Commit();
    }

    private static void UpsertSessionImportCore(SqliteConnection connection, SqliteTransaction tx, SessionImportRecord record)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_imports(
              session_id, source_agent, external_id, branch_id, source_path, source_fingerprint,
              original_workspace, import_mode, imported_event_seq, imported_utc, source_model)
            VALUES($sid, $agent, $ext, $branch, $path, $fp, $orig, $mode, $seq, $utc, $model)
            ON CONFLICT(session_id) DO UPDATE SET
              source_agent = excluded.source_agent,
              external_id = excluded.external_id,
              branch_id = excluded.branch_id,
              source_path = excluded.source_path,
              source_fingerprint = excluded.source_fingerprint,
              original_workspace = excluded.original_workspace,
              import_mode = excluded.import_mode,
              imported_event_seq = excluded.imported_event_seq,
              imported_utc = excluded.imported_utc,
              source_model = excluded.source_model
            """;
        cmd.Parameters.AddWithValue("$sid", record.SessionId);
        cmd.Parameters.AddWithValue("$agent", record.SourceAgent.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$ext", record.ExternalId.Trim());
        cmd.Parameters.AddWithValue("$branch", record.BranchId ?? "");
        cmd.Parameters.AddWithValue("$path", record.SourcePath);
        cmd.Parameters.AddWithValue("$fp", record.SourceFingerprint);
        cmd.Parameters.AddWithValue("$orig", string.IsNullOrWhiteSpace(record.OriginalWorkspace) ? DBNull.Value : record.OriginalWorkspace);
        cmd.Parameters.AddWithValue("$mode", record.ImportMode);
        cmd.Parameters.AddWithValue("$seq", record.ImportedEventSeq);
        cmd.Parameters.AddWithValue("$utc", record.ImportedUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$model", string.IsNullOrWhiteSpace(record.SourceModel) ? DBNull.Value : record.SourceModel);
        cmd.ExecuteNonQuery();
    }
}
