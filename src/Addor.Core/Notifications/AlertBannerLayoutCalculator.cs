using System.Text;

namespace Addor.Core.Notifications;

/// <summary>
/// Represents a rectangle in WPF device-independent pixels (DIPs).
/// </summary>
public readonly record struct BannerRect(double Left, double Top, double Width, double Height);

/// <summary>
/// Pure layout, timestamp, and preview-text formatting helpers for stacked alert banners.
/// </summary>
public static class AlertBannerLayoutCalculator
{
    public const double DefaultBannerWidth = 380;
    public const double DefaultBannerHeight = 156;
    public const double DefaultMargin = 16;
    public const double DefaultVerticalSpacing = 12;
    public const int MaxVisibleBanners = 3;

    /// <summary>
    /// Computes banner coordinates anchored bottom-right inside <paramref name="workArea"/>,
    /// ordered from bottom slot (index 0, closest to taskbar) upwards, clamped within <paramref name="workArea"/>.
    /// </summary>
    public static IReadOnlyList<BannerRect> CalculateStackPositions(
        BannerRect workArea,
        IReadOnlyList<double> bannerHeights,
        double bannerWidth = DefaultBannerWidth,
        double margin = DefaultMargin,
        double spacing = DefaultVerticalSpacing)
    {
        ArgumentNullException.ThrowIfNull(bannerHeights);

        if (bannerHeights.Count == 0)
        {
            return [];
        }

        var safeWorkAreaWidth = double.IsFinite(workArea.Width) && workArea.Width > 0 ? workArea.Width : 0;
        var safeWorkAreaHeight = double.IsFinite(workArea.Height) && workArea.Height > 0 ? workArea.Height : 0;
        var safeMargin = double.IsFinite(margin) && margin > 0 ? margin : 0;
        var safeSpacing = double.IsFinite(spacing) && spacing > 0 ? spacing : 0;
        var requestedWidth = double.IsFinite(bannerWidth) && bannerWidth > 0 ? bannerWidth : DefaultBannerWidth;

        var effectiveWidth = safeWorkAreaWidth > 0 ? Math.Min(requestedWidth, safeWorkAreaWidth) : 0;
        var minLeft = workArea.Left;
        var maxLeft = workArea.Left + Math.Max(0, safeWorkAreaWidth - effectiveWidth);
        var desiredLeft = workArea.Left + safeWorkAreaWidth - safeMargin - effectiveWidth;
        var left = Math.Clamp(desiredLeft, minLeft, Math.Max(minLeft, maxLeft));

        var results = new BannerRect[bannerHeights.Count];
        var bottomEdge = workArea.Top + safeWorkAreaHeight - safeMargin;

        for (var i = 0; i < bannerHeights.Count; i++)
        {
            var rawHeight = bannerHeights[i];
            var sanitizedHeight = double.IsFinite(rawHeight) && rawHeight > 0 ? rawHeight : DefaultBannerHeight;
            var effectiveHeight = safeWorkAreaHeight > 0 ? Math.Min(sanitizedHeight, safeWorkAreaHeight) : 0;

            var minTop = workArea.Top;
            var maxTop = workArea.Top + Math.Max(0, safeWorkAreaHeight - effectiveHeight);
            var desiredTop = bottomEdge - effectiveHeight;
            var top = Math.Clamp(desiredTop, minTop, Math.Max(minTop, maxTop));

            results[i] = new BannerRect(left, top, effectiveWidth, effectiveHeight);
            bottomEdge = top - safeSpacing;
        }

        return results;
    }

    /// <summary>
    /// Formats a relative timestamp label ("Just now", "Xm ago", "Xh ago", "Xd ago").
    /// </summary>
    public static string FormatRelativeTimestamp(DateTimeOffset mentionedAtUtc, DateTimeOffset nowUtc)
    {
        var elapsed = nowUtc.ToUniversalTime() - mentionedAtUtc.ToUniversalTime();
        if (elapsed <= TimeSpan.Zero || elapsed.TotalSeconds < 60)
        {
            return "Just now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{(int)elapsed.TotalMinutes}m ago";
        }

        if (elapsed.TotalHours < 24)
        {
            return $"{(int)elapsed.TotalHours}h ago";
        }

        return $"{(int)elapsed.TotalDays}d ago";
    }

    /// <summary>
    /// Collapses newlines and whitespace in a comment snippet and truncates with an ellipsis if needed.
    /// </summary>
    public static string SanitizePreview(string? snippet, int maxLength = 220)
    {
        if (string.IsNullOrWhiteSpace(snippet) || maxLength <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(snippet.Length);
        var previousWasWhitespace = true;

        foreach (var ch in snippet)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }
            }
            else
            {
                builder.Append(ch);
                previousWasWhitespace = false;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }

        if (builder.Length == 0)
        {
            return string.Empty;
        }

        if (builder.Length <= maxLength)
        {
            return builder.ToString();
        }

        if (maxLength <= 3)
        {
            return builder.ToString(0, maxLength);
        }

        var truncatedLength = maxLength - 3;
        while (truncatedLength > 0 && builder[truncatedLength - 1] == ' ')
        {
            truncatedLength--;
        }

        return $"{builder.ToString(0, truncatedLength)}...";
    }
}
