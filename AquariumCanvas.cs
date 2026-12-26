using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace LiquidNook;

/// <summary>
/// Ultra-lightweight multi-species Liquid Glass Aquarium engine.
/// Features 8 distinct marine species with tailored physics (schooling, bobbing, pulsing, gliding),
/// depth parallax sorting, optional Water Tint + God Rays, and swaying minimalist seabed above taskbar.
/// </summary>
public sealed class AquariumCanvas : FrameworkElement
{
    private enum OrientationMode
    {
        TopDown360,     // Koi, Betta, MantaRay, NeonGlass
        SideUpright,    // NeonTetra, Clownfish, Angelfish (horizontal flip, never upside-down)
        VerticalPulse   // GlassJellyfish (stays upright with gentle sway)
    }

    private sealed class Creature
    {
        public AquariumSpecies Species;
        public OrientationMode Orientation;
        public int DepthLayer; // 0 = Back, 1 = Mid, 2 = Front
        public int VariantIndex;

        public double X, Y;
        public double Angle;
        public double FacingDir = 1.0; // +1 right, -1 left (for SideUpright)
        public double Speed;
        public double BaseSpeed;
        public double TargetSpeed;
        public double SpeedTimer;
        public double WanderAngle;
        public double Phase;
        public double PhaseRate;
        public double BobPhase;
        public double Scale;
        public double PersonalRadius;
        public double NibblePauseTimer;
        public double EatCooldownRemaining;

        public required DrawingVisual Visual;
        public required MatrixTransform Transform;
        public int LastFrameIndex = -1;
    }

    private sealed class FoodPellet
    {
        public double X, Y;
        public double FallSpeed;
        public double WobblePhase;
        public double WobbleAmp;
        public double Radius;
        public double Age;
        public double MaxLifetime;
        public int ToneIndex;
    }

    private sealed class RippleFx
    {
        public double X, Y;
        public double MaxRadius;
        public double Age;
        public double Duration;
        public bool IsNibble;
    }

    private sealed class NibbleBubble
    {
        public double X, Y;
        public double Vx, Vy;
        public double Radius;
        public double Age;
        public double Duration;
    }

    private sealed class Bubble
    {
        public double X, Y;
        public double Radius;
        public double RiseSpeed;
        public double WobblePhase;
        public double WobbleAmp;
    }

    private sealed class KelpStrand
    {
        public double X;
        public double Height;
        public double Width;
        public double PhaseOffset;
        public int ToneIndex;
    }

    private sealed class MonitorSeabed
    {
        public Rect WorkArea;
        public List<KelpStrand> Kelp = [];
        public List<(double X, bool IsViolet, double Dir)> Corals = [];
        public List<(double X, double Rx, double Ry)> Pebbles = [];
    }

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _waterVisual;
    private readonly DrawingVisual _seabedStaticVisual;
    private readonly DrawingVisual _seabedKelpVisual;
    private readonly DrawingVisual _bubbleVisual;
    private readonly DrawingVisual _fxVisual;
    private readonly Stopwatch _clock = new();

    private readonly Random _rng = new();
    private readonly List<Creature> _creatures = [];
    private readonly List<Bubble> _bubbles = [];
    private readonly List<MonitorSeabed> _monitorSeabeds = [];
    private readonly List<FoodPellet> _pellets = [];
    private readonly List<RippleFx> _ripples = [];
    private readonly List<NibbleBubble> _nibbleBubbles = [];

    private const double EatCooldownSeconds = 20.0;

    private Point? _holdIndicatorPos;
    private double _holdIndicatorProgress;
    private bool _fxDirty;

    private List<Rect> _monitorRects = [];
    private List<Rect> _seabedWorkAreasLocal = [];

    private double _lastFrameTime;
    private double _minFrameInterval = 0.031; // 30 FPS exact 1:2 VSync on 60Hz/120Hz
    private double _envTime;
    private int _tickCounter;
    private bool _isRunning;
    private bool _isPaused;
    private bool _isRenderingHooked;
    private bool _batteryThrottle;

    private int _desiredCount = 12;
    private double _speedMultiplier = 1.0;
    private AquariumSpecies _enabledSpecies = AquariumSpecies.PresetFullReef;
    private int _targetFps = 30;
    private bool _waterTintEnabled;
    private bool _seabedEnabled;

    // Pre-frozen environment brushes/pens (zero per-frame resource churn)
    private static readonly Brush BubbleFill = FreezeBrush(Color.FromArgb(26, 224, 242, 254));
    private static readonly Brush BubbleHighlight = FreezeBrush(Color.FromArgb(165, 255, 255, 255));
    private static readonly Pen BubbleRimPen = FreezePen(Color.FromArgb(95, 186, 230, 253), 0.9);

    private static readonly Brush WaterTintBrush = CreateWaterTintBrush();
    private static readonly Brush GodRayBrush = CreateGodRayBrush();

    private static readonly Brush[] KelpBrushes =
    [
        FreezeBrush(Color.FromArgb(88, 20, 184, 166)),
        FreezeBrush(Color.FromArgb(78, 13, 148, 136)),
        FreezeBrush(Color.FromArgb(74, 56, 189, 248))
    ];
    private static readonly Pen KelpRimPen = FreezePen(Color.FromArgb(120, 153, 246, 228), 0.9);
    private static readonly Brush CoralPinkBrush = FreezeBrush(Color.FromArgb(84, 251, 113, 133));
    private static readonly Brush CoralVioletBrush = FreezeBrush(Color.FromArgb(80, 167, 139, 250));
    private static readonly Pen CoralRimPen = FreezePen(Color.FromArgb(135, 255, 241, 242), 0.9);
    private static readonly Brush PebbleBrush = FreezeBrush(Color.FromArgb(62, 148, 163, 184));
    private static readonly Pen PebbleRimPen = FreezePen(Color.FromArgb(95, 226, 232, 240), 0.8);

    // Pre-frozen Fish Food & Feeding FX brushes/pens
    private static readonly Brush[] PelletBrushes =
    [
        FreezeBrush(Color.FromArgb(225, 217, 119, 6)),   // Golden amber
        FreezeBrush(Color.FromArgb(225, 234, 88, 12)),   // Warm orange-brown
        FreezeBrush(Color.FromArgb(225, 180, 83, 9))     // Rich toasted brown
    ];
    private static readonly Pen PelletRimPen = FreezePen(Color.FromArgb(165, 254, 243, 199), 0.75);
    private static readonly Brush PelletHighlight = FreezeBrush(Color.FromArgb(190, 255, 251, 235));
    private static readonly Pen HoldTrackPen = FreezePen(Color.FromArgb(65, 224, 242, 254), 2.0);
    private static readonly Pen HoldArcPen = FreezePen(Color.FromArgb(155, 125, 211, 252), 2.4);
    private static readonly Brush HoldCenterDot = FreezeBrush(Color.FromArgb(115, 186, 230, 253));

    // Pre-frozen ripple opacity pen lookup tables (zero per-frame allocations during ripples)
    private static readonly Pen[] DropRipplePens = BuildOpacityPens(Color.FromRgb(186, 230, 253), 1.5, 185, 10);
    private static readonly Pen[] InnerRipplePens = BuildOpacityPens(Color.FromRgb(240, 249, 255), 1.0, 105, 10);
    private static readonly Pen[] NibbleRipplePens = BuildOpacityPens(Color.FromRgb(186, 230, 253), 1.1, 165, 10);

    private static Pen[] BuildOpacityPens(Color rgb, double thickness, int maxAlpha, int steps)
    {
        var arr = new Pen[steps];
        for (int i = 0; i < steps; i++)
        {
            byte a = (byte)Math.Clamp((int)Math.Round(maxAlpha * ((i + 1) / (double)steps)), 8, 255);
            arr[i] = FreezePen(Color.FromArgb(a, rgb.R, rgb.G, rgb.B), thickness);
        }
        return arr;
    }

