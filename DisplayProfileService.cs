using System.Runtime.InteropServices;
using System.Windows;
using LiquidNook.Modules.Neon;

namespace LiquidNook;

internal readonly record struct PhysRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

internal sealed record MonitorSnapshot(
    bool IsPrimary,
    Rect MonitorDipRect,
    Rect WorkAreaDipRect,
    PhysRect MonitorPhysRect,
    PhysRect WorkAreaPhysRect);

internal sealed record DisplayTopology(
    string ProfileKey,
    string FriendlyName,
    int MonitorCount,
    Rect PrimaryWorkArea,
    List<MonitorSnapshot> Monitors);

/// <summary>
/// Pure Win32 multi-monitor detector, profile key generator, single/multi-monitor preset layout calculator,
/// and safe bounds clamper (no WinForms dependency, zero overhead).
/// </summary>
internal static class DisplayProfileService
{
    public const double SafeEdgeMargin = 24.0;
    public const double DockTaskbarMargin = 14.0;
    public const int WM_DISPLAYCHANGE = 0x007E;

    private const uint MONITORINFOF_PRIMARY = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    /// <summary>
    /// Detects all active monitors, converts coordinates cleanly to WPF DIPs,
    /// and generates a stable profile key (e.g. "single_1536x824" or "dual_top_primary_1920x1040").
    /// </summary>
    public static DisplayTopology DetectTopology()
    {
        Rect primaryWa = SystemParameters.WorkArea;
        double primaryScreenDipW = Math.Max(1.0, SystemParameters.PrimaryScreenWidth);
        double primaryScreenDipH = Math.Max(1.0, SystemParameters.PrimaryScreenHeight);

        int physW;
        int physH;
        var rawMonitors = new List<(bool IsPrimary, RECT Mon, RECT Work)>();

        // Enumerate monitors under Per-Monitor V2 DPI awareness so secondary monitors with a different
        // DPI scale (e.g. 125% secondary + 100% primary) report TRUE 1:1 physical rects and WorkAreas
        // instead of System-DPI virtualized rects (which caused floating/shrunk Aquarium seabed on secondary screens).
        using (var dpiScope = PerMonitorDpiScope.Enter())
        {
            physW = GetSystemMetrics(SM_CXSCREEN);
            physH = GetSystemMetrics(SM_CYSCREEN);

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    bool isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
                    rawMonitors.Add((isPrimary, mi.rcMonitor, mi.rcWork));
                }
                return true;
            }, IntPtr.Zero);
        }

        double scaleX = physW > 0 ? physW / primaryScreenDipW : 1.0;
        double scaleY = physH > 0 ? physH / primaryScreenDipH : 1.0;

        var monitors = new List<MonitorSnapshot>();
        foreach (var (isPrimary, mon, work) in rawMonitors)
        {
            Rect monDip = new(
                mon.Left / scaleX,
                mon.Top / scaleY,
                (mon.Right - mon.Left) / scaleX,
                (mon.Bottom - mon.Top) / scaleY);

            Rect workDip = isPrimary
                ? primaryWa
                : new Rect(
                    work.Left / scaleX,
                    work.Top / scaleY,
                    (work.Right - work.Left) / scaleX,
                    (work.Bottom - work.Top) / scaleY);

            monitors.Add(new MonitorSnapshot(
                isPrimary,
                monDip,
                workDip,
                new PhysRect(mon.Left, mon.Top, mon.Right, mon.Bottom),
                new PhysRect(work.Left, work.Top, work.Right, work.Bottom)));
        }

        if (monitors.Count == 0)
        {
            var fallbackPhys = new PhysRect(0, 0, Math.Max(100, physW), Math.Max(100, physH));
            monitors.Add(new MonitorSnapshot(
                true,
                new Rect(0, 0, primaryScreenDipW, primaryScreenDipH),
                primaryWa,
                fallbackPhys,
                fallbackPhys));
        }

        int waW = (int)Math.Round(primaryWa.Width);
        int waH = (int)Math.Round(primaryWa.Height);

        // Use stable topology keys (independent of transient taskbar height fluctuations at Windows boot)
        // so user widget arrangements are NEVER reset on restart.
        if (monitors.Count == 1)
        {
            return new DisplayTopology(
                ProfileKey: "single",
                FriendlyName: $"1 màn hình ({waW}×{waH})",
                MonitorCount: 1,
                PrimaryWorkArea: primaryWa,
                Monitors: monitors);
        }

        if (monitors.Count == 2)
        {
            var prim = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
            var sec = monitors.FirstOrDefault(m => !m.IsPrimary) ?? monitors[1];

            double dx = (sec.MonitorDipRect.Left + sec.MonitorDipRect.Width / 2.0) -
                        (prim.MonitorDipRect.Left + prim.MonitorDipRect.Width / 2.0);
            double dy = (sec.MonitorDipRect.Top + sec.MonitorDipRect.Height / 2.0) -
                        (prim.MonitorDipRect.Top + prim.MonitorDipRect.Height / 2.0);

            string rel = Math.Abs(dy) >= Math.Abs(dx)
                ? (dy < 0 ? "top" : "bottom")
                : (dx < 0 ? "left" : "right");

            string relVi = rel switch
            {
                "top" => "phụ phía trên",
                "bottom" => "phụ phía dưới",
                "left" => "phụ bên trái",
                _ => "phụ bên phải"
            };

            return new DisplayTopology(
                ProfileKey: $"dual_{rel}",
                FriendlyName: $"2 màn hình ({relVi})",
                MonitorCount: 2,
                PrimaryWorkArea: primaryWa,
                Monitors: monitors);
        }

        return new DisplayTopology(
            ProfileKey: $"multi{monitors.Count}",
            FriendlyName: $"{monitors.Count} màn hình ({waW}×{waH})",
            MonitorCount: monitors.Count,
            PrimaryWorkArea: primaryWa,
            Monitors: monitors);
    }

    /// <summary>
    /// Computes the exact PHYSICAL-pixel Aquarium bounds across single or mixed-DPI multi-monitor setups:
    /// - Single monitor: primary monitor's WorkArea in physical pixels.
    /// - Multi-monitor (2+): exact virtual screen bounding box in physical pixels (handling negative coords
    ///   and mixed DPI such as 100% external + 125%/150% laptop screen).
    /// AquariumWindow positions itself via Win32 SetWindowPos with these exact physical pixels and converts
    /// each monitor's MonitorPhysRect &amp; WorkAreaPhysRect into canvas DIPs using its actual VisualTreeHelper.GetDpi().
    /// </summary>
    public static (PhysRect OverlayPhysBounds, List<PhysRect> MonitorPhysRects, List<PhysRect> WorkAreaPhysRects)
        ComputeAquariumPhysicalBounds(DisplayTopology topology)
    {
        if (topology.MonitorCount <= 1)
        {
            var m = topology.Monitors[0];
            PhysRect wa = m.WorkAreaPhysRect;
            return (wa, new List<PhysRect> { wa }, new List<PhysRect> { wa });
        }

        int minL = int.MaxValue, minT = int.MaxValue;
        int maxR = int.MinValue, maxB = int.MinValue;

        var monRects = new List<PhysRect>(topology.Monitors.Count);
        var workRects = new List<PhysRect>(topology.Monitors.Count);

        foreach (var m in topology.Monitors)
        {
            PhysRect r = m.MonitorPhysRect;
            if (r.Left < minL) minL = r.Left;
            if (r.Top < minT) minT = r.Top;
            if (r.Right > maxR) maxR = r.Right;
            if (r.Bottom > maxB) maxB = r.Bottom;

            monRects.Add(r);
            workRects.Add(m.WorkAreaPhysRect);
        }

        if (minL >= maxR || minT >= maxB)
        {
            var m = topology.Monitors[0];
            return (m.WorkAreaPhysRect, new List<PhysRect> { m.WorkAreaPhysRect }, new List<PhysRect> { m.WorkAreaPhysRect });
        }

        return (new PhysRect(minL, minT, maxR, maxB), monRects, workRects);
    }

    /// <summary>
    /// Builds a clean, balanced preset layout for the current screen configuration.
    /// Single-monitor laptop preset follows exact proportional columns:
    /// - Left column: Google Calendar (22–26% width, 24px safe margin, above taskbar)
    /// - Center: Round Clock (28–32% workArea height)
    /// - Right column: Notebook + System Monitor (equal 22–25% width, stacked cleanly)
    /// - Bottom center: Liquid Dock HorizontalBar (14px above taskbar, centered)
    /// </summary>
    public static WidgetLayoutProfile BuildPresetForTopology(DisplayTopology topology, bool calendarExpanded)
    {
        Rect wa = topology.PrimaryWorkArea;
        const double margin = SafeEdgeMargin;
        const double shadowPad = 10.0; // Matches 10px shadow bleed on Calendar, Notebook, System Monitor
        const double verticalGap = 16.0;

        bool isSingle = topology.MonitorCount == 1;

        // 1. Left column — Google Calendar (24% width on single monitor, clamped nicely)
        double calVisualW = Math.Clamp(Math.Round(wa.Width * 0.24), 295, 365);
        double calW = calVisualW + shadowPad * 2;
        double maxCalH = Math.Max(260, wa.Height - margin * 2 + shadowPad * 2 - 20);
        double calH = Math.Min(calendarExpanded ? 515 : Math.Clamp(Math.Round(wa.Height * 0.44), 315, 420), maxCalH);
        double calLeft = wa.Left + margin - shadowPad;
        double calTop = wa.Top + margin - shadowPad;

        // 2. Right column — Notebook & System Monitor (exact equal width ~23.5% of screen)
        double rightVisualW = Math.Clamp(Math.Round(wa.Width * 0.235), 340, 410);
        double rightW = rightVisualW + shadowPad * 2;
        double rightLeft = wa.Right - rightW - margin + shadowPad;

        double availableRightH = wa.Height - margin * 2 - verticalGap;
        double perfH = Math.Clamp(Math.Round(availableRightH * 0.42), 208, 228);
        double noteH = Math.Clamp(Math.Round(availableRightH * 0.54), 220, 295);
        if (noteH + perfH + verticalGap - shadowPad * 2 > wa.Height - margin * 2)
        {
            noteH = Math.Max(205, wa.Height - margin * 2 - perfH - verticalGap + shadowPad * 2);
        }

        double noteTop = wa.Top + margin - shadowPad;
        double perfTop = noteTop + noteH - shadowPad + verticalGap - shadowPad;

        // 3. Bottom center — Liquid Dock (HorizontalBar centered 14px above taskbar on single screen)
        double estimatedDockH = 88.0;
        double estimatedDockW = Math.Min(wa.Width - margin * 2, 560.0);
        double dockLeft = isSingle
            ? wa.Left + (wa.Width - estimatedDockW) / 2.0
            : wa.Left + margin;
        double dockTop = isSingle
            ? wa.Bottom - estimatedDockH - DockTaskbarMargin
            : Math.Min(wa.Bottom - 165 - DockTaskbarMargin, calTop + calH + 10);

        // 4. Center — Round Clock (30% of workArea height on single monitor so never oversized on laptops)
        double clockSize = Math.Clamp(Math.Round(wa.Height * 0.30), 200, 320);
        double centerZoneLeft = calLeft + calW;
        double centerZoneRight = rightLeft;
        double clockLeft = (centerZoneRight - centerZoneLeft >= clockSize + 16)
            ? centerZoneLeft + (centerZoneRight - centerZoneLeft - clockSize) / 2.0
            : wa.Left + (wa.Width - clockSize) / 2.0;

        double centerZoneBottom = isSingle ? (dockTop - 16) : (wa.Bottom - margin);
        double clockTop = wa.Top + Math.Max(margin, (centerZoneBottom - wa.Top - clockSize) * 0.38);

        // 5. Optional Digital Clock (below Round Clock if enabled)
        double digW = 330, digH = 210;
        double digLeft = wa.Left + (wa.Width - digW) / 2.0;
        double digTop = Math.Min(wa.Bottom - digH - margin, clockTop + clockSize + 14);

        var profile = new WidgetLayoutProfile
        {
            DockLayout = isSingle ? DockLayoutMode.HorizontalBar : DockLayoutMode.Grid4x2,
            CalendarBounds = new WindowBounds { Left = calLeft, Top = calTop, Width = calW, Height = calH },
            AnalogClockBounds = new WindowBounds { Left = clockLeft, Top = clockTop, Width = clockSize, Height = clockSize },
            NoteBounds = new WindowBounds { Left = rightLeft, Top = noteTop, Width = rightW, Height = noteH },
            PerfBounds = new WindowBounds { Left = rightLeft, Top = perfTop, Width = rightW, Height = perfH },
            DockBounds = new WindowBounds { Left = dockLeft, Top = dockTop, Width = estimatedDockW, Height = estimatedDockH },
            ClockBounds = new WindowBounds { Left = digLeft, Top = digTop, Width = digW, Height = digH }
        };

        ClampProfileToTopology(profile, topology);
        return profile;
    }

    /// <summary>
    /// Clamps every widget's bounds safely inside active monitor workAreas so no widget is ever lost off-screen.
    /// In 1-monitor mode, strictly enforces >= 24px visual safe margin from all edges and taskbar.
    /// </summary>
    public static void ClampProfileToTopology(WidgetLayoutProfile profile, DisplayTopology topology)
    {
        ClampBounds(profile.CalendarBounds, topology, minW: 295, minH: 235, shadowPad: 10.0, edgeMargin: SafeEdgeMargin);
        ClampBounds(profile.NoteBounds, topology, minW: 320, minH: 200, shadowPad: 10.0, edgeMargin: SafeEdgeMargin);
        ClampBounds(profile.PerfBounds, topology, minW: 340, minH: 195, shadowPad: 10.0, edgeMargin: SafeEdgeMargin);
        ClampBounds(profile.AnalogClockBounds, topology, minW: 175, minH: 175, shadowPad: 4.0, edgeMargin: SafeEdgeMargin, keepSquare: true);
        ClampBounds(profile.ClockBounds, topology, minW: 280, minH: 195, shadowPad: 6.0, edgeMargin: SafeEdgeMargin);
        ClampBounds(profile.DockBounds, topology, minW: 120, minH: 76, shadowPad: 0.0, edgeMargin: DockTaskbarMargin);
    }

    public static void ClampBounds(
        WindowBounds bounds,
        DisplayTopology topology,
        double minW,
        double minH,
        double shadowPad,
        double edgeMargin,
        bool keepSquare = false)
    {
        if (bounds.Width <= 0 || double.IsNaN(bounds.Width)) bounds.Width = minW;
        if (bounds.Height <= 0 || double.IsNaN(bounds.Height)) bounds.Height = minH;

        Rect targetWa = topology.PrimaryWorkArea;

        // If multi-monitor and widget already lies meaningfully on a connected monitor, keep it on THAT monitor!
        if (topology.MonitorCount > 1 && !double.IsNaN(bounds.Left) && !double.IsNaN(bounds.Top))
        {
            double cx = bounds.Left + bounds.Width / 2.0;
            double cy = bounds.Top + bounds.Height / 2.0;
            var hostMon = topology.Monitors.FirstOrDefault(m =>
                cx >= m.WorkAreaDipRect.Left && cx <= m.WorkAreaDipRect.Right &&
                cy >= m.WorkAreaDipRect.Top && cy <= m.WorkAreaDipRect.Bottom);

            if (hostMon is not null)
                targetWa = hostMon.WorkAreaDipRect;
        }

        double effectiveOffset = Math.Max(0, edgeMargin - shadowPad);
        double maxAllowedW = Math.Max(minW, targetWa.Width - effectiveOffset * 2);
        double maxAllowedH = Math.Max(minH, targetWa.Height - effectiveOffset * 2);

        bounds.Width = Math.Clamp(bounds.Width, minW, maxAllowedW);
        bounds.Height = Math.Clamp(bounds.Height, minH, maxAllowedH);
        if (keepSquare)
        {
            double sq = Math.Min(bounds.Width, bounds.Height);
            bounds.Width = sq;
            bounds.Height = sq;
        }

        double minLeft = targetWa.Left + effectiveOffset;
        double maxLeft = Math.Max(minLeft, targetWa.Right - bounds.Width - effectiveOffset);
        double minTop = targetWa.Top + effectiveOffset;
        double maxTop = Math.Max(minTop, targetWa.Bottom - bounds.Height - effectiveOffset);

        if (double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top))
        {
            bounds.Left = minLeft;
            bounds.Top = minTop;
        }
        else
        {
            bounds.Left = Math.Clamp(bounds.Left, minLeft, maxLeft);
            bounds.Top = Math.Clamp(bounds.Top, minTop, maxTop);
        }
    }
}
