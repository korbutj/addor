namespace Addor.Core.Notifications;

/// <summary>
/// Abstraction over a corner alert banner window for testability and layout coordination.
/// </summary>
public interface IAlertBannerWindowHandle
{
    double Width { get; }

    double Height { get; }

    event EventHandler? Closed;

    event EventHandler? SizeChanged;

    void Show();

    void Close();

    void SetPosition(double left, double top);
}

/// <summary>
/// Manages visible stacked corner alert banners, queued overflow, and state synchronization.
/// </summary>
public interface IAlertBannerManager : IDisposable
{
    int VisibleCount { get; }

    int QueuedCount { get; }

    void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions);

    void DismissBanner(string mentionId);

    void DismissAll();
}
