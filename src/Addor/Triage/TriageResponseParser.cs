using System.Text.RegularExpressions;
using Addor.Notifications;

namespace Addor.Triage;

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

    private static string StripThinkBlocks(string input)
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
