using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WpfColor = System.Windows.Media.Color;

namespace LiquidNook;

public partial class CalendarWindow : Window
{
    private readonly WidgetState _state;
    private readonly Action _onStateChanged;
    private readonly Action _onOpenHub;

    private readonly DispatcherTimer _autoSyncTimer;
    private readonly DispatcherTimer _minuteTickTimer;
    private readonly DispatcherTimer _resumeSyncDelayTimer;

    private IntPtr _hwnd;
    private bool _isInitializing = true;
    private bool _isApplyingBounds;
    private bool _isSyncingNow;
    private bool _isNetworkHooked;

    private CalendarCacheData _cache;
    private DateTime _displayedMonth;
    private DateTime? _selectedFilterDate;
    private double _compactSavedHeight = 330;
    private double _expandedSavedHeight = 520;

    // Inline Event Editor state
    private CalendarEventItem? _editingEvent;
    private string _editorSelectedColorId = string.Empty;

    // Transient status banner (prevents RenderHeaderAndEvents from immediately wiping save/error messages!)
    private string? _transientStatusMsg;
    private DateTime _transientStatusUntil = DateTime.MinValue;

    private void ShowTransientHeaderStatus(string message, int seconds = 5)
    {
        _transientStatusMsg = message;
        _transientStatusUntil = DateTime.Now.AddSeconds(seconds);
        HeaderSubText.Text = message;
    }

    public CalendarWindow(WidgetState state, Action onStateChanged, Action onOpenHub)
    {
        InitializeComponent();
        _state = state;
        _onStateChanged = onStateChanged;
        _onOpenHub = onOpenHub;

        _displayedMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _cache = GoogleCalendarService.LoadCache();

        ApplyBounds();
        UpdateExpandedVisualState(adjustWindowHeight: false);
        RenderHeaderAndEvents();

        // Periodic background incremental sync (2–15 minutes, default 3 min)
        _autoSyncTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(Math.Clamp(_state.CalendarSyncIntervalMinutes, 2, 30))
        };
        _autoSyncTimer.Tick += async (_, _) => await SyncCalendarNowAsync(isManual: false);

        // Short delay after Sleep resume or network reconnect so Wi-Fi/DNS stabilizes
        _resumeSyncDelayTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _resumeSyncDelayTimer.Tick += async (_, _) =>
        {
            _resumeSyncDelayTimer.Stop();
            await SyncCalendarNowAsync(isManual: false);
        };

        // Lightweight 1-minute UI refresh to keep "Ongoing / Past / Today" glow accurate across midnight & meetings
        _minuteTickTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        _minuteTickTimer.Tick += (_, _) => RenderHeaderAndEvents();

