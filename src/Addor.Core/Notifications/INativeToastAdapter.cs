namespace Addor.Core.Notifications;

/// <summary>
/// Abstraction for displaying native Windows toast notifications and routing user activations.
/// </summary>
public interface INativeToastAdapter : IDisposable
{
    void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions);

    bool HandleActivation(string? arguments);
}
