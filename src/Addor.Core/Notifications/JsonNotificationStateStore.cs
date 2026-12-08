using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Persists notification history and read/snooze state in a local JSON file with atomic writes,
/// bounded retention, and corrupt-file recovery.
/// </summary>
public sealed class JsonNotificationStateStore : INotificationStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultMaxRetainedEntries = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _syncRoot = new();
    private readonly int _maxRetainedEntries;
    private readonly ILogger<JsonNotificationStateStore>? _logger;

    public JsonNotificationStateStore(
        string stateFilePath,
        int maxRetainedEntries = DefaultMaxRetainedEntries,
        ILogger<JsonNotificationStateStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            throw new ArgumentException("State file path cannot be null or whitespace.", nameof(stateFilePath));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetainedEntries, 1);

        StateFilePath = stateFilePath;
        _maxRetainedEntries = maxRetainedEntries;
        _logger = logger;
    }

    public string StateFilePath { get; }

    public IReadOnlyList<NotificationStateEntry> Load()
    {
        lock (_syncRoot)
        {
            if (!File.Exists(StateFilePath))
            {
                return [];
            }

            NotificationStateDocument? deserialized;
            try
            {
                var json = File.ReadAllText(StateFilePath);
                deserialized = JsonSerializer.Deserialize<NotificationStateDocument>(json, SerializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                RecoverCorruptFileLocked($"invalid JSON ({ex.Message})", ex);
                return [];
            }

            if (deserialized is null)
            {
                RecoverCorruptFileLocked("state file deserialized to null");
                return [];
            }

            if (deserialized.SchemaVersion <= 0 || deserialized.SchemaVersion > CurrentSchemaVersion)
            {
                RecoverCorruptFileLocked($"unsupported schemaVersion {deserialized.SchemaVersion}");
                return [];
            }

            if (deserialized.Entries is null)
            {
                RecoverCorruptFileLocked("missing entries array");
                return [];
            }

            return NormalizeAndBoundEntries(deserialized.Entries);
        }
    }

    public void Save(IReadOnlyList<NotificationStateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var bounded = NormalizeAndBoundEntries(entries);

        lock (_syncRoot)
        {
            WriteAtomicallyLocked(bounded);
        }
    }

    private List<NotificationStateEntry> NormalizeAndBoundEntries(IEnumerable<NotificationStateEntry> entries)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<NotificationStateEntry>();

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id))
            {
                continue;
            }

            var trimmedId = entry.Id.Trim();
            if (!seenIds.Add(trimmedId))
            {
                continue;
            }

            var normalizedTags = NormalizeTags(entry.Tags);
            var updatedEntry = trimmedId == entry.Id
                ? entry
                : entry with { Id = trimmedId };

            if (!ReferenceEquals(normalizedTags, entry.Tags))
            {
                updatedEntry = updatedEntry with { Tags = normalizedTags };
            }

            normalized.Add(updatedEntry);
        }

        if (normalized.Count <= _maxRetainedEntries)
        {
            return normalized;
        }

        return normalized
            .OrderByDescending(e => e.ReceivedAtUtc)
            .ThenByDescending(e => e.MentionedAtUtc)
            .Take(_maxRetainedEntries)
            .ToList();
    }

    private static IReadOnlyList<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(tags.Count);
        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            var trimmed = tag.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result.Count == 0 ? [] : result;
    }

    private void RecoverCorruptFileLocked(string reason, Exception? exception = null)
    {
        var backupPath = BackupCorruptFile(reason);
        if (exception is not null)
        {
            _logger?.LogWarning(
                exception,
                "Notification state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to empty.",
                StateFilePath,
                reason,
                backupPath);
        }
        else
        {
            _logger?.LogWarning(
                "Notification state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to empty.",
                StateFilePath,
                reason,
                backupPath);
        }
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
                "Failed to back up corrupt notification state file {StateFilePath} ({Reason}) to {BackupPath}.",
                StateFilePath,
                reason,
                backupPath);
        }

        return backupPath;
    }

    private void WriteAtomicallyLocked(List<NotificationStateEntry> entries)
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

        var document = new NotificationStateDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            Entries = entries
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

    private sealed class NotificationStateDocument
    {
        public int SchemaVersion { get; set; }
        public List<NotificationStateEntry>? Entries { get; set; }
    }
}
