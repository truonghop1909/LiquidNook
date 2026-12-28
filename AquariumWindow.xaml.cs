using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LiquidNook.Modules.Neon;

namespace LiquidNook;

public partial class AquariumWindow : Window
{
    private readonly WidgetState _state;
    private readonly DispatcherTimer _powerAndFullscreenTimer;
    private readonly DispatcherTimer _feedPollTimer;
    private IntPtr _hwnd;
    private PhysRect _overlayPhys;
    private bool _isFullscreenPaused;
    private bool _isSessionLocked;
    private int _powerCheckTicks;

    // Feeding Mode: global left-mouse hold tracking (exact 5s wall-clock hold -> drop food directly, no countdown ring)
    private const long FeedHoldMs = 5000;
    private const long FeedRepeatIntervalMs = 1500;
    private const int FeedMaxMovePixelsSq = 20 * 20;

    private bool _isHoldingLeft;
    private NativeInterop.POINT _holdAnchorScreenPt;
    private long _holdStartTicks;
    private long _lastFeedTicks;
    private bool _hasTriggeredFeed;

    public AquariumWindow(WidgetState state)
    {
        _state = state;
        InitializeComponent();

        _powerAndFullscreenTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1800)
        };
        _powerAndFullscreenTimer.Tick += (_, _) => CheckEnvironmentAutoThrottle();

        _feedPollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _feedPollTimer.Tick += (_, _) => PollMouseHoldForFeeding();

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            if (_hwnd != IntPtr.Zero)
                NativeInterop.EnableClickThrough(_hwnd);
            RefreshBounds();
            RefreshSettings();
            StartAquarium();
        };
        Closed += (_, _) => StopAquarium();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeInterop.EnableClickThrough(_hwnd);

        if (HwndSource.FromHwnd(_hwnd) is { } source)
        {
            source.AddHook(WndProc);
        }

        ApplyLayerMode();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_NCHITTEST)
        {
            // Double-layer click-through guarantee alongside WS_EX_TRANSPARENT | WS_EX_LAYERED
            handled = true;
            return NativeInterop.HTTRANSPARENT;
        }
        if (msg == NativeInterop.WM_MOUSEACTIVATE)
        {
            handled = true;
            return NativeInterop.MA_NOACTIVATE;
        }
        if (msg == NativeInterop.WM_WINDOWPOSCHANGING && _state.AquariumLayer == AquariumLayerMode.Background)
        {
            var pos = Marshal.PtrToStructure<NativeInterop.WINDOWPOS>(lParam);
            if ((pos.flags & NativeInterop.SWP_NOZORDER) == 0)
            {
                pos.hwndInsertAfter = NativeInterop.HWND_BOTTOM;
                pos.flags |= NativeInterop.SWP_NOACTIVATE;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // Immediately re-project all monitor & seabed coordinates using the window's new actual DPI
        Dispatcher.BeginInvoke(RefreshBounds, DispatcherPriority.Loaded);
    }

    public void RefreshBounds()
    {
        var topology = DisplayProfileService.DetectTopology();
        var (overlayPhys, monPhysRects, workPhysRects) = DisplayProfileService.ComputeAquariumPhysicalBounds(topology);
        _overlayPhys = overlayPhys;

        if (_hwnd != IntPtr.Zero)
        {
            // Position window in EXACT physical virtual-screen pixels under Per-Monitor V2 DPI scope
            // so mixed-DPI monitors (e.g. 125% secondary + 100% primary) align 1:1 edge-to-edge.
            IntPtr insertAfter = _state.AquariumLayer == AquariumLayerMode.AlwaysOnTop
                ? NativeInterop.HWND_TOPMOST
                : NativeInterop.HWND_BOTTOM;
            using (var dpiScope = PerMonitorDpiScope.Enter())
            {
                NativeInterop.SetWindowPos(
                    _hwnd,
                    insertAfter,
                    overlayPhys.Left,
                    overlayPhys.Top,
                    Math.Max(100, overlayPhys.Width),
                    Math.Max(100, overlayPhys.Height),
                    NativeInterop.SWP_NOACTIVATE);
            }
        }
        else
        {
            DpiScale preDpi = VisualTreeHelper.GetDpi(this);
            double sx = preDpi.DpiScaleX > 0 ? preDpi.DpiScaleX : 1.0;
            double sy = preDpi.DpiScaleY > 0 ? preDpi.DpiScaleY : 1.0;
            Left = overlayPhys.Left / sx;
            Top = overlayPhys.Top / sy;
            Width = Math.Max(100, overlayPhys.Width / sx);
            Height = Math.Max(100, overlayPhys.Height / sy);
        }

        // Convert every monitor's physical bounds & workArea into THIS window's ACTUAL live DPI space!
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var localMonitors = new List<Rect>(monPhysRects.Count);
        foreach (var r in monPhysRects)
        {
            localMonitors.Add(new Rect(
                (r.Left - overlayPhys.Left) / scaleX,
                (r.Top - overlayPhys.Top) / scaleY,
                r.Width / scaleX,
                r.Height / scaleY));
        }

        var localWorkAreas = new List<Rect>(workPhysRects.Count);
        foreach (var w in workPhysRects)
        {
            localWorkAreas.Add(new Rect(
                (w.Left - overlayPhys.Left) / scaleX,
                (w.Top - overlayPhys.Top) / scaleY,
                w.Width / scaleX,
                w.Height / scaleY));
        }

        FishCanvas.UpdateMonitorRegions(localMonitors, localWorkAreas);
        ApplyLayerMode();
    }

    public void RefreshSettings()
    {
        FishCanvas.Configure(
            _state.AquariumFishCount,
            _state.AquariumSpeed,
            _state.AquariumOpacity,
            _state.AquariumEnabledSpecies,
            _state.AquariumFpsMode,
            _state.AquariumWaterTint,
            _state.AquariumSeabed);

        ApplyLayerMode();

        if (!_state.AquariumSmartPauseFullscreen && _isFullscreenPaused)
        {
            _isFullscreenPaused = false;
            UpdateEffectivePauseState();
        }

        SyncFeedPollTimer();
    }

    private void ApplyLayerMode()
    {
        if (_state.AquariumLayer == AquariumLayerMode.AlwaysOnTop)
        {
            Topmost = true;
            if (_hwnd != IntPtr.Zero)
            {
                NativeInterop.EnableClickThrough(_hwnd);
                NativeInterop.SetWindowPos(
                    _hwnd,
                    NativeInterop.HWND_TOPMOST,
                    0, 0, 0, 0,
                    NativeInterop.SWP_NOMOVE | NativeInterop.SWP_NOSIZE | NativeInterop.SWP_NOACTIVATE);
            }
        }
        else
        {
            Topmost = false;
            if (_hwnd != IntPtr.Zero)
            {
                NativeInterop.EnableClickThrough(_hwnd);
                NativeInterop.SetWindowPos(
                    _hwnd,
                    NativeInterop.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeInterop.SWP_NOMOVE | NativeInterop.SWP_NOSIZE | NativeInterop.SWP_NOACTIVATE);
                NativeInterop.SendToDesktopBottom(_hwnd);
            }
        }
    }

    public void StartAquarium()
    {
        if (!IsVisible) return;
        _isFullscreenPaused = false;
        FishCanvas.SetBatteryThrottle(NativeInterop.IsOnBatteryOrPowerSaver());
        FishCanvas.Start();
        UpdateEffectivePauseState();
        _powerAndFullscreenTimer.Start();
        SyncFeedPollTimer();
    }

    public void StopAquarium()
    {
        _powerAndFullscreenTimer.Stop();
        _feedPollTimer.Stop();
        ResetHoldTracking();
        FishCanvas.ReleaseAllVisuals();
    }

    public void SetSessionLocked(bool locked)
    {
        _isSessionLocked = locked;
        UpdateEffectivePauseState();
    }

    /// <summary>
    /// Emits a gentle rising plume of bubbles &amp; concentric ripples around the Round Clock when a Focus session ends.
    /// </summary>
    public void TriggerFocusCelebration(Point? clockCenterScreenPixels)
    {
        if (!IsVisible || _isSessionLocked || _isFullscreenPaused) return;

        Point targetLocal;
        if (clockCenterScreenPixels.HasValue &&
            TryConvertScreenPointToCanvas(
                new NativeInterop.POINT
                {
                    X = (int)Math.Round(clockCenterScreenPixels.Value.X),
                    Y = (int)Math.Round(clockCenterScreenPixels.Value.Y)
                },
                out Point converted))
        {
            targetLocal = converted;
        }
        else
        {
            targetLocal = new Point(FishCanvas.ActualWidth * 0.5, FishCanvas.ActualHeight * 0.65);
        }

        FishCanvas.TriggerFocusCelebrationBurst(targetLocal);
    }

    private void UpdateEffectivePauseState()
    {
        bool shouldPause = _isSessionLocked || _isFullscreenPaused;
        FishCanvas.SetPaused(shouldPause);
        FishCanvas.Visibility = shouldPause ? Visibility.Hidden : Visibility.Visible;
        SyncFeedPollTimer();
        if (shouldPause)
            NativeInterop.TrimWorkingSetOnly();
    }

    private void SyncFeedPollTimer()
    {
        bool shouldPoll = IsVisible && _state.AquariumFeedEnabled && !_isSessionLocked && !_isFullscreenPaused;
        if (shouldPoll)
        {
            if (!_feedPollTimer.IsEnabled)
                _feedPollTimer.Start();
        }
        else
        {
            if (_feedPollTimer.IsEnabled)
                _feedPollTimer.Stop();
            ResetHoldTracking();
        }
    }

    private void ResetHoldTracking()
    {
        _isHoldingLeft = false;
        _holdStartTicks = 0;
        _lastFeedTicks = 0;
        _hasTriggeredFeed = false;
        FishCanvas.ClearHoldIndicator();
    }

    private void PollMouseHoldForFeeding()
    {
        long nowTicks = Environment.TickCount64;

        if (!_state.AquariumFeedEnabled || !IsVisible || _isSessionLocked || _isFullscreenPaused)
        {
            ResetHoldTracking();
            return;
        }

        if (!NativeInterop.TryGetLeftMouseHold(out var screenPt))
        {
            if (_isHoldingLeft)
                ResetHoldTracking();
            return;
        }

        // Auto-disable feeding whenever any fullscreen app/game is active
        if (NativeInterop.IsFullscreenAppActive())
        {
            if (_isHoldingLeft)
                ResetHoldTracking();
            return;
        }

        if (!_isHoldingLeft)
        {
            _isHoldingLeft = true;
            _holdAnchorScreenPt = screenPt;
            _holdStartTicks = nowTicks;
            _lastFeedTicks = 0;
            _hasTriggeredFeed = false;
            return;
        }

        // Cancel & reset timer if cursor moved > 20px (user is dragging / highlighting text)
        int dx = screenPt.X - _holdAnchorScreenPt.X;
        int dy = screenPt.Y - _holdAnchorScreenPt.Y;
        if (dx * dx + dy * dy > FeedMaxMovePixelsSq)
        {
            _holdAnchorScreenPt = screenPt;
            _holdStartTicks = nowTicks;
            _lastFeedTicks = 0;
            _hasTriggeredFeed = false;
            return;
        }

        // Wait exact 5s wall-clock without showing any countdown ring -> drop fish food immediately!
        if (nowTicks - _holdStartTicks < FeedHoldMs)
            return;

        if (!TryConvertScreenPointToCanvas(screenPt, out Point localPt))
            return;

        if (!_hasTriggeredFeed)
        {
            _hasTriggeredFeed = true;
            _lastFeedTicks = nowTicks;
            FishCanvas.DropFoodAt(localPt, isContinuation: false);
        }
        else if (nowTicks - _lastFeedTicks >= FeedRepeatIntervalMs)
        {
            _lastFeedTicks = nowTicks;
            FishCanvas.DropFoodAt(localPt, isContinuation: true);
        }
    }

    private bool TryConvertScreenPointToCanvas(NativeInterop.POINT screenPt, out Point localPt)
    {
        localPt = default;
        try
        {
            if (PresentationSource.FromVisual(FishCanvas) is null)
                return false;

            // Project true physical screen coordinates directly into canvas DIPs using _overlayPhys + live DPI
            // so feeding on mixed-DPI secondary monitors (e.g. 125% secondary + 100% primary) hits the exact cursor pixel.
            if (_overlayPhys.Width > 0 && _overlayPhys.Height > 0)
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                double lx = (screenPt.X - _overlayPhys.Left) / scaleX;
                double ly = (screenPt.Y - _overlayPhys.Top) / scaleY;
                if (lx >= 0 && lx <= FishCanvas.ActualWidth &&
                    ly >= 0 && ly <= FishCanvas.ActualHeight)
                {
                    localPt = new Point(lx, ly);
                    return true;
                }
            }

            Point pt = FishCanvas.PointFromScreen(new Point(screenPt.X, screenPt.Y));
            if (pt.X >= 0 && pt.X <= FishCanvas.ActualWidth &&
                pt.Y >= 0 && pt.Y <= FishCanvas.ActualHeight)
            {
                localPt = pt;
                return true;
            }
        }
        catch
        {
            // Ignore transient visual disconnect during monitor topology switch
        }
        return false;
    }

    private void CheckEnvironmentAutoThrottle()
    {
        if (!IsVisible) return;

        // Check battery status roughly every ~9 seconds (5 ticks * 1.8s)
        _powerCheckTicks++;
        if (_powerCheckTicks >= 5)
        {
            _powerCheckTicks = 0;
            FishCanvas.SetBatteryThrottle(NativeInterop.IsOnBatteryOrPowerSaver());
        }

        if (!_state.AquariumSmartPauseFullscreen || _isSessionLocked)
            return;

        bool fullscreenActive = NativeInterop.IsFullscreenAppActive();
        if (fullscreenActive != _isFullscreenPaused)
        {
            _isFullscreenPaused = fullscreenActive;
            UpdateEffectivePauseState();
        }
    }
}
