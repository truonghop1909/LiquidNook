using System.Globalization;
using System.IO;
using System.Media;
using System.Text.Json;
using System.Windows.Threading;

namespace LiquidNook;

public enum PomodoroPhase
{
    Idle,
    RunningFocus,
    PausedFocus,
    RunningBreak,
    PausedBreak
}

public sealed class FocusSessionRecord
{
    public string DateKey { get; set; } = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public DateTime StartedAtLocal { get; set; }
    public DateTime EndedAtLocal { get; set; }
    public int DurationMinutes { get; set; }
    public string SessionType { get; set; } = "Focus"; // "Focus" | "Break"
    public bool Completed { get; set; }
}

public sealed class FocusHistoryData
{
    public List<FocusSessionRecord> Sessions { get; set; } = [];
}

/// <summary>
/// Ultra-lightweight Pomodoro / Focus Timer engine &amp; local JSON statistics store.
/// - Ticks 1 Hz ONLY while actively running (0% CPU when idle).
/// - Saves history asynchronously in %LocalAppData%\LiquidNook\pomodoro_history.json.
/// - Logs actual elapsed focus minutes on completion or early stop (breaks excluded from focus totals).
/// </summary>
internal sealed class PomodoroService
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string HistoryFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidNook", "pomodoro_history.json");

    private readonly WidgetState _state;
    private readonly DispatcherTimer _tickTimer;

    private FocusHistoryData _history;
    private DateTime _phaseStartedAtLocal;
    private DateTime _lastTickUtc;
    private TimeSpan _elapsedInPhase = TimeSpan.Zero;
    private TimeSpan _targetDuration = TimeSpan.FromMinutes(25);

    public PomodoroPhase Phase { get; private set; } = PomodoroPhase.Idle;

    public bool IsActive => Phase != PomodoroPhase.Idle;
    public bool IsRunning => Phase is PomodoroPhase.RunningFocus or PomodoroPhase.RunningBreak;
    public bool IsFocusPhase => Phase is PomodoroPhase.RunningFocus or PomodoroPhase.PausedFocus;
    public bool IsBreakPhase => Phase is PomodoroPhase.RunningBreak or PomodoroPhase.PausedBreak;

    /// <summary>
    /// Live whole focus minutes elapsed in the current active/paused Focus session (not yet flushed to history).
    /// Included in all Today/Week/Month/All-time stats so Focus Mode updates statistics in real time with zero double-counting.
    /// </summary>
    private int ActiveFocusElapsedMinutes =>
        IsFocusPhase ? (int)Math.Floor(_elapsedInPhase.TotalMinutes) : 0;

    public TimeSpan Remaining => _targetDuration > _elapsedInPhase ? _targetDuration - _elapsedInPhase : TimeSpan.Zero;
    public double ProgressFraction => _targetDuration.TotalSeconds > 0.1
        ? Math.Clamp(_elapsedInPhase.TotalSeconds / _targetDuration.TotalSeconds, 0.0, 1.0)
        : 0.0;

    public event Action? StateChanged;
    public event Action<bool, int>? SessionCompleted; // (wasFocus, loggedMinutes)

    public PomodoroService(WidgetState state)
    {
        _state = state;
        _history = LoadHistory();

        _tickTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _tickTimer.Tick += OnTick;
    }

    public string FormatRemaining()
    {
        var rem = Remaining;
        int totalMins = (int)Math.Floor(rem.TotalMinutes);
        return $"{totalMins:00}:{rem.Seconds:00}";
    }

    public void ToggleStartPause()
    {
        switch (Phase)
        {
            case PomodoroPhase.Idle:
                StartFocus();
                break;
            case PomodoroPhase.RunningFocus:
                AccumulateElapsed();
                Phase = PomodoroPhase.PausedFocus;
                _tickTimer.Stop();
                StateChanged?.Invoke();
                break;
            case PomodoroPhase.PausedFocus:
                Phase = PomodoroPhase.RunningFocus;
                _lastTickUtc = DateTime.UtcNow;
                _tickTimer.Start();
                StateChanged?.Invoke();
                break;
            case PomodoroPhase.RunningBreak:
                AccumulateElapsed();
                Phase = PomodoroPhase.PausedBreak;
                _tickTimer.Stop();
                StateChanged?.Invoke();
                break;
            case PomodoroPhase.PausedBreak:
                Phase = PomodoroPhase.RunningBreak;
                _lastTickUtc = DateTime.UtcNow;
                _tickTimer.Start();
                StateChanged?.Invoke();
                break;
        }
    }

    public void StartFocus()
    {
        // Preserve any accumulated focus minutes if restarting from an active/paused Focus session
        FlushActiveFocusIfNeeded(completed: false, saveSynchronously: false);

        int mins = Math.Clamp(_state.PomodoroFocusMinutes, 1, 180);
        _targetDuration = TimeSpan.FromMinutes(mins);
        _elapsedInPhase = TimeSpan.Zero;
        _phaseStartedAtLocal = DateTime.Now;
        _lastTickUtc = DateTime.UtcNow;
        Phase = PomodoroPhase.RunningFocus;
        _tickTimer.Start();
        StateChanged?.Invoke();
    }

    public void StartBreak()
    {
        // Preserve accumulated focus minutes instead of discarding them when switching to Break!
        FlushActiveFocusIfNeeded(completed: false, saveSynchronously: false);

        int mins = Math.Clamp(_state.PomodoroBreakMinutes, 1, 60);
        _targetDuration = TimeSpan.FromMinutes(mins);
        _elapsedInPhase = TimeSpan.Zero;
        _phaseStartedAtLocal = DateTime.Now;
        _lastTickUtc = DateTime.UtcNow;
        Phase = PomodoroPhase.RunningBreak;
        _tickTimer.Start();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Stops the current session early and records actual focused minutes (if &gt;= 1 minute elapsed in Focus mode).
    /// Break time is never added to Focus statistics.
    /// </summary>
    public int StopAndReset(bool recordEarlyFocus = true)
    {
        if (IsRunning) AccumulateElapsed();
        _tickTimer.Stop();

        int loggedMinutes = recordEarlyFocus
            ? FlushActiveFocusIfNeeded(completed: false, saveSynchronously: true)
            : 0;

        Phase = PomodoroPhase.Idle;
        _elapsedInPhase = TimeSpan.Zero;
        StateChanged?.Invoke();
        return loggedMinutes;
    }

    /// <summary>
    /// Called on app shutdown/reinstall so in-progress Focus minutes are safely persisted to disk.
    /// </summary>
    public void FlushAndStopForExit()
    {
        if (IsRunning) AccumulateElapsed();
        _tickTimer.Stop();
        FlushActiveFocusIfNeeded(completed: false, saveSynchronously: true);
        Phase = PomodoroPhase.Idle;
        _elapsedInPhase = TimeSpan.Zero;
    }

    private int FlushActiveFocusIfNeeded(bool completed, bool saveSynchronously)
    {
        if (!IsFocusPhase) return 0;
        if (IsRunning) AccumulateElapsed();

        int actualMins = (int)Math.Floor(_elapsedInPhase.TotalMinutes);
        if (actualMins < 1) return 0;

        RecordSession(isFocus: true, minutes: actualMins, completed: completed, saveSynchronously: saveSynchronously);
        _elapsedInPhase = TimeSpan.Zero;
        return actualMins;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsRunning) return;
        AccumulateElapsed();

        if (_elapsedInPhase >= _targetDuration)
        {
            bool wasFocus = Phase == PomodoroPhase.RunningFocus;
            int totalMins = Math.Max(1, (int)Math.Round(_targetDuration.TotalMinutes));
            _tickTimer.Stop();

            if (wasFocus)
            {
                RecordSession(isFocus: true, minutes: totalMins, completed: true);
            }
            else
            {
                RecordSession(isFocus: false, minutes: totalMins, completed: true);
            }

            if (_state.PomodoroSoundEnabled)
            {
                try { SystemSounds.Asterisk.Play(); } catch { }
            }

            Phase = PomodoroPhase.Idle;
            _elapsedInPhase = TimeSpan.Zero;
            StateChanged?.Invoke();
            SessionCompleted?.Invoke(wasFocus, wasFocus ? totalMins : 0);
            return;
        }

        StateChanged?.Invoke();
    }

    private void AccumulateElapsed()
    {
        var nowUtc = DateTime.UtcNow;
        var delta = nowUtc - _lastTickUtc;
        _lastTickUtc = nowUtc;
        if (delta > TimeSpan.Zero && delta < TimeSpan.FromMinutes(10))
        {
            _elapsedInPhase += delta;
        }
    }

    private void RecordSession(bool isFocus, int minutes, bool completed, bool saveSynchronously = false)
    {
        var rec = new FocusSessionRecord
        {
            DateKey = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartedAtLocal = _phaseStartedAtLocal == default ? DateTime.Now.AddMinutes(-minutes) : _phaseStartedAtLocal,
            EndedAtLocal = DateTime.Now,
            DurationMinutes = minutes,
            SessionType = isFocus ? "Focus" : "Break",
            Completed = completed
        };

        lock (FileLock)
        {
            _history.Sessions.Add(rec);
        }

        if (saveSynchronously)
            SaveHistoryNow();
        else
            SaveHistoryAsync();
    }

    public void StopTimer() => _tickTimer.Stop();

    // =========================================================================
    // STATISTICS QUERIES (TODAY, LAST 7 DAYS, CURRENT MONTH, ALL-TIME & STREAK)
    // =========================================================================
    public int GetTodayFocusMinutes()
    {
        string todayKey = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int liveMins = ActiveFocusElapsedMinutes;
        lock (FileLock)
        {
            return liveMins + _history.Sessions
                .Where(s => s.SessionType == "Focus" && s.DateKey == todayKey)
                .Sum(s => s.DurationMinutes);
        }
    }

    public List<(DateTime Date, int Minutes)> GetLast7DaysFocus()
    {
        var today = DateTime.Today;
        string todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int liveMins = ActiveFocusElapsedMinutes;
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        lock (FileLock)
        {
            foreach (var s in _history.Sessions)
            {
                if (s.SessionType != "Focus") continue;
                map[s.DateKey] = map.TryGetValue(s.DateKey, out int cur) ? cur + s.DurationMinutes : s.DurationMinutes;
            }
        }

        if (liveMins > 0)
            map[todayKey] = map.TryGetValue(todayKey, out int cur) ? cur + liveMins : liveMins;

        var list = new List<(DateTime, int)>(7);
        for (int i = 6; i >= 0; i--)
        {
            DateTime d = today.AddDays(-i);
            string key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            list.Add((d, map.TryGetValue(key, out int m) ? m : 0));
        }
        return list;
    }

    public (int MonthTotalMinutes, Dictionary<int, int> DailyMinutes) GetCurrentMonthFocus()
    {
        var today = DateTime.Today;
        string prefix = today.ToString("yyyy-MM-", CultureInfo.InvariantCulture);
        int liveMins = ActiveFocusElapsedMinutes;
        var byDay = new Dictionary<int, int>();
        int total = 0;

        lock (FileLock)
        {
            foreach (var s in _history.Sessions)
            {
                if (s.SessionType != "Focus" || !s.DateKey.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                total += s.DurationMinutes;
                if (s.DateKey.Length >= 10 && int.TryParse(s.DateKey[8..10], out int day))
                {
                    byDay[day] = byDay.TryGetValue(day, out int cur) ? cur + s.DurationMinutes : s.DurationMinutes;
                }
            }
        }

        if (liveMins > 0)
        {
            total += liveMins;
            byDay[today.Day] = byDay.TryGetValue(today.Day, out int cur) ? cur + liveMins : liveMins;
        }

        return (total, byDay);
    }

    public (int TotalMinutes, int CompletedFocusSessions, int CurrentStreakDays) GetAllTimeAndStreak()
    {
        int goal = Math.Max(1, _state.PomodoroDailyGoalMinutes);
        var today = DateTime.Today;
        string todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int liveMins = ActiveFocusElapsedMinutes;
        var byDate = new Dictionary<string, int>(StringComparer.Ordinal);
        int totalMins = liveMins;
        int completedCount = 0;

        lock (FileLock)
        {
            foreach (var s in _history.Sessions)
            {
                if (s.SessionType != "Focus") continue;
                totalMins += s.DurationMinutes;
                if (s.Completed) completedCount++;
                byDate[s.DateKey] = byDate.TryGetValue(s.DateKey, out int cur) ? cur + s.DurationMinutes : s.DurationMinutes;
            }
        }

        if (liveMins > 0)
            byDate[todayKey] = byDate.TryGetValue(todayKey, out int cur) ? cur + liveMins : liveMins;

        // Calculate consecutive days meeting daily goal (ending today, or yesterday if today not finished yet)
        int streak = 0;
        DateTime cursor = today;
        if (!(byDate.TryGetValue(todayKey, out int todayMins) && todayMins >= goal))
        {
            cursor = cursor.AddDays(-1);
        }

        while (true)
        {
            string key = cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (byDate.TryGetValue(key, out int mins) && mins >= goal)
            {
                streak++;
                cursor = cursor.AddDays(-1);
            }
            else
            {
                break;
            }
        }

        return (totalMins, completedCount, streak);
    }

    private static FocusHistoryData LoadHistory()
    {
        lock (FileLock)
        {
            try
            {
                if (File.Exists(HistoryFilePath))
                {
                    var data = JsonSerializer.Deserialize<FocusHistoryData>(File.ReadAllText(HistoryFilePath), JsonOpts);
                    if (data is not null)
                    {
                        data.Sessions ??= [];
                        return data;
                    }
                }
            }
            catch { }
            return new FocusHistoryData();
        }
    }

    private void SaveHistoryNow()
    {
        lock (FileLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(HistoryFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = HistoryFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_history, JsonOpts));
                File.Move(tmp, HistoryFilePath, overwrite: true);
            }
            catch { }
        }
    }

    private void SaveHistoryAsync()
    {
        FocusHistoryData snapshot;
        lock (FileLock)
        {
            snapshot = new FocusHistoryData { Sessions = [.. _history.Sessions] };
        }

        _ = Task.Run(() =>
        {
            lock (FileLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(HistoryFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = HistoryFilePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
                    File.Move(tmp, HistoryFilePath, overwrite: true);
                }
                catch { }
            }
        });
    }
}
