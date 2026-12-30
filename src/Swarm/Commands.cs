using System.Text.Json;

namespace Swarm;

internal sealed class SwarmException(string code, string message, int exitCode = 1) : Exception(message)
{
    public string Code { get; } = code;
    public int ExitCode { get; } = exitCode;
}

internal static class Commands
{
    private const int DefaultReapTimeoutSeconds = 120;
    private const int DefaultMaxAttempts = 3;
    private const int DefaultLogLimit = 50;
    private const int DefaultWaitIntervalMs = 50;
    private const int MinWaitIntervalMs = 10;

    public const string UsageText = """
        swarm - SQLite-backed task queue for parallel AI coding agents

        Usage:
          swarm init [--db <path>] [--no-skill] [--force]
          swarm seed [--file <path>] [--db <path>]
          swarm add --title <text> [--payload <json>] [--key <key>] [--role <role>] [--priority <int>] [--max-attempts <int>] [--depends-on <k1,k2>] [--db <path>]
          swarm claim --worker <id> [--pid <pid>] [--role <role>] [--count <n>] [--reap-timeout <seconds>] [--dead-pids] [--wait <seconds>] [--db <path>]
          swarm heartbeat --worker <id> --task <id> [--db <path>]
          swarm done --worker <id> --task <id> --summary <text> [--db <path>]
          swarm fail --worker <id> --task <id> --error <text> [--db <path>]
          swarm reap [--timeout <seconds>] [--dead-pids] [--db <path>]
          swarm retry --task <id> [--max-attempts <int>] [--db <path>]
          swarm cancel --task <id> [--reason <text>] [--db <path>]
          swarm show --task <id> [--db <path>]
          swarm log [--task <id>] [--limit <n>] [--db <path>]
          swarm wait [--timeout <seconds>] [--interval <ms>] [--db <path>]
          swarm batch [--db <path>]
          swarm status [--db <path>] [--ui]
          swarm --ui [--db <path>]

        Defaults:
          --db        .swarm/state.db
          --timeout   120
          --limit     50
          --interval  50
        """;

    public static int Run(string[] args)
    {
        if (args.Length == 0 || IsHelpToken(args[0]))
        {
            Console.Out.WriteLine(UsageText);
            return 0;
        }

        string? command = null;
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uiFlag = false;
        var noSkillFlag = false;
        var forceFlag = false;
        var deadPidsFlag = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelpToken(token))
            {
                Console.Out.WriteLine(UsageText);
                return 0;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var eqIndex = token.IndexOf('=');
                var name = eqIndex >= 0 ? token[2..eqIndex] : token[2..];

                if (string.IsNullOrEmpty(name))
                {
                    throw new SwarmException("invalid_args", $"Invalid option: '{token}'.", 2);
                }

                if (string.Equals(name, "ui", StringComparison.OrdinalIgnoreCase))
                {
                    uiFlag = ParseBooleanFlag(token, eqIndex, "ui");
                    continue;
                }

                if (string.Equals(name, "no-skill", StringComparison.OrdinalIgnoreCase))
                {
                    noSkillFlag = ParseBooleanFlag(token, eqIndex, "no-skill");
                    continue;
                }

                if (string.Equals(name, "force", StringComparison.OrdinalIgnoreCase))
                {
                    forceFlag = ParseBooleanFlag(token, eqIndex, "force");
                    continue;
                }

                if (string.Equals(name, "dead-pids", StringComparison.OrdinalIgnoreCase))
                {
                    deadPidsFlag = ParseBooleanFlag(token, eqIndex, "dead-pids");
                    continue;
                }

                string value;
                if (eqIndex >= 0)
                {
                    value = token[(eqIndex + 1)..];
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new SwarmException("invalid_args", $"Missing value for option '--{name}'.", 2);
                    }

                    value = args[++i];
                }

