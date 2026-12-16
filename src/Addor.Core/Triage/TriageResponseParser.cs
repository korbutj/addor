using System.Text.Json;
using System.Text.RegularExpressions;
using Addor.Core.Notifications;

namespace Addor.Core.Triage;

/// <summary>
/// Parses raw model completion text into a <see cref="NotificationTriageCategory"/>.
/// </summary>
public static partial class TriageResponseParser
{
    private const string AiToken = "AI";
    private const string H00manToken = "H00man";

    private static readonly char[] OuterTrimChars = [' ', '\t', '\r', '\n', '"', '\'', '`', '*', '_'];
    private static readonly char[] TrailingPunctuationChars = ['.', '!', ',', ';', ':'];

    /// <summary>
    /// Parses a raw model response string into <see cref="NotificationTriageCategory.Ai"/> or
    /// <see cref="NotificationTriageCategory.H00man"/>, returning <paramref name="fallback"/> when
    /// the output is empty, unparseable, or ambiguous.
    /// </summary>
    public static NotificationTriageCategory Parse(
        string? rawContent,
        NotificationTriageCategory fallback = NotificationTriageCategory.H00man)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return fallback;
        }

        var stripped = StripThinkBlocks(rawContent);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return fallback;
        }

        var cleaned = CleanTokenWrapper(stripped);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        if (TryMatchExactCategory(cleaned, out var exactCategory))
        {
            return exactCategory;
        }

        if (!cleaned.Contains('\n') && !cleaned.Contains('\r'))
        {
            return fallback;
        }

        var lastNonEmptyLine = FindLastNonEmptyLine(cleaned);
        if (lastNonEmptyLine is null)
        {
            return fallback;
        }

        var cleanedLastLine = CleanTokenWrapper(lastNonEmptyLine);
        if (!TryMatchExactCategory(cleanedLastLine, out var lastLineCategory))
        {
            return fallback;
        }

        // Guard against ambiguous multi-line outputs mentioning both categories outside <think>.
        if (ContainsWholeToken(cleaned, AiToken) && ContainsWholeToken(cleaned, H00manToken))
        {
            return fallback;
        }

        return lastLineCategory;
    }

    /// <summary>
    /// Parses a structured JSON (or fallback plain-text) triage response into a category, priority, and normalized tags.
    /// </summary>
    public static NotificationTriageResult ParseTriageAndTags(
        string? rawContent,
        NotificationTriageCategory fallback = NotificationTriageCategory.H00man)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return new NotificationTriageResult(fallback, [], NotificationPriority.Unknown);
        }

        var stripped = StripThinkBlocks(rawContent);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return new NotificationTriageResult(fallback, [], NotificationPriority.Unknown);
        }

        var withoutFences = StripCodeFences(stripped);
        var jsonCandidate = ExtractJsonObject(withoutFences);
        if (jsonCandidate is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCandidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var category = fallback;
                    if (doc.RootElement.TryGetProperty("category", out var categoryProp) &&
                        categoryProp.ValueKind == JsonValueKind.String &&
                        TryMatchExactCategory(CleanTokenWrapper(categoryProp.GetString() ?? string.Empty), out var parsedCategory))
                    {
                        category = parsedCategory;
                    }

                    var priority = NotificationPriority.Unknown;
                    if (doc.RootElement.TryGetProperty("priority", out var priorityProp) &&
                        priorityProp.ValueKind == JsonValueKind.String &&
                        TryMatchPriority(CleanTokenWrapper(priorityProp.GetString() ?? string.Empty), out var parsedPriority))
                    {
                        priority = parsedPriority;
                    }

                    var rawTags = new List<string>();
                    if (doc.RootElement.TryGetProperty("tags", out var tagsProp) &&
                        tagsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in tagsProp.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String &&
                                item.GetString() is { } tagValue)
                            {
                                rawTags.Add(tagValue);
                            }
                        }
                    }

                    return new NotificationTriageResult(
                        category,
                        NotificationTagExtractor.NormalizeTags(rawTags),
                        priority);
                }
            }
            catch (JsonException)
            {
            }
        }

        return new NotificationTriageResult(Parse(rawContent, fallback), [], NotificationPriority.Unknown);
    }

    internal static string StripCodeFences(string input)
    {
        var trimmed = input.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline >= 0)
        {
            trimmed = trimmed[(firstNewline + 1)..];
        }

        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
        {
            trimmed = trimmed[..lastFence];
        }

        return trimmed.Trim();
    }

    internal static string? ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        return text[start..(end + 1)];
    }

    internal static string StripThinkBlocks(string input)
    {
        var withoutClosedBlocks = ClosedThinkBlockRegex().Replace(input, string.Empty);
        var unclosedMatch = OpenThinkTagRegex().Match(withoutClosedBlocks);
        if (unclosedMatch.Success)
        {
            return withoutClosedBlocks[..unclosedMatch.Index];
        }

        return withoutClosedBlocks;
    }

    private static string CleanTokenWrapper(string text)
    {
        var current = text;
        while (true)
        {
            var next = current.Trim(OuterTrimChars).TrimEnd(TrailingPunctuationChars).Trim(OuterTrimChars);
            if (next.Length == current.Length)
            {
                return next;
            }

            current = next;
        }
    }

    private static bool TryMatchExactCategory(string value, out NotificationTriageCategory category)
    {
        if (string.Equals(value, AiToken, StringComparison.OrdinalIgnoreCase))
        {
            category = NotificationTriageCategory.Ai;
            return true;
        }

        if (string.Equals(value, H00manToken, StringComparison.OrdinalIgnoreCase))
        {
            category = NotificationTriageCategory.H00man;
            return true;
        }

        category = default;
        return false;
    }

    internal static bool TryMatchPriority(string value, out NotificationPriority priority)
    {
        if (string.Equals(value, "P0", StringComparison.OrdinalIgnoreCase))
        {
            priority = NotificationPriority.P0;
            return true;
        }

        if (string.Equals(value, "P1", StringComparison.OrdinalIgnoreCase))
        {
            priority = NotificationPriority.P1;
            return true;
        }

        if (string.Equals(value, "P2", StringComparison.OrdinalIgnoreCase))
        {
            priority = NotificationPriority.P2;
            return true;
        }

        if (string.Equals(value, "P3", StringComparison.OrdinalIgnoreCase))
        {
            priority = NotificationPriority.P3;
            return true;
        }

        priority = NotificationPriority.Unknown;
        return false;
    }

    private static string? FindLastNonEmptyLine(string text)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                return lines[i];
            }
        }

        return null;
    }

    private static bool ContainsWholeToken(string text, string token)
    {
        return token switch
        {
            AiToken => AiTokenRegex().IsMatch(text),
            H00manToken => H00manTokenRegex().IsMatch(text),
            _ => false
        };
    }

    [GeneratedRegex(@"<think\b[^>]*>.*?</think>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ClosedThinkBlockRegex();

    [GeneratedRegex(@"<think\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex OpenThinkTagRegex();

    [GeneratedRegex(@"\bAI\b", RegexOptions.IgnoreCase)]
    private static partial Regex AiTokenRegex();

    [GeneratedRegex(@"\bH00man\b", RegexOptions.IgnoreCase)]
    private static partial Regex H00manTokenRegex();
}
