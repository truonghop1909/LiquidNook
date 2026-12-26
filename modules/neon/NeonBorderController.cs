using System.Runtime.InteropServices;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook.Modules.Neon;

/// <summary>
/// GPU-Accelerated Real Neon Rope Light &amp; Taskbar Music Visualizer controller (modules/neon).
/// Shares one foreground/fullscreen/z-order watchdog and one WASAPI Loopback stream when audio is needed.
///
/// 1) Screen Neon Border (NeonEnabled — Direct3D 11 + HLSL SDF/Gaussian Shader + DirectComposition):
///    - SoftStatic: Hyper-saturated Dual-Tone Preset or Custom Hex, rendered ONCE to GPU swapchain (~0% CPU/GPU, timer OFF).
///    - SlowRgb: Silky morphing between Dual-Tone neon presets along perimeter capped at 30 FPS (zero WASAPI).
///    - MusicReactive: Responsive bass-breathing core &amp; halo spread capped at 50 FPS (throttles &amp; rests when silent).
///    - Releases ALL GPU resources (D3D11 device, swapchains, DirectComposition targets) immediately when disabled or fullscreen!
/// 2) Independent Taskbar Music LED (NeonMusicEnabled — FocusLED 20-bar spectrum on leftmost Taskbar):
///    - Runs independently or alongside the screen border (sharing a single WASAPI stream if both need audio).
/// </summary>
internal sealed class NeonBorderController : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_CAPTURESTART = 0x0008;
    private const uint EVENT_SYSTEM_CAPTUREEND = 0x0009;
    private const uint EVENT_SYSTEM_SWITCHEND = 0x0015;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private readonly WidgetState _state;
    private readonly PomodoroService? _pomodoro;
    private readonly Dispatcher _dispatcher;
    private readonly NeonBorderRenderer _renderer = new();
    private readonly DispatcherTimer _borderTimer;
    private readonly DispatcherTimer _musicTimer;
    private readonly DispatcherTimer _fullscreenTimer;
    private readonly DispatcherTimer _zOrderWatchdogTimer;
    private readonly DispatcherTimer _topmostSettleTimer;
    private readonly WinEventDelegate _winEventProc;

    private IntPtr _foregroundHook;
    private IntPtr _captureHook;
    private IntPtr _switchEndHook;

    private NeonGpuDevice? _gpu;
    private readonly List<NeonGpuStrip> _strips = [];
    private NeonTaskbarVisualizer? _visualizer;
    private WasapiLoopbackAnalyzer? _audio;

    private readonly record struct StaticBorderCacheKey(
        double CorePx,
        double SpreadPx,
        double InnerRadiusPx,
        WpfColor ColorA,
        WpfColor ColorB,
        double GradPhase,
        double CoreIntensity,
        double HaloIntensity,
        double CoreTint,
        double Opacity,
        string TopologySignature);

    private double _geometryCore = -1;
    private double _geometrySpread = -1;
    private double _geometryInnerRadius = -1;
    private string _lastTopologySignature = string.Empty;
    private bool _staticCacheValid;
    private StaticBorderCacheKey _staticCacheKey;

    // Screen Border settings snapshot
    private bool _borderEnabled;
    private NeonBorderMode _effectiveBorderMode = NeonBorderMode.SlowRgb;
    private double _coreThickness = NeonBorderRenderer.DefaultCoreThicknessPx;
    private double _glowSpread = NeonBorderRenderer.DefaultGlowSpreadPx;
    private double _innerRadius = NeonBorderRenderer.DefaultInnerCornerRadiusPx;
    private double _borderOpacity = 0.90;
    private string _luxuryPresetId = "OceanBlue";
    private WpfColor _customStaticColor = WpfColor.FromRgb(0x00, 0xF0, 0xFF);
    private double _rgbSpeed = 0.7;
    private double _borderMusicSensitivity = 1.25;
    private bool _borderMusicCyclePresets = true;

    // Independent Taskbar Music LED settings snapshot
    private bool _musicEnabled;
    private double _musicOpacity = 0.85;
    private double _musicSensitivity = 1.35;
    private bool _musicUseRgb = true;
    private WpfColor _musicFixedColor = WpfColor.FromRgb(0x38, 0xBD, 0xF8);
    private int _vizOffsetX = 205;
    private int _vizWidth = 170;

    // Animation states
    private double _luxuryCyclePos;      // Morphs through the 6 Dual-Tone presets
    private double _borderGradientPhase; // Smooth perimeter flow
    private double _bassBreath;          // Smooth bass-breathing envelope (0..1)
    private double _energyBreath;        // Smooth overall ambient envelope (0..1)
    private bool _borderMusicSettled;
    private double _musicHuePhase;
    private bool _musicSettledInSilence;
    private long _lastBorderTickMs;
    private long _lastMusicTickMs;

    private bool _isStarted;
    private bool _isFullscreenPaused;
    private bool _isSessionLocked;
    private bool _lastPomodoroFocus;
    private bool _focusOverrideActive;
    private bool _disposed;

    public bool IsActive => _isStarted && !_disposed;

    public NeonBorderController(WidgetState state, PomodoroService? pomodoro, Dispatcher dispatcher)
    {
        _state = state;
        _pomodoro = pomodoro;
        _dispatcher = dispatcher;
        _lastPomodoroFocus = _pomodoro is { IsFocusPhase: true };

        _borderTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33) // 30 FPS SlowRgb; switches to 20ms (50 FPS) for MusicReactive
        };
        _borderTimer.Tick += OnBorderTick;

        _musicTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25) // ~40 FPS active, 15 FPS silent
        };
        _musicTimer.Tick += OnMusicTick;

        _fullscreenTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1800)
        };
        _fullscreenTimer.Tick += (_, _) => CheckFullscreenAutoPause();

        // Ultra-lightweight (~2us) z-order check: does NOTHING unless an external window (e.g. Taskbar)
        // momentarily jumps above a strip, in which case promotes atomically via DeferWindowPos with zero flicker.
        _zOrderWatchdogTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _zOrderWatchdogTimer.Tick += (_, _) =>
        {
            if (_isStarted && !IsPaused && !_disposed)
                BringAllToTop();
        };

        _topmostSettleTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _topmostSettleTimer.Tick += (_, _) =>
        {
            _topmostSettleTimer.Stop();
            if (_isStarted && !IsPaused && !_disposed)
                BringAllToTop();
        };

        _winEventProc = OnWinEvent;

        if (_pomodoro is not null)
            _pomodoro.StateChanged += OnPomodoroStateChanged;
    }

    public void Start()
    {
        if (_disposed) return;
        _isStarted = true;
        _isFullscreenPaused = NativeInterop.IsFullscreenAppActive();
        _lastPomodoroFocus = _pomodoro is { IsFocusPhase: true };
        long now = Environment.TickCount64;
        _lastBorderTickMs = now;
        _lastMusicTickMs = now;
        _borderMusicSettled = false;
        _musicSettledInSilence = false;

        ApplySettingsAndRebuildIfNeeded(forceRebuildGeometry: true);
        UpdateStripVisibility();
        SyncRuntimeResources();

        if (!_fullscreenTimer.IsEnabled)
            _fullscreenTimer.Start();

        InstallForegroundHooks();

        if (!IsPaused)
        {
            RenderBorderFrame();
            RenderMusicFrame(dt: 0.025);
            BringAllToTop();
        }
    }

    public void RefreshBounds()
    {
        if (!_isStarted || _disposed) return;

        if (_borderEnabled && !IsPaused)
            RebuildStrips(force: true);
        if (_musicEnabled && !IsPaused)
            _visualizer?.EnsureWindow(_vizOffsetX, _vizWidth, forceRebuild: true);

        UpdateStripVisibility();
        _borderMusicSettled = false;
        _musicSettledInSilence = false;
        if (!IsPaused)
        {
            RenderBorderFrame();
            RenderMusicFrame(dt: 0.025);
            BringAllToTop();
        }
    }

    public void RefreshSettings()
    {
        if (!_isStarted || _disposed) return;
        ApplySettingsAndRebuildIfNeeded(forceRebuildGeometry: false);
        UpdateStripVisibility();
        SyncRuntimeResources();
        _borderMusicSettled = false;
        _musicSettledInSilence = false;

        if (!IsPaused)
        {
            RenderBorderFrame();
            RenderMusicFrame(dt: 0.025);
        }
    }

    public void SetSessionLocked(bool locked)
    {
        if (_disposed || _isSessionLocked == locked) return;
        _isSessionLocked = locked;
        UpdatePauseState();
    }

    public void SetFocusOverride(bool active)
    {
        if (_disposed || _focusOverrideActive == active) return;
        _focusOverrideActive = active;
        if (_isStarted)
            RefreshSettings();
    }

    public void Stop()
    {
        _isStarted = false;
        _borderTimer.Stop();
        _musicTimer.Stop();
        _fullscreenTimer.Stop();
        _zOrderWatchdogTimer.Stop();
        _topmostSettleTimer.Stop();
        UninstallForegroundHooks();
        DisposeAudio();
        DisposeVisualizer();
        DisposeBorderGpuResources();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_pomodoro is not null)
            _pomodoro.StateChanged -= OnPomodoroStateChanged;

        Stop();
    }

    private bool IsPaused => _isSessionLocked || _isFullscreenPaused;

    private void OnPomodoroStateChanged()
    {
        if (_disposed || !_isStarted || !_state.NeonLinkPomodoro) return;

        bool isFocusNow = _pomodoro is { IsFocusPhase: true };
        if (isFocusNow == _lastPomodoroFocus) return;
        _lastPomodoroFocus = isFocusNow;

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(RefreshSettings);
            return;
        }
        RefreshSettings();
    }

    private void InstallForegroundHooks()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        if (_captureHook == IntPtr.Zero)
        {
            _captureHook = SetWinEventHook(
                EVENT_SYSTEM_CAPTURESTART,
                EVENT_SYSTEM_CAPTUREEND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        if (_switchEndHook == IntPtr.Zero)
        {
            _switchEndHook = SetWinEventHook(
                EVENT_SYSTEM_SWITCHEND,
                EVENT_SYSTEM_SWITCHEND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void UninstallForegroundHooks()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_foregroundHook); } catch { }
            _foregroundHook = IntPtr.Zero;
        }
        if (_captureHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_captureHook); } catch { }
            _captureHook = IntPtr.Zero;
        }
        if (_switchEndHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_switchEndHook); } catch { }
            _switchEndHook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_isStarted || _disposed || _isSessionLocked) return;

        CheckFullscreenAutoPause();
        if (!IsPaused)
        {
            BringAllToTop();
            _topmostSettleTimer.Stop();
            _topmostSettleTimer.Start();
        }
    }

    private void BringAllToTop()
    {
        var extra = _visualizer?.Strip;
        int total = _strips.Count + (extra is { IsValid: true } ? 1 : 0);
        if (total == 0) return;

        Span<IntPtr> handles = total <= 16 ? stackalloc IntPtr[total] : new IntPtr[total];
        int count = 0;
        for (int i = 0; i < _strips.Count; i++)
        {
            var st = _strips[i];
            if (st.IsValid && st.IsVisible)
                handles[count++] = st.Handle;
        }
        if (extra is { IsValid: true } && _musicEnabled && !IsPaused)
        {
            handles[count++] = extra.Handle;
        }

        if (count > 0)
            LayeredStrip.EnsureHandlesAtAbsoluteTop(handles.Slice(0, count));
    }

    private void CheckFullscreenAutoPause()
    {
        if (!_isStarted || _disposed || _isSessionLocked) return;

        bool fs = NativeInterop.IsFullscreenAppActive();
        if (fs != _isFullscreenPaused)
        {
            _isFullscreenPaused = fs;
            UpdatePauseState();
            return;
        }

        if (!IsPaused)
        {
            BringAllToTop();
        }
    }

    private void UpdatePauseState()
    {
        if (IsPaused)
        {
            // Release ALL GPU resources immediately during fullscreen apps or session lock (0% GPU / 0 MB VRAM)
            DisposeBorderGpuResources();
            _visualizer?.SetVisible(false);
            SyncRuntimeResources();
            return;
        }

        if (_isStarted)
        {
            ApplySettingsAndRebuildIfNeeded(forceRebuildGeometry: true);
            UpdateStripVisibility();
            SyncRuntimeResources();
            _borderMusicSettled = false;
            _musicSettledInSilence = false;
            long now = Environment.TickCount64;
            _lastBorderTickMs = now;
            _lastMusicTickMs = now;
            RenderBorderFrame();
            RenderMusicFrame(dt: 0.025);
            BringAllToTop();
        }
    }

    private void UpdateStripVisibility()
    {
        bool showBorder = _isStarted && _borderEnabled && !IsPaused;
        foreach (var st in _strips)
            st.SetVisible(showBorder);

        bool showMusic = _isStarted && _musicEnabled && !IsPaused;
        _visualizer?.SetVisible(showMusic);
    }

    private void ApplySettingsAndRebuildIfNeeded(bool forceRebuildGeometry)
    {
        // 1. GPU Neon Screen Border settings
        _borderEnabled = _state.NeonEnabled;
        NeonBorderMode borderMode = _state.NeonMode;
        string presetId = string.IsNullOrWhiteSpace(_state.NeonLuxuryPreset) ? "OceanBlue" : _state.NeonLuxuryPreset;

        // Focus Mode (F9) or Pomodoro Link -> serene Ocean Blue SoftStatic (~0% CPU/GPU, releases border audio)
        if (_focusOverrideActive || (_state.NeonLinkPomodoro && _pomodoro is { IsFocusPhase: true }))
        {
            borderMode = NeonBorderMode.SoftStatic;
            presetId = "OceanBlue";
        }

        _effectiveBorderMode = borderMode;
        _coreThickness = Math.Clamp(_state.NeonThickness, NeonBorderRenderer.MinCoreThicknessPx, NeonBorderRenderer.MaxCoreThicknessPx);
        _glowSpread = Math.Clamp(_state.NeonGlowSpread, NeonBorderRenderer.MinGlowSpreadPx, NeonBorderRenderer.MaxGlowSpreadPx);
        _innerRadius = Math.Clamp(_state.NeonInnerRadius, 0.0, 24.0);
        _borderOpacity = Math.Clamp(_state.NeonOpacity, 0.20, 1.0);
        _luxuryPresetId = presetId;
        _customStaticColor = NeonBorderRenderer.ParseHexColor(_state.NeonStaticColorHex);
        _rgbSpeed = Math.Clamp(_state.NeonRgbSpeed, 0.25, 2.0);
        _borderMusicSensitivity = Math.Clamp(_state.NeonBorderMusicSensitivity, 0.5, 2.5);
        _borderMusicCyclePresets = _state.NeonBorderMusicCyclePresets;

        if (_borderEnabled && !IsPaused)
        {
            // Reserve strip depth headroom for 40-55px Ambient Spill + 24-32px blur & bass breathing
            double geoSpread = Math.Min(NeonBorderRenderer.MaxEffectiveGlowSpreadPx, Math.Max(_glowSpread * 1.18, 28.0));
            bool needGeoRebuild = forceRebuildGeometry
                || _gpu is not { IsValid: true }
                || _strips.Count == 0
                || _coreThickness > _geometryCore + 0.25
                || geoSpread > _geometrySpread + 2.0
                || _innerRadius > _geometryInnerRadius + 0.5;

            if (needGeoRebuild)
                RebuildStrips(force: true);
        }
        else
        {
            // Release all D3D11 / DXGI / DirectComposition GPU resources when disabled or fullscreen
            DisposeBorderGpuResources();
        }

        // 2. Independent Taskbar Music LED settings
        _musicEnabled = _state.NeonMusicEnabled;
        _musicOpacity = Math.Clamp(_state.NeonMusicOpacity, 0.20, 1.0);
        _musicSensitivity = Math.Clamp(_state.NeonMusicSensitivity, 0.5, 3.0);
        _musicUseRgb = _state.NeonMusicUseRgb;
        _musicFixedColor = NeonBorderRenderer.ParseHexColor(_state.NeonMusicColorHex);
        _vizOffsetX = Math.Clamp(_state.NeonVizOffsetX, 0, 1500);
        _vizWidth = Math.Clamp(_state.NeonVizWidth, 100, 500);

        if (_musicEnabled)
        {
            _visualizer ??= new NeonTaskbarVisualizer();
            _visualizer.EnsureWindow(_vizOffsetX, _vizWidth, forceRebuildGeometry);
        }
        else
        {
            DisposeVisualizer();
        }
    }

    private void RebuildStrips(bool force)
    {
        var monitors = LayeredStrip.EnumPhysicalMonitorsWithDpi();
        if (monitors.Count == 0)
        {
            var topology = DisplayProfileService.DetectTopology();
            foreach (var m in topology.Monitors)
            {
                if (m.MonitorPhysRect.Width >= 80 && m.MonitorPhysRect.Height >= 80)
                    monitors.Add(new MonitorPhysInfo(m.MonitorPhysRect, 1.0));
            }
        }

        if (monitors.Count == 0) return;

        string sig = string.Join("|", monitors.Select(m => $"{m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Width}x{m.Bounds.Height}@{m.DpiScale:0.00}"));
        double geoSpread = Math.Min(NeonBorderRenderer.MaxEffectiveGlowSpreadPx, Math.Max(_glowSpread * 1.18, 28.0));

        if (!force && sig == _lastTopologySignature && _gpu is { IsValid: true } && _strips.Count > 0)
            return;

        DisposeStripsOnly();

        if (_gpu is not { IsValid: true })
        {
            _gpu?.Dispose();
            _gpu = NeonGpuDevice.TryCreate(out _);
            if (_gpu is not { IsValid: true })
                return;
        }

        _lastTopologySignature = sig;
        _geometryCore = Math.Min(NeonBorderRenderer.MaxCoreThicknessPx + 0.5, Math.Max(_coreThickness * 1.10, 4.5));
        _geometrySpread = geoSpread;
        _geometryInnerRadius = Math.Max(_innerRadius, 24.0);

        foreach (var mon in monitors)
        {
            var created = NeonBorderRenderer.CreateGpuStripsForMonitor(
                _gpu,
                mon.Bounds,
                maxCoreThicknessPx: _geometryCore,
                maxGlowSpreadPx: geoSpread,
                innerCornerRadiusPx: _geometryInnerRadius,
                dpiScale: mon.DpiScale);
            _strips.AddRange(created);
        }

        _gpu.CommitComposition();
    }

    private void SyncRuntimeResources()
    {
        bool live = _isStarted && !IsPaused && !_disposed;
        bool borderNeedsAudio = live && _borderEnabled && _effectiveBorderMode == NeonBorderMode.MusicReactive;
        bool taskbarNeedsAudio = live && _musicEnabled;

        // 1. Single shared WASAPI Loopback stream: ONLY created when border MusicReactive OR Taskbar visualizer is active
        if (borderNeedsAudio || taskbarNeedsAudio)
        {
            if (_audio is null)
            {
                _audio = new WasapiLoopbackAnalyzer();
                _audio.Start();
            }
        }
        else
        {
            DisposeAudio();
        }

        // 2. Border Timer: SoftStatic = OFF (~0% CPU/GPU), SlowRgb = 30 FPS (33ms), MusicReactive = 50 FPS (20ms)
        if (live && _borderEnabled && _effectiveBorderMode == NeonBorderMode.SlowRgb)
        {
            SetBorderTimerIntervalMs(33);
            if (!_borderTimer.IsEnabled)
            {
                _lastBorderTickMs = Environment.TickCount64;
                _borderTimer.Start();
            }
        }
        else if (borderNeedsAudio)
        {
            SetBorderTimerIntervalMs(20);
            if (!_borderTimer.IsEnabled)
            {
                _lastBorderTickMs = Environment.TickCount64;
                _borderTimer.Start();
            }
        }
        else
        {
            if (_borderTimer.IsEnabled)
                _borderTimer.Stop();
            _bassBreath = 0;
            _energyBreath = 0;
        }

        // 3. Independent Taskbar Music Visualizer Timer
        if (taskbarNeedsAudio)
        {
            SetMusicTimerIntervalMs(25);
            if (!_musicTimer.IsEnabled)
            {
                _lastMusicTickMs = Environment.TickCount64;
                _musicTimer.Start();
            }
        }
        else
        {
            if (_musicTimer.IsEnabled)
                _musicTimer.Stop();
        }

        // 4. Smart Pause z-order watchdog: stop completely during fullscreen/lock so 0 background wakeups occur
        if (live && (_borderEnabled || _musicEnabled))
        {
            if (!_zOrderWatchdogTimer.IsEnabled)
                _zOrderWatchdogTimer.Start();
        }
        else
        {
            if (_zOrderWatchdogTimer.IsEnabled)
                _zOrderWatchdogTimer.Stop();
            _topmostSettleTimer.Stop();
        }
    }

    private void SetBorderTimerIntervalMs(int ms)
    {
        var interval = TimeSpan.FromMilliseconds(ms);
        if (_borderTimer.Interval != interval)
            _borderTimer.Interval = interval;
    }

    private void SetMusicTimerIntervalMs(int ms)
    {
        var interval = TimeSpan.FromMilliseconds(ms);
        if (_musicTimer.Interval != interval)
            _musicTimer.Interval = interval;
    }

    private void OnBorderTick(object? sender, EventArgs e)
    {
        if (!_isStarted || !_borderEnabled || IsPaused || _disposed || _effectiveBorderMode == NeonBorderMode.SoftStatic)
        {
            _borderTimer.Stop();
            return;
        }

        long nowMs = Environment.TickCount64;
        double dt = Math.Clamp((nowMs - _lastBorderTickMs) / 1000.0, 0.005, 0.15);
        _lastBorderTickMs = nowMs;

        if (_effectiveBorderMode == NeonBorderMode.SlowRgb)
        {
            // Unhurried, silky transition across the 6 hyper-saturated Dual-Tone presets
            // plus smooth perimeter gradient flow at 30 FPS on GPU
            _luxuryCyclePos = (_luxuryCyclePos + dt * 0.085 * _rgbSpeed) % NeonBorderRenderer.LuxuryPresets.Length;
            _borderGradientPhase = (_borderGradientPhase + dt * 0.055 * _rgbSpeed) % 1.0;

            RenderBorderFrame();
            return;
        }

        if (_effectiveBorderMode == NeonBorderMode.MusicReactive)
        {
            double rawBass = _audio?.BassEnergy ?? 0.0;
            double rawOverall = _audio?.OverallEnergy ?? 0.0;

            double targetBass = Math.Clamp(rawBass * _borderMusicSensitivity, 0.0, 1.0);
            double targetEnergy = Math.Clamp((rawBass * 0.72 + rawOverall * 0.42) * _borderMusicSensitivity, 0.0, 1.0);

            // Smooth bass-breathing envelope: crisp attack, silky slow exhale (zero harsh strobe)
            if (targetBass > _bassBreath)
                _bassBreath = _bassBreath * 0.60 + targetBass * 0.40;
            else
                _bassBreath = Math.Max(0.0, _bassBreath - dt * 1.15);

            if (targetEnergy > _energyBreath)
                _energyBreath = _energyBreath * 0.65 + targetEnergy * 0.35;
            else
                _energyBreath = Math.Max(0.0, _energyBreath - dt * 1.05);

            if (_bassBreath < 0.004) _bassBreath = 0.0;
            if (_energyBreath < 0.004) _energyBreath = 0.0;

            bool audioActive = _audio is not null && (nowMs - _audio.LastAudioTickMs) < 1600;
            bool isSilent = !audioActive && _bassBreath <= 0.004 && _energyBreath <= 0.004;

            // 50 FPS (20ms) when music plays, throttles down to 15 FPS (66ms) when silent
            SetBorderTimerIntervalMs(isSilent ? 66 : 20);

            if (isSilent && !_borderMusicCyclePresets && _borderMusicSettled)
            {
                // Idle glow already settled on GPU swapchain -> skip redundant draws (~0% CPU/GPU)
                return;
            }

            if (_borderMusicCyclePresets)
            {
                double presetSpeed = isSilent ? 0.025 : (0.045 + _bassBreath * 0.09);
                _luxuryCyclePos = (_luxuryCyclePos + dt * presetSpeed) % NeonBorderRenderer.LuxuryPresets.Length;
                _borderGradientPhase = (_borderGradientPhase + dt * (isSilent ? 0.02 : (0.04 + _bassBreath * 0.08))) % 1.0;
            }
            else if (!isSilent)
            {
                _borderGradientPhase = (_borderGradientPhase + dt * (0.03 + _bassBreath * 0.06)) % 1.0;
            }

            RenderBorderFrame();
            _borderMusicSettled = isSilent;
        }
    }

    private void OnMusicTick(object? sender, EventArgs e)
    {
        if (!_isStarted || !_musicEnabled || IsPaused || _disposed || _visualizer is null)
        {
            _musicTimer.Stop();
            return;
        }

        long nowMs = Environment.TickCount64;
        double dt = Math.Clamp((nowMs - _lastMusicTickMs) / 1000.0, 0.005, 0.12);
        _lastMusicTickMs = nowMs;

        bool audioActive = _audio is not null && (nowMs - _audio.LastAudioTickMs) < 1500;
        if (_musicUseRgb)
        {
            _musicHuePhase = (_musicHuePhase + dt / 8.0) % 1.0;
        }

        if (!audioActive && !_musicUseRgb && _musicSettledInSilence)
        {
            SetMusicTimerIntervalMs(66);
            return;
        }

        bool vizActive = _visualizer.RenderFrame(
            _audio,
            dt,
            _musicSensitivity,
            _musicHuePhase,
            _musicUseRgb,
            _musicFixedColor,
            _musicOpacity,
            audioActive);

        SetMusicTimerIntervalMs(vizActive ? 25 : 66);
        _musicSettledInSilence = !vizActive;
    }

    private void RenderBorderFrame()
    {
        if (!_isStarted || !_borderEnabled || IsPaused || _gpu is not { IsValid: true } || _strips.Count == 0)
            return;

        WpfColor colorA;
        WpfColor colorB;
        double coreTint;
        double corePx = _coreThickness;
        double spreadPx = _glowSpread;
        double coreIntensity = 1.0;
        double haloIntensity = 1.0;
        double effectiveOpacity = _borderOpacity;
        double gradPhase = _borderGradientPhase;

        if (_effectiveBorderMode == NeonBorderMode.SoftStatic)
        {
            ResolvePresetOrCustomColors(out colorA, out colorB, out coreTint);
            gradPhase = 0.09; // ~32 deg diagonal Dual-Tone gradient (Top-Left ColorA <-> Bottom-Right ColorB)
            coreIntensity = 1.0;
            haloIntensity = 1.0;
        }
        else if (_effectiveBorderMode == NeonBorderMode.SlowRgb)
        {
            (colorA, colorB, coreTint) = NeonBorderRenderer.SampleLuxuryCycle(_luxuryCyclePos);
            coreIntensity = 1.0;
            haloIntensity = 1.0;
        }
        else
        {
            // MusicReactive: Responsive Neon Bass-Breathing
            if (_borderMusicCyclePresets)
                (colorA, colorB, coreTint) = NeonBorderRenderer.SampleLuxuryCycle(_luxuryCyclePos);
            else
                ResolvePresetOrCustomColors(out colorA, out colorB, out coreTint);

            double breath = Math.Pow(_bassBreath, 0.85);
            double ambient = Math.Pow(_energyBreath, 0.82);

            corePx = Math.Clamp(_coreThickness * (0.90 + 0.18 * breath), NeonBorderRenderer.MinCoreThicknessPx, Math.Min(NeonBorderRenderer.MaxCoreThicknessPx + 0.5, _geometryCore));
            spreadPx = Math.Clamp(_glowSpread * (0.78 + 0.44 * breath), NeonBorderRenderer.MinGlowSpreadPx, NeonBorderRenderer.MaxEffectiveGlowSpreadPx);
            coreIntensity = 0.82 + 0.28 * Math.Max(breath, ambient * 0.85);
            haloIntensity = 0.58 + 0.72 * breath;
            effectiveOpacity = Math.Clamp(_borderOpacity * (0.48 + 0.52 * Math.Max(breath, ambient * 0.75)), 0.18, 1.0);
        }

        if (_effectiveBorderMode == NeonBorderMode.SoftStatic)
        {
            // Render ONCE into GPU DirectComposition swapchains and hold forever (~0% CPU, ~0% GPU)
            var key = new StaticBorderCacheKey(
                corePx,
                spreadPx,
                _innerRadius,
                colorA,
                colorB,
                gradPhase,
                coreIntensity,
                haloIntensity,
                coreTint,
                effectiveOpacity,
                _lastTopologySignature);

            if (_staticCacheValid && _staticCacheKey == key)
                return;

            if (RenderAllStripsOnGpu(corePx, spreadPx, colorA, colorB, gradPhase, coreIntensity, haloIntensity, coreTint, effectiveOpacity))
            {
                _staticCacheKey = key;
                _staticCacheValid = true;
            }
            return;
        }

        _staticCacheValid = false;
        RenderAllStripsOnGpu(corePx, spreadPx, colorA, colorB, gradPhase, coreIntensity, haloIntensity, coreTint, effectiveOpacity);
    }

    private bool RenderAllStripsOnGpu(
        double corePx,
        double spreadPx,
        WpfColor colorA,
        WpfColor colorB,
        double gradPhase,
        double coreIntensity,
        double haloIntensity,
        double coreTint,
        double effectiveOpacity)
    {
        if (_gpu is not { IsValid: true }) return false;

        bool deviceLost = false;
        foreach (var st in _strips)
        {
            int hr = _renderer.RenderAndPresentGpuStrip(
                _gpu,
                st,
                corePx,
                spreadPx,
                _innerRadius,
                colorA,
                colorB,
                gradPhase,
                coreIntensity,
                haloIntensity,
                coreTint,
                effectiveOpacity);

            if (NeonGpuDevice.IsDeviceLostHResult(hr))
            {
                deviceLost = true;
                break;
            }
        }

        if (deviceLost)
        {
            // Seamless GPU device-lost recovery (e.g. driver reset / sleep wake)
            DisposeBorderGpuResources();
            RebuildStrips(force: true);
            UpdateStripVisibility();
            if (_gpu is not { IsValid: true } || _strips.Count == 0)
                return false;

            foreach (var st in _strips)
            {
                _renderer.RenderAndPresentGpuStrip(
                    _gpu,
                    st,
                    corePx,
                    spreadPx,
                    _innerRadius,
                    colorA,
                    colorB,
                    gradPhase,
                    coreIntensity,
                    haloIntensity,
                    coreTint,
                    effectiveOpacity);
            }
        }

        _gpu.CommitComposition();
        return true;
    }

    private void ResolvePresetOrCustomColors(out WpfColor colorA, out WpfColor colorB, out double coreTint)
    {
        if (string.Equals(_luxuryPresetId, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            colorA = _customStaticColor;
            colorB = _customStaticColor;
            coreTint = 0.11;
            return;
        }

        var preset = NeonBorderRenderer.GetPreset(_luxuryPresetId);
        colorA = preset.ColorA;
        colorB = preset.ColorB;
        coreTint = preset.FilamentOpacity;
    }

    /// <summary>
    /// Returns the live Dual-Tone colors currently displayed by the Neon Border (even while morphing in SlowRgb
    /// or MusicReactive mode) so the Click Ripple module can synchronize seamlessly with the screen border.
    /// </summary>
    public (WpfColor ColorA, WpfColor ColorB) GetCurrentDisplayColors()
    {
        if (_effectiveBorderMode == NeonBorderMode.SlowRgb ||
            (_effectiveBorderMode == NeonBorderMode.MusicReactive && _borderMusicCyclePresets))
        {
            var (a, b, _) = NeonBorderRenderer.SampleLuxuryCycle(_luxuryCyclePos);
            return (a, b);
        }

        ResolvePresetOrCustomColors(out var colorA, out var colorB, out _);
        return (colorA, colorB);
    }

    private void RenderMusicFrame(double dt)
    {
        if (!_isStarted || !_musicEnabled || IsPaused || _visualizer is null) return;
        long nowMs = Environment.TickCount64;
        bool audioActive = _audio is not null && (nowMs - _audio.LastAudioTickMs) < 1500;
        _visualizer.RenderFrame(
            _audio,
            dt,
            _musicSensitivity,
            _musicHuePhase,
            _musicUseRgb,
            _musicFixedColor,
            _musicOpacity,
            audioActive);
    }

    private void DisposeAudio()
    {
        if (_audio is not null)
        {
            _audio.Dispose();
            _audio = null;
        }
        _bassBreath = 0;
        _energyBreath = 0;
    }

    private void DisposeVisualizer()
    {
        if (_visualizer is not null)
        {
            _visualizer.Dispose();
            _visualizer = null;
        }
    }

    private void DisposeStripsOnly()
    {
        _staticCacheValid = false;
        foreach (var st in _strips)
            st.Dispose();
        _strips.Clear();
    }

    private void DisposeBorderGpuResources()
    {
        DisposeStripsOnly();
        if (_gpu is not null)
        {
            _gpu.Dispose();
            _gpu = null;
        }
    }
}
