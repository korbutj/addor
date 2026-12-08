namespace Addor.Tray;

/// <summary>
/// Marshals UI operations onto the application's UI thread.
/// </summary>
public interface IUiThreadDispatcher
{
    bool CheckAccess();

    void Invoke(Action action);

    void BeginInvoke(Action action);
}

/// <summary>
/// Default <see cref="IUiThreadDispatcher"/> backed by the active WPF <see cref="System.Windows.Threading.Dispatcher"/>,
/// falling back to <see cref="SynchronizationContext.Current"/> or direct invocation when no dispatcher exists.
/// </summary>
public sealed class WpfUiThreadDispatcher : IUiThreadDispatcher
{
    public bool CheckAccess()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher is null || dispatcher.CheckAccess();
    }

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.Invoke(action);
            }

            return;
        }

        var syncContext = SynchronizationContext.Current;
        if (syncContext is not null)
        {
            syncContext.Send(static state => ((Action)state!)(), action);
            return;
        }

        action();
    }

    public void BeginInvoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }

            return;
        }

        var syncContext = SynchronizationContext.Current;
        if (syncContext is not null)
        {
            syncContext.Post(static state => ((Action)state!)(), action);
            return;
        }

        action();
    }
}
