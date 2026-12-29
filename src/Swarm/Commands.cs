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

    public const string UsageText = """
        swarm - SQLite-backed task queue for parallel AI coding agents

        Usage:
          swarm init [--db <path>] [--no-skill] [--force]
          swarm seed [--file <path>] [--db <path>]
          swarm claim --worker <id> [--pid <pid>] [--db <path>]
          swarm heartbeat --worker <id> --task <id> [--db <path>]
          swarm done --worker <id> --task <id> --summary <text> [--db <path>]
          swarm fail --worker <id> --task <id> --error <text> [--db <path>]
          swarm reap [--timeout <seconds>] [--db <path>]
          swarm status [--db <path>] [--ui]
          swarm --ui [--db <path>]

        Defaults:
          --db       .swarm/state.db
          --timeout  120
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
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, true, "db");
                var initDb = Db.Init(dbPath);
                var (skillPath, skillAction) = SkillInstaller.Install(noSkillFlag, forceFlag);
                WriteJson(
                    initDb with { Skill = skillPath, SkillAction = skillAction },
                    SwarmJsonContext.Default.InitResponse);
                return 0;

            case "seed":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "file");
                var tasks = ReadSeedTasks(GetOptional(options, "file"));
                WriteJson(Db.Seed(dbPath, tasks), SwarmJsonContext.Default.SeedResponse);
                return 0;

            case "claim":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "worker", "pid");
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

                WriteJson(Db.Claim(dbPath, claimWorker, pid), SwarmJsonContext.Default.ClaimResponse);
                return 0;

            case "heartbeat":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "worker", "task");
                var hbWorker = GetRequired(options, "worker");
                var hbTask = ParseLong(GetRequired(options, "task"), "task");
                WriteJson(Db.Heartbeat(dbPath, hbWorker, hbTask), SwarmJsonContext.Default.HeartbeatResponse);
                return 0;

            case "done":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "worker", "task", "summary");
                var doneWorker = GetRequired(options, "worker");
                var doneTask = ParseLong(GetRequired(options, "task"), "task");
                var summary = GetRequiredAllowEmpty(options, "summary");
                WriteJson(Db.Done(dbPath, doneWorker, doneTask, summary), SwarmJsonContext.Default.DoneResponse);
                return 0;

            case "fail":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "worker", "task", "error");
                var failWorker = GetRequired(options, "worker");
                var failTask = ParseLong(GetRequired(options, "task"), "task");
                var error = GetRequiredAllowEmpty(options, "error");
                WriteJson(Db.Fail(dbPath, failWorker, failTask, error), SwarmJsonContext.Default.FailResponse);
                return 0;

            case "reap":
                RejectUnknownOptions(options, uiFlag, false, noSkillFlag, forceFlag, false, "db", "timeout");
                var timeout = DefaultReapTimeoutSeconds;
                if (options.TryGetValue("timeout", out var timeoutRaw))
                {
                    timeout = ParseInt(timeoutRaw, "timeout");
                    if (timeout < 0)
                    {
                        throw new SwarmException("invalid_args", "Option '--timeout' must be non-negative.", 2);
                    }
                }

                WriteJson(Db.Reap(dbPath, timeout), SwarmJsonContext.Default.ReapResponse);
                return 0;

            case "status":
                RejectUnknownOptions(options, uiFlag, true, noSkillFlag, forceFlag, false, "db");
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

    private static void WriteJson<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        Console.Out.WriteLine(json);
    }
}