        SourceInitialized += CalendarWindow_SourceInitialized;
        Closed += (_, _) => StopTimers();
        LocationChanged += (_, _) => SaveBounds();
        SizeChanged += (_, _) =>
        {
            if (!_isInitializing)
            {
                if (_state.CalendarIsExpanded) _expandedSavedHeight = Height;
                else _compactSavedHeight = Height;
                SaveBounds();
            }
        };
        Deactivated += (_, _) =>
        {
            if (_state.PinMode == PinMode.Desktop && _hwnd != IntPtr.Zero)
                NativeInterop.SendToDesktopBottom(_hwnd);
        };
    }

    private async void CalendarWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        NativeInterop.HideFromAltTab(_hwnd);
        NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);

        RefreshAppearance();
        _autoSyncTimer.Start();
        _minuteTickTimer.Start();
        HookSystemConnectivityEvents(true);
        _isInitializing = false;

        if (GoogleCalendarService.HasValidConfiguration(_state))
        {
            await SyncCalendarNowAsync(isManual: false);
        }
    }

    private void HookSystemConnectivityEvents(bool subscribe)
    {
        if (subscribe && !_isNetworkHooked)
        {
            _isNetworkHooked = true;
            SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged += NetworkChange_NetworkAvailabilityChanged;
        }
        else if (!subscribe && _isNetworkHooked)
        {
            _isNetworkHooked = false;
            SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged -= NetworkChange_NetworkAvailabilityChanged;
        }
    }

    private void SystemEvents_PowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _resumeSyncDelayTimer.Stop();
                _resumeSyncDelayTimer.Start();
            });
        }
    }

    private void NetworkChange_NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (e.IsAvailable)
            {
                _resumeSyncDelayTimer.Stop();
                _resumeSyncDelayTimer.Start();
            }
            else
            {
                RenderHeaderAndEvents();
            }
        });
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
            var b = _state.CalendarBounds;
            DisplayProfileService.ClampBounds(b, topology, MinWidth, MinHeight, shadowPad: 10.0, edgeMargin: DisplayProfileService.SafeEdgeMargin);
            Width = b.Width;
            Height = b.Height;
            Left = b.Left;
            Top = b.Top;

            if (_state.CalendarIsExpanded) _expandedSavedHeight = Height;
            else _compactSavedHeight = Height;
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
        _state.CalendarBounds.Left = Left;
        _state.CalendarBounds.Top = Top;
        _state.CalendarBounds.Width = Width;
        _state.CalendarBounds.Height = Height;
        StorageService.Save(_state);
    }

    public void RefreshAppearance()
    {
        var p = GlassThemeHelper.GetPalette(_state.Theme);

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

        var titleBrush = new SolidColorBrush(p.TitleColor);
        var subBrush = new SolidColorBrush(p.SubTextColor);

        HeaderDateText.Foreground = titleBrush;
        HeaderSubText.Foreground = subBrush;
        ExpandIconText.Foreground = titleBrush;
        RefreshIconText.Foreground = titleBrush;

        PinIconPath.Stroke = _state.AllowMove
            ? titleBrush
            : new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
        PinIconPath.Fill = _state.AllowMove
            ? Brushes.Transparent
            : new SolidColorBrush(WpfColor.FromArgb(0x66, 0x38, 0xBD, 0xF8));
        PinRotate.Angle = _state.AllowMove ? 38 : 0;

        DragGripArea.Cursor = _state.AllowMove ? Cursors.SizeAll : Cursors.Arrow;
        MiniMonthCard.Background = new SolidColorBrush(p.PillBg);
        MiniMonthCard.BorderBrush = new SolidColorBrush(p.PillBorder);
        ResizeThumb.Visibility = _state.AllowMove ? Visibility.Visible : Visibility.Collapsed;

        RenderHeaderAndEvents();

        Topmost = _state.PinMode == PinMode.AlwaysOnTop;
        if (_hwnd != IntPtr.Zero)
        {
            NativeInterop.SetBlurEffect(_hwnd, NativeInterop.AccentState.ACCENT_DISABLED, 0);
            if (_state.PinMode == PinMode.Desktop)
                NativeInterop.SendToDesktopBottom(_hwnd);
        }
    }

    private List<CalendarEventItem> GetActiveEventsList(out bool isShowingSamples)
    {
        bool configured = GoogleCalendarService.HasValidConfiguration(_state);
        if (configured || _cache.Events.Count > 0)
        {
            isShowingSamples = false;
            return _cache.Events;
        }

        isShowingSamples = true;
        return GoogleCalendarService.GetSamplePreviewEvents();
    }

    public void RenderHeaderAndEvents()
    {
        var now = DateTime.Now;
        var vi = CultureInfo.GetCultureInfo("vi-VN");
        string dayName = vi.DateTimeFormat.GetDayName(now.DayOfWeek);
        if (dayName.Length > 0) dayName = char.ToUpper(dayName[0], vi) + dayName[1..];
        HeaderDateText.Text = $"{dayName}, {now.Day} Tháng {now.Month}";

        var allEvents = GetActiveEventsList(out bool isShowingSamples);
        ConnectPromptBanner.Visibility = (isShowingSamples && SettingsOverlay.Visibility != Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!_isSyncingNow)
        {
            int pendingCount = GoogleCalendarService.GetPendingOfflineOpCount();
            bool isOffline = _cache.LastSyncOffline || !NetworkInterface.GetIsNetworkAvailable();

            if (!string.IsNullOrWhiteSpace(_transientStatusMsg) && DateTime.Now < _transientStatusUntil)
            {
                HeaderSubText.Text = _transientStatusMsg;
            }
            else if (_selectedFilterDate.HasValue)
            {
                HeaderSubText.Text = $"Đang xem ngày {_selectedFilterDate.Value:dd/MM/yyyy}";
            }
            else if (isShowingSamples)
            {
                HeaderSubText.Text = "Chế độ xem trước • Hỗ trợ Đồng bộ 2 chiều OAuth";
            }
            else if (isOffline || pendingCount > 0)
            {
                HeaderSubText.Text = pendingCount > 0
                    ? $"Ngoại tuyến ({pendingCount} thay đổi chờ đồng bộ)"
                    : "Ngoại tuyến (đang chờ đồng bộ)";
            }
            else if (_cache.LastSyncedLocal > DateTime.MinValue)
            {
                int todayRemaining = allEvents.Count(e => e.StartLocal.Date == now.Date && e.EndLocal >= now);
                HeaderSubText.Text = todayRemaining > 0
                    ? $"Còn {todayRemaining} sự kiện hôm nay • Đã đồng bộ {_cache.LastSyncedLocal:HH:mm}"
                    : $"Đã đồng bộ {_cache.LastSyncedLocal:HH:mm}";
            }
            else
            {
                HeaderSubText.Text = "Chưa có dữ liệu đồng bộ";
            }
        }

        if (_state.CalendarIsExpanded)
        {
            RenderMiniMonthGrid(allEvents);
        }

        RenderEventsAgenda(allEvents, now);
    }

    private void RenderMiniMonthGrid(List<CalendarEventItem> allEvents)
    {
        // Update Month/Year button title inside MiniMonthCard
        if (MiniMonthCard.Child is StackPanel sp &&
            sp.Children[0] is Grid navGrid &&
            navGrid.Children[1] is Button monthBtn)
        {
            monthBtn.Content = $"Tháng {_displayedMonth.Month}, {_displayedMonth.Year}";
        }

        MonthDaysGrid.Children.Clear();

        // Group event colors across EVERY day covered by single-day & multi-day events
        var dotsByDate = new Dictionary<DateTime, List<string>>();
        foreach (var ev in allEvents)
        {
            DateTime firstDay = ev.StartLocal.Date;
            DateTime lastDay = ev.IsAllDay
                ? ev.EndLocal.Date.AddDays(-1)
                : ev.EndLocal.Date;
            if (lastDay < firstDay) lastDay = firstDay;

            // Clamp span to max 31 days per event for safety
            for (var d = firstDay; d <= lastDay && (d - firstDay).TotalDays < 31; d = d.AddDays(1))
            {
                if (!dotsByDate.TryGetValue(d, out var list))
                {
                    list = [];
                    dotsByDate[d] = list;
                }
                if (list.Count < 3 && !list.Contains(ev.ColorHex))
                    list.Add(ev.ColorHex);
            }
        }

        DateTime firstOfMonth = new(_displayedMonth.Year, _displayedMonth.Month, 1);
        int mondayOffset = ((int)firstOfMonth.DayOfWeek + 6) % 7; // Monday = 0 .. Sunday = 6
        DateTime gridStart = firstOfMonth.AddDays(-mondayOffset);

        var p = GlassThemeHelper.GetPalette(_state.Theme);

        for (int i = 0; i < 42; i++)
        {
            DateTime cellDate = gridStart.AddDays(i);
            bool inCurrentMonth = cellDate.Month == _displayedMonth.Month;
            bool isToday = cellDate.Date == DateTime.Today;
            bool isSelected = _selectedFilterDate.HasValue && _selectedFilterDate.Value.Date == cellDate.Date;

            var cellBorder = new Border
            {
                Height = 29,
                Margin = new Thickness(1.5),
                CornerRadius = new CornerRadius(8),
                Cursor = Cursors.Hand,
                Background = isSelected
                    ? new SolidColorBrush(WpfColor.FromArgb(0x55, 0x38, 0xBD, 0xF8))
                    : (isToday
                        ? new SolidColorBrush(WpfColor.FromArgb(0x28, 0x38, 0xBD, 0xF8))
                        : Brushes.Transparent),
                BorderBrush = isSelected
                    ? new SolidColorBrush(WpfColor.FromArgb(0xEE, 0xBA, 0xE6, 0xFD))
                    : (isToday
                        ? new SolidColorBrush(WpfColor.FromArgb(0x99, 0x38, 0xBD, 0xF8))
                        : Brushes.Transparent),
                BorderThickness = new Thickness(isSelected || isToday ? 1.0 : 0)
            };

            var cellStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var dayNum = new TextBlock
            {
                Text = cellDate.Day.ToString(CultureInfo.InvariantCulture),
                FontSize = 11.2,
                FontWeight = (isToday || isSelected) ? FontWeights.Bold : FontWeights.Normal,
                Foreground = new SolidColorBrush(isToday
                    ? WpfColor.FromRgb(0x7D, 0xD3, 0xFC)
                    : p.TitleColor),
                Opacity = inCurrentMonth ? 1.0 : 0.32,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            cellStack.Children.Add(dayNum);

            // Glowing event indicator dots under dates that have events
            var dotsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Height = 4.5,
                Margin = new Thickness(0, 1, 0, 0)
            };

            if (dotsByDate.TryGetValue(cellDate.Date, out var colors))
            {
                foreach (string hex in colors)
                {
                    dotsPanel.Children.Add(new Ellipse
                    {
                        Width = 4,
                        Height = 4,
                        Margin = new Thickness(0.8, 0, 0.8, 0),
                        Fill = ParseHexBrush(hex)
                    });
                }
            }
            cellStack.Children.Add(dotsPanel);

            cellBorder.Child = cellStack;

            cellBorder.MouseEnter += (_, _) =>
            {
                if (!isSelected && !isToday)
                    cellBorder.Background = new SolidColorBrush(WpfColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            };
            cellBorder.MouseLeave += (_, _) =>
            {
                if (!isSelected && !isToday)
                    cellBorder.Background = Brushes.Transparent;
            };

            DateTime captured = cellDate.Date;
            cellBorder.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                // Clicking already-selected date toggles filter off back to upcoming agenda
                _selectedFilterDate = (_selectedFilterDate == captured) ? null : captured;
                if (captured.Month != _displayedMonth.Month)
                    _displayedMonth = new DateTime(captured.Year, captured.Month, 1);
                RenderHeaderAndEvents();
            };

            MonthDaysGrid.Children.Add(cellBorder);
        }
    }

    private void RenderEventsAgenda(List<CalendarEventItem> allEvents, DateTime now)
    {
        EventsStackPanel.Children.Clear();
        var p = GlassThemeHelper.GetPalette(_state.Theme);

        // Optional Filter Pill when viewing a specific day clicked in Mini Month
        if (_selectedFilterDate.HasValue)
        {
            var filterHeader = new DockPanel { Margin = new Thickness(2, 0, 2, 7) };
            var filterTitle = new TextBlock
            {
                Text = FormatDayGroupLabel(_selectedFilterDate.Value, now.Date),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC)),
                VerticalAlignment = VerticalAlignment.Center
            };
            var clearFilterBtn = new Button
            {
                Style = (Style)FindResource("CalPillBtn"),
                Padding = new Thickness(8, 2, 8, 2),
                Content = "✕ Xem sắp tới",
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            clearFilterBtn.Click += (_, _) =>
            {
                _selectedFilterDate = null;
                RenderHeaderAndEvents();
            };
            filterHeader.Children.Add(filterTitle);
            filterHeader.Children.Add(clearFilterBtn);
            EventsStackPanel.Children.Add(filterHeader);

            var dayEvents = allEvents
                .Where(e => e.StartLocal.Date == _selectedFilterDate.Value.Date ||
                            (e.StartLocal.Date < _selectedFilterDate.Value.Date && e.EndLocal > _selectedFilterDate.Value.Date))
                .OrderBy(e => e.StartLocal)
                .ToList();

            if (dayEvents.Count == 0)
            {
                EventsStackPanel.Children.Add(CreateEmptyAgendaCard("Không có sự kiện nào trong ngày này.", p));
                return;
            }

            var highlightId = FindPrimaryHighlightEventId(dayEvents, now);
            foreach (var ev in dayEvents)
            {
                bool isPast = ev.EndLocal < now;
                EventsStackPanel.Children.Add(CreateEventRowCard(ev, isPast, ev.Id == highlightId, now, p));
            }
            return;
        }

        // DEFAULT COMPACT / UPCOMING MODE:
        // Include up to 1 most-recent ended event from Today (dimmed for context) + N upcoming/ongoing events (3-5)
        int maxUpcoming = Math.Clamp(_state.CalendarCompactMaxEvents, 3, 6);
        var endedToday = allEvents
            .Where(e => e.StartLocal.Date == now.Date && e.EndLocal < now)
            .OrderByDescending(e => e.StartLocal)
            .Take(1)
            .OrderBy(e => e.StartLocal)
            .ToList();

        var upcoming = allEvents
            .Where(e => e.EndLocal >= now)
            .OrderBy(e => e.StartLocal)
            .Take(maxUpcoming)
            .ToList();

        var combined = endedToday.Concat(upcoming).ToList();
        if (combined.Count == 0)
        {
            if (_isSyncingNow)
            {
                AddLoadingShimmerSkeletons(p);
                return;
            }
            EventsStackPanel.Children.Add(CreateEmptyAgendaCard("Không có sự kiện sắp tới nào.", p));
            return;
        }

        string? glowEventId = FindPrimaryHighlightEventId(upcoming, now);

        foreach (var group in combined.GroupBy(e => e.StartLocal.Date))
        {
            var groupLabel = new TextBlock
            {
                Text = FormatDayGroupLabel(group.Key, now.Date),
                FontSize = 10.2,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(group.Key == now.Date
                    ? WpfColor.FromRgb(0x7D, 0xD3, 0xFC)
                    : p.SubTextColor),
                Margin = new Thickness(4, EventsStackPanel.Children.Count == 0 ? 0 : 7, 0, 4)
            };
            EventsStackPanel.Children.Add(groupLabel);

            foreach (var ev in group)
            {
                bool isEnded = ev.EndLocal < now;
                bool isHighlighted = !isEnded && ev.Id == glowEventId;
                EventsStackPanel.Children.Add(CreateEventRowCard(ev, isEnded, isHighlighted, now, p));
            }
        }
    }

    private static string? FindPrimaryHighlightEventId(List<CalendarEventItem> activeOrUpcoming, DateTime now)
    {
        var ongoing = activeOrUpcoming.FirstOrDefault(e => e.StartLocal <= now && e.EndLocal >= now);
        if (ongoing is not null) return ongoing.Id;
        return activeOrUpcoming.FirstOrDefault(e => e.StartLocal > now)?.Id;
    }

    private UIElement CreateEventRowCard(
        CalendarEventItem ev,
        bool isEnded,
        bool isHighlighted,
        DateTime now,
        GlassPalette p)
    {
        bool isOngoing = !isEnded && ev.StartLocal <= now && ev.EndLocal >= now;
        var accentBrush = ParseHexBrush(ev.ColorHex);

        // Wrapper holds crisp vector ambient shadow + Liquid Glass event card
        var wrapper = new Grid
        {
            Margin = new Thickness(0, 0, 0, 5),
            Opacity = isEnded ? 0.46 : 1.0,
            Cursor = Cursors.Hand,
            ToolTip = new ToolTip
            {
                Style = (Style)FindResource("CalTooltip"),
                Content = BuildEventTooltipText(ev)
            }
        };

        var shadow = new Border
        {
            CornerRadius = new CornerRadius(13.5),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x2E, 0x02, 0x06, 0x17)),
            Margin = new Thickness(0, 2, 0, 0),
            IsHitTestVisible = false
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(isHighlighted ? 1.25 : 0.85),
            Background = isHighlighted
                ? new LinearGradientBrush(
                    WpfColor.FromArgb(0x36, 0x38, 0xBD, 0xF8),
                    WpfColor.FromArgb(0x22, 0xA8, 0x55, 0xF7),
                    25.0)
                : new SolidColorBrush(p.PillBg),
            BorderBrush = isHighlighted
                ? new LinearGradientBrush(
                    WpfColor.FromArgb(0xEE, 0x7D, 0xD3, 0xFC),
                    WpfColor.FromArgb(0x99, 0xC0, 0x84, 0xFC),
                    25.0)
                : new SolidColorBrush(p.PillBorder)
        };

        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Category Glowing Color Vertical Bar
        var colorBar = new Border
        {
            Width = 3.6,
            CornerRadius = new CornerRadius(1.8),
            Background = accentBrush,
            Margin = new Thickness(0, 1, 9, 1)
        };
        Grid.SetColumn(colorBar, 0);
        rowGrid.Children.Add(colorBar);

        var contentStack = new StackPanel();

        // Top line: Time range + Pending/Ongoing/Next micro-pill
        var timeDock = new DockPanel { Margin = new Thickness(0, 0, 0, 1.5) };
        string timeLabel = ev.IsAllDay
            ? "Cả ngày"
            : $"{ev.StartLocal:HH:mm} – {ev.EndLocal:HH:mm}";
        if (ev.IsPendingSync)
            timeLabel += " • ⏳ chờ đồng bộ";

        var timeText = new TextBlock
        {
            Text = timeLabel,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11.0,
            FontWeight = FontWeights.SemiBold,
            Foreground = ev.IsPendingSync
                ? new SolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24))
                : (isHighlighted
                    ? new SolidColorBrush(WpfColor.FromRgb(0xBA, 0xE6, 0xFD))
                    : new SolidColorBrush(p.SubTextColor)),
            VerticalAlignment = VerticalAlignment.Center
        };
        timeDock.Children.Add(timeText);

        if (isOngoing || isHighlighted)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(5.5, 1, 5.5, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = new SolidColorBrush(isOngoing
                    ? WpfColor.FromArgb(0x48, 0x34, 0xD3, 0x99)
                    : WpfColor.FromArgb(0x38, 0x38, 0xBD, 0xF8)),
                BorderBrush = new SolidColorBrush(isOngoing
                    ? WpfColor.FromArgb(0xAA, 0x6E, 0xE7, 0xB7)
                    : WpfColor.FromArgb(0x99, 0x7D, 0xD3, 0xFC)),
                BorderThickness = new Thickness(0.75),
                Child = new TextBlock
                {
                    Text = isOngoing ? "ĐANG DIỄN RA" : "SẮP TỚI",
                    FontSize = 8.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White
                }
            };
            timeDock.Children.Add(badge);
        }
        contentStack.Children.Add(timeDock);

        // Middle line: Event Title (auto ellipsis ...)
        var titleText = new TextBlock
        {
            Text = ev.Title,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 13.0,
            FontWeight = isHighlighted ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = new SolidColorBrush(p.TitleColor),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        contentStack.Children.Add(titleText);

        // Bottom line: Room / Location (if available)
        if (!string.IsNullOrWhiteSpace(ev.Location))
        {
            var locText = new TextBlock
            {
                Text = $"📍 {ev.Location}",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 10.8,
                Foreground = new SolidColorBrush(p.SubTextColor),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1.5, 0, 0)
            };
            contentStack.Children.Add(locText);
        }

        Grid.SetColumn(contentStack, 1);
        rowGrid.Children.Add(contentStack);
        card.Child = rowGrid;

        wrapper.Children.Add(shadow);
        wrapper.Children.Add(card);

        // Hover brighten & click to open htmlLink on Google Calendar
        wrapper.MouseEnter += (_, _) =>
        {
            card.BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        };
        wrapper.MouseLeave += (_, _) =>
        {
            card.BorderBrush = isHighlighted
                ? new LinearGradientBrush(
                    WpfColor.FromArgb(0xEE, 0x7D, 0xD3, 0xFC),
                    WpfColor.FromArgb(0x99, 0xC0, 0x84, 0xFC),
                    25.0)
                : new SolidColorBrush(p.PillBorder);
        };

        wrapper.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (ev.CanEdit && !ev.IsSample && _state.CalendarMode == CalendarSyncMode.GoogleOAuth)
            {
                OpenEventEditor(ev);
                return;
            }
            string url = !string.IsNullOrWhiteSpace(ev.HtmlLink)
                ? ev.HtmlLink
                : "https://calendar.google.com";
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { /* Ignore browser launch failures */ }
        };

        wrapper.MouseRightButtonUp += (_, e) =>
        {
            if (ev.IsSample) return;
            e.Handled = true;
            OpenEventContextMenu(ev);
        };

        return wrapper;
    }

    private void OpenEventContextMenu(CalendarEventItem ev)
    {
        var menu = new ContextMenu { Style = (Style)Application.Current.FindResource("GlassContextMenu") };
        var itemStyle = (Style)Application.Current.FindResource("GlassMenuItem");
        var sepStyle = (Style)Application.Current.FindResource("GlassSeparator");

        MenuItem MakeItem(string header, Action action)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle };
            mi.Click += (_, _) => action();
            return mi;
        }

        if (ev.CanEdit && _state.CalendarMode == CalendarSyncMode.GoogleOAuth)
        {
            menu.Items.Add(MakeItem("✏ Sửa sự kiện", () => OpenEventEditor(ev)));
            menu.Items.Add(MakeItem("🗑 Xóa sự kiện", async () => await DeleteEventWithOptimisticUiAsync(ev)));
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        menu.Items.Add(MakeItem("🌐 Mở trên Google Calendar", () =>
        {
            string url = !string.IsNullOrWhiteSpace(ev.HtmlLink) ? ev.HtmlLink : "https://calendar.google.com";
            try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
        }));
        menu.IsOpen = true;
    }

    private void AddLoadingShimmerSkeletons(GlassPalette p)
    {
        for (int i = 0; i < 3; i++)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(p.PillBg),
                BorderBrush = new SolidColorBrush(p.PillBorder),
                BorderThickness = new Thickness(0.85),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var stack = new StackPanel();
            stack.Children.Add(new Border
            {
                Height = 8,
                Width = 86,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(WpfColor.FromArgb(0x38, 0x7D, 0xD3, 0xFC)),
                Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(new Border
            {
                Height = 11,
                Width = i == 1 ? 150 : 190,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(WpfColor.FromArgb(0x32, 0xFF, 0xFF, 0xFF))
            });

            var pulse = new DoubleAnimation(0.35, 0.85, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds(i * 120)
            };
            card.BeginAnimation(OpacityProperty, pulse);
            card.Child = stack;
            EventsStackPanel.Children.Add(card);
        }
    }

    private static UIElement CreateEmptyAgendaCard(string message, GlassPalette p)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(p.PillBg),
            BorderBrush = new SolidColorBrush(p.PillBorder),
            BorderThickness = new Thickness(0.85),
            Padding = new Thickness(14, 18, 14, 18),
            Margin = new Thickness(0, 4, 0, 0),
            Child = new TextBlock
            {
                Text = message,
                FontSize = 12,
                Foreground = new SolidColorBrush(p.SubTextColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            }
        };
    }

    private static string BuildEventTooltipText(CalendarEventItem ev)
    {
        string time = ev.IsAllDay
            ? $"{ev.StartLocal:dd/MM/yyyy} (Cả ngày)"
            : $"{ev.StartLocal:dd/MM HH:mm} – {ev.EndLocal:HH:mm}";
        string loc = string.IsNullOrWhiteSpace(ev.Location) ? "" : $"\n📍 {ev.Location}";
        string cal = string.IsNullOrWhiteSpace(ev.CalendarName) ? "" : $"\n📅 {ev.CalendarName}";
        string hint = ev.CanEdit && !ev.IsSample
            ? "\n(Nhấp để sửa • Chuột phải để xóa / mở web)"
            : "\n(Nhấp để mở trên Google Calendar)";
        return $"{ev.Title}\n🕒 {time}{loc}{cal}{hint}";
    }

    private static string FormatDayGroupLabel(DateTime date, DateTime today)
    {
        if (date.Date == today) return "HÔM NAY";
        if (date.Date == today.AddDays(1)) return "NGÀY MAI";

        var vi = CultureInfo.GetCultureInfo("vi-VN");
        string dow = vi.DateTimeFormat.GetDayName(date.DayOfWeek).ToUpper(vi);
        return $"{dow}, {date:dd/MM}";
    }

    private static SolidColorBrush ParseHexBrush(string hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is WpfColor c)
            {
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
        }
        catch { /* Fallback */ }
        return new SolidColorBrush(WpfColor.FromRgb(0x38, 0xBD, 0xF8));
    }

    // =========================================================================
    // EXPAND / COLLAPSE MINI MONTH & SYNC HANDLERS
    // =========================================================================
    private void ToggleExpandedMode()
    {
        _state.CalendarIsExpanded = !_state.CalendarIsExpanded;
        if (!_state.CalendarIsExpanded)
            _selectedFilterDate = null;

        UpdateExpandedVisualState(adjustWindowHeight: true);
        RenderHeaderAndEvents();
        _onStateChanged();
    }

    private void UpdateExpandedVisualState(bool adjustWindowHeight)
    {
        MiniMonthCard.Visibility = _state.CalendarIsExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExpandIconText.Text = _state.CalendarIsExpanded ? "▴" : "▾";

        if (adjustWindowHeight)
        {
            var wa = SystemParameters.WorkArea;
            const double minEdgeOffset = 14.0; // 24px visual margin minus 10px shadow buffer
            double maxSafeH = Math.Max(MinHeight, wa.Bottom - Top - minEdgeOffset);

            double targetH = _state.CalendarIsExpanded
                ? Math.Min(Math.Max(505, _expandedSavedHeight), maxSafeH)
                : Math.Clamp(_compactSavedHeight, 260, 395);
            Height = targetH;
            SaveBounds();
        }
    }

    public async Task SyncCalendarNowAsync(bool isManual, bool forceFullSync = false)
    {
        if (_isSyncingNow) return;

        if (!GoogleCalendarService.HasValidConfiguration(_state))
        {
            if (isManual) OpenSettingsOverlay();
            return;
        }

        _isSyncingNow = true;
        HeaderSubText.Text = "Đang đồng bộ...";
        StartRefreshSpinAnimation();
        if (_cache.Events.Count == 0) RenderHeaderAndEvents();

        try
        {
            var (ok, _, msg, _) = await GoogleCalendarService.SyncEventsAsync(_state, forceFullSync: forceFullSync);
            _cache = GoogleCalendarService.LoadCache();
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsStatusText.Text = msg;
                RenderSubCalendarsChecklist();
            }
            if (!ok && isManual)
                ShowTransientHeaderStatus(msg, seconds: 7);
        }
        finally
        {
            _isSyncingNow = false;
            StopRefreshSpinAnimation();
            RenderHeaderAndEvents();
        }
    }

    // =========================================================================
    // INLINE EVENT EDITOR (TWO-WAY CREATE / EDIT / DELETE + OPTIMISTIC UI)
    // =========================================================================
    private void AddEventBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_state.CalendarMode != CalendarSyncMode.GoogleOAuth || !GoogleCalendarService.HasValidConfiguration(_state))
        {
            OpenSettingsOverlay();
            SettingsStatusText.Text = "Hãy kết nối Google OAuth 2.0 để thêm/sửa/xóa sự kiện 2 chiều.";
            return;
        }
        if (GoogleCalendarService.NeedsWriteScopeReauth(_state))
        {
            OpenSettingsOverlay();
            SettingsStatusText.Text = "Phiên đăng nhập cũ chỉ có quyền đọc — bấm 'Đăng nhập lại' để bật đồng bộ 2 chiều.";
            return;
        }
        OpenEventEditor(null);
    }

    private void OpenEventEditor(CalendarEventItem? existing)
    {
        _editingEvent = existing;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        EditorErrorText.Text = string.Empty;

        var writableCals = _cache.Calendars.Where(c => c.CanWrite).ToList();
        if (writableCals.Count == 0)
            writableCals.Add(new CalendarSourceInfo { Id = "primary", Summary = "Lịch chính (Primary)", BackgroundColor = "#38BDF8", IsPrimary = true, CanWrite = true });

        EditorCalendarCombo.ItemsSource = writableCals;

        if (existing is null)
        {
            EditorHeaderTitle.Text = "Thêm sự kiện mới";
            EditorTitleBox.Text = string.Empty;
            EditorLocationBox.Text = string.Empty;

            DateTime baseDay = _selectedFilterDate ?? DateTime.Today;
            DateTime defaultStart = baseDay.Date == DateTime.Today
                ? DateTime.Today.AddHours(Math.Clamp(DateTime.Now.Hour + 1, 8, 22))
                : baseDay.Date.AddHours(9);

            EditorDateBox.Text = defaultStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            EditorStartTimeBox.Text = defaultStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            EditorEndTimeBox.Text = defaultStart.AddHours(1).ToString("HH:mm", CultureInfo.InvariantCulture);
            EditorAllDayCheck.IsChecked = false;
            EditorTimeRow.Visibility = Visibility.Visible;

            var primary = writableCals.FirstOrDefault(c => c.IsPrimary) ?? writableCals[0];
            EditorCalendarCombo.SelectedValue = primary.Id;
            EditorCalendarCombo.IsEnabled = true;
            _editorSelectedColorId = string.Empty;
            EditorDeleteBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            EditorHeaderTitle.Text = "Sửa sự kiện";
            EditorTitleBox.Text = existing.Title;
            EditorLocationBox.Text = existing.Location;
            EditorDateBox.Text = existing.StartLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            EditorStartTimeBox.Text = existing.StartLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
            EditorEndTimeBox.Text = existing.EndLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
            EditorAllDayCheck.IsChecked = existing.IsAllDay;
            EditorTimeRow.Visibility = existing.IsAllDay ? Visibility.Collapsed : Visibility.Visible;

            EditorCalendarCombo.SelectedValue = writableCals.Any(c => c.Id == existing.CalendarId)
                ? existing.CalendarId
                : writableCals[0].Id;
            EditorCalendarCombo.IsEnabled = false;
            _editorSelectedColorId = existing.ColorId ?? string.Empty;
            EditorDeleteBtn.Visibility = Visibility.Visible;
        }

        BuildEditorColorChips();

        if (Height < 470) Height = 485;
        AgendaScroll.Visibility = Visibility.Collapsed;
        EventEditorOverlay.Visibility = Visibility.Visible;
        ConnectPromptBanner.Visibility = Visibility.Collapsed;
        EditorTitleBox.Focus();
    }

    private void QuickDurationBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string minsStr || !int.TryParse(minsStr, out int mins))
            return;

        string[] timeFormats = [@"h\:mm", @"hh\:mm", @"h\:m", @"hh\:m"];
        if (!TimeSpan.TryParseExact((EditorStartTimeBox.Text ?? "").Trim(), timeFormats, CultureInfo.InvariantCulture, out TimeSpan st))
            st = TimeSpan.FromHours(9);

        TimeSpan endTs = st.Add(TimeSpan.FromMinutes(mins));
        if (endTs >= TimeSpan.FromHours(24))
            endTs = new TimeSpan(23, 59, 0);

        EditorEndTimeBox.Text = endTs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    private void BuildEditorColorChips()
    {
        EditorColorsPanel.Children.Clear();
        foreach (var (cid, name, hex) in GoogleCalendarService.GoogleEventColorPalette)
        {
            bool selected = string.Equals(_editorSelectedColorId, cid, StringComparison.Ordinal);
            var outer = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(2),
                Cursor = Cursors.Hand,
                Background = selected
                    ? new SolidColorBrush(WpfColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF))
                    : Brushes.Transparent,
                BorderBrush = selected
                    ? Brushes.White
                    : new SolidColorBrush(WpfColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(selected ? 1.5 : 0.8),
                ToolTip = name,
                Child = new Ellipse
                {
                    Fill = ParseHexBrush(hex)
                }
            };
            string capturedId = cid;
            outer.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _editorSelectedColorId = capturedId;
                BuildEditorColorChips();
            };
            EditorColorsPanel.Children.Add(outer);
        }
    }

    private void EditorAllDayCheck_Click(object sender, RoutedEventArgs e)
    {
        EditorTimeRow.Visibility = EditorAllDayCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void SaveEventEditorBtn_Click(object sender, RoutedEventArgs e)
    {
        string title = (EditorTitleBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            EditorErrorText.Text = "Vui lòng nhập tiêu đề sự kiện.";
            return;
        }

        string rawDate = (EditorDateBox.Text ?? "").Trim();
        string[] dateFormats = ["yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy"];
        if (!DateTime.TryParseExact(rawDate, dateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime datePart))
        {
            EditorErrorText.Text = "Ngày không hợp lệ (nhập YYYY-MM-DD hoặc DD/MM/YYYY, vd: 2026-12-26).";
            return;
        }

        bool isAllDay = EditorAllDayCheck.IsChecked == true;
        DateTime startLocal, endLocal;
        if (isAllDay)
        {
            startLocal = datePart.Date;
            endLocal = datePart.Date.AddDays(1);
        }
        else
        {
            string[] timeFormats = [@"h\:mm", @"hh\:mm", @"h\:m", @"hh\:m"];
            if (!TimeSpan.TryParseExact((EditorStartTimeBox.Text ?? "").Trim(), timeFormats, CultureInfo.InvariantCulture, out TimeSpan st) ||
                !TimeSpan.TryParseExact((EditorEndTimeBox.Text ?? "").Trim(), timeFormats, CultureInfo.InvariantCulture, out TimeSpan et))
            {
                EditorErrorText.Text = "Giờ không hợp lệ (ví dụ: 09:00 hoặc 14:30).";
                return;
            }
            startLocal = datePart.Date + st;
            endLocal = datePart.Date + et;
            if (endLocal <= startLocal) endLocal = startLocal.AddHours(1);
        }

        string calId = EditorCalendarCombo.SelectedValue as string ?? "primary";
        string location = (EditorLocationBox.Text ?? string.Empty).Trim();

        EditorSaveBtn.IsEnabled = false;
        EditorErrorText.Text = "Đang lưu lên Google Calendar...";

        try
        {
            bool savedOk;
            string msg;
            CalendarEventItem savedItem;

            if (_editingEvent is null)
            {
                var draft = new CalendarEventItem
                {
                    CalendarId = calId,
                    Title = title,
                    Location = location,
                    StartLocal = startLocal,
                    EndLocal = endLocal,
                    IsAllDay = isAllDay,
                    ColorId = _editorSelectedColorId,
                    CanEdit = true
                };
                (savedOk, _, msg, savedItem) = await GoogleCalendarService.CreateEventAsync(_state, draft);
            }
            else
            {
                var edited = _editingEvent.Clone();
                edited.Title = title;
                edited.Location = location;
                edited.StartLocal = startLocal;
                edited.EndLocal = endLocal;
                edited.IsAllDay = isAllDay;
                edited.ColorId = _editorSelectedColorId;

                (savedOk, _, msg, savedItem) = await GoogleCalendarService.UpdateEventAsync(_state, edited);
            }

            _cache = GoogleCalendarService.LoadCache();

            if (!savedOk)
            {
                // Keep Editor open so the user sees the EXACT error and does NOT lose what they typed!
                EditorErrorText.Text = msg;
                ShowTransientHeaderStatus(msg, seconds: 7);
                return;
            }

            EventEditorOverlay.Visibility = Visibility.Collapsed;
            AgendaScroll.Visibility = Visibility.Visible;
            _editingEvent = null;

            // If the newly saved event wouldn't appear in the compact top-N upcoming list (e.g. past time or far future date),
            // automatically jump to that event's date so the user immediately sees it!
            var now = DateTime.Now;
            int maxUp = Math.Clamp(_state.CalendarCompactMaxEvents, 3, 6);
            var topUpcomingIds = _cache.Events
                .Where(ev => ev.EndLocal >= now)
                .OrderBy(ev => ev.StartLocal)
                .Take(maxUp)
                .Select(ev => ev.EventId)
                .ToHashSet();

            if (!topUpcomingIds.Contains(savedItem.EventId))
            {
                _selectedFilterDate = savedItem.StartLocal.Date;
                _displayedMonth = new DateTime(savedItem.StartLocal.Year, savedItem.StartLocal.Month, 1);
            }

            ShowTransientHeaderStatus(msg, seconds: 5);
        }
        finally
        {
            EditorSaveBtn.IsEnabled = true;
            RenderHeaderAndEvents();
        }
    }

    private async void DeleteEventEditorBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_editingEvent is null) return;
        var toDelete = _editingEvent;
        EventEditorOverlay.Visibility = Visibility.Collapsed;
        AgendaScroll.Visibility = Visibility.Visible;
        _editingEvent = null;
        await DeleteEventWithOptimisticUiAsync(toDelete);
    }

    private async Task DeleteEventWithOptimisticUiAsync(CalendarEventItem target)
    {
        HeaderSubText.Text = "Đang đồng bộ...";
        var (_, msg) = await GoogleCalendarService.DeleteEventAsync(_state, target);
        _cache = GoogleCalendarService.LoadCache();
        ShowTransientHeaderStatus(msg, seconds: 5);
        RenderHeaderAndEvents();
    }

    private void CancelEventEditorBtn_Click(object sender, RoutedEventArgs e)
    {
        EventEditorOverlay.Visibility = Visibility.Collapsed;
        AgendaScroll.Visibility = Visibility.Visible;
        _editingEvent = null;
        RenderHeaderAndEvents();
    }

    private void StartRefreshSpinAnimation()
    {
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(750))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        RefreshSpinTransform.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void StopRefreshSpinAnimation()
    {
        RefreshSpinTransform.BeginAnimation(RotateTransform.AngleProperty, null);
        RefreshSpinTransform.Angle = 0;
    }

    // =========================================================================
    // SETTINGS OVERLAY (iCal .ics + Google OAuth 2.0)
    // =========================================================================
    private void OpenSettingsOverlay()
    {
        EventEditorOverlay.Visibility = Visibility.Collapsed;
        IcsUrlBox.Text = _state.CalendarIcsUrl;
        OAuthClientIdBox.Text = _state.GoogleClientId;
        OAuthClientSecretBox.Password = _state.GoogleClientSecret;
        SettingsStatusText.Text = GoogleCalendarService.NeedsWriteScopeReauth(_state)
            ? "⚠ Tài khoản đang ở quyền chỉ đọc cũ — bấm Đăng nhập lại để bật đồng bộ 2 chiều."
            : string.Empty;

        SyncSettingsModeTabs();
        RenderSubCalendarsChecklist();
        HighlightSettingsChips();

        if (SettingsOverlay.Visibility != Visibility.Visible && Height < 425)
        {
            Height = 435;
        }
        AgendaScroll.Visibility = Visibility.Collapsed;
        SettingsOverlay.Visibility = Visibility.Visible;
        ConnectPromptBanner.Visibility = Visibility.Collapsed;
    }

    private void RenderSubCalendarsChecklist()
    {
        SubCalendarsListPanel.Children.Clear();
        bool show = _state.CalendarMode == CalendarSyncMode.GoogleOAuth && _cache.Calendars.Count > 0;
        SubCalendarsSection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        foreach (var cal in _cache.Calendars)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var cb = new CheckBox
            {
                IsChecked = GoogleCalendarService.IsCalendarEnabled(_state, cal),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Foreground = Brushes.White,
                FontSize = 11
            };

            var labelStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = ParseHexBrush(cal.BackgroundColor),
                Margin = new Thickness(2, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            labelStack.Children.Add(new TextBlock
            {
                Text = cal.CanWrite ? cal.Summary : $"{cal.Summary} (chỉ đọc)",
                Foreground = new SolidColorBrush(WpfColor.FromArgb(0xEA, 0xFF, 0xFF, 0xFF)),
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            cb.Content = labelStack;

            string capturedCalId = cal.Id;
            cb.Click += async (_, _) =>
            {
                _state.CalendarEnabledMap[capturedCalId] = cb.IsChecked == true;
                StorageService.Save(_state);
                _onStateChanged();
                await SyncCalendarNowAsync(isManual: false);
            };

            row.Children.Add(cb);
            SubCalendarsListPanel.Children.Add(row);
        }
    }

    private void DragGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        e.Handled = true;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void OpenGCalSettingsLink_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo { FileName = "https://calendar.google.com/calendar/u/0/r/settings", UseShellExecute = true }); }
        catch { /* Ignore */ }
    }

    private void OpenGoogleCloudConsole_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo { FileName = "https://console.cloud.google.com/apis/credentials", UseShellExecute = true }); }
        catch { /* Ignore */ }
    }

    private void SyncSettingsModeTabs()
    {
        bool isOAuth = _state.CalendarMode == CalendarSyncMode.GoogleOAuth;
        IcsConfigPanel.Visibility = isOAuth ? Visibility.Collapsed : Visibility.Visible;
        OAuthConfigPanel.Visibility = isOAuth ? Visibility.Visible : Visibility.Collapsed;

        ModeIcsBtn.FontWeight = !isOAuth ? FontWeights.Bold : FontWeights.Normal;
        ModeIcsBtn.Foreground = !isOAuth ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC)) : Brushes.White;

        ModeOAuthBtn.FontWeight = isOAuth ? FontWeights.Bold : FontWeights.Normal;
        ModeOAuthBtn.Foreground = isOAuth ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC)) : Brushes.White;

        var tokens = GoogleCalendarService.LoadAuthTokens();
        bool signedIn = !string.IsNullOrWhiteSpace(tokens?.RefreshToken);
        GoogleSignOutBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        GoogleSignInBtnText.Text = signedIn
            ? (GoogleCalendarService.NeedsWriteScopeReauth(_state)
                ? "🔄 Đăng nhập lại (bật 2 chiều)"
                : $"✓ Đã kết nối ({tokens!.AccountHint})")
            : "🔐 Đăng nhập Google";
    }

    private void HighlightSettingsChips()
    {
        foreach (var b in new[] { Int2Btn, Int3Btn, Int5Btn, Int10Btn })
        {
            bool active = b.Tag is string t && int.TryParse(t, out int m) && m == _state.CalendarSyncIntervalMinutes;
            b.Foreground = active ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC)) : Brushes.White;
            b.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }

        foreach (var b in new[] { Max3Btn, Max4Btn, Max5Btn })
        {
            bool active = b.Tag is string t && int.TryParse(t, out int c) && c == _state.CalendarCompactMaxEvents;
            b.Foreground = active ? new SolidColorBrush(WpfColor.FromRgb(0x7D, 0xD3, 0xFC)) : Brushes.White;
            b.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void ModeIcsBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.CalendarMode = CalendarSyncMode.IcalUrl;
        SyncSettingsModeTabs();
        _onStateChanged();
    }

    private void ModeOAuthBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.CalendarMode = CalendarSyncMode.GoogleOAuth;
        SyncSettingsModeTabs();
        _onStateChanged();
    }

    private async void SaveAndSyncIcsBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.CalendarMode = CalendarSyncMode.IcalUrl;
        _state.CalendarIcsUrl = (IcsUrlBox.Text ?? string.Empty).Trim();
        _onStateChanged();

        if (string.IsNullOrWhiteSpace(_state.CalendarIcsUrl))
        {
            SettingsStatusText.Text = "Đã xóa link .ics (quay về lịch xem trước).";
            _cache = new CalendarCacheData();
            GoogleCalendarService.SaveCache(_cache);
            RenderHeaderAndEvents();
            return;
        }

        SettingsStatusText.Text = "Đang tải dữ liệu từ link iCal (.ics)...";
        await SyncCalendarNowAsync(isManual: true);
        if (_cache.Events.Count > 0)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            AgendaScroll.Visibility = Visibility.Visible;
            RenderHeaderAndEvents();
        }
    }

    private async void GoogleSignInBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.CalendarMode = CalendarSyncMode.GoogleOAuth;
        _state.GoogleClientId = (OAuthClientIdBox.Text ?? string.Empty).Trim();
        _state.GoogleClientSecret = (OAuthClientSecretBox.Password ?? string.Empty).Trim();
        _onStateChanged();

        GoogleSignInBtn.IsEnabled = false;
        SettingsStatusText.Text = "Đang mở trình duyệt để xác thực Google OAuth 2.0...";
        try
        {
            var (ok, msg) = await GoogleCalendarService.SignInWithGoogleOAuthAsync(
                _state.GoogleClientId,
                _state.GoogleClientSecret);
            SettingsStatusText.Text = msg;
            SyncSettingsModeTabs();

            if (ok)
            {
                await SyncCalendarNowAsync(isManual: true);
                SettingsOverlay.Visibility = Visibility.Collapsed;
                AgendaScroll.Visibility = Visibility.Visible;
                RenderHeaderAndEvents();
            }
        }
        finally
        {
            GoogleSignInBtn.IsEnabled = true;
        }
    }

    private void GoogleSignOutBtn_Click(object sender, RoutedEventArgs e)
    {
        GoogleCalendarService.SignOutGoogle();
        _cache = new CalendarCacheData();
        GoogleCalendarService.SaveCache(_cache);
        SettingsStatusText.Text = "Đã đăng xuất tài khoản Google.";
        SyncSettingsModeTabs();
        RenderHeaderAndEvents();
    }

    private void IntervalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string t && int.TryParse(t, out int mins))
        {
            _state.CalendarSyncIntervalMinutes = mins;
            _autoSyncTimer.Interval = TimeSpan.FromMinutes(mins);
            HighlightSettingsChips();
            _onStateChanged();
        }
    }

    private void MaxEventsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string t && int.TryParse(t, out int count))
        {
            _state.CalendarCompactMaxEvents = count;
            HighlightSettingsChips();
            RenderHeaderAndEvents();
            _onStateChanged();
        }
    }

    private void CloseSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        AgendaScroll.Visibility = Visibility.Visible;
        RenderHeaderAndEvents();
    }

    private void ConnectPromptBanner_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenSettingsOverlay();
    }

    // =========================================================================
    // HEADER, NAVIGATION, DRAG, RESIZE & CONTEXT MENU
    // =========================================================================
    private void HeaderTitleArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state.AllowMove && e.ButtonState == MouseButtonState.Pressed)
        {
            double oldLeft = Left, oldTop = Top;
            DragMove();
            // If user clicked without moving window (< 3px), toggle Expanded Mini Month!
            if (Math.Abs(Left - oldLeft) < 3 && Math.Abs(Top - oldTop) < 3)
            {
                ToggleExpandedMode();
            }
            e.Handled = true;
        }
        else
        {
            ToggleExpandedMode();
            e.Handled = true;
        }
    }

    private void ExpandToggleBtn_Click(object sender, RoutedEventArgs e) => ToggleExpandedMode();

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await SyncCalendarNowAsync(isManual: true);

    private void PinLockBtn_Click(object sender, RoutedEventArgs e)
    {
        _state.AllowMove = !_state.AllowMove;
        _onStateChanged();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            AgendaScroll.Visibility = Visibility.Visible;
        }
        else
        {
            OpenSettingsOverlay();
        }
        RenderHeaderAndEvents();
    }

    private void PrevMonthBtn_Click(object sender, RoutedEventArgs e)
    {
        _displayedMonth = _displayedMonth.AddMonths(-1);
        RenderHeaderAndEvents();
    }

    private void NextMonthBtn_Click(object sender, RoutedEventArgs e)
    {
        _displayedMonth = _displayedMonth.AddMonths(1);
        RenderHeaderAndEvents();
    }

    private void JumpTodayBtn_Click(object sender, RoutedEventArgs e)
    {
        _displayedMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _selectedFilterDate = null;
        RenderHeaderAndEvents();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_state.AllowMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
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

        menu.Items.Add(MakeItem("＋ Thêm sự kiện mới", () => AddEventBtn_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeItem(_state.CalendarIsExpanded ? "− Thu gọn Lịch tháng mini" : "+ Mở rộng Lịch tháng mini",
            ToggleExpandedMode, _state.CalendarIsExpanded));
        menu.Items.Add(MakeItem("↻ Đồng bộ Google Calendar ngay", async () => await SyncCalendarNowAsync(true)));
        menu.Items.Add(MakeItem("⚙ Cài đặt kết nối (OAuth 2.0 / iCal .ics)", OpenSettingsOverlay));
        menu.Items.Add(MakeItem("🌐 Mở Google Calendar trên trình duyệt", () =>
        {
            try { Process.Start(new ProcessStartInfo { FileName = "https://calendar.google.com", UseShellExecute = true }); }
            catch { /* Ignore */ }
        }));
        menu.Items.Add(new Separator { Style = sepStyle });
        menu.Items.Add(MakeItem("Cho phép di chuyển & chỉnh cỡ", () =>
        {
            _state.AllowMove = !_state.AllowMove;
            _onStateChanged();
        }, _state.AllowMove));
        menu.Items.Add(MakeItem("🎛️ Bảng quản lý Widget (Hub)", _onOpenHub));
        menu.Items.Add(MakeItem("↺ Đặt lại bố cục mặc định", () => App.Instance?.RequestResetLayout()));
        menu.Items.Add(MakeItem("Ẩn Google Calendar Widget", () =>
        {
            _state.ShowCalendarWidget = false;
            _onStateChanged();
        }));
        menu.IsOpen = true;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        HoverControls.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)));
        if (_state.AllowMove)
            ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(150)));
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverControls.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
        ResizeThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)));
    }

    private void ResizeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (!_state.AllowMove) return;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, 720);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, 860);
    }

    public void StopTimers()
    {
        _autoSyncTimer.Stop();
        _minuteTickTimer.Stop();
        _resumeSyncDelayTimer.Stop();
        HookSystemConnectivityEvents(false);
    }
}
