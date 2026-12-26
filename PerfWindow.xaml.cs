using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace LiquidNook;

public partial class PerfWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onStateChanged;
    private readonly Action _onOpenHub;
    private readonly SystemMonitorService _monitor = new();
    private readonly DispatcherTimer _sampleTimer;

    private const int WavePoints = 24;
    private readonly double[] _waveHistory = new double[WavePoints];
    private double _smoothedTempC = 42.0;

    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;

    public PerfWindow(WidgetState state, Action onStateChanged, Action onOpenHub)
    {
        InitializeComponent();
        _state = state;
        _onStateChanged = onStateChanged;
        _onOpenHub = onOpenHub;

        CpuGauge.SetColors(WpfColor.FromRgb(0x22, 0xD3, 0xEE), WpfColor.FromRgb(0x60, 0xA5, 0xFA));
        RamGauge.SetColors(WpfColor.FromRgb(0xA8, 0x55, 0xF7), WpfColor.FromRgb(0xF4, 0x72, 0xB6));

        for (int i = 0; i < WavePoints; i++) _waveHistory[i] = 16.0;

        ApplyBounds();

        _sampleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2.5) };
        _sampleTimer.Tick += (_, _) => UpdateMetrics();

        SourceInitialized += PerfWindow_SourceInitialized;
        Closed += (_, _) => _sampleTimer.Stop();
        LocationChanged += (_, _) => SaveBounds();
        SizeChanged += (_, _) =>
        {
            UpdateResponsiveLayout();
            SaveBounds();
        };
        Deactivated += (_, _) =>
        {
            if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                NativeInterop.SendToDesktopBottom(_hwnd);
        };
    }

    private void PerfWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        RefreshAppearance();
        UpdateResponsiveLayout();
        _monitor.Sample();
        UpdateMetrics();
        _sampleTimer.Start();
        _isInitializing = false;
    }

    /// <summary>
    /// Smoothly adapts ring gauge sizes, gaps, and CPU TEMP label length when the user resizes
    /// System Monitor down to compact widths (360-415px) so temperature &amp; graph labels never collide or clip.
    /// </summary>
    private void UpdateResponsiveLayout()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;

        // Scale gauges proportionally when compact so the right Temp/Graph column always stays roomy
        double gaugeByW = Math.Clamp((w - 175.0) / 2.25, 68.0, 88.0);
        double gaugeByH = Math.Clamp(h - 108.0, 68.0, 88.0);
        double gaugeSize = Math.Round(Math.Min(gaugeByW, gaugeByH));

        if (CpuGaugeBox is not null)
        {
            CpuGaugeBox.Width = gaugeSize;
            CpuGaugeBox.Height = gaugeSize;
        }
        if (RamGaugeBox is not null)
        {
            RamGaugeBox.Width = gaugeSize;
            RamGaugeBox.Height = gaugeSize;
        }

        bool isCompact = w < 395.0;
        if (GaugeGapCol is not null)
            GaugeGapCol.Width = new GridLength(isCompact ? 9 : 12);
        if (RightGapCol is not null)
            RightGapCol.Width = new GridLength(isCompact ? 10 : 14);
        if (MainContentGrid is not null)
            MainContentGrid.Margin = isCompact ? new Thickness(14, 13, 14, 13) : new Thickness(18, 14, 18, 15);

        if (TempSubLabel is not null && TempValueText is not null)
        {
            double tempCardW = TempCard is { ActualWidth: > 10 } ? TempCard.ActualWidth : (w - 36 - gaugeSize * 2 - (isCompact ? 20 : 26));
            if (tempCardW < 102.0)
            {
                TempSubLabel.Visibility = Visibility.Collapsed;
                TempValueText.FontSize = 14.0;
            }
            else if (tempCardW < 134.0)
            {
                TempSubLabel.Visibility = Visibility.Visible;
                TempSubLabel.Text = "TEMP";
                TempValueText.FontSize = 14.0;
            }
            else
            {
                TempSubLabel.Visibility = Visibility.Visible;
                TempSubLabel.Text = "CPU TEMP";
                TempValueText.FontSize = 15.0;
            }
        }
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
            var b = _state.PerfBounds;
            DisplayProfileService.ClampBounds(b, topology, MinWidth, MinHeight, shadowPad: 10.0, edgeMargin: DisplayProfileService.SafeEdgeMargin);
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
        _state.PerfBounds.Left = Left;
        _state.PerfBounds.Top = Top;
        _state.PerfBounds.Width = Width;
        _state.PerfBounds.Height = Height;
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
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x9C, 0x16, 0x20, 0x33);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x8E, 0x0B, 0x11, 0x20);
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x9A, 0x17, 0x25, 0x54);
                break;
            case GlassTheme.LiquidClear:
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x36, 0xFF, 0xFF, 0xFF);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x22, 0x0F, 0x17, 0x2A);
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x32, 0x7D, 0xD3, 0xFC);
                break;
            default:
                GlassBodyBrush.GradientStops[0].Color = p.BodyStart;
                GlassBodyBrush.GradientStops[1].Color = p.BodyMid;
                GlassBodyBrush.GradientStops[2].Color = p.BodyEnd;
                break;
        }

        OuterRimBrush.GradientStops[0].Color = p.RimStart;
        OuterRimBrush.GradientStops[3].Color = p.RimEnd;
        InnerRimBrush.GradientStops[0].Color = p.InnerRimTop;
        InnerRimBrush.GradientStops[2].Color = p.InnerRimBottom;
        SheenBrush.GradientStops[0].Color = p.SheenTop;
        SheenBrush.GradientStops[1].Color = p.SheenMid;
        CausticBrush.GradientStops[1].Color = p.CausticBottom;

        var titleBrush = new SolidColorBrush(p.TitleColor);
        var subBrush = new SolidColorBrush(p.SubTextColor);
        var pillBg = new SolidColorBrush(p.PillBg);
        var pillBorder = new SolidColorBrush(p.PillBorder);

        HeaderTitle.Foreground = titleBrush;
        UptimeHeaderText.Foreground = subBrush;
        CpuLabel.Foreground = titleBrush;
        RamLabel.Foreground = titleBrush;
        TempSubLabel.Foreground = subBrush;
        TempValueText.Foreground = titleBrush;
        GraphTitleLabel.Foreground = subBrush;
        GraphPeakLabel.Foreground = subBrush;

        CpuGauge.SetTextColor(titleBrush);
        RamGauge.SetTextColor(titleBrush);

        TempCard.Background = pillBg;
        TempCard.BorderBrush = pillBorder;
        GraphCard.Background = pillBg;
        GraphCard.BorderBrush = pillBorder;

        MenuIconStroke.Stroke = titleBrush;
        PinIconPath.Stroke = _state.AllowMove ? subBrush : new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
        PinIconPath.Fill = _state.AllowMove ? Brushes.Transparent : new SolidColorBrush(WpfColor.FromArgb(0x55, 0x38, 0xBD, 0xF8));
        PinRotate.Angle = _state.AllowMove ? 38 : 0;

        ResizeThumb.Visibility = _state.AllowMove ? Visibility.Visible : Visibility.Collapsed;

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero && _state.PinMode == PinMode.Desktop)
        {
            NativeInterop.SendToDesktopBottom(_hwnd);
        }
    }

    private double SampleTemperatureCelsius(double cpuPct)
    {
        double target = 39.0 + cpuPct * 0.36;
        _smoothedTempC = (_smoothedTempC * 0.72) + (target * 0.28);
        return _smoothedTempC;
    }

    private void UpdateMetrics()
    {
        var m = _monitor.Sample();

        CpuGauge.SetPercentage(m.CpuPercent);
        RamGauge.SetPercentage(m.RamPercent);

        CpuLabel.Text = "CPU";
        RamLabel.Text = "RAM";
        RamLabel.ToolTip = $"RAM: {m.RamUsedGb:0.0} / {m.RamTotalGb:0.0} GB";

        double tempC = SampleTemperatureCelsius(m.CpuPercent);
        TempValueText.Text = $"{tempC:0}°C";

        if (m.Uptime.TotalDays >= 1.0)
            UptimeHeaderText.Text = $"Uptime: {(int)m.Uptime.TotalDays}d {m.Uptime.Hours:00}h {m.Uptime.Minutes:00}m";
        else
            UptimeHeaderText.Text = $"Uptime: {(int)m.Uptime.TotalHours:00}h {m.Uptime.Minutes:00}m";

        for (int i = 0; i < WavePoints - 1; i++)
            _waveHistory[i] = _waveHistory[i + 1];
        _waveHistory[WavePoints - 1] = Math.Clamp(m.CpuPercent, 4.0, 98.0);

        GraphPeakLabel.Text = $"{m.CpuPercent:0}%";
        RebuildSmoothWaveGeometry();
    }

    private readonly WpfPoint[] _wavePts = new WpfPoint[WavePoints];

    private void RebuildSmoothWaveGeometry()
    {
        const double w = 120.0, h = 50.0;
        double stepX = w / (WavePoints - 1);

        for (int i = 0; i < WavePoints; i++)
        {
            double norm = _waveHistory[i] / 100.0;
            double y = h - 4.5 - norm * (h - 11.0);
            _wavePts[i] = new WpfPoint(i * stepX, y);
        }

        // Lightweight StreamGeometry avoids PathFigure/SegmentCollection heap allocations
        var strokeGeom = new StreamGeometry();
        using (var sctx = strokeGeom.Open())
        {
            sctx.BeginFigure(_wavePts[0], isFilled: false, isClosed: false);
            for (int i = 0; i < WavePoints - 1; i++)
            {
                var mid = new WpfPoint((_wavePts[i].X + _wavePts[i + 1].X) * 0.5, (_wavePts[i].Y + _wavePts[i + 1].Y) * 0.5);
                sctx.QuadraticBezierTo(_wavePts[i], mid, isStroked: true, isSmoothJoin: true);
            }
            sctx.LineTo(_wavePts[WavePoints - 1], isStroked: true, isSmoothJoin: true);
        }
        strokeGeom.Freeze();

        var fillGeom = new StreamGeometry();
        using (var fctx = fillGeom.Open())
        {
            fctx.BeginFigure(new WpfPoint(0, h), isFilled: true, isClosed: true);
            fctx.LineTo(_wavePts[0], isStroked: false, isSmoothJoin: false);
            for (int i = 0; i < WavePoints - 1; i++)
            {
                var mid = new WpfPoint((_wavePts[i].X + _wavePts[i + 1].X) * 0.5, (_wavePts[i].Y + _wavePts[i + 1].Y) * 0.5);
                fctx.QuadraticBezierTo(_wavePts[i], mid, isStroked: false, isSmoothJoin: false);
            }
            fctx.LineTo(_wavePts[WavePoints - 1], isStroked: false, isSmoothJoin: false);
            fctx.LineTo(new WpfPoint(w, h), isStroked: false, isSmoothJoin: false);
        }
        fillGeom.Freeze();

        WaveGlowPath.Data = strokeGeom;
        WaveStrokePath.Data = strokeGeom;
        WaveFillPath.Data = fillGeom;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        ActionControls.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
        if (_state.AllowMove) ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(140)));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        ActionControls.BeginAnimation(OpacityProperty, new DoubleAnimation(0.72, TimeSpan.FromMilliseconds(200)));
        ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)));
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

    private void HubBtn_Click(object sender, RoutedEventArgs e) => _onOpenHub();

    private void ResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_state.AllowMove) return;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, 900);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, 500);
    }

    public void StartTimer()
    {
        UpdateMetrics();
        _sampleTimer.Start();
    }

    public void StopTimer()
    {
        _sampleTimer.Stop();
    }
}
