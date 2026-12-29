using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Swarm;

internal static class Dashboard
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Dim = "\x1b[2m";
    private const string Red = "\x1b[31m";
    private const string Green = "\x1b[32m";
    private const string Yellow = "\x1b[33m";
    private const string Cyan = "\x1b[36m";
    private const string White = "\x1b[37m";
    private const string BgBlue = "\x1b[44m";
    private const string BgGreen = "\x1b[42m";
    private const string BgYellow = "\x1b[43m";
    private const string BgRed = "\x1b[41m";
    private const string Black = "\x1b[30m";

    private static readonly char[] Spinner = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

    public static int Run(string dbPath)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Ignore encoding errors when stdout does not support changing encoding.
        }

        using var cts = new CancellationTokenSource();
        void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cts.Cancel();
        }

        Console.CancelKeyPress += OnCancelKeyPress;

        // Enter alternate screen buffer, hide cursor, clear screen.
        Console.Out.Write("\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H");
        Console.Out.Flush();

        var frame = 0;
        var sb = new StringBuilder(4096);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var (width, height) = GetTerminalSize();
                SwarmSnapshot? snapshot = null;
                string? notice = null;

                try
                {
                    snapshot = Db.QuerySnapshot(dbPath, forDashboard: true, taskLimit: null);
                }
                catch (SwarmException ex) when (ex.Code == "db_not_found")
                {
                    notice = $"Waiting for database at {dbPath} ...";
                }
                catch (SqliteException ex)
                {
                    notice = $"SQLite transient error ({ex.SqliteErrorCode}): {ex.Message}";
                }
                catch (Exception ex)
                {
                    notice = $"Error: {ex.Message}";
                }

                sb.Clear();
                RenderFrame(sb, dbPath, snapshot, notice, width, height, frame++);
                Console.Out.Write(sb.ToString());
                Console.Out.Flush();

                if (WaitForNextTickOrQuit(1000, cts.Token))
                {
                    break;
                }
            }

            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            // Reset styles, show cursor, leave alternate screen buffer.
            Console.Out.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
            Console.Out.Flush();
        }
    }

    private static bool WaitForNextTickOrQuit(int totalDelayMs, CancellationToken token)
    {
        var elapsed = 0;
        const int sliceMs = 50;

        while (elapsed < totalDelayMs)
        {
            if (token.IsCancellationRequested)
            {
                return true;
            }

            try
            {
                if (!Console.IsInputRedirected && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key is ConsoleKey.Q or ConsoleKey.Escape)
                    {
                        return true;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Console input may be unavailable in non-interactive hosts; ignore.
            }

            var remaining = totalDelayMs - elapsed;
            var sleep = Math.Min(sliceMs, remaining);
            if (token.WaitHandle.WaitOne(sleep))
            {
                return true;
            }

            elapsed += sleep;
        }

        return token.IsCancellationRequested;
    }

    private static (int Width, int Height) GetTerminalSize()
    {
        try
        {
            var w = Console.WindowWidth;
            var h = Console.WindowHeight;
            if (w <= 0) w = 100;
            if (h <= 0) h = 30;
            return (Math.Max(60, w), Math.Max(16, h));
        }
        catch
        {
            return (100, 30);
        }
    }

    private static void RenderFrame(
        StringBuilder sb,
        string dbPath,
        SwarmSnapshot? snapshot,
        string? notice,
        int width,
        int height,
        int frame)
    {
        var innerWidth = width - 2;
        var spinner = Spinner[frame % Spinner.Length];
        var clock = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        sb.Append("\x1b[H");
        var linesUsed = 0;

        // Top border
        AppendLine(sb, $"{Cyan}┌{new string('─', innerWidth)}┐{Reset}");
        linesUsed++;

        // Title line
        var titleLeft = $" {spinner} SWARM QUEUE DASHBOARD";
        var titleRight = $"{clock} ";
        var titleGap = Math.Max(1, innerWidth - titleLeft.Length - titleRight.Length);
        var titleContent = Truncate(titleLeft + new string(' ', titleGap) + titleRight, innerWidth).PadRight(innerWidth);
        AppendLine(sb, $"{Cyan}│{Reset}{Bold}{White}{titleContent}{Reset}{Cyan}│{Reset}");
        linesUsed++;

        // DB & controls line
        var infoPlain = Truncate($" DB: {dbPath}   |   Refresh: 1s   |   q / Ctrl+C to quit", innerWidth).PadRight(innerWidth);
        AppendLine(sb, $"{Cyan}│{Reset}{Dim}{infoPlain}{Reset}{Cyan}│{Reset}");
        linesUsed++;

        // Progress bar line
        var counts = snapshot?.Counts ?? new StatusCounts(0, 0, 0, 0, 0);
        var pct = snapshot?.ProgressPercent ?? 0.0;
        var pctText = string.Create(CultureInfo.InvariantCulture, $" {pct,5:F1}% ({counts.Done}/{counts.Total})");
        var barWidth = Math.Max(10, innerWidth - pctText.Length - 4);
        var filled = counts.Total == 0 ? 0 : (int)Math.Round(Math.Clamp(pct, 0.0, 100.0) / 100.0 * barWidth);
        filled = Math.Clamp(filled, 0, barWidth);
        var empty = barWidth - filled;
        var padAfterBar = Math.Max(0, innerWidth - (1 + 1 + barWidth + 1 + pctText.Length));
        AppendLine(
            sb,
            $"{Cyan}│{Reset} [{Green}{new string('█', filled)}{Reset}{Dim}{new string('░', empty)}{Reset}]{Bold}{pctText}{Reset}{new string(' ', padAfterBar)}{Cyan}│{Reset}");
        linesUsed++;

        // Bottom border
        AppendLine(sb, $"{Cyan}└{new string('─', innerWidth)}┘{Reset}");
        linesUsed++;

        if (notice is not null)
        {
            AppendLine(sb, $"{Yellow}{Truncate(notice, width)}{Reset}");
            linesUsed++;
        }

        // Status badges
        var badges = string.Create(
            CultureInfo.InvariantCulture,
            $" {BgYellow}{Black}{Bold} PENDING {counts.Pending} {Reset}  " +
            $"{BgBlue}{White}{Bold} CLAIMED {counts.Claimed} {Reset}  " +
            $"{BgGreen}{Black}{Bold} DONE {counts.Done} {Reset}  " +
            $"{BgRed}{White}{Bold} FAILED {counts.Failed} {Reset}  " +
            $"{Dim}TOTAL {counts.Total}{Reset}");
        AppendLine(sb, badges);
        linesUsed++;

        AppendLine(sb, string.Empty);
        linesUsed++;

        // Workers section
        AppendLine(sb, $"{Bold}{Cyan}ACTIVE WORKERS{Reset}");
        linesUsed++;

        const int wWorker = 18;
        const int wPid = 8;
        const int wStatus = 9;
        const int wTask = 7;
        var workerHeader =
            $"{"WORKER".PadRight(wWorker)} {"PID".PadRight(wPid)} {"STATUS".PadRight(wStatus)} {"TASK".PadRight(wTask)} HEARTBEAT AGE";
        AppendLine(sb, $"{Dim}{Truncate(workerHeader, width)}{Reset}");
        linesUsed++;

        var workers = snapshot?.Workers;
        var maxWorkerRows = Math.Clamp((height - linesUsed) / 3, 2, 6);
        if (workers is null || workers.Count == 0)
        {
            AppendLine(sb, $"{Dim}(no workers registered){Reset}");
            linesUsed++;
        }
        else
        {
            var showWorkers = Math.Min(workers.Count, maxWorkerRows);
            for (var i = 0; i < showWorkers; i++)
            {
                var w = workers[i];
                var workerCol = Truncate(w.WorkerId, wWorker).PadRight(wWorker);
                var pidCol = (w.Pid?.ToString(CultureInfo.InvariantCulture) ?? "-").PadRight(wPid);
                var statusCol = Truncate(w.Status, wStatus).PadRight(wStatus);
                var taskCol = (w.CurrentTaskId is long tid ? $"#{tid}" : "-").PadRight(wTask);
                var ageText = FormatDuration(w.HeartbeatAgeSeconds) + " ago";

                var isStale = string.Equals(w.Status, "stale", StringComparison.OrdinalIgnoreCase);
                var ageColor = isStale || w.HeartbeatAgeSeconds >= 120
                    ? Red
                    : w.HeartbeatAgeSeconds >= 30
                        ? Yellow
                        : Green;
                var statusColor = isStale ? Red : Green;

                AppendLine(sb, $"{workerCol} {pidCol} {statusColor}{statusCol}{Reset} {taskCol} {ageColor}{ageText}{Reset}");
                linesUsed++;
            }

            if (workers.Count > showWorkers)
            {
                AppendLine(sb, string.Create(CultureInfo.InvariantCulture, $"{Dim}… and {workers.Count - showWorkers} more workers{Reset}"));
                linesUsed++;
            }
        }

        AppendLine(sb, string.Empty);
        linesUsed++;

        // Tasks table
        AppendLine(sb, $"{Bold}{Cyan}TASKS{Reset}");
        linesUsed++;

        const int cId = 6;
        const int cStatus = 9;
        const int cWorker = 14;
        const int cAttempts = 9;
        const int cAge = 10;
        var prefixWidth = cId + 1 + cStatus + 1 + cWorker + 1 + cAttempts + 1 + cAge + 1;
        var cTitle = Math.Max(12, width - prefixWidth);

        var taskHeader =
            $"{"ID".PadRight(cId)} {"STATUS".PadRight(cStatus)} {"WORKER".PadRight(cWorker)} {"ATTEMPTS".PadRight(cAttempts)} {"AGE/ELAP".PadRight(cAge)} TITLE / ERROR";
        AppendLine(sb, $"{Dim}{Truncate(taskHeader, width)}{Reset}");
        linesUsed++;

        var tasks = snapshot?.Tasks;
        var nowUnix = snapshot?.NowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var availableTaskRows = Math.Max(1, height - linesUsed - 1);

        if (tasks is null || tasks.Count == 0)
        {
            AppendLine(sb, $"{Dim}(no tasks in queue){Reset}");
        }
        else
        {
            var hasOverflow = tasks.Count > availableTaskRows;
            var rowsToDraw = hasOverflow ? Math.Max(1, availableTaskRows - 1) : tasks.Count;

            for (var i = 0; i < rowsToDraw; i++)
            {
                var t = tasks[i];
                var idCol = string.Create(CultureInfo.InvariantCulture, $"#{t.Id}").PadRight(cId);
                var statusPlain = t.Status.ToUpperInvariant().PadRight(cStatus);
                var statusColor = t.Status switch
                {
                    "pending" => Yellow,
                    "claimed" => Cyan,
                    "done" => Green,
                    "failed" => Red,
                    _ => White
                };
                var workerCol = Truncate(t.WorkerId ?? "-", cWorker).PadRight(cWorker);
                var attemptsCol = string.Create(CultureInfo.InvariantCulture, $"{t.Attempts}/{t.MaxAttempts}").PadRight(cAttempts);

                long elapsedSeconds = t.Status switch
                {
                    "done" or "failed" when t.CompletedAt.HasValue && t.ClaimedAt.HasValue =>
                        Math.Max(0, t.CompletedAt.Value - t.ClaimedAt.Value),
                    "done" or "failed" when t.CompletedAt.HasValue =>
                        Math.Max(0, t.CompletedAt.Value - t.CreatedAt),
                    "claimed" when t.ClaimedAt.HasValue =>
                        Math.Max(0, nowUnix - t.ClaimedAt.Value),
                    _ => Math.Max(0, nowUnix - t.CreatedAt)
                };
                var ageCol = FormatDuration(elapsedSeconds).PadRight(cAge);

                var detailRaw = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status is "failed" or "pending"
                    ? $"{t.Title} | ERR: {t.ErrorMessage}"
                    : t.Title;
                var detailText = Truncate(SanitizeSingleLine(detailRaw), cTitle);
                var detailColor = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status == "failed"
                    ? Red
                    : string.Empty;
                var detailReset = detailColor.Length > 0 ? Reset : string.Empty;

                AppendLine(
                    sb,
                    $"{idCol} {statusColor}{statusPlain}{Reset} {workerCol} {attemptsCol} {ageCol} {detailColor}{detailText}{detailReset}");
            }

            if (hasOverflow)
            {
                AppendLine(sb, string.Create(CultureInfo.InvariantCulture, $"{Dim}… and {tasks.Count - rowsToDraw} more tasks{Reset}"));
            }
        }

        // Clear any leftover lines below the frame.
        sb.Append("\x1b[J");
    }

    private static void AppendLine(StringBuilder sb, string text)
    {
        sb.Append(text);
        sb.Append("\x1b[K\n");
    }

    private static string SanitizeSingleLine(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    private static string Truncate(string value, int maxLength)
    {
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        return maxLength == 1 ? "…" : string.Concat(value.AsSpan(0, maxLength - 1), "…");
    }

    private static string FormatDuration(long seconds)
    {
        if (seconds < 0)
        {
            seconds = 0;
        }

        if (seconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
        }

        var minutes = seconds / 60;
        var remSeconds = seconds % 60;
        if (minutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m{remSeconds:D2}s");
        }

        var hours = minutes / 60;
        var remMinutes = minutes % 60;
        if (hours < 24)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{hours}h{remMinutes:D2}m");
        }

        var days = hours / 24;
        var remHours = hours % 24;
        return string.Create(CultureInfo.InvariantCulture, $"{days}d{remHours:D2}h");
    }
}
