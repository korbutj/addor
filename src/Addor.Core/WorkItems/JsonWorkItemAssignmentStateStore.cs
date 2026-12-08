using System.IO;
using System.Text.Json;
using Addor.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Addor.Core.WorkItems;

/// <summary>
/// Persists tracked assigned-to-me work item snapshots and emitted assignment alert keys
/// in a local JSON file with atomic replacement, first-run silent seeding, corrupt-file recovery,
/// bounce-back detection, and <c>$top=200</c> eviction protection.
/// </summary>
public sealed class JsonWorkItemAssignmentStateStore : IWorkItemAssignmentStateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultMaxRetainedAlertKeys = 2000;
    public static readonly TimeSpan DefaultMaxAlertKeyRetentionAge = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _syncRoot = new();
    private readonly TimeProvider _timeProvider;
    private readonly int _maxRetainedAlertKeys;
    private readonly TimeSpan _maxAlertKeyRetentionAge;
    private readonly ILogger<JsonWorkItemAssignmentStateStore>? _logger;
    private readonly Dictionary<int, WorkItemAssignmentSnapshot> _assignedItems = [];
    private readonly Dictionary<string, AlertKeyEntryState> _emittedAlertKeys = new(StringComparer.OrdinalIgnoreCase);

    private bool _hasLoaded;
    private bool _isInitialized;
    private long _nextSequence;

    public JsonWorkItemAssignmentStateStore(
        string stateFilePath,
        TimeProvider? timeProvider = null,
        int maxRetainedAlertKeys = DefaultMaxRetainedAlertKeys,
        TimeSpan? maxAlertKeyRetentionAge = null,
        ILogger<JsonWorkItemAssignmentStateStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            throw new ArgumentException("State file path cannot be null or whitespace.", nameof(stateFilePath));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetainedAlertKeys, 1);

        if (maxAlertKeyRetentionAge is not null && maxAlertKeyRetentionAge.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxAlertKeyRetentionAge),
                maxAlertKeyRetentionAge,
                "Maximum retention age must be positive.");
        }

        StateFilePath = stateFilePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxRetainedAlertKeys = maxRetainedAlertKeys;
        _maxAlertKeyRetentionAge = maxAlertKeyRetentionAge ?? DefaultMaxAlertKeyRetentionAge;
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

    public int TrackedCount
    {
        get
        {
            lock (_syncRoot)
            {
                EnsureLoadedLocked();
                return _assignedItems.Count;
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

    public IReadOnlyCollection<int> GetTrackedWorkItemIds()
    {
        lock (_syncRoot)
        {
            EnsureLoadedLocked();
            return _assignedItems.Keys.ToArray();
        }
    }

    public bool TryGetSnapshot(int workItemId, out WorkItemAssignmentSnapshot? snapshot)
    {
        lock (_syncRoot)
        {
            EnsureLoadedLocked();
            return _assignedItems.TryGetValue(workItemId, out snapshot);
        }
    }

    public IReadOnlyList<WorkItemAssignmentAlert> Reconcile(
        IReadOnlyList<WorkItemMetadata> currentlyAssignedToMe,
        IReadOnlyList<WorkItemMetadata> verifiedMissingItems,
        AzdoUserIdentity currentUser,
        string? organizationUrl = null)
    {
        ArgumentNullException.ThrowIfNull(currentlyAssignedToMe);
        ArgumentNullException.ThrowIfNull(verifiedMissingItems);
        ArgumentNullException.ThrowIfNull(currentUser);

        lock (_syncRoot)
        {
            EnsureLoadedLocked();

            var now = _timeProvider.GetUtcNow();
            var prunedBefore = PruneEmittedAlertKeysLocked(now);

            var currentById = new Dictionary<int, WorkItemMetadata>(currentlyAssignedToMe.Count);
            foreach (var item in currentlyAssignedToMe)
            {
                if (item is not null && item.Id > 0)
                {
                    currentById[item.Id] = item;
                }
            }

            if (!_isInitialized)
            {
                _assignedItems.Clear();
                foreach (var item in currentById.Values)
                {
                    _assignedItems[item.Id] = CreateSnapshot(item, organizationUrl, now);
                }

                _isInitialized = true;
                WriteAtomicallyLocked();

                _logger?.LogInformation(
                    "First-run work item assignment seeding completed: tracked {TrackedCount} assigned work item(s) with 0 alerts emitted.",
                    _assignedItems.Count);

                return [];
            }

            var verifiedMissingById = new Dictionary<int, WorkItemMetadata>(verifiedMissingItems.Count);
            foreach (var item in verifiedMissingItems)
            {
                if (item is not null && item.Id > 0)
                {
                    verifiedMissingById[item.Id] = item;
                }
            }

            var alerts = new List<WorkItemAssignmentAlert>();
            var stateChanged = prunedBefore > 0;

            // Phase 1: Detect newly assigned and bounce-back work items.
            foreach (var item in currentById.Values)
            {
                var updatedSnapshot = CreateSnapshot(item, organizationUrl, now);
                if (!_assignedItems.TryGetValue(item.Id, out var existingSnapshot))
                {
                    var alert = CreateAlert(item, WorkItemAssignmentChangeKind.AssignedToMe, organizationUrl, now);
                    if (TryRecordEmittedAlertKeyLocked(alert.AlertKey, now))
                    {
                        alerts.Add(alert);
                    }

                    _assignedItems[item.Id] = updatedSnapshot;
                    stateChanged = true;
                }
                else if (HasSnapshotChanged(existingSnapshot, updatedSnapshot))
                {
                    _assignedItems[item.Id] = updatedSnapshot;
                    stateChanged = true;
                }
            }

            // Phase 2: Evaluate previously tracked work items missing from @Me WIQL result.
            var missingIds = _assignedItems.Keys
                .Where(id => !currentById.ContainsKey(id))
                .ToList();

            foreach (var missingId in missingIds)
            {
                if (!verifiedMissingById.TryGetValue(missingId, out var verifiedItem))
                {
                    // Omitted/deleted/inaccessible work item: drop from tracked set without emitting a false alert.
                    _assignedItems.Remove(missingId);
                    stateChanged = true;
                    continue;
                }

                // $top=200 eviction safeguard: if System.AssignedTo still matches the current user,
                // keep tracking and do NOT emit a false ReassignedAway/Unassigned alert.
                if (IsAssignedToUser(verifiedItem, currentUser))
                {
                    var refreshed = CreateSnapshot(verifiedItem, organizationUrl, now);
                    if (HasSnapshotChanged(_assignedItems[missingId], refreshed))
                    {
                        _assignedItems[missingId] = refreshed;
                        stateChanged = true;
                    }

                    continue;
                }

                var isUnassigned = string.IsNullOrWhiteSpace(verifiedItem.AssignedToId)
                    && string.IsNullOrWhiteSpace(verifiedItem.AssignedToUniqueName)
                    && string.IsNullOrWhiteSpace(verifiedItem.AssignedToDisplayName);

                var changeKind = isUnassigned
                    ? WorkItemAssignmentChangeKind.Unassigned
                    : WorkItemAssignmentChangeKind.ReassignedAway;

                _assignedItems.Remove(missingId);
                stateChanged = true;

                var alert = CreateAlert(verifiedItem, changeKind, organizationUrl, now);
                if (TryRecordEmittedAlertKeyLocked(alert.AlertKey, now))
                {
                    alerts.Add(alert);
                }
            }

            var prunedAfter = PruneEmittedAlertKeysLocked(now);
            if (stateChanged || prunedAfter > 0 || !File.Exists(StateFilePath))
            {
                WriteAtomicallyLocked();
            }

            return alerts;
        }
    }

    internal static bool IsAssignedToUser(WorkItemMetadata item, AzdoUserIdentity currentUser)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(currentUser);

        if (!string.IsNullOrWhiteSpace(item.AssignedToId)
            && Guid.TryParse(item.AssignedToId.Trim(), out var assignedGuid)
            && assignedGuid != Guid.Empty)
        {
            return assignedGuid == currentUser.Id;
        }

        if (!string.IsNullOrWhiteSpace(item.AssignedToUniqueName)
            && !string.IsNullOrWhiteSpace(currentUser.UniqueName))
        {
            return string.Equals(
                item.AssignedToUniqueName.Trim(),
                currentUser.UniqueName.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(item.AssignedToDisplayName)
            && !string.IsNullOrWhiteSpace(currentUser.ProviderDisplayName))
        {
            return string.Equals(
                item.AssignedToDisplayName.Trim(),
                currentUser.ProviderDisplayName.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static WorkItemAssignmentSnapshot CreateSnapshot(
        WorkItemMetadata item,
        string? organizationUrl,
        DateTimeOffset nowUtc)
    {
        return new WorkItemAssignmentSnapshot
        {
            WorkItemId = item.Id,
            LastRevision = item.Rev is > 0 ? item.Rev.Value : 0,
            Title = item.Title ?? string.Empty,
            WorkItemType = item.WorkItemType ?? string.Empty,
            Project = item.TeamProject ?? string.Empty,
            DeepLinkUrl = ResolveDeepLinkUrl(item, organizationUrl),
            LastChangedDateUtc = item.ChangedDate?.ToUniversalTime(),
            LastSeenAtUtc = nowUtc
        };
    }

    private static bool HasSnapshotChanged(WorkItemAssignmentSnapshot existing, WorkItemAssignmentSnapshot updated)
    {
        return existing.LastRevision != updated.LastRevision
            || !string.Equals(existing.Title, updated.Title, StringComparison.Ordinal)
            || !string.Equals(existing.WorkItemType, updated.WorkItemType, StringComparison.Ordinal)
            || !string.Equals(existing.Project, updated.Project, StringComparison.Ordinal)
            || !string.Equals(existing.DeepLinkUrl, updated.DeepLinkUrl, StringComparison.Ordinal)
            || existing.LastChangedDateUtc != updated.LastChangedDateUtc;
    }

    private static WorkItemAssignmentAlert CreateAlert(
        WorkItemMetadata item,
        WorkItemAssignmentChangeKind changeKind,
        string? organizationUrl,
        DateTimeOffset fallbackNowUtc)
    {
        var revision = item.Rev is > 0 ? item.Rev.Value : 0;
        var changedByDisplayName = !string.IsNullOrWhiteSpace(item.ChangedByDisplayName)
            ? item.ChangedByDisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(item.ChangedByUniqueName)
                ? item.ChangedByUniqueName.Trim()
                : "Unknown");

        var newAssigneeDisplayName = changeKind == WorkItemAssignmentChangeKind.Unassigned
            ? null
            : (!string.IsNullOrWhiteSpace(item.AssignedToDisplayName)
                ? item.AssignedToDisplayName.Trim()
                : (!string.IsNullOrWhiteSpace(item.AssignedToUniqueName)
                    ? item.AssignedToUniqueName.Trim()
                    : null));

        return new WorkItemAssignmentAlert
        {
            AlertKey = WorkItemAssignmentAlert.CreateAlertKey(item.Id, changeKind, revision),
            ChangeKind = changeKind,
            WorkItemId = item.Id,
            Revision = revision,
            WorkItemType = string.IsNullOrWhiteSpace(item.WorkItemType) ? "Work Item" : item.WorkItemType.Trim(),
            Title = item.Title ?? string.Empty,
            Project = item.TeamProject ?? string.Empty,
            ChangedByDisplayName = changedByDisplayName,
            ChangedByUniqueName = string.IsNullOrWhiteSpace(item.ChangedByUniqueName) ? null : item.ChangedByUniqueName.Trim(),
            NewAssigneeDisplayName = newAssigneeDisplayName,
            NewAssigneeUniqueName = changeKind == WorkItemAssignmentChangeKind.Unassigned
                ? null
                : (string.IsNullOrWhiteSpace(item.AssignedToUniqueName) ? null : item.AssignedToUniqueName.Trim()),
            State = string.IsNullOrWhiteSpace(item.State) ? null : item.State.Trim(),
            ChangedAt = (item.ChangedDate ?? fallbackNowUtc).ToUniversalTime(),
            DeepLinkUrl = ResolveDeepLinkUrl(item, organizationUrl)
        };
    }

    private static string ResolveDeepLinkUrl(WorkItemMetadata item, string? organizationUrl)
    {
        if (!string.IsNullOrWhiteSpace(item.HtmlUrl))
        {
            return item.HtmlUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(organizationUrl))
        {
            var normalizedOrgUrl = UserIdentityService.NormalizeOrganizationUrl(organizationUrl);
            return WorkItemApiClient.BuildFallbackWorkItemHtmlUrl(normalizedOrgUrl, item.TeamProject, item.Id);
        }

        return string.Empty;
    }

    private bool TryRecordEmittedAlertKeyLocked(string alertKey, DateTimeOffset nowUtc)
    {
        if (_emittedAlertKeys.ContainsKey(alertKey))
        {
            return false;
        }

        _emittedAlertKeys[alertKey] = new AlertKeyEntryState(alertKey, nowUtc, _nextSequence++);
        return true;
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
        _assignedItems.Clear();
        _emittedAlertKeys.Clear();
        _isInitialized = false;
        _nextSequence = 0;

        if (!File.Exists(StateFilePath))
        {
            _hasLoaded = true;
            return;
        }

        AssignmentStateDocument? deserialized;
        try
        {
            var json = File.ReadAllText(StateFilePath);
            deserialized = JsonSerializer.Deserialize<AssignmentStateDocument>(json, SerializerOptions);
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

        if (deserialized.AssignedItems is null)
        {
            RecoverCorruptFileLocked("missing assignedItems array");
            return;
        }

        foreach (var entry in deserialized.AssignedItems)
        {
            if (entry is null || entry.WorkItemId <= 0)
            {
                continue;
            }

            _assignedItems[entry.WorkItemId] = new WorkItemAssignmentSnapshot
            {
                WorkItemId = entry.WorkItemId,
                LastRevision = Math.Max(0, entry.LastRevision),
                Title = entry.Title ?? string.Empty,
                WorkItemType = entry.WorkItemType ?? string.Empty,
                Project = entry.Project ?? string.Empty,
                DeepLinkUrl = entry.DeepLinkUrl ?? string.Empty,
                LastChangedDateUtc = entry.LastChangedDateUtc,
                LastSeenAtUtc = entry.LastSeenAtUtc
            };
        }

        if (deserialized.EmittedAlertKeys is not null)
        {
            foreach (var entry in deserialized.EmittedAlertKeys)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                var trimmedKey = entry.Key.Trim();
                if (_emittedAlertKeys.TryGetValue(trimmedKey, out var existing))
                {
                    if (entry.EmittedAtUtc >= existing.EmittedAtUtc)
                    {
                        _emittedAlertKeys[trimmedKey] = new AlertKeyEntryState(trimmedKey, entry.EmittedAtUtc, _nextSequence++);
                    }
                }
                else
                {
                    _emittedAlertKeys[trimmedKey] = new AlertKeyEntryState(trimmedKey, entry.EmittedAtUtc, _nextSequence++);
                }
            }
        }

        _isInitialized = deserialized.Initialized;
        PruneEmittedAlertKeysLocked(_timeProvider.GetUtcNow());
        _hasLoaded = true;
    }

    private void RecoverCorruptFileLocked(string reason, Exception? exception = null)
    {
        var backupPath = BackupCorruptFile(reason);
        if (exception is not null)
        {
            _logger?.LogWarning(
                exception,
                "Work item assignment state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to uninitialized.",
                StateFilePath,
                reason,
                backupPath);
        }
        else
        {
            _logger?.LogWarning(
                "Work item assignment state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to uninitialized.",
                StateFilePath,
                reason,
                backupPath);
        }

        _assignedItems.Clear();
        _emittedAlertKeys.Clear();
        _isInitialized = false;
        _nextSequence = 0;
        _hasLoaded = true;
    }

    private int PruneEmittedAlertKeysLocked(DateTimeOffset now)
    {
        if (_emittedAlertKeys.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        var expiredKeys = new List<string>();
        foreach (var kvp in _emittedAlertKeys)
        {
            if (now - kvp.Value.EmittedAtUtc > _maxAlertKeyRetentionAge)
            {
                expiredKeys.Add(kvp.Key);
            }
        }

        foreach (var key in expiredKeys)
        {
            if (_emittedAlertKeys.Remove(key))
            {
                removed++;
            }
        }

        if (_emittedAlertKeys.Count > _maxRetainedAlertKeys)
        {
            var excess = _emittedAlertKeys.Count - _maxRetainedAlertKeys;
            var oldest = _emittedAlertKeys.Values
                .OrderBy(e => e.EmittedAtUtc)
                .ThenBy(e => e.Sequence)
                .Take(excess)
                .Select(e => e.Key)
                .ToList();

            foreach (var key in oldest)
            {
                if (_emittedAlertKeys.Remove(key))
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
                "Failed to back up corrupt work item assignment state file {StateFilePath} ({Reason}) to {BackupPath}.",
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

        var document = new AssignmentStateDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            Initialized = _isInitialized,
            AssignedItems = _assignedItems.Values
                .OrderBy(s => s.WorkItemId)
                .Select(s => new AssignedItemEntry
                {
                    WorkItemId = s.WorkItemId,
                    LastRevision = s.LastRevision,
                    Title = s.Title,
                    WorkItemType = s.WorkItemType,
                    Project = s.Project,
                    DeepLinkUrl = s.DeepLinkUrl,
                    LastChangedDateUtc = s.LastChangedDateUtc,
                    LastSeenAtUtc = s.LastSeenAtUtc
                })
                .ToList(),
            EmittedAlertKeys = _emittedAlertKeys.Values
                .OrderBy(e => e.EmittedAtUtc)
                .ThenBy(e => e.Sequence)
                .Select(e => new EmittedAlertKeyEntry
                {
                    Key = e.Key,
                    EmittedAtUtc = e.EmittedAtUtc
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

    private readonly record struct AlertKeyEntryState(string Key, DateTimeOffset EmittedAtUtc, long Sequence);

    private sealed class AssignmentStateDocument
    {
        public int SchemaVersion { get; set; }
        public bool Initialized { get; set; }
        public List<AssignedItemEntry>? AssignedItems { get; set; }
        public List<EmittedAlertKeyEntry>? EmittedAlertKeys { get; set; }
    }

    private sealed class AssignedItemEntry
    {
        public int WorkItemId { get; set; }
        public int LastRevision { get; set; }
        public string Title { get; set; } = string.Empty;
        public string WorkItemType { get; set; } = string.Empty;
        public string Project { get; set; } = string.Empty;
        public string DeepLinkUrl { get; set; } = string.Empty;
        public DateTimeOffset? LastChangedDateUtc { get; set; }
        public DateTimeOffset LastSeenAtUtc { get; set; }
    }

    private sealed class EmittedAlertKeyEntry
    {
        public string Key { get; set; } = string.Empty;
        public DateTimeOffset EmittedAtUtc { get; set; }
    }
}