                options[name] = value;
                continue;
            }

            if (token.StartsWith('-'))
            {
                throw new SwarmException("invalid_args", $"Unknown option: '{token}'.", 2);
            }

            if (command is null)
            {
                command = token.ToLowerInvariant();
            }
            else
            {
                throw new SwarmException("invalid_args", $"Unexpected argument: '{token}'.", 2);
            }
        }

        if (command is null)
        {
            if (uiFlag)
            {
                command = "status";
            }
            else
            {
                throw new SwarmException("invalid_args", "No command specified. Use --help for usage.", 2);
            }
        }

        var dbPath = GetOptional(options, "db") ?? Db.DefaultDbPath;
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new SwarmException("invalid_args", "Option '--db' cannot be empty.", 2);
        }

        switch (command)
        {
            case "init":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, true, deadPidsFlag, false, "db");
                var initDb = Db.Init(dbPath);
                var (skillPath, skillAction) = SkillInstaller.Install(noSkillFlag, forceFlag);
                WriteJson(
                    initDb with { Skill = skillPath, SkillAction = skillAction },
                    SwarmJsonContext.Default.InitResponse);
                return 0;

            case "seed":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "file");
                var tasks = ReadSeedTasks(GetOptional(options, "file"));
                WriteJson(Db.Seed(dbPath, tasks), SwarmJsonContext.Default.SeedResponse);
                return 0;

            case "add":
                RejectUnknownOptions(
                    options,
                    uiFlag,
                    false,
                    noSkillFlag,
                    forceFlag,
                    false,
                    deadPidsFlag,
                    false,
                    "db",
                    "title",
                    "payload",
                    "key",
                    "role",
                    "priority",
                    "max-attempts",
                    "depends-on");
                var addTitle = GetRequired(options, "title");
                var addPayload = options.TryGetValue("payload", out var payloadRaw)
                    ? ParsePayloadJson(payloadRaw)
                    : ParsePayloadJson("{}");
                var addKey = GetOptionalTrimmedNonEmpty(options, "key");
                var addRole = GetOptionalTrimmedNonEmpty(options, "role");
                var addPriority = options.TryGetValue("priority", out var priorityRaw)
                    ? ParseInt(priorityRaw, "priority")
                    : 0;
                var addMaxAttempts = DefaultMaxAttempts;
                if (options.TryGetValue("max-attempts", out var addMaxAttemptsRaw))
                {
                    addMaxAttempts = ParseInt(addMaxAttemptsRaw, "max-attempts");
                    if (addMaxAttempts < 1)
                    {
                        throw new SwarmException("invalid_args", "Option '--max-attempts' must be >= 1.", 2);
                    }
                }

                List<string>? addDependsOn = null;
                if (options.TryGetValue("depends-on", out var dependsOnRaw))
                {
                    addDependsOn = ParseDependsOn(dependsOnRaw);
                }

                var addInput = new SeedTaskInput(
                    addTitle,
                    addPayload,
                    addMaxAttempts,
                    addKey,
                    addRole,
                    addPriority,
                    addDependsOn);
                WriteJson(Db.Add(dbPath, addInput), SwarmJsonContext.Default.AddResponse);
                return 0;

            case "claim":
                RejectUnknownOptions(
                    options,
                    uiFlag,
                    false,
                    noSkillFlag,
                    forceFlag,
                    false,
                    deadPidsFlag,
                    true,
                    "db",
                    "worker",
                    "pid",
                    "role",
                    "count",
                    "reap-timeout",
                    "wait");
                var claimWorker = GetRequired(options, "worker");
                long? pid = null;
                if (options.TryGetValue("pid", out var pidRaw))
                {
                    pid = ParseLong(pidRaw, "pid");
                    if (pid <= 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--pid' must be a positive integer.", 2);
                    }
                }

                var claimRole = GetOptionalTrimmedNonEmpty(options, "role");
                var claimCount = 1;
                if (options.TryGetValue("count", out var countRaw))
                {
                    claimCount = ParseInt(countRaw, "count");
                    if (claimCount < 1)
                    {
                        throw new SwarmException("invalid_args", "Option '--count' must be >= 1.", 2);
                    }
                }

                int? reapTimeout = null;
                if (options.TryGetValue("reap-timeout", out var reapTimeoutRaw))
                {
                    reapTimeout = ParseInt(reapTimeoutRaw, "reap-timeout");
                    if (reapTimeout < 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--reap-timeout' must be non-negative.", 2);
                    }
                }

                int? waitSeconds = null;
                if (options.TryGetValue("wait", out var waitRaw))
                {
                    waitSeconds = ParseInt(waitRaw, "wait");
                    if (waitSeconds < 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--wait' must be non-negative.", 2);
                    }
                }

                if (claimCount > 1)
                {
                    WriteJson(
                        Db.ClaimBatch(dbPath, claimWorker, pid, claimCount, claimRole, reapTimeout, deadPidsFlag),
                        SwarmJsonContext.Default.ClaimBatchResponse);
                }
                else
                {
                    WriteJson(
                        Db.Claim(dbPath, claimWorker, pid, claimRole, reapTimeout, waitSeconds, deadPidsFlag),
                        SwarmJsonContext.Default.ClaimResponse);
                }

                return 0;

            case "batch":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db");
                return RunBatch(dbPath);

            case "heartbeat":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "worker", "task");
                var hbWorker = GetRequired(options, "worker");
                var hbTask = ParseLong(GetRequired(options, "task"), "task");
                WriteJson(Db.Heartbeat(dbPath, hbWorker, hbTask), SwarmJsonContext.Default.HeartbeatResponse);
                return 0;

            case "done":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "worker", "task", "summary");
                var doneWorker = GetRequired(options, "worker");
                var doneTask = ParseLong(GetRequired(options, "task"), "task");
                var summary = GetRequiredAllowEmpty(options, "summary");
                WriteJson(Db.Done(dbPath, doneWorker, doneTask, summary), SwarmJsonContext.Default.DoneResponse);
                return 0;

            case "fail":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "worker", "task", "error");
                var failWorker = GetRequired(options, "worker");
                var failTask = ParseLong(GetRequired(options, "task"), "task");
                var error = GetRequiredAllowEmpty(options, "error");
                WriteJson(Db.Fail(dbPath, failWorker, failTask, error), SwarmJsonContext.Default.FailResponse);
                return 0;

            case "reap":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, true, "db", "timeout");
                var timeout = DefaultReapTimeoutSeconds;
                if (options.TryGetValue("timeout", out var timeoutRaw))
                {
                    timeout = ParseInt(timeoutRaw, "timeout");
                    if (timeout < 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--timeout' must be non-negative.", 2);
                    }
                }

                WriteJson(Db.Reap(dbPath, timeout, deadPidsFlag), SwarmJsonContext.Default.ReapResponse);
                return 0;

            case "retry":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "task", "max-attempts");
                var retryTask = ParseLong(GetRequired(options, "task"), "task");
                int? retryMaxAttempts = null;
                if (options.TryGetValue("max-attempts", out var retryMaxAttemptsRaw))
                {
                    retryMaxAttempts = ParseInt(retryMaxAttemptsRaw, "max-attempts");
                    if (retryMaxAttempts < 1)
                    {
                        throw new SwarmException("invalid_args", "Option '--max-attempts' must be >= 1.", 2);
                    }
                }

                WriteJson(Db.Retry(dbPath, retryTask, retryMaxAttempts), SwarmJsonContext.Default.RetryResponse);
                return 0;

            case "cancel":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "task", "reason");
                var cancelTask = ParseLong(GetRequired(options, "task"), "task");
                var cancelReason = GetOptional(options, "reason");
                WriteJson(Db.Cancel(dbPath, cancelTask, cancelReason), SwarmJsonContext.Default.CancelResponse);
                return 0;

            case "show":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "task");
                var showTask = ParseLong(GetRequired(options, "task"), "task");
                WriteJson(Db.Show(dbPath, showTask), SwarmJsonContext.Default.ShowResponse);
                return 0;

            case "log":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "task", "limit");
                long? logTask = null;
                if (options.TryGetValue("task", out var logTaskRaw))
                {
                    logTask = ParseLong(logTaskRaw, "task");
                }

                var logLimit = DefaultLogLimit;
                if (options.TryGetValue("limit", out var logLimitRaw))
                {
                    logLimit = ParseInt(logLimitRaw, "limit");
                    if (logLimit < 1)
                    {
                        throw new SwarmException("invalid_args", "Option '--limit' must be >= 1.", 2);
                    }
                }

                WriteJson(Db.Log(dbPath, logTask, logLimit), SwarmJsonContext.Default.LogResponse);
                return 0;

            case "wait":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db", "timeout", "interval");
                int? waitTimeout = null;
                if (options.TryGetValue("timeout", out var waitTimeoutRaw))
                {
                    waitTimeout = ParseInt(waitTimeoutRaw, "timeout");
                    if (waitTimeout < 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--timeout' must be non-negative.", 2);
                    }
                }

                var waitInterval = DefaultWaitIntervalMs;
                if (options.TryGetValue("interval", out var waitIntervalRaw))
                {
                    waitInterval = ParseInt(waitIntervalRaw, "interval");
                    if (waitInterval < MinWaitIntervalMs)
                    {
                        throw new SwarmException("invalid_args", $"Option '--interval' must be >= {MinWaitIntervalMs}.", 2);
                    }
                }

                WriteJson(Db.Wait(dbPath, waitTimeout, waitInterval), SwarmJsonContext.Default.WaitResponse);
                return 0;

            case "status":
                RejectUnknownOptions(options, uiFlag, true, noSkillFlag, forceFlag, false, deadPidsFlag, false, "db");
                if (uiFlag)
                {
                    return Dashboard.Run(dbPath);
                }

                var snapshot = Db.QuerySnapshot(dbPath, forDashboard: false, taskLimit: 25);
                var statusResponse = new StatusResponse(
                    snapshot.Db,
                    snapshot.Counts,
                    snapshot.ProgressPercent,
                    snapshot.Workers,
                    snapshot.Tasks);
                WriteJson(statusResponse, SwarmJsonContext.Default.StatusResponse);
                return 0;

            default:
                throw new SwarmException("invalid_args", $"Unknown command: '{command}'. Use --help for usage.", 2);
        }
    }

    private static List<SeedTaskInput> ReadSeedTasks(string? filePath)
    {
        string rawJson;
        if (!string.IsNullOrEmpty(filePath))
        {
            if (!File.Exists(filePath))
            {
                throw new SwarmException("file_not_found", $"Seed file not found: {filePath}");
            }

            rawJson = File.ReadAllText(filePath);
        }
        else
        {
            rawJson = Console.In.ReadToEnd();
        }

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new SwarmException("invalid_input", "Seed input is empty. Provide a JSON array via --file or stdin.", 2);
        }

        List<SeedTaskInput>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(rawJson, SwarmJsonContext.Default.ListSeedTaskInput);
        }
        catch (JsonException ex)
        {
            throw new SwarmException("invalid_json", $"Invalid seed JSON: {ex.Message}", 2);
        }

        if (parsed is null)
        {
            throw new SwarmException("invalid_input", "Seed input must be a JSON array of task objects.", 2);
        }

        for (var i = 0; i < parsed.Count; i++)
        {
            var item = parsed[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Title))
            {
                throw new SwarmException("invalid_input", $"Seed task at index {i} is missing a non-empty 'title'.", 2);
            }

            if (item.MaxAttempts.HasValue && item.MaxAttempts.Value < 1)
            {
                throw new SwarmException("invalid_input", $"Seed task at index {i} must have 'maxAttempts' >= 1.", 2);
            }
        }

        return parsed;
    }

    private static bool IsHelpToken(string token) =>
        string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "help", StringComparison.OrdinalIgnoreCase);

    private static string? GetOptional(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) ? value : null;

    private static string? GetOptionalTrimmedNonEmpty(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out var value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new SwarmException("invalid_args", $"Option '--{key}' cannot be empty.", 2);
        }

        return trimmed;
    }

    private static JsonElement ParsePayloadJson(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new SwarmException("invalid_json", $"Invalid JSON for '--payload': {ex.Message}", 2);
        }
    }

    private static List<string> ParseDependsOn(string raw)
    {
        var parts = raw.Split(',');
        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                result.Add(trimmed);
            }
        }

        if (result.Count == 0)
        {
            throw new SwarmException("invalid_args", "Option '--depends-on' must contain at least one dependency key or ID.", 2);
        }

        return result;
    }

    private static string GetRequired(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new SwarmException("invalid_args", $"Missing required option '--{key}'.", 2);
        }

        return value;
    }

    private static string GetRequiredAllowEmpty(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out var value))
        {
            throw new SwarmException("invalid_args", $"Missing required option '--{key}'.", 2);
        }

        return value;
    }

    private static long ParseLong(string raw, string optionName)
    {
        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new SwarmException("invalid_args", $"Option '--{optionName}' must be an integer, got '{raw}'.", 2);
        }

        return value;
    }

    private static int ParseInt(string raw, string optionName)
    {
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new SwarmException("invalid_args", $"Option '--{optionName}' must be an integer, got '{raw}'.", 2);
        }

        return value;
    }

    private static bool ParseBooleanFlag(string token, int eqIndex, string flagName)
    {
        if (eqIndex < 0)
        {
            return true;
        }

        var boolVal = token[(eqIndex + 1)..];
        if (string.Equals(boolVal, "true", StringComparison.OrdinalIgnoreCase) || boolVal == "1")
        {
            return true;
        }

        if (string.Equals(boolVal, "false", StringComparison.OrdinalIgnoreCase) || boolVal == "0")
        {
            return false;
        }

        throw new SwarmException("invalid_args", $"Invalid value for --{flagName}: '{boolVal}'.", 2);
    }

    private static void RejectUnknownOptions(
        Dictionary<string, string> options,
        bool uiFlag,
        bool allowUi,
        bool noSkillFlag,
        bool forceFlag,
        bool allowSkillFlags,
        bool deadPidsFlag,
        bool allowDeadPids,
        params string[] allowed)
    {
        if (uiFlag && !allowUi)
        {
            throw new SwarmException("invalid_args", "Option '--ui' is only valid with 'status' or as 'swarm --ui'.", 2);
        }

        if (noSkillFlag && !allowSkillFlags)
        {
            throw new SwarmException("invalid_args", "Option '--no-skill' is only valid with 'init'.", 2);
        }

        if (forceFlag && !allowSkillFlags)
        {
            throw new SwarmException("invalid_args", "Option '--force' is only valid with 'init'.", 2);
        }

        if (deadPidsFlag && !allowDeadPids)
        {
            throw new SwarmException("invalid_args", "Option '--dead-pids' is only valid with 'reap'.", 2);
        }

        foreach (var key in options.Keys)
        {
            var found = false;
            foreach (var name in allowed)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                throw new SwarmException("invalid_args", $"Unknown option '--{key}' for this command.", 2);
            }
        }
    }

    private static int RunBatch(string dbPath)
    {
        var (conn, _) = Db.OpenReadWrite(dbPath, ensureWal: true);
        using (conn)
        {
            Db.EnsureSchema(conn);

            string? line;
            while ((line = Console.In.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var req = JsonSerializer.Deserialize(line, SwarmJsonContext.Default.BatchRequest);
                    if (req is null || string.IsNullOrWhiteSpace(req.Cmd))
                    {
                        throw new SwarmException("invalid_args", "Batch request requires a non-empty 'cmd'.", 2);
                    }

                    var cmd = req.Cmd.Trim().ToLowerInvariant();
                    switch (cmd)
                    {
                        case "seed":
                            if (req.Tasks is null)
                            {
                                throw new SwarmException("invalid_input", "Batch 'seed' requires a 'tasks' array.", 2);
                            }

                            ValidateSeedTasks(req.Tasks);
                            WriteJson(Db.SeedOnConnection(conn, req.Tasks), SwarmJsonContext.Default.SeedResponse);
                            break;

                        case "add":
                            if (string.IsNullOrWhiteSpace(req.Title))
                            {
                                throw new SwarmException("invalid_args", "Batch 'add' requires a non-empty 'title'.", 2);
                            }

                            if (req.MaxAttempts.HasValue && req.MaxAttempts.Value < 1)
                            {
                                throw new SwarmException("invalid_args", "'maxAttempts' must be >= 1.", 2);
                            }

                            var addInput = new SeedTaskInput(
                                req.Title,
                                req.Payload,
                                req.MaxAttempts ?? DefaultMaxAttempts,
                                req.Key,
                                req.Role,
                                req.Priority ?? 0,
                                req.DependsOn);
                            WriteJson(Db.AddOnConnection(conn, addInput), SwarmJsonContext.Default.AddResponse);
                            break;

                        case "claim":
                            if (string.IsNullOrWhiteSpace(req.Worker))
                            {
                                throw new SwarmException("invalid_args", "Batch 'claim' requires 'worker'.", 2);
                            }

                            if (req.Pid.HasValue && req.Pid.Value <= 0)
                            {
                                throw new SwarmException("invalid_args", "'pid' must be positive.", 2);
                            }

                            if (req.ReapTimeout.HasValue && req.ReapTimeout.Value < 0)
                            {
                                throw new SwarmException("invalid_args", "'reapTimeout' must be non-negative.", 2);
                            }

                            if (req.Count.HasValue && req.Count.Value > 1)
                            {
                                WriteJson(
                                    Db.ClaimBatchOnConnection(conn, req.Worker, req.Pid, req.Count.Value, req.Role, req.ReapTimeout, req.DeadPids ?? false),
                                    SwarmJsonContext.Default.ClaimBatchResponse);
                            }
                            else
                            {
                                if (req.Count.HasValue && req.Count.Value < 1)
                                {
                                    throw new SwarmException("invalid_args", "'count' must be >= 1.", 2);
                                }

                                WriteJson(
                                    Db.ClaimOnConnection(conn, req.Worker, req.Pid, req.Role, req.ReapTimeout, null, req.DeadPids ?? false),
                                    SwarmJsonContext.Default.ClaimResponse);
                            }

                            break;

                        case "heartbeat":
                            if (string.IsNullOrWhiteSpace(req.Worker) || !req.Task.HasValue)
                            {
                                throw new SwarmException("invalid_args", "Batch 'heartbeat' requires 'worker' and 'task'.", 2);
                            }

                            WriteJson(Db.HeartbeatOnConnection(conn, req.Worker, req.Task.Value), SwarmJsonContext.Default.HeartbeatResponse);
                            break;

                        case "done":
                            if (string.IsNullOrWhiteSpace(req.Worker) || !req.Task.HasValue || req.Summary is null)
                            {
                                throw new SwarmException("invalid_args", "Batch 'done' requires 'worker', 'task', and 'summary'.", 2);
                            }

                            WriteJson(Db.DoneOnConnection(conn, req.Worker, req.Task.Value, req.Summary), SwarmJsonContext.Default.DoneResponse);
                            break;

                        case "fail":
                            if (string.IsNullOrWhiteSpace(req.Worker) || !req.Task.HasValue || req.Error is null)
                            {
                                throw new SwarmException("invalid_args", "Batch 'fail' requires 'worker', 'task', and 'error'.", 2);
                            }

                            WriteJson(Db.FailOnConnection(conn, req.Worker, req.Task.Value, req.Error), SwarmJsonContext.Default.FailResponse);
                            break;

                        case "reap":
                            var reapTimeout = req.Timeout ?? DefaultReapTimeoutSeconds;
                            if (reapTimeout < 0)
                            {
                                throw new SwarmException("invalid_args", "'timeout' must be non-negative.", 2);
                            }

                            WriteJson(Db.ReapOnConnection(conn, reapTimeout, req.DeadPids ?? false), SwarmJsonContext.Default.ReapResponse);
                            break;

                        case "retry":
                            if (!req.Task.HasValue)
                            {
                                throw new SwarmException("invalid_args", "Batch 'retry' requires 'task'.", 2);
                            }

                            WriteJson(Db.RetryOnConnection(conn, req.Task.Value, req.MaxAttempts), SwarmJsonContext.Default.RetryResponse);
                            break;

                        case "cancel":
                            if (!req.Task.HasValue)
                            {
                                throw new SwarmException("invalid_args", "Batch 'cancel' requires 'task'.", 2);
                            }

                            WriteJson(Db.CancelOnConnection(conn, req.Task.Value, req.Reason), SwarmJsonContext.Default.CancelResponse);
                            break;

                        case "show":
                            if (!req.Task.HasValue)
                            {
                                throw new SwarmException("invalid_args", "Batch 'show' requires 'task'.", 2);
                            }

                            WriteJson(Db.ShowOnConnection(conn, req.Task.Value), SwarmJsonContext.Default.ShowResponse);
                            break;

                        case "log":
                            var limit = req.Limit ?? DefaultLogLimit;
                            if (limit < 1)
                            {
                                throw new SwarmException("invalid_args", "'limit' must be >= 1.", 2);
                            }

                            WriteJson(Db.LogOnConnection(conn, req.Task, limit), SwarmJsonContext.Default.LogResponse);
                            break;

                        case "status":
                            var snap = Db.QuerySnapshot(conn, dbPath, forDashboard: false, taskLimit: 25);
                            WriteJson(
                                new StatusResponse(snap.Db, snap.Counts, snap.ProgressPercent, snap.Workers, snap.Tasks),
                                SwarmJsonContext.Default.StatusResponse);
                            break;

                        default:
                            throw new SwarmException("invalid_args", $"Unknown batch cmd: '{cmd}'.", 2);
                    }
                }
                catch (JsonException ex)
                {
                    WriteJson(new ErrorResponse($"Invalid batch JSON: {ex.Message}", "invalid_json"), SwarmJsonContext.Default.ErrorResponse);
                }
                catch (SwarmException ex)
                {
                    WriteJson(new ErrorResponse(ex.Message, ex.Code), SwarmJsonContext.Default.ErrorResponse);
                }
                catch (Exception ex)
                {
                    WriteJson(new ErrorResponse(ex.Message, "internal_error"), SwarmJsonContext.Default.ErrorResponse);
                }

                Console.Out.Flush();
            }
        }

        return 0;
    }

    private static void ValidateSeedTasks(List<SeedTaskInput> parsed)
    {
        for (var i = 0; i < parsed.Count; i++)
        {
            var item = parsed[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Title))
            {
                throw new SwarmException("invalid_input", $"Seed task at index {i} is missing a non-empty 'title'.", 2);
            }

            if (item.MaxAttempts.HasValue && item.MaxAttempts.Value < 1)
            {
                throw new SwarmException("invalid_input", $"Seed task at index {i} must have 'maxAttempts' >= 1.", 2);
            }
        }
    }

    private static void WriteJson<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        Console.Out.WriteLine(json);
    }
}
