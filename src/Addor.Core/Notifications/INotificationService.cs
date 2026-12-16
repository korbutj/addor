using System.Collections.ObjectModel;
using System.ComponentModel;
using Addor.Core.Triage;

namespace Addor.Core.Notifications;

/// <summary>
/// Coordinates mention notifications, unread counts, snooze re-triggers, browser opening, and state persistence.
/// </summary>
public interface INotificationService : INotifyPropertyChanged, IDisposable
{
    int UnreadCount { get; }

    ObservableCollection<MentionNotificationViewModel> Mentions { get; }

    event EventHandler<NotificationRaisedEventArgs>? NotificationRaised;

    event EventHandler<UnreadCountChangedEventArgs>? UnreadCountChanged;

    event EventHandler<MentionStateChangedEventArgs>? MentionStateChanged;

    void Load();

    IReadOnlyList<MentionNotificationViewModel> AddMentions(IEnumerable<MentionNotification> mentions);

    MentionNotificationViewModel? FindById(string mentionId);

    bool OpenMention(string mentionId);

    bool MarkRead(string mentionId);

    bool MarkUnread(string mentionId);

    int MarkAllRead();

    bool Dismiss(string mentionId);

    bool Archive(string mentionId);

    bool Unarchive(string mentionId);

    bool Snooze(string mentionId, TimeSpan duration);

    bool UpdateTriageCategory(string mentionId, NotificationTriageCategory category);

    int UpdateTriageCategories(IReadOnlyDictionary<string, NotificationTriageCategory> categoriesById);

    bool UpdateTriageResult(
        string mentionId,
        NotificationTriageCategory category,
        IReadOnlyList<string> tags,
        NotificationPriority priority = NotificationPriority.Unknown);

    int UpdateTriageResults(IReadOnlyDictionary<string, (NotificationTriageCategory Category, IReadOnlyList<string> Tags)> resultsById);

    int UpdateTriageResults(IReadOnlyDictionary<string, NotificationTriageResult> resultsById);
}
