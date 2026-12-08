namespace Addor.Core.Tray;

/// <summary>
/// Marshals UI operations onto the application's UI thread.
/// </summary>
public interface IUiThreadDispatcher
{
    bool CheckAccess();

    void Invoke(Action action);

    void BeginInvoke(Action action);
}
