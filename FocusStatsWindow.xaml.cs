using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

/// <summary>
/// Liquid Glass Pomodoro Focus Statistics &amp; Daily Goal dashboard:
/// Today progress ring, 7-day bar chart with goal benchmark, current month heatmap, All-time total &amp; streak.
/// </summary>
public partial class FocusStatsWindow : Window
{
    private readonly WidgetState _state;
    private readonly PomodoroService _pomodoro;
    private readonly Action _onSettingsChanged;

    internal FocusStatsWindow(WidgetState state, PomodoroService pomodoro, Action onSettingsChanged)
    {
        _state = state;
        _pomodoro = pomodoro;
        _onSettingsChanged = onSettingsChanged;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeInterop.ApplyWin11Frame(hwnd);
            NativeInterop.SetBlurEffect(hwnd, NativeInterop.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND, 0x8C101828);
        };

        _pomodoro.StateChanged += OnPomodoroStateChanged;
        Loaded += (_, _) => RefreshAllStats();
        Closed += (_, _) => _pomodoro.StateChanged -= OnPomodoroStateChanged;
    }

    private void OnPomodoroStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshAllStats);
            return;
        }
        RefreshAllStats();
    }

    public void RefreshAllStats()
    {
        int goal = Math.Max(1, _state.PomodoroDailyGoalMinutes);
        int todayMins = _pomodoro.GetTodayFocusMinutes();
        double todayFrac = Math.Clamp(todayMins / (double)goal, 0.0, 1.0);

        // 1. Live Timer & Controls
        LiveTimerBigText.Text = _pomodoro.IsActive
            ? _pomodoro.FormatRemaining()
            : $"{_state.PomodoroFocusMinutes:00}:00";

        LivePhaseSubText.Text = _pomodoro.Phase switch
        {
            PomodoroPhase.RunningFocus => "Đang trong phiên Tập trung — giữ nhịp nhé!",
            PomodoroPhase.PausedFocus => "Phiên Tập trung đang tạm dừng",
            PomodoroPhase.RunningBreak => "Đang nghỉ ngắn — thư giãn mắt & uống nước",
            PomodoroPhase.PausedBreak => "Phiên nghỉ đang tạm dừng",
            _ => $"Mục tiêu hôm nay: {todayMins} / {goal} phút"
        };

        StartPauseBtnText.Text = _pomodoro.IsRunning ? "⏸ Tạm dừng" : (_pomodoro.IsActive ? "▶ Tiếp tục" : "▶ Tập trung");
        StopLogBtn.Visibility = _pomodoro.IsActive ? Visibility.Visible : Visibility.Collapsed;

        // 2. Today Circular Ring
        TodayPercentText.Text = $"{(int)Math.Round(todayFrac * 100)}%";
        TodayRatioText.Text = $"{todayMins}/{goal}p";
        TodayRingPath.Data = BuildRingArc(47, 47, 43.5, todayFrac);

        // 3. All-time & Streak
        var (totalMins, completedSessions, streakDays) = _pomodoro.GetAllTimeAndStreak();
        AllTimeTotalText.Text = FormatHoursMinutes(totalMins);
        AllTimeSessionsText.Text = $"{completedSessions} phiên";
        StreakText.Text = $"🔥 {streakDays} ngày";

        // 4. Weekly Bar Chart (7 days)
        RenderWeeklyChart(goal);

        // 5. Monthly Summary & Heatmap
        RenderMonthlyHeatmap(goal);

        // 6. Goal & Duration Labels
        GoalLabelText.Text = $"Mục tiêu: {goal}p/ngày";
        DurationLabelText.Text = $"Phiên: {_state.PomodoroFocusMinutes}p Tập trung / {_state.PomodoroBreakMinutes}p Nghỉ";
    }

    private void RenderWeeklyChart(int goal)
    {
        WeeklyChartCanvas.Children.Clear();
        var days = _pomodoro.GetLast7DaysFocus();
        int weekSum = days.Sum(d => d.Minutes);
        WeeklyTotalText.Text = $"Tổng tuần: {FormatHoursMinutes(weekSum)}";

        double canvasW = WeeklyChartCanvas.ActualWidth > 100 ? WeeklyChartCanvas.ActualWidth : 388;
        const double chartTop = 8.0;
        const double chartBottom = 74.0;
        double chartH = chartBottom - chartTop;

        int maxVal = Math.Max(goal, days.Max(d => d.Minutes));
        maxVal = Math.Max(30, maxVal);

        // Dashed horizontal Daily Goal reference line
        double goalY = chartBottom - (goal / (double)maxVal) * chartH;
        var goalLine = new Line
        {
            X1 = 0,
            X2 = canvasW,
            Y1 = goalY,
            Y2 = goalY,
            Stroke = new SolidColorBrush(WpfColor.FromArgb(0x66, 0x34, 0xD3, 0x99)),
            StrokeThickness = 1,
            StrokeDashArray = [4, 3]
        };
        WeeklyChartCanvas.Children.Add(goalLine);

        double slotW = canvasW / 7.0;
        double barW = Math.Min(28, slotW * 0.48);

        for (int i = 0; i < days.Count; i++)
        {
            var (date, mins) = days[i];
            bool isToday = date.Date == DateTime.Today;
            bool hitGoal = mins >= goal;
            double barH = mins > 0 ? Math.Max(5.0, (mins / (double)maxVal) * chartH) : 3.0;
            double x = i * slotW + (slotW - barW) * 0.5;
            double y = chartBottom - barH;

            var bar = new Border
            {
                Width = barW,
                Height = barH,
                CornerRadius = new CornerRadius(5, 5, 2, 2),
                ToolTip = $"{date:dd/MM}: {mins} phút / {goal}p mục tiêu",
                Background = mins == 0
                    ? new SolidColorBrush(WpfColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF))
                    : new LinearGradientBrush(
                        hitGoal ? WpfColor.FromRgb(0x34, 0xD3, 0x99) : WpfColor.FromRgb(0x38, 0xBD, 0xF8),
                        hitGoal ? WpfColor.FromRgb(0x10, 0xB9, 0x81) : WpfColor.FromRgb(0x63, 0x66, 0xF1),
                        90)
            };
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, y);
            WeeklyChartCanvas.Children.Add(bar);

            string dowLabel = date.DayOfWeek switch
            {
                DayOfWeek.Monday => "T2",
                DayOfWeek.Tuesday => "T3",
                DayOfWeek.Wednesday => "T4",
                DayOfWeek.Thursday => "T5",
                DayOfWeek.Friday => "T6",
                DayOfWeek.Saturday => "T7",
                _ => "CN"
            };
            var lbl = new TextBlock
            {
                Text = isToday ? "Nay" : dowLabel,
                FontSize = 10,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = new SolidColorBrush(isToday
                    ? WpfColor.FromRgb(0x7D, 0xD3, 0xFC)
                    : WpfColor.FromRgb(0x94, 0xA3, 0xB8)),
                Width = slotW,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(lbl, i * slotW);
            Canvas.SetTop(lbl, chartBottom + 5);
            WeeklyChartCanvas.Children.Add(lbl);
        }
    }

    private void RenderMonthlyHeatmap(int goal)
    {
        MonthHeatmapGrid.Children.Clear();
        var today = DateTime.Today;
        int daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
        var (monthTotal, dayMap) = _pomodoro.GetCurrentMonthFocus();

        MonthTitleText.Text = $"THÁNG {today.Month}/{today.Year} (LỊCH NHIỆT)";
        MonthTotalText.Text = $"Tổng tháng: {FormatHoursMinutes(monthTotal)}";

        for (int day = 1; day <= daysInMonth; day++)
        {
            int mins = dayMap.TryGetValue(day, out int m) ? m : 0;
            double ratio = Math.Clamp(mins / (double)goal, 0.0, 1.0);
            bool isToday = day == today.Day;

            WpfColor fill = mins == 0
                ? WpfColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)
                : ratio >= 1.0
                    ? WpfColor.FromArgb(0xD8, 0x34, 0xD3, 0x99)
                    : WpfColor.FromArgb((byte)(0x48 + ratio * 0x90), 0x38, 0xBD, 0xF8);

            var cell = new Border
            {
                Height = 24,
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(fill),
                BorderBrush = new SolidColorBrush(isToday
                    ? WpfColor.FromRgb(0xFF, 0xFF, 0xFF)
                    : WpfColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(isToday ? 1.3 : 0.7),
                ToolTip = $"Ngày {day}/{today.Month}: {mins} phút tập trung",
                Child = new TextBlock
                {
                    Text = day.ToString(CultureInfo.InvariantCulture),
                    FontSize = 9.5,
                    FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = new SolidColorBrush(mins > 0 ? Colors.White : WpfColor.FromArgb(0x88, 0xE2, 0xE8, 0xF0)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            MonthHeatmapGrid.Children.Add(cell);
        }
    }

    private static StreamGeometry BuildRingArc(double cx, double cy, double r, double fraction)
    {
        var geo = new StreamGeometry();
        if (fraction <= 0.002)
        {
            geo.Freeze();
            return geo;
        }
        double sweepDeg = Math.Clamp(fraction, 0.005, 0.999) * 360.0;
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + sweepDeg * Math.PI / 180.0;
        Point startPt = new(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        Point endPt = new(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));

        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, false, false);
            ctx.ArcTo(endPt, new Size(r, r), 0, sweepDeg > 180.0, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        return geo;
    }

    private static string FormatHoursMinutes(int totalMinutes)
    {
        int h = totalMinutes / 60;
        int m = totalMinutes % 60;
        return h > 0 ? $"{h}g {m}p" : $"{m}p";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void StartPauseBtn_Click(object sender, RoutedEventArgs e) => _pomodoro.ToggleStartPause();
    private void StartBreakBtn_Click(object sender, RoutedEventArgs e) => _pomodoro.StartBreak();
    private void StopLogBtn_Click(object sender, RoutedEventArgs e) => _pomodoro.StopAndReset(recordEarlyFocus: true);

    private void GoalPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string s && int.TryParse(s, out int mins))
        {
            _state.PomodoroDailyGoalMinutes = mins;
            StorageService.Save(_state);
            _onSettingsChanged();
            RefreshAllStats();
        }
    }

    private void DurationPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string s)
        {
            var parts = s.Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0], out int f) && int.TryParse(parts[1], out int br))
            {
                _state.PomodoroFocusMinutes = f;
                _state.PomodoroBreakMinutes = br;
                StorageService.Save(_state);
                _onSettingsChanged();
                RefreshAllStats();
            }
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