    public AquariumCanvas()
    {
        // Initialize VisualCollection BEFORE setting any DependencyProperties (avoids NullReferenceException in WPF)
        _visuals = new VisualCollection(this);
        _waterVisual = new DrawingVisual();
        _seabedStaticVisual = new DrawingVisual();
        _seabedKelpVisual = new DrawingVisual();
        _bubbleVisual = new DrawingVisual();
        _fxVisual = new DrawingVisual();
        _visuals.Add(_waterVisual);
        _visuals.Add(_seabedStaticVisual);
        _visuals.Add(_seabedKelpVisual);
        _visuals.Add(_bubbleVisual);
        _visuals.Add(_fxVisual);

        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        // Hardware bilinear texture sampling for rotated/scaled fish sprites (3x faster than default Fant)
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    protected override int VisualChildrenCount => _visuals?.Count ?? 0;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    public void Configure(
        int creatureCount,
        double speedMultiplier,
        double opacity,
        AquariumSpecies enabledSpecies,
        AquariumFpsMode fpsMode,
        bool waterTint,
        bool seabed)
    {
        _desiredCount = Math.Clamp(creatureCount, 3, 24);
        _speedMultiplier = Math.Clamp(speedMultiplier, 0.3, 2.5);
        Opacity = Math.Clamp(opacity, 0.15, 1.0);
        int rawFps = (int)fpsMode;
        _targetFps = rawFps >= 45 ? 60 : (rawFps <= 24 ? 24 : 30);
        UpdateFramePacing();

        AquariumSpecies effective = enabledSpecies == AquariumSpecies.None
            ? AquariumSpecies.Koi
            : enabledSpecies;

        bool speciesChanged = _enabledSpecies != effective;
        _enabledSpecies = effective;
        if (speciesChanged)
            AquariumSpeciesRenderer.TrimUnusedSpecies(_enabledSpecies);

        bool envChanged = _waterTintEnabled != waterTint || _seabedEnabled != seabed;
        _waterTintEnabled = waterTint;
        _seabedEnabled = seabed;

        if (envChanged)
        {
            if (!_waterTintEnabled) ClearVisual(_waterVisual);
            else RenderWaterTintAndGodRays();

            if (!_seabedEnabled)
            {
                ClearVisual(_seabedStaticVisual);
                ClearVisual(_seabedKelpVisual);
            }
            else
            {
                RenderSeabedStatic();
                RenderSeabedKelp();
            }
        }

        if (_isRunning || _creatures.Count > 0)
        {
            SyncCreaturePopulation(forceRebuild: speciesChanged);
        }
    }

    public void SetBatteryThrottle(bool throttle)
    {
        if (_batteryThrottle == throttle) return;
        _batteryThrottle = throttle;
        UpdateFramePacing();
    }

    private void UpdateFramePacing()
    {
        // Drop to 18 FPS on battery / power saver (15-20 FPS target), keep smooth 30 FPS default on AC
        int effectiveFps = _batteryThrottle ? Math.Min(_targetFps, 18) : _targetFps;
        // Slightly below 1/FPS so VSync boundaries (16.67ms / 33.33ms on 60Hz/120Hz) are hit cleanly without 3:2 judder
        _minFrameInterval = effectiveFps switch
        {
            >= 55 => 0.0145, // 1:1 VSync 60 FPS
            >= 28 => 0.0305, // 1:2 VSync 30 FPS
            >= 22 => 0.0395, // Eco 24 FPS
            _ => 0.0535      // Battery / Idle Eco 18 FPS
        };
    }

    public void UpdateMonitorRegions(List<Rect> localMonitorRects, List<Rect> localWorkAreaRects)
    {
        _monitorRects = localMonitorRects;
        _seabedWorkAreasLocal = localWorkAreaRects;
        RebuildSeabedsForAllMonitors();

        if (_isRunning && ActualWidth > 20 && ActualHeight > 20)
        {
            SyncCreaturePopulation(forceRebuild: false);
            EnsureBubbles();
            if (_waterTintEnabled) RenderWaterTintAndGodRays();
            if (_seabedEnabled)
            {
                RenderSeabedStatic();
                RenderSeabedKelp();
            }
        }
    }

    public void Start()
    {
        if (_isRunning) return;
        _isRunning = true;
        _isPaused = false;
        if (ActualWidth > 20 && ActualHeight > 20)
        {
            SyncCreaturePopulation(forceRebuild: false);
            EnsureBubbles();
            if (_waterTintEnabled) RenderWaterTintAndGodRays();
            if (_seabedEnabled)
            {
                RenderSeabedStatic();
                RenderSeabedKelp();
            }
        }
        _clock.Restart();
        _lastFrameTime = 0;
        UpdateFramePacing();
        HookRendering(true);
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;
        HookRendering(false);
        _clock.Stop();
    }

    /// <summary>
    /// Detaches all creature DrawingVisuals and clears every retained drawing surface so GPU/RAM is freed immediately on disable.
    /// </summary>
    public void ReleaseAllVisuals()
    {
        Stop();
        ClearAllFoodAndFx();
        foreach (var c in _creatures)
        {
            ClearVisual(c.Visual);
            _visuals.Remove(c.Visual);
        }
        _creatures.Clear();
        _bubbles.Clear();
        _monitorSeabeds.Clear();
        ClearVisual(_waterVisual);
        ClearVisual(_seabedStaticVisual);
        ClearVisual(_seabedKelpVisual);
        ClearVisual(_bubbleVisual);
    }

    public void SetPaused(bool paused)
    {
        if (_isPaused == paused) return;
        _isPaused = paused;
        if (_isPaused)
        {
            HookRendering(false);
            _clock.Stop();
        }
        else if (_isRunning)
        {
            _clock.Restart();
            _lastFrameTime = 0;
            HookRendering(true);
        }
    }

    private void HookRendering(bool enable)
    {
        if (enable && !_isRenderingHooked)
        {
            _isRenderingHooked = true;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else if (!enable && _isRenderingHooked)
        {
            _isRenderingHooked = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_isRunning && ActualWidth > 20 && ActualHeight > 20)
        {
            if (_monitorSeabeds.Count == 0)
                RebuildSeabedsForAllMonitors();
            SyncCreaturePopulation(forceRebuild: false);
            EnsureBubbles();
            if (_waterTintEnabled) RenderWaterTintAndGodRays();
            if (_seabedEnabled)
            {
                RenderSeabedStatic();
                RenderSeabedKelp();
            }
        }
    }

    private void SyncCreaturePopulation(bool forceRebuild)
    {
        double w = Math.Max(300, ActualWidth);
        double h = Math.Max(200, ActualHeight);

        if (forceRebuild)
        {
            foreach (var c in _creatures) _visuals.Remove(c.Visual);
            _creatures.Clear();
        }

        if (_creatures.Count == _desiredCount && _creatures.Count > 0)
            return;

        // Build target species distribution honoring Neon Tetra schooling (5-8 schoolmates)
        List<AquariumSpecies> targetRoster = BuildTargetRoster(_enabledSpecies, _desiredCount);

        if (_creatures.Count == 0)
        {
            // Spawn Neon Tetras near a shared school anchor so they glide together immediately
            Point schoolOrigin = PickSpawnPoint(w, h);
            double schoolAngle = _rng.NextDouble() * Math.PI * 2.0;

            for (int i = 0; i < targetRoster.Count; i++)
            {
                var sp = targetRoster[i];
                Creature c = sp == AquariumSpecies.NeonTetra
                    ? SpawnCreature(sp, w, h, i, schoolOrigin, schoolAngle)
                    : SpawnCreature(sp, w, h, i, null, null);
                _creatures.Add(c);
            }

            SortAndAttachCreatureVisuals();
            return;
        }

        // Incremental add/remove when dragging the Total Count slider
        while (_creatures.Count < _desiredCount)
        {
            int idx = _creatures.Count;
            AquariumSpecies sp = targetRoster[idx % targetRoster.Count];
            Creature c = SpawnCreature(sp, w, h, idx, null, null);
            _creatures.Add(c);
        }

        while (_creatures.Count > _desiredCount)
        {
            int last = _creatures.Count - 1;
            _visuals.Remove(_creatures[last].Visual);
            _creatures.RemoveAt(last);
        }

        SortAndAttachCreatureVisuals();
    }

    private void SortAndAttachCreatureVisuals()
    {
        // Re-order visual tree cleanly: Water(0) -> Seabed(1) -> Bubbles(2) -> Back -> Mid -> Front -> FX(top)
        foreach (var c in _creatures)
        {
            if (_visuals.Contains(c.Visual))
                _visuals.Remove(c.Visual);
        }
        if (_visuals.Contains(_fxVisual))
            _visuals.Remove(_fxVisual);

        _creatures.Sort((a, b) => a.DepthLayer.CompareTo(b.DepthLayer));

        foreach (var c in _creatures)
        {
            _visuals.Add(c.Visual);
        }
        _visuals.Add(_fxVisual);
    }

    /// <summary>
    /// Drops a delicate water ripple and 8-15 (or 3-5 continuation) drifting fish food pellets at local canvas coordinates.
    /// </summary>
    public void DropFoodAt(Point localPos, bool isContinuation = false)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        double cx = Math.Clamp(localPos.X, 16, w - 16);
        double cy = Math.Clamp(localPos.Y, 16, h - 16);

        const int maxRipples = 10;
        if (_ripples.Count >= maxRipples)
            _ripples.RemoveAt(0);

        _ripples.Add(new RippleFx
        {
            X = cx,
            Y = cy,
            MaxRadius = isContinuation ? 26.0 : 44.0,
            Age = 0,
            Duration = isContinuation ? 0.65 : 0.95,
            IsNibble = false
        });

        int count = isContinuation ? _rng.Next(2, 5) : _rng.Next(6, 11);
        const int maxPellets = 28;
        for (int i = 0; i < count; i++)
        {
            if (_pellets.Count >= maxPellets)
                _pellets.RemoveAt(0);

            double angle = _rng.NextDouble() * Math.PI * 2.0;
            double spread = _rng.NextDouble() * (isContinuation ? 22.0 : 34.0);
            _pellets.Add(new FoodPellet
            {
                X = Math.Clamp(cx + Math.Cos(angle) * spread, 12, w - 12),
                Y = Math.Clamp(cy + Math.Sin(angle) * spread * 0.65, 12, h - 12),
                FallSpeed = 14.0 + _rng.NextDouble() * 14.0,
                WobblePhase = _rng.NextDouble() * Math.PI * 2.0,
                WobbleAmp = 6.0 + _rng.NextDouble() * 10.0,
                Radius = 2.2 + _rng.NextDouble() * 1.3,
                Age = 0,
                MaxLifetime = 8.5 + _rng.NextDouble() * 2.0,
                ToneIndex = _rng.Next(PelletBrushes.Length)
            });
        }

        _fxDirty = true;
    }

    /// <summary>
    /// Updates the subtle translucent countdown ring shown between seconds 2 and 5 while holding left mouse still.
    /// </summary>
    public void UpdateHoldIndicator(Point? localPos, double progress01)
    {
        bool hadPrev = _holdIndicatorPos.HasValue;
        _holdIndicatorPos = localPos;
        _holdIndicatorProgress = Math.Clamp(progress01, 0.0, 1.0);
        if (hadPrev || localPos.HasValue)
            _fxDirty = true;
    }

    public void ClearHoldIndicator()
    {
        if (_holdIndicatorPos.HasValue)
        {
            _holdIndicatorPos = null;
            _holdIndicatorProgress = 0;
            _fxDirty = true;
            if (_pellets.Count == 0 && _ripples.Count == 0 && _nibbleBubbles.Count == 0)
                ClearVisual(_fxVisual);
        }
    }

    public void ClearAllFoodAndFx()
    {
        _pellets.Clear();
        _ripples.Clear();
        _nibbleBubbles.Clear();
        _holdIndicatorPos = null;
        _holdIndicatorProgress = 0;
        _fxDirty = false;
        ClearVisual(_fxVisual);
    }

    /// <summary>
    /// Gentle celebratory bubble plume &amp; concentric water ripples triggered when a Pomodoro Focus session completes.
    /// </summary>
    public void TriggerFocusCelebrationBurst(Point localOrigin)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        double cx = Math.Clamp(localOrigin.X, 40, w - 40);
        double cy = Math.Clamp(localOrigin.Y, 40, h - 40);

        // 3 gentle staggered concentric water ripples (bounded)
        const int maxRipples = 10;
        for (int r = 0; r < 3; r++)
        {
            if (_ripples.Count >= maxRipples) _ripples.RemoveAt(0);
            _ripples.Add(new RippleFx
            {
                X = cx,
                Y = cy,
                MaxRadius = 68.0 + r * 34.0,
                Age = -r * 0.14,
                Duration = 1.25 + r * 0.25,
                IsNibble = false
            });
        }

        // Joyful plume of 14 luminous rising glass bubbles (bounded at 24 max)
        const int maxNibbleBubbles = 24;
        for (int i = 0; i < 14; i++)
        {
            if (_nibbleBubbles.Count >= maxNibbleBubbles) _nibbleBubbles.RemoveAt(0);
            _nibbleBubbles.Add(new NibbleBubble
            {
                X = cx + (_rng.NextDouble() - 0.5) * 140.0,
                Y = cy + (_rng.NextDouble() - 0.3) * 85.0,
                Vx = (_rng.NextDouble() - 0.5) * 24.0,
                Vy = -(42.0 + _rng.NextDouble() * 52.0),
                Radius = 2.6 + _rng.NextDouble() * 4.4,
                Age = 0,
                Duration = 1.8 + _rng.NextDouble() * 1.4
            });
        }

        _fxDirty = true;
    }

