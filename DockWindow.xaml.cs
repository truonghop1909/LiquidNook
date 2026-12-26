using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace LiquidNook;

public partial class DockWindow : Window
{
    private const string InternalReorderFormat = "LiquidDock_PinnedAppId";
    public const int MaxPinnedApps = 12;

    private readonly WidgetState _state;
    private readonly Action _onStateChanged;
    private readonly Action _onOpenHub;

    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;
    private AppDrawerWindow? _drawerWindow;

    private WpfPoint? _dragStartPoint;
    private DockAppItem? _dragCandidateItem;
    private bool _isInternalDragInProgress;

    public DockWindow(WidgetState state, Action onStateChanged, Action onOpenHub)
    {
        InitializeComponent();
        _state = state;
        _onStateChanged = onStateChanged;
        _onOpenHub = onOpenHub;

        AppIconService.SeedDefaultAppsIfEmpty(_state);
        ApplyBounds();
        RebuildCompactIcons();

        SourceInitialized += DockWindow_SourceInitialized;
        LocationChanged += (_, _) => SaveBounds();
        Deactivated += (_, _) =>
        {
            if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                NativeInterop.SendToDesktopBottom(_hwnd);
        };
    }

    private void DockWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        RefreshAppearance();
        _isInitializing = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_WINDOWPOSCHANGING && _state.PinMode == PinMode.Desktop)
        {
            NativeInterop.EnforceDesktopBottomInWindowPosChanging(lParam);
        }
        return IntPtr.Zero;
    }

    public void ApplyBounds(bool centerOnSinglePreset = false)
    {
        _isApplyingBounds = true;
        try
        {
            var topology = DisplayProfileService.DetectTopology();
            var wa = topology.PrimaryWorkArea;
            var b = _state.DockBounds;

            double curW = ActualWidth > 40 ? ActualWidth : (b.Width > 40 ? b.Width : 340);
            double curH = ActualHeight > 40 ? ActualHeight : (b.Height > 40 ? b.Height : 88);

            if (centerOnSinglePreset && topology.MonitorCount == 1)
            {
                b.Left = wa.Left + (wa.Width - curW) / 2.0;
                b.Top = wa.Bottom - curH - DisplayProfileService.DockTaskbarMargin;
            }

            b.Width = curW;
            b.Height = curH;
            DisplayProfileService.ClampBounds(b, topology, minW: 80, minH: 76, shadowPad: 0.0, edgeMargin: DisplayProfileService.DockTaskbarMargin);
            Left = b.Left;
            Top = b.Top;

            // After SizeToContent settles to exact ActualWidth/Height, re-center or clamp cleanly
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (ActualWidth <= 40 || ActualHeight <= 40) return;
                _isApplyingBounds = true;
                try
                {
                    var topo = DisplayProfileService.DetectTopology();
                    var pWa = topo.PrimaryWorkArea;
                    if (centerOnSinglePreset && topo.MonitorCount == 1)
                    {
                        Left = Math.Clamp(pWa.Left + (pWa.Width - ActualWidth) / 2.0,
                            pWa.Left + DisplayProfileService.SafeEdgeMargin,
                            Math.Max(pWa.Left + DisplayProfileService.SafeEdgeMargin, pWa.Right - ActualWidth - DisplayProfileService.SafeEdgeMargin));
                        Top = Math.Max(pWa.Top + DisplayProfileService.SafeEdgeMargin,
                            pWa.Bottom - ActualHeight - DisplayProfileService.DockTaskbarMargin);
                    }
                    else
                    {
                        var cur = new WindowBounds { Left = Left, Top = Top, Width = ActualWidth, Height = ActualHeight };
                        DisplayProfileService.ClampBounds(cur, topo, minW: 80, minH: 76, shadowPad: 0.0, edgeMargin: DisplayProfileService.DockTaskbarMargin);
                        Left = cur.Left;
                        Top = cur.Top;
                    }
                    _state.DockBounds.Left = Left;
                    _state.DockBounds.Top = Top;
                    _state.DockBounds.Width = ActualWidth;
                    _state.DockBounds.Height = ActualHeight;
                }
                finally
                {
                    _isApplyingBounds = false;
                }

                if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                    NativeInterop.SendToDesktopBottom(_hwnd);
            });
        }
        finally
        {
            _isApplyingBounds = false;
        }

        if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
            NativeInterop.SendToDesktopBottom(_hwnd);
    }

    private void SaveBounds()
    {
        if (_isInitializing || _isApplyingBounds) return;
        _state.DockBounds.Left = Left;
        _state.DockBounds.Top = Top;
        _state.DockBounds.Width = ActualWidth;
        _state.DockBounds.Height = ActualHeight;
        StorageService.Save(_state);
    }

    public void RefreshAppearance()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);

        // Synchronize with project themes while keeping LiquidClear true to rgba(16, 24, 40, 0.35-0.40) dark crystal spec
        switch (_state.Theme)
        {
            case GlassTheme.LiquidClear:
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x64, 0x10, 0x18, 0x28);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x59, 0x10, 0x18, 0x28); // exact rgba(16,24,40,0.35)
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x66, 0x17, 0x23, 0x3C);
                OuterRimBrush.GradientStops[0].Color = WpfColor.FromArgb(0xA6, 0xFF, 0xFF, 0xFF); // exact rgba(255,255,255,0.65)
                OuterRimBrush.GradientStops[3].Color = WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF); // exact rgba(255,255,255,0.10)
                break;
            case GlassTheme.MidnightGlass:
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x9C, 0x12, 0x1A, 0x2D);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x90, 0x0B, 0x11, 0x20);
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x9A, 0x17, 0x25, 0x54);
                OuterRimBrush.GradientStops[0].Color = p.RimStart;
                OuterRimBrush.GradientStops[3].Color = p.RimEnd;
                break;
            default:
                GlassBodyBrush.GradientStops[0].Color = p.BodyStart;
                GlassBodyBrush.GradientStops[1].Color = p.BodyMid;
                GlassBodyBrush.GradientStops[2].Color = p.BodyEnd;
                OuterRimBrush.GradientStops[0].Color = p.RimStart;
                OuterRimBrush.GradientStops[3].Color = p.RimEnd;
                break;
        }

        InnerRimBrush.GradientStops[0].Color = p.InnerRimTop;
        InnerRimBrush.GradientStops[2].Color = p.InnerRimBottom;
        SheenBrush.GradientStops[0].Color = p.SheenTop;
        SheenBrush.GradientStops[1].Color = p.SheenMid;
        CausticBrush.GradientStops[1].Color = p.CausticBottom;

        PinIconPath.Stroke = _state.AllowMove
            ? Brushes.White
            : new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
        PinIconPath.Fill = _state.AllowMove
            ? Brushes.Transparent
            : new SolidColorBrush(WpfColor.FromArgb(0x66, 0x38, 0xBD, 0xF8));
        PinRotate.Angle = _state.AllowMove ? 38 : 0;
        DragGripArea.Cursor = _state.AllowMove ? Cursors.SizeAll : Cursors.Arrow;

        RebuildCompactIcons();

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero)
        {
            NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
            if (_state.PinMode == PinMode.Desktop)
                NativeInterop.SendToDesktopBottom(_hwnd);
        }
    }

    public void RebuildCompactIcons()
    {
        DockContentHost.Children.Clear();
        DockContentHost.RowDefinitions.Clear();
        DockContentHost.ColumnDefinitions.Clear();

        var pinned = _state.DockApps
            .Where(a => a.IsPinned)
            .OrderBy(a => a.PinOrder)
            .Take(MaxPinnedApps)
            .ToList();

        bool plusAtBottom = _state.DockLayout is DockLayoutMode.Grid2x4 or DockLayoutMode.VerticalBar;

        var appsPanel = CreateAppsPanelForMode(_state.DockLayout, pinned.Count);
        foreach (var app in pinned)
        {
            appsPanel.Children.Add(CreatePinnedAppTile(app));
        }

        var plusOrb = CreateLiquidPlusOrb();

        if (pinned.Count == 0)
        {
            DockContentHost.Children.Add(plusOrb);
            return;
        }

        if (plusAtBottom)
        {
            DockContentHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            DockContentHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            DockContentHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var divider = new Border
            {
                Height = 1,
                Margin = new Thickness(8, 7, 8, 7),
                Background = new LinearGradientBrush(
                    WpfColor.FromArgb(0x08, 0xFF, 0xFF, 0xFF),
                    WpfColor.FromArgb(0x40, 0xFF, 0xFF, 0xFF),
                    0.0)
            };

            Grid.SetRow(appsPanel, 0);
            Grid.SetRow(divider, 1);
            Grid.SetRow(plusOrb, 2);

            DockContentHost.Children.Add(appsPanel);
            DockContentHost.Children.Add(divider);
            DockContentHost.Children.Add(plusOrb);
        }
        else
        {
            DockContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            DockContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            DockContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var divider = new Border
            {
                Width = 1,
                Margin = new Thickness(7, 8, 7, 8),
                Background = new LinearGradientBrush(
                    WpfColor.FromArgb(0x0A, 0xFF, 0xFF, 0xFF),
                    WpfColor.FromArgb(0x44, 0xFF, 0xFF, 0xFF),
                    90.0)
            };

            Grid.SetColumn(appsPanel, 0);
            Grid.SetColumn(divider, 1);
            Grid.SetColumn(plusOrb, 2);

            DockContentHost.Children.Add(appsPanel);
            DockContentHost.Children.Add(divider);
            DockContentHost.Children.Add(plusOrb);
        }
    }

    private static Panel CreateAppsPanelForMode(DockLayoutMode mode, int count)
    {
        return mode switch
        {
            DockLayoutMode.HorizontalBar => new StackPanel { Orientation = Orientation.Horizontal },
            DockLayoutMode.VerticalBar => new StackPanel { Orientation = Orientation.Vertical },
            DockLayoutMode.Grid2x4 => new UniformGrid
            {
                Columns = Math.Min(3, Math.Max(1, count))
            },
            _ => new UniformGrid // Grid4x2 (4x3 for up to 12 pinned apps)
            {
                Columns = Math.Min(4, Math.Max(1, count))
            }
        };
    }

    private UIElement CreatePinnedAppTile(DockAppItem app)
    {
        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        // Symmetrical 54x54 cell with uniform 3px margin (even 6px spacing between every icon tile)
        var host = new Grid
        {
            Width = 54,
            Height = 54,
            Margin = new Thickness(3),
            Background = Brushes.Transparent,
            AllowDrop = true,
            RenderTransformOrigin = new WpfPoint(0.5, 0.5),
            RenderTransform = tg,
            Cursor = Cursors.Hand,
            ToolTip = new ToolTip
            {
                Style = (Style)FindResource("DockCompactTooltip"),
                Content = app.Name
            }
        };

        // Soft multi-layer ambient shadow beneath the 14px glass icon tile (zero bitmap blur, pure crisp vector!)
        var ambientShadow = new Border
        {
            Width = 50,
            Height = 50,
            CornerRadius = new CornerRadius(14.5),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x3C, 0x02, 0x06, 0x17)),
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        // 14px Rounded Liquid Glass Tile
        var tile = new Border
        {
            Width = 50,
            Height = 50,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1.0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x10, 0xFF, 0xFF, 0xFF),
                45.0),
            BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(0x78, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF),
                45.0)
        };

        var tileInnerGrid = new Grid();

        // Top gloss sheen inside tile
        var tileSheen = new Border
        {
            Height = 20,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(13, 13, 22, 22),
            Margin = new Thickness(1, 1, 1, 0),
            IsHitTestVisible = false,
            Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x30, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
                90.0)
        };

        var img = new Image
        {
            Width = 32,
            Height = 32,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        tileInnerGrid.Children.Add(tileSheen);

        if (AppIconService.TryGetCachedIcon(app, out var cachedIcon) && cachedIcon is not null)
        {
            img.Source = cachedIcon;
            tileInnerGrid.Children.Add(img);
        }
        else
        {
            // Non-blocking Liquid Glass shimmer placeholder while extracting crisp 64x64 icon off UI thread
            var shimmer = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(WpfColor.FromArgb(0x36, 0xBA, 0xE6, 0xFD)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            var pulse = new DoubleAnimation(0.25, 0.72, TimeSpan.FromMilliseconds(550))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            shimmer.BeginAnimation(OpacityProperty, pulse);

            img.Opacity = 0.0;
            tileInnerGrid.Children.Add(shimmer);
            tileInnerGrid.Children.Add(img);

            _ = LoadTileIconAsync(app, img, shimmer);
        }

        tile.Child = tileInnerGrid;

        host.Children.Add(ambientShadow);
        host.Children.Add(tile);

        // macOS / iOS Spring Physics Hover Animation
        host.MouseEnter += (_, _) =>
        {
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.62 };
            var dur = TimeSpan.FromMilliseconds(250);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.17, dur) { EasingFunction = spring });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.17, dur) { EasingFunction = spring });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-4.0, dur) { EasingFunction = spring });

            tile.Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x42, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x1E, 0x7D, 0xD3, 0xFC),
                45.0);
            tile.BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(0xD8, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x55, 0x7D, 0xD3, 0xFC),
                45.0);
        };

        host.MouseLeave += (_, _) =>
        {
            var settle = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(190);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = settle });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = settle });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = settle });

            tile.Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x10, 0xFF, 0xFF, 0xFF),
                45.0);
            tile.BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(0x78, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF),
                45.0);
        };

        // Click / Double-click launch + Drag-and-drop reorder initiation
        host.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidateItem = app;

            if (_state.DockDoubleClickToLaunch && e.ClickCount == 2)
            {
                _dragStartPoint = null;
                _dragCandidateItem = null;
                AnimateTapBounce(scale);
                AppIconService.LaunchApp(app);
                e.Handled = true;
            }
        };

        host.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragStartPoint is null || _dragCandidateItem != app || _isInternalDragInProgress)
                return;

            WpfPoint cur = e.GetPosition(this);
            if (Math.Abs(cur.X - _dragStartPoint.Value.X) > 6 || Math.Abs(cur.Y - _dragStartPoint.Value.Y) > 6)
            {
                _isInternalDragInProgress = true;
                _dragStartPoint = null;
                try
                {
                    var data = new DataObject(InternalReorderFormat, app.Id);
                    DragDrop.DoDragDrop(host, data, DragDropEffects.Move);
                }
                finally
                {
                    _isInternalDragInProgress = false;
                    _dragCandidateItem = null;
                }
            }
        };

        host.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!_isInternalDragInProgress && _dragCandidateItem == app && _dragStartPoint is not null)
            {
                _dragStartPoint = null;
                _dragCandidateItem = null;

                if (!_state.DockDoubleClickToLaunch)
                {
                    AnimateTapBounce(scale);
                    AppIconService.LaunchApp(app);
                    e.Handled = true;
                }
            }
        };

        // Reorder drop target highlight & swap
        host.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(InternalReorderFormat))
            {
                tile.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
                tile.BorderThickness = new Thickness(1.6);
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
        };

        host.DragLeave += (_, e) =>
        {
            if (e.Data.GetDataPresent(InternalReorderFormat))
            {
                tile.BorderThickness = new Thickness(1.0);
                tile.BorderBrush = new LinearGradientBrush(
                    WpfColor.FromArgb(0x78, 0xFF, 0xFF, 0xFF),
                    WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF),
                    45.0);
            }
        };

        host.Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(InternalReorderFormat) &&
                e.Data.GetData(InternalReorderFormat) is string sourceId &&
                sourceId != app.Id)
            {
                e.Handled = true;
                ReorderPinnedApps(sourceId, app.Id);
            }
        };

        // Individual tile right-click quick actions
        host.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenTileQuickMenu(app, host);
        };

        return host;
    }

    private async Task LoadTileIconAsync(DockAppItem app, Image targetImg, Border shimmer)
    {
        try
        {
            var icon = await AppIconService.GetIconAsync(app);
            if (!Dispatcher.HasShutdownStarted)
            {
                targetImg.Source = icon;
                shimmer.BeginAnimation(OpacityProperty, null);
                shimmer.Visibility = Visibility.Collapsed;
                targetImg.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));
            }
        }
        catch
        {
            shimmer.Visibility = Visibility.Collapsed;
        }
    }

    private UIElement CreateLiquidPlusOrb()
    {
        var scale = new ScaleTransform(1.0, 1.0);
        var host = new Grid
        {
            Width = 54,
            Height = 54,
            Margin = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new WpfPoint(0.5, 0.5),
            RenderTransform = scale,
            Cursor = Cursors.Hand,
            ToolTip = new ToolTip
            {
                Style = (Style)FindResource("DockCompactTooltip"),
                Content = "Tất cả ứng dụng & Quản lý (+)"
            }
        };

        var shadow = new Ellipse
        {
            Width = 46,
            Height = 46,
            Fill = new SolidColorBrush(WpfColor.FromArgb(0x3E, 0x02, 0x06, 0x17)),
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        // Circular Liquid Glass '+' Orb
        var orb = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            BorderThickness = new Thickness(1.05),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new RadialGradientBrush
            {
                Center = new WpfPoint(0.38, 0.32),
                GradientOrigin = new WpfPoint(0.35, 0.30),
                GradientStops =
                [
                    new GradientStop(WpfColor.FromArgb(0x4C, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(WpfColor.FromArgb(0x28, 0x38, 0xBD, 0xF8), 0.65),
                    new GradientStop(WpfColor.FromArgb(0x3A, 0x81, 0x8C, 0xF8), 1.0)
                ]
            },
            BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(0xCC, 0xFF, 0xFF, 0xFF),
                WpfColor.FromArgb(0x38, 0x7D, 0xD3, 0xFC),
                45.0)
        };

        var plusPath = new Path
        {
            Data = Geometry.Parse("M 8,0 L 8,16 M 0,8 L 16,8"),
            Stroke = Brushes.White,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        orb.Child = plusPath;

        host.Children.Add(shadow);
        host.Children.Add(orb);

        host.MouseEnter += (_, _) =>
        {
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.65 };
            var dur = TimeSpan.FromMilliseconds(240);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.16, dur) { EasingFunction = spring });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.16, dur) { EasingFunction = spring });
        };

        host.MouseLeave += (_, _) =>
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(180);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        };

        host.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            AnimateTapBounce(scale);
            ToggleAppDrawer();
        };

        return host;
    }

    private static void AnimateTapBounce(ScaleTransform scale)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)),
            new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void ReorderPinnedApps(string draggedId, string targetId)
    {
        var pinned = _state.DockApps
            .Where(a => a.IsPinned)
            .OrderBy(a => a.PinOrder)
            .ToList();

        int fromIdx = pinned.FindIndex(a => a.Id == draggedId);
        int toIdx = pinned.FindIndex(a => a.Id == targetId);
        if (fromIdx < 0 || toIdx < 0 || fromIdx == toIdx) return;

        var item = pinned[fromIdx];
        pinned.RemoveAt(fromIdx);
        pinned.Insert(toIdx, item);

        for (int i = 0; i < pinned.Count; i++)
            pinned[i].PinOrder = i;

        RebuildCompactIcons();
        _onStateChanged();
    }

    public void ToggleAppDrawer()
    {
        if (_drawerWindow is not null && _drawerWindow.IsVisible)
        {
            _drawerWindow.CloseDrawerSmoothly();
            return;
        }

        _drawerWindow ??= new AppDrawerWindow(_state, () =>
        {
            RebuildCompactIcons();
            _onStateChanged();
        });

        var dockRect = new Rect(Left, Top, ActualWidth, ActualHeight);
        _drawerWindow.ShowBesideDock(dockRect);
    }

    public void CloseDrawerIfOpen()
    {
        if (_drawerWindow is not null)
        {
            _drawerWindow.CloseDrawerSmoothly();
            _drawerWindow.Close();
            _drawerWindow = null;
            AppIconService.PruneCacheToPinnedOnly(_state.DockApps);
        }
    }

    private void OpenTileQuickMenu(DockAppItem app, FrameworkElement target)
    {
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu"),
            PlacementTarget = target
        };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action action)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(MakeItem($"🚀 Mở {app.Name}", () => AppIconService.LaunchApp(app)));
        menu.Items.Add(MakeItem("★ Bỏ ghim khỏi thanh thu gọn", () =>
        {
            app.IsPinned = false;
            var rem = _state.DockApps.Where(a => a.IsPinned).OrderBy(a => a.PinOrder).ToList();
            for (int i = 0; i < rem.Count; i++) rem[i].PinOrder = i;
            RebuildCompactIcons();
            _onStateChanged();
        }));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("➕ Mở kho ứng dụng & Quản lý", ToggleAppDrawer));
        menu.IsOpen = true;
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu")
        };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action action, bool isChecked = false)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle, IsChecked = isChecked };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(MakeItem("➕ Mở tất cả ứng dụng (App Drawer)", ToggleAppDrawer));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("Bố cục Lưới 4×3", () => SetLayout(DockLayoutMode.Grid4x2), _state.DockLayout == DockLayoutMode.Grid4x2));
        menu.Items.Add(MakeItem("Bố cục Lưới 3×4", () => SetLayout(DockLayoutMode.Grid2x4), _state.DockLayout == DockLayoutMode.Grid2x4));
        menu.Items.Add(MakeItem("Bố cục Thanh ngang", () => SetLayout(DockLayoutMode.HorizontalBar), _state.DockLayout == DockLayoutMode.HorizontalBar));
        menu.Items.Add(MakeItem("Bố cục Thanh dọc", () => SetLayout(DockLayoutMode.VerticalBar), _state.DockLayout == DockLayoutMode.VerticalBar));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("Nhấp đúp (Double-Click) để mở App", () =>
        {
            _state.DockDoubleClickToLaunch = !_state.DockDoubleClickToLaunch;
            _onStateChanged();
        }, _state.DockDoubleClickToLaunch));
        menu.Items.Add(MakeItem("Cho phép di chuyển Widget", () =>
        {
            _state.AllowMove = !_state.AllowMove;
            _onStateChanged();
        }, _state.AllowMove));
        menu.Items.Add(MakeItem("🎛️ Bảng quản lý Widget (Hub)", _onOpenHub));
        menu.Items.Add(MakeItem("↺ Đặt lại bố cục mặc định", () => App.Instance?.RequestResetLayout()));
        menu.Items.Add(MakeItem("Ẩn Liquid Dock", () =>
        {
            CloseDrawerIfOpen();
            _state.ShowDockWidget = false;
            _onStateChanged();
        }));
        menu.IsOpen = true;
    }

    private void SetLayout(DockLayoutMode mode)
    {
        _state.DockLayout = mode;
        RebuildCompactIcons();
        _onStateChanged();
    }

    private void CycleLayoutBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DockLayoutMode next = _state.DockLayout switch
        {
            DockLayoutMode.Grid4x2 => DockLayoutMode.HorizontalBar,
            DockLayoutMode.HorizontalBar => DockLayoutMode.Grid2x4,
            DockLayoutMode.Grid2x4 => DockLayoutMode.VerticalBar,
            _ => DockLayoutMode.Grid4x2
        };
        SetLayout(next);
    }

    private void PinLockBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _state.AllowMove = !_state.AllowMove;
        _onStateChanged();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onOpenHub();
    }

    private void DragGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        e.Handled = true;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        HoverControlPill.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverControlPill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(InternalReorderFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _drawerWindow ??= new AppDrawerWindow(_state, () =>
            {
                RebuildCompactIcons();
                _onStateChanged();
            });
            _drawerWindow.AddPathsToDock(files);
            RebuildCompactIcons();
            e.Handled = true;
        }
    }
}
