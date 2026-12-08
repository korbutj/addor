namespace Addor.Core.Infrastructure;

/// <summary>
/// Enforces single-instance execution using a named Windows mutex.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\Addor.SingleInstance";

    private Mutex? _mutex;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    /// <summary>
    /// Attempts to acquire the default single-instance mutex.
    /// </summary>
    public static bool TryAcquire(out SingleInstanceGuard? guard) =>
        TryAcquire(DefaultMutexName, out guard);

    /// <summary>
    /// Attempts to acquire a named mutex without blocking.
    /// </summary>
    public static bool TryAcquire(string mutexName, out SingleInstanceGuard? guard)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);

        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            guard = null;
            return false;
        }

        guard = new SingleInstanceGuard(mutex);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Ignore if current thread no longer owns the mutex during teardown.
        }
        finally
        {
            mutex.Dispose();
        }
    }
}
