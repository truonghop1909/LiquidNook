using System.Windows;

namespace LiquidNook;

public enum GlassTheme
{
    LiquidClear,   // Thick volumetric optical crystal glass with chromatic dispersion
    ClearFrost,    // Soft bright frosted crystal
    MidnightGlass, // Deep obsidian luxury dark glass
    WarmChampagne, // Warm champagne paper-tinted glass
    OceanMist      // Deep sapphire translucent glass
}

public enum PinMode
{
    Desktop,     // Pinned on desktop behind normal windows
    AlwaysOnTop, // Floats above other windows
    Normal       // Standard window z-order
}

public enum DockLayoutMode
{
    Grid4x2,       // 4 columns x up to 2 rows (+ button integrated)
    Grid2x4,       // 2 columns x up to 4 rows
    HorizontalBar, // Single horizontal floating dock bar
    VerticalBar    // Single vertical floating dock bar
}

public enum CalendarSyncMode
{
    IcalUrl,     // Secret .ics address from Google Calendar (read-only)
    GoogleOAuth  // Google Calendar API v3 Two-Way Sync (OAuth 2.0 calendar scope)
}

public enum AquariumLayerMode
{
    Background,  // Desktop background layer behind normal windows
    AlwaysOnTop  // Topmost overlay above all windows (click-through)
}

public enum AquariumFishStyle
{
    Koi,         // Legacy field kept for backwards JSON compatibility
    NeonGlass,
    Mixed
}

[Flags]
public enum AquariumSpecies
{
    None = 0,
    Koi = 1 << 0,            // Cá Koi (Kohaku / Sanke / Ogon)
    Betta = 1 << 1,          // Cá Betta / Cá Xiêm
    NeonTetra = 1 << 2,      // Cá Neon bơi đàn
    Clownfish = 1 << 3,      // Cá Hề
    Angelfish = 1 << 4,      // Cá Dĩa / Thiên Thần
    MantaRay = 1 << 5,       // Cá Đuối nhỏ
    GlassJellyfish = 1 << 6, // Sứa thủy tinh
    NeonGlass = 1 << 7,      // Cá Thủy Tinh

    PresetZen = Koi | GlassJellyfish,
    PresetTropical = NeonTetra | Clownfish | Angelfish | Betta,
    PresetLiquidGlass = NeonGlass | GlassJellyfish | MantaRay,
    PresetFullReef = Koi | Betta | NeonTetra | Clownfish | Angelfish | MantaRay | GlassJellyfish | NeonGlass
}

public enum AquariumFpsMode
{
    Eco24 = 24,      // Ultra-low CPU/GPU & battery friendly
    Balanced30 = 30, // Exact 1:2 VSync on 60Hz/120Hz (recommended balance)
    Smooth60 = 60    // Exact 1:1 VSync butter-smooth 60 FPS
}

public enum PomodoroProgressStyle
{
    ClockRing,     // Glowing progress ring around Round Analog Clock bezel (default)
    ScreenEdgeBar, // Slim 3px click-through bar along top of primary screen
    Both           // Both Clock Ring and Screen Edge Bar
}

public enum NeonBorderMode
{
    SlowRgb,      // Gentle pastel/neon slow color drift (30 FPS)
    SoftStatic,   // Calm fixed single-color glass glow (0% CPU static draw)
    MusicReactive // System audio WASAPI Loopback beat/bass reactive LED (50 FPS)
}

public enum ClickRippleColorMode
{
    GlassWhite,   // Crystal Liquid Glass Glacier White (#FFFFFF <-> #BAE6FD)
    SyncNeon,     // Live sync with active Neon Border color / preset
    CustomHex     // User-selected custom Hex color
}

public sealed class DockAppItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "App";
    public string TargetPath { get; set; } = string.Empty;
    public string? CustomIconPath { get; set; }
    public bool IsPinned { get; set; } = true;
    public int PinOrder { get; set; }
}

public sealed class WindowBounds
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; }
    public double Height { get; set; }

    public WindowBounds Clone() => new()
    {
        Left = Left,
        Top = Top,
        Width = Width,
        Height = Height
    };
}

