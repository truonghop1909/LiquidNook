using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

public partial class AnalogClockWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onStateChanged;
    private readonly Action _onOpenHub;
    private readonly Action? _onOpenFocusStats;
    private readonly PomodoroService? _pomodoro;
    private readonly DispatcherTimer _sweepTimer;

    private readonly List<Shape> _tickShapes = [];
    private readonly List<TextBlock> _numeralLabels = [];

    // Pre-frozen phase brushes so 1Hz Pomodoro updates allocate zero Brush objects
    private static readonly SolidColorBrush PomoFocusDotBrush = FreezeSolid(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush PomoBreakDotBrush = FreezeSolid(WpfColor.FromRgb(0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush PomoPausedDotBrush = FreezeSolid(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush PomoFocusBorderBrush = FreezeSolid(WpfColor.FromArgb(0x99, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush PomoBreakBorderBrush = FreezeSolid(WpfColor.FromArgb(0x99, 0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush PomoPausedBorderBrush = FreezeSolid(WpfColor.FromArgb(0x99, 0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush PomoFocusGlowBrush = FreezeSolid(WpfColor.FromArgb(0x52, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush PomoBreakGlowBrush = FreezeSolid(WpfColor.FromArgb(0x52, 0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush PomoPausedGlowBrush = FreezeSolid(WpfColor.FromArgb(0x52, 0xFB, 0xBF, 0x24));

    private static SolidColorBrush FreezeSolid(WpfColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;
    private int _lastDateDay = -1;

    internal AnalogClockWindow(
        WidgetState state,
        Action onStateChanged,
        Action onOpenHub,
        PomodoroService? pomodoro = null,
        Action? onOpenFocusStats = null)
    {
        InitializeComponent();
        _state = state;
        _onStateChanged = onStateChanged;
        _onOpenHub = onOpenHub;
        _pomodoro = pomodoro;
        _onOpenFocusStats = onOpenFocusStats;

        BuildDialIndices();
        ApplyBounds();

        // 1 Hz update rate for Round Clock hands (4x lower wakeups than 250ms sweep)
        _sweepTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _sweepTimer.Tick += (_, _) => UpdateHands();

        if (_pomodoro is not null)
        {
            _pomodoro.StateChanged += OnPomodoroStateChanged;
        }
        Closed += (_, _) =>
        {
            _sweepTimer.Stop();
            if (_pomodoro is not null)
                _pomodoro.StateChanged -= OnPomodoroStateChanged;
        };

        SourceInitialized += AnalogClockWindow_SourceInitialized;
        LocationChanged += (_, _) => SaveBounds();
        SizeChanged += (_, _) => SaveBounds();
        Deactivated += (_, _) =>
        {
            if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                NativeInterop.SendToDesktopBottom(_hwnd);
        };
    }

    private void AnalogClockWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        RefreshAppearance();
        UpdateHands();
        _sweepTimer.Start();
        _isInitializing = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_WINDOWPOSCHANGING && _state.PinMode == PinMode.Desktop)
        {
            NativeInterop.EnforceDesktopBottomInWindowPosChanging(lParam);
        }
        return IntPtr.Zero;
    }

    private void BuildDialIndices()
    {
        const double cx = 160.0, cy = 160.0;
        var shadowBrush = new SolidColorBrush(WpfColor.FromArgb(0x40, 0x00, 0x00, 0x00));
        shadowBrush.Freeze();

        // Subtle glowing ticks cleanly inset inside the thick 9.5px bevel wall (radius 123..131)
        for (int i = 0; i < 60; i++)
        {
            bool isHour = (i % 5) == 0;
            bool isQuarter = (i % 15) == 0;
            double angleRad = (i * 6.0 - 90.0) * Math.PI / 180.0;

            double rOuter = 131.5;
            double rInner = isQuarter ? 122.5 : (isHour ? 124.8 : 128.3);
            double x1 = cx + rInner * Math.Cos(angleRad);
            double y1 = cy + rInner * Math.Sin(angleRad);
            double x2 = cx + rOuter * Math.Cos(angleRad);
            double y2 = cy + rOuter * Math.Sin(angleRad);
            double thickness = isQuarter ? 2.0 : (isHour ? 1.45 : 0.7);
            double opacity = isHour ? 0.94 : 0.26;

            if (isHour)
            {
                var shadowLine = new Line
                {
                    X1 = x1 + 0.6,
                    Y1 = y1 + 0.9,
                    X2 = x2 + 0.6,
                    Y2 = y2 + 0.9,
                    Stroke = shadowBrush,
                    StrokeThickness = thickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                };
                IndicesShadowCanvas.Children.Add(shadowLine);
            }

            var line = new Line
            {
                X1 = x1,
                Y1 = y1,
                X2 = x2,
                Y2 = y2,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = opacity
            };
            _tickShapes.Add(line);
            IndicesCanvas.Children.Add(line);
        }

        // Clean Segoe UI Variable numerals at radius 104
        var font = new FontFamily("Segoe UI Variable Display, Segoe UI");
        for (int h = 1; h <= 12; h++)
        {
            double angleRad = (h * 30.0 - 90.0) * Math.PI / 180.0;
            const double rNum = 104.0;
            double nx = cx + rNum * Math.Cos(angleRad);
            double ny = cy + rNum * Math.Sin(angleRad);
            string label = h.ToString(CultureInfo.InvariantCulture);

            var tbShadow = new TextBlock
            {
                Text = label,
                FontFamily = font,
                FontSize = 17.0,
                FontWeight = FontWeights.Medium,
                Foreground = shadowBrush,
                TextAlignment = TextAlignment.Center,
                Width = 32
            };

            var tb = new TextBlock
            {
                Text = label,
                FontFamily = font,
                FontSize = 17.0,
                FontWeight = FontWeights.Medium,
                TextAlignment = TextAlignment.Center,
                Width = 32
            };

            tb.Measure(new Size(40, 40));
            double th = tb.DesiredSize.Height > 0 ? tb.DesiredSize.Height : 22;

            Canvas.SetLeft(tbShadow, nx - 16.0 + 0.65);
            Canvas.SetTop(tbShadow, ny - th / 2.0 + 0.85);
            IndicesShadowCanvas.Children.Add(tbShadow);

            Canvas.SetLeft(tb, nx - 16.0);
            Canvas.SetTop(tb, ny - th / 2.0);
            _numeralLabels.Add(tb);
            IndicesCanvas.Children.Add(tb);
        }
    }

    public void ApplyBounds()
    {
        _isApplyingBounds = true;
        try
        {
            var topology = DisplayProfileService.DetectTopology();
            var b = _state.AnalogClockBounds;
            DisplayProfileService.ClampBounds(b, topology, MinWidth, MinHeight, shadowPad: 4.0, edgeMargin: DisplayProfileService.SafeEdgeMargin, keepSquare: true);
            Width = b.Width;
            Height = b.Height;
            Left = b.Left;
            Top = b.Top;
        }
        finally
        {
            _isApplyingBounds = false;
        }

        if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
            NativeInterop.SendToDesktopBottom(_hwnd);
    }

    private void SaveBounds()
    {
        if (_isInitializing || _isApplyingBounds) return;
        _state.AnalogClockBounds.Left = Left;
        _state.AnalogClockBounds.Top = Top;
        _state.AnalogClockBounds.Width = Width;
        _state.AnalogClockBounds.Height = Height;
        _onStateChanged();
    }

    public void RefreshAppearance()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);

        if (_hwnd != IntPtr.Zero)
        {
            NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
        }

        switch (_state.Theme)
        {
            case GlassTheme.MidnightGlass:
                LensRadialBrush.GradientStops[0].Color = WpfColor.FromArgb(0x64, 0x0B, 0x10, 0x1D);
                LensRadialBrush.GradientStops[1].Color = WpfColor.FromArgb(0x74, 0x0F, 0x17, 0x2A);
                LensRadialBrush.GradientStops[2].Color = WpfColor.FromArgb(0x52, 0x38, 0xBD, 0xF8);
                LensRadialBrush.GradientStops[3].Color = WpfColor.FromArgb(0x64, 0xBA, 0xE6, 0xFD);
                LensRadialBrush.GradientStops[4].Color = WpfColor.FromArgb(0x8A, 0xFF, 0xFF, 0xFF);
                break;
            case GlassTheme.WarmChampagne:
                LensRadialBrush.GradientStops[0].Color = WpfColor.FromArgb(0x78, 0xFF, 0xFE, 0xFA);
                LensRadialBrush.GradientStops[1].Color = WpfColor.FromArgb(0x8E, 0xF7, 0xF0, 0xE2);
                LensRadialBrush.GradientStops[2].Color = WpfColor.FromArgb(0xA6, 0xFF, 0xFA, 0xEE);
                LensRadialBrush.GradientStops[3].Color = WpfColor.FromArgb(0xC4, 0xFF, 0xFF, 0xFF);
                LensRadialBrush.GradientStops[4].Color = WpfColor.FromArgb(0xE2, 0xFF, 0xFF, 0xFF);
                break;
            case GlassTheme.ClearFrost:
                LensRadialBrush.GradientStops[0].Color = WpfColor.FromArgb(0x5C, 0xFF, 0xFF, 0xFF);
                LensRadialBrush.GradientStops[1].Color = WpfColor.FromArgb(0x72, 0xF1, 0xF5, 0xF9);
                LensRadialBrush.GradientStops[2].Color = WpfColor.FromArgb(0x90, 0xFF, 0xFF, 0xFF);
                LensRadialBrush.GradientStops[3].Color = WpfColor.FromArgb(0xB8, 0xFF, 0xFF, 0xFF);
                LensRadialBrush.GradientStops[4].Color = WpfColor.FromArgb(0xDC, 0xFF, 0xFF, 0xFF);
                break;
            case GlassTheme.OceanMist:
                LensRadialBrush.GradientStops[0].Color = WpfColor.FromArgb(0x2A, 0x0C, 0x4A, 0x6E);
                LensRadialBrush.GradientStops[1].Color = WpfColor.FromArgb(0x36, 0x02, 0x84, 0xC7);
                LensRadialBrush.GradientStops[2].Color = WpfColor.FromArgb(0x46, 0x38, 0xBD, 0xF8);
                LensRadialBrush.GradientStops[3].Color = WpfColor.FromArgb(0x64, 0xBA, 0xE6, 0xFD);
                LensRadialBrush.GradientStops[4].Color = WpfColor.FromArgb(0x92, 0xF0, 0xF9, 0xFF);
                break;
            default: // Volumetric LiquidClear
                LensRadialBrush.GradientStops[0].Color = WpfColor.FromArgb(0x14, 0x0A, 0x12, 0x22);
                LensRadialBrush.GradientStops[1].Color = WpfColor.FromArgb(0x1C, 0x0E, 0x1A, 0x2F);
                LensRadialBrush.GradientStops[2].Color = WpfColor.FromArgb(0x30, 0x38, 0xBD, 0xF8);
                LensRadialBrush.GradientStops[3].Color = WpfColor.FromArgb(0x58, 0xE0, 0xF2, 0xFE);
                LensRadialBrush.GradientStops[4].Color = WpfColor.FromArgb(0x8E, 0xFF, 0xFF, 0xFF);
                break;
        }

        OuterBezelBrush.GradientStops[0].Color = p.RimStart;
        OuterBezelBrush.GradientStops[3].Color = p.RimEnd;

        var fgBrush = new SolidColorBrush(p.TitleColor);
        fgBrush.Freeze();

        foreach (var tick in _tickShapes) tick.Stroke = fgBrush;
        foreach (var num in _numeralLabels) num.Foreground = fgBrush;

        DateStampText.Foreground = fgBrush;
        DatePillBorder.Background = new SolidColorBrush(p.PillBg);
        DatePillBorder.BorderBrush = new SolidColorBrush(p.PillBorder);
        IndicesShadowCanvas.Visibility = p.IsDarkText ? Visibility.Collapsed : Visibility.Visible;

        HourHand.Fill = p.IsDarkText
            ? new SolidColorBrush(WpfColor.FromArgb(0xD8, 0x1E, 0x29, 0x3B))
            : new SolidColorBrush(WpfColor.FromArgb(0xBC, 0xFF, 0xFF, 0xFF));
        MinuteHand.Fill = p.IsDarkText
            ? new SolidColorBrush(WpfColor.FromArgb(0xE6, 0x0F, 0x17, 0x2A))
            : new SolidColorBrush(WpfColor.FromArgb(0xCA, 0xFF, 0xFF, 0xFF));

        ResizeThumb.Visibility = _state.AllowMove ? Visibility.Visible : Visibility.Collapsed;

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero && _state.PinMode == PinMode.Desktop)
        {
            NativeInterop.SendToDesktopBottom(_hwnd);
        }

        UpdateHands();
        UpdatePomodoroVisuals();
    }

    private void OnPomodoroStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdatePomodoroVisuals);
            return;
        }
        UpdatePomodoroVisuals();
    }

    public void UpdatePomodoroVisuals()
    {
        if (_pomodoro is null) return;

        bool active = _pomodoro.IsActive;
        bool showRing = active && _state.PomodoroProgressStyle is PomodoroProgressStyle.ClockRing or PomodoroProgressStyle.Both;

        PomoPlayPauseIcon.Text = _pomodoro.IsRunning ? "⏸" : "▶";
        PomoResetBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (!active)
        {
            PomodoroCountdownPill.Visibility = Visibility.Collapsed;
            PomodoroRingPath.Visibility = Visibility.Collapsed;
            PomodoroRingGlowPath.Visibility = Visibility.Collapsed;
            return;
        }

        // Countdown pill right beneath date on clock face
        PomodoroCountdownPill.Visibility = Visibility.Visible;
        PomodoroCountdownText.Text = _pomodoro.FormatRemaining();

        bool isBreak = _pomodoro.IsBreakPhase;
        bool isPaused = !_pomodoro.IsRunning;

        WpfColor accent1 = isBreak
            ? WpfColor.FromRgb(0x34, 0xD3, 0x99)
            : (isPaused ? WpfColor.FromRgb(0xFB, 0xBF, 0x24) : WpfColor.FromRgb(0x38, 0xBD, 0xF8));
        WpfColor accent2 = isBreak
            ? WpfColor.FromRgb(0x2D, 0xD4, 0xBF)
            : (isPaused ? WpfColor.FromRgb(0xFB, 0x92, 0x3C) : WpfColor.FromRgb(0x81, 0x8C, 0xF8));

        PomodoroDot.Fill = isBreak ? PomoBreakDotBrush : (isPaused ? PomoPausedDotBrush : PomoFocusDotBrush);
        PomodoroCountdownPill.BorderBrush = isBreak ? PomoBreakBorderBrush : (isPaused ? PomoPausedBorderBrush : PomoFocusBorderBrush);

        if (!showRing)
        {
            PomodoroRingPath.Visibility = Visibility.Collapsed;
            PomodoroRingGlowPath.Visibility = Visibility.Collapsed;
            return;
        }

        // Remaining fraction sweeps smoothly clockwise around the outer bezel (12 o'clock origin)
        double remainingFraction = Math.Clamp(1.0 - _pomodoro.ProgressFraction, 0.005, 0.999);
        Geometry arc = BuildBezelArcGeometry(remainingFraction);

        PomodoroRingBrush.GradientStops[0].Color = accent1;
        PomodoroRingBrush.GradientStops[1].Color = accent2;
        PomodoroRingGlowPath.Stroke = isBreak ? PomoBreakGlowBrush : (isPaused ? PomoPausedGlowBrush : PomoFocusGlowBrush);

        PomodoroRingPath.Data = arc;
        PomodoroRingGlowPath.Data = arc;
        PomodoroRingPath.Visibility = Visibility.Visible;
        PomodoroRingGlowPath.Visibility = Visibility.Visible;
    }

    private static StreamGeometry BuildBezelArcGeometry(double fraction)
    {
        const double cx = 160.0, cy = 160.0, r = 144.5;
        double sweepDeg = Math.Clamp(fraction, 0.004, 0.999) * 360.0;
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + sweepDeg * Math.PI / 180.0;

        Point startPt = new(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        Point endPt = new(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(endPt, new Size(r, r), 0, sweepDeg > 180.0, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>
    /// Returns the clock center in physical screen pixels so Aquarium Mode can launch celebration bubbles from here.
    /// </summary>
    public Point? GetCenterScreenPixels()
    {
        try
        {
            if (!IsVisible || PresentationSource.FromVisual(this) is null) return null;
            return PointToScreen(new Point(ActualWidth * 0.5, ActualHeight * 0.5));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gentle 1-second micro-shake + pulse animation signaling Pomodoro completion without jarring the user.
    /// </summary>
    public void PlayFocusCompletedEffect()
    {
        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(900) };
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-5.5, KeyTime.FromPercent(0.14)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(5.5, KeyTime.FromPercent(0.28)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-4.0, KeyTime.FromPercent(0.44)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(3.5, KeyTime.FromPercent(0.60)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(-1.5, KeyTime.FromPercent(0.78)));
        shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        ClockShakeTranslate.BeginAnimation(TranslateTransform.XProperty, shake);

        var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(850) };
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.055, KeyTime.FromPercent(0.32), new CubicEase { EasingMode = EasingMode.EaseOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), new CubicEase { EasingMode = EasingMode.EaseInOut }));
        ClockPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        ClockPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    private void PomoPlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _pomodoro?.ToggleStartPause();
    }

    private void PomoResetBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _pomodoro?.StopAndReset(recordEarlyFocus: true);
    }

    private void PomoStatsBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onOpenFocusStats?.Invoke();
    }

    private void UpdateHands()
    {
        var now = DateTime.Now;
        double sec = now.Second + now.Millisecond / 1000.0;
        double min = now.Minute + sec / 60.0;
        double hr = (now.Hour % 12) + min / 60.0;

        double sAngle = sec * 6.0;
        double mAngle = min * 6.0;
        double hAngle = hr * 30.0;

        SecondRotate.Angle = sAngle;
        SecondShadowRotate.Angle = sAngle;
        MinuteRotate.Angle = mAngle;
        MinuteShadowRotate.Angle = mAngle;
        HourRotate.Angle = hAngle;
        HourShadowRotate.Angle = hAngle;

        if (now.Day != _lastDateDay)
        {
            _lastDateDay = now.Day;
            DateStampText.Text = now.ToString("ddd, MMM dd", CultureInfo.InvariantCulture).ToUpperInvariant();
        }
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu")
        };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action onClick, bool isChecked = false)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle, IsChecked = isChecked };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (_pomodoro is not null)
        {
            menu.Items.Add(MakeItem(
                _pomodoro.IsRunning ? "⏸ Tạm dừng Tập trung" : $"▶ Tập trung ({_state.PomodoroFocusMinutes}p)",
                () => _pomodoro.ToggleStartPause()));
            if (_pomodoro.IsActive)
                menu.Items.Add(MakeItem("⏹ Dừng & Lưu phút đã tập trung", () => _pomodoro.StopAndReset(recordEarlyFocus: true)));
            menu.Items.Add(MakeItem($"☕ Nghỉ ngắn ({_state.PomodoroBreakMinutes}p)", () => _pomodoro.StartBreak()));
            menu.Items.Add(MakeItem("📊 Thống kê Tập trung & Mục tiêu", () => _onOpenFocusStats?.Invoke()));
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        menu.Items.Add(MakeItem("🎛️ Bảng quản lý Widget (Hub)", _onOpenHub));
        menu.Items.Add(MakeItem("↺ Đặt lại bố cục mặc định", () => App.Instance?.RequestResetLayout()));
        menu.Items.Add(MakeItem("Cho phép di chuyển & chỉnh cỡ", () => { _state.AllowMove = !_state.AllowMove; _onStateChanged(); }, _state.AllowMove));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("Ẩn Đồng hồ Tròn", () => { _state.ShowAnalogClockWidget = false; _onStateChanged(); }));
        menu.IsOpen = true;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_pomodoro is not null)
            PomodoroHoverPill.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
        if (_state.AllowMove)
            ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(150)));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        PomodoroHoverPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
        ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)));
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void ResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_state.AllowMove) return;
        double delta = (e.HorizontalChange + e.VerticalChange) / 2.0;
        double newSize = Math.Clamp(Width + delta, MinWidth, 560);
        Width = newSize;
        Height = newSize;
    }

    public void StartTimer()
    {
        UpdateHands();
        _sweepTimer.Start();
    }

    public void StopTimer() => _sweepTimer.Stop();
}
