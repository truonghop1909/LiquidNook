using System.Runtime.InteropServices;
using System.Windows.Threading;
using LiquidNook.Modules.Neon;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook.Modules.Ripple;

/// <summary>
/// Event-driven Liquid Glass Click Ripple module (modules/ripple):
/// - Uses a passive WH_MOUSE_LL mouse hook that ONLY fires on click events (zero mouse lag).
/// - Maintains a tiny pool of 4 reusable click-through overlay windows (~120x120px @ 100% DPI),
///   avoiding full-screen VRAM surfaces completely.
/// - ZERO background timer / render loop when idle (~0% CPU when not clicking).
/// - Expands an ultra-thin anti-aliased frosted glass ring (1.5px stroke, 6px -> 42px default,
///   ease-out cubic, opacity 0.65 -> 0 in 0.4s) at the exact Per-Monitor V2 DPI physical cursor point.
/// - Supports 3 color modes (GlassWhite, live SyncNeon, CustomHex), configurable size/opacity,
///   optional right-click subtle tint, fullscreen auto-skip, and full resource cleanup on disable/exit.
/// </summary>
internal sealed class ClickRippleController : IDisposable
{
    public const double MinSizePx = 24.0;
    public const double MaxSizePx = 64.0;
    public const double DefaultSizePx = 42.0;