    private static List<AquariumSpecies> BuildTargetRoster(AquariumSpecies mask, int totalCount)
    {
        AquariumSpecies[] allSpecies =
        [
            AquariumSpecies.MantaRay,
            AquariumSpecies.GlassJellyfish,
            AquariumSpecies.Koi,
            AquariumSpecies.Angelfish,
            AquariumSpecies.Betta,
            AquariumSpecies.NeonGlass,
            AquariumSpecies.Clownfish,
            AquariumSpecies.NeonTetra
        ];

        var active = new List<AquariumSpecies>(8);
        foreach (var sp in allSpecies)
        {
            if ((mask & sp) != 0) active.Add(sp);
        }
        if (active.Count == 0) active.Add(AquariumSpecies.Koi);

        var roster = new List<AquariumSpecies>(totalCount);

        // Give Neon Tetras a cohesive mini-school (5-8 fish) when budget allows
        bool hasNeon = active.Contains(AquariumSpecies.NeonTetra);
        if (hasNeon && active.Count > 1)
        {
            int othersCount = active.Count - 1;
            int minForOthers = Math.Min(othersCount, Math.Max(1, totalCount - 5));
            int neonBudget = Math.Clamp(totalCount - minForOthers, Math.Min(5, totalCount), Math.Min(7, totalCount));
            if (totalCount < 7) neonBudget = Math.Max(2, totalCount / 2);

            for (int i = 0; i < neonBudget && roster.Count < totalCount; i++)
                roster.Add(AquariumSpecies.NeonTetra);

            var others = active.Where(s => s != AquariumSpecies.NeonTetra).ToList();
            int idx = 0;
            while (roster.Count < totalCount)
            {
                // Cap giant Manta Rays to at most 2 unless it's the only other species
                var candidate = others[idx % others.Count];
                if (candidate == AquariumSpecies.MantaRay && others.Count > 1 &&
                    roster.Count(s => s == AquariumSpecies.MantaRay) >= 2)
                {
                    idx++;
                    continue;
                }
                roster.Add(candidate);
                idx++;
            }
        }
        else
        {
            int idx = 0;
            while (roster.Count < totalCount)
            {
                var candidate = active[idx % active.Count];
                if (candidate == AquariumSpecies.MantaRay && active.Count > 1 &&
                    roster.Count(s => s == AquariumSpecies.MantaRay) >= 2)
                {
                    idx++;
                    continue;
                }
                roster.Add(candidate);
                idx++;
            }
        }

        return roster;
    }