/// <summary>
/// Saved widget coordinates &amp; layout preferences for a specific monitor configuration
/// (e.g. "single_1536x824" vs "dual_top_primary_1920x1040").
/// </summary>
public sealed class WidgetLayoutProfile
{
    public DockLayoutMode DockLayout { get; set; } = DockLayoutMode.HorizontalBar;
    public WindowBounds NoteBounds { get; set; } = new() { Width = 410, Height = 264 };
    public WindowBounds AnalogClockBounds { get; set; } = new() { Width = 240, Height = 240 };
    public WindowBounds ClockBounds { get; set; } = new() { Width = 330, Height = 210 };
    public WindowBounds PerfBounds { get; set; } = new() { Width = 410, Height = 220 };
    public WindowBounds DockBounds { get; set; } = new() { Width = 540, Height = 88 };
    public WindowBounds CalendarBounds { get; set; } = new() { Width = 365, Height = 345 };

    public WidgetLayoutProfile Clone() => new()
    {
        DockLayout = DockLayout,
        NoteBounds = NoteBounds.Clone(),
        AnalogClockBounds = AnalogClockBounds.Clone(),
        ClockBounds = ClockBounds.Clone(),
        PerfBounds = PerfBounds.Clone(),
        DockBounds = DockBounds.Clone(),
        CalendarBounds = CalendarBounds.Clone()
    };
}

public sealed class WidgetState
{
    public int LayoutVersion { get; set; } = 0;

    // Auto Layout Profiles keyed by display topology ("single_1920x1040", "dual_top_primary_...", etc.)
    public Dictionary<string, WidgetLayoutProfile> LayoutProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ActiveLayoutProfileKey { get; set; } = string.Empty;

    // Global settings
    public GlassTheme Theme { get; set; } = GlassTheme.LiquidClear;
    public PinMode PinMode { get; set; } = PinMode.Desktop;
    public bool AllowMove { get; set; } = true;

    // Widget visibility toggles
    public bool ShowNoteWidget { get; set; } = true;
    public bool ShowAnalogClockWidget { get; set; } = true;
    public bool ShowClockWidget { get; set; } = false;
    public bool ShowPerfWidget { get; set; } = true;
    public bool ShowDockWidget { get; set; } = true;
    public bool ShowCalendarWidget { get; set; } = true;

    // Notebook state
    public string Title { get; set; } = "Notebook";
    public string Content { get; set; } = "- [ ] Đọc cơ sở dữ liệu\n- [ ] Đọc kiến thức cơ sở dữ liệu\n- [ ] Cập nhật tài liệu dự án";
    public double FontSize { get; set; } = 14.0;
    public bool ChecklistMode { get; set; } = true;
    public bool ShowRuledLines { get; set; } = true;
    public NoteInputMode NoteInputMode { get; set; } = NoteInputMode.Telex;
    public WindowBounds NoteBounds { get; set; } = new() { Width = 410, Height = 264 };

    // Legacy bounds fields
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = double.NaN;
    public double Height { get; set; } = double.NaN;

    // Digital Clock widget state
    public string UserName { get; set; } = "Nata";
    public bool Use24HourClock { get; set; } = true;
    public WindowBounds ClockBounds { get; set; } = new() { Width = 330, Height = 210 };

    // Round Analog Clock widget state
    public WindowBounds AnalogClockBounds { get; set; } = new() { Width = 240, Height = 240 };

    // System Monitor widget state
    public WindowBounds PerfBounds { get; set; } = new() { Width = 410, Height = 220 };

    // App Launcher (Liquid Dock) widget state
    public DockLayoutMode DockLayout { get; set; } = DockLayoutMode.HorizontalBar;
    public bool DockDoubleClickToLaunch { get; set; } = false;
    public WindowBounds DockBounds { get; set; } = new() { Width = 540, Height = 88 };
    public List<DockAppItem> DockApps { get; set; } = [];

