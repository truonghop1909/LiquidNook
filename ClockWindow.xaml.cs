using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace LiquidNook;

public partial class ClockWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onStateChanged;
    private readonly Action _onOpenHub;
    private readonly DispatcherTimer _clockTimer;

    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");
    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;
    private int _lastMinute = -1;
    private int _lastDay = -1;
    private string _lastUserName = string.Empty;
    private bool _lastUse24H;

    public ClockWindow(WidgetState state, Action onStateChanged, Action onOpenHub)
    {
        InitializeComponent();
        _state = state;
        _onStateChanged = onStateChanged;
        _onOpenHub = onOpenHub;

        ApplyBounds();

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        SourceInitialized += ClockWindow_SourceInitialized;
        Closed += (_, _) => _clockTimer.Stop();
        LocationChanged += (_, _) => SaveBounds();
        SizeChanged += (_, _) => SaveBounds();
        Deactivated += (_, _) =>
        {
            if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                NativeInterop.SendToDesktopBottom(_hwnd);
        };
    }

    private void ClockWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        RefreshAppearance();
        UpdateClock();
        _clockTimer.Start();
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

    public void ApplyBounds()
    {
        _isApplyingBounds = true;
        try
        {
            var topology = DisplayProfileService.DetectTopology();
            var b = _state.ClockBounds;
            DisplayProfileService.ClampBounds(b, topology, MinWidth, MinHeight, shadowPad: 6.0, edgeMargin: DisplayProfileService.SafeEdgeMargin);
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
        _state.ClockBounds.Left = Left;
        _state.ClockBounds.Top = Top;
        _state.ClockBounds.Width = Width;
        _state.ClockBounds.Height = Height;
        _onStateChanged();
    }

    public void RefreshAppearance()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);

        GlassBodyBrush.GradientStops[0].Color = p.BodyStart;
        GlassBodyBrush.GradientStops[1].Color = p.BodyMid;
        GlassBodyBrush.GradientStops[2].Color = p.BodyEnd;

        OuterRimBrush.GradientStops[0].Color = p.RimStart;
        OuterRimBrush.GradientStops[1].Color = p.RimMid1;
        OuterRimBrush.GradientStops[2].Color = p.RimMid2;
        OuterRimBrush.GradientStops[3].Color = p.RimEnd;

        InnerRimBrush.GradientStops[0].Color = p.InnerRimTop;
        InnerRimBrush.GradientStops[2].Color = p.InnerRimBottom;
        SheenBrush.GradientStops[0].Color = p.SheenTop;
        SheenBrush.GradientStops[1].Color = p.SheenMid;
        CausticBrush.GradientStops[1].Color = p.CausticBottom;

        CapsuleBorderBrush.GradientStops[0].Color = p.RimStart;
        CapsuleBorderBrush.GradientStops[1].Color = p.RimMid1;
        CapsuleBorderBrush.GradientStops[2].Color = p.RimMid2;
        CapsuleBorderBrush.GradientStops[3].Color = p.RimEnd;

        GreetingLine1.Foreground = new SolidColorBrush(p.SubTextColor);
        GreetingLine2.Foreground = new SolidColorBrush(p.TitleColor);
        DateText.Foreground = new SolidColorBrush(p.TextColor);

        var pillBg = new SolidColorBrush(p.PillBg);
        var pillBorder = new SolidColorBrush(p.PillBorder);
        var btnBg = new SolidColorBrush(p.ButtonBg);
        var btnBorder = new SolidColorBrush(p.ButtonBorder);
        var btnFg = new SolidColorBrush(p.ButtonFg);

        DatePill.Background = pillBg;
        DatePill.BorderBrush = pillBorder;
        FormatPillBtn.Background = pillBg;
        FormatPillBtn.BorderBrush = pillBorder;
        FormatPillBtn.Foreground = new SolidColorBrush(p.TextColor);

        LockMoveBtn.Background = btnBg;
        LockMoveBtn.BorderBrush = btnBorder;
        LockMoveBtn.Foreground = btnFg;
        HubBtn.Background = btnBg;
        HubBtn.BorderBrush = btnBorder;
        HubBtn.Foreground = btnFg;

        DigitH1.SetPalette(p.IsDarkText);
        DigitH2.SetPalette(p.IsDarkText);
        DigitM1.SetPalette(p.IsDarkText);
        DigitM2.SetPalette(p.IsDarkText);

        var colonBrush = new SolidColorBrush(p.TitleColor);
        ColonTop.Fill = colonBrush;
        ColonBot.Fill = colonBrush;

        LockIconText.Text = _state.AllowMove ? "✥" : "🔒";
        ResizeThumb.Visibility = _state.AllowMove ? Visibility.Visible : Visibility.Collapsed;

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero)
        {
            NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
            if (_state.PinMode == PinMode.Desktop)
                NativeInterop.SendToDesktopBottom(_hwnd);
        }

        UpdateClock();
    }

    public void UpdateClock()
    {
        var now = DateTime.Now;

        // Soft pulsing colon (1 Hz)
        ColonPanel.Opacity = (now.Second % 2 == 0) ? 0.95 : 0.35;

        // Only update digits, greeting, and date strings when minute/day/settings actually change
        bool settingsChanged = _lastUserName != _state.UserName || _lastUse24H != _state.Use24HourClock;
        if (now.Minute == _lastMinute && now.Day == _lastDay && !settingsChanged)
            return;

        _lastMinute = now.Minute;
        _lastUserName = _state.UserName;
        _lastUse24H = _state.Use24HourClock;

        int hour = _state.Use24HourClock ? now.Hour : (now.Hour % 12 == 0 ? 12 : now.Hour % 12);

        DigitH1.Value = (!_state.Use24HourClock && hour < 10) ? -1 : hour / 10;
        DigitH2.Value = hour % 10;
        DigitM1.Value = now.Minute / 10;
        DigitM2.Value = now.Minute % 10;

        string name = string.IsNullOrWhiteSpace(_state.UserName) ? "" : $" {_state.UserName.Trim()}";
        (string g1, string g2) = now.Hour switch
        {
            >= 5 and < 12 => ($"Morning{name},", "Rise and shine!"),
            >= 12 and < 18 => ($"Afternoon{name},", "Stay focused!"),
            >= 18 and < 22 => ($"Evening{name},", "Wind down nicely."),
            _ => ($"Night{name},", "Rest well!")
        };
        GreetingLine1.Text = g1;
        GreetingLine2.Text = g2;

        if (now.Day != _lastDay)
        {
            _lastDay = now.Day;
            string dayName = ViCulture.DateTimeFormat.GetDayName(now.DayOfWeek);
            if (dayName.Length > 0) dayName = char.ToUpper(dayName[0], ViCulture) + dayName[1..];
            DateText.Text = $"{dayName}, {now:dd/MM}";
        }

        FormatText.Text = _state.Use24HourClock ? "24H" : (now.Hour >= 12 ? "PM" : "AM");
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void LockMoveBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.AllowMove = !_state.AllowMove;
        _onStateChanged();
    }

    private void ResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_state.AllowMove) return;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, 900);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, 600);
    }

    private void FormatPillBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.Use24HourClock = !_state.Use24HourClock;
        UpdateClock();
        _onStateChanged();
    }

    private void HubBtn_Click(object sender, RoutedEventArgs e) => _onOpenHub();

    public void StartTimer()
    {
        _lastMinute = -1;
        UpdateClock();
        _clockTimer.Start();
    }

    public void StopTimer() => _clockTimer.Stop();
}