    private Point PickSpawnPoint(double w, double h)
    {
        if (_monitorRects.Count > 0)
        {
            Rect r = _monitorRects[_rng.Next(_monitorRects.Count)];
            double padX = Math.Min(90, r.Width * 0.15);
            double padY = Math.Min(90, r.Height * 0.15);
            return new Point(
                r.Left + padX + _rng.NextDouble() * Math.Max(10, r.Width - padX * 2),
                r.Top + padY + _rng.NextDouble() * Math.Max(10, r.Height - padY * 2));
        }
        return new Point(
            80 + _rng.NextDouble() * Math.Max(10, w - 160),
            80 + _rng.NextDouble() * Math.Max(10, h - 160));
    }

    private Creature SpawnCreature(
        AquariumSpecies species,
        double w,
        double h,
        int index,
        Point? schoolOrigin,
        double? schoolAngle)
    {
        Point pos = schoolOrigin.HasValue
            ? new Point(
                Math.Clamp(schoolOrigin.Value.X + (_rng.NextDouble() - 0.5) * 90, 60, w - 60),
                Math.Clamp(schoolOrigin.Value.Y + (_rng.NextDouble() - 0.5) * 65, 60, h - 60))
            : PickSpawnPoint(w, h);

        double randomScale = 0.8 + _rng.NextDouble() * 0.4; // 0.8x - 1.2x natural individuality

        (OrientationMode orient, int depth, double baseScale, double minSpd, double maxSpd, double phaseRate, double radius, double layerOpacity) = species switch
        {
            AquariumSpecies.MantaRay => (OrientationMode.TopDown360, 0, 1.15, 24.0, 35.0, 2.0, 118.0, 0.78),
            AquariumSpecies.GlassJellyfish => (OrientationMode.VerticalPulse, 0, 0.96, 14.0, 24.0, 2.3, 92.0, 0.84),
            AquariumSpecies.Koi => (OrientationMode.TopDown360, 0, 1.04, 36.0, 50.0, 4.0, 88.0, 0.88),
            AquariumSpecies.Angelfish => (OrientationMode.SideUpright, 1, 0.95, 28.0, 42.0, 3.2, 82.0, 0.93),
            AquariumSpecies.Betta => (OrientationMode.TopDown360, 1, 0.95, 26.0, 40.0, 3.4, 82.0, 0.95),
            AquariumSpecies.NeonGlass => (OrientationMode.TopDown360, 1, 0.94, 44.0, 62.0, 4.4, 72.0, 0.96),
            AquariumSpecies.Clownfish => (OrientationMode.SideUpright, 2, 0.88, 46.0, 64.0, 6.2, 64.0, 0.99),
            _ => (OrientationMode.SideUpright, 2, 0.78, 66.0, 86.0, 7.6, 36.0, 1.0) // NeonTetra
        };

        double angle = schoolAngle ?? (orient == OrientationMode.SideUpright
            ? ((_rng.Next(2) == 0 ? 0.0 : Math.PI) + (_rng.NextDouble() - 0.5) * 0.4)
            : _rng.NextDouble() * Math.PI * 2.0);

        double baseSpeed = minSpd + _rng.NextDouble() * (maxSpd - minSpd);
        var transform = new MatrixTransform();
        var visual = new DrawingVisual
        {
            Transform = transform,
            Opacity = layerOpacity
        };

        return new Creature
        {
            Species = species,
            Orientation = orient,
            DepthLayer = depth,
            VariantIndex = index % AquariumSpeciesRenderer.GetVariantCount(species),
            X = pos.X,
            Y = pos.Y,
            Angle = angle,
            FacingDir = Math.Cos(angle) >= 0 ? 1.0 : -1.0,
            Speed = baseSpeed,
            BaseSpeed = baseSpeed,
            TargetSpeed = baseSpeed,
            SpeedTimer = 1.6 + _rng.NextDouble() * 4.0,
            WanderAngle = angle,
            Phase = _rng.NextDouble() * Math.PI * 2.0,
            PhaseRate = phaseRate * (0.88 + _rng.NextDouble() * 0.24),
            BobPhase = _rng.NextDouble() * Math.PI * 2.0,
            Scale = baseScale * randomScale,
            PersonalRadius = radius,
            Visual = visual,
            Transform = transform
        };
    }

    private void EnsureBubbles()
    {
        double w = Math.Max(300, ActualWidth);
        double h = Math.Max(200, ActualHeight);
        int targetCount = Math.Clamp((int)(w / 320.0), 6, 12);

        while (_bubbles.Count < targetCount)
        {
            _bubbles.Add(new Bubble
            {
                X = _rng.NextDouble() * w,
                Y = _rng.NextDouble() * h,
                Radius = 2.0 + _rng.NextDouble() * 3.8,
                RiseSpeed = 14.0 + _rng.NextDouble() * 18.0,
                WobblePhase = _rng.NextDouble() * Math.PI * 2.0,
                WobbleAmp = 6.0 + _rng.NextDouble() * 12.0
            });
        }

        if (_bubbles.Count > targetCount)
            _bubbles.RemoveRange(targetCount, _bubbles.Count - targetCount);
    }

    /// <summary>
    /// Builds swaying kelp, coral fans, and seabed pebbles individually along the bottom WorkArea edge
    /// of EVERY connected monitor (primary + secondary, scaled proportionally to each monitor's width).
    /// </summary>
    private void RebuildSeabedsForAllMonitors()
    {
        _monitorSeabeds.Clear();

        List<Rect> areas = _seabedWorkAreasLocal.Count > 0
            ? _seabedWorkAreasLocal
            : (ActualWidth > 100 && ActualHeight > 100
                ? [new Rect(0, 0, ActualWidth, ActualHeight)]
                : []);

        for (int m = 0; m < areas.Count; m++)
        {
            Rect area = areas[m];
            if (area.Width < 120 || area.Height < 120) continue;

            var sb = new MonitorSeabed { WorkArea = area };

            // Determine cluster layout scaled by monitor width (keeping center bottom tidy for Dock)
            double[] relPositions = area.Width >= 1900
                ? [0.025, 0.048, 0.074, 0.105, 0.14, 0.24, 0.265, 0.735, 0.76, 0.86, 0.895, 0.926, 0.952, 0.975]
                : area.Width >= 1350
                    ? [0.028, 0.055, 0.085, 0.118, 0.155, 0.845, 0.882, 0.915, 0.945, 0.972]
                    : [0.032, 0.064, 0.098, 0.135, 0.865, 0.902, 0.936, 0.968];

            for (int i = 0; i < relPositions.Length; i++)
            {
                double x = area.Left + area.Width * relPositions[i];
                sb.Kelp.Add(new KelpStrand
                {
                    X = x,
                    Height = 50.0 + ((i + m) % 3) * 24.0,
                    Width = 8.8 + ((i + m) % 2) * 3.4,
                    PhaseOffset = i * 0.82 + m * 1.7,
                    ToneIndex = (i + m) % KelpBrushes.Length
                });
            }

            // Frosted Liquid Glass coral fans anchored to left & right corners of each monitor (plus inner accents on ultrawide)
            sb.Corals.Add((area.Left + area.Width * 0.068, IsViolet: (m & 1) == 1, Dir: 1.0));
            sb.Corals.Add((area.Left + area.Width * 0.932, IsViolet: (m & 1) == 0, Dir: -1.0));
            if (area.Width >= 1900)
            {
                sb.Corals.Add((area.Left + area.Width * 0.252, IsViolet: true, Dir: 1.0));
                sb.Corals.Add((area.Left + area.Width * 0.748, IsViolet: false, Dir: -1.0));
            }

            // Smooth seabed pebbles along bottom corners of each monitor
            sb.Pebbles.Add((area.Left + area.Width * 0.05, 22, 7));
            sb.Pebbles.Add((area.Left + area.Width * 0.095, 15, 5.5));
            sb.Pebbles.Add((area.Left + area.Width * 0.95, 24, 7.5));
            sb.Pebbles.Add((area.Left + area.Width * 0.905, 14, 5.0));
            if (area.Width >= 1900)
            {
                sb.Pebbles.Add((area.Left + area.Width * 0.25, 17, 5.5));
                sb.Pebbles.Add((area.Left + area.Width * 0.75, 17, 5.5));
            }

            _monitorSeabeds.Add(sb);
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_isPaused || !_isRunning) return;

        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastFrameTime;
        if (dt < _minFrameInterval) return;

        _lastFrameTime = now;
        if (dt > 0.045) dt = 0.045; // Prevent fish teleportation on OS hiccups

        _tickCounter++;
        _envTime += dt;

        UpdateFoodAndFx(dt);
        UpdateAndRenderCreatures(dt);

        // Render Feeding FX (pellets, ripples, nibble bubbles, hold countdown arc) only when active
        if (_fxDirty || _pellets.Count > 0 || _ripples.Count > 0 || _nibbleBubbles.Count > 0 || _holdIndicatorPos.HasValue)
        {
            RenderFoodAndFx();
        }

        // Slow-moving bubbles at half rate (~15 FPS)
        if ((_tickCounter & 1) == 0)
            UpdateAndRenderBubbles(dt * 2.0);

        // Gently swaying kelp at ~3.5 FPS (WaterTint & Corals are static = 0% per-frame cost!)
        if (_seabedEnabled && (_tickCounter % 8) == 0)
            RenderSeabedKelp();
    }

