namespace Addor.Core.WorkItems;

/// <summary>
/// Persists seen work item mention keys locally and tracks whether first-run initialization has completed.
/// </summary>
public interface ISeenMentionStore
{
    /// <summary>
    /// Gets the path to the local backing state file.
    /// </summary>
    string StateFilePath { get; }

    /// <summary>
    /// Gets a value indicating whether initial seeding or first persistence has completed.
    /// Returns <see langword="false"/> on first launch or after recovering from a missing or corrupt file.
    /// </summary>
    bool IsInitialized { get; }

    /// <summary>
    /// Gets the number of currently retained seen mention keys.
    /// </summary>
    int Count { get; }

    /// <summary>
    /// Loads (or reloads) state from disk, recovering gracefully from missing or corrupt files.
    /// </summary>
    void Load();

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="mentionKey"/> has already been recorded as seen.
    /// </summary>
    bool IsSeen(string mentionKey);

    /// <summary>
    /// Filters <paramref name="mentionKeys"/> to unique, non-whitespace keys not yet marked as seen, preserving first-seen order.
    /// </summary>
    IReadOnlyList<string> FilterUnseen(IEnumerable<string> mentionKeys);

    /// <summary>
    /// Marks <paramref name="mentionKey"/> as seen, marks the store initialized, and persists atomically.
    /// </summary>
    /// <returns><see langword="true"/> if the key was newly added; <see langword="false"/> if already seen.</returns>
    bool MarkSeen(string mentionKey);

    /// <summary>
    /// Marks all non-whitespace keys in <paramref name="mentionKeys"/> as seen, marks the store initialized, and persists atomically when state changes.
    /// </summary>
    /// <returns>The number of newly added mention keys.</returns>
    int MarkSeen(IEnumerable<string> mentionKeys);

    /// <summary>
    /// Marks the store as initialized and persists atomically (for example, when first-run seeding finds zero mentions).
    /// </summary>
    void MarkInitialized();
}
