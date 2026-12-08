using System.Globalization;
using System.Net.Http.Headers;

namespace Addor.Core.Reliability;

/// <summary>
/// Parses HTTP <c>Retry-After</c> headers in either delta-seconds or HTTP-date format.
/// </summary>
public static class RetryAfterParser
{
    public static bool TryParse(
        HttpResponseHeaders? headers,
        DateTimeOffset nowUtc,
        out TimeSpan delay,
        TimeSpan? maxDelay = null)
    {
        if (headers?.RetryAfter?.Delta is { } delta)
        {
            delay = ClampDelay(delta, maxDelay);
            return true;
        }

        if (headers?.RetryAfter?.Date is { } date)
        {
            delay = ClampDelay(date - nowUtc, maxDelay);
            return true;
        }

        if (headers is not null && headers.TryGetValues("Retry-After", out var rawValues))
        {
            foreach (var rawValue in rawValues)
            {
                if (TryParse(rawValue, nowUtc, out delay, maxDelay))
                {
                    return true;
                }
            }
        }

        delay = TimeSpan.Zero;
        return false;
    }

    public static bool TryParse(
        string? rawValue,
        DateTimeOffset nowUtc,
        out TimeSpan delay,
        TimeSpan? maxDelay = null)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            delay = TimeSpan.Zero;
            return false;
        }

        var trimmed = rawValue.Trim();

        if (double.TryParse(
                trimmed,
                NumberStyles.Float | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var seconds)
            && double.IsFinite(seconds))
        {
            if (seconds < 0)
            {
                delay = TimeSpan.Zero;
                return false;
            }

            var rawDelay = seconds >= TimeSpan.MaxValue.TotalSeconds
                ? TimeSpan.MaxValue
                : TimeSpan.FromSeconds(seconds);
            delay = ClampDelay(rawDelay, maxDelay);
            return true;
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedDate))
        {
            delay = ClampDelay(parsedDate - nowUtc, maxDelay);
            return true;
        }

        delay = TimeSpan.Zero;
        return false;
    }

    private static TimeSpan ClampDelay(TimeSpan value, TimeSpan? maxDelay)
    {
        var clamped = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        if (maxDelay.HasValue)
        {
            var max = maxDelay.Value < TimeSpan.Zero ? TimeSpan.Zero : maxDelay.Value;
            if (clamped > max)
            {
                clamped = max;
            }
        }

        return clamped;
    }
}
