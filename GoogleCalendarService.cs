using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiquidNook;

public sealed class CalendarEventItem
{
    public string Id { get; set; } = string.Empty;          // Composite key "{CalendarId}:{EventId}"
    public string CalendarId { get; set; } = "primary";
    public string EventId { get; set; } = string.Empty;     // Raw Google Event ID (or local temp ID when offline)
    public string Title { get; set; } = "(Không có tiêu đề)";
    public string Description { get; set; } = string.Empty;
    public DateTime StartLocal { get; set; }
    public DateTime EndLocal { get; set; }
    public bool IsAllDay { get; set; }
    public string Location { get; set; } = string.Empty;
    public string ColorId { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#38BDF8";
    public string HtmlLink { get; set; } = string.Empty;
    public string CalendarName { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; } = DateTime.MinValue;
    public string RecurringEventId { get; set; } = string.Empty;
    public bool CanEdit { get; set; }
    public bool IsPendingSync { get; set; }
    public bool IsSample { get; set; }

    public CalendarEventItem Clone() => (CalendarEventItem)MemberwiseClone();
}

public sealed class CalendarSourceInfo
{
    public string Id { get; set; } = "primary";
    public string Summary { get; set; } = "Google Calendar";
    public string BackgroundColor { get; set; } = "#38BDF8";
    public bool IsPrimary { get; set; }
    public bool CanWrite { get; set; }
    public bool SelectedByDefault { get; set; } = true;

    public override string ToString() => Summary;
}

public sealed class CalendarOfflineOp
{
    public string OpId { get; set; } = Guid.NewGuid().ToString("N");
    public string Action { get; set; } = "insert"; // "insert" | "patch" | "delete"
    public string CalendarId { get; set; } = "primary";
    public string EventId { get; set; } = string.Empty;
    public string LocalTempEventId { get; set; } = string.Empty;
    public CalendarEventItem? Payload { get; set; }
    public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CalendarCacheData
{
    public DateTime LastSyncedLocal { get; set; } = DateTime.MinValue;
    public bool LastSyncOffline { get; set; }
    public List<CalendarSourceInfo> Calendars { get; set; } = [];
    public Dictionary<string, string> SyncTokens { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CalendarEventItem> Events { get; set; } = [];
}

public sealed class GoogleAuthTokens
{
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.MinValue;
    public string AccountHint { get; set; } = "Google Account";
    public string GrantedScope { get; set; } = string.Empty;
}

/// <summary>
/// Two-Way Google Calendar Synchronization Engine:
/// 1) Widget -> Google: Optimistic UI + events.insert / events.patch / events.delete + persistent FIFO offline queue.
/// 2) Google -> Widget: Multi-calendar calendarList.list + incremental syncToken (with 410 Gone automatic full-sync
///    recovery), singleEvents=true recurring expansion, and last-write-wins (updated timestamp) conflict resolution.
/// 3) Full RFC 5545 iCal (.ics) read-only fallback with TZID, RRULE, EXDATE, and DURATION.
/// </summary>
internal static class GoogleCalendarService
{
    // Full calendar scope supports calendarList.list (sub-calendars) + two-way events insert/patch/delete
    public const string CalendarTwoWayScope = "https://www.googleapis.com/auth/calendar";

    private static readonly object FileLock = new();
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly string[] LiquidAccentColors =
    [
        "#38BDF8", // Neon Cyan
        "#A855F7", // Neon Violet
        "#818CF8", // Soft Indigo
        "#34D399", // Emerald Glass
        "#F472B6", // Rose Glass
        "#FBBF24"  // Amber Glow
    ];

    public static readonly (string ColorId, string Name, string Hex)[] GoogleEventColorPalette =
    [
        ("",   "Màu lịch", "#38BDF8"),
        ("7",  "Xanh lam", "#38BDF8"),
        ("9",  "Xanh dương", "#60A5FA"),
        ("1",  "Tím nhạt", "#A78BFA"),
        ("3",  "Tím nho",  "#C084FC"),
        ("2",  "Xanh lá",  "#34D399"),
        ("5",  "Vàng nắng","#FBBF24"),
        ("6",  "Cam ấm",   "#FB923C"),
        ("4",  "Hồng san hô","#FB7185"),
        ("11", "Đỏ ruby",  "#F87171")
    ];

    private static string AppDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidNook");

    private static string CacheFilePath => Path.Combine(AppDir, "calendar_cache.json");
    private static string AuthFilePath => Path.Combine(AppDir, "calendar_auth.json");
    private static string AuthBackupPath => Path.Combine(AppDir, "calendar_auth.json.bak");
    private static string QueueFilePath => Path.Combine(AppDir, "calendar_queue.json");

    public static bool HasValidConfiguration(WidgetState state)
    {
        if (state.CalendarMode == CalendarSyncMode.IcalUrl)
            return !string.IsNullOrWhiteSpace(state.CalendarIcsUrl);

        var tokens = LoadAuthTokens();
        return !string.IsNullOrWhiteSpace(state.GoogleClientId) &&
               !string.IsNullOrWhiteSpace(tokens?.RefreshToken);
    }

    public static bool CanUseTwoWayWrite(WidgetState state)
    {
        if (state.CalendarMode != CalendarSyncMode.GoogleOAuth) return false;
        var tokens = LoadAuthTokens();
        if (tokens is null || string.IsNullOrWhiteSpace(tokens.RefreshToken)) return false;
        return !NeedsWriteScopeReauth(state);
    }

    public static bool NeedsWriteScopeReauth(WidgetState state)
    {
        if (state.CalendarMode != CalendarSyncMode.GoogleOAuth) return false;
        var tokens = LoadAuthTokens();
        if (tokens is null || string.IsNullOrWhiteSpace(tokens.RefreshToken)) return false;
        // Legacy v3.9.x tokens had empty GrantedScope (were calendar.readonly) -> require one-time re-auth for write!
        if (string.IsNullOrWhiteSpace(tokens.GrantedScope))
            return true;
        return tokens.GrantedScope.Contains("calendar.readonly", StringComparison.OrdinalIgnoreCase) &&
               !tokens.GrantedScope.Contains("auth/calendar ", StringComparison.OrdinalIgnoreCase) &&
               !tokens.GrantedScope.EndsWith("/auth/calendar", StringComparison.OrdinalIgnoreCase) &&
               !tokens.GrantedScope.Contains("auth/calendar.events", StringComparison.OrdinalIgnoreCase);
    }

    private static void MarkTokenReadOnlyIfForbidden()
    {
        var tokens = LoadAuthTokens();
        if (tokens is not null)
        {
            tokens.GrantedScope = "https://www.googleapis.com/auth/calendar.readonly";
            SaveAuthTokens(tokens);
        }
    }

    // =========================================================================
    // PERSISTENCE (AUTH TOKENS, CACHE, OFFLINE QUEUE) — ATOMIC & THREAD-SAFE
    // =========================================================================
    public static GoogleAuthTokens? LoadAuthTokens()
    {
        lock (FileLock)
        {
            foreach (string path in new[] { AuthFilePath, AuthBackupPath })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var t = JsonSerializer.Deserialize<GoogleAuthTokens>(File.ReadAllText(path), JsonOpts);
                    if (t is not null && !string.IsNullOrWhiteSpace(t.RefreshToken))
                        return t;
                }
                catch { /* Try backup */ }
            }
            return null;
        }
    }

    public static void SaveAuthTokens(GoogleAuthTokens tokens)
    {
        lock (FileLock)
        {
            try
            {
                Directory.CreateDirectory(AppDir);
                string tmp = AuthFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(tokens, JsonOpts));
                if (File.Exists(AuthFilePath))
                {
                    try { File.Copy(AuthFilePath, AuthBackupPath, overwrite: true); } catch { }
                }
                File.Move(tmp, AuthFilePath, overwrite: true);
            }
            catch { /* Ignore non-fatal I/O errors */ }
        }
    }

    private static readonly object CacheStateLock = new();
    private static string? _memoryCacheJson;
    private static string? _lastWrittenCacheJson;
    private static string? _pendingCacheJson;
    private static bool _cacheWriterActive;

    private static readonly object QueueStateLock = new();
    private static string? _memoryQueueJson;
    private static string? _lastWrittenQueueJson;
    private static string? _pendingQueueJson;
    private static int? _cachedPendingOpCount;
    private static bool _queueWriterActive;

    private const int MaxCachedEvents = 500;
    private const int CachePastRetentionDays = 45;
    private const int CacheFutureRetentionDays = 180;

    /// <summary>
    /// Bounds historical/far-future events retained in RAM and disk cache so long-running sessions
    /// stay lean without ever discarding unsynced local edits.
    /// </summary>
    private static void PruneOldEvents(CalendarCacheData cache)
    {
        if (cache.Events is null || cache.Events.Count == 0)
            return;

        DateTime today = DateTime.Today;
        DateTime minEnd = today.AddDays(-CachePastRetentionDays);
        DateTime maxStart = today.AddDays(CacheFutureRetentionDays);

        cache.Events.RemoveAll(e => !e.IsPendingSync && (e.EndLocal < minEnd || e.StartLocal > maxStart));

        if (cache.Events.Count > MaxCachedEvents)
        {
            // Keep pending-sync items first, then events nearest to today (prioritizing upcoming)
            cache.Events = cache.Events
                .OrderByDescending(e => e.IsPendingSync)
                .ThenBy(e => e.EndLocal < today ? 1 : 0)
                .ThenBy(e => Math.Abs((e.StartLocal - today).TotalDays))
                .Take(MaxCachedEvents)
                .OrderBy(e => e.StartLocal)
                .ToList();
        }
    }

