using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LiquidNook.Modules.Neon;
using LiquidNook.Modules.Ripple;
using Microsoft.Win32;

namespace LiquidNook;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private WidgetState _state = new();
    private PomodoroService? _pomodoro;

    private MainWindow? _noteWindow;
    private AnalogClockWindow? _analogClockWindow;
    private ClockWindow? _clockWindow;
    private PerfWindow? _perfWindow;
    private DockWindow? _dockWindow;
    private CalendarWindow? _calendarWindow;
    private AquariumWindow? _aquariumWindow;
    private NeonBorderController? _neonController;
    private ClickRippleController? _clickRippleController;
    private TaskbarFocusPillWindow? _taskbarPillWindow;
    private FocusStatsWindow? _focusStatsWindow;
    private HubWindow? _hubWindow;

    private HwndSource? _trayHost;
    private DispatcherTimer? _ramTrimTimer;
    private DispatcherTimer? _periodicRamTrimTimer;
    private DispatcherTimer? _displayChangeDebounceTimer;
    private DispatcherTimer? _desktopRepinTimer;
    private int _desktopRepinAttemptsRemaining;
    private DispatcherTimer? _saveDebounceTimer;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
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

    private WinEventDelegate? _foregroundEventProc;
    private IntPtr _widgetForegroundHook;

    private bool _f9FocusOverrideActive;
    private bool _f9AutoEnabledNeon;

    public static App? Instance => Current as App;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Enable .NET Multicore JIT Profile Optimization for 40-60% faster cold boot on Windows startup
        EnableMulticoreJitProfile();

        _singleInstanceMutex = new Mutex(true, "LiquidNook_SingleInstance_Mutex_v1", out bool createdNew);
        if (!createdNew)
        {
            // Second launch (e.g. clicking Liquid Nook icon on Desktop / Start Menu / Dock) -> open Hub on live instance!
            NativeInterop.BroadcastOpenHubSignal();
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // 1. Show ultra-lightweight Liquid Glass Startup Pill IMMEDIATELY so user feels instant responsiveness
        var splash = new StartupSplashWindow();
        splash.Show();

        // 2. Load persisted state & pre-warm pinned Dock icons on background threads immediately
        _state = StorageService.Load();
        StorageService.SuppressProfileSnapshot = true;

        // First launch right after installer: collect all Desktop apps/shortcuts/files/folders into Liquid Dock & hide Desktop icons
        if (DesktopImportService.ConsumePendingInstallImportFlag(e.Args))
        {
            DesktopImportService.ImportAllDesktopItemsToDock(
                _state,
                hideDesktopIcons: true,
                prioritizeImportedOnFreshInstall: true);
        }

        _state.MigrateAndEnsureHarmoniousLayout();
        StorageService.SuppressProfileSnapshot = false;
        StorageService.Save(_state);

        _pomodoro = new PomodoroService(_state);
        _pomodoro.StateChanged += OnPomodoroStateChanged;
        _pomodoro.SessionCompleted += OnPomodoroSessionCompleted;

        if (_state.ShowDockWidget)
            AppIconService.PrewarmPinnedIconsInBackground(_state.DockApps);

        InitializeTrayHost();

        // Defer idle RAM trim to 4.5s after startup/settings changes; use non-blocking trim if Aquarium is live
        _ramTrimTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4.5) };
        _ramTrimTimer.Tick += (_, _) =>
        {
            _ramTrimTimer.Stop();
            if (_state.AquariumEnabled && _aquariumWindow is { IsVisible: true })
                NativeInterop.TrimWorkingSetOnly();
            else
                NativeInterop.TrimMemory();
        };

        // Periodic gentle working-set trim every 4 minutes (sub-ms, no GC stutter) to keep Task Manager RAM rock-bottom
        _periodicRamTrimTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(4) };
        _periodicRamTrimTimer.Tick += (_, _) => NativeInterop.TrimWorkingSetOnly();
        _periodicRamTrimTimer.Start();

        // Debounce OS display/monitor changes by 400ms so Windows finishes settling DPI & WorkArea
        _displayChangeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _displayChangeDebounceTimer.Tick += (_, _) =>
        {
            _displayChangeDebounceTimer.Stop();
            HandleDisplayTopologyChanged();
        };

        // Re-assert HWND_BOTTOM on desktop-pinned widgets after monitor switches finish settling
        _desktopRepinTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _desktopRepinTimer.Tick += (_, _) =>
        {
            EnsureDesktopWidgetsBehindApps();
            if (--_desktopRepinAttemptsRemaining <= 0)
                _desktopRepinTimer.Stop();
        };

        // Debounce rapid continuous writes (slider drags / window dragging) while discrete clicks flush immediately
        _saveDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            StorageService.Save(_state);
        };

        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
        SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;

        // 0% CPU hook: keeps widgets strictly below Windows/app notifications & foreground windows
        _foregroundEventProc = (_, _, _, _, _, _, _) => EnsureDesktopWidgetsBehindApps();
        _widgetForegroundHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _foregroundEventProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        // 3. Choreograph non-blocking staggered widget entrance so frames never freeze on boot
        _ = StartupWidgetsSmoothlyAsync(splash);
    }

    private static void EnableMulticoreJitProfile()
    {
        try
        {
            string jitDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiquidNook",
                "jit");
            Directory.CreateDirectory(jitDir);
            ProfileOptimization.SetProfileRoot(jitDir);
            ProfileOptimization.StartProfile("LiquidNook.Startup.profile");
        }
        catch
        {
            // Non-fatal if profile directory is unavailable
        }
    }

    private async Task StartupWidgetsSmoothlyAsync(StartupSplashWindow splash)
    {
        try
        {
            // Let splash render its first glossy frame smoothly
            await Dispatcher.Yield(DispatcherPriority.Render);
            await Task.Delay(50);

            int shownCount = 0;

            if (_state.ShowAnalogClockWidget)
            {
                splash.UpdateStatus("Đang hiển thị Đồng hồ...");
                _analogClockWindow ??= new AnalogClockWindow(_state, OnSettingsChanged, OpenHub, _pomodoro, OpenFocusStats);
                _analogClockWindow.Show();
                _analogClockWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_analogClockWindow);
                shownCount++;
                await Task.Delay(45);
            }

            if (_state.ShowCalendarWidget)
            {
                splash.UpdateStatus("Đang tải Google Calendar...");
                _calendarWindow ??= new CalendarWindow(_state, OnSettingsChanged, OpenHub);
                _calendarWindow.Show();
                _calendarWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_calendarWindow);
                shownCount++;
                await Task.Delay(45);
            }

            if (_state.ShowNoteWidget)
            {
                splash.UpdateStatus("Đang mở Notebook...");
                _noteWindow ??= new MainWindow(_state, OnSettingsChanged, OpenHub, ExitAll);
                _noteWindow.Show();
                _noteWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_noteWindow);
                shownCount++;
                await Task.Delay(45);
            }

            if (_state.ShowPerfWidget)
            {
                splash.UpdateStatus("Đang kết nối System Monitor...");
                _perfWindow ??= new PerfWindow(_state, OnSettingsChanged, OpenHub);
                _perfWindow.Show();
                _perfWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_perfWindow);
                shownCount++;
                await Task.Delay(45);
            }

            if (_state.ShowDockWidget)
            {
                splash.UpdateStatus("Đang khởi chạy Liquid Dock...");
                _dockWindow ??= new DockWindow(_state, OnSettingsChanged, OpenHub);
                _dockWindow.Show();
                _dockWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_dockWindow);
                shownCount++;
                await Task.Delay(45);
            }

            if (_state.ShowClockWidget)
            {
                _clockWindow ??= new ClockWindow(_state, OnSettingsChanged, OpenHub);
                _clockWindow.Show();
                _clockWindow.RefreshAppearance();
                WindowEntranceHelper.PlaySmoothEntrance(_clockWindow);
                shownCount++;
                await Task.Delay(35);
            }

            if (_state.AquariumEnabled)
            {
                splash.UpdateStatus("Đang thả cá Liquid Glass...");
                _aquariumWindow ??= new AquariumWindow(_state);
                _aquariumWindow.Show();
                _aquariumWindow.RefreshBounds();
                _aquariumWindow.RefreshSettings();
                _aquariumWindow.StartAquarium();
                shownCount++;
                await Task.Delay(35);
            }

            if (_state.PomodoroShowTaskbarPill && _pomodoro is not null)
            {
                _taskbarPillWindow ??= new TaskbarFocusPillWindow(_state, _pomodoro, OpenFocusStats, OpenHub);
                _taskbarPillWindow.Show();
                _taskbarPillWindow.RepositionOnTaskbar(force: true);
            }

            if (_state.NeonEnabled || _state.NeonMusicEnabled)
            {
                _neonController ??= new NeonBorderController(_state, _pomodoro, Dispatcher);
                _neonController.Start();
                shownCount++;
            }

            if (_state.ClickRippleEnabled)
            {
                _clickRippleController ??= new ClickRippleController(_state, Dispatcher, GetLiveNeonColorsForRipple);
                _clickRippleController.Start();
            }

            if (shownCount == 0)
            {
                OpenHub();
            }

            splash.UpdateStatus("Sẵn sàng!");
            EnsureDesktopWidgetsBehindApps();
            await Task.Delay(140);
        }
        finally
        {
            splash.DismissSmoothly();
            _ramTrimTimer?.Start();
        }
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => ScheduleDisplayTopologyRefresh());
    }

    private void SystemEvents_SessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _aquariumWindow?.SetSessionLocked(true);
                _neonController?.SetSessionLocked(true);
                _clickRippleController?.SetSessionLocked(true);
                _analogClockWindow?.StopTimer();
                _clockWindow?.StopTimer();
                _perfWindow?.StopTimer();
                _taskbarPillWindow?.StopTimer();
                NativeInterop.TrimMemory();
            });
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _aquariumWindow?.SetSessionLocked(false);
                _neonController?.SetSessionLocked(false);
                _clickRippleController?.SetSessionLocked(false);
                if (_analogClockWindow is { IsVisible: true }) _analogClockWindow.StartTimer();
                if (_clockWindow is { IsVisible: true }) _clockWindow.StartTimer();
                if (_perfWindow is { IsVisible: true }) _perfWindow.StartTimer();
                if (_taskbarPillWindow is { IsVisible: true }) _taskbarPillWindow.StartTimer();
            });
        }
    }

    private void ScheduleDisplayTopologyRefresh()
    {
        // Immediately push desktop-pinned widgets behind running apps so they don't jump on top while Windows switches displays
        EnsureDesktopWidgetsBehindApps();
        _displayChangeDebounceTimer?.Stop();
        _displayChangeDebounceTimer?.Start();
    }

    private void ScheduleDesktopRepinAfterDisplaySwitch()
    {
        EnsureDesktopWidgetsBehindApps();
        _desktopRepinAttemptsRemaining = 3; // Re-verify at +450ms, +900ms, +1350ms as Windows DWM finishes settling 2-monitor layout
        _desktopRepinTimer?.Stop();
        _desktopRepinTimer?.Start();
    }

    private void EnsureDesktopWidgetsBehindApps()
    {
        if (_state.PinMode == PinMode.Desktop)
        {
            SendWindowToDesktopBottomIfVisible(_noteWindow);
            SendWindowToDesktopBottomIfVisible(_analogClockWindow);
            SendWindowToDesktopBottomIfVisible(_clockWindow);
            SendWindowToDesktopBottomIfVisible(_perfWindow);
            SendWindowToDesktopBottomIfVisible(_calendarWindow);
            SendWindowToDesktopBottomIfVisible(_dockWindow);
        }
        else if (_state.PinMode == PinMode.AlwaysOnTop)
        {
            // Keep AlwaysOnTop widgets above normal apps but strictly BELOW Windows & app notification popups
            PlaceWidgetBelowNotificationsIfVisible(_noteWindow);
            PlaceWidgetBelowNotificationsIfVisible(_analogClockWindow);
            PlaceWidgetBelowNotificationsIfVisible(_clockWindow);
            PlaceWidgetBelowNotificationsIfVisible(_perfWindow);
            PlaceWidgetBelowNotificationsIfVisible(_calendarWindow);
            PlaceWidgetBelowNotificationsIfVisible(_dockWindow);
        }

        if (_state.AquariumLayer == AquariumLayerMode.Background)
        {
            SendWindowToDesktopBottomIfVisible(_aquariumWindow);
        }
    }

    private static void SendWindowToDesktopBottomIfVisible(Window? win)
    {
        if (win is not { IsVisible: true }) return;
        IntPtr hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd != IntPtr.Zero)
            NativeInterop.SendToDesktopBottom(hwnd);
    }

    private static void PlaceWidgetBelowNotificationsIfVisible(Window? win)
    {
        if (win is not { IsVisible: true }) return;
        IntPtr hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd != IntPtr.Zero)
            NativeInterop.PlaceAboveNormalAppsBelowNotifications(hwnd);
    }

    private void HandleDisplayTopologyChanged()
    {
        var topology = DisplayProfileService.DetectTopology();
        bool isBrandNewProfile = !_state.LayoutProfiles.ContainsKey(topology.ProfileKey);

        StorageService.SuppressProfileSnapshot = true;
        try
        {
            _state.ActivateProfileForTopology(topology, savePrevious: true);
            ApplyActiveProfileToAllWindows(centerDockHorizontally: isBrandNewProfile && topology.MonitorCount == 1);
            _hubWindow?.SyncFromState();
        }
        finally
        {
            StorageService.SuppressProfileSnapshot = false;
        }

        StorageService.Save(_state);
    }

    private void ApplyActiveProfileToAllWindows(bool centerDockHorizontally)
    {
        _noteWindow?.ApplyBounds();
        _analogClockWindow?.ApplyBounds();
        _clockWindow?.ApplyBounds();
        _perfWindow?.ApplyBounds();
        _calendarWindow?.ApplyBounds();

        if (_dockWindow is not null)
        {
            _dockWindow.CloseDrawerIfOpen();
            _dockWindow.RefreshAppearance();
            _dockWindow.ApplyBounds(centerOnSinglePreset: centerDockHorizontally);
        }

        if (_aquariumWindow is not null && _aquariumWindow.IsVisible)
        {
            _aquariumWindow.RefreshBounds();
        }

        if (_neonController is { IsActive: true })
        {
            _neonController.RefreshBounds();
        }

        _taskbarPillWindow?.RepositionOnTaskbar(force: true);
        ScheduleDesktopRepinAfterDisplaySwitch();
    }

    private void InitializeTrayHost()
    {
        var p = new HwndSourceParameters("LiquidNookTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _trayHost = new HwndSource(p);
        _trayHost.AddHook(TrayWndProc);
        NativeInterop.AddTrayIcon(_trayHost.Handle, "Liquid Nook — Nhấp để mở bảng quản lý Widget");
        NativeInterop.RegisterHotKey(_trayHost.Handle, NativeInterop.HOTKEY_ID_NEON_F10, NativeInterop.MOD_NOREPEAT, NativeInterop.VK_F10);
        NativeInterop.RegisterHotKey(_trayHost.Handle, NativeInterop.HOTKEY_ID_FOCUS_F9, NativeInterop.MOD_NOREPEAT, NativeInterop.VK_F9);
    }

    private IntPtr TrayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_TRAYICON)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == NativeInterop.WM_LBUTTONUP || mouseMsg == NativeInterop.WM_RBUTTONUP)
            {
                OpenHub();
            }
        }
        else if (msg == NativeInterop.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == NativeInterop.HOTKEY_ID_NEON_F10)
            {
                handled = true;
                Dispatcher.BeginInvoke(ToggleNeonViaHotkey);
            }
            else if (id == NativeInterop.HOTKEY_ID_FOCUS_F9)
            {
                handled = true;
                Dispatcher.BeginInvoke(ToggleFocusModeViaHotkey);
            }
        }
        else if (msg == NativeInterop.WM_LIQUIDNOOK_OPENHUB && NativeInterop.WM_LIQUIDNOOK_OPENHUB != 0)
        {
            handled = true;
            Dispatcher.BeginInvoke(OpenHub);
        }
        else if (msg == DisplayProfileService.WM_DISPLAYCHANGE)
        {
            ScheduleDisplayTopologyRefresh();
        }
        return IntPtr.Zero;
    }

    private void ToggleNeonViaHotkey()
    {
        _state.NeonEnabled = !_state.NeonEnabled;
        if (!_state.NeonEnabled)
        {
            _f9AutoEnabledNeon = false;
        }
        OnSettingsChanged();
        FlushStateNow();
        _hubWindow?.SyncFromState();
    }

    private void ToggleFocusModeViaHotkey()
    {
        if (_pomodoro is null) return;

        if (!_pomodoro.IsFocusPhase)
        {
            // Enter Focus Mode: start Pomodoro Focus + enable calm Focus Static LED border
            _f9AutoEnabledNeon = !_state.NeonEnabled;
            _f9FocusOverrideActive = true;
            _state.NeonEnabled = true;
            _pomodoro.StartFocus();
            OnSettingsChanged();
            _neonController?.SetFocusOverride(true);
            FlushStateNow();
            _hubWindow?.SyncFromState();
        }
        else
        {
            // Exit Focus Mode: stop Pomodoro (recording elapsed focus minutes) & restore Neon state
            _f9FocusOverrideActive = false;
            _neonController?.SetFocusOverride(false);
            if (_f9AutoEnabledNeon)
            {
                _state.NeonEnabled = false;
                _f9AutoEnabledNeon = false;
            }
            _pomodoro.StopAndReset(recordEarlyFocus: true);
            OnSettingsChanged();
            FlushStateNow();
            _hubWindow?.SyncFromState();
        }
    }

    public void FlushStateNow()
    {
        _saveDebounceTimer?.Stop();
        StorageService.Save(_state);
    }

    private void OnSettingsChanged()
    {
        SyncAllWidgets();
        _saveDebounceTimer?.Stop();
        _saveDebounceTimer?.Start();
        _ramTrimTimer?.Stop();
        _ramTrimTimer?.Start();
    }

    private void SyncAllWidgets()
    {
        // 1. Writing Nook Note Widget
        if (_state.ShowNoteWidget)
        {
            bool wasHidden = _noteWindow is null || !_noteWindow.IsVisible;
            _noteWindow ??= new MainWindow(_state, OnSettingsChanged, OpenHub, ExitAll);
            if (!_noteWindow.IsVisible) _noteWindow.Show();
            _noteWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_noteWindow);
        }
        else if (_noteWindow is not null)
        {
            _noteWindow.ForceSaveNow();
            _noteWindow.Close();
            _noteWindow = null;
        }

        // 2. Luxury Round Analog Clock Widget
        if (_state.ShowAnalogClockWidget)
        {
            bool wasHidden = _analogClockWindow is null || !_analogClockWindow.IsVisible;
            _analogClockWindow ??= new AnalogClockWindow(_state, OnSettingsChanged, OpenHub, _pomodoro, OpenFocusStats);
            if (!_analogClockWindow.IsVisible)
            {
                _analogClockWindow.Show();
                _analogClockWindow.StartTimer();
            }
            _analogClockWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_analogClockWindow);
        }
        else if (_analogClockWindow is not null)
        {
            _analogClockWindow.StopTimer();
            _analogClockWindow.Close();
            _analogClockWindow = null;
        }

        // 3. Liquid Glass 7-Segment Digital Clock Widget
        if (_state.ShowClockWidget)
        {
            bool wasHidden = _clockWindow is null || !_clockWindow.IsVisible;
            _clockWindow ??= new ClockWindow(_state, OnSettingsChanged, OpenHub);
            if (!_clockWindow.IsVisible)
            {
                _clockWindow.Show();
                _clockWindow.StartTimer();
            }
            _clockWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_clockWindow);
        }
        else if (_clockWindow is not null)
        {
            _clockWindow.StopTimer();
            _clockWindow.Close();
            _clockWindow = null;
        }

        // 4. Minimalist System Telemetry Widget (CPU, RAM, Uptime)
        if (_state.ShowPerfWidget)
        {
            bool wasHidden = _perfWindow is null || !_perfWindow.IsVisible;
            _perfWindow ??= new PerfWindow(_state, OnSettingsChanged, OpenHub);
            if (!_perfWindow.IsVisible)
            {
                _perfWindow.Show();
                _perfWindow.StartTimer();
            }
            _perfWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_perfWindow);
        }
        else if (_perfWindow is not null)
        {
            _perfWindow.StopTimer();
            _perfWindow.Close();
            _perfWindow = null;
        }

        // 5. App Launcher (Liquid Dock) Widget
        if (_state.ShowDockWidget)
        {
            bool wasHidden = _dockWindow is null || !_dockWindow.IsVisible;
            _dockWindow ??= new DockWindow(_state, OnSettingsChanged, OpenHub);
            if (!_dockWindow.IsVisible) _dockWindow.Show();
            _dockWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_dockWindow);
        }
        else if (_dockWindow is not null)
        {
            _dockWindow.CloseDrawerIfOpen();
            _dockWindow.Close();
            _dockWindow = null;
            AppIconService.ClearAllCache();
        }

        // 6. Google Calendar (Liquid Glass) Widget
        if (_state.ShowCalendarWidget)
        {
            bool wasHidden = _calendarWindow is null || !_calendarWindow.IsVisible;
            _calendarWindow ??= new CalendarWindow(_state, OnSettingsChanged, OpenHub);
            if (!_calendarWindow.IsVisible) _calendarWindow.Show();
            _calendarWindow.RefreshAppearance();
            if (wasHidden) WindowEntranceHelper.PlaySmoothEntrance(_calendarWindow);
        }
        else if (_calendarWindow is not null)
        {
            _calendarWindow.StopTimers();
            _calendarWindow.Close();
            _calendarWindow = null;
        }

        // 7. Aquarium Mode (Liquid Glass Fish Overlay) — Close & release giant layered buffer when disabled!
        if (_state.AquariumEnabled)
        {
            _aquariumWindow ??= new AquariumWindow(_state);
            if (!_aquariumWindow.IsVisible)
            {
                _aquariumWindow.Show();
                _aquariumWindow.RefreshBounds();
                _aquariumWindow.RefreshSettings();
                _aquariumWindow.StartAquarium();
            }
            else
            {
                _aquariumWindow.RefreshSettings();
            }
        }
        else if (_aquariumWindow is not null)
        {
            _aquariumWindow.StopAquarium();
            _aquariumWindow.Close();
            _aquariumWindow = null;
            AquariumSpeciesRenderer.ClearCache();
        }

        // 8. Pomodoro Taskbar Mini Pill & Screen Edge Progress Bar
        if (_state.PomodoroShowTaskbarPill && _pomodoro is not null)
        {
            _taskbarPillWindow ??= new TaskbarFocusPillWindow(_state, _pomodoro, OpenFocusStats, OpenHub);
            if (!_taskbarPillWindow.IsVisible) _taskbarPillWindow.Show();
            _taskbarPillWindow.RefreshDisplay();
            _taskbarPillWindow.RepositionOnTaskbar(force: true);
        }
        else if (_taskbarPillWindow is not null)
        {
            _taskbarPillWindow.StopTimer();
            _taskbarPillWindow.Close();
            _taskbarPillWindow = null;
        }

        _analogClockWindow?.UpdatePomodoroVisuals();

        // 9. Neon Border & Independent Taskbar Music LED (modules/neon, ported from FocusLED)
        // Release ALL hooks, timers, strips & WASAPI completely when both are disabled
        if (_state.NeonEnabled || _state.NeonMusicEnabled)
        {
            if (_neonController is null)
            {
                _neonController = new NeonBorderController(_state, _pomodoro, Dispatcher);
                if (_f9FocusOverrideActive) _neonController.SetFocusOverride(true);
                _neonController.Start();
            }
            else if (!_neonController.IsActive)
            {
                _neonController.SetFocusOverride(_f9FocusOverrideActive);
                _neonController.Start();
            }
            else
            {
                _neonController.SetFocusOverride(_f9FocusOverrideActive);
                _neonController.RefreshSettings();
            }
        }
        else if (_neonController is not null)
        {
            _neonController.Dispose();
            _neonController = null;
        }

        // 10. Event-driven Liquid Glass Click Ripple (modules/ripple; ~0% CPU when idle, unhooked when disabled)
        if (_state.ClickRippleEnabled)
        {
            _clickRippleController ??= new ClickRippleController(_state, Dispatcher, GetLiveNeonColorsForRipple);
            if (!_clickRippleController.IsActive)
                _clickRippleController.Start();
        }
        else if (_clickRippleController is not null)
        {
            _clickRippleController.Dispose();
            _clickRippleController = null;
        }

        if (!_state.ShowNoteWidget && !_state.ShowAnalogClockWidget && !_state.ShowClockWidget &&
            !_state.ShowPerfWidget && !_state.ShowDockWidget && !_state.ShowCalendarWidget &&
            !_state.AquariumEnabled && !_state.NeonEnabled && !_state.NeonMusicEnabled)
        {
            OpenHub();
        }
    }

    private (System.Windows.Media.Color ColorA, System.Windows.Media.Color ColorB)? GetLiveNeonColorsForRipple()
    {
        if (_neonController is { IsActive: true } && _state.NeonEnabled)
            return _neonController.GetCurrentDisplayColors();
        return null;
    }

    private void OnPomodoroStateChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_f9FocusOverrideActive && _pomodoro is { IsFocusPhase: false })
            {
                _f9FocusOverrideActive = false;
                _neonController?.SetFocusOverride(false);
                if (_f9AutoEnabledNeon)
                {
                    _state.NeonEnabled = false;
                    _f9AutoEnabledNeon = false;
                    SyncAllWidgets();
                    FlushStateNow();
                    _hubWindow?.SyncFromState();
                }
            }
        });
    }

    private void OnPomodoroSessionCompleted(bool wasFocus, int loggedMinutes)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _analogClockWindow?.PlayFocusCompletedEffect();

            if (_aquariumWindow is { IsVisible: true })
            {
                _aquariumWindow.TriggerFocusCelebration(_analogClockWindow?.GetCenterScreenPixels());
            }

            if (_trayHost is not null && _pomodoro is not null)
            {
                if (wasFocus)
                {
                    int today = _pomodoro.GetTodayFocusMinutes();
                    NativeInterop.ShowTrayNotification(
                        _trayHost.Handle,
                        "🍅 Hoàn thành phiên Tập trung!",
                        $"Đã cộng +{loggedMinutes} phút • Hôm nay: {today}/{_state.PomodoroDailyGoalMinutes}p. Nghỉ ngắn {_state.PomodoroBreakMinutes}p nhé!",
                        playSound: _state.PomodoroSoundEnabled);
                }
                else
                {
                    NativeInterop.ShowTrayNotification(
                        _trayHost.Handle,
                        "☕ Hết giờ nghỉ ngắn!",
                        "Sẵn sàng quay lại phiên tập trung tiếp theo.",
                        playSound: _state.PomodoroSoundEnabled);
                }
            }
        });
    }

    public void OpenFocusStats()
    {
        if (_pomodoro is null) return;
        if (_focusStatsWindow is null)
        {
            _focusStatsWindow = new FocusStatsWindow(_state, _pomodoro, OnSettingsChanged);
            _focusStatsWindow.Closed += (_, _) =>
            {
                FlushStateNow();
                _focusStatsWindow = null;
                EnsureDesktopWidgetsBehindApps();
                NativeInterop.TrimWorkingSetOnly();
            };
        }
        _focusStatsWindow.RefreshAllStats();
        if (!_focusStatsWindow.IsVisible) _focusStatsWindow.Show();
        _focusStatsWindow.Activate();
    }

    public void OpenHub()
    {
        if (_hubWindow is null)
        {
            _hubWindow = new HubWindow(_state, OnSettingsChanged, RequestResetLayout, ExitAll, OpenFocusStats);
            _hubWindow.Closed += (_, _) =>
            {
                FlushStateNow();
                _hubWindow = null;
                EnsureDesktopWidgetsBehindApps();
                NativeInterop.TrimMemory();
            };
        }
        _hubWindow.SyncFromState();
        if (!_hubWindow.IsVisible) _hubWindow.Show();
        if (_hubWindow.WindowState == WindowState.Minimized)
            _hubWindow.WindowState = WindowState.Normal;
        _hubWindow.Activate();
        _hubWindow.Topmost = true;
        _hubWindow.Topmost = false;
        _hubWindow.Focus();
    }

    public void RequestResetLayout()
    {
        var topology = DisplayProfileService.DetectTopology();
        StorageService.SuppressProfileSnapshot = true;
        try
        {
            _state.ResetCurrentProfileToPreset();
            ApplyActiveProfileToAllWindows(centerDockHorizontally: topology.MonitorCount == 1);
            _hubWindow?.SyncFromState();
        }
        finally
        {
            StorageService.SuppressProfileSnapshot = false;
        }
        StorageService.Save(_state);
    }

    private void ExitAll()
    {
        FlushAndCleanup();
        Shutdown();
    }

    private void FlushAndCleanup()
    {
        SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
        if (_widgetForegroundHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_widgetForegroundHook); } catch { }
            _widgetForegroundHook = IntPtr.Zero;
        }
        _displayChangeDebounceTimer?.Stop();
        _desktopRepinTimer?.Stop();
        _saveDebounceTimer?.Stop();
        _ramTrimTimer?.Stop();
        _periodicRamTrimTimer?.Stop();

        _noteWindow?.ForceSaveNow();
        _analogClockWindow?.StopTimer();
        _clockWindow?.StopTimer();
        _perfWindow?.StopTimer();
        _dockWindow?.CloseDrawerIfOpen();
        _calendarWindow?.StopTimers();
        _aquariumWindow?.StopAquarium();
        _neonController?.Dispose();
        _neonController = null;
        _clickRippleController?.Dispose();
        _clickRippleController = null;
        _taskbarPillWindow?.StopTimer();
        _pomodoro?.FlushAndStopForExit();
        GoogleCalendarService.FlushPendingSavesSync();
        StorageService.SaveSync(_state);

        if (_trayHost is not null)
        {
            NativeInterop.UnregisterHotKey(_trayHost.Handle, NativeInterop.HOTKEY_ID_NEON_F10);
            NativeInterop.UnregisterHotKey(_trayHost.Handle, NativeInterop.HOTKEY_ID_FOCUS_F9);
            NativeInterop.RemoveTrayIcon(_trayHost.Handle);
            _trayHost.Dispose();
            _trayHost = null;
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        FlushAndCleanup();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        FlushAndCleanup();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
