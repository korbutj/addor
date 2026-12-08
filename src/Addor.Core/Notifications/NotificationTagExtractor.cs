using System.Text.RegularExpressions;

namespace Addor.Core.Notifications;

/// <summary>
/// Deterministically extracts and normalizes participant and team tags from notification metadata and text.
/// </summary>
public static partial class NotificationTagExtractor
{
    public const int MaxTags = 8;
    public const int MaxTagLength = 48;

    private static readonly char[] TrimTrailingPunctuation = ['.', ',', ';', ':', '!', '?', ')', ']', '>', '"', '\''];
    private static readonly char[] TrimLeadingChars = ['@', '(', '[', '<', '"', '\''];

    /// <summary>
    /// Extracts connected participant and team tags from a <see cref="MentionNotification"/>.
    /// </summary>
    public static IReadOnlyList<string> Extract(MentionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var candidates = new List<string>();

        if (!IsPlaceholderAuthor(notification.AuthorDisplayName))
        {
            candidates.Add(notification.AuthorDisplayName);
        }

        if (notification.SourceKind == NotificationSourceKind.WorkItemAssignment &&
            !string.IsNullOrWhiteSpace(notification.Snippet))
        {
            const string reassignedPrefix = "Reassigned to ";
            if (notification.Snippet.StartsWith(reassignedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(notification.Snippet[reassignedPrefix.Length..]);
            }
        }

        var messageText = !string.IsNullOrWhiteSpace(notification.FullMessage)
            ? notification.FullMessage
            : notification.Snippet;

        ExtractFromText(notification.Title, candidates);
        ExtractFromText(messageText, candidates);

        return NormalizeTags(candidates);
    }

    /// <summary>
    /// Merges multiple tag sequences, normalizing and deduplicating case-insensitively while preserving order.
    /// </summary>
    public static IReadOnlyList<string> MergeTags(params IReadOnlyList<string>?[] tagLists)
    {
        if (tagLists is null || tagLists.Length == 0)
        {
            return [];
        }

        var combined = new List<string>();
        foreach (var list in tagLists)
        {
            if (list is { Count: > 0 })
            {
                combined.AddRange(list);
            }
        }

        return NormalizeTags(combined);
    }

    /// <summary>
    /// Normalizes, deduplicates, and bounds a sequence of raw tag strings.
    /// </summary>
    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var rawTag in tags)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                continue;
            }

            var cleaned = rawTag
                .Trim()
                .TrimStart(TrimLeadingChars)
                .TrimEnd(TrimTrailingPunctuation)
                .Trim();

            if (cleaned.Length == 0 || cleaned.Length > MaxTagLength || IsPlaceholderAuthor(cleaned))
            {
                continue;
            }

            if (seen.Add(cleaned))
            {
                result.Add(cleaned);
                if (result.Count >= MaxTags)
                {
                    break;
                }
            }
        }

        return result.Count == 0 ? [] : result;
    }

    private static void ExtractFromText(string? text, List<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (Match match in MentionRegex().Matches(text))
        {
            if (match.Groups[1].Success)
            {
                candidates.Add(match.Groups[1].Value);
            }
        }

        foreach (Match match in TeamPhraseRegex().Matches(text))
        {
            if (match.Success)
            {
                candidates.Add(match.Value);
            }
        }
    }

    private static bool IsPlaceholderAuthor(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        string.Equals(name.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<=^|[\s(\[>""'])@([A-Za-z][A-Za-z0-9._'-]*(?:\s+[A-Z0-9][A-Za-z0-9._'-]*){0,2})", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"\bTeam\s+[A-Z0-9][A-Za-z0-9_-]*(?:\s+[A-Z0-9][A-Za-z0-9_-]*)?\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TeamPhraseRegex();
}
