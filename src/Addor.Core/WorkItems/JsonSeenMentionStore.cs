using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Addor.Core.WorkItems;

/// <summary>
/// Persists seen work item mention keys in a local JSON file with atomic replacement,
/// bounded retention, and corrupt-file recovery.
/// </summary>
public sealed class JsonSeenMentionStore : ISeenMentionStore
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultMaxRetainedEntries = 2000;
    public static readonly TimeSpan DefaultMaxRetentionAge = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _syncRoot = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxRetainedEntries;
    private readonly TimeSpan _maxRetentionAge;
    private readonly ILogger<JsonSeenMentionStore>? _logger;
    private readonly Dictionary<string, EntryState> _entries = new(StringComparer.OrdinalIgnoreCase);

    private bool _hasLoaded;
    private bool _isInitialized;
    private long _nextSequence;

    public JsonSeenMentionStore(
        string stateFilePath,
        TimeProvider? timeProvider = null,
        int maxRetainedEntries = DefaultMaxRetainedEntries,
        TimeSpan? maxRetentionAge = null,
        ILogger<JsonSeenMentionStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            throw new ArgumentException("State file path cannot be null or whitespace.", nameof(stateFilePath));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetainedEntries, 1);

        if (maxRetentionAge is not null && maxRetentionAge.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRetentionAge),
                maxRetentionAge,
                "Maximum retention age must be positive.");
        }

        StateFilePath = stateFilePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxRetainedEntries = maxRetainedEntries;
        _maxRetentionAge = maxRetentionAge ?? DefaultMaxRetentionAge;
        _logger = logger;
    }

    public string StateFilePath { get; }

    public bool IsInitialized
    {
        get
        {
            lock (_syncRoot)
            {
                EnsureLoadedLocked();
                return _isInitialized;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_syncRoot)
            {
                EnsureLoadedLocked();
                return _entries.Count;
            }
        }
    }

    public void Load()
    {
        lock (_syncRoot)
        {
            LoadLocked();
        }
    }

    public bool IsSeen(string mentionKey)
    {
        if (string.IsNullOrWhiteSpace(mentionKey))
        {
            return false;
        }

        var normalizedKey = mentionKey.Trim();
        lock (_syncRoot)
        {
            EnsureLoadedLocked();
            PruneLocked(_timeProvider.GetUtcNow());
            return _entries.ContainsKey(normalizedKey);
        }
    }

    public IReadOnlyList<string> FilterUnseen(IEnumerable<string> mentionKeys)
    {
        ArgumentNullException.ThrowIfNull(mentionKeys);

        lock (_syncRoot)
        {
            EnsureLoadedLocked();
            PruneLocked(_timeProvider.GetUtcNow());

            var unseen = new List<string>();
            var batchSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in mentionKeys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var trimmed = key.Trim();
                if (_entries.ContainsKey(trimmed) || !batchSeen.Add(trimmed))
                {
                    continue;
                }

                unseen.Add(trimmed);
            }

            return unseen;
        }
    }

    public bool MarkSeen(string mentionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mentionKey);

        return MarkSeen([mentionKey]) > 0;
    }

    public int MarkSeen(IEnumerable<string> mentionKeys)
    {
        ArgumentNullException.ThrowIfNull(mentionKeys);

        lock (_syncRoot)
        {
            EnsureLoadedLocked();

            var now = _timeProvider.GetUtcNow();
            var prunedBefore = PruneLocked(now);
            var wasInitialized = _isInitialized;
            var addedCount = 0;

            foreach (var key in mentionKeys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                var trimmed = key.Trim();
                if (_entries.ContainsKey(trimmed))
                {
                    continue;
                }

                _entries[trimmed] = new EntryState(trimmed, now, _nextSequence++);
                addedCount++;
            }

            _isInitialized = true;
            var prunedAfter = PruneLocked(now);

            if (!wasInitialized || addedCount > 0 || prunedBefore > 0 || prunedAfter > 0)
            {
                WriteAtomicallyLocked();
            }

            return addedCount;
        }
    }

    public void MarkInitialized()
    {
        lock (_syncRoot)
        {
            EnsureLoadedLocked();

            var now = _timeProvider.GetUtcNow();
            var prunedCount = PruneLocked(now);
            var wasInitialized = _isInitialized;
            _isInitialized = true;

            if (!wasInitialized || prunedCount > 0 || !File.Exists(StateFilePath))
            {
                WriteAtomicallyLocked();
            }
        }
    }

    private void EnsureLoadedLocked()
    {
        if (!_hasLoaded)
        {
            LoadLocked();
        }
    }

    private void LoadLocked()
    {
        _entries.Clear();
        _isInitialized = false;
        _nextSequence = 0;

        if (!File.Exists(StateFilePath))
        {
            _hasLoaded = true;
            return;
        }

        SeenMentionStateDocument? deserialized;
        try
        {
            var json = File.ReadAllText(StateFilePath);
            deserialized = JsonSerializer.Deserialize<SeenMentionStateDocument>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            RecoverCorruptFileLocked($"invalid JSON ({ex.Message})", ex);
            return;
        }

        if (deserialized is null)
        {
            RecoverCorruptFileLocked("state file deserialized to null");
            return;
        }

        if (deserialized.SchemaVersion <= 0 || deserialized.SchemaVersion > CurrentSchemaVersion)
        {
            RecoverCorruptFileLocked($"unsupported schemaVersion {deserialized.SchemaVersion}");
            return;
        }

        if (deserialized.Entries is null)
        {
            RecoverCorruptFileLocked("missing entries array");
            return;
        }

        foreach (var entry in deserialized.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            var trimmedKey = entry.Key.Trim();
            if (_entries.TryGetValue(trimmedKey, out var existing))
            {
                if (entry.SeenAtUtc >= existing.SeenAtUtc)
                {
                    _entries[trimmedKey] = new EntryState(trimmedKey, entry.SeenAtUtc, _nextSequence++);
                }
            }
            else
            {
                _entries[trimmedKey] = new EntryState(trimmedKey, entry.SeenAtUtc, _nextSequence++);
            }
        }

        _isInitialized = deserialized.Initialized;
        PruneLocked(_timeProvider.GetUtcNow());
        _hasLoaded = true;
    }

    private void RecoverCorruptFileLocked(string reason, Exception? exception = null)
    {
        var backupPath = BackupCorruptFile(reason);
        if (exception is not null)
        {
            _logger?.LogWarning(
                exception,
                "Seen-mention state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to uninitialized.",
                StateFilePath,
                reason,
                backupPath);
        }
        else
        {
            _logger?.LogWarning(
                "Seen-mention state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to uninitialized.",
                StateFilePath,
                reason,
                backupPath);
        }

        _entries.Clear();
        _isInitialized = false;
        _nextSequence = 0;
        _hasLoaded = true;
    }

    private int PruneLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        var expiredKeys = new List<string>();
        foreach (var kvp in _entries)
        {
            if (now - kvp.Value.SeenAtUtc > _maxRetentionAge)
            {
                expiredKeys.Add(kvp.Key);
            }
        }

        foreach (var key in expiredKeys)
        {
            if (_entries.Remove(key))
            {
                removed++;
            }
        }

        if (_entries.Count > _maxRetainedEntries)
        {
            var excess = _entries.Count - _maxRetainedEntries;
            var oldest = _entries.Values
                .OrderBy(e => e.SeenAtUtc)
                .ThenBy(e => e.Sequence)
                .Take(excess)
                .Select(e => e.Key)
                .ToList();

            foreach (var key in oldest)
            {
                if (_entries.Remove(key))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    private string BackupCorruptFile(string reason)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backupPath = $"{StateFilePath}.corrupt.{timestamp}.bak";
        if (File.Exists(backupPath))
        {
            backupPath = $"{StateFilePath}.corrupt.{timestamp}.{Guid.NewGuid():N}.bak";
        }

        try
        {
            File.Move(StateFilePath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to back up corrupt seen-mention state file {StateFilePath} ({Reason}) to {BackupPath}.",
                StateFilePath,
                reason,
                backupPath);
        }

        return backupPath;
    }

    private void WriteAtomicallyLocked()
    {
        var dir = Path.GetDirectoryName(StateFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var targetDirectory = string.IsNullOrEmpty(dir) ? "." : dir;
        var tempPath = Path.Combine(
            targetDirectory,
            $"{Path.GetFileName(StateFilePath)}.{Guid.NewGuid():N}.tmp");

        var document = new SeenMentionStateDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            Initialized = _isInitialized,
            Entries = _entries.Values
                .OrderBy(e => e.SeenAtUtc)
                .ThenBy(e => e.Sequence)
                .Select(e => new SeenMentionEntry
                {
                    Key = e.Key,
                    SeenAtUtc = e.SeenAtUtc
                })
                .ToList()
        };

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, StateFilePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file before rethrowing.
                }
            }

            throw;
        }
    }

    private readonly record struct EntryState(string Key, DateTimeOffset SeenAtUtc, long Sequence);

    private sealed class SeenMentionStateDocument
    {
        public int SchemaVersion { get; set; }
        public bool Initialized { get; set; }
        public List<SeenMentionEntry>? Entries { get; set; }
    }

    private sealed class SeenMentionEntry
    {
        public string Key { get; set; } = string.Empty;
        public DateTimeOffset SeenAtUtc { get; set; }
    }
}
