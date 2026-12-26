using System.Runtime.InteropServices;

namespace LiquidNook.Modules.Neon;

internal readonly record struct IntRect(int X0, int Y0, int X1, int Y1)
{
    public int Width => Math.Max(0, X1 - X0);
    public int Height => Math.Max(0, Y1 - Y0);
}

internal readonly record struct MonitorPhysInfo(PhysRect Bounds, double DpiScale);

/// <summary>
/// Temporarily switches the calling thread into Per-Monitor V2 DPI awareness so Win32 monitor
/// enumeration, CreateWindowExW, SetWindowPos, and UpdateLayeredWindow operate in exact 1:1 physical
/// pixels across mixed-DPI monitors (e.g., 125% secondary + 100% primary) without affecting WPF windows.
/// </summary>
internal readonly ref struct PerMonitorDpiScope
{
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    private readonly IntPtr _previous;

    private PerMonitorDpiScope(IntPtr previous) => _previous = previous;

    public static PerMonitorDpiScope Enter()
    {
        try
        {
            return new PerMonitorDpiScope(SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2));
        }
        catch
        {
            return new PerMonitorDpiScope(IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (_previous != IntPtr.Zero)
        {
            try { SetThreadDpiAwarenessContext(_previous); } catch { }
        }
    }
}

/// <summary>
/// Ported directly from FocusLED/led_focus.py (LayeredStrip):
/// A thin frameless, transparent, click-through Win32 layered overlay window along one monitor edge
/// backed by a reusable 32-bit premultiplied BGRA DIBSection (zero per-frame GDI/GC allocations).
/// </summary>
internal sealed class LayeredStrip : IDisposable
{
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_POPUP = 0x80000000;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const uint GW_HWNDPREV = 3;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_WINDOWPOSCHANGING = 0x0046;
    private const uint WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr MA_NOACTIVATE = new(3);

    private const string StripWindowClassName = "LiquidNook_NeonStripWnd";
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate StaticWndProc = StripWndProc;
    private static bool _classRegistered;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = StripWindowClassName
        };
        if (RegisterClassExW(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
        {
            _classRegistered = true;
        }
    }

    private static IntPtr StripWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return HTTRANSPARENT;
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;
            case WM_ERASEBKGND:
                return new IntPtr(1);
            case WM_WINDOWPOSCHANGING:
                var pos = Marshal.PtrToStructure<NativeInterop.WINDOWPOS>(lParam);
                if ((pos.flags & SWP_HIDEWINDOW) == 0 &&
                    (pos.flags & SWP_NOZORDER) == 0 &&
                    pos.hwndInsertAfter != HWND_TOPMOST &&
                    pos.hwndInsertAfter != HWND_TOP)
                {
                    pos.hwndInsertAfter = HWND_TOPMOST;
                    pos.flags |= SWP_NOACTIVATE;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColor0;
        public uint bmiColor1;
        public uint bmiColor2;
    }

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
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// Enumerates every active monitor in TRUE physical screen pixels (Per-Monitor V2 DPI-aware)
    /// along with each monitor's effective DPI scale (e.g. 1.0, 1.25, 1.5, 2.0) so primary &amp; secondary
    /// monitors render identical visual thickness, corner radius, and X-button clearance.
    /// </summary>
    public static List<MonitorPhysInfo> EnumPhysicalMonitorsWithDpi()
    {
        var result = new List<MonitorPhysInfo>();
        using var dpiScope = PerMonitorDpiScope.Enter();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdcMon, ref RECT rcMon, IntPtr dwData) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                var r = mi.rcMonitor;
                if (r.Right - r.Left >= 64 && r.Bottom - r.Top >= 64)
                {
                    double dpiScale = 1.0;
                    try
                    {
                        if (GetDpiForMonitor(hMon, 0 /* MDT_EFFECTIVE_DPI */, out uint dx, out uint dy) == 0 && dx >= 96)
                            dpiScale = Math.Clamp(dx / 96.0, 1.0, 3.0);
                    }
                    catch { }

                    result.Add(new MonitorPhysInfo(new PhysRect(r.Left, r.Top, r.Right, r.Bottom), dpiScale));
                }
            }
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>
    /// Enumerates every active monitor in TRUE physical screen pixels (Per-Monitor V2 DPI-aware),
    /// matching FocusLED's SetProcessDpiAwareness(2) so 125%/150% secondary monitors align 1:1 edge-to-edge.
    /// </summary>
    public static List<PhysRect> EnumPhysicalMonitors()
    {
        var result = new List<PhysRect>();
        using var _ = PerMonitorDpiScope.Enter();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                var r = mi.rcMonitor;
                if (r.Right - r.Left >= 64 && r.Bottom - r.Top >= 64)
                {
                    result.Add(new PhysRect(r.Left, r.Top, r.Right, r.Bottom));
                }
            }
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>
    /// Ported from FocusLED/music_visualizer.py (get_left_monitor_taskbar):
    /// Finds the leftmost monitor (smallest X) in TRUE physical pixels (Per-Monitor V2)
    /// and returns its bounds plus physical taskbar height.
    /// </summary>
    public static bool TryGetLeftmostMonitorTaskbar(
        out int monX, out int monY, out int monW, out int monH, out int taskbarH)
    {
        var mons = new List<(int X, int Y, int W, int H, int TbH)>();
        using var _ = PerMonitorDpiScope.Enter();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                var m = mi.rcMonitor;
                var w = mi.rcWork;
                int mw = m.Right - m.Left;
                int mh = m.Bottom - m.Top;
                if (mw >= 64 && mh >= 64)
                {
                    int tb = m.Bottom - w.Bottom;
                    if (tb <= 0) tb = 48;
                    mons.Add((m.Left, m.Top, mw, mh, tb));
                }
            }
            return true;
        }, IntPtr.Zero);

        if (mons.Count == 0)
        {
            monX = monY = monW = monH = taskbarH = 0;
            return false;
        }

        mons.Sort((a, b) => a.X.CompareTo(b.X));
        var left = mons[0];
        monX = left.X;
        monY = left.Y;
        monW = left.W;
        monH = left.H;
        taskbarH = left.TbH;
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string? lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginDeferWindowPos(int nNumWindows);

    [DllImport("user32.dll")]
    private static extern IntPtr DeferWindowPos(
        IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hWnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }

    public int MonitorScaledW { get; }
    public int MonitorScaledH { get; }
    public double CornerRadiusScaled { get; }
    public double PerimeterTotalLen { get; }

    public IntRect RenderBox { get; }
    public IntRect PreCrop { get; }
    public int ResizeW { get; }
    public int ResizeH { get; }
    public int PostCropX0 { get; }
    public int PostCropY0 { get; }

    public int CanvasW => RenderBox.Width;
    public int CanvasH => RenderBox.Height;
    public int BufSize { get; }

    // Pre-allocated working buffers so steady-state frames generate zero GC allocations
    internal readonly byte[] CanvasBgra;
    internal readonly byte[] BlurTmpBgra;
    internal readonly byte[] CoreBgra;
    internal readonly byte[] HaloBgra;
    internal readonly byte[] PreCropBgra;
    internal readonly byte[] OutputBgra;

    private IntPtr _hwnd;
    private IntPtr _hdcScreen;
    private IntPtr _hdcMem;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bits;
    private POINT _ptDst;
    private POINT _ptSrc;
    private SIZE _size;
    private bool _isVisible;
    private bool _disposed;

    public IntPtr Handle => _hwnd;
    public bool IsValid => !_disposed && _hwnd != IntPtr.Zero && _bits != IntPtr.Zero;

    public LayeredStrip(
        int x,
        int y,
        int width,
        int height,
        int monitorScaledW,
        int monitorScaledH,
        double cornerRadiusScaled,
        double perimeterTotalLen,
        IntRect renderBox,
        IntRect preCrop,
        int resizeW,
        int resizeH,
        int postCropX0,
        int postCropY0,
        bool allocateBlurBuffers = true)
    {
        X = x;
        Y = y;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        MonitorScaledW = monitorScaledW;
        MonitorScaledH = monitorScaledH;
        CornerRadiusScaled = cornerRadiusScaled;
        PerimeterTotalLen = perimeterTotalLen;

        RenderBox = renderBox;
        PreCrop = preCrop;
        ResizeW = Math.Max(1, resizeW);
        ResizeH = Math.Max(1, resizeH);
        PostCropX0 = postCropX0;
        PostCropY0 = postCropY0;
        BufSize = Width * Height * 4;

        if (allocateBlurBuffers)
        {
            int canvasBytes = Math.Max(4, CanvasW * CanvasH * 4);
            CanvasBgra = new byte[canvasBytes];
            BlurTmpBgra = new byte[canvasBytes];
            CoreBgra = new byte[canvasBytes];
            HaloBgra = new byte[canvasBytes];
            PreCropBgra = new byte[Math.Max(4, PreCrop.Width * PreCrop.Height * 4)];
        }
        else
        {
            CanvasBgra = [];
            BlurTmpBgra = [];
            CoreBgra = [];
            HaloBgra = [];
            PreCropBgra = [];
        }
        OutputBgra = new byte[BufSize];

        EnsureWindowClassRegistered();
        string className = _classRegistered ? StripWindowClassName : "STATIC";
        IntPtr hInst = _classRegistered ? GetModuleHandleW(null) : IntPtr.Zero;

        const uint exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        using (PerMonitorDpiScope.Enter())
        {
            _hwnd = CreateWindowExW(
                exStyle,
                className,
                null,
                WS_POPUP,
                X,
                Y,
                Width,
                Height,
                IntPtr.Zero,
                IntPtr.Zero,
                hInst,
                IntPtr.Zero);
        }

        if (_hwnd == IntPtr.Zero)
            return;

        _hdcScreen = GetDC(IntPtr.Zero);
        _hdcMem = CreateCompatibleDC(_hdcScreen);

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // Top-down DIB (exact FocusLED layout)
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        _hBitmap = CreateDIBSection(_hdcMem, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        if (_hBitmap != IntPtr.Zero)
        {
            _oldBitmap = SelectObject(_hdcMem, _hBitmap);
        }

        _ptDst = new POINT { X = X, Y = Y };
        _ptSrc = new POINT { X = 0, Y = 0 };
        _size = new SIZE { Cx = Width, Cy = Height };

        SetVisible(true);
    }

    /// <summary>
    /// Flicker-free Z-order promotion: omits SWP_SHOWWINDOW and adds SWP_NOREDRAW | SWP_NOSENDCHANGING
    /// so DWM promotes the layered strip to the very top of HWND_TOPMOST without blinking.
    /// </summary>
    public void BringToTop()
    {
        if (_disposed || _hwnd == IntPtr.Zero || !_isVisible) return;
        using var _ = PerMonitorDpiScope.Enter();
        SetWindowPos(
            _hwnd,
            HWND_TOPMOST,
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW | SWP_NOSENDCHANGING);
    }

    /// <summary>
    /// Checks if ANY external visible window has slipped above our strips/visualizer in the Z-order,
    /// and if so promotes ALL of them atomically in a single DeferWindowPos transaction (zero flicker, zero redraw).
    /// </summary>
    public static void EnsureBatchAtAbsoluteTop(IReadOnlyList<LayeredStrip> strips, LayeredStrip? extraStrip = null)
    {
        int total = strips.Count + (extraStrip is { IsValid: true, _isVisible: true } ? 1 : 0);
        if (total == 0) return;

        // Fast check: collect valid visible handles and check if any external visible window sits above them
        Span<IntPtr> handles = total <= 16 ? stackalloc IntPtr[total] : new IntPtr[total];
        int count = 0;
        for (int i = 0; i < strips.Count; i++)
        {
            var st = strips[i];
            if (st.IsValid && st._isVisible)
                handles[count++] = st._hwnd;
        }
        if (extraStrip is { IsValid: true, _isVisible: true })
        {
            handles[count++] = extraStrip._hwnd;
        }
        if (count == 0) return;

        EnsureHandlesAtAbsoluteTop(handles.Slice(0, count));
    }

    /// <summary>
    /// Shared atomic flicker-free Z-order promoter for any collection of visible overlay HWNDs
    /// (e.g., DirectComposition NeonGpuStrips + Taskbar LayeredStrip).
    /// </summary>
    public static void EnsureHandlesAtAbsoluteTop(ReadOnlySpan<IntPtr> handles)
    {
        int count = handles.Length;
        if (count == 0) return;

        bool needsPromote = false;
        for (int i = 0; i < count; i++)
        {
            IntPtr prev = GetWindow(handles[i], GW_HWNDPREV);
            while (prev != IntPtr.Zero)
            {
                if (IsWindowVisible(prev) && !ContainsHandle(handles, count, prev))
                {
                    needsPromote = true;
                    break;
                }
                prev = GetWindow(prev, GW_HWNDPREV);
            }
            if (needsPromote) break;
        }

        if (!needsPromote) return;

        // Atomic single-transaction DWM Z-order promotion (omit SWP_NOSENDCHANGING so Windows 11
        // always re-evaluates topmost order against Shell_TrayWnd after Start Menu / Taskbar clicks)
        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW;
        using var _ = PerMonitorDpiScope.Enter();
        IntPtr hdwp = BeginDeferWindowPos(count);
        if (hdwp != IntPtr.Zero)
        {
            for (int i = 0; i < count; i++)
            {
                hdwp = DeferWindowPos(hdwp, handles[i], HWND_TOPMOST, 0, 0, 0, 0, flags);
                if (hdwp == IntPtr.Zero) break;
            }
            if (hdwp != IntPtr.Zero)
            {
                EndDeferWindowPos(hdwp);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                SetWindowPos(handles[i], HWND_TOPMOST, 0, 0, 0, 0, flags);
            }
        }

        // Fallback pass: if Win32 treated HWND_TOPMOST as a no-op on already-topmost windows
        // (leaving a strip behind Shell_TrayWnd), promote with HWND_TOP to force index-0 within the topmost band.
        bool stillBelow = false;
        for (int i = 0; i < count; i++)
        {
            IntPtr prev = GetWindow(handles[i], GW_HWNDPREV);
            while (prev != IntPtr.Zero)
            {
                if (IsWindowVisible(prev) && !ContainsHandle(handles, count, prev))
                {
                    stillBelow = true;
                    break;
                }
                prev = GetWindow(prev, GW_HWNDPREV);
            }
            if (stillBelow) break;
        }

        if (stillBelow)
        {
            for (int i = 0; i < count; i++)
            {
                SetWindowPos(handles[i], HWND_TOP, 0, 0, 0, 0, flags);
            }
        }
    }

    private static bool ContainsHandle(ReadOnlySpan<IntPtr> handles, int count, IntPtr target)
    {
        for (int i = 0; i < count; i++)
        {
            if (handles[i] == target) return true;
        }
        return false;
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (_isVisible == visible) return;
        _isVisible = visible;

        using var _ = PerMonitorDpiScope.Enter();
        if (visible)
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            SetWindowPos(
                _hwnd,
                HWND_TOPMOST,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW | SWP_NOSENDCHANGING);
        }
        else
        {
            ShowWindow(_hwnd, SW_HIDE);
        }
    }

    public void Present(byte[] bgraBytes, byte globalAlpha = 255)
    {
        if (!IsValid) return;

        Marshal.Copy(bgraBytes, 0, _bits, BufSize);
        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = globalAlpha,
            AlphaFormat = AC_SRC_ALPHA
        };

        using var _ = PerMonitorDpiScope.Enter();
        UpdateLayeredWindow(
            _hwnd,
            _hdcScreen,
            ref _ptDst,
            ref _size,
            _hdcMem,
            ref _ptSrc,
            0,
            ref blend,
            ULW_ALPHA);
    }

    public void PresentAlphaOnly(byte globalAlpha)
    {
        if (!IsValid) return;

        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = globalAlpha,
            AlphaFormat = AC_SRC_ALPHA
        };

        using var _ = PerMonitorDpiScope.Enter();
        UpdateLayeredWindow(
            _hwnd,
            _hdcScreen,
            ref _ptDst,
            ref _size,
            _hdcMem,
            ref _ptSrc,
            0,
            ref blend,
            ULW_ALPHA);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr hwnd = _hwnd;
        _hwnd = IntPtr.Zero;

        if (hwnd != IntPtr.Zero)
        {
            try { ShowWindow(hwnd, SW_HIDE); } catch { }
        }

        if (_oldBitmap != IntPtr.Zero && _hdcMem != IntPtr.Zero)
        {
            try { SelectObject(_hdcMem, _oldBitmap); } catch { }
            _oldBitmap = IntPtr.Zero;
        }

        if (_hBitmap != IntPtr.Zero)
        {
            try { DeleteObject(_hBitmap); } catch { }
            _hBitmap = IntPtr.Zero;
        }

        if (_hdcMem != IntPtr.Zero)
        {
            try { DeleteDC(_hdcMem); } catch { }
            _hdcMem = IntPtr.Zero;
        }

        if (_hdcScreen != IntPtr.Zero)
        {
            try { ReleaseDC(IntPtr.Zero, _hdcScreen); } catch { }
            _hdcScreen = IntPtr.Zero;
        }

        _bits = IntPtr.Zero;

        if (hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(hwnd); } catch { }
        }
    }
}
