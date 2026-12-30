using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Swarm;

public sealed record SwarmSnapshot(
    string Db,
    long NowUnix,
    StatusCounts Counts,
    double ProgressPercent,
    List<WorkerStatusRecord> Workers,
    List<TaskRecord> Tasks);

internal static class Db
{
    public const string DefaultDbPath = ".swarm/state.db";

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteError = 1;
    private const int MaxRetryAttempts = 20;
    private const int SchemaVersion = 2;
    private const int ClaimWaitMinPollMs = 10;
    private const int ClaimWaitMaxPollMs = 50;

    private const string ReadWritePragmasSql = """
        PRAGMA busy_timeout = 5000;
        PRAGMA synchronous = NORMAL;
        PRAGMA foreign_keys = ON;
        PRAGMA temp_store = MEMORY;
        """;

    private const string ReadOnlyPragmasSql = """
        PRAGMA busy_timeout = 5000;
        PRAGMA temp_store = MEMORY;
        """;

    private const string TaskSelectColumns =
        "id, task_key, title, payload_json, role, priority, status, worker_id, attempts, max_attempts, " +
        "result_summary, error_message, created_at, claimed_at, heartbeat_at, completed_at";

    static Db()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public static (SqliteConnection Connection, string JournalMode) OpenReadWrite(string dbPath, bool ensureWal = false)
    {
        var fullPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        var conn = new SqliteConnection(connStr);
        try
        {
            conn.Open();
            var journalMode = ensureWal
                ? ExecutePragmaScalar(conn, "PRAGMA journal_mode = WAL;")
                : "wal";
            ExecuteNonQuery(conn, ReadWritePragmasSql);
            return (conn, journalMode);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static SqliteConnection OpenReadOnly(string dbPath)
    {
        var fullPath = Path.GetFullPath(dbPath);
        if (!File.Exists(fullPath))
        {
            throw new SwarmException("db_not_found", $"Database file not found: {dbPath}");
        }

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var conn = new SqliteConnection(connStr);
        try
        {
            conn.Open();
            // Do not execute PRAGMA journal_mode = WAL on a read-only handle (SQLITE_READONLY).
            ExecuteNonQuery(conn, ReadOnlyPragmasSql);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static long GetDataVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    public static void EnsureSchema(SqliteConnection conn)
    {
        if (HasCurrentSchema(conn))
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                EnsureSchemaCore(conn);
                return;
            }
            catch (SqliteException ex) when (attempt < MaxRetryAttempts && ex.SqliteErrorCode is SqliteBusy or SqliteLocked)
            {
                SleepBackoff(attempt);
            }
        }
    }

    private static bool HasCurrentSchema(SqliteConnection conn)
    {
        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(verCmd.ExecuteScalar() ?? 0);
            if (version >= SchemaVersion)
            {
                return true;
            }
        }

        var tableSql = GetTableSql(conn, "swarm_tasks");
        if (tableSql is null || !tableSql.Contains("'cancelled'", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var cols = GetTableColumns(conn, "swarm_tasks");
        if (!cols.Contains("task_key") || !cols.Contains("role") || !cols.Contains("priority"))
        {
            return false;
        }

        if (GetTableSql(conn, "swarm_task_deps") is null ||
            GetTableSql(conn, "swarm_events") is null ||
            GetTableSql(conn, "swarm_workers") is null)
        {
            return false;
        }

        var statusIdxSql = GetIndexSql(conn, "idx_swarm_status");
        if (statusIdxSql is null || !statusIdxSql.Contains("priority", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (GetIndexSql(conn, "idx_swarm_role_status") is null ||
            GetIndexSql(conn, "idx_swarm_task_key") is null ||
            GetIndexSql(conn, "idx_swarm_deps_dep") is null ||
            GetIndexSql(conn, "idx_swarm_events_task") is null)
        {
            return false;
        }

        ExecuteNonQuery(conn, $"PRAGMA user_version = {SchemaVersion};");
        return true;
    }

    private static void EnsureSchemaCore(SqliteConnection conn)
    {
        const string createTasksSql = """
            CREATE TABLE IF NOT EXISTS swarm_tasks (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_key TEXT,
                title TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                role TEXT,
                priority INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'claimed', 'done', 'failed', 'cancelled')),
                worker_id TEXT,
                attempts INTEGER NOT NULL DEFAULT 0,
                max_attempts INTEGER NOT NULL DEFAULT 3,
                result_summary TEXT,
                error_message TEXT,
                created_at INTEGER NOT NULL DEFAULT (unixepoch()),
                claimed_at INTEGER,
                heartbeat_at INTEGER,
                completed_at INTEGER
            );
            """;

        ExecuteNonQuery(conn, createTasksSql);

        // Migrate pre-existing v1 swarm_tasks tables.
        var cols = GetTableColumns(conn, "swarm_tasks");
        if (!cols.Contains("task_key"))
        {
            ExecuteNonQuery(conn, "ALTER TABLE swarm_tasks ADD COLUMN task_key TEXT;");
            cols.Add("task_key");
        }

        if (!cols.Contains("role"))
        {
            ExecuteNonQuery(conn, "ALTER TABLE swarm_tasks ADD COLUMN role TEXT;");
            cols.Add("role");
        }

        if (!cols.Contains("priority"))
        {
            ExecuteNonQuery(conn, "ALTER TABLE swarm_tasks ADD COLUMN priority INTEGER NOT NULL DEFAULT 0;");
            cols.Add("priority");
        }

        var existingTableSql = GetTableSql(conn, "swarm_tasks");
        if (existingTableSql is not null && !existingTableSql.Contains("'cancelled'", StringComparison.OrdinalIgnoreCase))
        {
            UpgradeTasksCheckConstraint(conn);
        }

        var statusIdxSql = GetIndexSql(conn, "idx_swarm_status");
        if (statusIdxSql is not null && !statusIdxSql.Contains("priority", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteNonQuery(conn, "DROP INDEX IF EXISTS idx_swarm_status;");
        }

        const string schemaRestSql = """
            CREATE INDEX IF NOT EXISTS idx_swarm_status ON swarm_tasks (status, priority DESC, created_at ASC, id ASC);
            CREATE INDEX IF NOT EXISTS idx_swarm_role_status ON swarm_tasks (role, status, priority DESC, created_at ASC, id ASC);
            CREATE UNIQUE INDEX IF NOT EXISTS idx_swarm_task_key ON swarm_tasks (task_key) WHERE task_key IS NOT NULL;

            CREATE TABLE IF NOT EXISTS swarm_task_deps (
                task_id INTEGER NOT NULL REFERENCES swarm_tasks(id) ON DELETE CASCADE,
                depends_on_id INTEGER NOT NULL REFERENCES swarm_tasks(id) ON DELETE CASCADE,
                PRIMARY KEY (task_id, depends_on_id),
                CHECK (task_id != depends_on_id)
            );

            CREATE INDEX IF NOT EXISTS idx_swarm_deps_dep ON swarm_task_deps (depends_on_id);

            CREATE TABLE IF NOT EXISTS swarm_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id INTEGER NOT NULL REFERENCES swarm_tasks(id) ON DELETE CASCADE,
                event_type TEXT NOT NULL,
                worker_id TEXT,
                message TEXT,
                created_at INTEGER NOT NULL DEFAULT (unixepoch())
            );

            CREATE INDEX IF NOT EXISTS idx_swarm_events_task ON swarm_events (task_id, id DESC);

            CREATE TABLE IF NOT EXISTS swarm_workers (
                worker_id TEXT PRIMARY KEY,
                pid INTEGER,
                status TEXT NOT NULL DEFAULT 'active',
                last_heartbeat INTEGER NOT NULL DEFAULT (unixepoch())
            );

            PRAGMA user_version = 2;
            """;

        ExecutePragmaScalar(conn, "PRAGMA journal_mode = WAL;");
        ExecuteNonQuery(conn, schemaRestSql);
    }

    private static void UpgradeTasksCheckConstraint(SqliteConnection conn)
    {
        ExecuteNonQuery(conn, "PRAGMA foreign_keys = OFF;");
        try
        {
            ExecuteImmediateTransaction(conn, c =>
            {
                const string rebuildSql = """
                    CREATE TABLE swarm_tasks_v2 (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        task_key TEXT,
                        title TEXT NOT NULL,
                        payload_json TEXT NOT NULL,
                        role TEXT,
                        priority INTEGER NOT NULL DEFAULT 0,
                        status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'claimed', 'done', 'failed', 'cancelled')),
                        worker_id TEXT,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        max_attempts INTEGER NOT NULL DEFAULT 3,
                        result_summary TEXT,
                        error_message TEXT,
                        created_at INTEGER NOT NULL DEFAULT (unixepoch()),
                        claimed_at INTEGER,
                        heartbeat_at INTEGER,
                        completed_at INTEGER
                    );

                    INSERT INTO swarm_tasks_v2 (
                        id, task_key, title, payload_json, role, priority, status, worker_id,
                        attempts, max_attempts, result_summary, error_message,
                        created_at, claimed_at, heartbeat_at, completed_at
                    )
                    SELECT
                        id, task_key, title, payload_json, role, priority, status, worker_id,
                        attempts, max_attempts, result_summary, error_message,
                        created_at, claimed_at, heartbeat_at, completed_at
                    FROM swarm_tasks;

                    DROP TABLE swarm_tasks;
                    ALTER TABLE swarm_tasks_v2 RENAME TO swarm_tasks;
                    """;

                ExecuteNonQuery(c, rebuildSql);
                return true;
            });
        }
        finally
        {
            ExecuteNonQuery(conn, "PRAGMA foreign_keys = ON;");
        }
    }

    private static string? GetTableSql(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", tableName);
        var val = cmd.ExecuteScalar();
        return val is string s ? s : null;
    }

    private static string? GetIndexSql(SqliteConnection conn, string indexName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = @name;";
        cmd.Parameters.AddWithValue("@name", indexName);
        var val = cmd.ExecuteScalar();
        return val is string s ? s : null;
    }

    private static HashSet<string> GetTableColumns(SqliteConnection conn, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1));
        }

        return cols;
    }

    public static InitResponse Init(string dbPath, string? skillPath = null, string skillAction = "skipped")
    {
        var (conn, journalMode) = OpenReadWrite(dbPath, ensureWal: true);
        using (conn)
        {
            EnsureSchema(conn);
            return new InitResponse(true, dbPath, journalMode, skillPath, skillAction);
        }
    }

    public static SeedResponse Seed(string dbPath, List<SeedTaskInput> tasks)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            EnsureSchema(conn);
            return SeedOnConnection(conn, tasks);
        }
    }

    public static SeedResponse SeedOnConnection(SqliteConnection conn, List<SeedTaskInput> tasks)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            var ids = InsertTasksWithDeps(c, tasks);
            return new SeedResponse(true, ids.Count, ids);
        });
    }

    public static AddResponse Add(string dbPath, SeedTaskInput task)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            EnsureSchema(conn);
            return AddOnConnection(conn, task);
        }
    }

    public static AddResponse AddOnConnection(SqliteConnection conn, SeedTaskInput task)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            var ids = InsertTasksWithDeps(c, [task]);
            var record = ReadTaskById(c, ids[0])
                ?? throw new SwarmException("db_error", "Failed to load newly inserted task.");
            return new AddResponse(true, record);
        });
    }

    public static ClaimResponse Claim(
        string dbPath,
        string workerId,
        long? pid,
        string? role = null,
        int? reapTimeoutSeconds = null,
        int? waitSeconds = null,
        bool checkDeadPids = false)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return ClaimOnConnection(conn, workerId, pid, role, reapTimeoutSeconds, waitSeconds, checkDeadPids);
        }
    }

    public static ClaimResponse ClaimOnConnection(
        SqliteConnection conn,
        string workerId,
        long? pid,
        string? role = null,
        int? reapTimeoutSeconds = null,
        int? waitSeconds = null,
        bool checkDeadPids = false)
    {
        var normalizedRole = NormalizeOptional(role);
        var hasWait = waitSeconds.HasValue && waitSeconds.Value > 0;
        var sw = hasWait ? Stopwatch.StartNew() : null;
        var deadline = hasWait ? TimeSpan.FromSeconds(waitSeconds!.Value) : TimeSpan.Zero;
        var pollDelayMs = ClaimWaitMinPollMs;
        long? lastDataVersion = null;
        var migrated = false;

        while (true)
        {
            if (lastDataVersion.HasValue)
            {
                var currentVersion = GetDataVersion(conn);
                if (currentVersion == lastDataVersion.Value)
                {
                    var remainingIdle = deadline - sw!.Elapsed;
                    if (remainingIdle <= TimeSpan.Zero)
                    {
                        return new ClaimResponse(null);
                    }

                    var idleSleep = (int)Math.Min(pollDelayMs, Math.Max(1, Math.Ceiling(remainingIdle.TotalMilliseconds)));
                    Thread.Sleep(idleSleep);
                    pollDelayMs = Math.Min(ClaimWaitMaxPollMs, pollDelayMs * 2);
                    continue;
                }

                pollDelayMs = ClaimWaitMinPollMs;
            }

            ClaimResponse response;
            bool canKeepWaiting;
            try
            {
                (response, canKeepWaiting) = ExecuteImmediateTransaction(conn, c =>
                {
                    if (reapTimeoutSeconds.HasValue)
                    {
                        ReapInternal(c, reapTimeoutSeconds.Value, checkDeadPids);
                    }

                    UpsertWorker(c, workerId, pid);

                    var claimedTask = ClaimSingleTask(c, workerId, normalizedRole);
                    if (claimedTask is not null)
                    {
                        return (new ClaimResponse(claimedTask), false);
                    }

                    if (!hasWait)
                    {
                        return (new ClaimResponse(null), false);
                    }

                    var viable = HasPotentiallyClaimableTasks(c, normalizedRole);
                    return (new ClaimResponse(null), viable);
                });
            }
            catch (SqliteException ex) when (!migrated && ex.SqliteErrorCode == SqliteError)
            {
                migrated = true;
                EnsureSchema(conn);
                continue;
            }

            if (response.Task is not null || !hasWait || !canKeepWaiting)
            {
                return response;
            }

            lastDataVersion = GetDataVersion(conn);
            var remaining = deadline - sw!.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return response;
            }

            var sleepMs = (int)Math.Min(pollDelayMs, Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
            Thread.Sleep(sleepMs);
            pollDelayMs = Math.Min(ClaimWaitMaxPollMs, pollDelayMs * 2);
        }
    }

    public static ClaimBatchResponse ClaimBatch(
        string dbPath,
        string workerId,
        long? pid,
        int count,
        string? role = null,
        int? reapTimeoutSeconds = null,
        bool checkDeadPids = false)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return ClaimBatchOnConnection(conn, workerId, pid, count, role, reapTimeoutSeconds, checkDeadPids);
        }
    }

    public static ClaimBatchResponse ClaimBatchOnConnection(
        SqliteConnection conn,
        string workerId,
        long? pid,
        int count,
        string? role = null,
        int? reapTimeoutSeconds = null,
        bool checkDeadPids = false)
    {
        if (count < 1)
        {
            throw new SwarmException("invalid_args", "count must be >= 1.", 2);
        }

        var normalizedRole = NormalizeOptional(role);
        try
        {
            return ExecuteClaimBatchTx(conn, workerId, pid, count, normalizedRole, reapTimeoutSeconds, checkDeadPids);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteError)
        {
            EnsureSchema(conn);
            return ExecuteClaimBatchTx(conn, workerId, pid, count, normalizedRole, reapTimeoutSeconds, checkDeadPids);
        }
    }

    private static ClaimBatchResponse ExecuteClaimBatchTx(
        SqliteConnection conn,
        string workerId,
        long? pid,
        int count,
        string? normalizedRole,
        int? reapTimeoutSeconds,
        bool checkDeadPids)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            if (reapTimeoutSeconds.HasValue)
            {
                ReapInternal(c, reapTimeoutSeconds.Value, checkDeadPids);
            }

            UpsertWorker(c, workerId, pid);

            var tasks = new List<TaskRecord>(Math.Min(count, 64));
            using var claimCmd = c.CreateCommand();
            claimCmd.CommandText = $"""
                UPDATE swarm_tasks
                SET status = 'claimed',
                    worker_id = @worker,
                    attempts = attempts + 1,
                    claimed_at = unixepoch(),
                    heartbeat_at = unixepoch()
                WHERE id = (
                    SELECT t.id
                    FROM swarm_tasks t
                    WHERE t.status = 'pending'
                      AND (@role IS NULL OR t.role = @role)
                      AND NOT EXISTS (
                          SELECT 1
                          FROM swarm_task_deps d
                          JOIN swarm_tasks dep ON dep.id = d.depends_on_id
                          WHERE d.task_id = t.id
                            AND dep.status != 'done'
                      )
                    ORDER BY t.priority DESC, t.created_at ASC, t.id ASC
                    LIMIT 1
                )
                RETURNING {TaskSelectColumns};
                """;
            claimCmd.Parameters.AddWithValue("@worker", workerId);
            claimCmd.Parameters.AddWithValue("@role", (object?)normalizedRole ?? DBNull.Value);

            using var evCmd = c.CreateCommand();
            evCmd.CommandText = """
                INSERT INTO swarm_events (task_id, event_type, worker_id, message)
                VALUES (@taskId, 'claimed', @workerId, @message);
                """;
            var pEvTaskId = evCmd.Parameters.Add("@taskId", SqliteType.Integer);
            evCmd.Parameters.AddWithValue("@workerId", workerId);
            var pEvMessage = evCmd.Parameters.Add("@message", SqliteType.Text);

            for (var i = 0; i < count; i++)
            {
                TaskRecord? task = null;
                using (var reader = claimCmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        task = ReadTask(reader);
                    }
                }

                if (task is null)
                {
                    break;
                }

                tasks.Add(task);
                pEvTaskId.Value = task.Id;
                pEvMessage.Value = $"Attempt {task.Attempts}/{task.MaxAttempts}";
                evCmd.ExecuteNonQuery();
            }

            if (tasks.Count > 0 && HasAnyDeps(c))
            {
                var ids = new List<long>(tasks.Count);
                for (var i = 0; i < tasks.Count; i++)
                {
                    ids.Add(tasks[i].Id);
                }

                var depsMap = LoadDepsForTaskIds(c, ids);
                for (var i = 0; i < tasks.Count; i++)
                {
                    if (depsMap.TryGetValue(tasks[i].Id, out var depIds) && depIds.Count > 0)
                    {
                        tasks[i] = tasks[i] with { DependsOn = depIds, IsBlocked = false };
                    }
                }
            }

            return new ClaimBatchResponse(tasks);
        });
    }

    private static TaskRecord? ClaimSingleTask(SqliteConnection c, string workerId, string? normalizedRole)
    {
        TaskRecord? claimedTask = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                UPDATE swarm_tasks
                SET status = 'claimed',
                    worker_id = @worker,
                    attempts = attempts + 1,
                    claimed_at = unixepoch(),
                    heartbeat_at = unixepoch()
                WHERE id = (
                    SELECT t.id
                    FROM swarm_tasks t
                    WHERE t.status = 'pending'
                      AND (@role IS NULL OR t.role = @role)
                      AND NOT EXISTS (
                          SELECT 1
                          FROM swarm_task_deps d
                          JOIN swarm_tasks dep ON dep.id = d.depends_on_id
                          WHERE d.task_id = t.id
                            AND dep.status != 'done'
                      )
                    ORDER BY t.priority DESC, t.created_at ASC, t.id ASC
                    LIMIT 1
                )
                RETURNING {TaskSelectColumns};
                """;
            cmd.Parameters.AddWithValue("@worker", workerId);
            cmd.Parameters.AddWithValue("@role", (object?)normalizedRole ?? DBNull.Value);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                claimedTask = ReadTask(reader);
            }
        }

        if (claimedTask is null)
        {
            return null;
        }

        var depsMap = LoadDepsForTaskIds(c, [claimedTask.Id]);
        if (depsMap.TryGetValue(claimedTask.Id, out var depIds) && depIds.Count > 0)
        {
            claimedTask = claimedTask with { DependsOn = depIds, IsBlocked = false };
        }

        RecordEvent(
            c,
            claimedTask.Id,
            "claimed",
            workerId,
            $"Attempt {claimedTask.Attempts}/{claimedTask.MaxAttempts}");

        return claimedTask;
    }

    public static HeartbeatResponse Heartbeat(string dbPath, string workerId, long taskId)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return HeartbeatOnConnection(conn, workerId, taskId);
        }
    }

    public static HeartbeatResponse HeartbeatOnConnection(SqliteConnection conn, string workerId, long taskId)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            long heartbeatAt;
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE swarm_tasks
                    SET heartbeat_at = unixepoch()
                    WHERE id = @task AND worker_id = @worker AND status = 'claimed'
                    RETURNING heartbeat_at;
                    """;
                cmd.Parameters.AddWithValue("@task", taskId);
                cmd.Parameters.AddWithValue("@worker", workerId);

                var scalar = cmd.ExecuteScalar();
                if (scalar is null || scalar is DBNull)
                {
                    throw new SwarmException(
                        "not_claimed",
                        $"Task {taskId} is not currently claimed by worker '{workerId}'.");
                }

                heartbeatAt = Convert.ToInt64(scalar);
            }

            UpsertWorker(c, workerId, null);
            return new HeartbeatResponse(true, workerId, taskId, heartbeatAt);
        });
    }

    public static DoneResponse Done(string dbPath, string workerId, long taskId, string summary)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return DoneOnConnection(conn, workerId, taskId, summary);
        }
    }

    public static DoneResponse DoneOnConnection(SqliteConnection conn, string workerId, long taskId, string summary)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE swarm_tasks
                    SET status = 'done',
                        result_summary = @summary,
                        error_message = NULL,
                        completed_at = unixepoch()
                    WHERE id = @task AND worker_id = @worker AND status = 'claimed';
                    """;
                cmd.Parameters.AddWithValue("@task", taskId);
                cmd.Parameters.AddWithValue("@worker", workerId);
                cmd.Parameters.AddWithValue("@summary", summary);

                if (cmd.ExecuteNonQuery() == 0)
                {
                    throw new SwarmException(
                        "not_claimed",
                        $"Task {taskId} is not currently claimed by worker '{workerId}'.");
                }
            }

            UpsertWorker(c, workerId, null);
            RecordEvent(c, taskId, "done", workerId, summary);
            return new DoneResponse(true, taskId, workerId, "done", summary);
        });
    }

    public static FailResponse Fail(string dbPath, string workerId, long taskId, string error)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return FailOnConnection(conn, workerId, taskId, error);
        }
    }

    public static FailResponse FailOnConnection(SqliteConnection conn, string workerId, long taskId, string error)
    {
        return ExecuteImmediateTransaction(conn, c =>
        {
            string status;
            int attempts;
            int maxAttempts;

            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE swarm_tasks
                    SET status = CASE WHEN attempts < max_attempts THEN 'pending' ELSE 'failed' END,
                        worker_id = CASE WHEN attempts < max_attempts THEN NULL ELSE worker_id END,
                        claimed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE claimed_at END,
                        heartbeat_at = CASE WHEN attempts < max_attempts THEN NULL ELSE heartbeat_at END,
                        completed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE unixepoch() END,
                        error_message = @error
                    WHERE id = @task AND worker_id = @worker AND status = 'claimed'
                    RETURNING status, attempts, max_attempts;
                    """;
                cmd.Parameters.AddWithValue("@task", taskId);
                cmd.Parameters.AddWithValue("@worker", workerId);
                cmd.Parameters.AddWithValue("@error", error);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    throw new SwarmException(
                        "not_claimed",
                        $"Task {taskId} is not currently claimed by worker '{workerId}'.");
                }

                status = reader.GetString(0);
                attempts = reader.GetInt32(1);
                maxAttempts = reader.GetInt32(2);
            }

            UpsertWorker(c, workerId, null);
            var requeued = string.Equals(status, "pending", StringComparison.Ordinal);
            RecordEvent(c, taskId, requeued ? "requeued" : "failed", workerId, error);
            return new FailResponse(true, taskId, workerId, status, requeued, attempts, maxAttempts, error);
        });
    }

    public static ReapResponse Reap(string dbPath, int timeoutSeconds, bool checkDeadPids = false)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return ReapOnConnection(conn, timeoutSeconds, checkDeadPids);
        }
    }

    public static ReapResponse ReapOnConnection(SqliteConnection conn, int timeoutSeconds, bool checkDeadPids = false)
    {
        return ExecuteImmediateTransaction(conn, c => ReapInternal(c, timeoutSeconds, checkDeadPids));
    }

    private static ReapResponse ReapInternal(SqliteConnection c, int timeoutSeconds, bool checkDeadPids)
    {
        var taskIds = new List<long>();
        var requeued = 0;
        var failed = 0;

        // 1. Reap tasks whose heartbeat has timed out.
        var timedOut = new List<(long TaskId, string? WorkerId)>();
        using (var selectCmd = c.CreateCommand())
        {
            selectCmd.CommandText = """
                SELECT id, worker_id
                FROM swarm_tasks
                WHERE status = 'claimed'
                  AND heartbeat_at < unixepoch() - @timeout;
                """;
            selectCmd.Parameters.AddWithValue("@timeout", timeoutSeconds);
            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
            {
                timedOut.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        if (timedOut.Count > 0)
        {
            const string timeoutMsg = "Reaped: worker heartbeat timeout";
            using var updateCmd = c.CreateCommand();
            updateCmd.CommandText = """
                UPDATE swarm_tasks
                SET status = CASE WHEN attempts < max_attempts THEN 'pending' ELSE 'failed' END,
                    worker_id = CASE WHEN attempts < max_attempts THEN NULL ELSE worker_id END,
                    claimed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE claimed_at END,
                    heartbeat_at = CASE WHEN attempts < max_attempts THEN NULL ELSE heartbeat_at END,
                    completed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE unixepoch() END,
                    error_message = @error
                WHERE id = @id AND status = 'claimed'
                RETURNING status;
                """;
            var pId = updateCmd.Parameters.Add("@id", SqliteType.Integer);
            updateCmd.Parameters.AddWithValue("@error", timeoutMsg);

            foreach (var (taskId, workerId) in timedOut)
            {
                pId.Value = taskId;
                var newStatus = updateCmd.ExecuteScalar() as string;
                if (newStatus is null)
                {
                    continue;
                }

                taskIds.Add(taskId);
                if (string.Equals(newStatus, "pending", StringComparison.Ordinal))
                {
                    requeued++;
                }
                else
                {
                    failed++;
                }

                RecordEvent(c, taskId, "reaped", workerId, timeoutMsg);
            }
        }

        using (var workerCmd = c.CreateCommand())
        {
            workerCmd.CommandText = """
                UPDATE swarm_workers
                SET status = 'stale'
                WHERE status = 'active'
                  AND last_heartbeat < unixepoch() - @timeout;
                """;
            workerCmd.Parameters.AddWithValue("@timeout", timeoutSeconds);
            workerCmd.ExecuteNonQuery();
        }

        // 2. Optionally reap claimed tasks owned by dead PIDs and mark dead workers.
        if (checkDeadPids)
        {
            var deadPidTasks = new List<(long TaskId, string? WorkerId, long Pid)>();
            using (var selectCmd = c.CreateCommand())
            {
                selectCmd.CommandText = """
                    SELECT t.id, t.worker_id, w.pid
                    FROM swarm_tasks t
                    LEFT JOIN swarm_workers w ON w.worker_id = t.worker_id
                    WHERE t.status = 'claimed' AND w.pid IS NOT NULL;
                    """;
                using var reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    var pid = reader.GetInt64(2);
                    if (!ProcessHelper.IsPidAlive(pid))
                    {
                        deadPidTasks.Add((
                            reader.GetInt64(0),
                            reader.IsDBNull(1) ? null : reader.GetString(1),
                            pid));
                    }
                }
            }

            var deadWorkers = new HashSet<string>(StringComparer.Ordinal);
            if (deadPidTasks.Count > 0)
            {
                using var updateCmd = c.CreateCommand();
                updateCmd.CommandText = """
                    UPDATE swarm_tasks
                    SET status = CASE WHEN attempts < max_attempts THEN 'pending' ELSE 'failed' END,
                        worker_id = CASE WHEN attempts < max_attempts THEN NULL ELSE worker_id END,
                        claimed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE claimed_at END,
                        heartbeat_at = CASE WHEN attempts < max_attempts THEN NULL ELSE heartbeat_at END,
                        completed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE unixepoch() END,
                        error_message = @error
                    WHERE id = @id AND status = 'claimed'
                    RETURNING status;
                    """;
                var pId = updateCmd.Parameters.Add("@id", SqliteType.Integer);
                var pErr = updateCmd.Parameters.Add("@error", SqliteType.Text);

                foreach (var (taskId, workerId, pid) in deadPidTasks)
                {
                    var msg = $"Reaped: worker PID {pid} is not running";
                    pId.Value = taskId;
                    pErr.Value = msg;
                    var newStatus = updateCmd.ExecuteScalar() as string;
                    if (newStatus is null)
                    {
                        continue;
                    }

                    taskIds.Add(taskId);
                    if (workerId is not null)
                    {
                        deadWorkers.Add(workerId);
                    }

                    if (string.Equals(newStatus, "pending", StringComparison.Ordinal))
                    {
                        requeued++;
                    }
                    else
                    {
                        failed++;
                    }

                    RecordEvent(c, taskId, "reaped", workerId, msg);
                }
            }

            // Only mark a worker 'dead' if it had a claimed task reaped due to a dead PID.
            // Idle workers whose PID has exited cleanly are marked 'exited'.
            var exitedWorkers = new List<string>();
            using (var workersCmd = c.CreateCommand())
            {
                workersCmd.CommandText = """
                    SELECT w.worker_id,
                           w.pid,
                           EXISTS (
                               SELECT 1
                               FROM swarm_tasks t
                               WHERE t.worker_id = w.worker_id AND t.status = 'claimed'
                           ) AS has_claimed
                    FROM swarm_workers w
                    WHERE w.pid IS NOT NULL AND w.status NOT IN ('dead', 'exited');
                    """;
                using var reader = workersCmd.ExecuteReader();
                while (reader.Read())
                {
                    var wId = reader.GetString(0);
                    if (deadWorkers.Contains(wId))
                    {
                        continue;
                    }

                    if (!ProcessHelper.IsPidAlive(reader.GetInt64(1)))
                    {
                        var hasClaimed = reader.GetInt64(2) != 0;
                        if (hasClaimed)
                        {
                            deadWorkers.Add(wId);
                        }
                        else
                        {
                            exitedWorkers.Add(wId);
                        }
                    }
                }
            }

            if (deadWorkers.Count > 0)
            {
                using var markDeadCmd = c.CreateCommand();
                markDeadCmd.CommandText = "UPDATE swarm_workers SET status = 'dead' WHERE worker_id = @worker;";
                var pWorker = markDeadCmd.Parameters.Add("@worker", SqliteType.Text);
                foreach (var workerId in deadWorkers)
                {
                    pWorker.Value = workerId;
                    markDeadCmd.ExecuteNonQuery();
                }
            }

            if (exitedWorkers.Count > 0)
            {
                using var markExitedCmd = c.CreateCommand();
                markExitedCmd.CommandText = "UPDATE swarm_workers SET status = 'exited' WHERE worker_id = @worker;";
                var pWorker = markExitedCmd.Parameters.Add("@worker", SqliteType.Text);
                foreach (var workerId in exitedWorkers)
                {
                    pWorker.Value = workerId;
                    markExitedCmd.ExecuteNonQuery();
                }
            }
        }

        return new ReapResponse(true, timeoutSeconds, taskIds.Count, requeued, failed, taskIds, checkDeadPids);
    }

    public static RetryResponse Retry(string dbPath, long taskId, int? maxAttempts = null)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return RetryOnConnection(conn, taskId, maxAttempts);
        }
    }

    public static RetryResponse RetryOnConnection(SqliteConnection conn, long taskId, int? maxAttempts = null)
    {
        if (maxAttempts.HasValue && maxAttempts.Value < 1)
        {
            throw new SwarmException("invalid_args", "maxAttempts must be >= 1.", 2);
        }

        return ExecuteImmediateTransaction(conn, c =>
            {
                string currentStatus;
                int currentMaxAttempts;

                using (var selectCmd = c.CreateCommand())
                {
                    selectCmd.CommandText = "SELECT status, max_attempts FROM swarm_tasks WHERE id = @id;";
                    selectCmd.Parameters.AddWithValue("@id", taskId);
                    using var reader = selectCmd.ExecuteReader();
                    if (!reader.Read())
                    {
                        throw new SwarmException("not_found", $"Task {taskId} not found.");
                    }

                    currentStatus = reader.GetString(0);
                    currentMaxAttempts = reader.GetInt32(1);
                }

                if (currentStatus is not ("failed" or "cancelled"))
                {
                    throw new SwarmException(
                        "invalid_state",
                        $"Task {taskId} has status '{currentStatus}' and cannot be retried. Only 'failed' or 'cancelled' tasks can be retried.");
                }

                var newMaxAttempts = maxAttempts ?? currentMaxAttempts;
                using (var updateCmd = c.CreateCommand())
                {
                    updateCmd.CommandText = """
                        UPDATE swarm_tasks
                        SET status = 'pending',
                            attempts = 0,
                            max_attempts = @maxAttempts,
                            worker_id = NULL,
                            claimed_at = NULL,
                            heartbeat_at = NULL,
                            completed_at = NULL,
                            error_message = NULL
                        WHERE id = @id;
                        """;
                    updateCmd.Parameters.AddWithValue("@id", taskId);
                    updateCmd.Parameters.AddWithValue("@maxAttempts", newMaxAttempts);
                    updateCmd.ExecuteNonQuery();
                }

                RecordEvent(c, taskId, "retried", null, $"Retried (maxAttempts={newMaxAttempts})");
                return new RetryResponse(true, taskId, "pending", newMaxAttempts);
            });
    }

    public static CancelResponse Cancel(string dbPath, long taskId, string? reason = null)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return CancelOnConnection(conn, taskId, reason);
        }
    }

    public static CancelResponse CancelOnConnection(SqliteConnection conn, long taskId, string? reason = null)
    {
        return ExecuteImmediateTransaction(conn, c =>
            {
                string currentStatus;
                string? workerId;

                using (var selectCmd = c.CreateCommand())
                {
                    selectCmd.CommandText = "SELECT status, worker_id FROM swarm_tasks WHERE id = @id;";
                    selectCmd.Parameters.AddWithValue("@id", taskId);
                    using var reader = selectCmd.ExecuteReader();
                    if (!reader.Read())
                    {
                        throw new SwarmException("not_found", $"Task {taskId} not found.");
                    }

                    currentStatus = reader.GetString(0);
                    workerId = reader.IsDBNull(1) ? null : reader.GetString(1);
                }

                if (currentStatus is not ("pending" or "claimed"))
                {
                    throw new SwarmException(
                        "invalid_state",
                        $"Task {taskId} has status '{currentStatus}' and cannot be cancelled. Only 'pending' or 'claimed' tasks can be cancelled.");
                }

                var effectiveReason = reason ?? "Cancelled";
                using (var updateCmd = c.CreateCommand())
                {
                    updateCmd.CommandText = """
                        UPDATE swarm_tasks
                        SET status = 'cancelled',
                            completed_at = unixepoch(),
                            error_message = @reason
                        WHERE id = @id;
                        """;
                    updateCmd.Parameters.AddWithValue("@id", taskId);
                    updateCmd.Parameters.AddWithValue("@reason", effectiveReason);
                    updateCmd.ExecuteNonQuery();
                }

                RecordEvent(c, taskId, "cancelled", workerId, effectiveReason);
                return new CancelResponse(true, taskId, "cancelled", effectiveReason);
            });
    }

    public static ShowResponse Show(string dbPath, long taskId)
    {
        using var conn = OpenReadOnly(dbPath);
        return ShowOnConnection(conn, taskId);
    }

    public static ShowResponse ShowOnConnection(SqliteConnection conn, long taskId)
    {
        var task = ReadTaskById(conn, taskId)
            ?? throw new SwarmException("not_found", $"Task {taskId} not found.");

        var events = QueryEventsInternal(conn, taskId, limit: null, ascending: true);
        return new ShowResponse(task, events);
    }

    public static LogResponse Log(string dbPath, long? taskId = null, int limit = 50)
    {
        using var conn = OpenReadOnly(dbPath);
        return LogOnConnection(conn, taskId, limit);
    }

    public static LogResponse LogOnConnection(SqliteConnection conn, long? taskId = null, int limit = 50)
    {
        var events = QueryEventsInternal(conn, taskId, limit, ascending: false);
        return new LogResponse(events);
    }

    public static List<TaskEventRecord> QueryTaskEvents(string dbPath, long taskId, int limit = 30)
    {
        using var conn = OpenReadOnly(dbPath);
        return QueryEventsInternal(conn, taskId, limit, ascending: false);
    }

    public static List<TaskEventRecord> QueryTaskEvents(SqliteConnection conn, long taskId, int limit = 30)
    {
        return QueryEventsInternal(conn, taskId, limit, ascending: false);
    }

    public static WaitResponse Wait(string dbPath, int? timeoutSeconds = null, int intervalMs = 50)
    {
        var sw = Stopwatch.StartNew();
        var pollDelayMs = Math.Max(10, intervalMs);
        using var conn = OpenReadOnly(dbPath);
        long? lastDataVersion = null;

        while (true)
        {
            if (lastDataVersion.HasValue)
            {
                var currentVersion = GetDataVersion(conn);
                if (currentVersion != lastDataVersion.Value)
                {
                    lastDataVersion = currentVersion;
                    var (countsChanged, progressChanged) = ComputeCountsAndProgress(conn);
                    if (IsQueueSettled(conn, countsChanged))
                    {
                        return new WaitResponse(true, true, countsChanged, progressChanged, (long)sw.Elapsed.TotalSeconds);
                    }
                }
            }
            else
            {
                lastDataVersion = GetDataVersion(conn);
                var (counts, progress) = ComputeCountsAndProgress(conn);
                if (IsQueueSettled(conn, counts))
                {
                    return new WaitResponse(true, true, counts, progress, (long)sw.Elapsed.TotalSeconds);
                }
            }

            if (timeoutSeconds.HasValue && sw.Elapsed.TotalSeconds >= timeoutSeconds.Value)
            {
                throw new SwarmException(
                    "timeout",
                    $"Timed out after {timeoutSeconds.Value}s waiting for queue to settle.");
            }

            var sleepMs = pollDelayMs;
            if (timeoutSeconds.HasValue)
            {
                var remainingMs = (timeoutSeconds.Value * 1000.0) - sw.Elapsed.TotalMilliseconds;
                if (remainingMs <= 0)
                {
                    throw new SwarmException(
                        "timeout",
                        $"Timed out after {timeoutSeconds.Value}s waiting for queue to settle.");
                }

                sleepMs = (int)Math.Min(pollDelayMs, Math.Max(1, Math.Ceiling(remainingMs)));
            }

            Thread.Sleep(sleepMs);
        }
    }

    public static SwarmSnapshot QuerySnapshot(string dbPath, bool forDashboard, int? taskLimit = null)
    {
        using var conn = OpenReadOnly(dbPath);
        return QuerySnapshot(conn, dbPath, forDashboard, taskLimit);
    }

    public static SwarmSnapshot QuerySnapshot(SqliteConnection conn, string dbPath, bool forDashboard, int? taskLimit = null)
    {

        long nowUnix;
        using (var nowCmd = conn.CreateCommand())
        {
            nowCmd.CommandText = "SELECT unixepoch();";
            nowUnix = Convert.ToInt64(nowCmd.ExecuteScalar() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        var (counts, progress) = ComputeCountsAndProgress(conn);

        var workers = new List<WorkerStatusRecord>();
        using (var workerCmd = conn.CreateCommand())
        {
            workerCmd.CommandText = """
                SELECT w.worker_id,
                       w.pid,
                       w.status,
                       (
                           SELECT t.id
                           FROM swarm_tasks t
                           WHERE t.worker_id = w.worker_id AND t.status = 'claimed'
                           ORDER BY t.claimed_at DESC, t.id DESC
                           LIMIT 1
                       ) AS current_task_id,
                       w.last_heartbeat
                FROM swarm_workers w
                ORDER BY w.last_heartbeat DESC, w.worker_id ASC;
                """;
            using var reader = workerCmd.ExecuteReader();
            while (reader.Read())
            {
                var workerId = reader.GetString(0);
                long? pid = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                var status = reader.GetString(2);
                long? currentTaskId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                var lastHeartbeat = reader.GetInt64(4);
                var age = Math.Max(0L, nowUnix - lastHeartbeat);
                bool? pidAlive = pid.HasValue ? ProcessHelper.IsPidAlive(pid.Value) : null;
                workers.Add(new WorkerStatusRecord(workerId, pid, status, currentTaskId, lastHeartbeat, age, pidAlive));
            }
        }

        var tasks = new List<TaskRecord>();
        using (var taskCmd = conn.CreateCommand())
        {
            if (forDashboard)
            {
                taskCmd.CommandText = taskLimit.HasValue
                    ? $"""
                        SELECT {TaskSelectColumns}
                        FROM swarm_tasks
                        ORDER BY CASE status
                            WHEN 'claimed' THEN 0
                            WHEN 'pending' THEN 1
                            WHEN 'failed' THEN 2
                            WHEN 'cancelled' THEN 3
                            ELSE 4
                        END, priority DESC, id ASC
                        LIMIT @limit;
                        """
                    : $"""
                        SELECT {TaskSelectColumns}
                        FROM swarm_tasks
                        ORDER BY CASE status
                            WHEN 'claimed' THEN 0
                            WHEN 'pending' THEN 1
                            WHEN 'failed' THEN 2
                            WHEN 'cancelled' THEN 3
                            ELSE 4
                        END, priority DESC, id ASC;
                        """;
            }
            else
            {
                var limit = taskLimit ?? 25;
                taskCmd.CommandText = $"""
                    SELECT {TaskSelectColumns}
                    FROM swarm_tasks
                    ORDER BY COALESCE(completed_at, heartbeat_at, claimed_at, created_at) DESC, id DESC
                    LIMIT @limit;
                    """;
                taskCmd.Parameters.AddWithValue("@limit", limit);
            }

            if (forDashboard && taskLimit.HasValue)
            {
                taskCmd.Parameters.AddWithValue("@limit", taskLimit.Value);
            }

            using var reader = taskCmd.ExecuteReader();
            while (reader.Read())
            {
                tasks.Add(ReadTask(reader));
            }
        }

        if (tasks.Count > 0 && HasAnyDeps(conn))
        {
            var ids = new List<long>(tasks.Count);
            for (var i = 0; i < tasks.Count; i++)
            {
                ids.Add(tasks[i].Id);
            }

            var depsWithStatus = LoadDepsWithStatus(conn, ids);
            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                if (depsWithStatus.TryGetValue(task.Id, out var depInfo) && depInfo.DepIds.Count > 0)
                {
                    var isBlocked = string.Equals(task.Status, "pending", StringComparison.Ordinal) && depInfo.HasIncompleteDep;
                    tasks[i] = task with { DependsOn = depInfo.DepIds, IsBlocked = isBlocked };
                }
            }
        }

        return new SwarmSnapshot(dbPath, nowUnix, counts, progress, workers, tasks);
    }

    private static List<long> InsertTasksWithDeps(SqliteConnection c, List<SeedTaskInput> tasks)
    {
        if (tasks.Count == 0)
        {
            return [];
        }

        var normalizedKeys = new string?[tasks.Count];
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (string.IsNullOrWhiteSpace(task.Title))
            {
                throw new SwarmException("invalid_input", $"Task at index {i} is missing a non-empty 'title'.", 2);
            }

            if (task.MaxAttempts.HasValue && task.MaxAttempts.Value < 1)
            {
                throw new SwarmException("invalid_input", $"Task at index {i} must have 'maxAttempts' >= 1.", 2);
            }

            var key = NormalizeOptional(task.Key);
            if (key is not null && !seenKeys.Add(key))
            {
                throw new SwarmException("duplicate_key", $"Duplicate task key '{key}' in batch.", 2);
            }

            normalizedKeys[i] = key;
        }

        // Batch-check for key collisions against existing tasks in DB.
        if (seenKeys.Count > 0)
        {
            var keysList = new List<string>(seenKeys);
            const int chunkSize = 500;
            for (var offset = 0; offset < keysList.Count; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, keysList.Count - offset);
                using var checkCmd = c.CreateCommand();
                var paramNames = new string[count];
                for (var j = 0; j < count; j++)
                {
                    paramNames[j] = $"@k{j}";
                    checkCmd.Parameters.AddWithValue(paramNames[j], keysList[offset + j]);
                }

                checkCmd.CommandText = $"SELECT task_key FROM swarm_tasks WHERE task_key IN ({string.Join(", ", paramNames)}) LIMIT 1;";
                if (checkCmd.ExecuteScalar() is string existingKey)
                {
                    throw new SwarmException("duplicate_key", $"Task key '{existingKey}' already exists.", 2);
                }
            }
        }

        var ids = new List<long>(tasks.Count);
        var batchKeyToId = new Dictionary<string, long>(StringComparer.Ordinal);

        using (var insertCmd = c.CreateCommand())
        {
            insertCmd.CommandText = """
                INSERT INTO swarm_tasks (task_key, title, payload_json, role, priority, max_attempts)
                VALUES (@key, @title, @payload, @role, @priority, @maxAttempts)
                RETURNING id;
                """;

            var pKey = insertCmd.Parameters.Add("@key", SqliteType.Text);
            var pTitle = insertCmd.Parameters.Add("@title", SqliteType.Text);
            var pPayload = insertCmd.Parameters.Add("@payload", SqliteType.Text);
            var pRole = insertCmd.Parameters.Add("@role", SqliteType.Text);
            var pPriority = insertCmd.Parameters.Add("@priority", SqliteType.Integer);
            var pMaxAttempts = insertCmd.Parameters.Add("@maxAttempts", SqliteType.Integer);

            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var key = normalizedKeys[i];
                pKey.Value = (object?)key ?? DBNull.Value;
                pTitle.Value = task.Title!;
                pPayload.Value = task.Payload.HasValue ? task.Payload.Value.GetRawText() : "{}";
                pRole.Value = (object?)NormalizeOptional(task.Role) ?? DBNull.Value;
                pPriority.Value = task.Priority ?? 0;
                pMaxAttempts.Value = task.MaxAttempts ?? 3;

                var id = Convert.ToInt64(insertCmd.ExecuteScalar()
                    ?? throw new SwarmException("db_error", "Failed to insert task."));
                ids.Add(id);

                if (key is not null)
                {
                    batchKeyToId[key] = id;
                }
            }
        }

        // Resolve dependencies.
        var newEdges = new List<(long TaskId, long DepId)>();
        var edgeSet = new HashSet<(long TaskId, long DepId)>();

        using var lookupKeyCmd = c.CreateCommand();
        lookupKeyCmd.CommandText = "SELECT id FROM swarm_tasks WHERE task_key = @key LIMIT 1;";
        var pLookupKey = lookupKeyCmd.Parameters.Add("@key", SqliteType.Text);

        using var lookupIdCmd = c.CreateCommand();
        lookupIdCmd.CommandText = "SELECT id FROM swarm_tasks WHERE id = @id LIMIT 1;";
        var pLookupId = lookupIdCmd.Parameters.Add("@id", SqliteType.Integer);

        for (var i = 0; i < tasks.Count; i++)
        {
            var deps = tasks[i].DependsOn;
            if (deps is null || deps.Count == 0)
            {
                continue;
            }

            var taskId = ids[i];
            var taskLabel = normalizedKeys[i] ?? tasks[i].Title!;

            foreach (var rawDep in deps)
            {
                var depToken = NormalizeOptional(rawDep);
                if (depToken is null)
                {
                    throw new SwarmException(
                        "invalid_dependency",
                        $"Task '{taskLabel}' contains an empty dependency reference.",
                        2);
                }

                long depId;
                if (batchKeyToId.TryGetValue(depToken, out var batchId))
                {
                    depId = batchId;
                }
                else
                {
                    pLookupKey.Value = depToken;
                    var byKey = lookupKeyCmd.ExecuteScalar();
                    if (byKey is not null && byKey is not DBNull)
                    {
                        depId = Convert.ToInt64(byKey);
                    }
                    else if (long.TryParse(depToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) &&
                             parsedId > 0)
                    {
                        pLookupId.Value = parsedId;
                        var byId = lookupIdCmd.ExecuteScalar();
                        if (byId is null || byId is DBNull)
                        {
                            throw new SwarmException(
                                "invalid_dependency",
                                $"Dependency '{depToken}' for task '{taskLabel}' was not found.",
                                2);
                        }

                        depId = Convert.ToInt64(byId);
                    }
                    else
                    {
                        throw new SwarmException(
                            "invalid_dependency",
                            $"Dependency '{depToken}' for task '{taskLabel}' was not found.",
                            2);
                    }
                }

                if (depId == taskId)
                {
                    throw new SwarmException(
                        "invalid_dependency",
                        $"Task '{taskLabel}' cannot depend on itself.",
                        2);
                }

                if (edgeSet.Add((taskId, depId)))
                {
                    newEdges.Add((taskId, depId));
                }
            }
        }

        // Validate combined dependency graph is acyclic before inserting edges.
        if (newEdges.Count > 0)
        {
            var graph = new Dictionary<long, List<long>>();
            using (var depsCmd = c.CreateCommand())
            {
                depsCmd.CommandText = "SELECT task_id, depends_on_id FROM swarm_task_deps;";
                using var reader = depsCmd.ExecuteReader();
                while (reader.Read())
                {
                    AddEdge(graph, reader.GetInt64(0), reader.GetInt64(1));
                }
            }

            foreach (var (taskId, depId) in newEdges)
            {
                AddEdge(graph, taskId, depId);
            }

            DetectCycle(graph, ids);

            using var insertDepCmd = c.CreateCommand();
            insertDepCmd.CommandText = """
                INSERT OR IGNORE INTO swarm_task_deps (task_id, depends_on_id)
                VALUES (@taskId, @depId);
                """;
            var pTaskId = insertDepCmd.Parameters.Add("@taskId", SqliteType.Integer);
            var pDepId = insertDepCmd.Parameters.Add("@depId", SqliteType.Integer);

            foreach (var (taskId, depId) in newEdges)
            {
                pTaskId.Value = taskId;
                pDepId.Value = depId;
                insertDepCmd.ExecuteNonQuery();
            }
        }

        // Record created events (reusing one command across batch).
        using (var evCmd = c.CreateCommand())
        {
            evCmd.CommandText = """
                INSERT INTO swarm_events (task_id, event_type, worker_id, message)
                VALUES (@taskId, 'created', NULL, @message);
                """;
            var pEvTaskId = evCmd.Parameters.Add("@taskId", SqliteType.Integer);
            var pEvMessage = evCmd.Parameters.Add("@message", SqliteType.Text);

            for (var i = 0; i < ids.Count; i++)
            {
                pEvTaskId.Value = ids[i];
                pEvMessage.Value = $"Created: {tasks[i].Title!}";
                evCmd.ExecuteNonQuery();
            }
        }

        return ids;
    }

    private static void AddEdge(Dictionary<long, List<long>> graph, long from, long to)
    {
        if (!graph.TryGetValue(from, out var list))
        {
            list = [];
            graph[from] = list;
        }

        list.Add(to);
    }

    private static void DetectCycle(Dictionary<long, List<long>> graph, List<long> startNodes)
    {
        // 0 = unvisited, 1 = visiting, 2 = visited
        var state = new Dictionary<long, byte>();

        void Dfs(long node)
        {
            state[node] = 1;
            if (graph.TryGetValue(node, out var neighbors))
            {
                foreach (var next in neighbors)
                {
                    var nextState = state.GetValueOrDefault(next);
                    if (nextState == 1)
                    {
                        throw new SwarmException(
                            "cyclic_dependency",
                            $"Cyclic dependency detected involving task {node} and task {next}.",
                            2);
                    }

                    if (nextState == 0)
                    {
                        Dfs(next);
                    }
                }
            }

            state[node] = 2;
        }

        foreach (var node in startNodes)
        {
            if (state.GetValueOrDefault(node) == 0)
            {
                Dfs(node);
            }
        }
    }

    private static (StatusCounts Counts, double ProgressPercent) ComputeCountsAndProgress(SqliteConnection conn)
    {
        int pending = 0, claimed = 0, done = 0, failed = 0, cancelled = 0;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT status, COUNT(*) FROM swarm_tasks GROUP BY status;";
            using var reader = countCmd.ExecuteReader();
            while (reader.Read())
            {
                var status = reader.GetString(0);
                var count = reader.GetInt32(1);
                switch (status)
                {
                    case "pending": pending = count; break;
                    case "claimed": claimed = count; break;
                    case "done": done = count; break;
                    case "failed": failed = count; break;
                    case "cancelled": cancelled = count; break;
                }
            }
        }

        var blocked = 0;
        if (pending > 0)
        {
            using var blockedCmd = conn.CreateCommand();
            blockedCmd.CommandText = """
                SELECT COUNT(*)
                FROM swarm_tasks t
                WHERE t.status = 'pending'
                  AND EXISTS (
                      SELECT 1
                      FROM swarm_task_deps d
                      JOIN swarm_tasks dep ON dep.id = d.depends_on_id
                      WHERE d.task_id = t.id
                        AND dep.status != 'done'
                  );
                """;
            blocked = Convert.ToInt32(blockedCmd.ExecuteScalar() ?? 0);
        }

        var total = pending + claimed + done + failed + cancelled;
        var progress = total == 0 ? 0.0 : Math.Round(done * 100.0 / total, 1);
        var counts = new StatusCounts(pending, claimed, done, failed, total, cancelled, blocked);
        return (counts, progress);
    }

    private static bool IsQueueSettled(SqliteConnection conn, StatusCounts counts)
    {
        if (counts.Claimed > 0)
        {
            return false;
        }

        if (counts.Pending == 0)
        {
            return true;
        }

        // If every pending task is transitively blocked by a failed/cancelled dependency, no task can run.
        var (statuses, reverseDeps, _) = LoadGraphState(conn);
        var dead = ComputeDeadTasks(statuses, reverseDeps);

        foreach (var (id, info) in statuses)
        {
            if (string.Equals(info.Status, "pending", StringComparison.Ordinal) && !dead.Contains(id))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasPotentiallyClaimableTasks(SqliteConnection conn, string? role)
    {
        var (statuses, reverseDeps, hasIncompleteDep) = LoadGraphState(conn);
        var dead = ComputeDeadTasks(statuses, reverseDeps);

        var anyClaimed = false;
        var anyUnblockedPending = false;
        var anyViableMatchingPending = false;

        foreach (var (id, info) in statuses)
        {
            if (string.Equals(info.Status, "claimed", StringComparison.Ordinal))
            {
                anyClaimed = true;
            }
            else if (string.Equals(info.Status, "pending", StringComparison.Ordinal))
            {
                if (!hasIncompleteDep.Contains(id))
                {
                    anyUnblockedPending = true;
                }

                if ((role is null || string.Equals(info.Role, role, StringComparison.Ordinal)) && !dead.Contains(id))
                {
                    anyViableMatchingPending = true;
                }
            }
        }

        if (!anyViableMatchingPending)
        {
            return false;
        }

        return anyClaimed || anyUnblockedPending;
    }

    private static (
        Dictionary<long, (string Status, string? Role)> Statuses,
        Dictionary<long, List<long>> ReverseDeps,
        HashSet<long> HasIncompleteDep) LoadGraphState(SqliteConnection conn)
    {
        var statuses = new Dictionary<long, (string Status, string? Role)>();
        using (var taskCmd = conn.CreateCommand())
        {
            taskCmd.CommandText = "SELECT id, status, role FROM swarm_tasks;";
            using var reader = taskCmd.ExecuteReader();
            while (reader.Read())
            {
                statuses[reader.GetInt64(0)] = (
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }

        var reverseDeps = new Dictionary<long, List<long>>();
        var hasIncompleteDep = new HashSet<long>();
        using (var depCmd = conn.CreateCommand())
        {
            depCmd.CommandText = "SELECT task_id, depends_on_id FROM swarm_task_deps;";
            using var reader = depCmd.ExecuteReader();
            while (reader.Read())
            {
                var taskId = reader.GetInt64(0);
                var depId = reader.GetInt64(1);
                AddEdge(reverseDeps, depId, taskId);

                if (statuses.TryGetValue(depId, out var depInfo) &&
                    !string.Equals(depInfo.Status, "done", StringComparison.Ordinal))
                {
                    hasIncompleteDep.Add(taskId);
                }
            }
        }

        return (statuses, reverseDeps, hasIncompleteDep);
    }

    private static HashSet<long> ComputeDeadTasks(
        Dictionary<long, (string Status, string? Role)> statuses,
        Dictionary<long, List<long>> reverseDeps)
    {
        var dead = new HashSet<long>();
        var queue = new Queue<long>();

        foreach (var (id, info) in statuses)
        {
            if (info.Status is "failed" or "cancelled")
            {
                if (dead.Add(id))
                {
                    queue.Enqueue(id);
                }
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (reverseDeps.TryGetValue(current, out var dependents))
            {
                foreach (var dependent in dependents)
                {
                    if (dead.Add(dependent))
                    {
                        queue.Enqueue(dependent);
                    }
                }
            }
        }

        return dead;
    }

    private static bool HasAnyDeps(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM swarm_task_deps);";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) != 0L;
    }

    private static TaskRecord? ReadTaskById(SqliteConnection conn, long taskId)
    {
        TaskRecord? task;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {TaskSelectColumns} FROM swarm_tasks WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", taskId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            task = ReadTask(reader);
        }

        var depsWithStatus = LoadDepsWithStatus(conn, [taskId]);
        if (depsWithStatus.TryGetValue(taskId, out var depInfo) && depInfo.DepIds.Count > 0)
        {
            var isBlocked = string.Equals(task.Status, "pending", StringComparison.Ordinal) && depInfo.HasIncompleteDep;
            task = task with { DependsOn = depInfo.DepIds, IsBlocked = isBlocked };
        }

        return task;
    }

    private static Dictionary<long, List<long>> LoadDepsForTaskIds(SqliteConnection conn, List<long> taskIds)
    {
        var result = new Dictionary<long, List<long>>();
        if (taskIds.Count == 0)
        {
            return result;
        }

        using var cmd = conn.CreateCommand();
        var paramNames = new string[taskIds.Count];
        for (var i = 0; i < taskIds.Count; i++)
        {
            paramNames[i] = $"@p{i}";
            cmd.Parameters.AddWithValue(paramNames[i], taskIds[i]);
        }

        cmd.CommandText = $"""
            SELECT task_id, depends_on_id
            FROM swarm_task_deps
            WHERE task_id IN ({string.Join(", ", paramNames)})
            ORDER BY task_id ASC, depends_on_id ASC;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            AddEdge(result, reader.GetInt64(0), reader.GetInt64(1));
        }

        return result;
    }

    private static Dictionary<long, (List<long> DepIds, bool HasIncompleteDep)> LoadDepsWithStatus(
        SqliteConnection conn,
        List<long> taskIds)
    {
        var result = new Dictionary<long, (List<long> DepIds, bool HasIncompleteDep)>();
        if (taskIds.Count == 0)
        {
            return result;
        }

        const int chunkSize = 500;
        for (var offset = 0; offset < taskIds.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, taskIds.Count - offset);
            using var cmd = conn.CreateCommand();
            var paramNames = new string[count];
            for (var i = 0; i < count; i++)
            {
                paramNames[i] = $"@p{i}";
                cmd.Parameters.AddWithValue(paramNames[i], taskIds[offset + i]);
            }

            cmd.CommandText = $"""
                SELECT d.task_id, d.depends_on_id, dep.status
                FROM swarm_task_deps d
                JOIN swarm_tasks dep ON dep.id = d.depends_on_id
                WHERE d.task_id IN ({string.Join(", ", paramNames)})
                ORDER BY d.task_id ASC, d.depends_on_id ASC;
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var taskId = reader.GetInt64(0);
                var depId = reader.GetInt64(1);
                var depStatus = reader.GetString(2);
                var incomplete = !string.Equals(depStatus, "done", StringComparison.Ordinal);

                if (!result.TryGetValue(taskId, out var entry))
                {
                    entry = ([], false);
                }

                entry.DepIds.Add(depId);
                result[taskId] = (entry.DepIds, entry.HasIncompleteDep || incomplete);
            }
        }

        return result;
    }

    private static List<TaskEventRecord> QueryEventsInternal(
        SqliteConnection conn,
        long? taskId,
        int? limit,
        bool ascending)
    {
        var events = new List<TaskEventRecord>();
        using var cmd = conn.CreateCommand();

        var whereClause = taskId.HasValue ? "WHERE task_id = @taskId" : string.Empty;
        var orderClause = ascending ? "ORDER BY id ASC" : "ORDER BY id DESC";
        var limitClause = limit.HasValue ? "LIMIT @limit" : string.Empty;

        cmd.CommandText = $"SELECT id, task_id, event_type, worker_id, message, created_at FROM swarm_events {whereClause} {orderClause} {limitClause};";
        if (taskId.HasValue)
        {
            cmd.Parameters.AddWithValue("@taskId", taskId.Value);
        }

        if (limit.HasValue)
        {
            cmd.Parameters.AddWithValue("@limit", limit.Value);
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            events.Add(new TaskEventRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5)));
        }

        return events;
    }

    private static void RecordEvent(
        SqliteConnection conn,
        long taskId,
        string eventType,
        string? workerId,
        string? message)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO swarm_events (task_id, event_type, worker_id, message)
            VALUES (@taskId, @eventType, @workerId, @message);
            """;
        cmd.Parameters.AddWithValue("@taskId", taskId);
        cmd.Parameters.AddWithValue("@eventType", eventType);
        cmd.Parameters.AddWithValue("@workerId", (object?)workerId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@message", (object?)message ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static void UpsertWorker(SqliteConnection conn, string workerId, long? pid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO swarm_workers (worker_id, pid, status, last_heartbeat)
            VALUES (@worker, @pid, 'active', unixepoch())
            ON CONFLICT(worker_id) DO UPDATE SET
                pid = COALESCE(excluded.pid, swarm_workers.pid),
                status = 'active',
                last_heartbeat = unixepoch();
            """;
        cmd.Parameters.AddWithValue("@worker", workerId);
        cmd.Parameters.AddWithValue("@pid", pid.HasValue ? pid.Value : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static TaskRecord ReadTask(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);
        string? key = reader.IsDBNull(1) ? null : reader.GetString(1);
        var title = reader.GetString(2);
        var payloadJson = reader.GetString(3);
        string? role = reader.IsDBNull(4) ? null : reader.GetString(4);
        var priority = reader.GetInt32(5);
        var status = reader.GetString(6);
        string? workerId = reader.IsDBNull(7) ? null : reader.GetString(7);
        var attempts = reader.GetInt32(8);
        var maxAttempts = reader.GetInt32(9);
        string? resultSummary = reader.IsDBNull(10) ? null : reader.GetString(10);
        string? errorMessage = reader.IsDBNull(11) ? null : reader.GetString(11);
        var createdAt = reader.GetInt64(12);
        long? claimedAt = reader.IsDBNull(13) ? null : reader.GetInt64(13);
        long? heartbeatAt = reader.IsDBNull(14) ? null : reader.GetInt64(14);
        long? completedAt = reader.IsDBNull(15) ? null : reader.GetInt64(15);

        return new TaskRecord(
            Id: id,
            Title: title,
            Payload: JsonHelpers.ParsePayload(payloadJson),
            Status: status,
            WorkerId: workerId,
            Attempts: attempts,
            MaxAttempts: maxAttempts,
            ResultSummary: resultSummary,
            ErrorMessage: errorMessage,
            CreatedAt: createdAt,
            ClaimedAt: claimedAt,
            HeartbeatAt: heartbeatAt,
            CompletedAt: completedAt,
            Key: key,
            Role: role,
            Priority: priority,
            DependsOn: null,
            IsBlocked: false);
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static T ExecuteImmediateTransaction<T>(SqliteConnection conn, Func<SqliteConnection, T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                ExecuteNonQuery(conn, "BEGIN IMMEDIATE;");
                try
                {
                    var result = action(conn);
                    ExecuteNonQuery(conn, "COMMIT;");
                    return result;
                }
                catch
                {
                    try
                    {
                        ExecuteNonQuery(conn, "ROLLBACK;");
                    }
                    catch
                    {
                        // Ignore rollback errors so the original exception surfaces.
                    }

                    throw;
                }
            }
            catch (SqliteException ex) when (attempt < MaxRetryAttempts && ex.SqliteErrorCode is SqliteBusy or SqliteLocked)
            {
                SleepBackoff(attempt);
            }
        }
    }

    private static void SleepBackoff(int attempt)
    {
        var baseMs = Math.Min(32, 1 << Math.Min(attempt - 1, 5));
        var delayMs = baseMs + Random.Shared.Next(0, baseMs + 1);
        Thread.Sleep(delayMs);
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string ExecutePragmaScalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var result = cmd.ExecuteScalar();
        return result?.ToString() ?? string.Empty;
    }
}
