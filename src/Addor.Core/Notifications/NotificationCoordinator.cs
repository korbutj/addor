using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.PullRequests;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Core.WorkItems;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Connects Work Item and Pull Request polling events to <see cref="INotificationService"/>,
/// <see cref="INotificationDispatcher"/>, and <see cref="ITrayController"/>.
/// </summary>
public sealed class NotificationCoordinator : IHostedService, IDisposable
{
    public const int DefaultMaxTriageConcurrency = 3;

    private readonly INotificationService _notificationService;
    private readonly INotificationDispatcher _dispatcher;
    private readonly ITrayController _trayController;
    private readonly IWorkItemMentionPoller _workItemPoller;
    private readonly IPullRequestPollingService _pullRequestPoller;
    private readonly ILogger<NotificationCoordinator>? _logger;
    private readonly IConfigService? _configService;
    private readonly INotificationTriageClassifier? _triageClassifier;
    private readonly IClaudeAutoLaunchService? _autoLaunchService;
    private readonly SemaphoreSlim _triageConcurrencyLimiter;

    private CancellationTokenSource? _shutdownCts;
    private bool _started;
    private int _disposed;

    public NotificationCoordinator(
        INotificationService notificationService,
        INotificationDispatcher dispatcher,
        ITrayController trayController,
        IWorkItemMentionPoller workItemPoller,
        IPullRequestPollingService pullRequestPoller,
        ILogger<NotificationCoordinator>? logger = null,
        IConfigService? configService = null,
        INotificationTriageClassifier? triageClassifier = null,
        int maxTriageConcurrency = DefaultMaxTriageConcurrency,
        IClaudeAutoLaunchService? autoLaunchService = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTriageConcurrency, 1);

        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));
        _workItemPoller = workItemPoller ?? throw new ArgumentNullException(nameof(workItemPoller));
        _pullRequestPoller = pullRequestPoller ?? throw new ArgumentNullException(nameof(pullRequestPoller));
        _logger = logger;
        _configService = configService;
        _triageClassifier = triageClassifier;
        _autoLaunchService = autoLaunchService;
        _triageConcurrencyLimiter = new SemaphoreSlim(maxTriageConcurrency, maxTriageConcurrency);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || _started)
        {
            return Task.CompletedTask;
        }

        var nextShutdownCts = new CancellationTokenSource();
        var previousShutdownCts = Interlocked.Exchange(ref _shutdownCts, nextShutdownCts);
        if (previousShutdownCts is not null)
        {
            CancelAndDisposeShutdownCts(previousShutdownCts);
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
        CancelShutdown();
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

        var shutdownCts = Interlocked.Exchange(ref _shutdownCts, null);
        if (shutdownCts is not null)
        {
            CancelAndDisposeShutdownCts(shutdownCts);
        }

        _triageConcurrencyLimiter.Dispose();
    }

    private void CancelShutdown()
    {
        var shutdownCts = Volatile.Read(ref _shutdownCts);
        if (shutdownCts is null)
        {
            return;
        }

        try
        {
            shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void CancelAndDisposeShutdownCts(CancellationTokenSource shutdownCts)
    {
        try
        {
            shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            shutdownCts.Dispose();
        }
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

        ProcessIncomingNotifications(notifications);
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

        ProcessIncomingNotifications(notifications);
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

        ProcessIncomingNotifications(notifications);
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

        ProcessIncomingNotifications(notifications);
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

        ProcessIncomingNotifications(notifications);
    }

    private void ProcessIncomingNotifications(MentionNotification[] notifications)
    {
        if (notifications.Length == 0)
        {
            return;
        }

        if (_configService is null || _triageClassifier is null || !_configService.Current.TriageEnabled)
        {
            var taggedNotifications = notifications
                .Select(WithDeterministicTags)
                .ToArray();
            _notificationService.AddMentions(taggedNotifications);
            return;
        }

        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        var config = _configService.Current;
        var shutdownToken = Volatile.Read(ref _shutdownCts)?.Token ?? CancellationToken.None;
        if (shutdownToken.IsCancellationRequested)
        {
            return;
        }

        _ = ClassifyAndDispatchBatchAsync(notifications, config, shutdownToken);
    }

    private async Task ClassifyAndDispatchBatchAsync(
        MentionNotification[] notifications,
        AppConfig config,
        CancellationToken shutdownToken)
    {
        var fallbackCategory = config.TriageFallbackCategory;

        try
        {
            var settings = TriageEndpointSettings.FromConfig(config);

            var classificationTasks = notifications.Select(notification =>
                ClassifyNotificationAsync(notification, settings, shutdownToken));
            var classifiedNotifications = await Task.WhenAll(classificationTasks).ConfigureAwait(false);

            if (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            var addedMentions = _notificationService.AddMentions(classifiedNotifications);

            if (_autoLaunchService is not null && addedMentions.Count > 0)
            {
                var addedIds = new HashSet<string>(
                    addedMentions.Select(m => m.Id),
                    StringComparer.OrdinalIgnoreCase);
                var newlyAddedNotifications = classifiedNotifications
                    .Where(n => !string.IsNullOrWhiteSpace(n.Id) && addedIds.Contains(n.Id.Trim()))
                    .ToArray();

                if (newlyAddedNotifications.Length > 0)
                {
                    _ = TriggerAutoLaunchesAsync(newlyAddedNotifications, shutdownToken);
                }
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
        {
        }
        catch (Exception ex)
        {
            if (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            _logger?.LogWarning(
                ex,
                "Unexpected failure during pre-dispatch triage batch for {Count} notification(s); falling back to {FallbackCategory}.",
                notifications.Length,
                fallbackCategory);

            var fallbackNotifications = notifications
                .Select(notification => WithDeterministicTags(notification) with { TriageCategory = fallbackCategory })
                .ToArray();

            try
            {
                _notificationService.AddMentions(fallbackNotifications);
            }
            catch (Exception dispatchEx)
            {
                _logger?.LogError(
                    dispatchEx,
                    "Failed to dispatch {Count} fallback notification(s) after triage failure.",
                    fallbackNotifications.Length);
            }
        }
    }

    private async Task<MentionNotification> ClassifyNotificationAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken shutdownToken)
    {
        var semaphoreAcquired = false;

        try
        {
            await _triageConcurrencyLimiter.WaitAsync(shutdownToken).ConfigureAwait(false);
            semaphoreAcquired = true;

            shutdownToken.ThrowIfCancellationRequested();

            using var itemTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            itemTimeoutCts.CancelAfter(settings.Timeout);

            var triageResult = await _triageClassifier!
                .ClassifyAndTagAsync(notification, settings, itemTimeoutCts.Token)
                .ConfigureAwait(false);

            return notification with
            {
                TriageCategory = triageResult.Category,
                Priority = triageResult.Priority,
                Tags = NotificationTagExtractor.MergeTags(notification.Tags, triageResult.Tags)
            };
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
        {
            throw new OperationCanceledException(shutdownToken);
        }
        catch (OperationCanceledException ex)
        {
            _logger?.LogWarning(
                ex,
                "Triage classification timed out after {TimeoutSeconds}s for notification {NotificationId}; falling back to {FallbackCategory}.",
                settings.Timeout.TotalSeconds,
                notification.Id,
                settings.FallbackCategory);

            return WithDeterministicTags(notification) with { TriageCategory = settings.FallbackCategory };
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Triage classification failed for notification {NotificationId}; falling back to {FallbackCategory}.",
                notification.Id,
                settings.FallbackCategory);

            return WithDeterministicTags(notification) with { TriageCategory = settings.FallbackCategory };
        }
        finally
        {
            if (semaphoreAcquired)
            {
                try
                {
                    _triageConcurrencyLimiter.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task TriggerAutoLaunchesAsync(
        MentionNotification[] notifications,
        CancellationToken shutdownToken)
    {
        foreach (var notification in notifications)
        {
            if (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            try
            {
                await _autoLaunchService!.TryAutoLaunchAsync(notification, shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException) when (shutdownToken.IsCancellationRequested || Volatile.Read(ref _disposed) == 1)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Unexpected failure during Claude auto-launch for notification {NotificationId}.",
                    notification.Id);
            }
        }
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

    private static MentionNotification WithDeterministicTags(MentionNotification notification) =>
        notification with
        {
            Tags = NotificationTagExtractor.MergeTags(notification.Tags, NotificationTagExtractor.Extract(notification))
        };
}