    // Google Calendar (Liquid Glass) widget state
    public CalendarSyncMode CalendarMode { get; set; } = CalendarSyncMode.IcalUrl;
    public string CalendarIcsUrl { get; set; } = string.Empty;
    public string GoogleClientId { get; set; } = string.Empty;
    public string GoogleClientSecret { get; set; } = string.Empty;
    public int CalendarSyncIntervalMinutes { get; set; } = 3;
    public int CalendarCompactMaxEvents { get; set; } = 4;
    public bool CalendarIsExpanded { get; set; } = false;
    public Dictionary<string, bool> CalendarEnabledMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public WindowBounds CalendarBounds { get; set; } = new() { Width = 365, Height = 345 };

    // Aquarium Mode (Liquid Glass Fish Overlay) state
    public bool AquariumEnabled { get; set; } = false;
    public AquariumLayerMode AquariumLayer { get; set; } = AquariumLayerMode.Background;
    public int AquariumFishCount { get; set; } = 12;
    public double AquariumSpeed { get; set; } = 1.0;
    public double AquariumOpacity { get; set; } = 0.85;
    public AquariumFishStyle AquariumStyle { get; set; } = AquariumFishStyle.Mixed;
    public AquariumSpecies AquariumEnabledSpecies { get; set; } = AquariumSpecies.PresetFullReef;
    public AquariumFpsMode AquariumFpsMode { get; set; } = AquariumFpsMode.Balanced30;
    public bool AquariumSmartPauseFullscreen { get; set; } = true;
    public bool AquariumWaterTint { get; set; } = false;
    public bool AquariumSeabed { get; set; } = false;
    public bool AquariumFeedEnabled { get; set; } = true;

    // Pomodoro / Focus Timer settings
    public int PomodoroFocusMinutes { get; set; } = 25;
    public int PomodoroBreakMinutes { get; set; } = 5;
    public int PomodoroDailyGoalMinutes { get; set; } = 120;
    public PomodoroProgressStyle PomodoroProgressStyle { get; set; } = PomodoroProgressStyle.ClockRing;
    public bool PomodoroSoundEnabled { get; set; } = true;
    public bool PomodoroShowTaskbarPill { get; set; } = true;

    // Neon Border Module (modules/neon) — Real Neon Rope Light (3-Layer Core + Mid Glow + Outer Halo)
    public bool NeonEnabled { get; set; } = false;
    public NeonBorderMode NeonMode { get; set; } = NeonBorderMode.SlowRgb;
    public double NeonThickness { get; set; } = 3.5;    // White-Hot Tube Core thickness (2.0 - 6.0px, default 3.5px)
    public double NeonGlowSpread { get; set; } = 24.0;  // Outer Halo width & blur spread (12 - 40px, default 24px)
    public double NeonInnerRadius { get; set; } = 12.0; // Subtle rope corner rounding to harmonize with Windows 11 (0 - 24px)
    public double NeonOpacity { get; set; } = 0.90;     // Overall intensity of all 3 neon layers
    public string NeonLuxuryPreset { get; set; } = "OceanBlue"; // RedMoon | OceanBlue | EmeraldNight | ChampagneGold | CyberViolet | GlacierWhite | Custom
    public string NeonStaticColorHex { get; set; } = "#38BDF8"; // Custom single color when NeonLuxuryPreset == "Custom"
    public double NeonRgbSpeed { get; set; } = 0.7;
    public double NeonBorderMusicSensitivity { get; set; } = 1.25;
    public bool NeonBorderMusicCyclePresets { get; set; } = true;
    public bool NeonLinkPomodoro { get; set; } = false;

    // Independent Taskbar Music LED Visualizer (modules/neon, ported from FocusLED/music_visualizer.py)
    public bool NeonMusicEnabled { get; set; } = false;
    public double NeonMusicOpacity { get; set; } = 0.85;
    public double NeonMusicSensitivity { get; set; } = 1.35;
    public bool NeonMusicUseRgb { get; set; } = true;
    public string NeonMusicColorHex { get; set; } = "#38BDF8";
    public int NeonVizOffsetX { get; set; } = 205; // Vị trí ngang thanh 20 cột LED trên Taskbar màn trái (FocusLED default)
    public int NeonVizWidth { get; set; } = 170;   // Độ rộng thanh 20 cột LED trên Taskbar (FocusLED default)

