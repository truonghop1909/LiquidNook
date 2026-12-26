using System.IO;
using System.Text.Json;

namespace LiquidNook;

internal static class StorageService
{
    private static readonly object StateLock = new();
    private static readonly object FileIoLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static string? _lastQueuedJson;
    private static string? _lastWrittenJson;
    private static string? _pendingJson;
    private static bool _writerActive;

    private static string StateDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidNook");

    public static string StateFilePath => Path.Combine(StateDir, "state.json");
    private static string BackupFilePath => Path.Combine(StateDir, "state.json.bak");

    public static WidgetState Load()
    {
        lock (FileIoLock)
        {
            if (TryLoadFromFile(StateFilePath, out var primary, out string? primaryJson))
            {
                lock (StateLock)
                {
                    _lastQueuedJson = primaryJson;
                    _lastWrittenJson = primaryJson;
                }
                return primary;
            }

            // Automatic recovery from backup if primary file was interrupted during power loss/shutdown
            if (TryLoadFromFile(BackupFilePath, out var backup, out string? backupJson))
            {
                lock (StateLock)
                {
                    _lastQueuedJson = backupJson;
                    _lastWrittenJson = backupJson;
                }
                return backup;
            }

            return new WidgetState();
        }
    }

    private static bool TryLoadFromFile(string path, out WidgetState state, out string? rawJson)
    {
        state = new WidgetState();
        rawJson = null;
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonSerializer.Deserialize<WidgetState>(json, JsonOptions);
                    if (loaded is not null)
                    {
                        state = loaded;
                        rawJson = json;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Fall through to backup or default state
        }
        return false;
    }

    internal static bool SuppressProfileSnapshot { get; set; }

    /// <summary>
    /// Non-blocking, change-deduplicated, latest-wins async atomic save so dragging widgets,
    /// editing notes, or toggling settings never stalls the UI thread or rewrites unchanged data.
    /// </summary>
    public static void Save(WidgetState state)
    {
        string json;
        lock (StateLock)
        {
            try
            {
                if (!SuppressProfileSnapshot)
                    state.SnapshotIntoActiveProfile();

                json = JsonSerializer.Serialize(state, JsonOptions);
            }
            catch
            {
                return;
            }

            // Skip disk I/O completely when serialized state is identical to last queued/written state
            if (string.Equals(json, _lastQueuedJson, StringComparison.Ordinal))
                return;

            _lastQueuedJson = json;
            _pendingJson = json;

            if (_writerActive)
                return;

            _writerActive = true;
        }

        _ = Task.Run(DrainPendingWrites);
    }

    /// <summary>
    /// Synchronous atomic flush used strictly during application shutdown/session-ending so the
    /// final layout and notes are guaranteed on disk before process termination.
    /// </summary>
    public static void SaveSync(WidgetState state)
    {
        string json;
        lock (StateLock)
        {
            try
            {
                if (!SuppressProfileSnapshot)
                    state.SnapshotIntoActiveProfile();

                json = JsonSerializer.Serialize(state, JsonOptions);
            }
            catch
            {
                return;
            }

            _lastQueuedJson = json;
            _pendingJson = null;
        }

        lock (FileIoLock)
        {
            if (string.Equals(json, _lastWrittenJson, StringComparison.Ordinal))
                return;

            WriteAtomic(json, flushToDisk: true);
        }
    }

    private static void DrainPendingWrites()
    {
        while (true)
        {
            string? nextJson;
            lock (StateLock)
            {
                nextJson = _pendingJson;
                _pendingJson = null;
                if (nextJson is null)
                {
                    _writerActive = false;
                    return;
                }
            }

            lock (FileIoLock)
            {
                if (!string.Equals(nextJson, _lastWrittenJson, StringComparison.Ordinal))
                {
                    WriteAtomic(nextJson, flushToDisk: false);
                }
            }
        }
    }

    private static void WriteAtomic(string json, bool flushToDisk)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            string tempPath = StateFilePath + ".tmp";

            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs))
            {
                sw.Write(json);
                sw.Flush();
                if (flushToDisk)
                    fs.Flush(flushToDisk: true);
            }

            if (File.Exists(StateFilePath))
            {
                try { File.Copy(StateFilePath, BackupFilePath, overwrite: true); } catch { }
            }

            File.Move(tempPath, StateFilePath, overwrite: true);
            _lastWrittenJson = json;
        }
        catch
        {
            // Non-fatal if disk is temporarily locked
        }
    }
}