    public const double MinOpacity = 0.25;
    public const double MaxOpacity = 1.00;
    public const double DefaultOpacity = 0.65;

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;

    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_POPUP = 0x80000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr MA_NOACTIVATE = new(3);

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private const double DurationMs = 400.0; // Exact 0.4s Liquid Glass ripple
    private const int PoolSize = 4;
    private const string RippleWindowClassName = "LiquidNook_ClickRippleWnd";

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate StaticWndProc = RippleWndProc;
    private static bool _classRegistered;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int Cx; public int Cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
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
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = RippleWindowClassName
        };
        if (RegisterClassExW(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410)
            _classRegistered = true;
    }

    private static IntPtr RippleWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam) => msg switch
    {
        WM_NCHITTEST => HTTRANSPARENT,
        WM_MOUSEACTIVATE => MA_NOACTIVATE,
        WM_ERASEBKGND => new IntPtr(1),
        _ => DefWindowProcW(hWnd, msg, wParam, lParam)
    };

    private sealed class RippleSlot : IDisposable
    {
        public bool IsActive;
        public long StartMs;
        public int CenterX;
        public int CenterY;
        public float DpiScale = 1f;
        public float MaxRadiusDip = (float)DefaultSizePx;
        public float PeakOpacity = (float)DefaultOpacity;
        public WpfColor ColorA;
        public WpfColor ColorB;

        private IntPtr _hwnd;
        private IntPtr _hdcScreen;
        private IntPtr _hdcMem;
        private IntPtr _hBitmap;
        private IntPtr _oldBitmap;
        private IntPtr _bits;
        private int _sizePx;
        private byte[] _bgra = [];
        private bool _isVisible;
        private bool _disposed;

        public void Activate(
            int physX,
            int physY,
            float dpiScale,
            float maxRadiusDip,
            float peakOpacity,
            WpfColor colorA,
            WpfColor colorB,
            long nowMs)
        {
            if (_disposed) return;

            // ~120x120px at default 42px radius & 100% DPI; expands automatically for larger sizes/HiDPI
            int desiredSize = Math.Clamp((int)Math.Ceiling((maxRadiusDip + 18.0) * 2.0 * dpiScale), 96, 360);
            if ((desiredSize & 1) != 0) desiredSize++;
            EnsureSurface(desiredSize);
            if (_hwnd == IntPtr.Zero || _bits == IntPtr.Zero) return;

            CenterX = physX;
            CenterY = physY;
            DpiScale = dpiScale;
            MaxRadiusDip = maxRadiusDip;
            PeakOpacity = peakOpacity;
            ColorA = colorA;
            ColorB = colorB;
            StartMs = nowMs;
            IsActive = true;

            RenderProgress(0f);

            if (!_isVisible)
            {
                _isVisible = true;
                using var dpiScope = PerMonitorDpiScope.Enter();
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW);
            }
        }

        public void RenderProgress(float t)
        {
            if (_disposed || _hwnd == IntPtr.Zero || _bits == IntPtr.Zero) return;

            t = Math.Clamp(t, 0f, 1f);
            int size = _sizePx;
            float dpi = DpiScale;

            // Ease-out cubic: brisk pop at click tip, gliding smoothly to rest at 0.4s
            float inv = 1f - t;
            float ease = 1f - inv * inv * inv;

            float startRadius = 6.0f * dpi;
            float endRadius = MaxRadiusDip * dpi;
            float radius = startRadius + (endRadius - startRadius) * ease;

            // Ultra-thin 1.5px frosted glass stroke (gently tapers to ~1.0px as it dissolves)
            float halfStroke = (0.75f - 0.25f * ease) * dpi;
            float bloomSigma = 2.1f * dpi;
            float invTwoBloomSq = 1f / (2f * bloomSigma * bloomSigma);

            // Opacity: crisp 20ms rise to PeakOpacity (default 0.65), then smooth fade to 0 at 0.4s
            float fadeIn = MathF.Min(1f, t / 0.05f);
            float fadeOut = MathF.Pow(1f - t, 1.45f);
            float env = fadeIn * fadeOut * PeakOpacity;

            float rA = ColorA.R, gA = ColorA.G, bA = ColorA.B;
            float rB = ColorB.R, gB = ColorB.G, bB = ColorB.B;

            Array.Clear(_bgra, 0, size * size * 4);

            if (env > 0.002f)
            {
                float half = size * 0.5f;
                float outerBound = radius + 6.5f * dpi;
                float innerBound = MathF.Max(0f, radius - 6.5f * dpi);
                float outerBoundSq = outerBound * outerBound;
                float innerBoundSq = innerBound * innerBound;

                int minCoord = Math.Max(0, (int)MathF.Floor(half - outerBound));
                int maxCoord = Math.Min(size - 1, (int)MathF.Ceiling(half + outerBound));

                for (int y = minCoord; y <= maxCoord; y++)
                {
                    float dy = (y + 0.5f) - half;
                    float dySq = dy * dy;
                    int rowOff = y * size * 4;

                    for (int x = minCoord; x <= maxCoord; x++)
                    {
                        float dx = (x + 0.5f) - half;
                        float distSq = dx * dx + dySq;
                        if (distSq > outerBoundSq || distSq < innerBoundSq) continue;

                        float dist = MathF.Sqrt(distSq);
                        float ringDist = MathF.Abs(dist - radius);

                        // 1) Crisp 1.5px sub-pixel anti-aliased Liquid Glass ring (never fills center or blocks text)
                        float rim = Math.Clamp(halfStroke + 0.65f - ringDist, 0f, 1f);
                        rim = rim * rim * (3f - 2f * rim);

                        // 2) Ultra-fine frosted glass sheen/glow hugging tightly around the ring stroke
                        float bloom = MathF.Exp(-(ringDist * ringDist) * invTwoBloomSq) * 0.34f;

                        float aNorm = (rim * 0.94f + bloom) * env;
                        if (aNorm <= 0.002f) continue;

                        // Diagonal Liquid Glass directional refraction (ColorA top-left <-> ColorB bottom-right)
                        float dir = (dx + dy) / MathF.Max(dist, 1f);
                        float mixT = Math.Clamp(0.5f + dir * 0.36f, 0f, 1f);
                        float rCol = rA + (rB - rA) * mixT;
                        float gCol = gA + (gB - gA) * mixT;
                        float bCol = bA + (bB - bA) * mixT;

                        // Subtle crystal-white specular glint along the thin core rim for true Liquid Glass depth
                        float spec = rim * 0.35f * Math.Clamp(0.65f - dir * 0.35f, 0f, 1f);
                        rCol += (255f - rCol) * spec;
                        gCol += (255f - gCol) * spec;
                        bCol += (255f - bCol) * spec;

                        float aClamped = MathF.Min(1f, aNorm);
                        int aByte = Math.Clamp((int)(aClamped * 255f + 0.5f), 0, 255);
                        if (aByte == 0) continue;

                        int idx = rowOff + x * 4;
                        _bgra[idx + 0] = (byte)Math.Clamp((int)(bCol * aClamped + 0.5f), 0, aByte);
                        _bgra[idx + 1] = (byte)Math.Clamp((int)(gCol * aClamped + 0.5f), 0, aByte);
                        _bgra[idx + 2] = (byte)Math.Clamp((int)(rCol * aClamped + 0.5f), 0, aByte);
                        _bgra[idx + 3] = (byte)aByte;
                    }
                }
            }

            Marshal.Copy(_bgra, 0, _bits, size * size * 4);

            var ptDst = new POINT { X = CenterX - size / 2, Y = CenterY - size / 2 };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var sz = new SIZE { Cx = size, Cy = size };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            using var dpiScope = PerMonitorDpiScope.Enter();
            UpdateLayeredWindow(_hwnd, _hdcScreen, ref ptDst, ref sz, _hdcMem, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }

        public void HideAndDeactivate()
        {
            IsActive = false;
            if (_isVisible && _hwnd != IntPtr.Zero)
            {
                _isVisible = false;
                using var dpiScope = PerMonitorDpiScope.Enter();
                ShowWindow(_hwnd, SW_HIDE);
            }
        }

        private void EnsureSurface(int sizePx)
        {
            if (_hwnd != IntPtr.Zero && _sizePx == sizePx && _bits != IntPtr.Zero)
                return;

            ReleaseGdiResources();
            _sizePx = sizePx;
            _bgra = new byte[sizePx * sizePx * 4];

            if (_hwnd == IntPtr.Zero)
            {
                EnsureWindowClassRegistered();
                string cls = _classRegistered ? RippleWindowClassName : "STATIC";
                IntPtr hInst = _classRegistered ? GetModuleHandleW(null) : IntPtr.Zero;
                const uint exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

                using (PerMonitorDpiScope.Enter())
                {
                    _hwnd = CreateWindowExW(exStyle, cls, null, WS_POPUP, 0, 0, sizePx, sizePx, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                }
            }

            if (_hwnd == IntPtr.Zero) return;

            _hdcScreen = GetDC(IntPtr.Zero);
            _hdcMem = CreateCompatibleDC(_hdcScreen);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = sizePx,
                    biHeight = -sizePx,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            _hBitmap = CreateDIBSection(_hdcMem, ref bmi, 0, out _bits, IntPtr.Zero, 0);
            if (_hBitmap != IntPtr.Zero)
                _oldBitmap = SelectObject(_hdcMem, _hBitmap);
        }

        private void ReleaseGdiResources()
        {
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
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IsActive = false;

            IntPtr hwnd = _hwnd;
            _hwnd = IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                try { ShowWindow(hwnd, SW_HIDE); } catch { }
            }
            ReleaseGdiResources();
            if (hwnd != IntPtr.Zero)
            {
                try { DestroyWindow(hwnd); } catch { }
            }
        }
    }

    private readonly WidgetState _state;
    private readonly Func<(WpfColor ColorA, WpfColor ColorB)?>? _neonColorProvider;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _animTimer;
    private readonly LowLevelMouseProc _mouseHookProc;
    private readonly RippleSlot[] _slots = new RippleSlot[PoolSize];

    private IntPtr _mouseHook;
    private bool _isStarted;
    private bool _isSessionLocked;
    private bool _disposed;

    public bool IsActive => _isStarted && !_disposed;

    public ClickRippleController(
        WidgetState state,
        Dispatcher dispatcher,
        Func<(WpfColor ColorA, WpfColor ColorB)?>? neonColorProvider = null)
    {
        _state = state;
        _dispatcher = dispatcher;
        _neonColorProvider = neonColorProvider;
        _mouseHookProc = OnLowLevelMouseEvent;

        // Timer remains COMPLETELY STOPPED when idle (~0% CPU); only ticks during active 0.4s ripples
        _animTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _animTimer.Tick += OnAnimTick;

        for (int i = 0; i < _slots.Length; i++)
            _slots[i] = new RippleSlot();
    }

    public void Start()
    {
        if (_disposed || _isStarted) return;
        _isStarted = true;
        if (!_isSessionLocked)
            InstallHook();
    }

    public void SetSessionLocked(bool locked)
    {
        if (_disposed || _isSessionLocked == locked) return;
        _isSessionLocked = locked;

        if (locked)
        {
            UninstallHook();
            StopAllRipples();
        }
        else if (_isStarted)
        {
            InstallHook();
        }
    }

    private void InstallHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, GetModuleHandleW(null), 0);
    }

    private void UninstallHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_mouseHook); } catch { }
            _mouseHook = IntPtr.Zero;
        }
    }

    private IntPtr OnLowLevelMouseEvent(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed && _isStarted && !_isSessionLocked)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_LBUTTONDOWN || (msg == WM_RBUTTONDOWN && _state.ClickRippleRightClick))
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                int x = info.pt.X;
                int y = info.pt.Y;
                bool isRight = msg == WM_RBUTTONDOWN;
                _dispatcher.BeginInvoke(DispatcherPriority.Render, () => SpawnRipple(x, y, isRight));
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void SpawnRipple(int physX, int physY, bool isRightClick)
    {
        if (_disposed || !_isStarted || _isSessionLocked || !_state.ClickRippleEnabled) return;
        if (NativeInterop.IsFullscreenAppActive()) return;

        float dpiScale = GetMonitorDpiScaleAt(physX, physY);
        float maxRadius = (float)Math.Clamp(_state.ClickRippleSizePx, MinSizePx, MaxSizePx);
        float peakOpacity = (float)Math.Clamp(_state.ClickRippleOpacity, MinOpacity, MaxOpacity);
        var (colorA, colorB) = ResolveRippleColors(isRightClick);
        long nowMs = Environment.TickCount64;

        // Pick first idle slot in the pool, or recycle the oldest active slot on rapid clicks
        RippleSlot target = _slots[0];
        long oldestMs = long.MaxValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].IsActive)
            {
                target = _slots[i];
                break;
            }
            if (_slots[i].StartMs < oldestMs)
            {
                oldestMs = _slots[i].StartMs;
                target = _slots[i];
            }
        }

        target.Activate(physX, physY, dpiScale, maxRadius, peakOpacity, colorA, colorB, nowMs);

        if (!_animTimer.IsEnabled)
            _animTimer.Start();
    }

    private (WpfColor ColorA, WpfColor ColorB) ResolveRippleColors(bool isRightClick)
    {
        WpfColor a;
        WpfColor b;

        switch (_state.ClickRippleColorMode)
        {
            case ClickRippleColorMode.SyncNeon:
            {
                var live = _neonColorProvider?.Invoke();
                if (live is { } neonColors)
                {
                    a = neonColors.ColorA;
                    b = neonColors.ColorB;
                }
                else if (string.Equals(_state.NeonLuxuryPreset, "Custom", StringComparison.OrdinalIgnoreCase))
                {
                    var custom = NeonBorderRenderer.ParseHexColor(_state.NeonStaticColorHex);
                    a = LightenTowardGlass(custom, 0.25);
                    b = custom;
                }
                else
                {
                    var preset = NeonBorderRenderer.GetPreset(_state.NeonLuxuryPreset);
                    a = preset.ColorA;
                    b = preset.ColorB;
                }
                break;
            }
            case ClickRippleColorMode.CustomHex:
            {
                var custom = NeonBorderRenderer.ParseHexColor(_state.ClickRippleColorHex);
                a = LightenTowardGlass(custom, 0.30);
                b = custom;
                break;
            }
            default: // Glacier White (Liquid Glass)
            {
                a = WpfColor.FromRgb(0xFF, 0xFF, 0xFF);
                b = WpfColor.FromRgb(0xBA, 0xE6, 0xFD);
                break;
            }
        }

        if (isRightClick)
        {
            // Subtle cool-orchid frost shift so right-click feels gently distinct yet pure Liquid Glass
            var accent = WpfColor.FromRgb(0xE8, 0x79, 0xF9);
            a = BlendColor(a, WpfColor.FromRgb(0xF5, 0xE8, 0xFF), 0.45);
            b = BlendColor(b, accent, 0.55);
        }

        return (a, b);
    }

    private static WpfColor LightenTowardGlass(WpfColor c, double amount) =>
        BlendColor(c, WpfColor.FromRgb(0xFF, 0xFF, 0xFF), amount);

    private static WpfColor BlendColor(WpfColor a, WpfColor b, double t) =>
        WpfColor.FromRgb(
            (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * t), 0, 255));

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isStarted || _isSessionLocked)
        {
            StopAllRipples();
            return;
        }

        long nowMs = Environment.TickCount64;
        int activeCount = 0;

        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (!slot.IsActive) continue;

            double elapsed = nowMs - slot.StartMs;
            if (elapsed >= DurationMs)
            {
                slot.HideAndDeactivate();
                continue;
            }

            slot.RenderProgress((float)(elapsed / DurationMs));
            activeCount++;
        }

        // Zero background loop: stop timer immediately once the 0.4s ripple finishes (~0% CPU)
        if (activeCount == 0)
            _animTimer.Stop();
    }

    private static float GetMonitorDpiScaleAt(int physX, int physY)
    {
        try
        {
            using var dpiScope = PerMonitorDpiScope.Enter();
            IntPtr hMon = MonitorFromPoint(new POINT { X = physX, Y = physY }, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0, out uint dx, out uint dy) == 0 && dx >= 96)
                return Math.Clamp(dx / 96f, 1f, 3f);
        }
        catch { }
        return 1f;
    }

    private void StopAllRipples()
    {
        _animTimer.Stop();
        for (int i = 0; i < _slots.Length; i++)
            _slots[i].HideAndDeactivate();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isStarted = false;

        UninstallHook();
        _animTimer.Stop();
        for (int i = 0; i < _slots.Length; i++)
            _slots[i].Dispose();
    }
}
