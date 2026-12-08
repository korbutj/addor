namespace Addor.Core.Notifications;

/// <summary>
/// Abstraction over the WPF mention history window for testability.
/// </summary>
public interface IMentionHistoryWindowHandle
{
    event EventHandler? Closed;

    void SetBounds(PopoverBounds bounds);

    void ShowAndActivate();

    void Close();
}

/// <summary>
/// Controls the tray-anchored mention history popover lifecycle.
/// </summary>
public interface IMentionHistoryPopoverService : IDisposable
{
    bool IsOpen { get; }

    void Toggle();

    void Show();

    void Hide();
}
