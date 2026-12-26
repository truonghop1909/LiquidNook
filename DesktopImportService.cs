using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace LiquidNook;

/// <summary>
/// Collects all Desktop apps, shortcuts (.lnk/.url), files, folders, and visible Windows system icons
/// (This PC, Recycle Bin, Control Panel, User Files, Network), automatically creates .lnk shortcuts
/// in %LocalAppData%\LiquidNook\DesktopShortcuts for any non-shortcut item, imports everything into
/// the Liquid Dock (first 12 pinned on Dock bar, remainder in App Drawer), and toggles Windows Desktop
/// icons visibility cleanly via SHELLDLL_DefView without restarting explorer.exe.
/// </summary>
internal static class DesktopImportService
{
    private const uint WM_COMMAND = 0x0111;
    private static readonly IntPtr IDM_TOGGLE_DESKTOP_ICONS = new(0x7402);

    private const string ExplorerAdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string HideDesktopIconsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static string StateDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidNook");

    public static string PendingImportMarkerPath => Path.Combine(StateDir, ".pending_desktop_import");

    private static string ManagedShortcutsDir => Path.Combine(StateDir, "DesktopShortcuts");

    /// <summary>
    /// Checks whether the installer requested a one-shot Desktop -> Dock import + hide desktop icons.
    /// Consumes the marker file immediately so it runs only once per installation.
    /// </summary>
    public static bool ConsumePendingInstallImportFlag(string[]? args)
    {
        bool fromArg = args is not null && args.Any(a =>
            string.Equals(a, "--import-desktop", StringComparison.OrdinalIgnoreCase));

        bool fromMarker = false;
        try
        {
            if (File.Exists(PendingImportMarkerPath))
            {
                fromMarker = true;
                File.Delete(PendingImportMarkerPath);
            }
        }
        catch { }

        return fromArg || fromMarker;
    }

    /// <summary>
    /// Scans User Desktop, Public Desktop, and visible Windows Desktop system icons; creates .lnk shortcuts
    /// for files, folders, executables, and special shell items; imports all into <see cref="WidgetState.DockApps"/>;
    /// enables Liquid Dock; and optionally hides Windows Desktop icons.
    /// </summary>
    public static int ImportAllDesktopItemsToDock(WidgetState state, bool hideDesktopIcons, bool prioritizeImportedOnFreshInstall = false)
    {
        Directory.CreateDirectory(ManagedShortcutsDir);

        var discovered = new List<(string Name, string TargetPath, string DedupKey)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryQueue(string name, string targetPath, string? dedupHint = null)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) return;
            string cleanName = string.IsNullOrWhiteSpace(name) ? AppIconService.CleanDisplayName(targetPath) : name.Trim();
            if (IsSelfLiquidNookItem(cleanName, targetPath)) return;

            string key = !string.IsNullOrWhiteSpace(dedupHint)
                ? dedupHint
                : NormalizeDedupKey(cleanName, targetPath);

