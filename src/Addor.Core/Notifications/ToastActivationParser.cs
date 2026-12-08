using System.Globalization;

namespace Addor.Core.Notifications;

/// <summary>
/// Supported actions embedded in native Windows toast activation payloads.
/// </summary>
public enum ToastActivationAction
{
    Unknown = 0,
    Open = 1,
    Snooze = 2,
    Dismiss = 3
}

/// <summary>
/// Parsed command extracted from a Windows toast notification activation payload.
/// </summary>
public sealed record ToastActivationCommand(
    ToastActivationAction Action,
    string MentionId,
    TimeSpan? SnoozeDuration = null);

/// <summary>
/// Builds and parses query/key-value argument strings used for Windows toast notifications and action buttons.
/// </summary>
public static class ToastActivationParser
{
    public const int DefaultSnoozeMinutes = 15;

    private static readonly char[] ArgumentSeparators = ['&', ';'];

    /// <summary>
    /// Builds an escaped query-style argument payload for a toast action and mention identifier.
    /// </summary>
    public static string BuildArguments(
        ToastActivationAction action,
        string mentionId,
        TimeSpan? snoozeDuration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mentionId);

        var actionName = action switch
        {
            ToastActivationAction.Open => "open",
            ToastActivationAction.Snooze => "snooze",
            ToastActivationAction.Dismiss => "dismiss",
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unsupported toast activation action.")
        };

        var escapedId = Uri.EscapeDataString(mentionId);
        if (action == ToastActivationAction.Snooze)
        {
            var minutes = snoozeDuration is { TotalMinutes: > 0 } duration
                ? Math.Max(1, (int)Math.Round(duration.TotalMinutes))
                : DefaultSnoozeMinutes;

            return $"action={actionName}&id={escapedId}&minutes={minutes}";
        }

        return $"action={actionName}&id={escapedId}";
    }

    /// <summary>
    /// Parses a toast activation argument payload (supporting both <c>&amp;</c> and <c>;</c> delimiters)
    /// into a <see cref="ToastActivationCommand"/>.
    /// </summary>
    public static bool TryParse(string? arguments, out ToastActivationCommand? command)
    {
        command = null;

        if (string.IsNullOrWhiteSpace(arguments))
        {
            return false;
        }

        var trimmed = arguments.Trim();
        if (trimmed.StartsWith('?'))
        {
            trimmed = trimmed[1..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        string? rawAction = null;
        string? rawId = null;
        string? rawMinutes = null;

        var segments = trimmed.Split(ArgumentSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = UnescapeComponent(segment[..equalsIndex]);
            var value = UnescapeComponent(segment[(equalsIndex + 1)..]);

            if (string.Equals(key, "action", StringComparison.OrdinalIgnoreCase))
            {
                rawAction = value;
            }
            else if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
            {
                rawId = value;
            }
            else if (string.Equals(key, "minutes", StringComparison.OrdinalIgnoreCase))
            {
                rawMinutes = value;
            }
        }

        var action = rawAction?.Trim().ToLowerInvariant() switch
        {
            "open" => ToastActivationAction.Open,
            "snooze" => ToastActivationAction.Snooze,
            "dismiss" => ToastActivationAction.Dismiss,
            _ => ToastActivationAction.Unknown
        };

        if (action == ToastActivationAction.Unknown || string.IsNullOrWhiteSpace(rawId))
        {
            return false;
        }

        TimeSpan? snoozeDuration = null;
        if (action == ToastActivationAction.Snooze)
        {
            var minutes = int.TryParse(rawMinutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMinutes)
                && parsedMinutes > 0
                ? parsedMinutes
                : DefaultSnoozeMinutes;

            snoozeDuration = TimeSpan.FromMinutes(minutes);
        }

        command = new ToastActivationCommand(action, rawId, snoozeDuration);
        return true;
    }

    private static string UnescapeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