    public static void SignOutGoogle()
    {
        lock (FileLock)
        {
            try { if (File.Exists(AuthFilePath)) File.Delete(AuthFilePath); } catch { }
            try { if (File.Exists(AuthBackupPath)) File.Delete(AuthBackupPath); } catch { }
            try { if (File.Exists(QueueFilePath)) File.Delete(QueueFilePath); } catch { }
        }
        lock (QueueStateLock)
        {
            _memoryQueueJson = "[]";
            _lastWrittenQueueJson = "[]";
            _pendingQueueJson = null;
            _cachedPendingOpCount = 0;
        }
    }

    public static CalendarCacheData LoadCache()
    {
        string? json;
        lock (CacheStateLock)
        {
            json = _memoryCacheJson;
        }

        if (json is null)
        {
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(CacheFilePath))
                    {
                        json = File.ReadAllText(CacheFilePath);
                    }
                }
                catch { json = null; }
            }

            if (!string.IsNullOrWhiteSpace(json))
            {
                lock (CacheStateLock)
                {
                    _memoryCacheJson ??= json;
                    _lastWrittenCacheJson ??= json;
                }
            }
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(json))
            {
                var data = JsonSerializer.Deserialize<CalendarCacheData>(json, JsonOpts);
                if (data is not null)
                {
                    data.Calendars ??= [];
                    data.SyncTokens ??= new(StringComparer.OrdinalIgnoreCase);
                    data.Events ??= [];
                    int before = data.Events.Count;
                    PruneOldEvents(data);
                    if (data.Events.Count != before)
                    {
                        // Persist the pruned cache asynchronously so future startups are faster too
                        SaveCache(data);
                    }
                    return data;
                }
            }
        }
        catch { /* Fallback to empty */ }

        return new CalendarCacheData();
    }

    public static void SaveCache(CalendarCacheData cache)
    {
        PruneOldEvents(cache);

        string json;
        try
        {
            json = JsonSerializer.Serialize(cache, JsonOpts);
        }
        catch
        {
            return;
        }

        lock (CacheStateLock)
        {
            if (string.Equals(json, _memoryCacheJson, StringComparison.Ordinal))
                return;

            _memoryCacheJson = json;
            _pendingCacheJson = json;
            if (_cacheWriterActive)
                return;
            _cacheWriterActive = true;
        }

        _ = Task.Run(DrainCacheWrites);
    }

    private static void DrainCacheWrites()
    {
        while (true)
        {
            string? nextJson;
            lock (CacheStateLock)
            {
                nextJson = _pendingCacheJson;
                _pendingCacheJson = null;
                if (nextJson is null)
                {
                    _cacheWriterActive = false;
                    return;
                }
            }

            lock (FileLock)
            {
                if (!string.Equals(nextJson, _lastWrittenCacheJson, StringComparison.Ordinal))
                {
                    try
                    {
                        Directory.CreateDirectory(AppDir);
                        string tmp = CacheFilePath + ".tmp";
                        File.WriteAllText(tmp, nextJson);
                        File.Move(tmp, CacheFilePath, overwrite: true);
                        _lastWrittenCacheJson = nextJson;
                    }
                    catch { /* Ignore */ }
                }
            }
        }
    }

    public static List<CalendarOfflineOp> LoadOfflineQueue()
    {
        string? json;
        lock (QueueStateLock)
        {
            json = _memoryQueueJson;
        }

        if (json is null)
        {
            lock (FileLock)
            {
                try
                {
                    json = File.Exists(QueueFilePath) ? File.ReadAllText(QueueFilePath) : "[]";
                }
                catch { json = "[]"; }
            }

            lock (QueueStateLock)
            {
                _memoryQueueJson ??= json;
                _lastWrittenQueueJson ??= json;
            }
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<CalendarOfflineOp>>(json, JsonOpts) ?? [];
            lock (QueueStateLock)
            {
                _cachedPendingOpCount = list.Count;
            }
            return list;
        }
        catch
        {
            lock (QueueStateLock) { _cachedPendingOpCount = 0; }
            return [];
        }
    }

    public static void SaveOfflineQueue(List<CalendarOfflineOp> queue)
    {
        string json = queue.Count == 0 ? "[]" : JsonSerializer.Serialize(queue, JsonOpts);
        lock (QueueStateLock)
        {
            _cachedPendingOpCount = queue.Count;
            if (string.Equals(json, _memoryQueueJson, StringComparison.Ordinal))
                return;

            _memoryQueueJson = json;
            _pendingQueueJson = json;
            if (_queueWriterActive)
                return;
            _queueWriterActive = true;
        }

        _ = Task.Run(DrainQueueWrites);
    }

    private static void DrainQueueWrites()
    {
        while (true)
        {
            string? nextJson;
            lock (QueueStateLock)
            {
                nextJson = _pendingQueueJson;
                _pendingQueueJson = null;
                if (nextJson is null)
                {
                    _queueWriterActive = false;
                    return;
                }
            }

            lock (FileLock)
            {
                if (!string.Equals(nextJson, _lastWrittenQueueJson, StringComparison.Ordinal))
                {
                    try
                    {
                        Directory.CreateDirectory(AppDir);
                        if (nextJson == "[]")
                        {
                            if (File.Exists(QueueFilePath)) File.Delete(QueueFilePath);
                        }
                        else
                        {
                            string tmp = QueueFilePath + ".tmp";
                            File.WriteAllText(tmp, nextJson);
                            File.Move(tmp, QueueFilePath, overwrite: true);
                        }
                        _lastWrittenQueueJson = nextJson;
                    }
                    catch { }
                }
            }
        }
    }

    public static int GetPendingOfflineOpCount()
    {
        lock (QueueStateLock)
        {
            if (_cachedPendingOpCount.HasValue)
                return _cachedPendingOpCount.Value;
        }
        return LoadOfflineQueue().Count;
    }

    /// <summary>
    /// Flushes any pending async calendar cache or offline-queue writes synchronously on app exit.
    /// </summary>
    public static void FlushPendingSavesSync()
    {
        string? pendingCache;
        lock (CacheStateLock)
        {
            pendingCache = _pendingCacheJson;
            _pendingCacheJson = null;
        }

        string? pendingQueue;
        lock (QueueStateLock)
        {
            pendingQueue = _pendingQueueJson;
            _pendingQueueJson = null;
        }

        if (pendingCache is null && pendingQueue is null)
            return;

        lock (FileLock)
        {
            if (pendingCache is not null && !string.Equals(pendingCache, _lastWrittenCacheJson, StringComparison.Ordinal))
            {
                try
                {
                    Directory.CreateDirectory(AppDir);
                    string tmp = CacheFilePath + ".tmp";
                    File.WriteAllText(tmp, pendingCache);
                    File.Move(tmp, CacheFilePath, overwrite: true);
                    _lastWrittenCacheJson = pendingCache;
                }
                catch { }
            }

            if (pendingQueue is not null && !string.Equals(pendingQueue, _lastWrittenQueueJson, StringComparison.Ordinal))
            {
                try
                {
                    Directory.CreateDirectory(AppDir);
                    if (pendingQueue == "[]")
                    {
                        if (File.Exists(QueueFilePath)) File.Delete(QueueFilePath);
                    }
                    else
                    {
                        string tmp = QueueFilePath + ".tmp";
                        File.WriteAllText(tmp, pendingQueue);
                        File.Move(tmp, QueueFilePath, overwrite: true);
                    }
                    _lastWrittenQueueJson = pendingQueue;
                }
                catch { }
            }
        }
    }

    public static bool IsCalendarEnabled(WidgetState state, CalendarSourceInfo cal)
    {
        if (state.CalendarEnabledMap.TryGetValue(cal.Id, out bool enabled))
            return enabled;
        return cal.SelectedByDefault || cal.IsPrimary;
    }

    public static List<CalendarEventItem> GetSamplePreviewEvents()
    {
        var today = DateTime.Today;
        var now = DateTime.Now;
        int curHour = Math.Clamp(now.Hour, 8, 20);

        return
        [
            new CalendarEventItem
            {
                Id = "sample-1",
                EventId = "sample-1",
                Title = "Họp Daily Standup & Review Sprint",
                StartLocal = today.AddHours(Math.Max(7, curHour - 2)),
                EndLocal = today.AddHours(Math.Max(8, curHour - 1)),
                Location = "Google Meet • Phòng 302",
                ColorHex = "#818CF8",
                HtmlLink = "https://calendar.google.com",
                IsSample = true
            },
            new CalendarEventItem
            {
                Id = "sample-2",
                EventId = "sample-2",
                Title = "Thiết kế hệ thống Cơ sở dữ liệu & UI",
                StartLocal = today.AddHours(curHour),
                EndLocal = today.AddHours(curHour + 1.5),
                Location = "Phòng Lab A4 • Tầng 3",
                ColorHex = "#38BDF8",
                HtmlLink = "https://calendar.google.com",
                IsSample = true
            },
            new CalendarEventItem
            {
                Id = "sample-3",
                EventId = "sample-3",
                Title = "Đồng bộ tiến độ dự án cùng Team",
                StartLocal = today.AddHours(Math.Min(22, curHour + 3)),
                EndLocal = today.AddHours(Math.Min(23, curHour + 4)),
                Location = "Microsoft Teams / Online",
                ColorHex = "#A855F7",
                HtmlLink = "https://calendar.google.com",
                IsSample = true
            },
            new CalendarEventItem
            {
                Id = "sample-4",
                EventId = "sample-4",
                Title = "Thuyết trình Demo & Nộp báo cáo tuần",
                StartLocal = today.AddDays(1).AddHours(9),
                EndLocal = today.AddDays(1).AddHours(10.5),
                Location = "Hội trường B2",
                ColorHex = "#34D399",
                HtmlLink = "https://calendar.google.com",
                IsSample = true
            }
        ];
    }

    // =========================================================================
    // 1. GOOGLE OAUTH 2.0 DESKTOP LOOPBACK + PKCE (FULL TWO-WAY CALENDAR SCOPE)
    // =========================================================================
    public static async Task<(bool Success, string Message)> SignInWithGoogleOAuthAsync(
        string clientId,
        string clientSecret,
        CancellationToken ct = default)
    {
        clientId = (clientId ?? string.Empty).Trim();
        clientSecret = (clientSecret ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(clientId))
            return (false, "Vui lòng nhập Google OAuth Client ID (loại Desktop App).");

        byte[] verifierBytes = RandomNumberGenerator.GetBytes(32);
        string codeVerifier = Base64UrlEncode(verifierBytes);
        string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        string stateToken = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string redirectUri = $"http://127.0.0.1:{port}/callback";

        string authUrl =
            "https://accounts.google.com/o/oauth2/v2/auth" +
            $"?client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            "&response_type=code" +
            $"&scope={Uri.EscapeDataString(CalendarTwoWayScope)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            "&code_challenge_method=S256" +
            $"&state={Uri.EscapeDataString(stateToken)}" +
            "&access_type=offline" +
            "&prompt=consent";

        Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        string? code = null;
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(timeoutCts.Token);
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? requestLine = await reader.ReadLineAsync(timeoutCts.Token);

            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeoutCts.Token))) { }

            if (!string.IsNullOrWhiteSpace(requestLine))
            {
                string[] parts = requestLine.Split(' ');
                if (parts.Length >= 2)
                {
                    var uri = new Uri($"http://127.0.0.1:{port}{parts[1]}");
                    var query = ParseQueryString(uri.Query);
                    if (query.TryGetValue("error", out string? err))
                    {
                        await WriteLoopbackHtmlAsync(stream, "Đăng nhập bị từ chối", $"Google trả về lỗi: {WebUtility.HtmlEncode(err)}");
                        return (false, $"Đăng nhập thất bại: {err}");
                    }
                    if (query.TryGetValue("state", out string? returnedState) && returnedState == stateToken)
                    {
                        query.TryGetValue("code", out code);
                    }
                }
            }

            bool gotCode = !string.IsNullOrWhiteSpace(code);
            await WriteLoopbackHtmlAsync(
                stream,
                gotCode ? "Đã kết nối Google Calendar (Đồng bộ 2 chiều)!" : "Không nhận được mã xác thực",
                gotCode
                    ? "Bạn có thể đóng tab trình duyệt này và quay lại widget Liquid Calendar."
                    : "Vui lòng thử đăng nhập lại từ cài đặt widget.");
        }
        catch (OperationCanceledException)
        {
            return (false, "Hết thời gian chờ đăng nhập trình duyệt (3 phút).");
        }
        finally
        {
            listener.Stop();
        }

        if (string.IsNullOrWhiteSpace(code))
            return (false, "Không nhận được mã ủy quyền OAuth từ Google.");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = redirectUri
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        using var resp = await Http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return (false, $"Lỗi đổi token OAuth ({(int)resp.StatusCode}): {ExtractJsonError(body)}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "";
        string refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        string grantedScope = root.TryGetProperty("scope", out var sc) ? sc.GetString() ?? CalendarTwoWayScope : CalendarTwoWayScope;
        int expiresIn = root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3500;

        if (string.IsNullOrWhiteSpace(accessToken))
            return (false, "Google không trả về access_token hợp lệ.");

        var existing = LoadAuthTokens();
        if (string.IsNullOrWhiteSpace(refreshToken) && existing is not null)
            refreshToken = existing.RefreshToken;

        var savedTokens = new GoogleAuthTokens
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn),
            AccountHint = await FetchPrimaryCalendarSummaryAsync(accessToken, ct),
            GrantedScope = grantedScope
        };
        SaveAuthTokens(savedTokens);

        // Reset syncTokens on fresh sign-in so we do a clean full sync across all calendars
        var cache = LoadCache();
        cache.SyncTokens.Clear();
        SaveCache(cache);

        return (true, $"Đã kết nối 2 chiều: {savedTokens.AccountHint}");
    }

    private static async Task<string> FetchPrimaryCalendarSummaryAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/calendar/v3/calendars/primary");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("summary", out var s) && !string.IsNullOrWhiteSpace(s.GetString()))
                    return s.GetString()!;
            }
        }
        catch { /* Ignore */ }
        return "Google Calendar";
    }

    private static async Task<string?> EnsureValidAccessTokenAsync(WidgetState state, CancellationToken ct)
    {
        var tokens = LoadAuthTokens();
        if (tokens is null) return null;

        if (!string.IsNullOrWhiteSpace(tokens.AccessToken) && DateTime.UtcNow < tokens.ExpiresAtUtc.AddMinutes(-2))
            return tokens.AccessToken;

        if (string.IsNullOrWhiteSpace(tokens.RefreshToken) || string.IsNullOrWhiteSpace(state.GoogleClientId))
            return null;

        var form = new Dictionary<string, string>
        {
            ["client_id"] = state.GoogleClientId.Trim(),
            ["refresh_token"] = tokens.RefreshToken,
            ["grant_type"] = "refresh_token"
        };
        if (!string.IsNullOrWhiteSpace(state.GoogleClientSecret))
            form["client_secret"] = state.GoogleClientSecret.Trim();

        using var resp = await Http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (!root.TryGetProperty("access_token", out var at) || string.IsNullOrWhiteSpace(at.GetString()))
            return null;

        tokens.AccessToken = at.GetString()!;
        if (root.TryGetProperty("refresh_token", out var newRt) && !string.IsNullOrWhiteSpace(newRt.GetString()))
            tokens.RefreshToken = newRt.GetString()!;
        int expiresIn = root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3500;
        tokens.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn);
        SaveAuthTokens(tokens);
        return tokens.AccessToken;
    }

    // =========================================================================
    // 2. WIDGET -> GOOGLE CALENDAR (OPTIMISTIC WRITE + PERSISTENT OFFLINE QUEUE)
    // =========================================================================
    public static async Task<(bool Success, bool SyncedImmediately, string StatusMessage, CalendarEventItem SavedItem)> CreateEventAsync(
        WidgetState state,
        CalendarEventItem draft,
        CancellationToken ct = default)
    {
        var cache = LoadCache();
        CalendarSourceInfo? calInfo = null;
        if (!string.IsNullOrWhiteSpace(draft.CalendarId))
        {
            calInfo = cache.Calendars.FirstOrDefault(c => c.Id.Equals(draft.CalendarId, StringComparison.OrdinalIgnoreCase));
        }
        if (calInfo is null && string.Equals(draft.CalendarId, "primary", StringComparison.OrdinalIgnoreCase))
        {
            calInfo = cache.Calendars.FirstOrDefault(c => c.IsPrimary);
        }
        calInfo ??= new CalendarSourceInfo
        {
            Id = string.IsNullOrWhiteSpace(draft.CalendarId) ? "primary" : draft.CalendarId,
            Summary = "Google Calendar",
            BackgroundColor = "#38BDF8",
            IsPrimary = true,
            CanWrite = true
        };

        // Ensure target calendar is enabled so the newly created event is immediately visible
        state.CalendarEnabledMap[calInfo.Id] = true;

        string tempEventId = "local_" + Guid.NewGuid().ToString("N");
        var localItem = draft.Clone();
        localItem.CalendarId = calInfo.Id;
        localItem.CalendarName = calInfo.Summary;
        localItem.EventId = tempEventId;
        localItem.Id = $"{calInfo.Id}:{tempEventId}";
        localItem.ColorHex = !string.IsNullOrWhiteSpace(localItem.ColorId)
            ? MapGoogleColorId(localItem.ColorId, calInfo.BackgroundColor)
            : calInfo.BackgroundColor;
        localItem.UpdatedUtc = DateTime.UtcNow;
        localItem.CanEdit = true;
        localItem.IsPendingSync = true;
        localItem.HtmlLink = BuildGoogleDayLink(localItem.StartLocal);

        // 1. Optimistic UI update in cache immediately
        cache.Events.Add(localItem);
        SortEventsInPlace(cache.Events);
        SaveCache(cache);

        // 2. Push to Google Calendar API (or enqueue if offline/transient error)
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                throw new HttpRequestException("Offline");

            string? token = await EnsureValidAccessTokenAsync(state, ct);
            if (string.IsNullOrWhiteSpace(token))
                throw new HttpRequestException("Token unavailable");

            var created = await PushInsertToGoogleAsync(token, calInfo, localItem, ct);
            if (created is not null)
            {
                ReplaceEventInCache(tempEventId, calInfo.Id, created);
                return (true, true, $"✓ Đã thêm lên Google ({DateTime.Now:HH:mm})", created);
            }
        }
        catch (HttpRequestException) { /* Enqueue below */ }
        catch (TaskCanceledException) { /* Enqueue below */ }
        catch (InvalidOperationException ex)
        {
            // Non-transient API error (e.g. 403 insufficient scope) — rollback optimistic insert and surface exact message
            RemoveEventFromCache(calInfo.Id, tempEventId);
            return (false, false, ex.Message, localItem);
        }

        EnqueueOfflineOp(new CalendarOfflineOp
        {
            Action = "insert",
            CalendarId = calInfo.Id,
            EventId = tempEventId,
            LocalTempEventId = tempEventId,
            Payload = localItem.Clone(),
            QueuedAtUtc = DateTime.UtcNow
        });

        MarkCacheOffline(true);
        return (true, false, "Ngoại tuyến (đã lưu, đang chờ đồng bộ)", localItem);
    }

    public static async Task<(bool Success, bool SyncedImmediately, string StatusMessage, CalendarEventItem UpdatedItem)> UpdateEventAsync(
        WidgetState state,
        CalendarEventItem updated,
        CancellationToken ct = default)
    {
        var cache = LoadCache();
        var calInfo = cache.Calendars.FirstOrDefault(c => c.Id.Equals(updated.CalendarId, StringComparison.OrdinalIgnoreCase))
            ?? (string.Equals(updated.CalendarId, "primary", StringComparison.OrdinalIgnoreCase)
                ? cache.Calendars.FirstOrDefault(c => c.IsPrimary)
                : null)
            ?? new CalendarSourceInfo { Id = updated.CalendarId, Summary = updated.CalendarName, BackgroundColor = updated.ColorHex, CanWrite = true };

        var localItem = updated.Clone();
        localItem.CalendarId = calInfo.Id;
        localItem.Id = $"{localItem.CalendarId}:{localItem.EventId}";
        localItem.ColorHex = !string.IsNullOrWhiteSpace(localItem.ColorId)
            ? MapGoogleColorId(localItem.ColorId, calInfo.BackgroundColor)
            : calInfo.BackgroundColor;
        localItem.UpdatedUtc = DateTime.UtcNow;
        localItem.IsPendingSync = true;

        // 1. Optimistic UI update immediately
        UpsertEventInCache(cache, localItem);
        SaveCache(cache);

        // If this event hasn't even been created on Google yet (still local_*), just update its queued insert payload!
        if (localItem.EventId.StartsWith("local_", StringComparison.Ordinal))
        {
            var q = LoadOfflineQueue();
            var pendingInsert = q.FirstOrDefault(o => o.Action == "insert" && o.LocalTempEventId == localItem.EventId);
            if (pendingInsert is not null)
            {
                pendingInsert.Payload = localItem.Clone();
                SaveOfflineQueue(q);
            }
            return (true, false, "Ngoại tuyến (đã lưu, đang chờ đồng bộ)", localItem);
        }

        // 2. Push PATCH to Google Calendar API
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                throw new HttpRequestException("Offline");

            string? token = await EnsureValidAccessTokenAsync(state, ct);
            if (string.IsNullOrWhiteSpace(token))
                throw new HttpRequestException("Token unavailable");

            var patched = await PushPatchToGoogleAsync(token, calInfo, localItem, ct);
            if (patched is not null)
            {
                ReplaceEventInCache(localItem.EventId, calInfo.Id, patched);
                return (true, true, $"✓ Đã cập nhật lên Google ({DateTime.Now:HH:mm})", patched);
            }
        }
        catch (HttpRequestException) { /* Enqueue below */ }
        catch (TaskCanceledException) { /* Enqueue below */ }
        catch (InvalidOperationException ex)
        {
            return (false, false, ex.Message, localItem);
        }

        EnqueueOfflineOp(new CalendarOfflineOp
        {
            Action = "patch",
            CalendarId = calInfo.Id,
            EventId = localItem.EventId,
            Payload = localItem.Clone(),
            QueuedAtUtc = DateTime.UtcNow
        });

        MarkCacheOffline(true);
        return (true, false, "Ngoại tuyến (đã lưu, đang chờ đồng bộ)", localItem);
    }

    public static async Task<(bool SyncedImmediately, string StatusMessage)> DeleteEventAsync(
        WidgetState state,
        CalendarEventItem target,
        CancellationToken ct = default)
    {
        // 1. Optimistic removal immediately
        RemoveEventFromCache(target.CalendarId, target.EventId);

        // If it was created offline and never pushed yet, simply cancel its pending insert!
        if (target.EventId.StartsWith("local_", StringComparison.Ordinal))
        {
            var q = LoadOfflineQueue();
            q.RemoveAll(o => o.LocalTempEventId == target.EventId || o.EventId == target.EventId);
            SaveOfflineQueue(q);
            return (true, "Đã xóa sự kiện ngoại tuyến");
        }

        // 2. Push DELETE to Google Calendar API
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                throw new HttpRequestException("Offline");

            string? token = await EnsureValidAccessTokenAsync(state, ct);
            if (string.IsNullOrWhiteSpace(token))
                throw new HttpRequestException("Token unavailable");

            await PushDeleteToGoogleAsync(token, target.CalendarId, target.EventId, ct);
            return (true, $"Đã xóa trên Google ({DateTime.Now:HH:mm})");
        }
        catch (HttpRequestException) { /* Enqueue below */ }
        catch (TaskCanceledException) { /* Enqueue below */ }
        catch (InvalidOperationException ex)
        {
            return (false, ex.Message);
        }

        EnqueueOfflineOp(new CalendarOfflineOp
        {
            Action = "delete",
            CalendarId = target.CalendarId,
            EventId = target.EventId,
            QueuedAtUtc = DateTime.UtcNow
        });

        MarkCacheOffline(true);
        return (false, "Ngoại tuyến (đang chờ đồng bộ)");
    }

    private static void EnqueueOfflineOp(CalendarOfflineOp op)
    {
        var q = LoadOfflineQueue();
        // Coalesce repeated patches to the same event to keep queue compact
        if (op.Action == "patch")
            q.RemoveAll(x => x.Action == "patch" && x.CalendarId == op.CalendarId && x.EventId == op.EventId);
        else if (op.Action == "delete")
            q.RemoveAll(x => x.Action == "patch" && x.CalendarId == op.CalendarId && x.EventId == op.EventId);

        q.Add(op);
        SaveOfflineQueue(q);
    }

    private static async Task<(int Pushed, int Remaining)> FlushOfflineQueueAsync(
        string accessToken,
        CalendarCacheData cache,
        CancellationToken ct)
    {
        var queue = LoadOfflineQueue();
        if (queue.Count == 0) return (0, 0);

        int pushed = 0;
        var tempToRealId = new Dictionary<string, string>(StringComparer.Ordinal);
        var remaining = new List<CalendarOfflineOp>();

        for (int i = 0; i < queue.Count; i++)
        {
            var op = queue[i];
            if (!string.IsNullOrEmpty(op.EventId) && tempToRealId.TryGetValue(op.EventId, out string? mapped))
                op.EventId = mapped;

            var calInfo = cache.Calendars.FirstOrDefault(c => c.Id.Equals(op.CalendarId, StringComparison.OrdinalIgnoreCase))
                ?? new CalendarSourceInfo { Id = op.CalendarId, Summary = "Google Calendar", BackgroundColor = "#38BDF8", CanWrite = true };

            try
            {
                if (op.Action == "insert" && op.Payload is not null)
                {
                    var created = await PushInsertToGoogleAsync(accessToken, calInfo, op.Payload, ct);
                    if (created is not null)
                    {
                        if (!string.IsNullOrEmpty(op.LocalTempEventId))
                            tempToRealId[op.LocalTempEventId] = created.EventId;
                        ReplaceEventInCacheList(cache.Events, op.LocalTempEventId, calInfo.Id, created);
                        pushed++;
                    }
                }
                else if (op.Action == "patch" && op.Payload is not null)
                {
                    op.Payload.EventId = op.EventId;
                    var patched = await PushPatchToGoogleAsync(accessToken, calInfo, op.Payload, ct);
                    if (patched is not null)
                    {
                        ReplaceEventInCacheList(cache.Events, op.EventId, calInfo.Id, patched);
                        pushed++;
                    }
                }
                else if (op.Action == "delete")
                {
                    await PushDeleteToGoogleAsync(accessToken, op.CalendarId, op.EventId, ct);
                    cache.Events.RemoveAll(e => e.CalendarId == op.CalendarId && e.EventId == op.EventId);
                    pushed++;
                }
            }
            catch (HttpRequestException)
            {
                // Preserve strict FIFO ordering: keep this op and all following ops for next retry
                for (int r = i; r < queue.Count; r++) remaining.Add(queue[r]);
                break;
            }
            catch (TaskCanceledException)
            {
                for (int r = i; r < queue.Count; r++) remaining.Add(queue[r]);
                break;
            }
            catch
            {
                // Skip permanently malformed/404/410 deleted item so queue doesn't stall forever
            }
        }

        SaveOfflineQueue(remaining);
        return (pushed, remaining.Count);
    }

    private static string BuildGoogleEventPayloadJson(CalendarEventItem item)
    {
        var dict = new Dictionary<string, object?>
        {
            ["summary"] = string.IsNullOrWhiteSpace(item.Title) ? "(Không có tiêu đề)" : item.Title.Trim(),
            ["location"] = item.Location ?? string.Empty,
            ["description"] = item.Description ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(item.ColorId))
            dict["colorId"] = item.ColorId;

        if (item.IsAllDay)
        {
            DateTime startD = item.StartLocal.Date;
            DateTime endD = item.EndLocal.Date <= startD ? startD.AddDays(1) : item.EndLocal.Date;
            dict["start"] = new Dictionary<string, string> { ["date"] = startD.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            dict["end"] = new Dictionary<string, string> { ["date"] = endD.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        else
        {
            DateTime startDt = DateTime.SpecifyKind(item.StartLocal, DateTimeKind.Local);
            DateTime endDt = DateTime.SpecifyKind(item.EndLocal <= item.StartLocal ? item.StartLocal.AddHours(1) : item.EndLocal, DateTimeKind.Local);
            dict["start"] = new Dictionary<string, string> { ["dateTime"] = new DateTimeOffset(startDt).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) };
            dict["end"] = new Dictionary<string, string> { ["dateTime"] = new DateTimeOffset(endDt).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) };
        }

        return JsonSerializer.Serialize(dict);
    }

    private static async Task<CalendarEventItem?> PushInsertToGoogleAsync(
        string accessToken,
        CalendarSourceInfo cal,
        CalendarEventItem item,
        CancellationToken ct)
    {
        string url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cal.Id)}/events";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BuildGoogleEventPayloadJson(item), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var resp = await Http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            MarkTokenReadOnlyIfForbidden();
            throw new InvalidOperationException("Tài khoản chưa có quyền ghi — vào ⚙ Cài đặt → bấm 'Đăng nhập lại (bật 2 chiều)'.");
        }
        if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"Transient {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Google API lỗi ({(int)resp.StatusCode}): {ExtractJsonError(body)}");

        using var doc = JsonDocument.Parse(body);
        return ParseGoogleEventElement(doc.RootElement, cal);
    }

    private static async Task<CalendarEventItem?> PushPatchToGoogleAsync(
        string accessToken,
        CalendarSourceInfo cal,
        CalendarEventItem item,
        CancellationToken ct)
    {
        string url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cal.Id)}/events/{Uri.EscapeDataString(item.EventId)}";
        using var req = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(BuildGoogleEventPayloadJson(item), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var resp = await Http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            MarkTokenReadOnlyIfForbidden();
            throw new InvalidOperationException("Thiếu quyền sửa lịch — vào ⚙ Cài đặt → bấm 'Đăng nhập lại (bật 2 chiều)'.");
        }
        if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"Transient {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Google API lỗi ({(int)resp.StatusCode}): {ExtractJsonError(body)}");

        using var doc = JsonDocument.Parse(body);
        return ParseGoogleEventElement(doc.RootElement, cal);
    }

    private static async Task PushDeleteToGoogleAsync(
        string accessToken,
        string calendarId,
        string eventId,
        CancellationToken ct)
    {
        string url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return; // Already deleted on Google
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            MarkTokenReadOnlyIfForbidden();
            throw new InvalidOperationException("Thiếu quyền xóa sự kiện — vào ⚙ Cài đặt → bấm 'Đăng nhập lại (bật 2 chiều)'.");
        }
        if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"Transient {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Lỗi xóa sự kiện ({(int)resp.StatusCode})");
    }

    // =========================================================================
    // 3. GOOGLE CALENDAR -> WIDGET (INCREMENTAL syncToken + 410 GONE + CONFLICTS)
    // =========================================================================
    public static async Task<(bool Success, bool IsOffline, string StatusMessage, List<CalendarEventItem> Events)> SyncEventsAsync(
        WidgetState state,
        bool forceFullSync = false,
        CancellationToken ct = default)
    {
        DateTime windowStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-1);
        DateTime windowEnd = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(3);

        var cache = LoadCache();

        try
        {
            if (state.CalendarMode == CalendarSyncMode.GoogleOAuth)
            {
                if (!NetworkInterface.GetIsNetworkAvailable())
                    throw new HttpRequestException("Offline");

                string? token = await EnsureValidAccessTokenAsync(state, ct);
                if (string.IsNullOrWhiteSpace(token))
                    return (false, false, "Chưa đăng nhập OAuth hoặc phiên hết hạn", cache.Events);

                // 1. Fetch full calendarList.list (Primary, Study, Birthdays, Holidays...)
                var allCalendars = await FetchCalendarListAsync(token, ct);
                if (allCalendars.Count > 0)
                    cache.Calendars = allCalendars;
                else if (cache.Calendars.Count == 0)
                    cache.Calendars = [new CalendarSourceInfo { Id = "primary", Summary = "Google Calendar", BackgroundColor = "#38BDF8", IsPrimary = true, CanWrite = true }];

                // 2. Push any pending offline edits/inserts/deletes FIRST (FIFO)
                var (_, remainingQueue) = await FlushOfflineQueueAsync(token, cache, ct);

                // 3. Determine enabled calendars according to user Settings
                var enabledCalendars = cache.Calendars.Where(c => IsCalendarEnabled(state, c)).Take(12).ToList();
                var enabledIds = new HashSet<string>(enabledCalendars.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
                if (enabledCalendars.Any(c => c.IsPrimary))
                    enabledIds.Add("primary");

                // Remove events belonging to calendars the user unchecked (preserve pending local items)
                cache.Events.RemoveAll(e => !e.IsSample && !e.IsPendingSync && !enabledIds.Contains(e.CalendarId));

                // 4. Sync each enabled calendar using incremental syncToken (with 410 Gone automatic full-sync fallback)
                foreach (var cal in enabledCalendars)
                {
                    if (forceFullSync)
                        cache.SyncTokens.Remove(cal.Id);

                    await SyncSingleGoogleCalendarIncrementalAsync(token, cal, cache, windowStart, windowEnd, ct);
                }

                // Prune out-of-window events (keep pending offline items safe)
                cache.Events.RemoveAll(e => !e.IsPendingSync && (e.EndLocal < windowStart || e.StartLocal > windowEnd));
                SortEventsInPlace(cache.Events);

                cache.LastSyncedLocal = DateTime.Now;
                cache.LastSyncOffline = remainingQueue > 0;
                SaveCache(cache);

                string msg = remainingQueue > 0
                    ? $"Ngoại tuyến ({remainingQueue} mục chờ đồng bộ)"
                    : $"Đã đồng bộ {cache.Events.Count} sự kiện ({DateTime.Now:HH:mm})";
                return (true, remainingQueue > 0, msg, cache.Events);
            }
            else
            {
                string rawSources = (state.CalendarIcsUrl ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(rawSources))
                    return (false, false, "Chưa nhập đường dẫn iCal (.ics)", []);

                string[] urls = rawSources
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var events = new List<CalendarEventItem>();
                int calIdx = 0;
                foreach (string src in urls)
                {
                    if (src.Contains("calendar.google.com/calendar/u/", StringComparison.OrdinalIgnoreCase) &&
                        !src.Contains(".ics", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, false, "Link vừa dán là link trang web, không phải link đuôi .ics! Hãy lấy 'Secret address in iCal format' hoặc dùng OAuth 2.0.", cache.Events);
                    }
                    var calEvents = await FetchIcalEventsAsync(src, windowStart, windowEnd, LiquidAccentColors[calIdx % LiquidAccentColors.Length], ct);
                    events.AddRange(calEvents);
                    calIdx++;
                }

                SortEventsInPlace(events);
                cache.Events = events;
                cache.LastSyncedLocal = DateTime.Now;
                cache.LastSyncOffline = false;
                SaveCache(cache);

                string icsMsg = events.Count > 0
                    ? $"Đã đồng bộ {events.Count} sự kiện ({DateTime.Now:HH:mm})"
                    : $"Đã kết nối .ics nhưng không có sự kiện nào trong 4 tháng quanh hôm nay ({DateTime.Now:HH:mm})";
                return (true, false, icsMsg, events);
            }
        }
        catch (HttpRequestException)
        {
            MarkCacheOffline(true);
            int pending = GetPendingOfflineOpCount();
            string offlineMsg = pending > 0
                ? $"Ngoại tuyến ({pending} thay đổi chờ đồng bộ)"
                : "Ngoại tuyến (đang chờ đồng bộ)";
            return (false, true, offlineMsg, cache.Events);
        }
        catch (TaskCanceledException)
        {
            MarkCacheOffline(true);
            return (false, true, "Ngoại tuyến (đang chờ đồng bộ)", cache.Events);
        }
        catch (Exception ex)
        {
            return (false, false, $"Lỗi đồng bộ: {ex.Message}", cache.Events);
        }
    }

    private static async Task<List<CalendarSourceInfo>> FetchCalendarListAsync(string accessToken, CancellationToken ct)
    {
        var result = new List<CalendarSourceInfo>();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/calendar/v3/users/me/calendarList?minAccessRole=reader");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return result;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var cal in items.EnumerateArray())
            {
                string id = cal.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(id)) continue;

                string summary = cal.TryGetProperty("summaryOverride", out var ov) && !string.IsNullOrWhiteSpace(ov.GetString())
                    ? ov.GetString()!
                    : (cal.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() ?? "Calendar" : "Calendar");
                string bg = cal.TryGetProperty("backgroundColor", out var bgEl) && !string.IsNullOrWhiteSpace(bgEl.GetString())
                    ? bgEl.GetString()!
                    : "#38BDF8";
                bool isPrimary = cal.TryGetProperty("primary", out var pEl) && pEl.GetBoolean();
                bool selected = !cal.TryGetProperty("selected", out var selEl) || selEl.GetBoolean();
                string role = cal.TryGetProperty("accessRole", out var roleEl) ? roleEl.GetString() ?? "" : "";
                bool canWrite = role.Equals("owner", StringComparison.OrdinalIgnoreCase) ||
                                role.Equals("writer", StringComparison.OrdinalIgnoreCase);

                result.Add(new CalendarSourceInfo
                {
                    Id = id,
                    Summary = summary,
                    BackgroundColor = bg,
                    IsPrimary = isPrimary,
                    CanWrite = canWrite,
                    SelectedByDefault = selected
                });
            }

            result.Sort((a, b) =>
            {
                if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
                return string.Compare(a.Summary, b.Summary, StringComparison.CurrentCultureIgnoreCase);
            });
        }
        catch { /* Fallback handled by caller */ }

        return result;
    }

    /// <summary>
    /// Incremental sync using Google Calendar API's syncToken.
    /// - If no syncToken exists (or Google returns 410 Gone): performs a clean full sync with singleEvents=true
    ///   for exact recurring expansion AND acquires a fresh nextSyncToken.
    /// - If syncToken exists: fetches only changed/cancelled items; applies last-write-wins (updated timestamp)
    ///   conflict resolution; if any recurring series changed, re-expands that calendar's window cleanly.
    /// </summary>
    private static async Task SyncSingleGoogleCalendarIncrementalAsync(
        string accessToken,
        CalendarSourceInfo cal,
        CalendarCacheData cache,
        DateTime windowStart,
        DateTime windowEnd,
        CancellationToken ct)
    {
        if (cache.SyncTokens.TryGetValue(cal.Id, out string? syncToken) && !string.IsNullOrWhiteSpace(syncToken))
        {
            var (status, nextToken, changedItems, touchedRecurring) =
                await PullIncrementalChangesAsync(accessToken, cal, syncToken, ct);

            if (status == HttpStatusCode.OK)
            {
                if (!string.IsNullOrWhiteSpace(nextToken))
                    cache.SyncTokens[cal.Id] = nextToken;

                if (touchedRecurring)
                {
                    // A recurring master or exception changed -> re-query expanded instances for this calendar
                    var expanded = await FetchExpandedWindowEventsAsync(accessToken, cal, windowStart, windowEnd, ct);
                    ReplaceCalendarSyncedEvents(cache, cal.Id, expanded);
                }
                else if (changedItems.Count > 0)
                {
                    ApplyIncrementalDeltaWithConflictResolution(cache, cal.Id, changedItems);
                }
                return;
            }

            // 410 Gone -> syncToken expired; clear token and fall through to automatic full sync!
            if (status == HttpStatusCode.Gone)
            {
                cache.SyncTokens.Remove(cal.Id);
            }
            else if ((int)status >= 500)
            {
                throw new HttpRequestException($"Server {(int)status}");
            }
            else
            {
                return;
            }
        }

        // FULL SYNC: 1) Fetch singleEvents=true expanded window for exact recurring instances
        var fullEvents = await FetchExpandedWindowEventsAsync(accessToken, cal, windowStart, windowEnd, ct);
        ReplaceCalendarSyncedEvents(cache, cal.Id, fullEvents);

        // 2) Acquire fresh nextSyncToken for future lightweight incremental syncs
        string? freshToken = await AcquireNextSyncTokenAsync(accessToken, cal.Id, ct);
        if (!string.IsNullOrWhiteSpace(freshToken))
            cache.SyncTokens[cal.Id] = freshToken;
    }

    internal sealed record IncrementalEventDelta(
        string EventId,
        bool IsCancelled,
        CalendarEventItem? ParsedItem);

    private static async Task<(HttpStatusCode Status, string? NextSyncToken, List<IncrementalEventDelta> Deltas, bool TouchedRecurring)>
        PullIncrementalChangesAsync(
            string accessToken,
            CalendarSourceInfo cal,
            string syncToken,
            CancellationToken ct)
    {
        var deltas = new List<IncrementalEventDelta>();
        string? pageToken = null;
        string? nextSyncToken = null;
        bool touchedRecurring = false;

        do
        {
            string url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cal.Id)}/events" +
                         $"?syncToken={Uri.EscapeDataString(syncToken)}&showDeleted=true&maxResults=250";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await Http.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.Gone)
                return (HttpStatusCode.Gone, null, deltas, false);
            if (!resp.IsSuccessStatusCode)
                return (resp.StatusCode, null, deltas, false);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;

            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in items.EnumerateArray())
                {
                    string evId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(evId)) continue;

                    bool isCancelled = el.TryGetProperty("status", out var st) &&
                                       string.Equals(st.GetString(), "cancelled", StringComparison.OrdinalIgnoreCase);

                    if ((el.TryGetProperty("recurrence", out var rec) && rec.ValueKind == JsonValueKind.Array && rec.GetArrayLength() > 0) ||
                        (el.TryGetProperty("recurringEventId", out var recId) && !string.IsNullOrWhiteSpace(recId.GetString())))
                    {
                        touchedRecurring = true;
                    }

                    if (isCancelled)
                    {
                        deltas.Add(new IncrementalEventDelta(evId, IsCancelled: true, ParsedItem: null));
                    }
                    else
                    {
                        var parsed = ParseGoogleEventElement(el, cal);
                        if (parsed is not null)
                            deltas.Add(new IncrementalEventDelta(evId, IsCancelled: false, ParsedItem: parsed));
                    }
                }
            }

            pageToken = root.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
            if (root.TryGetProperty("nextSyncToken", out var nst) && !string.IsNullOrWhiteSpace(nst.GetString()))
                nextSyncToken = nst.GetString();
        }
        while (!string.IsNullOrWhiteSpace(pageToken));

        return (HttpStatusCode.OK, nextSyncToken, deltas, touchedRecurring);
    }

    private static async Task<string?> AcquireNextSyncTokenAsync(string accessToken, string calendarId, CancellationToken ct)
    {
        try
        {
            string? pageToken = null;
            int guard = 0;
            do
            {
                string url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(calendarId)}/events" +
                             "?maxResults=250&fields=nextPageToken,nextSyncToken";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                if (root.TryGetProperty("nextSyncToken", out var nst) && !string.IsNullOrWhiteSpace(nst.GetString()))
                    return nst.GetString();

                pageToken = root.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
            }
            while (!string.IsNullOrWhiteSpace(pageToken) && ++guard < 15);
        }
        catch { /* Non-fatal; will fall back to full sync next time */ }
        return null;
    }

    private static async Task<List<CalendarEventItem>> FetchExpandedWindowEventsAsync(
        string accessToken,
        CalendarSourceInfo cal,
        DateTime windowStartLocal,
        DateTime windowEndLocal,
        CancellationToken ct)
    {
        string timeMin = Uri.EscapeDataString(windowStartLocal.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        string timeMax = Uri.EscapeDataString(windowEndLocal.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

        var result = new List<CalendarEventItem>();
        string? pageToken = null;
        int guard = 0;

        do
        {
            string url =
                $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cal.Id)}/events" +
                $"?singleEvents=true&orderBy=startTime&maxResults=250&timeMin={timeMin}&timeMax={timeMax}";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) break;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;

            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in items.EnumerateArray())
                {
                    if (el.TryGetProperty("status", out var st) && st.GetString() == "cancelled")
                        continue;

                    var parsed = ParseGoogleEventElement(el, cal);
                    if (parsed is not null)
                        result.Add(parsed);
                }
            }

            pageToken = root.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
        }
        while (!string.IsNullOrWhiteSpace(pageToken) && ++guard < 8);

        return result;
    }

    private static CalendarEventItem? ParseGoogleEventElement(JsonElement el, CalendarSourceInfo cal)
    {
        if (!el.TryGetProperty("start", out var startObj)) return null;

        string eventId = el.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        string title = el.TryGetProperty("summary", out var sum) && !string.IsNullOrWhiteSpace(sum.GetString())
            ? sum.GetString()!.Trim()
            : "(Không có tiêu đề)";
        string description = el.TryGetProperty("description", out var desc) ? (desc.GetString() ?? "").Trim() : "";
        string location = el.TryGetProperty("location", out var loc) ? (loc.GetString() ?? "").Trim() : "";
        string htmlLink = el.TryGetProperty("htmlLink", out var link) ? (link.GetString() ?? "") : "";
        string colorId = el.TryGetProperty("colorId", out var cid) ? (cid.GetString() ?? "") : "";
        string recurringId = el.TryGetProperty("recurringEventId", out var recEl) ? (recEl.GetString() ?? "") : "";

        DateTime updatedUtc = DateTime.UtcNow;
        if (el.TryGetProperty("updated", out var updEl) && DateTimeOffset.TryParse(updEl.GetString(), out var updDto))
            updatedUtc = updDto.UtcDateTime;

        bool isAllDay = false;
        DateTime startLocal;
        DateTime endLocal;

        if (startObj.TryGetProperty("dateTime", out var sdt) && DateTimeOffset.TryParse(sdt.GetString(), out var sDto))
        {
            startLocal = sDto.LocalDateTime;
            endLocal = startLocal.AddHours(1);
            if (el.TryGetProperty("end", out var endObj) &&
                endObj.TryGetProperty("dateTime", out var edt) &&
                DateTimeOffset.TryParse(edt.GetString(), out var eDto))
            {
                endLocal = eDto.LocalDateTime;
            }
        }
        else if (startObj.TryGetProperty("date", out var sd) &&
                 DateTime.TryParseExact(sd.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sDate))
        {
            isAllDay = true;
            startLocal = sDate.Date;
            endLocal = startLocal.AddDays(1);
            if (el.TryGetProperty("end", out var endObj) &&
                endObj.TryGetProperty("date", out var ed) &&
                DateTime.TryParseExact(ed.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var eDate))
            {
                endLocal = eDate.Date;
            }
        }
        else
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(htmlLink))
            htmlLink = BuildGoogleDayLink(startLocal);

        return new CalendarEventItem
        {
            Id = $"{cal.Id}:{eventId}",
            CalendarId = cal.Id,
            EventId = eventId,
            Title = title,
            Description = description,
            StartLocal = startLocal,
            EndLocal = endLocal,
            IsAllDay = isAllDay,
            Location = location,
            ColorId = colorId,
            ColorHex = !string.IsNullOrWhiteSpace(colorId) ? MapGoogleColorId(colorId, cal.BackgroundColor) : cal.BackgroundColor,
            HtmlLink = htmlLink,
            CalendarName = cal.Summary,
            UpdatedUtc = updatedUtc,
            RecurringEventId = recurringId,
            CanEdit = cal.CanWrite,
            IsPendingSync = false
        };
    }

    /// <summary>
    /// Last-Write-Wins conflict resolution comparing Google's updated timestamp vs local updated timestamp.
    /// </summary>
    internal static void ApplyIncrementalDeltaWithConflictResolution(
        CalendarCacheData cache,
        string calendarId,
        List<IncrementalEventDelta> deltas)
    {
        foreach (var d in deltas)
        {
            if (d.IsCancelled)
            {
                cache.Events.RemoveAll(e =>
                    e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) &&
                    (e.EventId.Equals(d.EventId, StringComparison.Ordinal) ||
                     e.RecurringEventId.Equals(d.EventId, StringComparison.Ordinal)));
                continue;
            }

            if (d.ParsedItem is null) continue;
            var incoming = d.ParsedItem;

            int existingIdx = cache.Events.FindIndex(e =>
                e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) &&
                e.EventId.Equals(incoming.EventId, StringComparison.Ordinal));

            if (existingIdx >= 0)
            {
                var local = cache.Events[existingIdx];
                // Last-write-wins: prefer newer updated timestamp (and always trust Google if local isn't pending)
                if (!local.IsPendingSync || incoming.UpdatedUtc >= local.UpdatedUtc)
                {
                    cache.Events[existingIdx] = incoming;
                }
            }
            else
            {
                cache.Events.Add(incoming);
            }
        }
    }

    private static void ReplaceCalendarSyncedEvents(CalendarCacheData cache, string calendarId, List<CalendarEventItem> freshFromGoogle)
    {
        // Preserve any unsynced local pending items for this calendar (last-write-wins if conflict)
        var pendingLocal = cache.Events
            .Where(e => e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) && e.IsPendingSync)
            .ToList();

        cache.Events.RemoveAll(e => e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase));
        cache.Events.AddRange(freshFromGoogle);

        foreach (var p in pendingLocal)
        {
            int idx = cache.Events.FindIndex(e =>
                e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) &&
                e.EventId.Equals(p.EventId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                // Last-write-wins: only keep local pending edit if newer than Google's version
                if (p.UpdatedUtc > cache.Events[idx].UpdatedUtc)
                    cache.Events[idx] = p;
            }
            else
            {
                cache.Events.Add(p);
            }
        }
    }

    private static void ReplaceEventInCache(string oldEventId, string calendarId, CalendarEventItem replacement)
    {
        var cache = LoadCache();
        ReplaceEventInCacheList(cache.Events, oldEventId, calendarId, replacement);
        SortEventsInPlace(cache.Events);
        cache.LastSyncedLocal = DateTime.Now;
        cache.LastSyncOffline = GetPendingOfflineOpCount() > 0;
        SaveCache(cache);
    }

    private static void ReplaceEventInCacheList(List<CalendarEventItem> list, string oldEventId, string calendarId, CalendarEventItem replacement)
    {
        list.RemoveAll(e =>
            e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) &&
            (e.EventId.Equals(oldEventId, StringComparison.Ordinal) ||
             e.EventId.Equals(replacement.EventId, StringComparison.Ordinal)));
        list.Add(replacement);
    }

    private static void UpsertEventInCache(CalendarCacheData cache, CalendarEventItem item)
    {
        int idx = cache.Events.FindIndex(e =>
            e.CalendarId.Equals(item.CalendarId, StringComparison.OrdinalIgnoreCase) &&
            e.EventId.Equals(item.EventId, StringComparison.Ordinal));
        if (idx >= 0) cache.Events[idx] = item;
        else cache.Events.Add(item);
        SortEventsInPlace(cache.Events);
    }

    private static void RemoveEventFromCache(string calendarId, string eventId)
    {
        var cache = LoadCache();
        cache.Events.RemoveAll(e =>
            e.CalendarId.Equals(calendarId, StringComparison.OrdinalIgnoreCase) &&
            e.EventId.Equals(eventId, StringComparison.Ordinal));
        SaveCache(cache);
    }

    private static void MarkCacheOffline(bool isOffline)
    {
        var cache = LoadCache();
        cache.LastSyncOffline = isOffline;
        SaveCache(cache);
    }

    private static void SortEventsInPlace(List<CalendarEventItem> events)
    {
        events.Sort((a, b) =>
        {
            int cmp = a.StartLocal.CompareTo(b.StartLocal);
            if (cmp != 0) return cmp;
            return (a.IsAllDay ? 0 : 1).CompareTo(b.IsAllDay ? 0 : 1);
        });
    }

    // =========================================================================
    // 4. RFC 5545 ICAL (.ICS) PARSER (TZID, RRULE, EXDATE, DURATION)
    // =========================================================================
    private static async Task<List<CalendarEventItem>> FetchIcalEventsAsync(
        string icsSource,
        DateTime windowStart,
        DateTime windowEnd,
        string defaultCalendarColor,
        CancellationToken ct)
    {
        if (icsSource.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
            icsSource = "https://" + icsSource["webcal://".Length..];

        string rawIcs = File.Exists(icsSource)
            ? await File.ReadAllTextAsync(icsSource, ct)
            : await Http.GetStringAsync(icsSource, ct);

        return ParseIcalContent(rawIcs, windowStart, windowEnd, defaultCalendarColor);
    }

    public static List<CalendarEventItem> ParseIcalContent(
        string rawIcs,
        DateTime windowStart,
        DateTime windowEnd,
        string? defaultCalendarColor = null)
    {
        var results = new List<CalendarEventItem>();
        if (string.IsNullOrWhiteSpace(rawIcs)) return results;

        var unfolded = new List<string>();
        string[] rawLines = rawIcs.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (string line in rawLines)
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && unfolded.Count > 0)
                unfolded[^1] += line[1..];
            else
                unfolded.Add(line);
        }

        bool inEvent = false;
        string uid = "", summary = "", location = "", url = "", status = "", rrule = "";
        DateTime? dtStart = null, dtEnd = null;
        TimeSpan? durationProp = null;
        bool isAllDay = false;
        var exDates = new HashSet<DateTime>();

        foreach (string line in unfolded)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                uid = Guid.NewGuid().ToString("N");
                summary = "(Không có tiêu đề)";
                location = "";
                url = "";
                status = "";
                rrule = "";
                dtStart = null;
                dtEnd = null;
                durationProp = null;
                isAllDay = false;
                exDates.Clear();
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = false;
                if (dtStart.HasValue && !status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
                {
                    DateTime start = dtStart.Value;
                    DateTime end = dtEnd
                        ?? (durationProp.HasValue ? start + durationProp.Value : (isAllDay ? start.AddDays(1) : start.AddHours(1)));
                    if (end < start) end = start.AddHours(1);
                    TimeSpan duration = end - start;

                    string color = !string.IsNullOrWhiteSpace(defaultCalendarColor)
                        ? defaultCalendarColor
                        : PickAccentColorForTitle(summary);

                    if (!string.IsNullOrWhiteSpace(rrule))
                    {
                        foreach (DateTime occStart in ExpandSimpleRRule(start, rrule, windowStart, windowEnd))
                        {
                            if (exDates.Contains(occStart.Date) || exDates.Contains(occStart))
                                continue;

                            string occId = $"{uid}_{occStart:yyyyMMddHHmm}";
                            results.Add(new CalendarEventItem
                            {
                                Id = occId,
                                CalendarId = "ical",
                                EventId = occId,
                                Title = summary,
                                StartLocal = occStart,
                                EndLocal = occStart + duration,
                                IsAllDay = isAllDay,
                                Location = location,
                                ColorHex = color,
                                HtmlLink = !string.IsNullOrWhiteSpace(url) ? url : BuildGoogleDayLink(occStart)
                            });
                        }
                    }
                    else if (end >= windowStart && start <= windowEnd)
                    {
                        results.Add(new CalendarEventItem
                        {
                            Id = uid,
                            CalendarId = "ical",
                            EventId = uid,
                            Title = summary,
                            StartLocal = start,
                            EndLocal = end,
                            IsAllDay = isAllDay,
                            Location = location,
                            ColorHex = color,
                            HtmlLink = !string.IsNullOrWhiteSpace(url) ? url : BuildGoogleDayLink(start)
                        });
                    }
                }
                continue;
            }

            if (!inEvent) continue;

            int colonIdx = line.IndexOf(':');
            if (colonIdx <= 0) continue;

            string keyPart = line[..colonIdx];
            string valPart = line[(colonIdx + 1)..];
            int semiIdx = keyPart.IndexOf(';');
            string propName = (semiIdx >= 0 ? keyPart[..semiIdx] : keyPart).ToUpperInvariant();
            string propParams = semiIdx >= 0 ? keyPart[(semiIdx + 1)..] : string.Empty;

            switch (propName)
            {
                case "UID": uid = valPart.Trim(); break;
                case "SUMMARY":
                    string s = UnescapeIcalText(valPart).Trim();
                    if (!string.IsNullOrEmpty(s)) summary = s;
                    break;
                case "LOCATION": location = UnescapeIcalText(valPart).Trim(); break;
                case "URL": url = valPart.Trim(); break;
                case "STATUS": status = valPart.Trim(); break;
                case "RRULE": rrule = valPart.Trim(); break;
                case "DURATION":
                    if (TryParseIcalDuration(valPart, out var parsedDur)) durationProp = parsedDur;
                    break;
                case "EXDATE":
                    foreach (string exItem in valPart.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (TryParseIcalDateTime(exItem, propParams, out var exDt, out bool exAllDay))
                            exDates.Add(exAllDay ? exDt.Date : exDt);
                    }
                    break;
                case "DTSTART":
                    if (TryParseIcalDateTime(valPart, propParams, out DateTime parsedStart, out bool startAllDay))
                    {
                        dtStart = parsedStart;
                        isAllDay = startAllDay;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcalDateTime(valPart, propParams, out DateTime parsedEnd, out _))
                        dtEnd = parsedEnd;
                    break;
            }
        }

        return results;
    }

    private static IEnumerable<DateTime> ExpandSimpleRRule(DateTime seedStart, string rrule, DateTime windowStart, DateTime windowEnd)
    {
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0) rules[part[..eq]] = part[(eq + 1)..];
        }

        if (!rules.TryGetValue("FREQ", out string? freq))
        {
            if (seedStart >= windowStart && seedStart <= windowEnd)
                yield return seedStart;
            yield break;
        }

        int interval = (rules.TryGetValue("INTERVAL", out string? ivStr) && int.TryParse(ivStr, out int iv) && iv > 0) ? iv : 1;
        int maxCount = (rules.TryGetValue("COUNT", out string? cntStr) && int.TryParse(cntStr, out int cnt) && cnt > 0) ? cnt : 450;
        DateTime until = windowEnd;
        if (rules.TryGetValue("UNTIL", out string? untilStr) && TryParseIcalDateTime(untilStr, "", out DateTime parsedUntil, out _))
        {
            if (parsedUntil < until) until = parsedUntil;
        }

        HashSet<DayOfWeek>? byDays = null;
        if (rules.TryGetValue("BYDAY", out string? byDayStr))
        {
            byDays = [];
            foreach (string token in byDayStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string d2 = token.Length >= 2 ? token[^2..].ToUpperInvariant() : token.ToUpperInvariant();
                DayOfWeek? dow = d2 switch
                {
                    "MO" => DayOfWeek.Monday,
                    "TU" => DayOfWeek.Tuesday,
                    "WE" => DayOfWeek.Wednesday,
                    "TH" => DayOfWeek.Thursday,
                    "FR" => DayOfWeek.Friday,
                    "SA" => DayOfWeek.Saturday,
                    "SU" => DayOfWeek.Sunday,
                    _ => null
                };
                if (dow.HasValue) byDays.Add(dow.Value);
            }
        }

        int emitted = 0;
        DateTime cur = seedStart;

        if (freq.Equals("WEEKLY", StringComparison.OrdinalIgnoreCase) && byDays is { Count: > 0 })
        {
            DateTime weekBase = seedStart.Date;
            int guard = 0;
            while (weekBase <= until && emitted < maxCount && guard++ < 600)
            {
                for (int d = 0; d < 7; d++)
                {
                    DateTime candidate = weekBase.AddDays(d).Add(seedStart.TimeOfDay);
                    if (candidate < seedStart || candidate > until) continue;
                    if (!byDays.Contains(candidate.DayOfWeek)) continue;

                    emitted++;
                    if (candidate >= windowStart && candidate <= windowEnd)
                        yield return candidate;
                    if (emitted >= maxCount) yield break;
                }
                weekBase = weekBase.AddDays(7 * interval);
            }
            yield break;
        }

        int safety = 0;
        while (cur <= until && emitted < maxCount && safety++ < 900)
        {
            emitted++;
            if (cur >= windowStart && cur <= windowEnd)
                yield return cur;

            cur = freq.ToUpperInvariant() switch
            {
                "DAILY" => cur.AddDays(interval),
                "WEEKLY" => cur.AddDays(7 * interval),
                "MONTHLY" => cur.AddMonths(interval),
                "YEARLY" => cur.AddYears(interval),
                _ => until.AddDays(1)
            };
        }
    }

    private static bool TryParseIcalDuration(string rawVal, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        var m = Regex.Match(rawVal.Trim(), @"^P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;

        int weeks = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        int days = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        int hours = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        int mins = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
        int secs = m.Groups[5].Success ? int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) : 0;

        duration = new TimeSpan(weeks * 7 + days, hours, mins, secs);
        return duration > TimeSpan.Zero;
    }

    private static bool TryParseIcalDateTime(string rawVal, string propParams, out DateTime localDt, out bool isAllDay)
    {
        localDt = DateTime.MinValue;
        isAllDay = false;
        string val = rawVal.Trim();

        if (propParams.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) || val.Length == 8)
        {
            if (DateTime.TryParseExact(val[..Math.Min(8, val.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                localDt = d.Date;
                isAllDay = true;
                return true;
            }
        }

        bool isUtc = val.EndsWith('Z') || val.EndsWith('z');
        string clean = isUtc ? val[..^1] : val;

        string[] formats = ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"];
        if (DateTime.TryParseExact(clean, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            if (isUtc)
            {
                localDt = DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime();
                return true;
            }

            string? tzid = ExtractParamValue(propParams, "TZID");
            if (!string.IsNullOrWhiteSpace(tzid) && TimeZoneInfo.TryFindSystemTimeZoneById(tzid.Trim('"'), out var srcTz))
            {
                localDt = TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), srcTz, TimeZoneInfo.Local);
                return true;
            }

            localDt = DateTime.SpecifyKind(dt, DateTimeKind.Local);
            return true;
        }

        return false;
    }

    private static string? ExtractParamValue(string propParams, string paramName)
    {
        if (string.IsNullOrWhiteSpace(propParams)) return null;
        foreach (string part in propParams.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(paramName, StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..];
        }
        return null;
    }

    private static string UnescapeIcalText(string text) =>
        text.Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");

    private static string BuildGoogleDayLink(DateTime dt) =>
        $"https://calendar.google.com/calendar/u/0/r/day/{dt.Year}/{dt.Month}/{dt.Day}";

    public static string MapGoogleColorId(string colorId, string fallbackHex) => colorId switch
    {
        "1" => "#A78BFA",
        "2" => "#34D399",
        "3" => "#C084FC",
        "4" => "#FB7185",
        "5" => "#FBBF24",
        "6" => "#FB923C",
        "7" => "#38BDF8",
        "8" => "#94A3B8",
        "9" => "#60A5FA",
        "10" => "#4ADE80",
        "11" => "#F87171",
        _ => fallbackHex
    };

    private static string PickAccentColorForTitle(string title)
    {
        int hash = Math.Abs((title ?? "").GetHashCode());
        return LiquidAccentColors[hash % LiquidAccentColors.Length];
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string trimmed = query.TrimStart('?');
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
                dict[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return dict;
    }

    private static string ExtractJsonError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error_description", out var desc))
                return desc.GetString() ?? json;
            if (doc.RootElement.TryGetProperty("error", out var err))
                return err.ToString();
        }
        catch { }
        return json.Length > 120 ? json[..120] : json;
    }

    private static async Task WriteLoopbackHtmlAsync(NetworkStream stream, string heading, string detail)
    {
        string html =
            "<!DOCTYPE html><html><head><meta charset='utf-8'><title>Liquid Calendar</title>" +
            "<style>body{margin:0;height:100vh;display:flex;align-items:center;justify-content:center;" +
            "background:radial-gradient(circle at 30% 20%,#172554,#090d16);color:#f8fafc;font-family:'Segoe UI',sans-serif;}" +
            ".card{padding:32px 40px;border-radius:24px;background:rgba(255,255,255,0.08);border:1px solid rgba(255,255,255,0.35);" +
            "box-shadow:0 20px 50px rgba(0,0,0,0.45);text-align:center;max-width:420px;}" +
            "h2{margin:0 0 10px;color:#7dd3fc;}p{margin:0;color:#cbd5e1;font-size:14px;line-height:1.5;}</style></head>" +
            $"<body><div class='card'><h2>{heading}</h2><p>{detail}</p></div></body></html>";

        byte[] bodyBytes = Encoding.UTF8.GetBytes(html);
        string header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);

        await stream.WriteAsync(headerBytes);
        await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
    }
}
