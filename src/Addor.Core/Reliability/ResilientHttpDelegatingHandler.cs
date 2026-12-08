using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Reliability;

/// <summary>
/// HTTP delegating handler providing short in-request retries with request body cloning,
/// <c>Retry-After</c> support, and structured <see cref="TransientHttpException"/> propagation.
/// </summary>
public sealed class ResilientHttpDelegatingHandler : DelegatingHandler
{
    private readonly TimeProvider _timeProvider;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseRetryDelay;
    private readonly TimeSpan _maxInRequestRetryDelay;
    private readonly double _jitterFactor;
    private readonly Func<double> _randomDoubleProvider;
    private readonly ILogger<ResilientHttpDelegatingHandler> _logger;

    public ResilientHttpDelegatingHandler(
        TimeProvider? timeProvider = null,
        int maxRetries = 2,
        TimeSpan? baseRetryDelay = null,
        TimeSpan? maxInRequestRetryDelay = null,
        double jitterFactor = 0.2,
        Func<double>? randomDoubleProvider = null,
        ILogger<ResilientHttpDelegatingHandler>? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        var resolvedBaseDelay = baseRetryDelay ?? TimeSpan.FromMilliseconds(500);
        var resolvedMaxDelay = maxInRequestRetryDelay ?? TimeSpan.FromSeconds(10);
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedBaseDelay, TimeSpan.Zero, nameof(baseRetryDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedMaxDelay, TimeSpan.Zero, nameof(maxInRequestRetryDelay));
        if (double.IsNaN(jitterFactor) || jitterFactor < 0.0 || jitterFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFactor), jitterFactor, "Jitter factor must be between 0.0 and 1.0.");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxRetries = maxRetries;
        _baseRetryDelay = resolvedBaseDelay;
        _maxInRequestRetryDelay = resolvedMaxDelay;
        _jitterFactor = jitterFactor;
        _randomDoubleProvider = randomDoubleProvider ?? (static () => Random.Shared.NextDouble());
        _logger = logger ?? NullLogger<ResilientHttpDelegatingHandler>.Instance;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        byte[]? bufferedContent = null;
        KeyValuePair<string, IEnumerable<string>>[]? contentHeaders = null;
        if (request.Content is not null)
        {
            bufferedContent = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            contentHeaders = request.Content.Headers
                .Select(static h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.ToArray()))
                .ToArray();
        }

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var attemptRequest = CloneRequest(request, bufferedContent, contentHeaders);
            try
            {
                var response = await base.SendAsync(attemptRequest, cancellationToken).ConfigureAwait(false);
                var statusCode = response.StatusCode;

                if (IsTransientStatusCode(statusCode))
                {
                    var hasRetryAfter = RetryAfterParser.TryParse(
                        response.Headers,
                        _timeProvider.GetUtcNow(),
                        out var parsedRetryAfter);

                    if (attempt < _maxRetries && (!hasRetryAfter || parsedRetryAfter <= _maxInRequestRetryDelay))
                    {
                        var waitDelay = hasRetryAfter ? parsedRetryAfter : ComputeRetryDelay(attempt);
                        _logger.LogWarning(
                            "Transient HTTP {StatusCode} from {RequestUri} on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                            (int)statusCode,
                            request.RequestUri,
                            attempt + 1,
                            _maxRetries + 1,
                            (long)waitDelay.TotalMilliseconds);

                        response.Dispose();
                        attemptRequest.Dispose();
                        await DelayAsync(waitDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    response.Dispose();
                    attemptRequest.Dispose();
                    throw new TransientHttpException(
                        $"HTTP {(int)statusCode} ({statusCode}) from {request.RequestUri}",
                        inner: null,
                        statusCode: statusCode,
                        retryAfter: hasRetryAfter ? parsedRetryAfter : null,
                        isTimeout: false);
                }

                return response;
            }
            catch (HttpRequestException ex) when (ex is not TransientHttpException && TransientFaultClassifier.IsTransient(ex, cancellationToken))
            {
                attemptRequest.Dispose();

                if (attempt < _maxRetries)
                {
                    var waitDelay = ComputeRetryDelay(attempt);
                    _logger.LogWarning(
                        ex,
                        "Transient HTTP request exception for {RequestUri} on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                        request.RequestUri,
                        attempt + 1,
                        _maxRetries + 1,
                        (long)waitDelay.TotalMilliseconds);

                    await DelayAsync(waitDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new TransientHttpException(
                    $"HTTP request to {request.RequestUri} failed transiently: {ex.Message}",
                    inner: ex,
                    statusCode: ex.StatusCode,
                    retryAfter: null,
                    isTimeout: false);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                attemptRequest.Dispose();

                if (attempt < _maxRetries)
                {
                    var waitDelay = ComputeRetryDelay(attempt);
                    _logger.LogWarning(
                        ex,
                        "HTTP request timeout for {RequestUri} on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs} ms.",
                        request.RequestUri,
                        attempt + 1,
                        _maxRetries + 1,
                        (long)waitDelay.TotalMilliseconds);

                    await DelayAsync(waitDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new TransientHttpException(
                    $"HTTP request to {request.RequestUri} timed out.",
                    inner: ex,
                    statusCode: null,
                    retryAfter: null,
                    isTimeout: true);
            }
            catch
            {
                attemptRequest.Dispose();
                throw;
            }
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests
        || statusCode == HttpStatusCode.RequestTimeout
        || (int)statusCode >= 500;

    private TimeSpan ComputeRetryDelay(int attempt)
    {
        if (_baseRetryDelay <= TimeSpan.Zero || _maxInRequestRetryDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var scaledTicks = _baseRetryDelay.Ticks * Math.Pow(2, Math.Min(attempt, 20));
        var capped = double.IsInfinity(scaledTicks) || scaledTicks >= _maxInRequestRetryDelay.Ticks
            ? _maxInRequestRetryDelay
            : TimeSpan.FromTicks((long)scaledTicks);

        if (_jitterFactor <= 0.0 || capped <= TimeSpan.Zero)
        {
            return capped;
        }

        var sample = Math.Clamp(_randomDoubleProvider(), 0.0, 1.0);
        var multiplier = 1.0 - _jitterFactor + (2.0 * _jitterFactor * sample);
        var jitteredTicks = Math.Clamp(capped.Ticks * multiplier, 0.0, (double)_maxInRequestRetryDelay.Ticks);
        return TimeSpan.FromTicks((long)jitteredTicks);
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage source,
        byte[]? bufferedContent,
        KeyValuePair<string, IEnumerable<string>>[]? contentHeaders)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy
        };

        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        var targetOptions = (IDictionary<string, object?>)clone.Options;
        foreach (var option in source.Options)
        {
            targetOptions.TryAdd(option.Key, option.Value);
        }

        if (bufferedContent is not null)
        {
            var content = new ByteArrayContent(bufferedContent);
            if (contentHeaders is not null)
            {
                foreach (var header in contentHeaders)
                {
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            clone.Content = content;
        }

        return clone;
    }
}
