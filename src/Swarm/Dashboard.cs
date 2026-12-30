using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Swarm;

internal static class Dashboard
{
    private const int PollIntervalMs = 100;
    private const int ForceRefreshIntervalMs = 1000;
    private const int InputSliceMs = 25;
    private const int ReapTimeoutSeconds = 120;
    private const int DetailEventLimit = 20;
    private const long ToastDurationMs = 3000;

    private static readonly char[] Spinner = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];
    private static readonly char[] ShadeGlyphs = [' ', '░', '▒', '▓', '█'];

    // Classic 4×4 Bayer ordered-dither threshold matrix (values 0..15).
    private static readonly int[,] Bayer4x4 =
    {
        {  0,  8,  2, 10 },
        { 12,  4, 14,  6 },
        {  3, 11,  1,  9 },
        { 15,  7, 13,  5 }
    };

    private static readonly bool NoColor = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
    private static readonly bool UseTrueColor = DetectTrueColor();

    private static string Sgr(string code) => NoColor ? string.Empty : code;

    private static readonly string Reset = Sgr("\x1b[0m");
    private static readonly string Bold = Sgr("\x1b[1m");
    private static readonly string Dim = Sgr("\x1b[2m");
    private static readonly string Reverse = Sgr("\x1b[7m");
    private static readonly string DefaultFg = Sgr("\x1b[39m");
    private static readonly string Black = Sgr("\x1b[30m");
    private static readonly string Red = Sgr("\x1b[31m");
    private static readonly string Green = Sgr("\x1b[32m");
    private static readonly string Yellow = Sgr("\x1b[33m");
    private static readonly string Magenta = Sgr("\x1b[35m");
    private static readonly string Cyan = Sgr("\x1b[36m");
    private static readonly string White = Sgr("\x1b[37m");
    private static readonly string BgBlue = Sgr("\x1b[44m");
    private static readonly string BgGreen = Sgr("\x1b[42m");
    private static readonly string BgYellow = Sgr("\x1b[43m");
    private static readonly string BgRed = Sgr("\x1b[41m");
    private static readonly string BgMagenta = Sgr("\x1b[45m");
    private static readonly string BgBrightBlack = Sgr("\x1b[100m");

    private enum TaskFilter
    {
        All,
        Pending,
        Claimed,
        Done,
        Failed,
        Cancelled
    }

    private readonly record struct Rgb(byte R, byte G, byte B);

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
        public bool DitherEnabled { get; set; } = true;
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

    private static bool DetectTrueColor()
    {
        if (NoColor)
        {
            return false;
        }

        var colorTerm = Environment.GetEnvironmentVariable("COLORTERM");
        if (!string.IsNullOrEmpty(colorTerm) &&
            (colorTerm.Contains("truecolor", StringComparison.OrdinalIgnoreCase) ||
             colorTerm.Contains("24bit", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WT_SESSION")))
        {
            return true;
        }

        var termProgram = Environment.GetEnvironmentVariable("TERM_PROGRAM");
        if (!string.IsNullOrEmpty(termProgram))
        {
            if (termProgram.Equals("iTerm.app", StringComparison.OrdinalIgnoreCase) ||
                termProgram.Equals("WezTerm", StringComparison.OrdinalIgnoreCase) ||
                termProgram.Equals("ghostty", StringComparison.OrdinalIgnoreCase) ||
                termProgram.Equals("vscode", StringComparison.OrdinalIgnoreCase) ||
                termProgram.Equals("WarpTerminal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var term = Environment.GetEnvironmentVariable("TERM");
        if (!string.IsNullOrEmpty(term) &&
            (term.Contains("alacritty", StringComparison.OrdinalIgnoreCase) ||
             term.Contains("kitty", StringComparison.OrdinalIgnoreCase) ||
             term.Contains("wezterm", StringComparison.OrdinalIgnoreCase) ||
             term.Contains("ghostty", StringComparison.OrdinalIgnoreCase) ||
             term.Contains("direct", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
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

        var resizePending = false;
        PosixSignalRegistration? sigwinch = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                sigwinch = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ =>
                {
                    Volatile.Write(ref resizePending, true);
                });
            }
            catch
            {
                // Ignore if host disallows registering SIGWINCH.
            }
        }

        // Enter alternate screen buffer, hide cursor, clear screen.
        Console.Out.Write("\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H");
        Console.Out.Flush();

        var frame = 0;
        var sb = new StringBuilder(12288);
        var state = new DashboardState();
        SwarmSnapshot? snapshot = null;
        string? notice = null;
        SqliteConnection? readConn = null;
        long? lastDataVersion = null;
        var nextPollTick = 0L;
        var nextForceRefreshTick = 0L;
        var needRender = true;
        var needFullClear = false;
        var needDbRefresh = true;
        var (lastWidth, lastHeight) = GetTerminalSize();

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var (width, height) = GetTerminalSize();
                if (Volatile.Read(ref resizePending) || width != lastWidth || height != lastHeight)
                {
                    Volatile.Write(ref resizePending, false);
                    lastWidth = width;
                    lastHeight = height;
                    needFullClear = true;
                    needRender = true;
                }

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
                    else if (state.DitherEnabled && (snapshot?.Counts.Claimed ?? 0) > 0)
                    {
                        // Smooth shimmer animation while tasks are actively claimed.
                        needRender = true;
                    }

                    nextPollTick = nowTick + PollIntervalMs;
                }

                if (needRender)
                {
                    (width, height) = GetTerminalSize();
                    if (width != lastWidth || height != lastHeight)
                    {
                        lastWidth = width;
                        lastHeight = height;
                        needFullClear = true;
                    }

                    sb.Clear();
                    if (needFullClear)
                    {
                        sb.Append("\x1b[2J\x1b[H");
                        needFullClear = false;
                    }
                    else
                    {
                        sb.Append("\x1b[H");
                    }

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
            sigwinch?.Dispose();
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

                // Toggle ordered-Bayer ANSI dithering live.
                if (key.Key == ConsoleKey.D || key.KeyChar is 'd' or 'D')
                {
                    state.DitherEnabled = !state.DitherEnabled;
                    state.SetToast(state.DitherEnabled ? "Dithering: ON" : "Dithering: OFF");
                    needRender = true;
                    continue;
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
            return (Math.Max(24, w), Math.Max(10, h));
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
        var counts = snapshot?.Counts ?? new StatusCounts(0, 0, 0, 0, 0);
        var pct = snapshot?.ProgressPercent ?? 0.0;
        var nowUnix = snapshot?.NowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var isActive = counts.Claimed > 0;
        var spinner = Spinner[frame % Spinner.Length];
        var clock = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        var toast = state.GetActiveToast();
        var footerLines = 1 + (toast is not null ? 1 : 0);
        var maxBodyLines = Math.Max(1, height - footerLines);
        var linesUsed = 0;

        var compactHeader = height < 15;
        if (compactHeader)
        {
            // Compact 2-line header for very short terminals (no box borders).
            var titleLeft = $"{spinner} SWARM";
            var titleRight = width >= 36 ? $"{clock}" : string.Empty;
            var gap = Math.Max(1, width - titleLeft.Length - titleRight.Length);
            var titlePlain = Truncate(titleLeft + new string(' ', gap) + titleRight, width);
            AppendLine(sb, $"{Bold}{White}{titlePlain}{Reset}");
            linesUsed++;

            if (linesUsed < maxBodyLines)
            {
                var pctText = string.Create(CultureInfo.InvariantCulture, $" {pct,5:F1}% ({counts.Done}/{counts.Total})");
                var barWidth = Math.Max(4, width - pctText.Length - 2);
                sb.Append('[');
                AppendProgressBar(sb, barWidth, pct, counts.Total > 0, state.DitherEnabled, isActive, frame);
                sb.Append(']');
                sb.Append(Bold);
                sb.Append(Truncate(pctText, Math.Max(0, width - barWidth - 2)));
                sb.Append(Reset);
                sb.Append("\x1b[K\n");
                linesUsed++;
            }
        }
        else
        {
            var innerWidth = Math.Max(4, width - 2);

            // Top border
            AppendLine(sb, $"{Cyan}┌{new string('─', innerWidth)}┐{Reset}");
            linesUsed++;

            // Dithered horizontal shimmer accent bar inside header box
            if (state.DitherEnabled && height >= 16)
            {
                sb.Append($"{Cyan}│{Reset}");
                AppendHeaderShimmer(sb, innerWidth, isActive, frame);
                AppendLine(sb, $"{Cyan}│{Reset}");
                linesUsed++;
            }

            // Title line
            var titleText = width < 48 ? $" {spinner} SWARM" : $" {spinner} SWARM QUEUE DASHBOARD";
            var titleRight = width >= 36 ? $"{clock} " : string.Empty;
            var titleGap = Math.Max(1, innerWidth - titleText.Length - titleRight.Length);
            var titleContent = Truncate(titleText + new string(' ', titleGap) + titleRight, innerWidth).PadRight(innerWidth);
            AppendLine(sb, $"{Cyan}│{Reset}{Bold}{White}{titleContent}{Reset}{Cyan}│{Reset}");
            linesUsed++;

            // DB, live poll, throughput & ETA line
            var statsSuffix = FormatThroughputAndEta(snapshot, counts, nowUnix);
            string infoLine;
            if (width >= 90)
            {
                var rightInfo = statsSuffix.Length > 0 ? $" | {statsSuffix} " : " ";
                var leftPrefix = " DB: ";
                var refreshPart = " | Live: 100ms";
                var maxDbLen = Math.Max(8, innerWidth - leftPrefix.Length - refreshPart.Length - rightInfo.Length);
                infoLine = $"{leftPrefix}{Truncate(dbPath, maxDbLen)}{refreshPart}{rightInfo}";
            }
            else if (width >= 52)
            {
                var tail = statsSuffix.Length > 0 ? $" | {statsSuffix}" : " | 100ms";
                var maxDbLen = Math.Max(6, innerWidth - 5 - tail.Length);
                infoLine = $" DB: {Truncate(dbPath, maxDbLen)}{tail}";
            }
            else
            {
                infoLine = statsSuffix.Length > 0 ? $" {statsSuffix}" : $" {Truncate(dbPath, Math.Max(4, innerWidth - 2))}";
            }

            var infoPlain = Truncate(infoLine, innerWidth).PadRight(innerWidth);
            AppendLine(sb, $"{Cyan}│{Reset}{Dim}{infoPlain}{Reset}{Cyan}│{Reset}");
            linesUsed++;

            // Progress bar line (preserves exact "XX.X% (done/total)" format)
            var pctText = string.Create(CultureInfo.InvariantCulture, $" {pct,5:F1}% ({counts.Done}/{counts.Total})");
            var barWidth = Math.Max(4, innerWidth - pctText.Length - 4);
            var usedInside = 1 + 1 + barWidth + 1 + pctText.Length;
            var padAfterBar = Math.Max(0, innerWidth - usedInside);
            sb.Append($"{Cyan}│{Reset} [");
            AppendProgressBar(sb, barWidth, pct, counts.Total > 0, state.DitherEnabled, isActive, frame);
            sb.Append(']');
            sb.Append(Bold);
            sb.Append(Truncate(pctText, Math.Max(0, innerWidth - barWidth - 3)));
            sb.Append(Reset);
            if (padAfterBar > 0)
            {
                sb.Append(' ', padAfterBar);
            }

            AppendLine(sb, $"{Cyan}│{Reset}");
            linesUsed++;

            // Bottom border
            AppendLine(sb, $"{Cyan}└{new string('─', innerWidth)}┘{Reset}");
            linesUsed++;
        }

        // Proportional multi-segment queue composition ribbon
        if (state.DitherEnabled && counts.Total > 0 && height >= 17 && linesUsed < maxBodyLines)
        {
            AppendCompositionRibbon(sb, counts, width, frame, isActive);
            sb.Append("\x1b[K\n");
            linesUsed++;
        }

        if (notice is not null && linesUsed < maxBodyLines)
        {
            AppendLine(sb, $"{Yellow}{Truncate(SanitizeSingleLine(notice), width)}{Reset}");
            linesUsed++;
        }

        if (state.ShowDetail)
        {
            RenderDetailView(sb, snapshot, state, width, maxBodyLines, nowUnix, ref linesUsed);
        }
        else
        {
            RenderListView(sb, snapshot, counts, state, width, height, maxBodyLines, nowUnix, ref linesUsed);
        }

        // Pad remaining lines above toast/footer so footer sits cleanly at bottom without scrolling.
        var targetBeforeFooter = Math.Max(linesUsed, height - footerLines);
        while (linesUsed < targetBeforeFooter && linesUsed < height - footerLines)
        {
            AppendLine(sb, string.Empty);
            linesUsed++;
        }

        if (toast is not null && linesUsed < height - 1)
        {
            var toastColor = state.ToastIsError ? $"{BgRed}{White}{Bold}" : $"{BgGreen}{Black}{Bold}";
            var toastText = Truncate($" {toast} ", width);
            AppendLine(sb, $"{toastColor}{toastText}{Reset}");
            linesUsed++;
        }

        // Footer keybindings line (no trailing newline on last line to prevent scroll jitter)
        string footerText;
        if (state.ShowDetail)
        {
            footerText = width >= 68
                ? "j/k: scroll  Esc/Enter: back  d: dither  r: reap  q: quit"
                : "j/k Esc/Ent d r q";
        }
        else
        {
            footerText = width >= 68
                ? "j/k: move  Enter: details  0-5/a: filter  d: dither  r: reap  q: quit"
                : "j/k Enter 0-5 d r q";
        }

        sb.Append($"{Dim}{Truncate(footerText, width)}{Reset}\x1b[K\x1b[J");
    }

    // ------------------------------------------------------------------
    // Ordered-Bayer ANSI Dithering Helpers
    // ------------------------------------------------------------------

    private static double BayerThreshold(int x, int y) => (Bayer4x4[y & 3, x & 3] + 0.5) / 16.0;

    private static char DitherGlyph(double intensity, int x, int y)
    {
        if (intensity <= 0.0) return ' ';
        if (intensity >= 1.0) return '█';

        var scaled = intensity * (ShadeGlyphs.Length - 1);
        var idx = (int)Math.Floor(scaled);
        var frac = scaled - idx;
        if (frac > BayerThreshold(x, y))
        {
            idx++;
        }

        return ShadeGlyphs[Math.Clamp(idx, 0, ShadeGlyphs.Length - 1)];
    }

    private static Rgb LerpRgb(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return new Rgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static void AppendFgRgb(StringBuilder sb, Rgb c)
    {
        if (NoColor || !UseTrueColor)
        {
            return;
        }

        sb.Append("\x1b[38;2;");
        sb.Append(c.R.ToString(CultureInfo.InvariantCulture));
        sb.Append(';');
        sb.Append(c.G.ToString(CultureInfo.InvariantCulture));
        sb.Append(';');
        sb.Append(c.B.ToString(CultureInfo.InvariantCulture));
        sb.Append('m');
    }

    private static void AppendHeaderShimmer(StringBuilder sb, int width, bool isActive, int frame)
    {
        if (width <= 0)
        {
            return;
        }

        var cStart = new Rgb(14, 116, 144);  // deep teal
        var cMid = new Rgb(34, 211, 238);    // bright cyan
        var cEnd = new Rgb(52, 211, 153);    // emerald
        var phase = isActive ? frame * 0.35 : 0.0;

        for (var x = 0; x < width; x++)
        {
            var u = width == 1 ? 0.5 : (double)x / (width - 1);
            // Smooth wave intensity + subtle shimmer when active
            var baseWave = 0.25 + 0.65 * Math.Sin(u * Math.PI);
            var shimmer = isActive ? 0.2 * Math.Sin(x * 0.28 - phase) : 0.0;
            var intensity = Math.Clamp(baseWave + shimmer, 0.12, 0.95);
            var glyph = DitherGlyph(intensity, x, frame % 4);

            if (!NoColor)
            {
                if (UseTrueColor)
                {
                    var col = u < 0.5
                        ? LerpRgb(cStart, cMid, u * 2.0)
                        : LerpRgb(cMid, cEnd, (u - 0.5) * 2.0);
                    AppendFgRgb(sb, col);
                }
                else
                {
                    sb.Append(u < 0.6 ? Cyan : Green);
                }
            }

            sb.Append(glyph);
        }

        sb.Append(Reset);
    }

    private static void AppendProgressBar(
        StringBuilder sb,
        int barWidth,
        double pct,
        bool hasTasks,
        bool ditherEnabled,
        bool isActive,
        int frame)
    {
        if (barWidth <= 0)
        {
            return;
        }

        var clamped = hasTasks ? Math.Clamp(pct, 0.0, 100.0) / 100.0 : 0.0;
        var exactFill = clamped * barWidth;

        if (!ditherEnabled)
        {
            var filled = Math.Clamp((int)Math.Round(exactFill), 0, barWidth);
            var empty = barWidth - filled;
            if (filled > 0)
            {
                sb.Append(Green);
                sb.Append('█', filled);
                sb.Append(Reset);
            }

            if (empty > 0)
            {
                sb.Append(Dim);
                sb.Append('░', empty);
                sb.Append(Reset);
            }

            return;
        }

        var cTeal = new Rgb(20, 184, 166);
        var cCyan = new Rgb(34, 211, 238);
        var cEmerald = new Rgb(52, 211, 153);
        var cTrack = new Rgb(71, 85, 105);
        var featherCells = 3.0;
        var phase = isActive ? frame * 0.45 : 0.0;

        for (var x = 0; x < barWidth; x++)
        {
            var u = barWidth == 1 ? 1.0 : (double)x / (barWidth - 1);
            if (x < exactFill - featherCells)
            {
                var pulse = isActive ? 0.12 * Math.Sin(x * 0.45 - phase) : 0.0;
                var glyph = pulse < -0.06 ? DitherGlyph(0.82, x, 0) : '█';
                if (!NoColor)
                {
                    if (UseTrueColor)
                    {
                        var col = u < 0.5
                            ? LerpRgb(cTeal, cCyan, u * 2.0)
                            : LerpRgb(cCyan, cEmerald, (u - 0.5) * 2.0);
                        AppendFgRgb(sb, col);
                    }
                    else
                    {
                        sb.Append(u < 0.45 ? Cyan : Green);
                    }
                }

                sb.Append(glyph);
            }
            else if (x < exactFill + 0.5 && clamped > 0.0)
            {
                // Feathered Bayer-dithered leading edge (█▓▒░)
                var edgeT = Math.Clamp((exactFill - x + 0.5) / (featherCells + 0.5), 0.18, 0.98);
                var glyph = DitherGlyph(edgeT, x, frame & 3);
                if (!NoColor)
                {
                    if (UseTrueColor)
                    {
                        AppendFgRgb(sb, LerpRgb(cCyan, cEmerald, Math.Clamp(u, 0.0, 1.0)));
                    }
                    else
                    {
                        sb.Append(Cyan);
                    }
                }

                sb.Append(glyph == ' ' ? '░' : glyph);
            }
            else
            {
                // Dim stipple unfilled track
                if (!NoColor)
                {
                    if (UseTrueColor)
                    {
                        AppendFgRgb(sb, cTrack);
                    }
                    else
                    {
                        sb.Append(Dim);
                    }
                }

                sb.Append('░');
            }
        }

        sb.Append(Reset);
    }

    private static void AppendCompositionRibbon(
        StringBuilder sb,
        StatusCounts counts,
        int width,
        int frame,
        bool isActive)
    {
        if (width <= 0 || counts.Total <= 0)
        {
            return;
        }

        // Order: DONE (emerald █), CLAIMED (cyan ▓), PENDING (amber ▒), FAILED (crimson ▓), CANCELLED (gray ░)
        var total = (double)counts.Total;
        var wDone = (int)Math.Round(counts.Done / total * width);
        var wClaimed = (int)Math.Round(counts.Claimed / total * width);
        var wPending = (int)Math.Round(counts.Pending / total * width);
        var wFailed = (int)Math.Round(counts.Failed / total * width);
        var wCancelled = Math.Max(0, width - (wDone + wClaimed + wPending + wFailed));

        // Clamp overflow cleanly
        var overflow = (wDone + wClaimed + wPending + wFailed + wCancelled) - width;
        if (overflow > 0 && wDone >= overflow) wDone -= overflow;
        else if (overflow > 0 && wPending >= overflow) wPending -= overflow;
        else if (overflow > 0 && wClaimed >= overflow) wClaimed -= overflow;
        else if (overflow > 0 && wFailed >= overflow) wFailed -= overflow;

        var cDone = new Rgb(52, 211, 153);
        var cClaimed = new Rgb(34, 211, 238);
        var cPending = new Rgb(251, 191, 36);
        var cFailed = new Rgb(248, 113, 113);
        var cCancelled = new Rgb(148, 163, 184);

        var x = 0;
        AppendRibbonSegment(sb, wDone, '█', cDone, Green, ref x, false, frame);
        AppendRibbonSegment(sb, wClaimed, '▓', cClaimed, Cyan, ref x, isActive, frame);
        AppendRibbonSegment(sb, wPending, '▒', cPending, Yellow, ref x, false, frame);
        AppendRibbonSegment(sb, wFailed, '▓', cFailed, Red, ref x, false, frame);
        AppendRibbonSegment(sb, wCancelled, '░', cCancelled, Dim, ref x, false, frame);
        while (x < width)
        {
            sb.Append('░');
            x++;
        }

        sb.Append(Reset);
    }

    private static void AppendRibbonSegment(
        StringBuilder sb,
        int segWidth,
        char baseGlyph,
        Rgb rgb,
        string ansiFallback,
        ref int x,
        bool animate,
        int frame)
    {
        if (segWidth <= 0)
        {
            return;
        }

        if (!NoColor)
        {
            if (UseTrueColor)
            {
                AppendFgRgb(sb, rgb);
            }
            else
            {
                sb.Append(ansiFallback);
            }
        }

        for (var i = 0; i < segWidth; i++)
        {
            if (animate)
            {
                var wave = 0.65 + 0.25 * Math.Sin((x * 0.4) - (frame * 0.5));
                sb.Append(DitherGlyph(wave, x, 1));
            }
            else
            {
                sb.Append(baseGlyph);
            }

            x++;
        }
    }

    private static void AppendSectionHeader(
        StringBuilder sb,
        string title,
        string? suffix,
        int width,
        bool ditherEnabled)
    {
        var suffixLen = suffix?.Length ?? 0;
        if (!ditherEnabled || width < title.Length + suffixLen + 8)
        {
            var plain = Truncate(title + (suffix ?? string.Empty), width);
            var titlePart = Truncate(title, width);
            var rem = plain.Length > titlePart.Length ? plain[titlePart.Length..] : string.Empty;
            AppendLine(sb, $"{Bold}{Cyan}{titlePart}{Reset}{Dim}{rem}{Reset}");
            return;
        }

        const string leftCap = "▓▒░ ";
        const string rightCap = "░▒▓";
        var ruleLen = Math.Max(0, width - leftCap.Length - title.Length - suffixLen - 1 - rightCap.Length);
        AppendLine(
            sb,
            $"{Cyan}{leftCap}{Reset}{Bold}{Cyan}{title}{Reset}{Dim}{suffix ?? string.Empty}{Reset} {Dim}{new string('─', ruleLen)}{Reset}{Cyan}{rightCap}{Reset}");
    }

    // ------------------------------------------------------------------
    // View Rendering (Responsive Width & Height Breakpoints)
    // ------------------------------------------------------------------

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
        int maxBodyLines,
        long nowUnix,
        ref int linesUsed)
    {
        // Status badges (responsive across wide / medium / narrow)
        if (linesUsed < maxBodyLines)
        {
            if (width >= 96)
            {
                var blockedBadge = counts.Blocked > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" {BgMagenta}{White}{Bold} BLOCKED {counts.Blocked} {Reset}")
                    : string.Empty;
                var badges = string.Create(
                    CultureInfo.InvariantCulture,
                    $" {BgYellow}{Black}{Bold} PENDING {counts.Pending} {Reset} {BgBlue}{White}{Bold} CLAIMED {counts.Claimed} {Reset} {BgGreen}{Black}{Bold} DONE {counts.Done} {Reset} {BgRed}{White}{Bold} FAILED {counts.Failed} {Reset} {BgBrightBlack}{White}{Bold} CANCELLED {counts.Cancelled} {Reset}{blockedBadge} {Dim}TOTAL {counts.Total}{Reset}");
                AppendLine(sb, badges);
            }
            else if (width >= 68)
            {
                var blockedPart = counts.Blocked > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" {Magenta}BLK:{counts.Blocked}{Reset}")
                    : string.Empty;
                var badges = string.Create(
                    CultureInfo.InvariantCulture,
                    $" {BgYellow}{Black}{Bold} P {counts.Pending} {Reset} {BgBlue}{White}{Bold} C {counts.Claimed} {Reset} {BgGreen}{Black}{Bold} D {counts.Done} {Reset} {BgRed}{White}{Bold} F {counts.Failed} {Reset} {BgBrightBlack}{White}{Bold} X {counts.Cancelled} {Reset}{blockedPart} {Dim}TOT {counts.Total}{Reset}");
                AppendLine(sb, badges);
            }
            else
            {
                var blockedPart = counts.Blocked > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" B:{counts.Blocked}")
                    : string.Empty;
                var compactBadges = string.Create(
                    CultureInfo.InvariantCulture,
                    $"P:{counts.Pending} C:{counts.Claimed} D:{counts.Done} F:{counts.Failed} X:{counts.Cancelled}{blockedPart} T:{counts.Total}");
                AppendLine(sb, $"{Bold}{Truncate(compactBadges, width)}{Reset}");
            }

            linesUsed++;
        }

        // Workers section: collapse to 1 line on short terminals (height < 18)
        var workers = snapshot?.Workers;
        if (height < 18)
        {
            if (linesUsed < maxBodyLines)
            {
                var wActive = 0;
                var wStale = 0;
                var wDead = 0;
                if (workers is not null)
                {
                    for (var i = 0; i < workers.Count; i++)
                    {
                        var w = workers[i];
                        var isDead = (w.PidAlive == false && w.CurrentTaskId.HasValue) ||
                                     string.Equals(w.Status, "dead", StringComparison.OrdinalIgnoreCase);
                        var isStale = string.Equals(w.Status, "stale", StringComparison.OrdinalIgnoreCase);
                        var isExited = string.Equals(w.Status, "exited", StringComparison.OrdinalIgnoreCase) ||
                                       (w.PidAlive == false && !w.CurrentTaskId.HasValue);
                        if (isDead) wDead++;
                        else if (isStale) wStale++;
                        else if (!isExited) wActive++;
                    }
                }

                var wSummary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"WORKERS: {wActive} active · {wStale} stale · {wDead} dead");
                AppendLine(sb, $"{Cyan}{Truncate(wSummary, width)}{Reset}");
                linesUsed++;
            }
        }
        else
        {
            if (linesUsed < maxBodyLines)
            {
                AppendLine(sb, string.Empty);
                linesUsed++;
            }

            if (linesUsed < maxBodyLines)
            {
                AppendSectionHeader(sb, "ACTIVE WORKERS", null, width, state.DitherEnabled);
                linesUsed++;
            }

            var isWide = width >= 100;
            var isNarrow = width < 68;
            var wWorker = isWide ? 18 : isNarrow ? 12 : 14;
            var showPid = !isNarrow;
            var wPid = isWide ? 8 : 7;
            var wStatus = 9;
            var wTask = 6;

            if (linesUsed < maxBodyLines)
            {
                var workerHeader = showPid
                    ? $"{"WORKER".PadRight(wWorker)} {"PID".PadRight(wPid)} {"STATUS".PadRight(wStatus)} {"TASK".PadRight(wTask)} HEARTBEAT"
                    : $"{"WORKER".PadRight(wWorker)} {"STATUS".PadRight(wStatus)} {"TASK".PadRight(wTask)} HB";
                AppendLine(sb, $"{Dim}{Truncate(workerHeader, width)}{Reset}");
                linesUsed++;
            }

            var maxWorkerRows = Math.Clamp((maxBodyLines - linesUsed) / 3, 1, 5);
            if (workers is null || workers.Count == 0)
            {
                if (linesUsed < maxBodyLines)
                {
                    AppendLine(sb, $"{Dim}(no workers registered){Reset}");
                    linesUsed++;
                }
            }
            else
            {
                var showWorkers = Math.Min(workers.Count, Math.Min(maxWorkerRows, Math.Max(0, maxBodyLines - linesUsed - 1)));
                for (var i = 0; i < showWorkers && linesUsed < maxBodyLines; i++)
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
                    var ageText = isNarrow
                        ? FormatDuration(w.HeartbeatAgeSeconds)
                        : FormatDuration(w.HeartbeatAgeSeconds) + " ago";
                    var ageColor = isDeadHoldingTask || isStale || w.HeartbeatAgeSeconds >= 120
                        ? Red
                        : w.HeartbeatAgeSeconds >= 30
                            ? Yellow
                            : isExitedIdle
                                ? Dim
                                : Green;

                    var row = showPid
                        ? $"{workerCol} {pidCol} {statusColor}{statusCol}{Reset} {taskCol} {ageColor}{ageText}{Reset}"
                        : $"{workerCol} {statusColor}{statusCol}{Reset} {taskCol} {ageColor}{ageText}{Reset}";
                    AppendLine(sb, row);
                    linesUsed++;
                }

                if (workers.Count > showWorkers && linesUsed < maxBodyLines)
                {
                    AppendLine(sb, string.Create(CultureInfo.InvariantCulture, $"{Dim}… and {workers.Count - showWorkers} more workers{Reset}"));
                    linesUsed++;
                }
            }
        }

        if (linesUsed < maxBodyLines && height >= 16)
        {
            AppendLine(sb, string.Empty);
            linesUsed++;
        }

        // Filtered tasks header
        var filtered = GetFilteredTasks(snapshot, state.Filter);
        SyncSelection(filtered, state);

        var filterBadge = state.Filter switch
        {
            TaskFilter.All => width < 48 ? "TASKS" : "TASKS [ALL]",
            TaskFilter.Pending => width < 48 ? "PENDING" : "TASKS [FILTER: PENDING]",
            TaskFilter.Claimed => width < 48 ? "CLAIMED" : "TASKS [FILTER: CLAIMED]",
            TaskFilter.Done => width < 48 ? "DONE" : "TASKS [FILTER: DONE]",
            TaskFilter.Failed => width < 48 ? "FAILED" : "TASKS [FILTER: FAILED]",
            TaskFilter.Cancelled => width < 48 ? "CANCELLED" : "TASKS [FILTER: CANCELLED]",
            _ => "TASKS [ALL]"
        };
        var countSuffix = snapshot is null
            ? string.Empty
            : state.Filter == TaskFilter.All
                ? string.Create(CultureInfo.InvariantCulture, $" ({filtered.Count})")
                : string.Create(CultureInfo.InvariantCulture, $" ({filtered.Count}/{snapshot.Tasks.Count})");
        if (linesUsed < maxBodyLines)
        {
            AppendSectionHeader(sb, filterBadge, countSuffix, width, state.DitherEnabled);
            linesUsed++;
        }

        // Responsive task table columns
        var showWorkerCol = width >= 62;
        var showAttCol = width >= 68;
        var showAgeCol = width >= 80;
        const int cMarker = 2;
        var cId = width < 48 ? 4 : 6;
        var cStatus = width < 48 ? 7 : 9;
        var cWorker = width >= 100 ? 14 : 10;
        var cAttempts = width >= 100 ? 8 : 6;
        var cAge = width >= 100 ? 9 : 7;

        var prefixWidth = cMarker + cId + 1 + cStatus + 1;
        if (showWorkerCol) prefixWidth += cWorker + 1;
        if (showAttCol) prefixWidth += cAttempts + 1;
        if (showAgeCol) prefixWidth += cAge + 1;
        var cTitle = Math.Max(4, width - prefixWidth);

        if (linesUsed < maxBodyLines)
        {
            var hdr = new StringBuilder();
            hdr.Append("  ");
            hdr.Append("ID".PadRight(cId)).Append(' ');
            hdr.Append("STATUS".PadRight(cStatus)).Append(' ');
            if (showWorkerCol) hdr.Append("WORKER".PadRight(cWorker)).Append(' ');
            if (showAttCol) hdr.Append("ATT".PadRight(cAttempts)).Append(' ');
            if (showAgeCol) hdr.Append("AGE".PadRight(cAge)).Append(' ');
            hdr.Append("TITLE");
            AppendLine(sb, $"{Dim}{Truncate(hdr.ToString(), width)}{Reset}");
            linesUsed++;
        }

        var availableTaskRows = Math.Max(0, maxBodyLines - linesUsed);
        if (availableTaskRows <= 0)
        {
            return;
        }

        if (filtered.Count == 0)
        {
            var emptyText = state.Filter == TaskFilter.All
                ? "(no tasks in queue)"
                : "(no tasks match filter — press 0/a)";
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

        for (var i = state.ListScrollOffset; i < endIdx && linesUsed < maxBodyLines; i++)
        {
            var t = filtered[i];
            var isSelected = i == state.SelectedIndex;
            var marker = isSelected ? "▸ " : "  ";
            var idCol = Truncate(string.Create(CultureInfo.InvariantCulture, $"#{t.Id}"), cId).PadRight(cId);
            var statusPlain = Truncate(t.Status.ToUpperInvariant(), cStatus).PadRight(cStatus);
            var statusColor = GetStatusColor(t.Status);
            var detailPlain = Truncate(BuildTaskSummaryLine(t), cTitle);

            var middle = new StringBuilder();
            if (showWorkerCol) middle.Append(Truncate(t.WorkerId ?? "-", cWorker).PadRight(cWorker)).Append(' ');
            if (showAttCol) middle.Append(Truncate(string.Create(CultureInfo.InvariantCulture, $"{t.Attempts}/{t.MaxAttempts}"), cAttempts).PadRight(cAttempts)).Append(' ');
            if (showAgeCol) middle.Append(Truncate(FormatDuration(GetTaskElapsedSeconds(t, nowUnix)), cAge).PadRight(cAge)).Append(' ');

            if (isSelected)
            {
                var paddedDetail = detailPlain.PadRight(cTitle);
                var errStyle = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status == "failed" ? Red : string.Empty;
                AppendLine(
                    sb,
                    $"{Reverse}{marker}{idCol} {statusColor}{statusPlain}{DefaultFg} {middle}{errStyle}{paddedDetail}{Reset}");
            }
            else
            {
                var detailColor = !string.IsNullOrWhiteSpace(t.ErrorMessage) && t.Status == "failed" ? Red : string.Empty;
                var detailReset = detailColor.Length > 0 ? Reset : string.Empty;
                AppendLine(
                    sb,
                    $"{marker}{idCol} {statusColor}{statusPlain}{Reset} {middle}{detailColor}{detailPlain}{detailReset}");
            }

            linesUsed++;
        }

        if (hasOverflow && linesUsed < maxBodyLines)
        {
            AppendLine(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Dim}{Truncate($"… showing {state.ListScrollOffset + 1}-{endIdx} of {filtered.Count} tasks", width)}{Reset}"));
            linesUsed++;
        }
    }

    private static void RenderDetailView(
        StringBuilder sb,
        SwarmSnapshot? snapshot,
        DashboardState state,
        int width,
        int maxBodyLines,
        long nowUnix,
        ref int linesUsed)
    {
        if (linesUsed >= maxBodyLines)
        {
            return;
        }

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
        var availableLines = Math.Max(1, maxBodyLines - linesUsed - 1);
        var maxOffset = Math.Max(0, lines.Count - availableLines);
        state.DetailScrollOffset = Math.Clamp(state.DetailScrollOffset, 0, maxOffset);

        var start = state.DetailScrollOffset;
        var end = Math.Min(lines.Count, start + availableLines);
        var scrollInfo = lines.Count > availableLines
            ? string.Create(CultureInfo.InvariantCulture, $" [{start + 1}-{end}/{lines.Count}]")
            : string.Empty;

        AppendSectionHeader(sb, "TASK DETAILS", scrollInfo, width, state.DitherEnabled);
        linesUsed++;

        for (var i = start; i < end && linesUsed < maxBodyLines; i++)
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
        var contentWidth = Math.Max(12, width - 2);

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
            lines.Add($"{Dim}Key:      {Reset}{Truncate(SanitizeSingleLine(task.Key), Math.Max(8, width - 10))}");
        }

        if (!string.IsNullOrWhiteSpace(task.Role))
        {
            lines.Add($"{Dim}Role:     {Reset}{Truncate(SanitizeSingleLine(task.Role), Math.Max(8, width - 10))}");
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
        lines.Add($"{Dim}Created:   {Reset}{Truncate(FormatTimestampWithAge(task.CreatedAt, nowUnix), Math.Max(8, width - 11))}");
        if (task.ClaimedAt is long claimedAt)
        {
            lines.Add($"{Dim}Claimed:   {Reset}{Truncate(FormatTimestampWithAge(claimedAt, nowUnix), Math.Max(8, width - 11))}");
        }

        if (task.HeartbeatAt is long heartbeatAt)
        {
            lines.Add($"{Dim}Heartbeat: {Reset}{Truncate(FormatTimestampWithAge(heartbeatAt, nowUnix), Math.Max(8, width - 11))}");
        }

        if (task.CompletedAt is long completedAt)
        {
            lines.Add($"{Dim}Completed: {Reset}{Truncate(FormatTimestampWithAge(completedAt, nowUnix), Math.Max(8, width - 11))}");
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
                var msgWidth = Math.Max(8, width - plainLen);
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
