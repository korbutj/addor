using System.Net;
using System.Net.Http;
using Addor.Core.Auth;

namespace Addor.Core.Reliability;

/// <summary>
/// Represents an HTTP failure classified as transient, optionally carrying a parsed <c>Retry-After</c> delay.
/// </summary>
public sealed class TransientHttpException : HttpRequestException
{
    public TransientHttpException(
        string message,
        Exception? inner = null,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        bool isTimeout = false)
        : base(message, inner, statusCode)
    {
        RetryAfter = retryAfter;
        IsTimeout = isTimeout;
    }

    public TimeSpan? RetryAfter { get; }

    public bool IsTimeout { get; }

    public bool IsRateLimited => StatusCode == HttpStatusCode.TooManyRequests;
}

/// <summary>
/// Classifies exceptions for polling backoff and formats concise tray tooltip details.
/// </summary>
public static class TransientFaultClassifier
{
    public static bool IsTransient(Exception? ex, CancellationToken callerToken = default)
    {
        if (ex is null || ex is AzdoAuthException)
        {
            return false;
        }

        if (ex is TransientHttpException)
        {
            return true;
        }

        if (ex is HttpRequestException hre)
        {
            if (hre.StatusCode is null
                || hre.StatusCode == HttpStatusCode.TooManyRequests
                || hre.StatusCode == HttpStatusCode.RequestTimeout
                || (int)hre.StatusCode >= 500)
            {
                return true;
            }
        }

        if (ex is TimeoutException || (ex is TaskCanceledException && !callerToken.IsCancellationRequested))
        {
            return true;
        }

        return ex.InnerException is not null && IsTransient(ex.InnerException, callerToken);
    }

    public static bool TryExtractRetryAfter(Exception? ex, out TimeSpan retryAfter)
    {
        var current = ex;
        while (current is not null)
        {
            if (current is TransientHttpException { RetryAfter: { } value })
            {
                retryAfter = value;
                return true;
            }

            current = current.InnerException;
        }

        retryAfter = TimeSpan.Zero;
        return false;
    }

    public static string FormatDegradedDetail(Exception? ex, TimeSpan backoffDelay)
    {
        var delayText = FormatDelay(backoffDelay);
        var current = ex;

        while (current is not null)
        {
            if (current is TransientHttpException the)
            {
                if (the.IsTimeout || the.StatusCode == HttpStatusCode.RequestTimeout)
                {
                    return $"Request timed out, retry in {delayText}";
                }

                if (the.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return $"Rate limited (429), retry in {delayText}";
                }

                if (the.StatusCode is { } code && (int)code >= 500)
                {
                    return $"AzDO {(int)code} error, retry in {delayText}";
                }
            }
            else if (current is HttpRequestException hre)
            {
                if (hre.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return $"Rate limited (429), retry in {delayText}";
                }

                if (hre.StatusCode == HttpStatusCode.RequestTimeout)
                {
                    return $"Request timed out, retry in {delayText}";
                }

                if (hre.StatusCode is { } code && (int)code >= 500)
                {
                    return $"AzDO {(int)code} error, retry in {delayText}";
                }
            }
            else if (current is TimeoutException or TaskCanceledException)
            {
                return $"Request timed out, retry in {delayText}";
            }

            current = current.InnerException;
        }

        return $"Offline / network error, retry in {delayText}";
    }

    private static string FormatDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return "0s";
        }

        if (delay.TotalSeconds < 60)
        {
            return $"{Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds))}s";
        }

        return $"{Math.Max(1, (int)Math.Ceiling(delay.TotalMinutes))}m";
    }
}
