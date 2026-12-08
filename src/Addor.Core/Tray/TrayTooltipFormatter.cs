using System.Globalization;

namespace Addor.Core.Tray;

/// <summary>
/// Formats system tray tooltip text within Windows <see cref="System.Windows.Forms.NotifyIcon.Text"/> limits.
/// </summary>
public static class TrayTooltipFormatter
{
    public const int MaxTooltipLength = 63;

    public static string Format(
        TrayStatus status,
        DateTimeOffset? snoozeUntil,
        TimeZoneInfo localTimeZone,
        DateTimeOffset now,
        string? detail = null,
        int? unreadCount = null)
    {
        ArgumentNullException.ThrowIfNull(localTimeZone);

        var trimmedDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();
        int? normalizedUnread = unreadCount.HasValue ? Math.Max(0, unreadCount.Value) : null;

        string raw = status switch
        {
            TrayStatus.Healthy => FormatHealthyTooltip(trimmedDetail, normalizedUnread),
            TrayStatus.Polling => AppendUnreadIfFits(
                trimmedDetail is null ? "Addor - Checking for mentions..." : $"Addor - {trimmedDetail}",
                normalizedUnread),
            TrayStatus.Paused => AppendUnreadIfFits(
                FormatPausedTooltip(snoozeUntil, localTimeZone, now, trimmedDetail),
                normalizedUnread),
            TrayStatus.AuthExpired => AppendUnreadIfFits(
                trimmedDetail is null ? "Addor - Azure CLI sign-in required" : $"Addor - {trimmedDetail}",
                normalizedUnread),
            TrayStatus.Degraded => AppendUnreadIfFits(
                trimmedDetail is null ? "Addor - Offline / retrying..." : $"Addor - {trimmedDetail}",
                normalizedUnread),
            _ => "Addor"
        };

        return Clamp(raw);
    }

    private static string FormatHealthyTooltip(string? detail, int? unreadCount)
    {
        if (detail is not null)
        {
            return AppendUnreadIfFits($"Addor - Healthy: {detail}", unreadCount);
        }

        return unreadCount switch
        {
            null => "Addor - Healthy",
            0 => "Addor - All caught up",
            1 => "Addor - 1 unread mention",
            > 1 => $"Addor - {unreadCount.Value} unread mentions",
            _ => "Addor - Healthy"
        };
    }

    private static string AppendUnreadIfFits(string baseText, int? unreadCount)
    {
        if (unreadCount is not > 0)
        {
            return baseText;
        }

        var suffix = $" ({unreadCount.Value} unread)";
        return baseText.Length + suffix.Length <= MaxTooltipLength
            ? string.Concat(baseText, suffix)
            : baseText;
    }

    private static string FormatPausedTooltip(
        DateTimeOffset? snoozeUntil,
        TimeZoneInfo localTimeZone,
        DateTimeOffset now,
        string? detail)
    {
        if (snoozeUntil is { } until)
        {
            var localNow = TimeZoneInfo.ConvertTime(now, localTimeZone);
            var localUntil = TimeZoneInfo.ConvertTime(until, localTimeZone);

            var timeText = localUntil.Date == localNow.Date
                ? localUntil.ToString("HH:mm", CultureInfo.InvariantCulture)
                : localUntil.ToString("MMM d HH:mm", CultureInfo.InvariantCulture);

            return $"Addor - Paused (until {timeText})";
        }

        return detail is null
            ? "Addor - Paused"
            : $"Addor - Paused: {detail}";
    }

    private static string Clamp(string text)
    {
        if (text.Length <= MaxTooltipLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, MaxTooltipLength - 3), "...");
    }
}
