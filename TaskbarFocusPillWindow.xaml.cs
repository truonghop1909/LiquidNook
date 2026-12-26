using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

/// <summary>
/// Frameless, fixed-size (82x30 DIP), transparent, always-on-top mini Liquid Glass pill anchored cleanly
/// on the right side of the Windows 11 Taskbar immediately to the LEFT of the "Show hidden icons" (^) cluster.
/// Uses tabular numerals and Win32 style/size locks so width never stretches or jitters across state/second ticks.
/// </summary>
public partial class TaskbarFocusPillWindow : Window
{
    private const double FixedWidthDip = 82.0;
    private const double FixedHeightDip = 30.0;
    private const double ProgressTrackWidthDip = 56.0;

    private const int GWL_STYLE = -16;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private readonly WidgetState _state;
    private readonly PomodoroService _pomodoro;
    private readonly Action _onOpenStats;
    private readonly Action _onOpenHub;
    private readonly DispatcherTimer _anchorTimer;

    private static readonly SolidColorBrush AccentFocusBrush = FreezeSolid(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush AccentBreakBrush = FreezeSolid(WpfColor.FromRgb(0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush AccentPausedBrush = FreezeSolid(WpfColor.FromRgb(0xFB, 0xBF, 0x24));

    private static SolidColorBrush FreezeSolid(WpfColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private IntPtr _hwnd;
    private NativeInterop.RECT _lastTrayRect;
    private int _lockedPhysW;
    private int _lockedPhysH;
    private bool _hiddenByFullscreen;

    internal TaskbarFocusPillWindow(
        WidgetState state,
        PomodoroService pomodoro,
        Action onOpenStats,
        Action onOpenHub)
    {
        _state = state;
        _pomodoro = pomodoro;
        _onOpenStats = onOpenStats;
        _onOpenHub = onOpenHub;
        InitializeComponent();

        _anchorTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _anchorTimer.Tick += (_, _) => TrackTaskbarAnchorAndFullscreen();

        _pomodoro.StateChanged += OnPomodoroStateChanged;
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            RefreshDisplay();
            RepositionOnTaskbar(force: true);
            _anchorTimer.Start();
        };
        Closed += (_, _) =>
        {
            _anchorTimer.Stop();
            _pomodoro.StateChanged -= OnPomodoroStateChanged;
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeInterop.MakeToolOverlayNoActivate(_hwnd);

        // Strip WS_THICKFRAME / WS_MINIMIZEBOX / WS_MAXIMIZEBOX so Windows & users can never resize the pill
        IntPtr style = GetWindowLongPtr(_hwnd, GWL_STYLE);
        long lockedStyle = style.ToInt64() & ~(WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        SetWindowLongPtr(_hwnd, GWL_STYLE, new IntPtr(lockedStyle));

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        RepositionOnTaskbar(force: true);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && _lockedPhysW > 0 && _lockedPhysH > 0)
        {
            var pos = Marshal.PtrToStructure<NativeInterop.WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOSIZE) == 0 && (pos.cx != _lockedPhysW || pos.cy != _lockedPhysH))
            {
                pos.cx = _lockedPhysW;
                pos.cy = _lockedPhysH;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(() => RepositionOnTaskbar(force: true), DispatcherPriority.Loaded);
    }

    private void OnPomodoroStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshDisplay);
            return;
        }
        RefreshDisplay();
    }

    public void RefreshDisplay()
    {
        int todayMins = _pomodoro.GetTodayFocusMinutes();
        int goal = Math.Max(1, _state.PomodoroDailyGoalMinutes);

        if (!_pomodoro.IsActive)
        {
            StatusDot.Fill = todayMins >= goal ? AccentBreakBrush : AccentFocusBrush;
            PillText.Text = $"{todayMins}/{goal}p";
            PillProgressTrack.Visibility = Visibility.Collapsed;
            PillBorder.ToolTip = $"Hôm nay: {todayMins}/{goal} phút tập trung\n• Nhấp trái: Bắt đầu Pomodoro ({_state.PomodoroFocusMinutes}p)\n• Nhấp phải: Thống kê & Cài đặt";
            return;
        }

        bool isBreak = _pomodoro.IsBreakPhase;
        bool isPaused = !_pomodoro.IsRunning;

        SolidColorBrush accentBrush = isBreak ? AccentBreakBrush : (isPaused ? AccentPausedBrush : AccentFocusBrush);

        StatusDot.Fill = accentBrush;
        // Keep compact fixed-width readout ("24:50") with tabular digits; show detailed paused/phase info in hover tooltip above pill
        PillText.Text = _pomodoro.FormatRemaining();

        PillProgressTrack.Visibility = Visibility.Visible;
        PillProgressFill.Background = accentBrush;
        PillProgressFill.Width = ProgressTrackWidthDip * Math.Clamp(1.0 - _pomodoro.ProgressFraction, 0.0, 1.0);

        string phaseLabel = isBreak ? "Đang nghỉ" : (isPaused ? "Tạm dừng" : "Đang tập trung");
        PillBorder.ToolTip = $"{phaseLabel}: {_pomodoro.FormatRemaining()} • Hôm nay: {todayMins}/{goal}p\n• Nhấp trái: Tạm dừng / Tiếp tục\n• Nhấp phải: Dừng / Thống kê";
    }

    private void TrackTaskbarAnchorAndFullscreen()
    {
        if (!IsVisible && !_hiddenByFullscreen) return;

        bool fs = NativeInterop.IsFullscreenAppActive();
        if (fs != _hiddenByFullscreen)
        {
            _hiddenByFullscreen = fs;
            Visibility = fs ? Visibility.Hidden : Visibility.Visible;
            if (!fs) RepositionOnTaskbar(force: true);
            return;
        }

        if (!_hiddenByFullscreen)
            RepositionOnTaskbar(force: false);
    }

    public void RepositionOnTaskbar(bool force)
    {
        if (_hwnd == IntPtr.Zero || _hiddenByFullscreen) return;
        if (!NativeInterop.TryGetTaskbarAndTrayRects(out var tb, out var tray))
            return;

        if (!force &&
            tray.Left == _lastTrayRect.Left &&
            tray.Top == _lastTrayRect.Top &&
            tray.Bottom == _lastTrayRect.Bottom)
        {
            return;
        }
        _lastTrayRect = tray;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        int pillPhysW = Math.Max(72, (int)Math.Round(FixedWidthDip * sx));
        int pillPhysH = Math.Max(28, (int)Math.Round(FixedHeightDip * sy));
        int gapPhys = (int)Math.Round(6 * sx);

        _lockedPhysW = pillPhysW;
        _lockedPhysH = pillPhysH;

        // Anchor immediately to the LEFT of TrayNotifyWnd (which includes the "^" Show hidden icons arrow)
        int targetX = Math.Max(tb.Left + 8, tray.Left - pillPhysW - gapPhys);
        int targetY = tb.Top + Math.Max(0, ((tb.Bottom - tb.Top) - pillPhysH) / 2);

        NativeInterop.SetWindowPos(
            _hwnd,
            NativeInterop.HWND_TOPMOST,
            targetX,
            targetY,
            pillPhysW,
            pillPhysH,
            NativeInterop.SWP_NOACTIVATE);
    }

    private void Pill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _pomodoro.ToggleStartPause();
    }

