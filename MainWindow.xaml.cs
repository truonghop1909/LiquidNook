using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfPen = System.Windows.Media.Pen;

namespace LiquidNook;

public partial class MainWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onGlobalSettingsChanged;
    private readonly Action _onOpenHub;
    private readonly Action _onExitApp;

    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;
    private bool _isSyncingContent;

    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly TranslateTransform _ruledLinesTransform = new();
    private NoteInputMode _lastVietnameseMode = NoteInputMode.Telex;

    private const uint MSGFLT_ALLOW = 1;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

    public MainWindow(WidgetState state, Action onGlobalSettingsChanged, Action onOpenHub, Action onExitApp)
    {
        InitializeComponent();

        _state = state;
        _onGlobalSettingsChanged = onGlobalSettingsChanged;
        _onOpenHub = onOpenHub;
        _onExitApp = onExitApp;

        if (_state.NoteInputMode != NoteInputMode.Off)
            _lastVietnameseMode = _state.NoteInputMode;

        VietnameseInputEngine.Attach(NoteTextBox, () => _state.NoteInputMode);
        VietnameseInputEngine.Attach(TitleTextBox, () => _state.NoteInputMode);

        _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            SaveNoteState(showBadge: true);
        };

        ApplyLoadedState();

        SourceInitialized += MainWindow_SourceInitialized;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        LocationChanged += (_, _) => ScheduleSave();
        SizeChanged += (_, _) => ScheduleSave();
        Deactivated += MainWindow_Deactivated;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        // Allow external IMEs (UniKey / EVKey / Windows IME) message-based input across UIPI when uiAccess="true"
        AllowUipiInputMessages(_hwnd);

        RefreshAppearance();
        _isInitializing = false;
    }

    private static void AllowUipiInputMessages(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ReadOnlySpan<uint> msgs =
        [
            0x0100, // WM_KEYDOWN
            0x0101, // WM_KEYUP
            0x0102, // WM_CHAR
            0x0109, // WM_UNICHAR
            0x010D, // WM_IME_STARTCOMPOSITION
            0x010E, // WM_IME_ENDCOMPOSITION
            0x010F, // WM_IME_COMPOSITION
            0x0286, // WM_IME_CHAR
            0x0302  // WM_PASTE
        ];
        foreach (uint m in msgs)
        {
            try { ChangeWindowMessageFilterEx(hwnd, m, MSGFLT_ALLOW, IntPtr.Zero); }
            catch { /* Ignore on older/restricted systems */ }
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Alt+Z toggles built-in Vietnamese input (just like UniKey/EVKey)
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.System && e.SystemKey == Key.Z)
        {
            if (_state.NoteInputMode == NoteInputMode.Off)
                SetNoteInputMode(_lastVietnameseMode);
            else
                SetNoteInputMode(NoteInputMode.Off);

            e.Handled = true;
        }
    }

    private void InputModeButton_Click(object sender, RoutedEventArgs e)
    {
        var next = _state.NoteInputMode switch
        {
            NoteInputMode.Telex => NoteInputMode.Vni,
            NoteInputMode.Vni => NoteInputMode.Off,
            _ => NoteInputMode.Telex
        };
        SetNoteInputMode(next);
    }

    private void SetNoteInputMode(NoteInputMode mode)
    {
        _state.NoteInputMode = mode;
        if (mode != NoteInputMode.Off)
            _lastVietnameseMode = mode;

        UpdateInputModeBadge();
        StorageService.Save(_state);

        string badgeText = mode switch
        {
            NoteInputMode.Telex => "Bộ gõ: Telex (VN)",
            NoteInputMode.Vni => "Bộ gõ: VNI (VN)",
            _ => "Bộ gõ: Tắt (EN)"
        };
        FlashStatusBadge(badgeText);
    }

    private void UpdateInputModeBadge()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);
        switch (_state.NoteInputMode)
        {
            case NoteInputMode.Telex:
                InputModeLabel.Text = "VN";
                InputModeLabel.Foreground = new SolidColorBrush(WpfColor.FromRgb(0xE0, 0xF2, 0xFE));
                InputModeButton.Background = new SolidColorBrush(WpfColor.FromArgb(0x36, 0x38, 0xBD, 0xF8));
                InputModeButton.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x95, 0x7D, 0xD3, 0xFC));
                break;
            case NoteInputMode.Vni:
                InputModeLabel.Text = "VNI";
                InputModeLabel.Foreground = new SolidColorBrush(WpfColor.FromRgb(0xF3, 0xE8, 0xFF));
                InputModeButton.Background = new SolidColorBrush(WpfColor.FromArgb(0x36, 0xC0, 0x84, 0xFC));
                InputModeButton.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x95, 0xD8, 0xB4, 0xFE));
                break;
            default:
                InputModeLabel.Text = "EN";
                InputModeLabel.Foreground = new SolidColorBrush(p.SubTextColor);
                InputModeButton.Background = new SolidColorBrush(WpfColor.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
                InputModeButton.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x44, 0xFF, 0xFF, 0xFF));
                break;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_WINDOWPOSCHANGING && _state.PinMode == PinMode.Desktop)
        {
            NativeInterop.EnforceDesktopBottomInWindowPosChanging(lParam);
        }
        return IntPtr.Zero;
    }

    public void ApplyBounds()
    {
        _isApplyingBounds = true;
        try
        {
            var topology = DisplayProfileService.DetectTopology();
            var b = _state.NoteBounds;
            DisplayProfileService.ClampBounds(b, topology, MinWidth, MinHeight, shadowPad: 10.0, edgeMargin: DisplayProfileService.SafeEdgeMargin);
            Width = b.Width;
            Height = b.Height;
            Left = b.Left;
            Top = b.Top;
        }
        finally
        {
            _isApplyingBounds = false;
        }

        if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
            NativeInterop.SendToDesktopBottom(_hwnd);
    }

    private void ApplyLoadedState()
    {
        TitleDisplayBlock.Text = _state.Title;
        TitleTextBox.Text = _state.Title;
        ApplyBounds();

        _isSyncingContent = true;
        NoteTextBox.Text = StripChecklistPrefixes(_state.Content);
        BuildChecklistFromContent(_state.Content);
        _isSyncingContent = false;

        ApplyFontSize(_state.FontSize);
        UpdateModeVisibility();
        UpdateInputModeBadge();
    }

    private void BuildChecklistFromContent(string rawContent)
    {
        ChecklistContainer.Children.Clear();
        string[] lines = (rawContent ?? string.Empty).Replace("\r\n", "\n").Split('\n');

        bool addedAny = false;
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line) && lines.Length == 1) continue;

            bool isChecked = false;
            string text = line;

            if (line.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
            {
                isChecked = true;
                text = line[6..];
            }
            else if (line.StartsWith("- [ ] ", StringComparison.Ordinal))
            {
                isChecked = false;
                text = line[6..];
            }
            else if (line.StartsWith("• "))
            {
                text = line[2..];
            }

            ChecklistContainer.Children.Add(CreateChecklistRow(isChecked, text));
            addedAny = true;
        }

        if (!addedAny)
        {
            ChecklistContainer.Children.Add(CreateChecklistRow(false, string.Empty));
        }
    }

    private Grid CreateChecklistRow(bool isChecked, string text)
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cb = new CheckBox
        {
            Style = (Style)FindResource("GlassCheckItemBox"),
            IsChecked = isChecked
        };

        var tb = new TextBox
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = _state.FontSize,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            CaretBrush = new SolidColorBrush(p.TitleColor),
            SelectionBrush = new SolidColorBrush(WpfColor.FromArgb(0x55, 0x38, 0xBD, 0xF8)),
            Padding = new Thickness(0, 1, 2, 1)
        };
        InputMethod.SetIsInputMethodEnabled(tb, true);
        VietnameseInputEngine.Attach(tb, () => _state.NoteInputMode);

        void SyncRowVisual()
        {
            var pal = GlassThemeHelper.GetPalette(_state.Theme);
            bool done = cb.IsChecked == true;
            tb.Foreground = new SolidColorBrush(done ? pal.SubTextColor : pal.TextColor);
            tb.TextDecorations = done ? TextDecorations.Strikethrough : null;
            tb.Opacity = done ? 0.68 : 1.0;
        }

        SyncRowVisual();

        cb.Click += (_, _) =>
        {
            SyncRowVisual();
            ScheduleSave();
        };

        tb.TextChanged += (_, _) =>
        {
            if (!_isSyncingContent) ScheduleSave();
        };

        tb.PreviewKeyDown += (_, e) =>
        {
            int idx = ChecklistContainer.Children.IndexOf(row);
            if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                var nextRow = CreateChecklistRow(false, string.Empty);
                ChecklistContainer.Children.Insert(idx + 1, nextRow);
                FocusRowTextBox(nextRow, caretAtEnd: false);
                ScheduleSave();
                e.Handled = true;
            }
            else if (e.Key == Key.Back && string.IsNullOrEmpty(tb.Text) && ChecklistContainer.Children.Count > 1)
            {
                ChecklistContainer.Children.RemoveAt(idx);
                int targetIdx = Math.Max(0, idx - 1);
                if (ChecklistContainer.Children[targetIdx] is Grid prevRow)
                    FocusRowTextBox(prevRow, caretAtEnd: true);
                ScheduleSave();
                e.Handled = true;
            }
        };

        Grid.SetColumn(cb, 0);
        Grid.SetColumn(tb, 1);
        row.Children.Add(cb);
        row.Children.Add(tb);
        return row;
    }

    private static void FocusRowTextBox(Grid row, bool caretAtEnd)
    {
        if (row.Children.Count > 1 && row.Children[1] is TextBox tb)
        {
            tb.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                tb.Focus();
                tb.CaretIndex = caretAtEnd ? tb.Text.Length : 0;
            });
        }
    }

    private void AddChecklistItemBtn_Click(object sender, RoutedEventArgs e)
    {
        var newRow = CreateChecklistRow(false, string.Empty);
        ChecklistContainer.Children.Add(newRow);
        FocusRowTextBox(newRow, caretAtEnd: false);
        ScheduleSave();
    }

    private string SerializeChecklist()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < ChecklistContainer.Children.Count; i++)
        {
            if (ChecklistContainer.Children[i] is Grid row &&
                row.Children[0] is CheckBox cb &&
                row.Children[1] is TextBox tb)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(cb.IsChecked == true ? "- [x] " : "- [ ] ");
                sb.Append(tb.Text.Replace("\r", "").Replace("\n", " "));
            }
        }
        return sb.ToString();
    }

    private static string StripChecklistPrefixes(string content)
    {
        var lines = (content ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase) ||
                lines[i].StartsWith("- [ ] ", StringComparison.Ordinal))
            {
                lines[i] = lines[i][6..];
            }
        }
        return string.Join("\n", lines);
    }

    private void UpdateModeVisibility()
    {
        ChecklistScroll.Visibility = _state.ChecklistMode ? Visibility.Visible : Visibility.Collapsed;
        FreeformGrid.Visibility = _state.ChecklistMode ? Visibility.Collapsed : Visibility.Visible;
        RuledLinesLayer.Visibility = (!_state.ChecklistMode && _state.ShowRuledLines) ? Visibility.Visible : Visibility.Collapsed;
    }

    public void RefreshAppearance()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);

        switch (_state.Theme)
        {
            case GlassTheme.MidnightGlass:
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x9C, 0x16, 0x20, 0x33);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x8E, 0x0B, 0x11, 0x20);
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x9A, 0x17, 0x25, 0x54);
                break;
            case GlassTheme.LiquidClear:
                GlassBodyBrush.GradientStops[0].Color = WpfColor.FromArgb(0x36, 0xFF, 0xFF, 0xFF);
                GlassBodyBrush.GradientStops[1].Color = WpfColor.FromArgb(0x22, 0x0F, 0x17, 0x2A);
                GlassBodyBrush.GradientStops[2].Color = WpfColor.FromArgb(0x32, 0x7D, 0xD3, 0xFC);
                break;
            default:
                GlassBodyBrush.GradientStops[0].Color = p.BodyStart;
                GlassBodyBrush.GradientStops[1].Color = p.BodyMid;
                GlassBodyBrush.GradientStops[2].Color = p.BodyEnd;
                break;
        }

        OuterRimBrush.GradientStops[0].Color = p.RimStart;
        OuterRimBrush.GradientStops[3].Color = p.RimEnd;
        InnerRimBrush.GradientStops[0].Color = p.InnerRimTop;
        InnerRimBrush.GradientStops[2].Color = p.InnerRimBottom;
        SheenBrush.GradientStops[0].Color = p.SheenTop;
        SheenBrush.GradientStops[1].Color = p.SheenMid;
        CausticBrush.GradientStops[1].Color = p.CausticBottom;

        var titleBrush = new SolidColorBrush(p.TitleColor);
        var subBrush = new SolidColorBrush(p.SubTextColor);
        TitleDisplayBlock.Foreground = titleBrush;
        TitleTextBox.Foreground = titleBrush;
        TitleTextBox.CaretBrush = titleBrush;
        HeaderDivider.Background = new SolidColorBrush(p.DividerColor);
        NoteTextBox.Foreground = new SolidColorBrush(p.TextColor);
        NoteTextBox.CaretBrush = titleBrush;
        SaveStatusText.Foreground = subBrush;

        InnerNotepadCard.Background = new SolidColorBrush(p.PillBg);
        InnerNotepadCard.BorderBrush = new SolidColorBrush(p.PillBorder);

        // Update checklist rows colors & font size
        foreach (var child in ChecklistContainer.Children)
        {
            if (child is Grid row && row.Children[0] is CheckBox cb && row.Children[1] is TextBox tb)
            {
                bool done = cb.IsChecked == true;
                tb.FontSize = _state.FontSize;
                tb.Foreground = new SolidColorBrush(done ? p.SubTextColor : p.TextColor);
                tb.CaretBrush = titleBrush;
            }
        }

        MenuIconPath.Stroke = titleBrush;
        PinIconPath.Stroke = _state.AllowMove ? subBrush : new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
        PinIconPath.Fill = _state.AllowMove ? Brushes.Transparent : new SolidColorBrush(WpfColor.FromArgb(0x55, 0x38, 0xBD, 0xF8));
        PinRotate.Angle = _state.AllowMove ? 38 : 0;
        UpdateInputModeBadge();

        TopDragStrip.Cursor = _state.AllowMove ? Cursors.SizeAll : Cursors.Arrow;
        HeaderBar.Cursor = _state.AllowMove ? Cursors.SizeAll : Cursors.Arrow;
        ResizeThumb.Visibility = _state.AllowMove ? Visibility.Visible : Visibility.Collapsed;

        RebuildRuledLinesBrush(TextBlock.GetLineHeight(NoteTextBox));

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero)
        {
            NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
            if (_state.PinMode == PinMode.Desktop)
                NativeInterop.SendToDesktopBottom(_hwnd);
        }
    }

    private void ApplyFontSize(double size)
    {
        _state.FontSize = Math.Clamp(size, 11.5, 24.0);
        double lineHeight = Math.Round(_state.FontSize * 1.78);
        NoteTextBox.FontSize = _state.FontSize;
        TextBlock.SetLineHeight(NoteTextBox, lineHeight);
        RebuildRuledLinesBrush(lineHeight);

        foreach (var child in ChecklistContainer.Children)
        {
            if (child is Grid row && row.Children.Count > 1 && row.Children[1] is TextBox tb)
                tb.FontSize = _state.FontSize;
        }
    }

    private void RebuildRuledLinesBrush(double lineHeight)
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);
        var pen = new WpfPen(new SolidColorBrush(p.RuledLineColor), 0.75);
        pen.Freeze();

        var drawing = new GeometryDrawing
        {
            Geometry = new LineGeometry(new WpfPoint(0, lineHeight - 0.5), new WpfPoint(100, lineHeight - 0.5)),
            Pen = pen
        };
        drawing.Freeze();

        RuledLinesLayer.Background = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 100, lineHeight),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 100, lineHeight),
            ViewboxUnits = BrushMappingMode.Absolute,
            Transform = _ruledLinesTransform
        };
    }

    private void DragSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            BeginTitleEdit();
            e.Handled = true;
            return;
        }

        if (!_state.AllowMove) return;
        if (e.OriginalSource is TextBox) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void BeginTitleEdit()
    {
        TitleTextBox.Text = TitleDisplayBlock.Text;
        TitleDisplayBlock.Visibility = Visibility.Collapsed;
        TitleTextBox.Visibility = Visibility.Visible;
        TitleTextBox.Focus();
        TitleTextBox.SelectAll();
    }

    private void CommitTitleEdit()
    {
        if (TitleTextBox.Visibility != Visibility.Visible) return;
        string cleaned = string.IsNullOrWhiteSpace(TitleTextBox.Text) ? "Notebook" : TitleTextBox.Text.Trim();
        TitleDisplayBlock.Text = cleaned;
        TitleTextBox.Text = cleaned;
        TitleTextBox.Visibility = Visibility.Collapsed;
        TitleDisplayBlock.Visibility = Visibility.Visible;
        ScheduleSave();
    }

    private void TitleTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            CommitTitleEdit();
            e.Handled = true;
        }
    }

    private void TitleTextBox_LostFocus(object sender, RoutedEventArgs e) => CommitTitleEdit();

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        HeaderButtons.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
        if (_state.AllowMove) ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(140)));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        HeaderButtons.BeginAnimation(OpacityProperty, new DoubleAnimation(0.72, TimeSpan.FromMilliseconds(200)));
        ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)));
    }

    private void MoveLockButton_Click(object sender, RoutedEventArgs e)
    {
        _state.AllowMove = !_state.AllowMove;
        _onGlobalSettingsChanged();
    }

    private void ResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_state.AllowMove) return;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, 1200);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, 950);
    }

    private void NoteTextBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _ruledLinesTransform.Y = -e.VerticalOffset;
    }

    private void NoteTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isSyncingContent) ScheduleSave();
    }

    private void ScheduleSave()
    {
        if (_isInitializing || _isApplyingBounds) return;
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    public void ForceSaveNow()
    {
        _saveDebounceTimer.Stop();
        CommitTitleEdit();
        SaveNoteState(showBadge: false);
    }

    private void SaveNoteState(bool showBadge)
    {
        _state.Title = TitleDisplayBlock.Text;
        _state.Content = _state.ChecklistMode ? SerializeChecklist() : NoteTextBox.Text;
        _state.NoteBounds.Left = Left;
        _state.NoteBounds.Top = Top;
        _state.NoteBounds.Width = Width;
        _state.NoteBounds.Height = Height;

        StorageService.Save(_state);
        if (showBadge) FlashSavedBadge();
    }

    private void FlashSavedBadge() => FlashStatusBadge("Đã lưu");

    private void FlashStatusBadge(string message)
    {
        SaveStatusText.Text = message;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(950))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1450))));
        SaveStatusText.BeginAnimation(OpacityProperty, anim);
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildGlassMenu();
        menu.PlacementTarget = MenuButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.HorizontalOffset = -185;
        menu.VerticalOffset = 6;
        menu.IsOpen = true;
    }

    private ContextMenu BuildGlassMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("GlassContextMenu")
        };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action onClick, bool isChecked = false, string? gesture = null)
        {
            var mi = new MenuItem
            {
                Header = header,
                Style = itemStyle,
                IsChecked = isChecked,
                InputGestureText = gesture ?? string.Empty
            };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        menu.Items.Add(MakeItem("🎛️ Bảng quản lý Widget (Hub)", _onOpenHub));
        menu.Items.Add(MakeItem("↺ Đặt lại bố cục mặc định", () => App.Instance?.RequestResetLayout()));
        menu.Items.Add(MakeItem("Chế độ Danh sách (Checklist)", () =>
        {
            _isSyncingContent = true;
            if (_state.ChecklistMode)
            {
                string serialized = SerializeChecklist();
                _state.Content = serialized;
                NoteTextBox.Text = StripChecklistPrefixes(serialized);
                _state.ChecklistMode = false;
            }
            else
            {
                _state.Content = NoteTextBox.Text;
                BuildChecklistFromContent(_state.Content);
                _state.ChecklistMode = true;
            }
            _isSyncingContent = false;
            UpdateModeVisibility();
            SaveNoteState(true);
        }, _state.ChecklistMode));

        menu.Items.Add(MakeItem("Đổi tiêu đề Notebook", BeginTitleEdit));
        menu.Items.Add(MakeItem("Cho phép di chuyển & chỉnh cỡ", () => { _state.AllowMove = !_state.AllowMove; _onGlobalSettingsChanged(); }, _state.AllowMove));

        menu.Items.Add(new Separator { Style = sepStyle });

        menu.Items.Add(MakeItem("Bộ gõ tiếng Việt: Telex (VN)", () => SetNoteInputMode(NoteInputMode.Telex), _state.NoteInputMode == NoteInputMode.Telex, "Alt+Z"));
        menu.Items.Add(MakeItem("Bộ gõ tiếng Việt: VNI", () => SetNoteInputMode(NoteInputMode.Vni), _state.NoteInputMode == NoteInputMode.Vni));
        menu.Items.Add(MakeItem("Tắt bộ gõ tích hợp (EN / IME ngoài)", () => SetNoteInputMode(NoteInputMode.Off), _state.NoteInputMode == NoteInputMode.Off));

        menu.Items.Add(new Separator { Style = sepStyle });

        menu.Items.Add(MakeItem("Liquid Glass (Khúc xạ 3D)", () => { _state.Theme = GlassTheme.LiquidClear; _onGlobalSettingsChanged(); }, _state.Theme == GlassTheme.LiquidClear));
        menu.Items.Add(MakeItem("Kính mờ sáng (Clear Frost)", () => { _state.Theme = GlassTheme.ClearFrost; _onGlobalSettingsChanged(); }, _state.Theme == GlassTheme.ClearFrost));
        menu.Items.Add(MakeItem("Kính tối (Midnight Glass)", () => { _state.Theme = GlassTheme.MidnightGlass; _onGlobalSettingsChanged(); }, _state.Theme == GlassTheme.MidnightGlass));
        menu.Items.Add(MakeItem("Giấy kem kính (Warm Champagne)", () => { _state.Theme = GlassTheme.WarmChampagne; _onGlobalSettingsChanged(); }, _state.Theme == GlassTheme.WarmChampagne));
        menu.Items.Add(MakeItem("Kính đại dương (Ocean Mist)", () => { _state.Theme = GlassTheme.OceanMist; _onGlobalSettingsChanged(); }, _state.Theme == GlassTheme.OceanMist));

        menu.Items.Add(new Separator { Style = sepStyle });

        menu.Items.Add(MakeItem("Tăng cỡ chữ", () => { ApplyFontSize(_state.FontSize + 1.0); SaveNoteState(true); }, gesture: "A+"));
        menu.Items.Add(MakeItem("Giảm cỡ chữ", () => { ApplyFontSize(_state.FontSize - 1.0); SaveNoteState(true); }, gesture: "A-"));
        menu.Items.Add(MakeItem("Ẩn Notebook", () => { ForceSaveNow(); _state.ShowNoteWidget = false; _onGlobalSettingsChanged(); }));
        menu.Items.Add(MakeItem("Thoát toàn bộ Liquid Nook", _onExitApp));

        return menu;
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        ForceSaveNow();
        if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
            NativeInterop.SendToDesktopBottom(_hwnd);
    }
}
