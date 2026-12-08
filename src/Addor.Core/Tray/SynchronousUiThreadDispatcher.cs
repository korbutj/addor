namespace Addor.Core.Tray;

/// <summary>
/// UI-agnostic <see cref="IUiThreadDispatcher"/> that executes actions synchronously on the calling thread.
/// </summary>
public sealed class SynchronousUiThreadDispatcher : IUiThreadDispatcher
{
    public bool CheckAccess() => true;

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }

    public void BeginInvoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}
