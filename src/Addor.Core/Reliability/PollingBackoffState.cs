namespace Addor.Core.Reliability;

/// <summary>
/// Thread-safe exponential backoff state with symmetric jitter and <c>Retry-After</c> support
/// for background polling loops.
/// </summary>
public sealed class PollingBackoffState
{
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultMaxRetryAfterDelay = TimeSpan.FromMinutes(15);
    public const double DefaultJitterFactor = 0.2;

    private readonly Lock _syncRoot = new();
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly double _jitterFactor;
    private readonly Func<double> _randomDoubleProvider;

    private int _consecutiveFailures;
    private TimeSpan? _currentBackoffDelay;

    public PollingBackoffState(
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null,
        double jitterFactor = DefaultJitterFactor,
        Func<double>? randomDoubleProvider = null)
    {
        var resolvedBase = baseDelay ?? DefaultBaseDelay;
        var resolvedMax = maxDelay ?? DefaultMaxDelay;

        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedBase, TimeSpan.Zero, nameof(baseDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedMax, TimeSpan.Zero, nameof(maxDelay));
        if (double.IsNaN(jitterFactor) || jitterFactor < 0.0 || jitterFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFactor), jitterFactor, "Jitter factor must be between 0.0 and 1.0.");
        }

        _baseDelay = resolvedBase;
        _maxDelay = resolvedMax;
        _jitterFactor = jitterFactor;
        _randomDoubleProvider = randomDoubleProvider ?? (static () => Random.Shared.NextDouble());
    }

    public int ConsecutiveFailures
    {
        get
        {
            lock (_syncRoot)
            {
                return _consecutiveFailures;
            }
        }
    }

    public bool IsDegraded => ConsecutiveFailures > 0;

    public TimeSpan? CurrentBackoffDelay
    {
        get
        {
            lock (_syncRoot)
            {
                return _currentBackoffDelay;
            }
        }
    }

    public TimeSpan RecordFailure(TimeSpan? retryAfter = null)
    {
        lock (_syncRoot)
        {
            _consecutiveFailures++;

            TimeSpan delay;
            if (retryAfter.HasValue)
            {
                delay = retryAfter.Value < TimeSpan.Zero ? TimeSpan.Zero : retryAfter.Value;
                if (delay > DefaultMaxRetryAfterDelay)
                {
                    delay = DefaultMaxRetryAfterDelay;
                }
            }
            else
            {
                var exponent = Math.Min(_consecutiveFailures - 1, 20);
                TimeSpan uncappedOrMax;
                if (_baseDelay <= TimeSpan.Zero || _maxDelay <= TimeSpan.Zero)
                {
                    uncappedOrMax = TimeSpan.Zero;
                }
                else
                {
                    var scaledTicks = _baseDelay.Ticks * Math.Pow(2, exponent);
                    uncappedOrMax = double.IsInfinity(scaledTicks) || scaledTicks >= _maxDelay.Ticks
                        ? _maxDelay
                        : TimeSpan.FromTicks((long)scaledTicks);
                }

                if (_jitterFactor > 0.0 && uncappedOrMax > TimeSpan.Zero)
                {
                    var sample = Math.Clamp(_randomDoubleProvider(), 0.0, 1.0);
                    var multiplier = 1.0 - _jitterFactor + (2.0 * _jitterFactor * sample);
                    var jitteredTicks = Math.Clamp(uncappedOrMax.Ticks * multiplier, 0.0, (double)_maxDelay.Ticks);
                    delay = TimeSpan.FromTicks((long)jitteredTicks);
                }
                else
                {
                    delay = uncappedOrMax;
                }
            }

            _currentBackoffDelay = delay;
            return delay;
        }
    }

    public bool RecordSuccess()
    {
        lock (_syncRoot)
        {
            var wasDegraded = _consecutiveFailures > 0;
            _consecutiveFailures = 0;
            _currentBackoffDelay = null;
            return wasDegraded;
        }
    }

    public void Reset()
    {
        lock (_syncRoot)
        {
            _consecutiveFailures = 0;
            _currentBackoffDelay = null;
        }
    }
}