    private void Pill_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu")
        };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action action)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(MakeItem(
            _pomodoro.IsRunning ? "⏸ Tạm dừng phiên" : $"▶ Tập trung ({_state.PomodoroFocusMinutes}p)",
            () => _pomodoro.ToggleStartPause()));

        if (_pomodoro.IsActive)
            menu.Items.Add(MakeItem("⏹ Dừng & Lưu phút tập trung", () => _pomodoro.StopAndReset(recordEarlyFocus: true)));

        menu.Items.Add(MakeItem($"☕ Nghỉ ngắn ({_state.PomodoroBreakMinutes}p)", () => _pomodoro.StartBreak()));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("📊 Thống kê Tập trung & Mục tiêu ngày", _onOpenStats));
        menu.Items.Add(MakeItem("🎛️ Bảng quản lý Widget (Hub)", _onOpenHub));
        menu.IsOpen = true;
    }

    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        PillBorder.Opacity = 1.0;
        PillRimBrush.GradientStops[0].Color = WpfColor.FromArgb(0xEE, 0xFF, 0xFF, 0xFF);
    }

    private void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        PillBorder.Opacity = 0.94;
        PillRimBrush.GradientStops[0].Color = WpfColor.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
    }

    public void StartTimer()
    {
        if (!_anchorTimer.IsEnabled)
            _anchorTimer.Start();
    }

    public void StopTimer() => _anchorTimer.Stop();
}