    // Click Ripple Module (modules/ripple) — Event-driven Liquid Glass click ripple (~0% idle CPU)
    public bool ClickRippleEnabled { get; set; } = true;
    public ClickRippleColorMode ClickRippleColorMode { get; set; } = ClickRippleColorMode.GlassWhite;
    public string ClickRippleColorHex { get; set; } = "#38BDF8";
    public double ClickRippleSizePx { get; set; } = 42.0;    // Max ripple radius (24 - 64px, default 42px)
    public double ClickRippleOpacity { get; set; } = 0.65;   // Peak ring opacity (0.25 - 1.0, default 0.65)
    public bool ClickRippleRightClick { get; set; } = false; // Optional subtle right-click ripple (off by default)

    public void MigrateAndEnsureHarmoniousLayout()
    {
        if (LayoutVersion < 31)
        {
            if (Title == "WRITING NOOK :)")
                Title = "Notebook";
            if (Content.Trim() == "đọc cơ sở dữ liệu\nđọc kiến thức cơ sở dữ liệu")
                Content = "- [ ] Đọc cơ sở dữ liệu\n- [ ] Đọc kiến thức cơ sở dữ liệu\n- [ ] Cập nhật tài liệu dự án";
            LayoutVersion = 31;
        }

        AppIconService.SeedDefaultAppsIfEmpty(this);

        // Detect current display topology and activate or create its dedicated Layout Profile
        var topology = DisplayProfileService.DetectTopology();

        // If upgrading from v3.4.0 with existing user bounds and no profiles yet, preserve them into the current topology profile!
        bool hasLegacyUserPositions = !double.IsNaN(NoteBounds.Left) && !double.IsNaN(CalendarBounds.Left) && LayoutProfiles.Count == 0;
        if (hasLegacyUserPositions && topology.MonitorCount > 1)
        {
            ActiveLayoutProfileKey = topology.ProfileKey;
            var migrated = CaptureCurrentProfile();
            DisplayProfileService.ClampProfileToTopology(migrated, topology);
            LayoutProfiles[topology.ProfileKey] = migrated;
            ApplyProfileToActiveFields(migrated);
        }
        else
        {
            ActivateProfileForTopology(topology, savePrevious: false);
        }

        // Upgrade legacy wider/softer Neon defaults to the crisp fiber-optic profile once
        if (LayoutVersion < 37)
        {
            if (NeonGlowSpread >= 19.0) NeonGlowSpread = 14.0;
            if (NeonOpacity <= 0.78) NeonOpacity = 0.90;
            if (NeonThickness is <= 2.1 or >= 3.0) NeonThickness = 2.5;
        }

        // Enable Dual-Layer Soft Inward Glow / Ambient Bloom default (18-20px) cleanly on upgrade
        if (LayoutVersion < 38)
        {
            if (NeonGlowSpread <= 15.0) NeonGlowSpread = 19.0;
        }

        // Slightly widen default LED bezel thickness (+2px -> 5.0-5.5px) for stronger visual presence
        if (LayoutVersion < 39)
        {
            if (NeonThickness < 4.5)
                NeonThickness = Math.Round(Math.Clamp(NeonThickness + 2.0, 5.0, 5.5) * 2.0) / 2.0;
        }

        // Tighten Glow Spread from wide hazy bloom (15-30px) to the crisp glossy exponential profile (3-18px, default 8px)
        if (LayoutVersion < 40)
        {
            if (NeonGlowSpread >= 14.0)
                NeonGlowSpread = 8.0;
            else
                NeonGlowSpread = Math.Clamp(NeonGlowSpread, 3.0, 18.0);
        }

        // Upgrade to Real Neon Rope Light defaults (White-Hot Core 2-6px default 3.5px, Outer Halo 12-40px default 24px)
        if (LayoutVersion < 41)
        {
            if (NeonThickness is < 2.0 or >= 4.5)
                NeonThickness = 3.5;

            if (NeonGlowSpread <= 18.5)
                NeonGlowSpread = 24.0;
            else
                NeonGlowSpread = Math.Clamp(NeonGlowSpread, 12.0, 40.0);
        }

        // Top screen edge Pomodoro bar was removed; keep Analog Clock ring style active
        PomodoroProgressStyle = PomodoroProgressStyle.ClockRing;

        LayoutVersion = 41;
    }

