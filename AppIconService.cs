using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;

namespace LiquidNook;

/// <summary>
/// High-DPI native Win32 shell icon extractor (48x48 / 256x256 alpha-blended icons for .exe, .lnk, folders, files),
/// custom icon loader, app launcher, and default app auto-discovery with frozen ImageSource caching for ultra-low RAM.
/// </summary>
internal static class AppIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource> IconCache = new(StringComparer.OrdinalIgnoreCase);

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(
        string lpszFile,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        [Out] IntPtr[] phicon,
        [Out] uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static void ClearCacheForItem(DockAppItem item)
    {
        string key = GetCacheKey(item);
        IconCache.TryRemove(key, out _);
    }

    public static void ClearAllCache()
    {
        IconCache.Clear();
    }

    /// <summary>
    /// Evicts unpinned App Drawer icon bitmaps from memory while keeping pinned Dock icons cached.
    /// </summary>
    public static void PruneCacheToPinnedOnly(IEnumerable<DockAppItem> apps)
    {
        var pinnedKeys = new HashSet<string>(
            apps.Where(a => a.IsPinned).Select(GetCacheKey),
            StringComparer.OrdinalIgnoreCase);

        foreach (var key in IconCache.Keys)
        {
            if (!pinnedKeys.Contains(key))
                IconCache.TryRemove(key, out _);
        }
    }

    private static string GetCacheKey(DockAppItem item) =>
        $"{item.TargetPath}|{item.CustomIconPath ?? string.Empty}";

    public static bool TryGetCachedIcon(DockAppItem item, out ImageSource? icon)
    {
        return IconCache.TryGetValue(GetCacheKey(item), out icon);
    }

    public static Task<ImageSource> GetIconAsync(DockAppItem item)
    {
        if (IconCache.TryGetValue(GetCacheKey(item), out var cached))
            return Task.FromResult(cached);

        return Task.Run(() => GetIcon(item));
    }

    public static void PrewarmPinnedIconsInBackground(IEnumerable<DockAppItem> apps)
    {
        var pinned = apps.Where(a => a.IsPinned).OrderBy(a => a.PinOrder).Take(DockWindow.MaxPinnedApps).ToList();
        if (pinned.Count == 0) return;

        _ = Task.Run(() =>
        {
            Parallel.ForEach(pinned, new ParallelOptions { MaxDegreeOfParallelism = 4 }, app =>
            {
                _ = GetIcon(app);
            });
        });
    }

    public static ImageSource GetIcon(DockAppItem item)
    {
        string key = GetCacheKey(item);
        if (IconCache.TryGetValue(key, out var cached))
            return cached;

        ImageSource? resolved = null;

        // 1. Custom icon override if specified
        if (!string.IsNullOrWhiteSpace(item.CustomIconPath) &&
            (File.Exists(item.CustomIconPath) || Directory.Exists(item.CustomIconPath)))
        {
            resolved = LoadFromPath(item.CustomIconPath);
        }

        // 2. Native shell icon from TargetPath (.exe, .lnk, folder, document)
        if (resolved is null && !string.IsNullOrWhiteSpace(item.TargetPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(item.TargetPath);
            if (File.Exists(expanded) || Directory.Exists(expanded))
            {
                resolved = ExtractShellIcon(expanded);
            }
        }

        // 3. Fallback crisp vector Liquid Glass icon
        resolved ??= CreateFallbackGlassIcon(item.Name);
        IconCache[key] = resolved;
        return resolved;
    }

    private static ImageSource? LoadFromPath(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.DecodePixelWidth = 48;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                // Fall through to shell extractor
            }
        }

        return ExtractShellIcon(path);
    }

    private static (string? TargetPath, string? IconPath, int IconIndex) ResolveShortcut(string lnkPath)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return (null, null, 0);

            object? shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null) return (null, null, 0);

            try
            {
                dynamic shell = shellObj;
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                try
                {
                    string target = shortcut.TargetPath as string ?? string.Empty;
                    string iconLoc = shortcut.IconLocation as string ?? string.Empty;

                    string? iconPath = null;
                    int iconIndex = 0;

                    if (!string.IsNullOrWhiteSpace(iconLoc))
                    {
                        int comma = iconLoc.LastIndexOf(',');
                        if (comma >= 0)
                        {
                            iconPath = Environment.ExpandEnvironmentVariables(iconLoc[..comma].Trim());
                            _ = int.TryParse(iconLoc[(comma + 1)..].Trim(), out iconIndex);
                        }
                        else
                        {
                            iconPath = Environment.ExpandEnvironmentVariables(iconLoc.Trim());
                        }
                    }

                    string? expandedTarget = string.IsNullOrWhiteSpace(target)
                        ? null
                        : Environment.ExpandEnvironmentVariables(target.Trim());

                    return (expandedTarget, string.IsNullOrWhiteSpace(iconPath) ? null : iconPath, iconIndex);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(shortcut);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shellObj);
            }
        }
        catch
        {
            return (null, null, 0);
        }
    }

    private static (string? IconPath, int IconIndex) ResolveUrlShortcutIcon(string urlPath)
    {
        try
        {
            string? iconFile = null;
            int iconIndex = 0;
            foreach (string rawLine in File.ReadLines(urlPath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                {
                    iconFile = Environment.ExpandEnvironmentVariables(line["IconFile=".Length..].Trim().Trim('"'));
                }
                else if (line.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
                {
                    _ = int.TryParse(line["IconIndex=".Length..].Trim(), out iconIndex);
                }
            }
            return (string.IsNullOrWhiteSpace(iconFile) ? null : iconFile, iconIndex);
        }
        catch
        {
            return (null, 0);
        }
    }

    private static ImageSource? ExtractFromExecutableOrIcon(string filePath, int iconIndex)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
            return LoadFromPath(filePath);

        if (ext is not (".exe" or ".ico" or ".dll"))
            return null;

        IntPtr[] hIcons = new IntPtr[1];
        uint[] ids = new uint[1];
        uint extracted = PrivateExtractIcons(filePath, iconIndex, 48, 48, hIcons, ids, 1, 0);
        if (extracted > 0 && hIcons[0] != IntPtr.Zero)
        {
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    hIcons[0],
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                DestroyIcon(hIcons[0]);
            }
        }

        return null;
    }

    private static ImageSource? ExtractShellIcon(string path)
    {
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();

            // 1. For .lnk shortcuts: resolve actual target executable & custom icon directly
            //    so we always get crisp 64x64 native app icons with ZERO Windows shortcut arrow!
            if (ext == ".lnk" && File.Exists(path))
            {
                var (targetPath, iconPath, iconIndex) = ResolveShortcut(path);

                if (!string.IsNullOrWhiteSpace(iconPath))
                {
                    var fromCustomLoc = ExtractFromExecutableOrIcon(iconPath, iconIndex);
                    if (fromCustomLoc is not null) return fromCustomLoc;
                }

                if (!string.IsNullOrWhiteSpace(targetPath))
                {
                    var fromTarget = ExtractFromExecutableOrIcon(targetPath, 0);
                    if (fromTarget is not null) return fromTarget;

                    if (File.Exists(targetPath) || Directory.Exists(targetPath))
                        path = targetPath;
                }
            }

            // 1b. For .url internet/Steam shortcuts: read IconFile / IconIndex directly for crisp 48x48 icons
            if (ext == ".url" && File.Exists(path))
            {
                var (urlIconPath, urlIconIndex) = ResolveUrlShortcutIcon(path);
                if (!string.IsNullOrWhiteSpace(urlIconPath))
                {
                    var fromUrlIcon = ExtractFromExecutableOrIcon(urlIconPath, urlIconIndex);
                    if (fromUrlIcon is not null) return fromUrlIcon;
                }
            }

            // 2. Direct 64x64 PE/ICO extraction (crisp, zero shortcut overlay, zero COM thumbcache overhead)
            var direct = ExtractFromExecutableOrIcon(path, 0);
            if (direct is not null) return direct;

            // 3. Clean Shell fallback (explicitly WITHOUT SHGFI_LINKOVERLAY so no shortcut arrow is drawn)
            var shfi = new SHFILEINFO();
            if (SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON) != IntPtr.Zero &&
                shfi.hIcon != IntPtr.Zero)
            {
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        shfi.hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    DestroyIcon(shfi.hIcon);
                }
            }
        }
        catch
        {
            // Ignore shell extraction failures and use vector fallback
        }

        return null;
    }

    private static ImageSource CreateFallbackGlassIcon(string name)
    {
        string letter = string.IsNullOrWhiteSpace(name) ? "A" : char.ToUpperInvariant(name.Trim()[0]).ToString();

        var group = new DrawingGroup();
        var rectGeom = new RectangleGeometry(new Rect(4, 4, 56, 56), 14, 14);
        var grad = new LinearGradientBrush(
            WpfColor.FromArgb(0xCC, 0x38, 0xBD, 0xF8),
            WpfColor.FromArgb(0xCC, 0x81, 0x8C, 0xF8),
            45.0);
        var pen = new WpfPen(new SolidColorBrush(WpfColor.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), 1.5);
        group.Children.Add(new GeometryDrawing(grad, pen, rectGeom));

        var ft = new FormattedText(
            letter,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            28,
            Brushes.White,
            1.25);
        group.Children.Add(new GeometryDrawing(
            Brushes.White,
            null,
            ft.BuildGeometry(new Point(32 - ft.Width / 2.0, 32 - ft.Height / 2.0))));

        group.Freeze();
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    /// <summary>
    /// Cleans file/shortcut names by removing extensions and '- Shortcut' suffixes.
    /// </summary>
    public static string CleanDisplayName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "App";

        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Directory.Exists(trimmed)
            ? Path.GetFileName(trimmed)
            : Path.GetFileNameWithoutExtension(trimmed);

        if (string.IsNullOrWhiteSpace(name))
            name = trimmed;

        string[] suffixes = [" - Shortcut", " - Phím tắt", " - Copy", ".lnk", ".exe", ".url"];
        foreach (string s in suffixes)
        {
            if (name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                name = name[..^s.Length].Trim();
        }

        if (name.StartsWith("Shortcut to ", StringComparison.OrdinalIgnoreCase))
            name = name[12..].Trim();

        return string.IsNullOrWhiteSpace(name) ? "App" : name;
    }

    public static bool LaunchApp(DockAppItem item)
    {
        try
        {
            string target = Environment.ExpandEnvironmentVariables(item.TargetPath);

            // If user pinned Liquid Nook itself (.exe or .lnk) on Liquid Dock, open Hub directly with 0ms latency!
            if (IsLiquidNookSelfTarget(target, item.Name))
            {
                App.Instance?.OpenHub();
                return true;
            }

            var psi = new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            };
            string? dir = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                psi.WorkingDirectory = dir;
            }
            Process.Start(psi);
            return true;
        }
        catch
        {
            MessageBox.Show(
                $"Không thể mở đường dẫn:\n{item.TargetPath}\n\nVui lòng kiểm tra lại file hoặc cập nhật đường dẫn trong mục Quản lý.",
                "Liquid Dock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
    }

    private static bool IsLiquidNookSelfTarget(string targetPath, string? displayName)
    {
        try
        {
            string? selfExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfExe) &&
                string.Equals(Path.GetFullPath(targetPath), Path.GetFullPath(selfExe), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string fileName = Path.GetFileName(targetPath);
            if (fileName.Equals("LiquidNook.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("Liquid Nook.lnk", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("LiquidNook.lnk", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(displayName) &&
                displayName.Trim().Equals("Liquid Nook", StringComparison.OrdinalIgnoreCase) &&
                targetPath.Contains("LiquidNook", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Auto-discovers real installed Windows utilities &amp; browsers on first run so the Dock works immediately.
    /// </summary>
    public static void SeedDefaultAppsIfEmpty(WidgetState state)
    {
        if (state.DockApps.Count > 0) return;

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        (string Name, string[] Candidates)[] candidates =
        [
            ("File Explorer", [Path.Combine(winDir, "explorer.exe")]),
            ("Chrome", [
                Path.Combine(progFiles, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(progFilesX86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(localApp, @"Google\Chrome\Application\chrome.exe")
            ]),
            ("Microsoft Edge", [
                Path.Combine(progFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(progFiles, @"Microsoft\Edge\Application\msedge.exe")
            ]),
            ("VS Code", [
                Path.Combine(localApp, @"Programs\Microsoft VS Code\Code.exe"),
                Path.Combine(progFiles, @"Microsoft VS Code\Code.exe")
            ]),
            ("Terminal", [
                Path.Combine(localApp, @"Microsoft\WindowsApps\wt.exe"),
                Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe")
            ]),
            ("Notepad", [
                Path.Combine(sys32, "notepad.exe"),
                Path.Combine(winDir, "notepad.exe")
            ]),
            ("Calculator", [Path.Combine(sys32, "calc.exe")]),
            ("Paint", [Path.Combine(sys32, "mspaint.exe")]),
            ("Task Manager", [Path.Combine(sys32, "Taskmgr.exe")]),
            ("Downloads", [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")])
        ];

        int order = 0;
        foreach (var (name, paths) in candidates)
        {
            string? found = paths.FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
            if (found is null) continue;

            state.DockApps.Add(new DockAppItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                TargetPath = found,
                IsPinned = order < DockWindow.MaxPinnedApps,
                PinOrder = order
            });
            order++;
        }
    }
}
