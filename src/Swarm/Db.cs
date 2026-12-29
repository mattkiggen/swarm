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
    private const int MaxRetryAttempts = 8;

    static Db()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public static (SqliteConnection Connection, string JournalMode) OpenReadWrite(string dbPath)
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
            var journalMode = ExecutePragmaScalar(conn, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
            ExecuteNonQuery(conn, "PRAGMA synchronous = NORMAL;");
            ExecuteNonQuery(conn, "PRAGMA foreign_keys = ON;");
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
            ExecuteNonQuery(conn, "PRAGMA busy_timeout = 5000;");
            ExecuteNonQuery(conn, "PRAGMA foreign_keys = ON;");
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static void EnsureSchema(SqliteConnection conn)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS swarm_tasks (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'claimed', 'done', 'failed')),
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

            CREATE INDEX IF NOT EXISTS idx_swarm_status ON swarm_tasks (status, created_at);

            CREATE TABLE IF NOT EXISTS swarm_workers (
                worker_id TEXT PRIMARY KEY,
                pid INTEGER,
                status TEXT NOT NULL DEFAULT 'active',
                last_heartbeat INTEGER NOT NULL DEFAULT (unixepoch())
            );
            """;

        ExecuteNonQuery(conn, sql);
    }

    public static InitResponse Init(string dbPath, string? skillPath = null, string skillAction = "skipped")
    {
        var (conn, journalMode) = OpenReadWrite(dbPath);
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

            return ExecuteImmediateTransaction(conn, c =>
            {
                var ids = new List<long>(tasks.Count);
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO swarm_tasks (title, payload_json, max_attempts)
                    VALUES (@title, @payload, @maxAttempts)
                    RETURNING id;
                    """;

                var pTitle = cmd.Parameters.Add("@title", SqliteType.Text);
                var pPayload = cmd.Parameters.Add("@payload", SqliteType.Text);
                var pMaxAttempts = cmd.Parameters.Add("@maxAttempts", SqliteType.Integer);

                foreach (var task in tasks)
                {
                    pTitle.Value = task.Title!;
                    pPayload.Value = task.Payload.HasValue
                        ? task.Payload.Value.GetRawText()
                        : "{}";
                    pMaxAttempts.Value = task.MaxAttempts ?? 3;

                    var id = (long)(cmd.ExecuteScalar()
                        ?? throw new SwarmException("db_error", "Failed to insert seeded task."));
                    ids.Add(id);
                }

                return new SeedResponse(true, ids.Count, ids);
            });
        }
    }

    public static ClaimResponse Claim(string dbPath, string workerId, long? pid)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return ExecuteImmediateTransaction(conn, c =>
            {
                UpsertWorker(c, workerId, pid);

                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    UPDATE swarm_tasks
                    SET status = 'claimed',
                        worker_id = @worker,
                        attempts = attempts + 1,
                        claimed_at = unixepoch(),
                        heartbeat_at = unixepoch()
                    WHERE id = (
                        SELECT id
                        FROM swarm_tasks
                        WHERE status = 'pending'
                        ORDER BY created_at ASC, id ASC
                        LIMIT 1
                    )
                    RETURNING id, title, payload_json, status, worker_id, attempts, max_attempts,
                              result_summary, error_message, created_at, claimed_at, heartbeat_at, completed_at;
                    """;
                cmd.Parameters.AddWithValue("@worker", workerId);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return new ClaimResponse(null);
                }

                return new ClaimResponse(ReadTask(reader));
            });
        }
    }

    public static HeartbeatResponse Heartbeat(string dbPath, string workerId, long taskId)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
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
    }

    public static DoneResponse Done(string dbPath, string workerId, long taskId, string summary)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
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
                return new DoneResponse(true, taskId, workerId, "done", summary);
            });
        }
    }

    public static FailResponse Fail(string dbPath, string workerId, long taskId, string error)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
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
                return new FailResponse(true, taskId, workerId, status, requeued, attempts, maxAttempts, error);
            });
        }
    }

    public static ReapResponse Reap(string dbPath, int timeoutSeconds)
    {
        var (conn, _) = OpenReadWrite(dbPath);
        using (conn)
        {
            return ExecuteImmediateTransaction(conn, c =>
            {
                var taskIds = new List<long>();
                var requeued = 0;
                var failed = 0;

                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = """
                        UPDATE swarm_tasks
                        SET status = CASE WHEN attempts < max_attempts THEN 'pending' ELSE 'failed' END,
                            worker_id = CASE WHEN attempts < max_attempts THEN NULL ELSE worker_id END,
                            claimed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE claimed_at END,
                            heartbeat_at = CASE WHEN attempts < max_attempts THEN NULL ELSE heartbeat_at END,
                            completed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE unixepoch() END,
                            error_message = 'Reaped: worker heartbeat timeout'
                        WHERE status = 'claimed'
                          AND heartbeat_at < unixepoch() - @timeout
                        RETURNING id, status;
                        """;
                    cmd.Parameters.AddWithValue("@timeout", timeoutSeconds);

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt64(0);
                        var status = reader.GetString(1);
                        taskIds.Add(id);
                        if (string.Equals(status, "pending", StringComparison.Ordinal))
                        {
                            requeued++;
                        }
                        else
                        {
                            failed++;
                        }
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

                return new ReapResponse(true, timeoutSeconds, taskIds.Count, requeued, failed, taskIds);
            });
        }
    }

    public static SwarmSnapshot QuerySnapshot(string dbPath, bool forDashboard, int? taskLimit = null)
    {
        using var conn = OpenReadOnly(dbPath);

        long nowUnix;
        using (var nowCmd = conn.CreateCommand())
        {
            nowCmd.CommandText = "SELECT unixepoch();";
            nowUnix = Convert.ToInt64(nowCmd.ExecuteScalar() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        int pending = 0, claimed = 0, done = 0, failed = 0;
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
                }
            }
        }

        var total = pending + claimed + done + failed;
        var progress = total == 0 ? 0.0 : Math.Round(done * 100.0 / total, 1);
        var counts = new StatusCounts(pending, claimed, done, failed, total);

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
                workers.Add(new WorkerStatusRecord(workerId, pid, status, currentTaskId, lastHeartbeat, age));
            }
        }

        var tasks = new List<TaskRecord>();
        using (var taskCmd = conn.CreateCommand())
        {
            if (forDashboard)
            {
                taskCmd.CommandText = taskLimit.HasValue
                    ? """
                        SELECT id, title, payload_json, status, worker_id, attempts, max_attempts,
                               result_summary, error_message, created_at, claimed_at, heartbeat_at, completed_at
                        FROM swarm_tasks
                        ORDER BY CASE status
                            WHEN 'claimed' THEN 0
                            WHEN 'pending' THEN 1
                            WHEN 'failed' THEN 2
                            ELSE 3
                        END, id ASC
                        LIMIT @limit;
                        """
                    : """
                        SELECT id, title, payload_json, status, worker_id, attempts, max_attempts,
                               result_summary, error_message, created_at, claimed_at, heartbeat_at, completed_at
                        FROM swarm_tasks
                        ORDER BY CASE status
                            WHEN 'claimed' THEN 0
                            WHEN 'pending' THEN 1
                            WHEN 'failed' THEN 2
                            ELSE 3
                        END, id ASC;
                        """;
            }
            else
            {
                var limit = taskLimit ?? 25;
                taskCmd.CommandText = """
                    SELECT id, title, payload_json, status, worker_id, attempts, max_attempts,
                           result_summary, error_message, created_at, claimed_at, heartbeat_at, completed_at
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

        return new SwarmSnapshot(dbPath, nowUnix, counts, progress, workers, tasks);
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
        var title = reader.GetString(1);
        var payloadJson = reader.GetString(2);
        var status = reader.GetString(3);
        string? workerId = reader.IsDBNull(4) ? null : reader.GetString(4);
        var attempts = reader.GetInt32(5);
        var maxAttempts = reader.GetInt32(6);
        string? resultSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
        string? errorMessage = reader.IsDBNull(8) ? null : reader.GetString(8);
        var createdAt = reader.GetInt64(9);
        long? claimedAt = reader.IsDBNull(10) ? null : reader.GetInt64(10);
        long? heartbeatAt = reader.IsDBNull(11) ? null : reader.GetInt64(11);
        long? completedAt = reader.IsDBNull(12) ? null : reader.GetInt64(12);

        return new TaskRecord(
            id,
            title,
            JsonHelpers.ParsePayload(payloadJson),
            status,
            workerId,
            attempts,
            maxAttempts,
            resultSummary,
            errorMessage,
            createdAt,
            claimedAt,
            heartbeatAt,
            completedAt);
    }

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
                var delayMs = Random.Shared.Next(25, 151);
                Thread.Sleep(delayMs);
            }
        }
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