    public WidgetLayoutProfile CaptureCurrentProfile() => new()
    {
        DockLayout = DockLayout,
        NoteBounds = NoteBounds.Clone(),
        AnalogClockBounds = AnalogClockBounds.Clone(),
        ClockBounds = ClockBounds.Clone(),
        PerfBounds = PerfBounds.Clone(),
        DockBounds = DockBounds.Clone(),
        CalendarBounds = CalendarBounds.Clone()
    };

    public void ApplyProfileToActiveFields(WidgetLayoutProfile profile)
    {
        DockLayout = profile.DockLayout;
        NoteBounds = profile.NoteBounds.Clone();
        AnalogClockBounds = profile.AnalogClockBounds.Clone();
        ClockBounds = profile.ClockBounds.Clone();
        PerfBounds = profile.PerfBounds.Clone();
        DockBounds = profile.DockBounds.Clone();
        CalendarBounds = profile.CalendarBounds.Clone();
    }

    /// <summary>
    /// Snapshots current widget positions into the currently active monitor Layout Profile.
    /// </summary>
    public void SnapshotIntoActiveProfile()
    {
        if (string.IsNullOrWhiteSpace(ActiveLayoutProfileKey))
            ActiveLayoutProfileKey = DisplayProfileService.DetectTopology().ProfileKey;

        LayoutProfiles[ActiveLayoutProfileKey] = CaptureCurrentProfile();
    }

    /// <summary>
    /// Switches to the Layout Profile matching the current monitor topology (creating a clean preset if unseen)
    /// and clamps every widget safely within active monitor workAreas.
    /// </summary>
    internal void ActivateProfileForTopology(DisplayTopology topology, bool savePrevious = true)
    {
        if (savePrevious &&
            !string.IsNullOrWhiteSpace(ActiveLayoutProfileKey) &&
            !string.Equals(ActiveLayoutProfileKey, topology.ProfileKey, StringComparison.OrdinalIgnoreCase))
        {
            LayoutProfiles[ActiveLayoutProfileKey] = CaptureCurrentProfile();
        }

        ActiveLayoutProfileKey = topology.ProfileKey;

        if (!LayoutProfiles.TryGetValue(topology.ProfileKey, out var targetProfile))
        {
            // Seamless migration from legacy resolution-stamped keys (e.g. "dual_top_primary_1536x824" -> "dual_top")
            // so existing user layouts are preserved on upgrade and never reset!
            string legacyPrefix = topology.ProfileKey + "_";
            string? legacyKey = LayoutProfiles.Keys.FirstOrDefault(k =>
                k.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase));

            if (legacyKey is not null && LayoutProfiles.TryGetValue(legacyKey, out var legacyProfile))
            {
                targetProfile = legacyProfile.Clone();
                DisplayProfileService.ClampProfileToTopology(targetProfile, topology);
                LayoutProfiles[topology.ProfileKey] = targetProfile;
            }
            else
            {
                targetProfile = DisplayProfileService.BuildPresetForTopology(topology, CalendarIsExpanded);
                LayoutProfiles[topology.ProfileKey] = targetProfile;
            }
        }
        else
        {
            // Clone & auto-clamp in case taskbar height or DPI shifted slightly
            targetProfile = targetProfile.Clone();
            DisplayProfileService.ClampProfileToTopology(targetProfile, topology);
            LayoutProfiles[topology.ProfileKey] = targetProfile;
        }

        ApplyProfileToActiveFields(targetProfile);
    }

    /// <summary>
    /// Resets ONLY the current display topology's layout profile to the clean default preset.
    /// </summary>
    public void ResetCurrentProfileToPreset()
    {
        var topology = DisplayProfileService.DetectTopology();
        ActiveLayoutProfileKey = topology.ProfileKey;
        var preset = DisplayProfileService.BuildPresetForTopology(topology, CalendarIsExpanded);
        LayoutProfiles[topology.ProfileKey] = preset;
        ApplyProfileToActiveFields(preset);
    }
}