            if (seenKeys.Add(key))
            {
                discovered.Add((cleanName, targetPath, key));
            }
        }

        // 1. Scan User Desktop first (user's own apps, shortcuts, files & folders take priority)
        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        ScanDesktopDirectory(userDesktop, TryQueue);

        // 2. Scan Public Desktop (system-wide installed apps such as browsers, Office, VS Code, etc.)
        string publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.Equals(publicDesktop, userDesktop, StringComparison.OrdinalIgnoreCase))
        {
            ScanDesktopDirectory(publicDesktop, TryQueue);
        }

        // 3. Collect visible Windows Desktop system icons (This PC, Recycle Bin, Control Panel, User Files, Network)
        //    by creating dedicated .lnk shortcuts inside %LocalAppData%\LiquidNook\DesktopShortcuts\
        CollectSystemDesktopIcons(TryQueue);

        int addedCount = 0;

        if (discovered.Count > 0)
        {
            if (prioritizeImportedOnFreshInstall)
            {
                // Keep any custom user-pinned apps that weren't just default seeds, or merge cleanly with Desktop items first
                var existingByKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var merged = new List<DockAppItem>();

                foreach (var (name, targetPath, key) in discovered)
                {
                    if (!existingByKey.Add(key)) continue;
                    merged.Add(new DockAppItem
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = name,
                        TargetPath = targetPath
                    });
                    addedCount++;
                }

                // Retain previously configured Dock items that aren't already in the imported list
                foreach (var oldItem in state.DockApps)
                {
                    string oldKey = NormalizeDedupKey(oldItem.Name, oldItem.TargetPath);
                    if (existingByKey.Add(oldKey))
                    {
                        merged.Add(oldItem);
                    }
                }

                state.DockApps = merged;
            }
            else
            {
                var existingKeys = new HashSet<string>(
                    state.DockApps.Select(a => NormalizeDedupKey(a.Name, a.TargetPath)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var (name, targetPath, key) in discovered)
                {
                    if (!existingKeys.Add(key)) continue;
                    state.DockApps.Add(new DockAppItem
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = name,
                        TargetPath = targetPath
                    });
                    addedCount++;
                }
            }

            // Re-index cleanly: up to MaxPinnedApps (12) pinned on the Dock bar, all others available in App Drawer (+)
            int pinnedCount = 0;
            for (int i = 0; i < state.DockApps.Count; i++)
            {
                var item = state.DockApps[i];
                if (prioritizeImportedOnFreshInstall)
                {
                    item.IsPinned = i < DockWindow.MaxPinnedApps;
                }
                else if (item.IsPinned && pinnedCount < DockWindow.MaxPinnedApps)
                {
                    pinnedCount++;
                }
                else if (pinnedCount < DockWindow.MaxPinnedApps && i >= state.DockApps.Count - addedCount)
                {
                    item.IsPinned = true;
                    pinnedCount++;
                }
                else if (item.IsPinned && pinnedCount >= DockWindow.MaxPinnedApps)
                {
                    item.IsPinned = false;
                }
                item.PinOrder = i;
            }
        }

        // Ensure Liquid Dock is visible so the user immediately sees their collected Desktop icons
        state.ShowDockWidget = true;

        if (hideDesktopIcons)
        {
            SetDesktopIconsVisible(false);
        }

        return addedCount;
    }

    private static void ScanDesktopDirectory(string dirPath, Action<string, string, string?> onFound)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return;

        // Files & shortcuts (.lnk, .url, .exe, documents, etc.)
        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;

                    string fileName = fi.Name;
                    if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                        fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ext = fi.Extension.ToLowerInvariant();
                    string cleanName = AppIconService.CleanDisplayName(file);

                    if (ext is ".lnk" or ".url")
                    {
                        // Existing shortcut — import directly (preserves target args, UWP AUMID, icons)
                        onFound(cleanName, file, null);
                    }
                    else
                    {
                        // Non-shortcut file (.exe, .docx, .pdf, .bat, .appref-ms, etc.) -> create a real .lnk shortcut
                        string? lnkPath = CreateManagedShortcut(cleanName, file, arguments: null, workingDir: fi.DirectoryName, iconLocation: null);
                        onFound(cleanName, lnkPath ?? file, NormalizeDedupKey(cleanName, file));
                    }
                }
                catch { }
            }
        }
        catch { }

        // Folders on Desktop -> create a real .lnk shortcut pointing to each folder
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(dirPath))
            {
                try
                {
                    var di = new DirectoryInfo(folder);
                    if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;

                    string cleanName = di.Name;
                    string? lnkPath = CreateManagedShortcut(cleanName, folder, arguments: null, workingDir: folder, iconLocation: null);
                    onFound(cleanName, lnkPath ?? folder, NormalizeDedupKey(cleanName, folder));
                }
                catch { }
            }
        }
        catch { }
    }

    private static void CollectSystemDesktopIcons(Action<string, string, string?> onFound)
    {
        string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        string imageresDll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll");
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string userDisplay = Path.GetFileName(userProfile.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(userDisplay)) userDisplay = Environment.UserName;

        // Standard Windows 10/11 desktop shell icon CLSIDs (value 0 = visible on Desktop, 1 = hidden)
        (string Clsid, bool DefaultVisible, string Name, string Target, string? Args, string? IconLoc)[] shellIcons =
        [
            ("{20D04FE0-3AEA-1069-A2D8-08002B30309D}", false, "This PC",       explorerExe, "shell:MyComputerFolder",    $"{imageresDll},-109"),
            ("{645FF040-5081-101B-9F08-00AA002F954E}", true,  "Recycle Bin",   explorerExe, "shell:RecycleBinFolder",    $"{imageresDll},-55"),
            ("{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}", false, "Control Panel", explorerExe, "shell:ControlPanelFolder",  $"{imageresDll},-27"),
            ("{59031a47-3f72-44a7-89c5-5595fe6b30ee}", false, userDisplay,     userProfile, null,                        $"{imageresDll},-123"),
            ("{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", false, "Network",       explorerExe, "shell:NetworkPlacesFolder", $"{imageresDll},-25"),
        ];

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(HideDesktopIconsKey);
        foreach (var item in shellIcons)
        {
            bool isHidden = !item.DefaultVisible;
            if (key?.GetValue(item.Clsid) is int regVal)
                isHidden = regVal != 0;

            if (isHidden) continue;

            string? lnkPath = CreateManagedShortcut(item.Name, item.Target, item.Args, workingDir: null, iconLocation: item.IconLoc);
            if (!string.IsNullOrWhiteSpace(lnkPath))
            {
                onFound(item.Name, lnkPath, $"shell:{item.Clsid}");
            }
        }
    }

    private static string? CreateManagedShortcut(
        string displayName,
        string targetPath,
        string? arguments,
        string? workingDir,
        string? iconLocation)
    {
        try
        {
            Directory.CreateDirectory(ManagedShortcutsDir);
            string safeFile = SanitizeFileName(displayName);
            string hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{targetPath}|{arguments ?? string.Empty}".ToLowerInvariant())))[..8];
            string lnkPath = Path.Combine(ManagedShortcutsDir, $"{safeFile}_{hash}.lnk");

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;

            object? shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null) return null;

            try
            {
                dynamic shell = shellObj;
                dynamic sc = shell.CreateShortcut(lnkPath);
                try
                {
                    sc.TargetPath = targetPath;
                    if (!string.IsNullOrWhiteSpace(arguments))
                        sc.Arguments = arguments;
                    if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
                        sc.WorkingDirectory = workingDir;
                    if (!string.IsNullOrWhiteSpace(iconLocation))
                        sc.IconLocation = iconLocation;
                    sc.Save();
                }
                finally
                {
                    Marshal.FinalReleaseComObject(sc);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shellObj);
            }

            return File.Exists(lnkPath) ? lnkPath : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns true if Windows Desktop icons are currently visible (checked live via SysListView32,
    /// falling back to Explorer\Advanced\HideIcons registry value).
    /// </summary>
    public static bool AreDesktopIconsVisible()
    {
        if (TryFindDesktopShellView(out _, out IntPtr listView) && listView != IntPtr.Zero)
            return IsWindowVisible(listView);

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(ExplorerAdvancedKey);
            if (key?.GetValue("HideIcons") is int hide)
                return hide == 0;
        }
        catch { }

        return true;
    }

    /// <summary>
    /// Smoothly hides or shows Windows Desktop icons immediately via SHELLDLL_DefView (WM_COMMAND 0x7402)
    /// without killing/restarting explorer.exe, and persists the state in Explorer\Advanced\HideIcons.
    /// </summary>
    public static bool SetDesktopIconsVisible(bool visible)
    {
        bool changed = false;
        try
        {
            if (TryFindDesktopShellView(out IntPtr defView, out IntPtr listView) && defView != IntPtr.Zero)
            {
                bool currentlyVisible = listView != IntPtr.Zero ? IsWindowVisible(listView) : AreDesktopIconsVisible();
                if (currentlyVisible != visible)
                {
                    SendMessageW(defView, WM_COMMAND, IDM_TOGGLE_DESKTOP_ICONS, IntPtr.Zero);
                    changed = true;
                }
            }
        }
        catch { }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(ExplorerAdvancedKey);
            key?.SetValue("HideIcons", visible ? 0 : 1, RegistryValueKind.DWord);
        }
        catch { }

        return changed;
    }

    private static bool TryFindDesktopShellView(out IntPtr shellDefView, out IntPtr sysListView)
    {
        shellDefView = IntPtr.Zero;
        sysListView = IntPtr.Zero;

        IntPtr progman = FindWindowW("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr def = FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (def != IntPtr.Zero)
            {
                shellDefView = def;
                sysListView = FindWindowExW(def, IntPtr.Zero, "SysListView32", null);
                return true;
            }
        }

        IntPtr foundDef = IntPtr.Zero;
        IntPtr foundList = IntPtr.Zero;
        var sb = new StringBuilder(32);

        EnumWindows((hwnd, _) =>
        {
            sb.Clear();
            if (GetClassNameW(hwnd, sb, sb.Capacity) > 0 && sb.ToString() == "WorkerW")
            {
                IntPtr def = FindWindowExW(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (def != IntPtr.Zero)
                {
                    foundDef = def;
                    foundList = FindWindowExW(def, IntPtr.Zero, "SysListView32", null);
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        shellDefView = foundDef;
        sysListView = foundList;
        return shellDefView != IntPtr.Zero;
    }

    private static bool IsSelfLiquidNookItem(string cleanName, string path)
    {
        if (cleanName.Equals("Liquid Nook", StringComparison.OrdinalIgnoreCase) ||
            cleanName.Equals("LiquidNook", StringComparison.OrdinalIgnoreCase))
            return true;

        string fileName = Path.GetFileName(path);
        return fileName.Equals("LiquidNook.exe", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Liquid Nook.lnk", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("Uninstall-LiquidNook.bat", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDedupKey(string name, string targetPath)
    {
        string normalizedName = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedName) && normalizedName != "app")
            return $"name:{normalizedName}";

        return $"path:{(targetPath ?? string.Empty).Trim().ToLowerInvariant()}";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string s = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(s) ? "Shortcut" : s;
    }
}
