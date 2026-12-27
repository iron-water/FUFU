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
    public const int SchemaVersion = 6;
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
        using var pragmas = connection.CreateCommand();
        pragmas.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        pragmas.ExecuteNonQuery();
        return connection;
    }

    private void Migrate()
    {
        var existed = File.Exists(_path) && new FileInfo(_path).Length > 0;
        using var connection = Open();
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
        using var connection = Open();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT id,path FROM projects WHERE path_key=$key";
        select.Parameters.AddWithValue("$key", AppDataLayout.PathKey(full));
        using var reader = select.ExecuteReader();
        return reader.Read() ? new ProjectRecord(reader.GetString(0), reader.GetString(1)) : null;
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
}
