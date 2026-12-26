using System.Runtime.InteropServices;

namespace LiquidNook.Modules.Neon;

/// <summary>
/// Frameless, transparent, click-through, Per-Monitor V2 DPI-aware DirectComposition + Direct3D 11
/// overlay strip along one monitor edge.
/// Backed by a premultiplied-alpha DXGI Flip-Model SwapChain (B8G8R8A8_UNORM) rendered directly on the GPU
/// via the Neon Rope Light HLSL Pixel Shader.
/// </summary>
internal sealed unsafe class NeonGpuStrip : IDisposable
{
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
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
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_WINDOWPOSCHANGING = 0x0046;
    private const uint WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr MA_NOACTIVATE = new(3);

    private const string GpuStripWindowClassName = "LiquidNook_NeonGpuStripWnd";
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate StaticWndProc = GpuStripWndProc;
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = GpuStripWindowClassName
        };
        if (RegisterClassExW(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
        {
            _classRegistered = true;
        }
    }

    private static IntPtr GpuStripWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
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

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public int MonitorW { get; }
    public int MonitorH { get; }
    public int OriginInMonitorX { get; }
    public int OriginInMonitorY { get; }
    public int StripDepth { get; }
    public double DpiScale { get; }

    private IntPtr _hwnd;
    private void* _swapChain;
    private void* _rtv;
    private void* _dcompTarget;
    private void* _dcompVisual;
    private bool _isVisible;
    private bool _disposed;

    public IntPtr Handle => _hwnd;
    public bool IsVisible => _isVisible;
    public bool IsValid => !_disposed && _hwnd != IntPtr.Zero && _swapChain != null && _rtv != null && _dcompTarget != null;

    public NeonGpuStrip(
        NeonGpuDevice gpu,
        int screenX,
        int screenY,
        int width,
        int height,
        int monitorW,
        int monitorH,
        int originInMonitorX,
        int originInMonitorY,
        int stripDepth,
        double dpiScale = 1.0)
    {
        X = screenX;
        Y = screenY;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        MonitorW = monitorW;
        MonitorH = monitorH;
        OriginInMonitorX = originInMonitorX;
        OriginInMonitorY = originInMonitorY;
        StripDepth = stripDepth;
        DpiScale = Math.Clamp(dpiScale, 1.0, 3.0);

        EnsureWindowClassRegistered();
        string className = _classRegistered ? GpuStripWindowClassName : "STATIC";
        IntPtr hInst = _classRegistered ? GetModuleHandleW(null) : IntPtr.Zero;

        // WS_EX_NOREDIRECTIONBITMAP: zero legacy GDI redirection surface (DirectComposition owns the surface)
        // WS_EX_LAYERED | WS_EX_TRANSPARENT: 100% cross-process click-through in Win32 input dispatcher
        const uint exStyle = WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED | WS_EX_TRANSPARENT
                           | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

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

        if (gpu.CreateSwapChainForComposition(Width, Height, out _swapChain) < 0 || _swapChain == null)
        {
            Dispose();
            return;
        }

        if (gpu.CreateRenderTargetViewForSwapChain(_swapChain, out _rtv) < 0 || _rtv == null)
        {
            Dispose();
            return;
        }

        if (gpu.BindSwapChainToHwnd(_hwnd, _swapChain, out _dcompTarget, out _dcompVisual) < 0)
        {
            Dispose();
            return;
        }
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

    public int RenderAndPresent(NeonGpuDevice gpu, in NeonShaderConstants constants)
    {
        if (!IsValid) return unchecked((int)0x80004005);
        return gpu.DrawAndPresentStrip(_rtv, _swapChain, Width, Height, in constants);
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

        NeonGpuDevice.ComRelease(ref _dcompTarget);
        NeonGpuDevice.ComRelease(ref _dcompVisual);
        NeonGpuDevice.ComRelease(ref _rtv);
        NeonGpuDevice.ComRelease(ref _swapChain);

        if (hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(hwnd); } catch { }
        }
    }
}
