using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

public partial class AppDrawerWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onDockStateChanged;

    private bool _isEditMode;
    private bool _isModalDialogOpen;
    private bool _isClosingSafe;
    private DockAppItem? _editingItem;

    public AppDrawerWindow(WidgetState state, Action onDockStateChanged)
    {
        InitializeComponent();
        _state = state;
        _onDockStateChanged = onDockStateChanged;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeInterop.HideFromAltTab(hwnd);
            NativeInterop.SetBlurEffect(hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
        };
    }

    public void ShowBesideDock(Rect dockRect)
    {
        _isClosingSafe = false;
        _isEditMode = false;
        _editingItem = null;
        InlineEditorPanel.Visibility = Visibility.Collapsed;
        SearchBox.Text = string.Empty;
        UpdateEditModeButtonVisual();

        PositionSmartlyNearDock(dockRect);
        RefreshDrawerUI();

        if (!IsVisible)
            Show();

        Activate();
        SearchBox.Focus();

        // Smooth Liquid Glass spring entrance animation
        PopupScale.ScaleX = 0.93;
        PopupScale.ScaleY = 0.93;
        RootContainer.Opacity = 0.0;

        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 };
        var dur = TimeSpan.FromMilliseconds(210);
        PopupScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        PopupScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
        RootContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)));
    }

    private void PositionSmartlyNearDock(Rect dockRect)
    {
        var wa = SystemParameters.WorkArea;
        const double gap = 12.0;

        double targetLeft;
        double targetTop;

        if (_state.DockLayout == DockLayoutMode.HorizontalBar)
        {
            // Place above or below horizontal dock bar
            targetLeft = dockRect.Left + (dockRect.Width - Width) / 2.0;
            targetTop = (dockRect.Top - Height - gap >= wa.Top)
                ? dockRect.Top - Height - gap
                : dockRect.Bottom + gap;
        }
        else
        {
            // Place right beside dock if room, otherwise to the left
            targetLeft = (dockRect.Right + Width + gap <= wa.Right)
                ? dockRect.Right + gap
                : dockRect.Left - Width - gap;
            targetTop = dockRect.Top;
        }

        Left = Math.Clamp(targetLeft, wa.Left + 10, wa.Right - Width - 10);
        Top = Math.Clamp(targetTop, wa.Top + 10, wa.Bottom - Height - 10);
    }

    public void CloseDrawerSmoothly()
    {
        if (_isClosingSafe || !IsVisible) return;
        _isClosingSafe = true;
        InlineEditorPanel.Visibility = Visibility.Collapsed;
        _editingItem = null;
        Hide();
        NativeInterop.TrimMemory();
    }

    public void RefreshDrawerUI()
    {
        int pinnedCount = _state.DockApps.Count(a => a.IsPinned);
        PinCountBadge.Text = $"Đã ghim {pinnedCount}/{DockWindow.MaxPinnedApps}";

        ClickModeText.Text = _state.DockDoubleClickToLaunch ? "2-Click mở" : "1-Click mở";
        HighlightSelectedLayoutChip();

        string query = (SearchBox.Text ?? string.Empty).Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;

        var filtered = _state.DockApps
            .OrderByDescending(a => a.IsPinned)
            .ThenBy(a => a.IsPinned ? a.PinOrder : int.MaxValue)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(a => string.IsNullOrEmpty(query) || a.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .ToList();

        AppsWrapPanel.Children.Clear();
        foreach (var app in filtered)
        {
            AppsWrapPanel.Children.Add(CreateDrawerAppCard(app, pinnedCount));
        }

        EmptyStateText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private UIElement CreateDrawerAppCard(DockAppItem app, int totalPinned)
    {
        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var card = new Border
        {
            Width = 90,
            Height = 86,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(app.IsPinned
                ? WpfColor.FromArgb(0x24, 0x38, 0xBD, 0xF8)
                : WpfColor.FromArgb(0x16, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(app.IsPinned
                ? WpfColor.FromArgb(0x68, 0x7D, 0xD3, 0xFC)
                : WpfColor.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0.9),
            Cursor = Cursors.Hand,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = tg,
            ToolTip = new ToolTip
            {
                Style = (Style)FindResource("LiquidTooltip"),
                Content = _isEditMode ? $"{app.Name} (Bấm ★ để ghim/bỏ ghim)" : app.Name
            }
        };

        var rootGrid = new Grid();

        // Main Icon + Label Stack
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(4, 6, 4, 4)
        };

        var iconPlate = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0.85),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var img = new Image
        {
            Source = AppIconService.GetIcon(app),
            Width = 30,
            Height = 30,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        iconPlate.Child = img;

        var label = new TextBlock
        {
            Text = app.Name,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11.2,
            Foreground = new SolidColorBrush(WpfColor.FromArgb(0xF2, 0xF8, 0xFA, 0xFC)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 80,
            Margin = new Thickness(0, 5, 0, 0)
        };

        stack.Children.Add(iconPlate);
        stack.Children.Add(label);
        rootGrid.Children.Add(stack);

        // Top-Right Star / Pin Badge (Always visible if pinned or in Edit Mode; fades in on hover otherwise)
        var starBtn = new Button
        {
            Width = 21,
            Height = 21,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 3, 0),
            Cursor = Cursors.Hand,
            Opacity = (app.IsPinned || _isEditMode) ? 1.0 : 0.0,
            ToolTip = app.IsPinned ? "Bỏ ghim khỏi màn hình thu gọn" : $"Ghim ra màn hình thu gọn (tối đa {DockWindow.MaxPinnedApps})"
        };
        starBtn.Template = CreateMicroCircleTemplate(
            app.IsPinned ? WpfColor.FromArgb(0xD8, 0x02, 0x84, 0xC7) : WpfColor.FromArgb(0x88, 0x0F, 0x17, 0x2A),
            app.IsPinned ? WpfColor.FromArgb(0xEE, 0xBA, 0xE6, 0xFD) : WpfColor.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        starBtn.Content = new TextBlock
        {
            Text = app.IsPinned ? "★" : "☆",
            FontSize = 11,
            Foreground = app.IsPinned
                ? new SolidColorBrush(WpfColor.FromRgb(0xFD, 0xE0, 0x47))
                : Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0)
        };
        starBtn.Click += (_, e) =>
        {
            e.Handled = true;
            TogglePinApp(app);
        };
        rootGrid.Children.Add(starBtn);

        // In Edit Mode: Top-Left Delete (✕) & Bottom-Right Rename (✎) micro badges
        if (_isEditMode)
        {
            var delBtn = new Button
            {
                Width = 20,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(3, 3, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = "Xóa ứng dụng này"
            };
            delBtn.Template = CreateMicroCircleTemplate(
                WpfColor.FromArgb(0xCC, 0xDC, 0x26, 0x26),
                WpfColor.FromArgb(0xAA, 0xFE, 0xCA, 0xCA));
            delBtn.Content = new TextBlock
            {
                Text = "✕",
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                DeleteApp(app);
            };
            rootGrid.Children.Add(delBtn);

            var editBtn = new Button
            {
                Width = 20,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 22),
                Cursor = Cursors.Hand,
                ToolTip = "Đổi tên / Gán icon riêng"
            };
            editBtn.Template = CreateMicroCircleTemplate(
                WpfColor.FromArgb(0xCC, 0x33, 0x41, 0x55),
                WpfColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
            editBtn.Content = new TextBlock
            {
                Text = "✎",
                FontSize = 10,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            editBtn.Click += (_, e) =>
            {
                e.Handled = true;
                BeginEditApp(app);
            };
            rootGrid.Children.Add(editBtn);
        }

        card.Child = rootGrid;

        // Spring physics hover effect
        card.MouseEnter += (_, _) =>
        {
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
            var dur = TimeSpan.FromMilliseconds(220);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.07, dur) { EasingFunction = spring });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.07, dur) { EasingFunction = spring });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-2.0, dur) { EasingFunction = spring });
            if (!app.IsPinned && !_isEditMode)
                starBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(140)));
        };

        card.MouseLeave += (_, _) =>
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(180);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
            if (!app.IsPinned && !_isEditMode)
                starBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
        };

        // Launch or Edit on click
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindParent<Button>(d) is not null)
                return;

            if (_isEditMode)
            {
                BeginEditApp(app);
                e.Handled = true;
                return;
            }

            bool shouldLaunch = _state.DockDoubleClickToLaunch ? e.ClickCount == 2 : e.ClickCount == 1;
            if (shouldLaunch)
            {
                e.Handled = true;
                if (AppIconService.LaunchApp(app))
                    CloseDrawerSmoothly();
            }
        };

        // Right-click context menu for fast Pin / Rename / Icon / Delete anytime
        card.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenCardContextMenu(app, card);
        };

        return card;
    }

    private static T? FindParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static ControlTemplate CreateMicroCircleTemplate(WpfColor bg, WpfColor border)
    {
        var template = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border));
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(10.5));
        bdFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(bg));
        bdFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(border));
        bdFactory.SetValue(Border.BorderThicknessProperty, new Thickness(0.85));

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);

        template.VisualTree = bdFactory;
        return template;
    }

    private void OpenCardContextMenu(DockAppItem app, FrameworkElement target)
    {
        _isModalDialogOpen = true;
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu"),
            PlacementTarget = target
        };
        menu.Closed += (_, _) => _isModalDialogOpen = false;

        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action action, bool isChecked = false)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle, IsChecked = isChecked };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(MakeItem("🚀 Mở ứng dụng", () =>
        {
            if (AppIconService.LaunchApp(app)) CloseDrawerSmoothly();
        }));
        menu.Items.Add(MakeItem(app.IsPinned ? "★ Bỏ ghim khỏi thanh thu gọn" : $"☆ Ghim ra thanh thu gọn (tối đa {DockWindow.MaxPinnedApps})",
            () => TogglePinApp(app), app.IsPinned));
        menu.Items.Add(MakeItem("✎ Đổi tên hiển thị", () => BeginEditApp(app)));
        menu.Items.Add(MakeItem("🖼 Gán icon tùy chỉnh...", () => PickCustomIconForApp(app)));
        if (!string.IsNullOrWhiteSpace(app.CustomIconPath))
        {
            menu.Items.Add(MakeItem("↺ Khôi phục icon gốc", () =>
            {
                AppIconService.ClearCacheForItem(app);
                app.CustomIconPath = null;
                SaveAndNotify();
            }));
        }
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("🗑 Xóa khỏi danh sách", () => DeleteApp(app)));
        menu.IsOpen = true;
    }

    private void TogglePinApp(DockAppItem app)
    {
        if (app.IsPinned)
        {
            app.IsPinned = false;
            NormalizePinOrders();
        }
        else
        {
            int currentPinned = _state.DockApps.Count(a => a.IsPinned);
            if (currentPinned >= DockWindow.MaxPinnedApps)
            {
                _isModalDialogOpen = true;
                MessageBox.Show(
                    this,
                    $"Thanh thu gọn hỗ trợ tối đa {DockWindow.MaxPinnedApps} ứng dụng nổi bật.\nHãy bỏ ghim 1 ứng dụng khác trước khi ghim thêm nhé!",
                    $"Liquid Dock ({DockWindow.MaxPinnedApps}/{DockWindow.MaxPinnedApps})",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _isModalDialogOpen = false;
                Activate();
                return;
            }
            app.IsPinned = true;
            app.PinOrder = currentPinned;
        }

        SaveAndNotify();
    }

    private void NormalizePinOrders()
    {
        var pinned = _state.DockApps.Where(a => a.IsPinned).OrderBy(a => a.PinOrder).ToList();
        for (int i = 0; i < pinned.Count; i++)
            pinned[i].PinOrder = i;
    }

    private void BeginEditApp(DockAppItem app)
    {
        _editingItem = app;
        RenameTextBox.Text = app.Name;
        InlineEditorPanel.Visibility = Visibility.Visible;
        RenameTextBox.Focus();
        RenameTextBox.SelectAll();
    }

    private void DeleteApp(DockAppItem app)
    {
        if (_editingItem == app)
        {
            _editingItem = null;
            InlineEditorPanel.Visibility = Visibility.Collapsed;
        }
        _state.DockApps.Remove(app);
        NormalizePinOrders();
        SaveAndNotify();
    }

    private void SaveRenameBtn_Click(object sender, RoutedEventArgs e) => CommitInlineRename();

    private void RenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlineRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            InlineEditorPanel.Visibility = Visibility.Collapsed;
            _editingItem = null;
            e.Handled = true;
        }
    }

    private void CommitInlineRename()
    {
        if (_editingItem is not null)
        {
            string cleaned = (RenameTextBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cleaned))
                _editingItem.Name = cleaned;
        }
        InlineEditorPanel.Visibility = Visibility.Collapsed;
        _editingItem = null;
        SaveAndNotify();
    }

    private void PickCustomIconBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_editingItem is not null)
            PickCustomIconForApp(_editingItem);
    }

    private void PickCustomIconForApp(DockAppItem app)
    {
        _isModalDialogOpen = true;
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = $"Chọn icon tùy chỉnh cho '{app.Name}'",
                Filter = "Icon & Image Files (*.ico;*.png;*.jpg;*.jpeg;*.exe)|*.ico;*.png;*.jpg;*.jpeg;*.exe|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) == true)
            {
                AppIconService.ClearCacheForItem(app);
                app.CustomIconPath = dlg.FileName;
                SaveAndNotify();
            }
        }
        finally
        {
            _isModalDialogOpen = false;
            Activate();
        }
    }

    private void EditModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isEditMode = !_isEditMode;
        if (!_isEditMode)
        {
            InlineEditorPanel.Visibility = Visibility.Collapsed;
            _editingItem = null;
        }
        UpdateEditModeButtonVisual();
        RefreshDrawerUI();
    }

    private void UpdateEditModeButtonVisual()
    {
        EditModeBtnText.Text = _isEditMode ? "✓ Xong" : "✎ Quản lý";
        EditModeBtnText.Foreground = _isEditMode
            ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC))
            : Brushes.White;
    }

    private void AddAppBtn_Click(object sender, RoutedEventArgs e)
    {
        _isModalDialogOpen = true;
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu"),
            PlacementTarget = AddAppBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        menu.Closed += (_, _) => _isModalDialogOpen = false;

        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");

        var addFileItem = new MenuItem { Header = "🚀 Chọn Ứng dụng / Shortcut / File (.exe, .lnk, ...)", Style = itemStyle };
        addFileItem.Click += (_, _) => BrowseAndAddFiles();

        var addFolderItem = new MenuItem { Header = "📁 Chọn Thư mục (Folder)", Style = itemStyle };
        addFolderItem.Click += (_, _) => BrowseAndAddFolder();

        menu.Items.Add(addFileItem);
        menu.Items.Add(addFolderItem);
        menu.IsOpen = true;
    }

    private void BrowseAndAddFiles()
    {
        _isModalDialogOpen = true;
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = "Thêm ứng dụng, shortcut hoặc file vào Liquid Dock",
                Filter = "Applications & Shortcuts (*.exe;*.lnk;*.url;*.bat;*.cmd)|*.exe;*.lnk;*.url;*.bat;*.cmd|All Files (*.*)|*.*",
                Multiselect = true,
                DereferenceLinks = false // Preserve .lnk shortcut path & arguments/icon!
            };

            if (dlg.ShowDialog(this) == true)
            {
                AddPathsToDock(dlg.FileNames);
            }
        }
        finally
        {
            _isModalDialogOpen = false;
            Activate();
        }
    }

    private void BrowseAndAddFolder()
    {
        _isModalDialogOpen = true;
        try
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Chọn thư mục để thêm vào Liquid Dock",
                Multiselect = true
            };

            if (dlg.ShowDialog(this) == true)
            {
                AddPathsToDock(dlg.FolderNames);
            }
        }
        finally
        {
            _isModalDialogOpen = false;
            Activate();
        }
    }

    public void AddPathsToDock(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            if (!File.Exists(rawPath) && !Directory.Exists(rawPath)) continue;

            // Avoid exact duplicate paths
            if (_state.DockApps.Any(a => string.Equals(a.TargetPath, rawPath, StringComparison.OrdinalIgnoreCase)))
                continue;

            int pinnedCount = _state.DockApps.Count(a => a.IsPinned);
            bool autoPin = pinnedCount < DockWindow.MaxPinnedApps;

            _state.DockApps.Add(new DockAppItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = AppIconService.CleanDisplayName(rawPath),
                TargetPath = rawPath,
                IsPinned = autoPin,
                PinOrder = autoPin ? pinnedCount : 999
            });
            changed = true;
        }

        if (changed)
            SaveAndNotify();
    }

    private void SaveAndNotify()
    {
        RefreshDrawerUI();
        _onDockStateChanged();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshDrawerUI();

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void LayoutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<DockLayoutMode>(tag, out var mode))
        {
            _state.DockLayout = mode;
            SaveAndNotify();
        }
    }

    private void HighlightSelectedLayoutChip()
    {
        Button[] btns = [Layout4x2Btn, Layout2x4Btn, LayoutHorzBtn, LayoutVertBtn];
        foreach (var b in btns)
        {
            bool active = b.Tag is string t && t == _state.DockLayout.ToString();
            b.Foreground = active
                ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC))
                : Brushes.White;
            b.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void ClickModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.DockDoubleClickToLaunch = !_state.DockDoubleClickToLaunch;
        SaveAndNotify();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => CloseDrawerSmoothly();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (InlineEditorPanel.Visibility == Visibility.Visible)
            {
                InlineEditorPanel.Visibility = Visibility.Collapsed;
                _editingItem = null;
                e.Handled = true;
                return;
            }
            CloseDrawerSmoothly();
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_isModalDialogOpen) return;
        CloseDrawerSmoothly();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            AddPathsToDock(files);
        }
    }
}
