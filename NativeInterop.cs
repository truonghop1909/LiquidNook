using System.Diagnostics;
using System.Runtime.InteropServices;
using LiquidNook.Modules.Neon;

namespace LiquidNook;

internal static class NativeInterop
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_NCHITTEST = 0x0084;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public static readonly IntPtr HTTRANSPARENT = new(-1);
    public static readonly IntPtr MA_NOACTIVATE = new(3);
    public const int WM_ENTERSIZEMOVE = 0x0231;
    public const int WM_EXITSIZEMOVE = 0x0232;
    public const int WM_TRAYICON = 0x8001; // WM_APP + 1
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONUP = 0x0205;

    // Global Hotkeys (ported from FocusLED GlobalHotkeyManager — 0% CPU via WM_HOTKEY)
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_NOREPEAT = 0x4000;
    public const uint VK_F9 = 0x78;
    public const uint VK_F10 = 0x79;
    public const int HOTKEY_ID_FOCUS_F9 = 0x4C01;
    public const int HOTKEY_ID_NEON_F10 = 0x4C02;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // Single-instance activation signal: clicking Liquid Nook shortcut/icon opens Hub on the running instance
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    public static readonly int WM_LIQUIDNOOK_OPENHUB = (int)RegisterWindowMessage("LiquidNook_OpenHub_SingleInstance_v1");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public static void BroadcastOpenHubSignal()
    {
        if (WM_LIQUIDNOOK_OPENHUB != 0)
            PostMessage(HWND_BROADCAST, (uint)WM_LIQUIDNOOK_OPENHUB, IntPtr.Zero, IntPtr.Zero);
    }

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_NOSOUND = 0x00000010;
    private static readonly IntPtr IDI_APPLICATION = new(32512);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    private static IntPtr _trayIconHandle;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractAssociatedIcon(IntPtr hInst, string lpIconPath, ref ushort lpiIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static void AddTrayIcon(IntPtr hwnd, string tooltip)
    {
        IntPtr iconHandle = IntPtr.Zero;
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            ushort iconIndex = 0;
            iconHandle = ExtractAssociatedIcon(IntPtr.Zero, exePath, ref iconIndex);
        }

        if (iconHandle == IntPtr.Zero)
        {
            iconHandle = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
        }
        else
        {
            _trayIconHandle = iconHandle;
        }

        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = iconHandle,
            szTip = tooltip
        };
        Shell_NotifyIcon(NIM_ADD, ref nid);
    }

    public static void ShowTrayNotification(IntPtr hwnd, string title, string message, bool playSound)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = hwnd,
                uID = 1,
                uFlags = NIF_INFO,
                szInfoTitle = title.Length > 63 ? title[..63] : title,
                szInfo = message.Length > 255 ? message[..255] : message,
                dwInfoFlags = NIIF_INFO | (playSound ? 0u : NIIF_NOSOUND)
            };
            Shell_NotifyIcon(NIM_MODIFY, ref nid);
        }
        catch { /* Non-fatal */ }
    }

    public static void RemoveTrayIcon(IntPtr hwnd)
    {
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1
        };
        Shell_NotifyIcon(NIM_DELETE, ref nid);

        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }

    public static readonly IntPtr HWND_BOTTOM = new(1);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOZORDER = 0x0004;

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWCP_ROUND = 2;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    private const uint LWA_ALPHA = 0x00000002;

    public enum AccentState
    {
        ACCENT_DISABLED = 0,
        ACCENT_ENABLE_GRADIENT = 1,
        ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,
        ACCENT_ENABLE_BLURBEHIND = 3,
        ACCENT_ENABLE_ACRYLICBLURBEHIND = 4,
        ACCENT_INVALID_STATE = 5
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AccentPolicy
    {
        public AccentState AccentState;
        public uint AccentFlags;
        public uint GradientColor; // 0xAABBGGRR
        public uint AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    /// <summary>
    /// Locates the Windows 11/10 primary Taskbar (Shell_TrayWnd) and its system tray cluster (TrayNotifyWnd)
    /// in exact physical screen pixels so the mini Pomodoro pill anchors cleanly to the left of the "^" chevron.
    /// </summary>
    public static bool TryGetTaskbarAndTrayRects(out RECT taskbarRect, out RECT trayNotifyRect)
    {
        taskbarRect = default;
        trayNotifyRect = default;

        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !GetWindowRect(taskbar, out taskbarRect))
            return false;

        IntPtr tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && GetWindowRect(tray, out trayNotifyRect) && trayNotifyRect.Right > trayNotifyRect.Left)
            return true;

        // Fallback if TrayNotifyWnd is momentarily unavailable: estimate right-hand tray width
        trayNotifyRect = new RECT
        {
            Left = taskbarRect.Right - 220,
            Top = taskbarRect.Top,
            Right = taskbarRect.Right,
            Bottom = taskbarRect.Bottom
        };
        return true;
    }

    /// <summary>
    /// Marks a small floating overlay window (e.g. Taskbar Pill) as ToolWindow + NoActivate
    /// so it stays out of Alt+Tab and clicking it never steals active window focus.
    /// </summary>
    public static void MakeToolOverlayNoActivate(IntPtr hwnd)
    {
        IntPtr exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE);
        long newStyle = exStyle.ToInt64() | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(newStyle));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    /// <summary>
    /// Returns true if the device is currently running on battery power (AC disconnected) or Windows Battery Saver is on.
    /// </summary>
    public static bool IsOnBatteryOrPowerSaver()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                return status.ACLineStatus == 0 || status.SystemStatusFlag == 1;
            }
        }
        catch
        {
            // Ignore on desktop systems without battery API support
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    private const int VK_LBUTTON = 0x01;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// Reads global left mouse button state and physical screen cursor position without installing
    /// a low-level hook (zero input latency, preserves 100% Click-Through).
    /// </summary>
    public static bool TryGetLeftMouseHold(out POINT screenPoint)
    {
        bool isDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        if (isDown)
        {
            using var dpiScope = PerMonitorDpiScope.Enter();
            if (GetCursorPos(out screenPoint))
                return true;
        }

        screenPoint = default;
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Applies native Windows 11 rounded corners, extends DWM glass across the full client area,
    /// sets transparent WPF composition background, and suppresses the default gray DWM border.
    /// </summary>
    public static void ApplyWin11Frame(IntPtr hwnd)
    {
        if (System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
        {
            target.BackgroundColor = System.Windows.Media.Colors.Transparent;
        }

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

        uint cornerPref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(uint));

        uint borderNone = DWMWA_COLOR_NONE;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(uint));
    }

    /// <summary>
    /// Enables live glass blur behind the window that stays active even when unfocused.
    /// Uses pure ACCENT_ENABLE_BLURBEHIND when abgrTintColor == 0 (true crystal-clear Liquid Glass
    /// without Windows 11's milky-white Acrylic luminosity washout), or Acrylic when tinted.
    /// </summary>
    public static void SetBlurEffect(IntPtr hwnd, AccentState state, uint abgrTintColor)
    {
        AccentState effectiveState = state == AccentState.ACCENT_DISABLED
            ? AccentState.ACCENT_DISABLED
            : (abgrTintColor == 0 ? AccentState.ACCENT_ENABLE_BLURBEHIND : state);
        uint flags = (effectiveState == AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND) ? 2u : 0u;

        var accent = new AccentPolicy
        {
            AccentState = effectiveState,
            AccentFlags = flags,
            GradientColor = (effectiveState == AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND) ? abgrTintColor : 0u,
            AnimationId = 0
        };

        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = 19, // WCA_ACCENT_POLICY
                Data = ptr,
                SizeOfData = size
            };
            _ = SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// Marks the window as a ToolWindow so it stays out of Alt+Tab and the taskbar.
    /// </summary>
    public static void HideFromAltTab(IntPtr hwnd)
    {
        IntPtr exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE);
        long newStyle = exStyle.ToInt64() | WS_EX_TOOLWINDOW;
        SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(newStyle));
    }

    private const uint SWP_HIDEWINDOW = 0x0080;

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private const uint GW_HWNDNEXT = 2;
    private const long WS_EX_TOPMOST_FLAG = 0x00000008;

    /// <summary>
    /// Enforces HWND_BOTTOM inside WM_WINDOWPOSCHANGING for Desktop-pinned widgets even when
    /// SWP_NOZORDER was set (e.g. WPF move/resize/focus), so widgets NEVER rise above notifications or apps.
    /// </summary>
    public static void EnforceDesktopBottomInWindowPosChanging(IntPtr lParam)
    {
        var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((pos.flags & SWP_HIDEWINDOW) != 0) return;

        pos.hwndInsertAfter = HWND_BOTTOM;
        pos.flags &= ~SWP_NOZORDER;
        Marshal.StructureToPtr(pos, lParam, false);
    }

    /// <summary>
    /// For AlwaysOnTop widgets: keeps the widget above normal desktop applications while placing it
    /// strictly BELOW Windows/app notification popups, Quick Settings, Taskbar, and Neon Border strips.
    /// </summary>
    public static void PlaceAboveNormalAppsBelowNotifications(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        uint myPid = (uint)Environment.ProcessId;
        IntPtr lowestExternalTopmost = IntPtr.Zero;
        IntPtr cur = GetTopWindow(IntPtr.Zero);
        int guard = 0;

        while (cur != IntPtr.Zero && guard++ < 512)
        {
            long ex = GetWindowLongPtr64(cur, GWL_EXSTYLE).ToInt64();
            bool isTopmost = (ex & WS_EX_TOPMOST_FLAG) != 0;
            if (!isTopmost) break; // Reached non-topmost band

            if (IsWindowVisible(cur))
            {
                _ = GetWindowThreadProcessId(cur, out uint pid);
                if (pid != myPid)
                    lowestExternalTopmost = cur;
            }
            cur = GetWindow(cur, GW_HWNDNEXT);
        }

        IntPtr insertAfter = lowestExternalTopmost != IntPtr.Zero ? lowestExternalTopmost : HWND_TOPMOST;
        SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void SendToDesktopBottom(IntPtr hwnd)
    {
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Enables strict click-through (WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)
    /// so all mouse clicks, drags, and text selections pass cleanly through the overlay window.
    /// </summary>
    public static void EnableClickThrough(IntPtr hwnd)
    {
        IntPtr exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE);
        long newStyle = exStyle.ToInt64() | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(newStyle));
    }

    /// <summary>
    /// Configures a hardware-accelerated DirectX DWM transparent overlay (AllowsTransparency="False")
    /// eliminating WPF's legacy CPU software layered-bitmap readback (~35-50 MB RAM savings on dual monitors)
    /// while preserving full per-pixel alpha transparency and 100% Click-Through on GPU (RTX/DirectX).
    /// </summary>
    public static void ApplyHardwareTransparentOverlay(IntPtr hwnd)
    {
        if (System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
        {
            target.BackgroundColor = System.Windows.Media.Colors.Transparent;
        }

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);

        uint noRound = DWMWCP_DONOTROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(uint));

        uint borderNone = DWMWA_COLOR_NONE;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(uint));

        SetBlurEffect(hwnd, AccentState.ACCENT_DISABLED, 0);
        EnableClickThrough(hwnd);
        _ = SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
    }

    /// <summary>
    /// Returns true if a third-party foreground window is currently covering an entire monitor (fullscreen app/game).
    /// Ignores the Windows desktop, Shell, Progman, WorkerW, and LiquidNook's own windows.
    /// </summary>
    public static bool IsFullscreenAppActive()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == GetDesktopWindow() || fg == GetShellWindow())
                return false;

            _ = GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId)
                return false;

            var cls = new System.Text.StringBuilder(64);
            if (GetClassName(fg, cls, cls.Capacity) > 0)
            {
                string name = cls.ToString();
                if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                    return false;
            }

            if (!GetWindowRect(fg, out RECT winRect))
                return false;

            IntPtr hMon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero)
                return false;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMon, ref mi))
                return false;

            // Consider fullscreen if foreground window covers >= monitor bounds (with 2px tolerance)
            return winRect.Left <= mi.rcMonitor.Left + 2 &&
                   winRect.Top <= mi.rcMonitor.Top + 2 &&
                   winRect.Right >= mi.rcMonitor.Right - 2 &&
                   winRect.Bottom >= mi.rcMonitor.Bottom - 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Ultra-lightweight working-set trim (no blocking GC pause) to hand unused pages back to Windows.
    /// </summary>
    public static void TrimWorkingSetOnly()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSizeEx(proc.Handle, new IntPtr(-1), new IntPtr(-1), 0);
            EmptyWorkingSet(proc.Handle);
        }
        catch
        {
            // Ignore non-fatal trim errors
        }
    }

    /// <summary>
    /// Gently trims idle working set pages to keep RAM footprint ultra-low.
    /// </summary>
    public static void TrimMemory()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            TrimWorkingSetOnly();
        }
        catch
        {
            // Ignore non-fatal trim errors
        }
    }
}
