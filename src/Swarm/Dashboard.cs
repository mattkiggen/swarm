using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Swarm;

internal static class Dashboard
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Dim = "\x1b[2m";
    private const string Reverse = "\x1b[7m";
    private const string DefaultFg = "\x1b[39m";
    private const string Black = "\x1b[30m";
    private const string Red = "\x1b[31m";
    private const string Green = "\x1b[32m";
    private const string Yellow = "\x1b[33m";
    private const string Magenta = "\x1b[35m";
    private const string Cyan = "\x1b[36m";
    private const string White = "\x1b[37m";
    private const string BgBlue = "\x1b[44m";
    private const string BgGreen = "\x1b[42m";
    private const string BgYellow = "\x1b[43m";
    private const string BgRed = "\x1b[41m";
    private const string BgMagenta = "\x1b[45m";
    private const string BgBrightBlack = "\x1b[100m";

    private const int PollIntervalMs = 100;
    private const int ForceRefreshIntervalMs = 1000;
    private const int InputSliceMs = 25;
    private const int ReapTimeoutSeconds = 120;
    private const int DetailEventLimit = 20;
    private const long ToastDurationMs = 3000;

    private static readonly char[] Spinner = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

    private enum TaskFilter
    {
        All,
        Pending,
        Claimed,
        Done,
        Failed,
        Cancelled
    }

    private sealed class DashboardState
    {
        public TaskFilter Filter { get; set; } = TaskFilter.All;
        public long? SelectedTaskId { get; set; }
        public int SelectedIndex { get; set; }
        public int ListScrollOffset { get; set; }
        public bool ShowDetail { get; set; }
        public long? DetailTaskId { get; set; }
        public int DetailScrollOffset { get; set; }
        public List<TaskEventRecord>? DetailEvents { get; set; }
        public string? DetailEventsError { get; set; }
        public string? ToastMessage { get; set; }
        public long ToastExpiresTickMs { get; set; }
        public bool ToastIsError { get; set; }

        public void SetToast(string message, bool isError = false)
        {
            ToastMessage = message;
            ToastIsError = isError;
            ToastExpiresTickMs = Environment.TickCount64 + ToastDurationMs;
        }

        public string? GetActiveToast()
        {
            if (ToastMessage is null)
            {
                return null;
            }

            if (Environment.TickCount64 >= ToastExpiresTickMs)
            {
                ToastMessage = null;
                ToastIsError = false;
                return null;
            }

            return ToastMessage;
        }
    }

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
        var sb = new StringBuilder(8192);
        var state = new DashboardState();
        SwarmSnapshot? snapshot = null;
        string? notice = null;
        SqliteConnection? readConn = null;
        long? lastDataVersion = null;
        var nextPollTick = 0L;
        var nextForceRefreshTick = 0L;
        var needRender = true;
        var needDbRefresh = true;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var nowTick = Environment.TickCount64;
                if (needDbRefresh || nowTick >= nextPollTick)
                {
                    var shouldQuery = needDbRefresh || nowTick >= nextForceRefreshTick || readConn is null;
                    if (!shouldQuery && readConn is not null)
                    {
                        try
                        {
                            var currentVersion = Db.GetDataVersion(readConn);
                            if (currentVersion != lastDataVersion)
                            {
                                lastDataVersion = currentVersion;
                                shouldQuery = true;
                            }
                        }
                        catch (SqliteException)
                        {
                            readConn.Dispose();
                            readConn = null;
                            shouldQuery = true;
                        }
                    }

                    if (shouldQuery)
                    {
                        (readConn, lastDataVersion, snapshot, notice) = LoadSnapshotPersistent(ref readConn, dbPath);
                        if (state.ShowDetail && state.DetailTaskId.HasValue)
                        {
                            LoadDetailEvents(readConn, dbPath, state.DetailTaskId.Value, state);
                        }

                        nextForceRefreshTick = nowTick + ForceRefreshIntervalMs;
                        needDbRefresh = false;
                        needRender = true;
                    }

                    nextPollTick = nowTick + PollIntervalMs;
                }

                if (needRender)
                {
                    var (width, height) = GetTerminalSize();
                    sb.Clear();
                    RenderFrame(sb, dbPath, snapshot, notice, state, width, height, frame++);
                    Console.Out.Write(sb.ToString());
                    Console.Out.Flush();
                    needRender = false;
                }

                var waitMs = (int)Math.Clamp(nextPollTick - Environment.TickCount64, 0, InputSliceMs);
                if (waitMs > 0 && cts.Token.WaitHandle.WaitOne(waitMs))
                {
                    break;
                }

                var inputResult = ProcessPendingKeys(dbPath, readConn, snapshot, state, cts.Token);
                if (inputResult.Quit)
                {
                    break;
                }

                if (inputResult.NeedDbRefresh)
                {
                    needDbRefresh = true;
                }

                if (inputResult.NeedRender)
                {
                    needRender = true;
                }
            }

            return 0;
        }
        finally
        {
            readConn?.Dispose();
            Console.CancelKeyPress -= OnCancelKeyPress;
            // Reset styles, show cursor, leave alternate screen buffer.
            Console.Out.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
            Console.Out.Flush();
        }
    }

    private static (SqliteConnection? Conn, long? DataVersion, SwarmSnapshot? Snapshot, string? Notice) LoadSnapshotPersistent(
        ref SqliteConnection? conn,
        string dbPath)
    {
        try
        {
            conn ??= Db.OpenReadOnly(dbPath);
            var version = Db.GetDataVersion(conn);
            var snap = Db.QuerySnapshot(conn, dbPath, forDashboard: true, taskLimit: null);
            return (conn, version, snap, null);
        }
        catch (SwarmException ex) when (ex.Code == "db_not_found")
        {
            conn?.Dispose();
            conn = null;
            return (null, null, null, $"Waiting for database at {dbPath} ...");
        }
        catch (SqliteException ex)
        {
            conn?.Dispose();
            conn = null;
            return (null, null, null, $"SQLite transient error ({ex.SqliteErrorCode}): {ex.Message}");
        }
        catch (Exception ex)
        {
            return (conn, null, null, $"Error: {ex.Message}");
        }
    }

    private static void LoadDetailEvents(SqliteConnection? conn, string dbPath, long taskId, DashboardState state)
    {
        try
        {
            state.DetailEvents = conn is not null
                ? Db.QueryTaskEvents(conn, taskId, DetailEventLimit)
                : Db.QueryTaskEvents(dbPath, taskId, DetailEventLimit);
            state.DetailEventsError = null;
        }
        catch (Exception ex)
        {
            state.DetailEvents = null;
            state.DetailEventsError = ex.Message;
        }
    }

    private readonly record struct InputResult(bool Quit, bool NeedRender, bool NeedDbRefresh);

    private static InputResult ProcessPendingKeys(
        string dbPath,
        SqliteConnection? readConn,
        SwarmSnapshot? snapshot,
        DashboardState state,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return new InputResult(true, false, false);
        }

        var needRender = false;
        var needDbRefresh = false;

        try
        {
            while (!Console.IsInputRedirected && Console.KeyAvailable)
            {
                if (token.IsCancellationRequested)
                {
                    return new InputResult(true, false, false);
                }

                var key = Console.ReadKey(intercept: true);

                // Quit always works from either view.
                if (key.Key == ConsoleKey.Q ||
                    key.KeyChar is 'q' or 'Q' ||
                    (key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0))
                {
                    return new InputResult(true, false, false);
                }

                // Interactive reap hotkey.
                if (key.Key == ConsoleKey.R || key.KeyChar is 'r' or 'R')
                {
                    ExecuteReap(dbPath, state);
                    needDbRefresh = true;
                    needRender = true;
                    continue;
                }

                if (state.ShowDetail)
                {
                    if (key.Key is ConsoleKey.Escape or ConsoleKey.Backspace or ConsoleKey.Enter or ConsoleKey.Spacebar)
                    {
                        state.ShowDetail = false;
                        state.DetailTaskId = null;
                        state.DetailScrollOffset = 0;
                        state.DetailEvents = null;
                        state.DetailEventsError = null;
                        needRender = true;
                    }
                    else if (key.Key == ConsoleKey.DownArrow || key.KeyChar is 'j' or 'J')
                    {
                        state.DetailScrollOffset++;
                        needRender = true;
                    }
                    else if (key.Key == ConsoleKey.UpArrow || key.KeyChar is 'k' or 'K')
                    {
                        if (state.DetailScrollOffset > 0)
                        {
                            state.DetailScrollOffset--;
                        }

                        needRender = true;
                    }
                    else if (TryParseFilterKey(key, out var filterFromDetail))
                    {
                        state.ShowDetail = false;
                        state.DetailTaskId = null;
                        state.DetailScrollOffset = 0;
                        state.DetailEvents = null;
                        state.DetailEventsError = null;
                        ApplyFilter(snapshot, state, filterFromDetail);
                        needRender = true;
                    }

                    continue;
                }

                // List view navigation & controls.
                var filtered = GetFilteredTasks(snapshot, state.Filter);
                SyncSelection(filtered, state);

                if (key.Key == ConsoleKey.DownArrow || key.KeyChar is 'j' or 'J')
                {
                    if (filtered.Count > 0)
                    {
                        state.SelectedIndex = Math.Min(filtered.Count - 1, state.SelectedIndex + 1);
                        state.SelectedTaskId = filtered[state.SelectedIndex].Id;
                    }

                    needRender = true;
                }
                else if (key.Key == ConsoleKey.UpArrow || key.KeyChar is 'k' or 'K')
                {
                    if (filtered.Count > 0)
                    {
                        state.SelectedIndex = Math.Max(0, state.SelectedIndex - 1);
                        state.SelectedTaskId = filtered[state.SelectedIndex].Id;
                    }

                    needRender = true;
                }
                else if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar)
                {
                    if (filtered.Count > 0)
                    {
                        var selected = filtered[state.SelectedIndex];
                        state.ShowDetail = true;
                        state.DetailTaskId = selected.Id;
                        state.DetailScrollOffset = 0;
                        LoadDetailEvents(readConn, dbPath, selected.Id, state);
                        needRender = true;
                    }
                }
                else if (TryParseFilterKey(key, out var newFilter))
                {
                    ApplyFilter(snapshot, state, newFilter);
                    needRender = true;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Console input may be unavailable in non-interactive hosts; ignore.
        }

        return new InputResult(false, needRender, needDbRefresh);
    }

    private static bool TryParseFilterKey(ConsoleKeyInfo key, out TaskFilter filter)
    {
        switch (key.KeyChar)
        {
            case '0':
            case 'a':
            case 'A':
                filter = TaskFilter.All;
                return true;
            case '1':
                filter = TaskFilter.Pending;
                return true;
            case '2':
                filter = TaskFilter.Claimed;
                return true;
            case '3':
                filter = TaskFilter.Done;
                return true;
            case '4':
                filter = TaskFilter.Failed;
                return true;
            case '5':
                filter = TaskFilter.Cancelled;
                return true;
        }

        switch (key.Key)
        {
            case ConsoleKey.D0:
            case ConsoleKey.NumPad0:
            case ConsoleKey.A:
                filter = TaskFilter.All;
                return true;
            case ConsoleKey.D1:
            case ConsoleKey.NumPad1:
                filter = TaskFilter.Pending;
                return true;
            case ConsoleKey.D2:
            case ConsoleKey.NumPad2:
                filter = TaskFilter.Claimed;
                return true;
            case ConsoleKey.D3:
            case ConsoleKey.NumPad3:
                filter = TaskFilter.Done;
                return true;
            case ConsoleKey.D4:
            case ConsoleKey.NumPad4:
                filter = TaskFilter.Failed;
                return true;
            case ConsoleKey.D5:
            case ConsoleKey.NumPad5:
                filter = TaskFilter.Cancelled;
                return true;
            default:
                filter = TaskFilter.All;
                return false;
        }
    }

    private static void ApplyFilter(SwarmSnapshot? snapshot, DashboardState state, TaskFilter filter)
    {
        state.Filter = filter;
        state.ListScrollOffset = 0;
        var filtered = GetFilteredTasks(snapshot, filter);
        SyncSelection(filtered, state);
    }

    private static void ExecuteReap(string dbPath, DashboardState state)
    {
        try
        {
            var result = Db.Reap(dbPath, ReapTimeoutSeconds, checkDeadPids: true);
            state.SetToast(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Reaped {result.Reaped} task(s) (requeued: {result.Requeued}, failed: {result.Failed})"));
        }
        catch (Exception ex)
        {
            state.SetToast($"Reap failed: {SanitizeSingleLine(ex.Message)}", isError: true);
        }
    }

    private static List<TaskRecord> GetFilteredTasks(SwarmSnapshot? snapshot, TaskFilter filter)
    {
        var tasks = snapshot?.Tasks;
        if (tasks is null || tasks.Count == 0)
        {
            return [];
        }

        if (filter == TaskFilter.All)
        {
            return tasks;
        }

        var statusMatch = filter switch
        {
            TaskFilter.Pending => "pending",
            TaskFilter.Claimed => "claimed",
            TaskFilter.Done => "done",
            TaskFilter.Failed => "failed",
            TaskFilter.Cancelled => "cancelled",
            _ => string.Empty
        };

        var result = new List<TaskRecord>();
        for (var i = 0; i < tasks.Count; i++)
        {
            if (string.Equals(tasks[i].Status, statusMatch, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(tasks[i]);
            }
        }

        return result;
    }

    private static void SyncSelection(List<TaskRecord> filtered, DashboardState state)
    {
        if (filtered.Count == 0)
        {
            state.SelectedIndex = 0;
            state.SelectedTaskId = null;
            state.ListScrollOffset = 0;
            return;
        }

        if (state.SelectedTaskId.HasValue)
        {
            var targetId = state.SelectedTaskId.Value;
            for (var i = 0; i < filtered.Count; i++)
            {
                if (filtered[i].Id == targetId)
                {
                    state.SelectedIndex = i;
                    return;
                }
            }
        }

        state.SelectedIndex = Math.Clamp(state.SelectedIndex, 0, filtered.Count - 1);
        state.SelectedTaskId = filtered[state.SelectedIndex].Id;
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
        DashboardState state,
        int width,
        int height,
        int frame)
    {
        var innerWidth = width - 2;
        var spinner = Spinner[frame % Spinner.Length];
        var clock = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var nowUnix = snapshot?.NowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var counts = snapshot?.Counts ?? new StatusCounts(0, 0, 0, 0, 0);

        sb.Append("\x1b[H");
        var linesUsed = 0;

        // Top border
        AppendLine(sb, $"{Cyan}┌{new string('─', innerWidth)}┐{Reset}");
        linesUsed++;

        // Title line
        var titleLeft = state.ShowDetail && state.DetailTaskId.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" {spinner} SWARM QUEUE DASHBOARD — TASK #{state.DetailTaskId.Value}")
            : $" {spinner} SWARM QUEUE DASHBOARD";
        var titleRight = $"{clock} ";
        var titleGap = Math.Max(1, innerWidth - titleLeft.Length - titleRight.Length);
        var titleContent = Truncate(titleLeft + new string(' ', titleGap) + titleRight, innerWidth).PadRight(innerWidth);
        AppendLine(sb, $"{Cyan}│{Reset}{Bold}{White}{titleContent}{Reset}{Cyan}│{Reset}");
        linesUsed++;

        // DB, refresh, throughput & ETA line
        var statsSuffix = FormatThroughputAndEta(snapshot, counts, nowUnix);
        var rightInfo = statsSuffix.Length > 0 ? $" | {statsSuffix} " : " ";
        var leftPrefix = " DB: ";
        var refreshPart = " | Live: 100ms";
        var maxDbLen = Math.Max(8, innerWidth - leftPrefix.Length - refreshPart.Length - rightInfo.Length);
        var dbDisplay = Truncate(dbPath, maxDbLen);
        var infoPlain = Truncate($"{leftPrefix}{dbDisplay}{refreshPart}{rightInfo}", innerWidth).PadRight(innerWidth);
        AppendLine(sb, $"{Cyan}│{Reset}{Dim}{infoPlain}{Reset}{Cyan}│{Reset}");
        linesUsed++;

        // Progress bar line (preserve exact "XX.X% (done/total)" format)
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
            AppendLine(sb, $"{Yellow}{Truncate(SanitizeSingleLine(notice), width)}{Reset}");
            linesUsed++;
        }

        var toast = state.GetActiveToast();
        var footerLines = 1 + (toast is not null ? 1 : 0);

        if (state.ShowDetail)
        {
            RenderDetailView(sb, snapshot, state, width, height, nowUnix, ref linesUsed, footerLines);
        }
        else
        {
            RenderListView(sb, snapshot, counts, state, width, height, nowUnix, ref linesUsed, footerLines);
        }

        // Pad remaining lines above toast/footer so footer sits cleanly at bottom.
        var targetBeforeFooter = Math.Max(linesUsed, height - footerLines);
        while (linesUsed < targetBeforeFooter)
        {
            AppendLine(sb, string.Empty);
            linesUsed++;
        }

        if (toast is not null)
        {
            var toastColor = state.ToastIsError ? $"{BgRed}{White}{Bold}" : $"{BgGreen}{Black}{Bold}";
            var toastText = Truncate($" {toast} ", width);
            AppendLine(sb, $"{toastColor}{toastText}{Reset}");
        }

        // Footer keybindings line (no trailing newline on last line to prevent scroll jitter)
        var footerText = state.ShowDetail
            ? "j/k: scroll  Esc/Enter: back  r: reap  q: quit"
            : "j/k: move  Enter: details  0-5/a: filter  r: reap  q: quit";
        sb.Append($"{Dim}{Truncate(footerText, width)}{Reset}\x1b[K\x1b[J");
    }

    private static string FormatThroughputAndEta(SwarmSnapshot? snapshot, StatusCounts counts, long nowUnix)
    {
        var remaining = counts.Pending + counts.Claimed;
        if (snapshot is null || counts.Done <= 0 || remaining <= 0 || snapshot.Tasks.Count == 0)
        {
            return string.Empty;
        }

        long? earliestClaimed = null;
        long? earliestCreated = null;

        for (var i = 0; i < snapshot.Tasks.Count; i++)
        {
            var t = snapshot.Tasks[i];
            if (t.ClaimedAt is long ca && ca > 0 && (!earliestClaimed.HasValue || ca < earliestClaimed.Value))
            {
                earliestClaimed = ca;
            }

            if (t.CreatedAt > 0 && (!earliestCreated.HasValue || t.CreatedAt < earliestCreated.Value))
            {
                earliestCreated = t.CreatedAt;
            }
        }

        var startUnix = earliestClaimed ?? earliestCreated;
        if (!startUnix.HasValue)
        {
            return string.Empty;
        }

        var elapsedSeconds = Math.Max(1L, nowUnix - startUnix.Value);
        var tasksPerMin = counts.Done * 60.0 / elapsedSeconds;
        var etaSeconds = (long)Math.Ceiling(remaining * (double)elapsedSeconds / counts.Done);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{tasksPerMin:F1} tasks/min | ETA {FormatDuration(etaSeconds)}");
    }

    private static void RenderListView(
        StringBuilder sb,
        SwarmSnapshot? snapshot,
        StatusCounts counts,
        DashboardState state,
        int width,
        int height,
        long nowUnix,
        ref int linesUsed,
        int footerLines)
    {
        // Status badges
        var blockedBadge = counts.Blocked > 0
            ? string.Create(CultureInfo.InvariantCulture, $" {BgMagenta}{White}{Bold} BLOCKED {counts.Blocked} {Reset}")
            : string.Empty;
        var badges = string.Create(
            CultureInfo.InvariantCulture,
            $" {BgYellow}{Black}{Bold} PENDING {counts.Pending} {Reset} {BgBlue}{White}{Bold} CLAIMED {counts.Claimed} {Reset} {BgGreen}{Black}{Bold} DONE {counts.Done} {Reset} {BgRed}{White}{Bold} FAILED {counts.Failed} {Reset} {BgBrightBlack}{White}{Bold} CANCELLED {counts.Cancelled} {Reset}{blockedBadge} {Dim}TOTAL {counts.Total}{Reset}");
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
        var maxWorkerRows = Math.Clamp((height - linesUsed - footerLines) / 3, 2, 5);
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
                var isStale = string.Equals(w.Status, "stale", StringComparison.OrdinalIgnoreCase);
                var isDeadStatus = string.Equals(w.Status, "dead", StringComparison.OrdinalIgnoreCase);
                var isExitedStatus = string.Equals(w.Status, "exited", StringComparison.OrdinalIgnoreCase);
                // Only flag DEAD PID when a worker holding an active claimed task has died (or was reaped as dead).
                var isDeadHoldingTask = (w.PidAlive == false && w.CurrentTaskId.HasValue) || isDeadStatus;
                var isExitedIdle = isExitedStatus || (w.PidAlive == false && !w.CurrentTaskId.HasValue);

                var statusLabel = isDeadHoldingTask
                    ? "DEAD PID"
                    : isExitedIdle
                        ? "exited"
                        : Truncate(w.Status, wStatus);
                var statusCol = statusLabel.PadRight(wStatus);
                var statusColor = isDeadHoldingTask
                    ? $"{Bold}{Red}"
                    : isStale
                        ? Red
                        : isExitedIdle
                            ? Dim
                            : Green;

                var taskCol = (w.CurrentTaskId is long tid ? $"#{tid}" : "-").PadRight(wTask);
                var ageText = FormatDuration(w.HeartbeatAgeSeconds) + " ago";
                var ageColor = isDeadHoldingTask || isStale || w.HeartbeatAgeSeconds >= 120
                    ? Red
                    : w.HeartbeatAgeSeconds >= 30
                        ? Yellow
                        : isExitedIdle
                            ? Dim
                            : Green;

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

        // Filtered tasks header
        var filtered = GetFilteredTasks(snapshot, state.Filter);
        SyncSelection(filtered, state);

        var filterBadge = state.Filter switch
        {
            TaskFilter.All => "TASKS [ALL]",
            TaskFilter.Pending => "TASKS [FILTER: PENDING]",
            TaskFilter.Claimed => "TASKS [FILTER: CLAIMED]",
            TaskFilter.Done => "TASKS [FILTER: DONE]",
            TaskFilter.Failed => "TASKS [FILTER: FAILED]",
            TaskFilter.Cancelled => "TASKS [FILTER: CANCELLED]",
            _ => "TASKS [ALL]"
        };
        var countSuffix = snapshot is null
            ? string.Empty
            : state.Filter == TaskFilter.All
                ? string.Create(CultureInfo.InvariantCulture, $" ({filtered.Count})")
                : string.Create(CultureInfo.InvariantCulture, $" ({filtered.Count}/{snapshot.Tasks.Count})");
        AppendLine(sb, $"{Bold}{Cyan}{filterBadge}{Reset}{Dim}{countSuffix}{Reset}");
        linesUsed++;

        const int cMarker = 2;
        const int cId = 6;
        const int cStatus = 9;
        const int cWorker = 14;
        const int cAttempts = 8;
        const int cAge = 9;
        var prefixWidth = cMarker + cId + 1 + cStatus + 1 + cWorker + 1 + cAttempts + 1 + cAge + 1;
        var cTitle = Math.Max(10, width - prefixWidth);

        var taskHeader =
            $"  {"ID".PadRight(cId)} {"STATUS".PadRight(cStatus)} {"WORKER".PadRight(cWorker)} {"ATT".PadRight(cAttempts)} {"AGE/ELAP".PadRight(cAge)} TITLE / HINTS";
        AppendLine(sb, $"{Dim}{Truncate(taskHeader, width)}{Reset}");
        linesUsed++;

        var availableTaskRows = Math.Max(1, height - linesUsed - footerLines);
        if (filtered.Count == 0)
        {
            var emptyText = state.Filter == TaskFilter.All
                ? "(no tasks in queue)"
                : "(no tasks match active filter — press 0 or a for all)";
            AppendLine(sb, $"{Dim}{Truncate(emptyText, width)}{Reset}");
            linesUsed++;
            return;
        }

        var hasOverflow = filtered.Count > availableTaskRows;
        var rowsToDraw = hasOverflow ? Math.Max(1, availableTaskRows - 1) : filtered.Count;

        if (state.SelectedIndex < state.ListScrollOffset)
        {
            state.ListScrollOffset = state.SelectedIndex;
        }
        else if (state.SelectedIndex >= state.ListScrollOffset + rowsToDraw)
        {
            state.ListScrollOffset = state.SelectedIndex - rowsToDraw + 1;
        }

        state.ListScrollOffset = Math.Clamp(state.ListScrollOffset, 0, Math.Max(0, filtered.Count - rowsToDraw));
        var endIdx = Math.Min(filtered.Count, state.ListScrollOffset + rowsToDraw);

        for (var i = state.ListScrollOffset; i < endIdx; i++)
        {
            var t = filtered[i];
            var isSelected = i == state.SelectedIndex;
            var marker = isSelected ? "▸ " : "  ";
            var idCol = string.Create(CultureInfo.InvariantCulture, $"#{t.Id}").PadRight(cId);
            var statusPlain = Truncate(t.Status.ToUpperInvariant(), cStatus).PadRight(cStatus);
            var statusColor = GetStatusColor(t.Status);
            var workerCol = Truncate(t.WorkerId ?? "-", cWorker).PadRight(cWorker);
            var attemptsCol = string.Create(CultureInfo.InvariantCulture, $"{t.Attempts}/{t.MaxAttempts}").PadRight(cAttempts);
            var ageCol = FormatDuration(GetTaskElapsedSeconds(t, nowUnix)).PadRight(cAge);
            var detailPlain = Truncate(BuildTaskSummaryLine(t), cTitle);

            if (isSelected)
            {
                var paddedDetail = detailPlain.PadRight(cTitle);
                var errStyle = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status == "failed" ? Red : string.Empty;
                AppendLine(
                    sb,
                    $"{Reverse}{marker}{idCol} {statusColor}{statusPlain}{DefaultFg} {workerCol} {attemptsCol} {ageCol} {errStyle}{paddedDetail}{Reset}");
            }
            else
            {
                var detailColor = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status == "failed" ? Red : string.Empty;
                var detailReset = detailColor.Length > 0 ? Reset : string.Empty;
                AppendLine(
                    sb,
                    $"{marker}{idCol} {statusColor}{statusPlain}{Reset} {workerCol} {attemptsCol} {ageCol} {detailColor}{detailPlain}{detailReset}");
            }

            linesUsed++;
        }

        if (hasOverflow)
        {
            AppendLine(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Dim}… showing {state.ListScrollOffset + 1}-{endIdx} of {filtered.Count} tasks{Reset}"));
            linesUsed++;
        }
    }

    private static void RenderDetailView(
        StringBuilder sb,
        SwarmSnapshot? snapshot,
        DashboardState state,
        int width,
        int height,
        long nowUnix,
        ref int linesUsed,
        int footerLines)
    {
        var taskId = state.DetailTaskId;
        TaskRecord? task = null;
        if (snapshot is not null && taskId.HasValue)
        {
            for (var i = 0; i < snapshot.Tasks.Count; i++)
            {
                if (snapshot.Tasks[i].Id == taskId.Value)
                {
                    task = snapshot.Tasks[i];
                    break;
                }
            }
        }

        if (task is null)
        {
            var msg = taskId.HasValue
                ? $"Task #{taskId.Value} not found in current snapshot. Press Esc/Enter to return."
                : "No task selected. Press Esc/Enter to return.";
            AppendLine(sb, $"{Yellow}{Truncate(msg, width)}{Reset}");
            linesUsed++;
            return;
        }

        var lines = BuildDetailLines(task, state.DetailEvents, state.DetailEventsError, nowUnix, width);
        var availableLines = Math.Max(1, height - linesUsed - footerLines - 1);
        var maxOffset = Math.Max(0, lines.Count - availableLines);
        state.DetailScrollOffset = Math.Clamp(state.DetailScrollOffset, 0, maxOffset);

        var start = state.DetailScrollOffset;
        var end = Math.Min(lines.Count, start + availableLines);
        var scrollInfo = lines.Count > availableLines
            ? string.Create(CultureInfo.InvariantCulture, $"  [lines {start + 1}-{end}/{lines.Count}]")
            : string.Empty;

        AppendLine(sb, $"{Bold}{Cyan}TASK DETAILS{Reset}{Dim}{scrollInfo}{Reset}");
        linesUsed++;

        for (var i = start; i < end; i++)
        {
            AppendLine(sb, lines[i]);
            linesUsed++;
        }
    }

    private static List<string> BuildDetailLines(
        TaskRecord task,
        List<TaskEventRecord>? events,
        string? eventsError,
        long nowUnix,
        int width)
    {
        var lines = new List<string>(64);
        var contentWidth = Math.Max(20, width - 2);

        // Title
        foreach (var part in WrapText($"#{task.Id}  {SanitizeSingleLine(task.Title)}", width))
        {
            lines.Add($"{Bold}{White}{part}{Reset}");
        }

        lines.Add(string.Empty);

        // Core metadata
        var statusColor = GetStatusColor(task.Status);
        var blockedSuffix = task.IsBlocked ? $"  {BgMagenta}{White}{Bold} BLOCKED {Reset}" : string.Empty;
        lines.Add($"{Dim}ID:       {Reset}#{task.Id}");
        if (!string.IsNullOrWhiteSpace(task.Key))
        {
            lines.Add($"{Dim}Key:      {Reset}{Truncate(SanitizeSingleLine(task.Key), Math.Max(10, width - 10))}");
        }

        if (!string.IsNullOrWhiteSpace(task.Role))
        {
            lines.Add($"{Dim}Role:     {Reset}{Truncate(SanitizeSingleLine(task.Role), Math.Max(10, width - 10))}");
        }

        lines.Add(string.Create(CultureInfo.InvariantCulture, $"{Dim}Priority: {Reset}{task.Priority}"));
        lines.Add($"{Dim}Status:   {Reset}{statusColor}{Bold}{task.Status.ToUpperInvariant()}{Reset}{blockedSuffix}");
        lines.Add($"{Dim}Worker:   {Reset}{task.WorkerId ?? "-"}");
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"{Dim}Attempts: {Reset}{task.Attempts}/{task.MaxAttempts}"));

        if (task.DependsOn is { Count: > 0 })
        {
            var depBuilder = new StringBuilder();
            for (var i = 0; i < task.DependsOn.Count; i++)
            {
                if (i > 0) depBuilder.Append(", ");
                depBuilder.Append('#');
                depBuilder.Append(task.DependsOn[i]);
            }

            if (task.IsBlocked)
            {
                depBuilder.Append($"  {BgMagenta}{White}{Bold} BLOCKED {Reset}");
            }

            lines.Add($"{Dim}Depends:  {Reset}{depBuilder}");
        }

        lines.Add(string.Empty);
        lines.Add($"{Bold}{Cyan}TIMESTAMPS{Reset}");
        lines.Add($"{Dim}Created:   {Reset}{FormatTimestampWithAge(task.CreatedAt, nowUnix)}");
        if (task.ClaimedAt is long claimedAt)
        {
            lines.Add($"{Dim}Claimed:   {Reset}{FormatTimestampWithAge(claimedAt, nowUnix)}");
        }

        if (task.HeartbeatAt is long heartbeatAt)
        {
            lines.Add($"{Dim}Heartbeat: {Reset}{FormatTimestampWithAge(heartbeatAt, nowUnix)}");
        }

        if (task.CompletedAt is long completedAt)
        {
            lines.Add($"{Dim}Completed: {Reset}{FormatTimestampWithAge(completedAt, nowUnix)}");
        }

        lines.Add(string.Empty);
        lines.Add($"{Bold}{Cyan}PAYLOAD{Reset}");
        var prettyPayload = FormatJsonIndented(task.Payload);
        foreach (var rawLine in prettyPayload.Split('\n'))
        {
            var cleanLine = rawLine.TrimEnd('\r').Replace('\t', ' ');
            foreach (var wrapped in WrapText(cleanLine, contentWidth))
            {
                lines.Add($"  {wrapped}");
            }
        }

        lines.Add(string.Empty);
        lines.Add($"{Bold}{Cyan}RESULT SUMMARY{Reset}");
        if (string.IsNullOrWhiteSpace(task.ResultSummary))
        {
            lines.Add($"  {Dim}(none){Reset}");
        }
        else
        {
            foreach (var rawLine in task.ResultSummary.Split('\n'))
            {
                var cleanLine = rawLine.TrimEnd('\r').Replace('\t', ' ');
                foreach (var wrapped in WrapText(cleanLine, contentWidth))
                {
                    lines.Add($"  {Green}{wrapped}{Reset}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
        {
            lines.Add(string.Empty);
            lines.Add($"{Bold}{Red}ERROR MESSAGE{Reset}");
            foreach (var rawLine in task.ErrorMessage.Split('\n'))
            {
                var cleanLine = rawLine.TrimEnd('\r').Replace('\t', ' ');
                foreach (var wrapped in WrapText(cleanLine, contentWidth))
                {
                    lines.Add($"  {Red}{wrapped}{Reset}");
                }
            }
        }

        lines.Add(string.Empty);
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"{Bold}{Cyan}RECENT EVENTS{Reset} {Dim}(latest {DetailEventLimit}){Reset}"));
        if (eventsError is not null)
        {
            lines.Add($"  {Red}{Truncate($"Failed to load events: {SanitizeSingleLine(eventsError)}", contentWidth)}{Reset}");
        }
        else if (events is null || events.Count == 0)
        {
            lines.Add($"  {Dim}(no events recorded){Reset}");
        }
        else
        {
            for (var i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var ts = DateTimeOffset.FromUnixTimeSeconds(ev.CreatedAt).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                var age = FormatDuration(Math.Max(0, nowUnix - ev.CreatedAt));
                var evColor = ev.EventType switch
                {
                    "done" => Green,
                    "failed" or "reaped" => Red,
                    "cancelled" => Magenta,
                    "claimed" => Cyan,
                    "requeued" or "retried" => Yellow,
                    _ => White
                };
                var workerPart = !string.IsNullOrWhiteSpace(ev.WorkerId) ? $" [{ev.WorkerId}]" : string.Empty;
                var msgPart = !string.IsNullOrWhiteSpace(ev.Message) ? $": {SanitizeSingleLine(ev.Message)}" : string.Empty;
                var prefix = $"  {Dim}{ts} ({age} ago){Reset} {evColor}{ev.EventType.ToUpperInvariant()}{Reset}{Dim}{workerPart}{Reset}";
                var plainLen = 2 + ts.Length + 1 + age.Length + 5 + 1 + ev.EventType.Length + workerPart.Length;
                var msgWidth = Math.Max(10, width - plainLen);
                if (msgPart.Length == 0)
                {
                    lines.Add(prefix);
                }
                else
                {
                    var firstMsg = WrapText(msgPart, msgWidth);
                    lines.Add(prefix + firstMsg[0]);
                    for (var j = 1; j < firstMsg.Count; j++)
                    {
                        lines.Add($"    {Dim}{firstMsg[j]}{Reset}");
                    }
                }
            }
        }

        return lines;
    }

    private static string BuildTaskSummaryLine(TaskRecord t)
    {
        var sb = new StringBuilder();
        if (t.IsBlocked)
        {
            sb.Append("[BLK] ");
        }

        if (!string.IsNullOrWhiteSpace(t.Role))
        {
            sb.Append('[');
            sb.Append(t.Role);
            sb.Append("] ");
        }

        if (t.Priority != 0)
        {
            sb.Append("[P");
            sb.Append(t.Priority.ToString(CultureInfo.InvariantCulture));
            sb.Append("] ");
        }

        sb.Append(t.Title);

        if (!string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status is "failed" or "pending" or "cancelled")
        {
            sb.Append(" | ERR: ");
            sb.Append(t.ErrorMessage);
        }

        return SanitizeSingleLine(sb.ToString());
    }

    private static string GetStatusColor(string status) => status switch
    {
        "pending" => Yellow,
        "claimed" => Cyan,
        "done" => Green,
        "failed" => Red,
        "cancelled" => Magenta,
        _ => White
    };

    private static long GetTaskElapsedSeconds(TaskRecord t, long nowUnix) => t.Status switch
    {
        "done" or "failed" or "cancelled" when t.CompletedAt.HasValue && t.ClaimedAt.HasValue =>
            Math.Max(0, t.CompletedAt.Value - t.ClaimedAt.Value),
        "done" or "failed" or "cancelled" when t.CompletedAt.HasValue =>
            Math.Max(0, t.CompletedAt.Value - t.CreatedAt),
        "claimed" when t.ClaimedAt.HasValue =>
            Math.Max(0, nowUnix - t.ClaimedAt.Value),
        _ => Math.Max(0, nowUnix - t.CreatedAt)
    };

    private static string FormatJsonIndented(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return "{}";
        }

        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                element.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        catch
        {
            return element.GetRawText();
        }
    }

    private static List<string> WrapText(string text, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return [string.Empty];
        }

        if (text.Length <= maxWidth)
        {
            return [text];
        }

        var result = new List<string>((text.Length / maxWidth) + 1);
        var pos = 0;
        while (pos < text.Length)
        {
            var len = Math.Min(maxWidth, text.Length - pos);
            result.Add(text.Substring(pos, len));
            pos += len;
        }

        return result;
    }

    private static string FormatTimestampWithAge(long unixSeconds, long nowUnix)
    {
        var ts = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var age = FormatDuration(Math.Max(0, nowUnix - unixSeconds));
        return $"{ts} ({age} ago)";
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
