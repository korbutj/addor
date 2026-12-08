namespace Addor.Core.Shell;

/// <summary>
/// Coordinates graceful application shutdown across shell and background components.
/// </summary>
public interface IAppLifecycle
{
    event EventHandler? ShutdownRequested;

    bool IsShuttingDown { get; }

    void RequestShutdown();
}

/// <summary>
/// Default thread-safe implementation of <see cref="IAppLifecycle"/>.
/// </summary>
public sealed class AppLifecycle : IAppLifecycle
{
    private int _shuttingDown;

    public event EventHandler? ShutdownRequested;

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1;

    public void RequestShutdown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1)
        {
            return;
        }

        ShutdownRequested?.Invoke(this, EventArgs.Empty);
    }
}
