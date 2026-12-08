using Addor.PullRequests;
using Addor.Tray;
using Addor.WorkItems;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Addor.Notifications;

/// <summary>
/// Connects Work Item and Pull Request polling events to <see cref="INotificationService"/>,
/// <see cref="INotificationDispatcher"/>, and <see cref="ITrayController"/>.
/// </summary>
public sealed class NotificationCoordinator : IHostedService, IDisposable
{
    private readonly INotificationService _notificationService;
    private readonly INotificationDispatcher _dispatcher;
    private readonly ITrayController _trayController;
    private readonly IWorkItemMentionPoller _workItemPoller;
    private readonly IPullRequestPollingService _pullRequestPoller;
    private readonly ILogger<NotificationCoordinator>? _logger;

    private bool _started;
    private int _disposed;

    public NotificationCoordinator(
        INotificationService notificationService,
        INotificationDispatcher dispatcher,
        ITrayController trayController,
        IWorkItemMentionPoller workItemPoller,
        IPullRequestPollingService pullRequestPoller,
        ILogger<NotificationCoordinator>? logger = null)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));
        _workItemPoller = workItemPoller ?? throw new ArgumentNullException(nameof(workItemPoller));
        _pullRequestPoller = pullRequestPoller ?? throw new ArgumentNullException(nameof(pullRequestPoller));
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || _started)
        {
            return Task.CompletedTask;
        }

        _notificationService.Load();
        _trayController.SetUnreadCount(_notificationService.UnreadCount);

        _workItemPoller.MentionsDetected += OnWorkItemMentionsDetected;
        _workItemPoller.AssignmentAlertsDetected += OnWorkItemAssignmentAlertsDetected;
        _pullRequestPoller.MentionsDetected += OnPullRequestMentionsDetected;
        _pullRequestPoller.ReviewerAlertsDetected += OnPullRequestReviewerAlertsDetected;
        _pullRequestPoller.OwnedPrCommentAlertsDetected += OnOwnedPrCommentAlertsDetected;
        _notificationService.NotificationRaised += OnNotificationRaised;

        _started = true;
        _logger?.LogInformation(
            "NotificationCoordinator started with {UnreadCount} persisted unread mention(s).",
            _notificationService.UnreadCount);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Unsubscribe();
    }

    private void Unsubscribe()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        _workItemPoller.MentionsDetected -= OnWorkItemMentionsDetected;
        _workItemPoller.AssignmentAlertsDetected -= OnWorkItemAssignmentAlertsDetected;
        _pullRequestPoller.MentionsDetected -= OnPullRequestMentionsDetected;
        _pullRequestPoller.ReviewerAlertsDetected -= OnPullRequestReviewerAlertsDetected;
        _pullRequestPoller.OwnedPrCommentAlertsDetected -= OnOwnedPrCommentAlertsDetected;
        _notificationService.NotificationRaised -= OnNotificationRaised;
    }

    private void OnWorkItemMentionsDetected(object? sender, WorkItemMentionsDetectedEventArgs e)
    {
        if (e.Mentions.Count == 0)
        {
            return;
        }

        var notifications = e.Mentions
            .Select(MentionNotification.FromWorkItemMention)
            .ToArray();

        _notificationService.AddMentions(notifications);
    }

    private void OnWorkItemAssignmentAlertsDetected(object? sender, WorkItemAssignmentAlertsDetectedEventArgs e)
    {
        if (e.Alerts.Count == 0)
        {
            return;
        }

        var notifications = e.Alerts
            .Select(MentionNotification.FromWorkItemAssignmentAlert)
            .ToArray();

        _notificationService.AddMentions(notifications);
    }

    private void OnPullRequestMentionsDetected(object? sender, PullRequestMentionsDetectedEventArgs e)
    {
        if (e.Mentions.Count == 0)
        {
            return;
        }

        var notifications = e.Mentions
            .Select(MentionNotification.FromPullRequestMention)
            .ToArray();

        _notificationService.AddMentions(notifications);
    }

    private void OnPullRequestReviewerAlertsDetected(object? sender, PullRequestReviewerAlertsDetectedEventArgs e)
    {
        if (e.Alerts.Count == 0)
        {
            return;
        }

        var notifications = e.Alerts
            .Select(MentionNotification.FromPullRequestReviewerAlert)
            .ToArray();

        _notificationService.AddMentions(notifications);
    }

    private void OnOwnedPrCommentAlertsDetected(object? sender, PullRequestOwnedCommentAlertsDetectedEventArgs e)
    {
        if (e.Alerts.Count == 0)
        {
            return;
        }

        var notifications = e.Alerts
            .Select(MentionNotification.FromOwnedPullRequestCommentAlert)
            .ToArray();

        _notificationService.AddMentions(notifications);
    }

    private void OnNotificationRaised(object? sender, NotificationRaisedEventArgs e)
    {
        if (e.Mentions.Count == 0)
        {
            return;
        }

        if (_trayController.CurrentStatus == TrayStatus.Paused)
        {
            _logger?.LogDebug(
                "Tray is paused/snoozed; suppressing desktop popup for {Count} mention(s) while preserving unread badge and history.",
                e.Mentions.Count);
            return;
        }

        _dispatcher.Dispatch(e.Mentions);
    }
}