    private void UpdateAndRenderCreatures(double dt)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        int count = _creatures.Count;
        const double margin = 115.0;
        const double twoPi = Math.PI * 2.0;

        for (int i = 0; i < count; i++)
        {
            Creature c = _creatures[i];

            if (c.Species == AquariumSpecies.GlassJellyfish)
            {
                UpdateJellyfish(c, dt, w, h, margin, twoPi);
                continue;
            }

            if (c.NibblePauseTimer > 0)
                c.NibblePauseTimer = Math.Max(0, c.NibblePauseTimer - dt);
            if (c.EatCooldownRemaining > 0)
                c.EatCooldownRemaining = Math.Max(0, c.EatCooldownRemaining - dt);

            // Check if food is available AND this fish is NOT on its 20s individual eat cooldown
            bool canSeekFood = _pellets.Count > 0 && c.EatCooldownRemaining <= 0;
            int nearestFoodIdx = canSeekFood ? FindNearestPelletIndex(c.X, c.Y) : -1;
            bool isSeekingFood = nearestFoodIdx >= 0 && c.Species != AquariumSpecies.MantaRay;
            bool isGentleApproach = nearestFoodIdx >= 0 && c.Species == AquariumSpecies.MantaRay;

            // 1. Speed cadence (Betta glides & pauses longer, Clownfish bursts playfully)
            c.SpeedTimer -= dt;
            if (c.SpeedTimer <= 0)
            {
                if (c.Species == AquariumSpecies.Betta)
                {
                    c.SpeedTimer = 2.4 + _rng.NextDouble() * 4.5;
                    c.TargetSpeed = c.BaseSpeed * (0.38 + _rng.NextDouble() * 0.85);
                }
                else if (c.Species == AquariumSpecies.Clownfish)
                {
                    c.SpeedTimer = 0.9 + _rng.NextDouble() * 2.0;
                    c.TargetSpeed = c.BaseSpeed * (0.65 + _rng.NextDouble() * 0.65);
                }
                else
                {
                    c.SpeedTimer = 2.2 + _rng.NextDouble() * 4.2;
                    c.TargetSpeed = c.BaseSpeed * (0.72 + _rng.NextDouble() * 0.56);
                }
            }
            c.Speed += (c.TargetSpeed - c.Speed) * Math.Min(1.0, dt * 1.5);

            // 2. Wander steering OR SEEK_FOOD steering toward nearest pellet (even across monitors!)
            double steerX, steerY;
            if (isSeekingFood)
            {
                FoodPellet target = _pellets[nearestFoodIdx];
                double fdx = target.X - c.X;
                double fdy = target.Y - c.Y;
                double fdist = Math.Sqrt(fdx * fdx + fdy * fdy);

                double nibbleRadius = Math.Max(15.0, 20.0 * c.Scale);
                if (fdist <= nibbleRadius)
                {
                    // Atomically remove pellet in this exact frame so no other fish eats the same pellet
                    EatPellet(nearestFoodIdx, target.X, target.Y);
                    c.NibblePauseTimer = 0.24; // Brief gulp pause
                    c.EatCooldownRemaining = EatCooldownSeconds; // 20s individual cooldown -> return to WANDER/SCHOOLING
                    isSeekingFood = false;
                    steerX = Math.Cos(c.Angle) * 20.0;
                    steerY = Math.Sin(c.Angle) * 20.0;
                }
                else
                {
                    double invD = 1.0 / Math.Max(1.0, fdist);
                    steerX = fdx * invD * 220.0;
                    steerY = fdy * invD * 220.0;
                }
            }
            else
            {
                double wanderJitter = c.Species == AquariumSpecies.MantaRay ? 0.65 :
                                      c.Species == AquariumSpecies.Angelfish ? 0.95 : 1.75;
                c.WanderAngle += (_rng.NextDouble() - 0.5) * wanderJitter * dt;
                steerX = Math.Cos(c.WanderAngle) * 26.0;
                steerY = Math.Sin(c.WanderAngle) * (c.Species == AquariumSpecies.Angelfish ? 10.0 : 26.0);

                // Mini Manta Ray gently curves closer to food without rushing
                if (isGentleApproach)
                {
                    FoodPellet target = _pellets[nearestFoodIdx];
                    double fdx = target.X - c.X;
                    double fdy = target.Y - c.Y;
                    double fdist = Math.Max(1.0, Math.Sqrt(fdx * fdx + fdy * fdy));
                    steerX += (fdx / fdist) * 42.0;
                    steerY += (fdy / fdist) * 42.0;
                }
            }

            // 3. Boids: strong schooling for NeonTetra, gentle inter-species personal-space avoidance for everyone
            double sepX = 0, sepY = 0;
            double aliX = 0, aliY = 0;
            double cohX = 0, cohY = 0;
            int schoolNeighbors = 0;

            bool isNeon = c.Species == AquariumSpecies.NeonTetra;
            double schoolRadiusSq = isNeon ? 78400.0 : 40000.0; // 280px for Neon school, 200px otherwise

            for (int j = 0; j < count; j++)
            {
                if (i == j) continue;
                Creature o = _creatures[j];
                double dx = o.X - c.X;
                double dy = o.Y - c.Y;
                double distSq = dx * dx + dy * dy;

                if (distSq <= 0.001 || distSq > schoolRadiusSq) continue;
                double dist = Math.Sqrt(distSq);

                double desiredSep = (isNeon && o.Species == AquariumSpecies.NeonTetra)
                    ? 34.0
                    : (c.PersonalRadius + o.PersonalRadius) * 0.55;

                if (dist < desiredSep)
                {
                    double push = (desiredSep - dist) / desiredSep;
                    double strength = (isNeon && o.Species == AquariumSpecies.NeonTetra) ? 115.0 : 88.0;
                    double inv = push * strength / dist;
                    sepX -= dx * inv;
                    sepY -= dy * inv;
                }
                else if (isNeon && o.Species == AquariumSpecies.NeonTetra)
                {
                    aliX += Math.Cos(o.Angle);
                    aliY += Math.Sin(o.Angle);
                    cohX += o.X;
                    cohY += o.Y;
                    schoolNeighbors++;
                }
                else if (!isNeon && o.Species == c.Species && c.Species is AquariumSpecies.Koi or AquariumSpecies.Clownfish)
                {
                    aliX += Math.Cos(o.Angle);
                    aliY += Math.Sin(o.Angle);
                    cohX += o.X;
                    cohY += o.Y;
                    schoolNeighbors++;
                }
            }

            if (schoolNeighbors > 0)
            {
                double invN = 1.0 / schoolNeighbors;
                if (isNeon)
                {
                    // Strong cohesive flowing ribbon school for Neon Tetras
                    steerX += (aliX * invN) * 68.0 + (cohX * invN - c.X) * 0.36;
                    steerY += (aliY * invN) * 68.0 + (cohY * invN - c.Y) * 0.36;
                }
                else
                {
                    steerX += (aliX * invN) * 14.0 + (cohX * invN - c.X) * 0.06;
                    steerY += (aliY * invN) * 14.0 + (cohY * invN - c.Y) * 0.06;
                }
            }
            steerX += sepX;
            steerY += sepY;

            // 4. Outer boundary graceful turning
            if (c.X < margin) steerX += (margin - c.X) * 2.0;
            else if (c.X > w - margin) steerX -= (c.X - (w - margin)) * 2.0;

            double bottomLimit = _seabedEnabled ? Math.Max(margin, 140.0) : margin;
            if (c.Y < margin) steerY += (margin - c.Y) * 2.0;
            else if (c.Y > h - bottomLimit) steerY -= (c.Y - (h - bottomLimit)) * 2.0;

            // 5. Multi-monitor L-shape dead-space guidance back into active monitor area
            if (_monitorRects.Count > 1 && !IsInsideAnyMonitor(c.X, c.Y))
            {
                Point target = FindNearestMonitorCenter(c.X, c.Y);
                double dx = target.X - c.X;
                double dy = target.Y - c.Y;
                double d = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
                steerX += (dx / d) * 130.0;
                steerY += (dy / d) * 130.0;
            }

            // Integrate heading
            double seekBoost = isSeekingFood ? 1.78 : (isGentleApproach ? 1.15 : 1.0);
            double nibbleSlow = c.NibblePauseTimer > 0 ? 0.32 : 1.0;
            double desiredSpeed = c.Speed * _speedMultiplier * seekBoost * nibbleSlow;
            double cosA = Math.Cos(c.Angle);
            double sinA = Math.Sin(c.Angle);
            double steerWeight = isSeekingFood ? 2.5 : 1.65;
            double curVx = cosA * desiredSpeed + steerX * dt * steerWeight;
            double curVy = sinA * desiredSpeed + steerY * dt * steerWeight;

            // Angelfish prefers serene horizontal gliding unless actively diving for food
            if (c.Species == AquariumSpecies.Angelfish && !isSeekingFood)
                curVy *= 0.86;

            double targetAngle = Math.Atan2(curVy, curVx);
            double angleDiff = WrapAngle(targetAngle - c.Angle);
            double maxTurnBase = c.Species == AquariumSpecies.MantaRay ? 0.72 :
                                 c.Species == AquariumSpecies.Angelfish ? 1.15 :
                                 c.Species == AquariumSpecies.NeonTetra ? 2.6 : 1.65;
            if (isSeekingFood) maxTurnBase *= 1.85;
            double maxTurn = (maxTurnBase + 0.45 * _speedMultiplier) * dt;
            c.Angle += Math.Clamp(angleDiff, -maxTurn, maxTurn);
            c.WanderAngle = c.Angle + Math.Clamp(WrapAngle(c.WanderAngle - c.Angle), -0.9, 0.9);

            cosA = Math.Cos(c.Angle);
            sinA = Math.Sin(c.Angle);

            // Clownfish lively vertical bobbing
            double bobVy = 0;
            if (c.Species == AquariumSpecies.Clownfish)
            {
                c.BobPhase += dt * (4.8 * _speedMultiplier);
                bobVy = Math.Sin(c.BobPhase) * 20.0;
            }

            c.X = Math.Clamp(c.X + cosA * desiredSpeed * dt, -50, w + 50);
            c.Y = Math.Clamp(c.Y + (sinA * desiredSpeed + bobVy) * dt, -50, h + 50);

            // Advance swim animation phase
            c.Phase += dt * (c.PhaseRate + desiredSpeed * 0.042);
            if (c.Phase >= twoPi) c.Phase -= twoPi;

            // Build transform respecting species orientation (TopDown vs SideUpright!)
            double s = c.Scale;
            if (c.Orientation == OrientationMode.SideUpright)
            {
                if (cosA > 0.14) c.FacingDir = 1.0;
                else if (cosA < -0.14) c.FacingDir = -1.0;

                double maxPitch = c.Species == AquariumSpecies.Angelfish ? 0.28 : 0.42;
                double pitch = Math.Clamp(Math.Atan2(sinA, Math.Max(0.25, Math.Abs(cosA))), -maxPitch, maxPitch);
                double cp = Math.Cos(pitch);
                double sp = Math.Sin(pitch);
                double fx = c.FacingDir;

                // Horizontal flip (fx) applied before pitch tilt so fish is ALWAYS upright!
                c.Transform.Matrix = new Matrix(
                    fx * cp * s,
                    sp * s,
                    -fx * sp * s,
                    cp * s,
                    c.X,
                    c.Y);
            }
            else
            {
                c.Transform.Matrix = new Matrix(cosA * s, sinA * s, -sinA * s, cosA * s, c.X, c.Y);
            }

            UpdateCreatureVisualFrame(c, twoPi);
        }
    }

    private void UpdateJellyfish(Creature c, double dt, double w, double h, double margin, double twoPi)
    {
        // Rhythmic pulsing bell cycle: push upward on contraction, drift gently down on expansion
        c.Phase += dt * c.PhaseRate * (0.7 + 0.3 * _speedMultiplier);
        if (c.Phase >= twoPi) c.Phase -= twoPi;

        double thrust = Math.Max(0.0, -Math.Cos(c.Phase)); // Smooth pulse burst
        c.WanderAngle += (_rng.NextDouble() - 0.5) * 0.7 * dt;

        double vx = Math.Sin(c.WanderAngle) * (12.0 + thrust * 18.0) * _speedMultiplier;
        double vy = (9.5 - thrust * 40.0) * _speedMultiplier; // Gently sinks between upward pulses

        if (c.EatCooldownRemaining > 0)
            c.EatCooldownRemaining = Math.Max(0, c.EatCooldownRemaining - dt);

        // Gentle drift toward nearby food only when not on cooldown
        if (_pellets.Count > 0 && c.EatCooldownRemaining <= 0)
        {
            int idx = FindNearestPelletIndex(c.X, c.Y);
            if (idx >= 0)
            {
                var p = _pellets[idx];
                double dx = p.X - c.X;
                double dy = p.Y - c.Y;
                double dSq = dx * dx + dy * dy;
                if (dSq < 320.0 * 320.0)
                {
                    vx += Math.Clamp(dx * 0.08, -14.0, 14.0);
                    vy += Math.Clamp(dy * 0.05, -10.0, 10.0);
                }
            }
        }

        // Soft screen boundary containment
        if (c.X < margin) vx += (margin - c.X) * 0.55;
        else if (c.X > w - margin) vx -= (c.X - (w - margin)) * 0.55;

        if (c.Y < margin + 20) vy += (margin + 20 - c.Y) * 0.65;
        else if (c.Y > h - margin - 40) vy -= (c.Y - (h - margin - 40)) * 0.85;

        if (_monitorRects.Count > 1 && !IsInsideAnyMonitor(c.X, c.Y))
        {
            Point target = FindNearestMonitorCenter(c.X, c.Y);
            vx += Math.Clamp((target.X - c.X) * 0.25, -35, 35);
            vy += Math.Clamp((target.Y - c.Y) * 0.25, -35, 35);
        }

        c.X = Math.Clamp(c.X + vx * dt, -30, w + 30);
        c.Y = Math.Clamp(c.Y + vy * dt, -30, h + 30);

        // Gentle upright tilt aligned with drift (±18 deg)
        double tilt = Math.Clamp(vx * 0.011, -0.30, 0.30);
        double ct = Math.Cos(tilt);
        double st = Math.Sin(tilt);
        double s = c.Scale;
        c.Transform.Matrix = new Matrix(ct * s, st * s, -st * s, ct * s, c.X, c.Y);

        UpdateCreatureVisualFrame(c, twoPi);
    }

    private static void UpdateCreatureVisualFrame(Creature c, double twoPi)
    {
        int frameIdx = (int)(c.Phase / twoPi * AquariumSpeciesRenderer.FrameCount) % AquariumSpeciesRenderer.FrameCount;
        if (frameIdx < 0) frameIdx += AquariumSpeciesRenderer.FrameCount;

        if (frameIdx != c.LastFrameIndex)
        {
            c.LastFrameIndex = frameIdx;
            SpeciesSpriteFrame sprite = AquariumSpeciesRenderer.GetFrame(c.Species, c.VariantIndex, frameIdx);
            using DrawingContext dc = c.Visual.RenderOpen();
            dc.DrawImage(sprite.Bitmap, sprite.DrawRect);
        }
    }

    private int FindNearestPelletIndex(double x, double y)
    {
        int bestIdx = -1;
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < _pellets.Count; i++)
        {
            FoodPellet p = _pellets[i];
            double dx = p.X - x;
            double dy = p.Y - y;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private void EatPellet(int index, double x, double y)
    {
        if (index >= 0 && index < _pellets.Count)
            _pellets.RemoveAt(index);

        if (_ripples.Count < 10)
        {
            _ripples.Add(new RippleFx
            {
                X = x,
                Y = y,
                MaxRadius = 17.0,
                Age = 0,
                Duration = 0.42,
                IsNibble = true
            });
        }

        for (int k = 0; k < 2 && _nibbleBubbles.Count < 24; k++)
        {
            _nibbleBubbles.Add(new NibbleBubble
            {
                X = x + (_rng.NextDouble() - 0.5) * 8.0,
                Y = y + (_rng.NextDouble() - 0.5) * 6.0,
                Vx = (_rng.NextDouble() - 0.5) * 18.0,
                Vy = -(22.0 + _rng.NextDouble() * 20.0),
                Radius = 1.4 + _rng.NextDouble() * 1.6,
                Age = 0,
                Duration = 0.75 + _rng.NextDouble() * 0.35
            });
        }
        _fxDirty = true;
    }

    private double ResolvePelletFloorY(double x, double y, double fallbackHeight)
    {
        if (_seabedWorkAreasLocal.Count == 0)
            return Math.Max(100, fallbackHeight - 12);

        double bestFloor = double.MaxValue;
        for (int i = 0; i < _seabedWorkAreasLocal.Count; i++)
        {
            Rect r = _seabedWorkAreasLocal[i];
            if (x >= r.Left - 20 && x <= r.Right + 20 && r.Bottom >= y - 10)
            {
                if (r.Bottom < bestFloor)
                    bestFloor = r.Bottom;
            }
        }
        return bestFloor < double.MaxValue ? bestFloor - 10 : Math.Max(100, fallbackHeight - 12);
    }

    private void UpdateFoodAndFx(double dt)
    {
        double h = ActualHeight;

        for (int i = _pellets.Count - 1; i >= 0; i--)
        {
            FoodPellet p = _pellets[i];
            p.Age += dt;
            p.WobblePhase += dt * 2.4;
            p.X += Math.Sin(p.WobblePhase) * p.WobbleAmp * dt;

            double bottomFloor = ResolvePelletFloorY(p.X, p.Y, h);
            if (p.Y < bottomFloor)
                p.Y = Math.Min(bottomFloor, p.Y + p.FallSpeed * dt);

            if (p.Age >= p.MaxLifetime)
            {
                _pellets.RemoveAt(i);
                _fxDirty = true;
            }
        }

        for (int i = _ripples.Count - 1; i >= 0; i--)
        {
            _ripples[i].Age += dt;
            if (_ripples[i].Age >= _ripples[i].Duration)
            {
                _ripples.RemoveAt(i);
                _fxDirty = true;
            }
        }

        for (int i = _nibbleBubbles.Count - 1; i >= 0; i--)
        {
            NibbleBubble b = _nibbleBubbles[i];
            b.Age += dt;
            b.X += b.Vx * dt;
            b.Y += b.Vy * dt;
            if (b.Age >= b.Duration)
            {
                _nibbleBubbles.RemoveAt(i);
                _fxDirty = true;
            }
        }
    }

    private void RenderFoodAndFx()
    {
        _fxDirty = false;
        using DrawingContext dc = _fxVisual.RenderOpen();

        // 1. Subtle 2s-5s hold countdown ring near cursor
        if (_holdIndicatorPos.HasValue && _holdIndicatorProgress > 0.005)
        {
            Point center = _holdIndicatorPos.Value;
            const double r = 18.0;
            dc.DrawEllipse(null, HoldTrackPen, center, r, r);
            dc.DrawEllipse(HoldCenterDot, null, center, 2.2, 2.2);

            double sweep = Math.Min(0.995, _holdIndicatorProgress) * Math.PI * 2.0;
            double startA = -Math.PI * 0.5;
            double endA = startA + sweep;
            Point startPt = new(center.X + Math.Cos(startA) * r, center.Y + Math.Sin(startA) * r);
            Point endPt = new(center.X + Math.Cos(endA) * r, center.Y + Math.Sin(endA) * r);

            var arc = new StreamGeometry();
            using (var ctx = arc.Open())
            {
                ctx.BeginFigure(startPt, false, false);
                ctx.ArcTo(endPt, new Size(r, r), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
            }
            arc.Freeze();
            dc.DrawGeometry(null, HoldArcPen, arc);
        }

        // 2. Water ripples (drop, nibble & focus celebration) — zero-allocation pre-frozen pen lookup
        for (int i = 0; i < _ripples.Count; i++)
        {
            RippleFx rp = _ripples[i];
            if (rp.Age < 0) continue;
            double t = Math.Clamp(rp.Age / rp.Duration, 0.0, 1.0);
            double ease = 1.0 - (1.0 - t) * (1.0 - t);
            double radius = (rp.IsNibble ? 2.5 : 5.0) + ease * rp.MaxRadius;
            double strength = (1.0 - t) * (1.0 - t);
            int bucket = (int)(strength * DropRipplePens.Length) - 1;
            if (bucket < 0) continue;
            if (bucket >= DropRipplePens.Length) bucket = DropRipplePens.Length - 1;

            Pen pen = rp.IsNibble ? NibbleRipplePens[bucket] : DropRipplePens[bucket];
            dc.DrawEllipse(null, pen, new Point(rp.X, rp.Y), radius, radius);

            if (!rp.IsNibble && t > 0.12)
            {
                double innerR = radius * 0.62;
                dc.DrawEllipse(null, InnerRipplePens[bucket], new Point(rp.X, rp.Y), innerR, innerR);
            }
        }

        // 3. Drifting golden-amber fish food pellets
        for (int i = 0; i < _pellets.Count; i++)
        {
            FoodPellet p = _pellets[i];
            double remaining = p.MaxLifetime - p.Age;
            double fade = remaining < 1.2 ? Math.Clamp(remaining / 1.2, 0.0, 1.0) : 1.0;

            if (fade < 0.99) dc.PushOpacity(fade);
            var center = new Point(p.X, p.Y);
            dc.DrawEllipse(PelletBrushes[p.ToneIndex], PelletRimPen, center, p.Radius, p.Radius * 0.85);
            dc.DrawEllipse(PelletHighlight, null, new Point(p.X - p.Radius * 0.3, p.Y - p.Radius * 0.28), p.Radius * 0.3, p.Radius * 0.25);
            if (fade < 0.99) dc.Pop();
        }

        // 4. Tiny nibble micro-bubbles
        for (int i = 0; i < _nibbleBubbles.Count; i++)
        {
            NibbleBubble nb = _nibbleBubbles[i];
            double fade = Math.Clamp(1.0 - nb.Age / nb.Duration, 0.0, 1.0);
            if (fade < 0.05) continue;
            dc.PushOpacity(fade);
            dc.DrawEllipse(BubbleFill, BubbleRimPen, new Point(nb.X, nb.Y), nb.Radius, nb.Radius);
            dc.Pop();
        }
    }

    private void UpdateAndRenderBubbles(double dt)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        using DrawingContext dc = _bubbleVisual.RenderOpen();
        for (int i = 0; i < _bubbles.Count; i++)
        {
            Bubble b = _bubbles[i];
            b.WobblePhase += dt * 1.6;
            b.Y -= b.RiseSpeed * dt;
            b.X += Math.Sin(b.WobblePhase) * b.WobbleAmp * dt;

            if (b.Y < -16)
            {
                b.Y = h + 12 + _rng.NextDouble() * 40;
                b.X = _rng.NextDouble() * w;
            }

            var center = new Point(b.X, b.Y);
            dc.DrawEllipse(BubbleFill, BubbleRimPen, center, b.Radius, b.Radius);
            dc.DrawEllipse(
                BubbleHighlight,
                null,
                new Point(b.X - b.Radius * 0.32, b.Y - b.Radius * 0.32),
                b.Radius * 0.28,
                b.Radius * 0.28);
        }
    }

    private void RenderWaterTintAndGodRays()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        using DrawingContext dc = _waterVisual.RenderOpen();

        // 1. Subtle aquatic teal/sapphire translucent veil (5-12% opacity)
        dc.DrawRectangle(WaterTintBrush, null, new Rect(0, 0, w, h));

        // 2. 4 soft diagonal shimmering God Rays from the top edge
        double rayH = Math.Min(h * 0.72, 760.0);
        double[] anchors = [0.16, 0.38, 0.62, 0.82];
        double[] widths = [95.0, 140.0, 115.0, 88.0];

        for (int i = 0; i < anchors.Length; i++)
        {
            double sway = Math.Sin(_envTime * 0.45 + i * 1.4) * 28.0;
            double topX = w * anchors[i] + sway;
            double topW = widths[i];
            double slant = 165.0 + i * 18.0;
            double botW = topW * 1.85;

            var ray = new StreamGeometry();
            using (var ctx = ray.Open())
            {
                ctx.BeginFigure(new Point(topX, 0), true, true);
                ctx.LineTo(new Point(topX + topW, 0), false, false);
                ctx.LineTo(new Point(topX + slant + botW, rayH), false, false);
                ctx.LineTo(new Point(topX + slant, rayH), false, false);
            }
            ray.Freeze();
            dc.DrawGeometry(GodRayBrush, null, ray);
        }
    }

    private void RenderSeabedStatic()
    {
        if (_monitorSeabeds.Count == 0)
            RebuildSeabedsForAllMonitors();
        if (_monitorSeabeds.Count == 0) return;

        using DrawingContext dc = _seabedStaticVisual.RenderOpen();

        for (int m = 0; m < _monitorSeabeds.Count; m++)
        {
            MonitorSeabed sb = _monitorSeabeds[m];
            double baseY = sb.WorkArea.Bottom;

            // Static frosted Liquid Glass coral fans on THIS monitor (0% per-frame cost!)
            for (int i = 0; i < sb.Corals.Count; i++)
            {
                var (cx, isViolet, dir) = sb.Corals[i];
                DrawCoralCluster(dc, cx, baseY, isViolet ? CoralVioletBrush : CoralPinkBrush, dir);
            }

            // Static smooth translucent seabed pebbles on THIS monitor
            for (int i = 0; i < sb.Pebbles.Count; i++)
            {
                var (px, rx, ry) = sb.Pebbles[i];
                dc.DrawEllipse(PebbleBrush, PebbleRimPen, new Point(px, baseY - ry * 0.55), rx, ry);
            }
        }
    }

    private void RenderSeabedKelp()
    {
        if (_monitorSeabeds.Count == 0)
            RebuildSeabedsForAllMonitors();
        if (_monitorSeabeds.Count == 0) return;

        using DrawingContext dc = _seabedKelpVisual.RenderOpen();

        for (int m = 0; m < _monitorSeabeds.Count; m++)
        {
            MonitorSeabed sb = _monitorSeabeds[m];
            double baseY = sb.WorkArea.Bottom;

            for (int i = 0; i < sb.Kelp.Count; i++)
            {
                KelpStrand k = sb.Kelp[i];
                double x0 = k.X;
                double sway1 = Math.Sin(_envTime * 1.15 + k.PhaseOffset) * 10.0;
                double sway2 = Math.Sin(_envTime * 1.15 + k.PhaseOffset - 1.1) * 18.0;

                var blade = new StreamGeometry();
                using (var ctx = blade.Open())
                {
                    ctx.BeginFigure(new Point(x0 - k.Width * 0.5, baseY), true, true);
                    ctx.BezierTo(
                        new Point(x0 - k.Width * 0.45 + sway1 * 0.6, baseY - k.Height * 0.4),
                        new Point(x0 - k.Width * 0.2 + sway1, baseY - k.Height * 0.78),
                        new Point(x0 + sway2, baseY - k.Height), true, false);
                    ctx.BezierTo(
                        new Point(x0 + k.Width * 0.25 + sway1, baseY - k.Height * 0.72),
                        new Point(x0 + k.Width * 0.5 + sway1 * 0.5, baseY - k.Height * 0.35),
                        new Point(x0 + k.Width * 0.5, baseY), true, false);
                }
                blade.Freeze();
                dc.DrawGeometry(KelpBrushes[k.ToneIndex], KelpRimPen, blade);
            }
        }
    }

    private void DrawCoralCluster(DrawingContext dc, double cx, double baseY, Brush fill, double dir)
    {
        double sway = Math.Sin(_envTime * 0.9 + dir) * 2.5;
        var coral = new StreamGeometry();
        using (var ctx = coral.Open())
        {
            ctx.BeginFigure(new Point(cx - 5, baseY), true, true);
            ctx.QuadraticBezierTo(new Point(cx - 12 * dir + sway, baseY - 22), new Point(cx - 22 * dir + sway, baseY - 34), true, false);
            ctx.QuadraticBezierTo(new Point(cx - 14 * dir + sway, baseY - 38), new Point(cx - 6 * dir + sway, baseY - 24), true, false);
            ctx.QuadraticBezierTo(new Point(cx - 2 * dir + sway, baseY - 44), new Point(cx + 4 * dir + sway, baseY - 46), true, false);
            ctx.QuadraticBezierTo(new Point(cx + 8 * dir + sway, baseY - 36), new Point(cx + 6 * dir + sway, baseY - 22), true, false);
            ctx.QuadraticBezierTo(new Point(cx + 16 * dir + sway, baseY - 34), new Point(cx + 22 * dir + sway, baseY - 28), true, false);
            ctx.QuadraticBezierTo(new Point(cx + 14 * dir + sway, baseY - 14), new Point(cx + 6, baseY), true, false);
        }
        coral.Freeze();
        dc.DrawGeometry(fill, CoralRimPen, coral);
    }

    private static void ClearVisual(DrawingVisual visual)
    {
        using var dc = visual.RenderOpen();
    }

    private bool IsInsideAnyMonitor(double x, double y)
    {
        for (int i = 0; i < _monitorRects.Count; i++)
        {
            if (_monitorRects[i].Contains(x, y)) return true;
        }
        return false;
    }

    private Point FindNearestMonitorCenter(double x, double y)
    {
        Point best = new(ActualWidth * 0.5, ActualHeight * 0.5);
        double bestDist = double.MaxValue;
        for (int i = 0; i < _monitorRects.Count; i++)
        {
            Rect r = _monitorRects[i];
            double cx = r.Left + r.Width * 0.5;
            double cy = r.Top + r.Height * 0.5;
            double d = (cx - x) * (cx - x) + (cy - y) * (cy - y);
            if (d < bestDist)
            {
                bestDist = d;
                best = new Point(cx, cy);
            }
        }
        return best;
    }

    private static double WrapAngle(double a)
    {
        while (a > Math.PI) a -= Math.PI * 2.0;
        while (a < -Math.PI) a += Math.PI * 2.0;
        return a;
    }

    private static Brush CreateWaterTintBrush()
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(28, 56, 189, 248), 0.0));  // ~11% cyan shimmer top
        b.GradientStops.Add(new GradientStop(Color.FromArgb(16, 14, 165, 233), 0.45)); // ~6% clear middle
        b.GradientStops.Add(new GradientStop(Color.FromArgb(30, 15, 118, 110), 1.0));  // ~12% deep teal base
        b.Freeze();
        return b;
    }

    private static Brush CreateGodRayBrush()
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1)
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(26, 224, 242, 254), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(12, 186, 230, 253), 0.55));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, 186, 230, 253), 1.0));
        b.Freeze();
        return b;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FreezePen(Color c, double thickness)
    {
        var p = new Pen(FreezeBrush(c), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        p.Freeze();
        return p;
    }
}
