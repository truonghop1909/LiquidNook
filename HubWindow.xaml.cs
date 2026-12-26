using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using LiquidNook.Modules.Neon;
using LiquidNook.Modules.Ripple;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

public partial class HubWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onChanged;
    private readonly Action _onResetLayout;
    private readonly Action _onExit;
    private readonly Action? _onOpenFocusStats;
    private bool _isSyncing;

    public HubWindow(WidgetState state, Action onChanged, Action onResetLayout, Action onExit, Action? onOpenFocusStats = null)
    {
        _isSyncing = true;
        _state = state;
        _onChanged = onChanged;
        _onResetLayout = onResetLayout;
        _onExit = onExit;
        _onOpenFocusStats = onOpenFocusStats;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeInterop.ApplyWin11Frame(hwnd);
            NativeInterop.SetBlurEffect(hwnd, NativeInterop.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND, 0x8C101828);
        };

        Activated += (_, _) => SyncFromState();
        Deactivated += (_, _) => StorageService.Save(_state);
        SyncFromState();
    }

    private void ApplyAndSaveImmediately()
    {
        _onChanged();
        App.Instance?.FlushStateNow();
        StorageService.Save(_state);
        UpdateSidebarIndicators();
        ShowSavedBadge();
    }

    private void ShowSavedBadge()
    {
        if (RamInfoText is null) return;
        using var proc = Process.GetCurrentProcess();
        double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        RamInfoText.Text = $"✓ Đã lưu • RAM: {wsMb:0.0} MB";
    }

    public void SyncFromState()
    {
        _isSyncing = true;
        ToggleNote.IsChecked = _state.ShowNoteWidget;
        ToggleAnalogClock.IsChecked = _state.ShowAnalogClockWidget;
        ToggleClock.IsChecked = _state.ShowClockWidget;
        TogglePerf.IsChecked = _state.ShowPerfWidget;
        ToggleDock.IsChecked = _state.ShowDockWidget;
        ToggleCalendar.IsChecked = _state.ShowCalendarWidget;
        ToggleAllowMove.IsChecked = _state.AllowMove;
        ToggleAutoStart.IsChecked = StartupService.IsAutoStartEnabled();
        ToggleHideDesktopIcons.IsChecked = !DesktopImportService.AreDesktopIconsVisible();
        UserNameBox.Text = _state.UserName;

        ThemeLiquidClear.IsChecked = _state.Theme == GlassTheme.LiquidClear;
        ThemeClearFrost.IsChecked = _state.Theme == GlassTheme.ClearFrost;
        ThemeMidnight.IsChecked = _state.Theme == GlassTheme.MidnightGlass;
        ThemeChampagne.IsChecked = _state.Theme == GlassTheme.WarmChampagne;
        ThemeOcean.IsChecked = _state.Theme == GlassTheme.OceanMist;

        PinDesktop.IsChecked = _state.PinMode == PinMode.Desktop;
        PinTop.IsChecked = _state.PinMode == PinMode.AlwaysOnTop;
        PinNormal.IsChecked = _state.PinMode == PinMode.Normal;

        // Aquarium settings
        ToggleAquarium.IsChecked = _state.AquariumEnabled;
        AquariumLayerBg.IsChecked = _state.AquariumLayer == AquariumLayerMode.Background;
        AquariumLayerTop.IsChecked = _state.AquariumLayer == AquariumLayerMode.AlwaysOnTop;

        SyncSpeciesCheckboxes();

        AquariumFpsEco.IsChecked = _state.AquariumFpsMode == AquariumFpsMode.Eco24;
        AquariumFpsBalanced.IsChecked = _state.AquariumFpsMode == AquariumFpsMode.Balanced30;
        AquariumFpsSmooth.IsChecked = (int)_state.AquariumFpsMode >= 45;

        SliderFishCount.Value = Math.Clamp(_state.AquariumFishCount, 3, 24);
        FishCountValueText.Text = $"{(int)SliderFishCount.Value}";

        SliderFishSpeed.Value = Math.Clamp(_state.AquariumSpeed, 0.4, 2.0);
        FishSpeedValueText.Text = $"{SliderFishSpeed.Value:0.0}×";

        SliderFishOpacity.Value = Math.Clamp(_state.AquariumOpacity, 0.2, 1.0);
        FishOpacityValueText.Text = $"{(int)Math.Round(SliderFishOpacity.Value * 100)}%";

        ToggleAquariumWaterTint.IsChecked = _state.AquariumWaterTint;
        ToggleAquariumSeabed.IsChecked = _state.AquariumSeabed;
        ToggleAquariumFeed.IsChecked = _state.AquariumFeedEnabled;
        ToggleAquariumSmartPause.IsChecked = _state.AquariumSmartPauseFullscreen;

        // Pomodoro settings
        TogglePomodoroTaskbarPill.IsChecked = _state.PomodoroShowTaskbarPill;
        TogglePomodoroSound.IsChecked = _state.PomodoroSoundEnabled;

        // Click Ripple (modules/ripple)
        ToggleClickRipple.IsChecked = _state.ClickRippleEnabled;
        ToggleClickRippleRightClick.IsChecked = _state.ClickRippleRightClick;
        ClickRippleModeGlass.IsChecked = _state.ClickRippleColorMode == ClickRippleColorMode.GlassWhite;
        ClickRippleModeNeon.IsChecked = _state.ClickRippleColorMode == ClickRippleColorMode.SyncNeon;
        ClickRippleModeCustom.IsChecked = _state.ClickRippleColorMode == ClickRippleColorMode.CustomHex;

        SliderClickRippleSize.Value = Math.Clamp(_state.ClickRippleSizePx, ClickRippleController.MinSizePx, ClickRippleController.MaxSizePx);
        ClickRippleSizeValueText.Text = $"{(int)Math.Round(SliderClickRippleSize.Value)}px";

        SliderClickRippleOpacity.Value = Math.Clamp(_state.ClickRippleOpacity, ClickRippleController.MinOpacity, ClickRippleController.MaxOpacity);
        ClickRippleOpacityValueText.Text = $"{(int)Math.Round(SliderClickRippleOpacity.Value * 100)}%";

        SyncClickRippleConditionalPanels();
        BuildClickRippleColorSwatches();
        SyncClickRippleColorHexControls();

        // Neon Border (Luxury Car Ambient Light) settings
        ToggleNeonEnabled.IsChecked = _state.NeonEnabled;
        NeonModeSlowRgb.IsChecked = _state.NeonMode == NeonBorderMode.SlowRgb;
        NeonModeSoftStatic.IsChecked = _state.NeonMode == NeonBorderMode.SoftStatic;
        NeonModeMusic.IsChecked = _state.NeonMode == NeonBorderMode.MusicReactive;
        ToggleNeonLinkPomodoro.IsChecked = _state.NeonLinkPomodoro;

        SliderNeonThickness.Value = Math.Clamp(_state.NeonThickness, NeonBorderRenderer.MinCoreThicknessPx, NeonBorderRenderer.MaxCoreThicknessPx);
        NeonThicknessValueText.Text = $"{SliderNeonThickness.Value:0.0}px";

        SliderNeonGlowSpread.Value = Math.Clamp(_state.NeonGlowSpread, NeonBorderRenderer.MinGlowSpreadPx, NeonBorderRenderer.MaxGlowSpreadPx);
        NeonGlowSpreadValueText.Text = $"{(int)Math.Round(SliderNeonGlowSpread.Value)}px";

        SliderNeonInnerRadius.Value = Math.Clamp(_state.NeonInnerRadius, 0.0, 24.0);
        NeonInnerRadiusValueText.Text = $"{(int)Math.Round(SliderNeonInnerRadius.Value)}px";

        SliderNeonOpacity.Value = Math.Clamp(_state.NeonOpacity, 0.20, 1.0);
        NeonOpacityValueText.Text = $"{(int)Math.Round(SliderNeonOpacity.Value * 100)}%";

        SliderNeonRgbSpeed.Value = Math.Clamp(_state.NeonRgbSpeed, 0.3, 2.0);
        NeonRgbSpeedValueText.Text = $"{SliderNeonRgbSpeed.Value:0.0}×";

        SliderNeonBorderMusicSens.Value = Math.Clamp(_state.NeonBorderMusicSensitivity, 0.5, 2.5);
        NeonBorderMusicSensValueText.Text = $"{SliderNeonBorderMusicSens.Value:0.00}×";
        NeonBorderMusicCycle.IsChecked = _state.NeonBorderMusicCyclePresets;
        NeonBorderMusicHold.IsChecked = !_state.NeonBorderMusicCyclePresets;

        // Independent Taskbar Music LED settings
        ToggleNeonMusicEnabled.IsChecked = _state.NeonMusicEnabled;
        NeonMusicColorRgb.IsChecked = _state.NeonMusicUseRgb;
        NeonMusicColorFixed.IsChecked = !_state.NeonMusicUseRgb;

        SliderNeonMusicOpacity.Value = Math.Clamp(_state.NeonMusicOpacity, 0.20, 1.0);
        NeonMusicOpacityValueText.Text = $"{(int)Math.Round(SliderNeonMusicOpacity.Value * 100)}%";

        SliderNeonMusicSensitivity.Value = Math.Clamp(_state.NeonMusicSensitivity, 0.5, 3.0);
        NeonMusicSensitivityValueText.Text = $"{SliderNeonMusicSensitivity.Value:0.00}×";

        SliderNeonVizOffsetX.Value = Math.Clamp(_state.NeonVizOffsetX, 0, 1500);
        NeonVizOffsetXValueText.Text = $"{(int)SliderNeonVizOffsetX.Value}px";

        SliderNeonVizWidth.Value = Math.Clamp(_state.NeonVizWidth, 100, 500);
        NeonVizWidthValueText.Text = $"{(int)SliderNeonVizWidth.Value}px";

        SyncNeonConditionalPanels();
        BuildNeonLuxuryPresets();
        SyncNeonColorHexControls();
        BuildNeonMusicColorSwatches();
        SyncNeonMusicColorHexControls();

        var topology = DisplayProfileService.DetectTopology();
        int profileCount = _state.LayoutProfiles.Count;
        ActiveProfileText.Text = $"{topology.FriendlyName} ({profileCount} profile)";

        UpdateSidebarIndicators();
        UpdateRamLabel();
        _isSyncing = false;
    }

    private void UpdateSidebarIndicators()
    {
        int widgetCount =
            (_state.ShowNoteWidget ? 1 : 0) +
            (_state.ShowAnalogClockWidget ? 1 : 0) +
            (_state.ShowClockWidget ? 1 : 0) +
            (_state.ShowPerfWidget ? 1 : 0) +
            (_state.ShowDockWidget ? 1 : 0) +
            (_state.ShowCalendarWidget ? 1 : 0);

        if (BadgeWidgetCount is not null)
            BadgeWidgetCount.Text = $"{widgetCount}/6";

        var onBrush = new SolidColorBrush(WpfColor.FromRgb(0x34, 0xD3, 0x99));
        var offBrush = new SolidColorBrush(WpfColor.FromArgb(0x3E, 0xFF, 0xFF, 0xFF));

        if (DotNeon is not null) DotNeon.Fill = _state.NeonEnabled ? onBrush : offBrush;
        if (DotMusicLed is not null) DotMusicLed.Fill = _state.NeonMusicEnabled ? onBrush : offBrush;
        if (DotAquarium is not null) DotAquarium.Fill = _state.AquariumEnabled ? onBrush : offBrush;
        if (DotPomodoro is not null) DotPomodoro.Fill = _state.PomodoroShowTaskbarPill ? onBrush : offBrush;
    }

    private void NavTab_Click(object sender, RoutedEventArgs e)
    {
        PageWidgets.Visibility = NavWidgets.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageNeon.Visibility = NavNeon.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageMusicLed.Visibility = NavMusicLed.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAquarium.Visibility = NavAquarium.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PagePomodoro.Visibility = NavPomodoro.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = NavSystem.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavNeon.IsChecked == true)
        {
            PageTitleText.Text = "Viền Neon (Luxury Ambient Light)";
            PageSubtitleText.Text = "Tràn viền ngoài vuông – bo góc trong, 6 bảng màu Dual-Tone & liên kết Pomodoro";
        }
        else if (NavMusicLed.IsChecked == true)
        {
            PageTitleText.Text = "LED Theo Nhạc (Taskbar Visualizer)";
            PageSubtitleText.Text = "Thanh 20 cột LED nhảy theo âm thanh hệ thống trên Taskbar màn trái";
        }
        else if (NavAquarium.IsChecked == true)
        {
            PageTitleText.Text = "Bể cá (Aquarium Mode)";
            PageSubtitleText.Text = "Tùy chỉnh loài cá, tốc độ bơi, hiệu ứng nước & tiết kiệm pin";
        }
        else if (NavPomodoro.IsChecked == true)
        {
            PageTitleText.Text = "Pomodoro & Tập trung";
            PageSubtitleText.Text = "Quản lý đồng hồ tập trung, Pill Taskbar và thống kê mục tiêu ngày";
        }
        else if (NavSystem.IsChecked == true)
        {
            PageTitleText.Text = "Giao diện & Hệ thống";
            PageSubtitleText.Text = "Phong cách Liquid Glass, chế độ ghim, khởi động cùng Windows & bố cục";
        }
        else
        {
            PageTitleText.Text = "Widgets trên màn hình";
            PageSubtitleText.Text = "Bật hoặc tắt nhanh từng widget hiển thị trên desktop";
        }

        ContentScrollViewer?.ScrollToTop();
    }

    private void UpdateRamLabel()
    {
        using var proc = Process.GetCurrentProcess();
        double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        RamInfoText.Text = $"RAM: {wsMb:0.0} MB";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void WidgetToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.ShowNoteWidget = ToggleNote.IsChecked == true;
        _state.ShowAnalogClockWidget = ToggleAnalogClock.IsChecked == true;
        _state.ShowClockWidget = ToggleClock.IsChecked == true;
        _state.ShowPerfWidget = TogglePerf.IsChecked == true;
        _state.ShowDockWidget = ToggleDock.IsChecked == true;
        _state.ShowCalendarWidget = ToggleCalendar.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void UserNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing) return;
        _state.UserName = UserNameBox.Text;
        _onChanged();
    }

    private void ThemeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        if (ThemeLiquidClear.IsChecked == true) _state.Theme = GlassTheme.LiquidClear;
        else if (ThemeClearFrost.IsChecked == true) _state.Theme = GlassTheme.ClearFrost;
        else if (ThemeMidnight.IsChecked == true) _state.Theme = GlassTheme.MidnightGlass;
        else if (ThemeChampagne.IsChecked == true) _state.Theme = GlassTheme.WarmChampagne;
        else if (ThemeOcean.IsChecked == true) _state.Theme = GlassTheme.OceanMist;
        ApplyAndSaveImmediately();
    }

    private void AllowMove_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.AllowMove = ToggleAllowMove.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void PinRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        if (PinDesktop.IsChecked == true) _state.PinMode = PinMode.Desktop;
        else if (PinTop.IsChecked == true) _state.PinMode = PinMode.AlwaysOnTop;
        else if (PinNormal.IsChecked == true) _state.PinMode = PinMode.Normal;
        ApplyAndSaveImmediately();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        StartupService.SetAutoStart(ToggleAutoStart.IsChecked == true);
        ShowSavedBadge();
    }

    private void HideDesktopIcons_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        bool hide = ToggleHideDesktopIcons.IsChecked == true;
        DesktopImportService.SetDesktopIconsVisible(!hide);
        ShowSavedBadge();
    }

    private void ImportDesktopToDock_Click(object sender, RoutedEventArgs e)
    {
        int added = DesktopImportService.ImportAllDesktopItemsToDock(
            _state,
            hideDesktopIcons: true,
            prioritizeImportedOnFreshInstall: false);

        ToggleHideDesktopIcons.IsChecked = !DesktopImportService.AreDesktopIconsVisible();
        DesktopImportStatusText.Text = added > 0
            ? $"Đã gom thêm {added} mục từ Desktop vào Dock & ẩn icon màn hình!"
            : "Tất cả biểu tượng trên Desktop đã có trong Dock (đã ẩn icon màn hình).";

        ApplyAndSaveImmediately();
    }

    private void ClickRipple_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.ClickRippleEnabled = ToggleClickRipple.IsChecked == true;
        _state.ClickRippleRightClick = ToggleClickRippleRightClick.IsChecked == true;
        SyncClickRippleConditionalPanels();
        ApplyAndSaveImmediately();
    }

    private void ClickRippleColorMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        if (ClickRippleModeNeon.IsChecked == true) _state.ClickRippleColorMode = ClickRippleColorMode.SyncNeon;
        else if (ClickRippleModeCustom.IsChecked == true) _state.ClickRippleColorMode = ClickRippleColorMode.CustomHex;
        else _state.ClickRippleColorMode = ClickRippleColorMode.GlassWhite;
        SyncClickRippleConditionalPanels();
        ApplyAndSaveImmediately();
    }

    private void ClickRippleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncing || ClickRippleSizeValueText is null || ClickRippleOpacityValueText is null)
            return;

        _state.ClickRippleSizePx = Math.Round(SliderClickRippleSize.Value, 0);
        _state.ClickRippleOpacity = Math.Round(SliderClickRippleOpacity.Value, 2);

        ClickRippleSizeValueText.Text = $"{(int)Math.Round(_state.ClickRippleSizePx)}px";
        ClickRippleOpacityValueText.Text = $"{(int)Math.Round(_state.ClickRippleOpacity * 100)}%";

        _onChanged();
        ShowSavedBadge();
    }

    private void SyncClickRippleConditionalPanels()
    {
        if (ClickRippleOptionsPanel is null || ClickRippleCustomColorPanel is null) return;
        ClickRippleOptionsPanel.Visibility = _state.ClickRippleEnabled ? Visibility.Visible : Visibility.Collapsed;
        ClickRippleCustomColorPanel.Visibility = _state.ClickRippleColorMode == ClickRippleColorMode.CustomHex
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BuildClickRippleColorSwatches() =>
        PopulateColorSwatches(ClickRippleColorSwatchesPanel, _state.ClickRippleColorHex, hex =>
        {
            _state.ClickRippleColorHex = hex;
            BuildClickRippleColorSwatches();
            SyncClickRippleColorHexControls();
            ApplyAndSaveImmediately();
        });

    private void SyncClickRippleColorHexControls()
    {
        if (ClickRippleColorHexBox is null || ClickRippleCustomColorPreview is null) return;
        bool prev = _isSyncing;
        _isSyncing = true;
        ClickRippleColorHexBox.Text = _state.ClickRippleColorHex;
        WpfColor parsed = ColorConverter.ConvertFromString(_state.ClickRippleColorHex) is WpfColor c
            ? c
            : WpfColor.FromRgb(0x38, 0xBD, 0xF8);
        ClickRippleCustomColorPreview.Background = new SolidColorBrush(parsed);
        _isSyncing = prev;
    }

    private void ClickRippleColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing || ClickRippleColorHexBox is null || ClickRippleCustomColorPreview is null) return;
        string raw = ClickRippleColorHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (raw.Length != 7) return;

        try
        {
            if (ColorConverter.ConvertFromString(raw) is WpfColor c)
            {
                _state.ClickRippleColorHex = raw.ToUpperInvariant();
                ClickRippleCustomColorPreview.Background = new SolidColorBrush(c);
                BuildClickRippleColorSwatches();
                _onChanged();
                ShowSavedBadge();
            }
        }
        catch { /* Wait for valid #RRGGBB */ }
    }

    private void AquariumToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.AquariumEnabled = ToggleAquarium.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void AquariumLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.AquariumLayer = AquariumLayerTop.IsChecked == true
            ? AquariumLayerMode.AlwaysOnTop
            : AquariumLayerMode.Background;
        ApplyAndSaveImmediately();
    }

    private void SyncSpeciesCheckboxes()
    {
        var sp = _state.AquariumEnabledSpecies;
        if (sp == AquariumSpecies.None)
        {
            sp = AquariumSpecies.PresetFullReef;
            _state.AquariumEnabledSpecies = sp;
        }
        SpeciesKoi.IsChecked = (sp & AquariumSpecies.Koi) != 0;
        SpeciesBetta.IsChecked = (sp & AquariumSpecies.Betta) != 0;
        SpeciesNeonTetra.IsChecked = (sp & AquariumSpecies.NeonTetra) != 0;
        SpeciesClownfish.IsChecked = (sp & AquariumSpecies.Clownfish) != 0;
        SpeciesAngelfish.IsChecked = (sp & AquariumSpecies.Angelfish) != 0;
        SpeciesMantaRay.IsChecked = (sp & AquariumSpecies.MantaRay) != 0;
        SpeciesJellyfish.IsChecked = (sp & AquariumSpecies.GlassJellyfish) != 0;
        SpeciesNeonGlass.IsChecked = (sp & AquariumSpecies.NeonGlass) != 0;
    }

    private void ApplySpeciesPreset(AquariumSpecies preset)
    {
        _state.AquariumEnabledSpecies = preset;
        _isSyncing = true;
        SyncSpeciesCheckboxes();
        _isSyncing = false;
        ApplyAndSaveImmediately();
    }

    private void AquariumPresetZen_Click(object sender, RoutedEventArgs e) => ApplySpeciesPreset(AquariumSpecies.PresetZen);
    private void AquariumPresetTropical_Click(object sender, RoutedEventArgs e) => ApplySpeciesPreset(AquariumSpecies.PresetTropical);
    private void AquariumPresetLiquidGlass_Click(object sender, RoutedEventArgs e) => ApplySpeciesPreset(AquariumSpecies.PresetLiquidGlass);
    private void AquariumPresetFullReef_Click(object sender, RoutedEventArgs e) => ApplySpeciesPreset(AquariumSpecies.PresetFullReef);

    private void AquariumSpecies_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;

        AquariumSpecies sp = AquariumSpecies.None;
        if (SpeciesKoi.IsChecked == true) sp |= AquariumSpecies.Koi;
        if (SpeciesBetta.IsChecked == true) sp |= AquariumSpecies.Betta;
        if (SpeciesNeonTetra.IsChecked == true) sp |= AquariumSpecies.NeonTetra;
        if (SpeciesClownfish.IsChecked == true) sp |= AquariumSpecies.Clownfish;
        if (SpeciesAngelfish.IsChecked == true) sp |= AquariumSpecies.Angelfish;
        if (SpeciesMantaRay.IsChecked == true) sp |= AquariumSpecies.MantaRay;
        if (SpeciesJellyfish.IsChecked == true) sp |= AquariumSpecies.GlassJellyfish;
        if (SpeciesNeonGlass.IsChecked == true) sp |= AquariumSpecies.NeonGlass;

        // Keep at least one species selected so the aquarium is never empty
        if (sp == AquariumSpecies.None && sender is CheckBox cb)
        {
            _isSyncing = true;
            cb.IsChecked = true;
            _isSyncing = false;
            return;
        }

        _state.AquariumEnabledSpecies = sp;
        ApplyAndSaveImmediately();
    }

    private void AquariumEnv_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.AquariumWaterTint = ToggleAquariumWaterTint.IsChecked == true;
        _state.AquariumSeabed = ToggleAquariumSeabed.IsChecked == true;
        _state.AquariumFeedEnabled = ToggleAquariumFeed.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void AquariumFps_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        if (AquariumFpsEco.IsChecked == true) _state.AquariumFpsMode = AquariumFpsMode.Eco24;
        else if (AquariumFpsSmooth.IsChecked == true) _state.AquariumFpsMode = AquariumFpsMode.Smooth60;
        else _state.AquariumFpsMode = AquariumFpsMode.Balanced30;
        ApplyAndSaveImmediately();
    }

    private void AquariumSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncing || FishCountValueText is null || FishSpeedValueText is null || FishOpacityValueText is null)
            return;

        _state.AquariumFishCount = (int)Math.Round(SliderFishCount.Value);
        _state.AquariumSpeed = Math.Round(SliderFishSpeed.Value, 1);
        _state.AquariumOpacity = Math.Round(SliderFishOpacity.Value, 2);

        FishCountValueText.Text = $"{_state.AquariumFishCount}";
        FishSpeedValueText.Text = $"{_state.AquariumSpeed:0.0}×";
        FishOpacityValueText.Text = $"{(int)Math.Round(_state.AquariumOpacity * 100)}%";
        _onChanged();
        ShowSavedBadge();
    }

    private void AquariumSmartPause_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.AquariumSmartPauseFullscreen = ToggleAquariumSmartPause.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void PomodoroSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.PomodoroShowTaskbarPill = TogglePomodoroTaskbarPill.IsChecked == true;
        _state.PomodoroSoundEnabled = TogglePomodoroSound.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void OpenFocusStatsBtn_Click(object sender, RoutedEventArgs e)
    {
        _onOpenFocusStats?.Invoke();
    }

    private static readonly (string Name, string Hex)[] NeonStaticPresets =
    [
        ("Xanh băng", "#38BDF8"),
        ("Trắng kính", "#F8FAFC"),
        ("Tím nhạt", "#A78BFA"),
        ("Vàng ấm", "#FBBF24"),
        ("Xanh ngọc", "#34D399"),
        ("Hồng kính", "#F472B6")
    ];

    private void SyncNeonConditionalPanels()
    {
        bool isSlowRgb = _state.NeonMode == NeonBorderMode.SlowRgb;
        bool isStatic = _state.NeonMode == NeonBorderMode.SoftStatic;
        bool isBorderMusic = _state.NeonMode == NeonBorderMode.MusicReactive;

        NeonRgbSpeedRow.Visibility = isSlowRgb ? Visibility.Visible : Visibility.Collapsed;
        NeonBorderMusicPanel.Visibility = isBorderMusic ? Visibility.Visible : Visibility.Collapsed;
        NeonStaticColorPanel.Visibility = (isStatic || (isBorderMusic && !_state.NeonBorderMusicCyclePresets))
            ? Visibility.Visible
            : Visibility.Collapsed;
        NeonMusicColorPanel.Visibility = _state.NeonMusicUseRgb ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildNeonLuxuryPresets()
    {
        NeonColorSwatchesPanel.Children.Clear();
        foreach (var preset in NeonBorderRenderer.LuxuryPresets)
        {
            bool selected = string.Equals(_state.NeonLuxuryPreset, preset.Id, StringComparison.OrdinalIgnoreCase);

            var gradDot = new Border
            {
                Width = 18,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new LinearGradientBrush(preset.ColorA, preset.ColorB, 0),
                BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0.6)
            };

            var chip = new Border
            {
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(8, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand,
                ToolTip = $"{preset.DisplayName} — {preset.Subtitle}",
                Background = selected
                    ? new LinearGradientBrush(
                        WpfColor.FromArgb(0x46, preset.ColorA.R, preset.ColorA.G, preset.ColorA.B),
                        WpfColor.FromArgb(0x46, preset.ColorB.R, preset.ColorB.G, preset.ColorB.B),
                        0)
                    : new SolidColorBrush(WpfColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
                BorderBrush = selected
                    ? new SolidColorBrush(WpfColor.FromArgb(0xEE, 0xFF, 0xFF, 0xFF))
                    : new SolidColorBrush(WpfColor.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(selected ? 1.25 : 0.9),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        gradDot,
                        new TextBlock
                        {
                            Text = preset.DisplayName,
                            FontSize = 11.2,
                            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = Brushes.White,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };

            string capturedId = preset.Id;
            chip.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                _state.NeonLuxuryPreset = capturedId;
                BuildNeonLuxuryPresets();
                SyncNeonColorHexControls();
                ApplyAndSaveImmediately();
            };
            NeonColorSwatchesPanel.Children.Add(chip);
        }
    }

    private void BuildNeonMusicColorSwatches() =>
        PopulateColorSwatches(NeonMusicColorSwatchesPanel, _state.NeonMusicColorHex, hex =>
        {
            _state.NeonMusicColorHex = hex;
            BuildNeonMusicColorSwatches();
            SyncNeonMusicColorHexControls();
            ApplyAndSaveImmediately();
        });

    private static void PopulateColorSwatches(WrapPanel panel, string currentHex, Action<string> onSelect)
    {
        panel.Children.Clear();
        foreach (var (name, hex) in NeonStaticPresets)
        {
            bool selected = string.Equals(currentHex, hex, StringComparison.OrdinalIgnoreCase);
            WpfColor c = ColorConverter.ConvertFromString(hex) is WpfColor parsed ? parsed : WpfColor.FromRgb(0x38, 0xBD, 0xF8);

            var chip = new Border
            {
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(8, 4.5, 9, 4.5),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand,
                Background = selected
                    ? new SolidColorBrush(WpfColor.FromArgb(0x46, c.R, c.G, c.B))
                    : new SolidColorBrush(WpfColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)),
                BorderBrush = selected
                    ? new SolidColorBrush(WpfColor.FromArgb(0xEE, 0xFF, 0xFF, 0xFF))
                    : new SolidColorBrush(WpfColor.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(selected ? 1.25 : 0.9),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Ellipse
                        {
                            Width = 10,
                            Height = 10,
                            Fill = new SolidColorBrush(c),
                            Margin = new Thickness(0, 0, 5, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = name,
                            FontSize = 11.2,
                            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = Brushes.White,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };

            string capturedHex = hex;
            chip.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                onSelect(capturedHex);
            };
            panel.Children.Add(chip);
        }
    }

    private void SyncNeonColorHexControls()
    {
        if (NeonColorHexBox is null || NeonCustomColorPreview is null) return;
        bool prev = _isSyncing;
        _isSyncing = true;
        NeonColorHexBox.Text = _state.NeonStaticColorHex;
        WpfColor parsed = ColorConverter.ConvertFromString(_state.NeonStaticColorHex) is WpfColor c
            ? c
            : WpfColor.FromRgb(0x38, 0xBD, 0xF8);
        NeonCustomColorPreview.Background = new SolidColorBrush(parsed);
        _isSyncing = prev;
    }

    private void SyncNeonMusicColorHexControls()
    {
        if (NeonMusicColorHexBox is null || NeonMusicCustomColorPreview is null) return;
        bool prev = _isSyncing;
        _isSyncing = true;
        NeonMusicColorHexBox.Text = _state.NeonMusicColorHex;
        WpfColor parsed = ColorConverter.ConvertFromString(_state.NeonMusicColorHex) is WpfColor c
            ? c
            : WpfColor.FromRgb(0x38, 0xBD, 0xF8);
        NeonMusicCustomColorPreview.Background = new SolidColorBrush(parsed);
        _isSyncing = prev;
    }

    private void NeonColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing || NeonColorHexBox is null || NeonCustomColorPreview is null) return;
        string raw = NeonColorHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (raw.Length != 7) return;

        try
        {
            if (ColorConverter.ConvertFromString(raw) is WpfColor c)
            {
                _state.NeonStaticColorHex = raw.ToUpperInvariant();
                _state.NeonLuxuryPreset = "Custom";
                NeonCustomColorPreview.Background = new SolidColorBrush(c);
                BuildNeonLuxuryPresets();
                _onChanged();
                ShowSavedBadge();
            }
        }
        catch { /* Wait for valid #RRGGBB */ }
    }

    private void NeonMusicColorHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing || NeonMusicColorHexBox is null || NeonMusicCustomColorPreview is null) return;
        string raw = NeonMusicColorHexBox.Text.Trim();
        if (!raw.StartsWith('#')) raw = "#" + raw;
        if (raw.Length != 7) return;

        try
        {
            if (ColorConverter.ConvertFromString(raw) is WpfColor c)
            {
                _state.NeonMusicColorHex = raw.ToUpperInvariant();
                NeonMusicCustomColorPreview.Background = new SolidColorBrush(c);
                BuildNeonMusicColorSwatches();
                _onChanged();
                ShowSavedBadge();
            }
        }
        catch { /* Wait for valid #RRGGBB */ }
    }

    private void NeonToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.NeonEnabled = ToggleNeonEnabled.IsChecked == true;
        _state.NeonLinkPomodoro = ToggleNeonLinkPomodoro.IsChecked == true;
        _state.NeonMusicEnabled = ToggleNeonMusicEnabled.IsChecked == true;
        ApplyAndSaveImmediately();
    }

    private void NeonMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        if (NeonModeSoftStatic.IsChecked == true) _state.NeonMode = NeonBorderMode.SoftStatic;
        else if (NeonModeMusic.IsChecked == true) _state.NeonMode = NeonBorderMode.MusicReactive;
        else _state.NeonMode = NeonBorderMode.SlowRgb;
        SyncNeonConditionalPanels();
        ApplyAndSaveImmediately();
    }

    private void NeonBorderMusicColor_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.NeonBorderMusicCyclePresets = NeonBorderMusicCycle.IsChecked == true;
        SyncNeonConditionalPanels();
        ApplyAndSaveImmediately();
    }

    private void NeonMusicColorMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        _state.NeonMusicUseRgb = NeonMusicColorRgb.IsChecked == true;
        SyncNeonConditionalPanels();
        ApplyAndSaveImmediately();
    }

    private void NeonSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncing || NeonThicknessValueText is null || NeonGlowSpreadValueText is null ||
            NeonInnerRadiusValueText is null || NeonOpacityValueText is null || NeonRgbSpeedValueText is null ||
            NeonBorderMusicSensValueText is null || NeonMusicOpacityValueText is null ||
            NeonMusicSensitivityValueText is null || NeonVizOffsetXValueText is null ||
            NeonVizWidthValueText is null)
            return;

        _state.NeonThickness = Math.Round(SliderNeonThickness.Value * 2.0) / 2.0;
        _state.NeonGlowSpread = Math.Round(SliderNeonGlowSpread.Value, 0);
        _state.NeonInnerRadius = Math.Round(SliderNeonInnerRadius.Value, 0);
        _state.NeonOpacity = Math.Round(SliderNeonOpacity.Value, 2);
        _state.NeonRgbSpeed = Math.Round(SliderNeonRgbSpeed.Value, 1);
        _state.NeonBorderMusicSensitivity = Math.Round(SliderNeonBorderMusicSens.Value, 2);
        _state.NeonMusicOpacity = Math.Round(SliderNeonMusicOpacity.Value, 2);
        _state.NeonMusicSensitivity = Math.Round(SliderNeonMusicSensitivity.Value, 2);
        _state.NeonVizOffsetX = (int)Math.Round(SliderNeonVizOffsetX.Value);
        _state.NeonVizWidth = (int)Math.Round(SliderNeonVizWidth.Value);

        NeonThicknessValueText.Text = $"{_state.NeonThickness:0.0}px";
        NeonGlowSpreadValueText.Text = $"{(int)Math.Round(_state.NeonGlowSpread)}px";
        NeonInnerRadiusValueText.Text = $"{(int)Math.Round(_state.NeonInnerRadius)}px";
        NeonOpacityValueText.Text = $"{(int)Math.Round(_state.NeonOpacity * 100)}%";
        NeonRgbSpeedValueText.Text = $"{_state.NeonRgbSpeed:0.0}×";
        NeonBorderMusicSensValueText.Text = $"{_state.NeonBorderMusicSensitivity:0.00}×";
        NeonMusicOpacityValueText.Text = $"{(int)Math.Round(_state.NeonMusicOpacity * 100)}%";
        NeonMusicSensitivityValueText.Text = $"{_state.NeonMusicSensitivity:0.00}×";
        NeonVizOffsetXValueText.Text = $"{_state.NeonVizOffsetX}px";
        NeonVizWidthValueText.Text = $"{_state.NeonVizWidth}px";
        _onChanged();
        ShowSavedBadge();
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        _onResetLayout();
    }

    private void TrimRam_Click(object sender, RoutedEventArgs e)
    {
        NativeInterop.TrimMemory();
        UpdateRamLabel();
    }

    private void CloseHub_Click(object sender, RoutedEventArgs e)
    {
        // Close rather than Hide so HubWindow's Acrylic surface & visual tree release RAM immediately
        Close();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e) => _onExit();
}
