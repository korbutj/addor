using System.ComponentModel;

namespace Addor.Core.Notifications;

/// <summary>
/// View-model for a single corner alert banner displaying a mention notification and its actions.
/// </summary>
public sealed class AlertBannerViewModel : INotifyPropertyChanged
{
    private readonly Action<string>? _onOpen;
    private readonly Action<string>? _onDismiss;
    private readonly Action<string, TimeSpan>? _onSnooze;
    private readonly Action<string, bool>? _onPeekToggled;
    private readonly Action<string>? _onRetargetToClaude;

    private string _relativeTimestamp;
    private int _queuedOverflowCount;

    public AlertBannerViewModel(
        MentionNotificationViewModel mention,
        DateTimeOffset nowUtc,
        Action<string>? onOpen = null,
        Action<string>? onDismiss = null,
        Action<string, TimeSpan>? onSnooze = null,
        Action<string, bool>? onPeekToggled = null,
        Action<string>? onRetargetToClaude = null)
    {
        Mention = mention ?? throw new ArgumentNullException(nameof(mention));
        _onOpen = onOpen;
        _onDismiss = onDismiss;
        _onSnooze = onSnooze;
        _onPeekToggled = onPeekToggled;
        _onRetargetToClaude = onRetargetToClaude;

        PreviewText = AlertBannerLayoutCalculator.SanitizePreview(mention.Snippet);
        FullMessage = string.IsNullOrWhiteSpace(mention.FullMessage)
            ? string.Empty
            : mention.FullMessage.Trim();
        HasPeekableMessage = !string.IsNullOrWhiteSpace(FullMessage)
            && (FullMessage.Contains('\n')
                || FullMessage.Contains('\r')
                || !string.Equals(FullMessage, PreviewText, StringComparison.Ordinal));
        _relativeTimestamp = AlertBannerLayoutCalculator.FormatRelativeTimestamp(mention.MentionedAtUtc, nowUtc);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? OpenRequested;

    public event EventHandler? DismissRequested;

    public event EventHandler<TimeSpan>? SnoozeRequested;

    public event EventHandler<bool>? PeekExpandedChanged;

    public MentionNotificationViewModel Mention { get; }

    public string Id => Mention.Id;

    public NotificationSourceKind SourceKind => Mention.SourceKind;

    public string SourceBadgeText => Mention.SourceBadgeText;

    public NotificationTriageCategory TriageCategory => Mention.TriageCategory;

    public bool HasTriageCategory => Mention.HasTriageCategory;

    public string TriageBadgeText => Mention.TriageBadgeText;

    public IReadOnlyList<string> Tags => Mention.Tags;

    public bool HasTags => Mention.HasTags;

    public string ItemReference => Mention.ItemReference;

    public string Title => Mention.Title;

    public string AuthorDisplayName => Mention.AuthorDisplayName;

    public string PreviewText { get; }

    public string FullMessage { get; }

    public bool HasPeekableMessage { get; }

    public bool IsPeekExpanded { get; private set; }

    public string PeekButtonText => IsPeekExpanded ? "Hide" : "Peek";

    public string RelativeTimestamp => _relativeTimestamp;

    public int QueuedOverflowCount => _queuedOverflowCount;

    public bool HasOverflow => _queuedOverflowCount > 0;

    public string OverflowText => _queuedOverflowCount > 0
        ? $"+{_queuedOverflowCount} more queued"
        : string.Empty;

    public void Open()
    {
        _onOpen?.Invoke(Id);
        OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dismiss()
    {
        _onDismiss?.Invoke(Id);
        DismissRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Snooze5Minutes() => Snooze(TimeSpan.FromMinutes(5));

    public void Snooze15Minutes() => Snooze(TimeSpan.FromMinutes(15));

    public void Snooze30Minutes() => Snooze(TimeSpan.FromMinutes(30));

    public void Snooze(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Snooze duration cannot be negative.");
        }

        _onSnooze?.Invoke(Id, duration);
        SnoozeRequested?.Invoke(this, duration);
    }

    public bool CanRetargetToClaude => _onRetargetToClaude is not null;

    public void RetargetToClaude()
    {
        _onRetargetToClaude?.Invoke(Id);
    }

    public void TogglePeek() => SetPeekExpanded(!IsPeekExpanded);

    public void SetPeekExpanded(bool expanded)
    {
        var target = expanded && HasPeekableMessage;
        if (IsPeekExpanded == target)
        {
            return;
        }

        IsPeekExpanded = target;
        OnPropertyChanged(nameof(IsPeekExpanded));
        OnPropertyChanged(nameof(PeekButtonText));
        _onPeekToggled?.Invoke(Id, IsPeekExpanded);
        PeekExpandedChanged?.Invoke(this, IsPeekExpanded);
    }

    public void UpdateOverflowCount(int count)
    {
        var normalized = Math.Max(0, count);
        if (_queuedOverflowCount == normalized)
        {
            return;
        }

        var hadOverflow = HasOverflow;
        _queuedOverflowCount = normalized;
        OnPropertyChanged(nameof(QueuedOverflowCount));
        if (hadOverflow != HasOverflow)
        {
            OnPropertyChanged(nameof(HasOverflow));
        }

        OnPropertyChanged(nameof(OverflowText));
    }

    public void RefreshTimestamp(DateTimeOffset nowUtc)
    {
        var formatted = AlertBannerLayoutCalculator.FormatRelativeTimestamp(Mention.MentionedAtUtc, nowUtc);
        if (string.Equals(_relativeTimestamp, formatted, StringComparison.Ordinal))
        {
            return;
        }

        _relativeTimestamp = formatted;
        OnPropertyChanged(nameof(RelativeTimestamp));
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
