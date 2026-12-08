using Addor.Configuration;
using Addor.Notifications;
using Addor.Tray;
using Microsoft.Extensions.Logging;

namespace Addor.Triage;

/// <summary>
/// Re-runs AI triage classification on existing notifications in <see cref="INotificationService"/>.
/// </summary>
public sealed class NotificationTriageService : INotificationTriageService
{
    public const int DefaultMaxConcurrency = NotificationCoordinator.DefaultMaxTriageConcurrency;

    private readonly INotificationService _notificationService;
    private readonly INotificationTriageClassifier _triageClassifier;
    private readonly IConfigService _configService;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly ILogger<NotificationTriageService>? _logger;
    private readonly SemaphoreSlim _concurrencyLimiter;
    private int _disposed;

    public NotificationTriageService(
        INotificationService notificationService,
        INotificationTriageClassifier triageClassifier,
        IConfigService configService,
        IUiThreadDispatcher? uiDispatcher = null,
        ILogger<NotificationTriageService>? logger = null,
        int maxConcurrency = DefaultMaxConcurrency)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _triageClassifier = triageClassifier ?? throw new ArgumentNullException(nameof(triageClassifier));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _uiDispatcher = uiDispatcher ?? new WpfUiThreadDispatcher();
        _logger = logger;
        _concurrencyLimiter = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public async Task<NotificationTriageCategory?> RetriageItemAsync(
        string mentionId,
        TriageEndpointSettings? settingsOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mentionId) || Volatile.Read(ref _disposed) == 1)
        {
            return null;
        }

        var mention = _notificationService.FindById(mentionId);
        if (mention is null)
        {
            return null;
        }

        var settings = ResolveSettings(settingsOverride);
        SetTriagingState(mention, true);

        try
        {
            var category = await ClassifySingleAsync(mention.ToNotification(), settings, cancellationToken)
                .ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) == 1)
            {
                return null;
            }

            _notificationService.UpdateTriageCategory(mention.Id, category);
            return category;
        }
        finally
        {
            SetTriagingState(mention, false);
        }
    }

    public async Task<RetriageAllResult> RetriageAllAsync(
        TriageEndpointSettings? settingsOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return new RetriageAllResult(0, 0, 0, 0, 0);
        }

        var snapshot = SnapshotMentions();
        if (snapshot.Count == 0)
        {
            return new RetriageAllResult(0, 0, 0, 0, 0);
        }

        var settings = ResolveSettings(settingsOverride);
        foreach (var mention in snapshot)
        {
            SetTriagingState(mention, true);
        }

        try
        {
            var tasks = snapshot.Select(async mention =>
            {
                try
                {
                    var category = await ClassifySingleAsync(mention.ToNotification(), settings, cancellationToken)
                        .ConfigureAwait(false);
                    return (mention.Id, Category: category);
                }
                finally
                {
                    SetTriagingState(mention, false);
                }
            });

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 1)
            {
                return new RetriageAllResult(snapshot.Count, 0, 0, 0, 0);
            }

            var updates = new Dictionary<string, NotificationTriageCategory>(results.Length, StringComparer.OrdinalIgnoreCase);
            var aiCount = 0;
            var h00manCount = 0;
            var unknownCount = 0;

            foreach (var (id, category) in results)
            {
                updates[id] = category;
                switch (category)
                {
                    case NotificationTriageCategory.Ai:
                        aiCount++;
                        break;
                    case NotificationTriageCategory.H00man:
                        h00manCount++;
                        break;
                    default:
                        unknownCount++;
                        break;
                }
            }

            var updatedCount = _notificationService.UpdateTriageCategories(updates);
            return new RetriageAllResult(snapshot.Count, updatedCount, aiCount, h00manCount, unknownCount);
        }
        finally
        {
            foreach (var mention in snapshot)
            {
                SetTriagingState(mention, false);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _concurrencyLimiter.Dispose();
    }

    private List<MentionNotificationViewModel> SnapshotMentions()
    {
        List<MentionNotificationViewModel>? snapshot = null;
        _uiDispatcher.Invoke(() =>
        {
            snapshot = _notificationService.Mentions.ToList();
        });

        return snapshot ?? [];
    }

    private void SetTriagingState(MentionNotificationViewModel mention, bool isTriaging)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        try
        {
            _uiDispatcher.Invoke(() =>
            {
                mention.IsTriaging = isTriaging;
            });
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private TriageEndpointSettings ResolveSettings(TriageEndpointSettings? settingsOverride)
    {
        if (settingsOverride is not null)
        {
            var clampedOverrideSeconds = Math.Clamp(
                (int)Math.Round(settingsOverride.Timeout.TotalSeconds),
                AppConfig.MinTriageTimeoutSeconds,
                AppConfig.MaxTriageTimeoutSeconds);
            return settingsOverride with { Timeout = TimeSpan.FromSeconds(clampedOverrideSeconds) };
        }

        var config = _configService.Current;
        var clampedTimeoutSeconds = Math.Clamp(
            config.TriageTimeoutSeconds,
            AppConfig.MinTriageTimeoutSeconds,
            AppConfig.MaxTriageTimeoutSeconds);

        return new TriageEndpointSettings(
            config.TriageEndpointUrl,
            config.TriageModelName,
            TimeSpan.FromSeconds(clampedTimeoutSeconds),
            config.TriageFallbackCategory);
    }

    private async Task<NotificationTriageCategory> ClassifySingleAsync(
        MentionNotification notification,
        TriageEndpointSettings settings,
        CancellationToken cancellationToken)
    {
        var semaphoreAcquired = false;

        try
        {
            await _concurrencyLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            semaphoreAcquired = true;

            cancellationToken.ThrowIfCancellationRequested();

            using var itemTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            itemTimeoutCts.CancelAfter(settings.Timeout);

            return await _triageClassifier
                .ClassifyAsync(notification, settings, itemTimeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) == 1)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException ex)
        {
            _logger?.LogWarning(
                ex,
                "Re-triage classification timed out after {TimeoutSeconds}s for notification {NotificationId}; falling back to {FallbackCategory}.",
                settings.Timeout.TotalSeconds,
                notification.Id,
                settings.FallbackCategory);

            return settings.FallbackCategory;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Re-triage classification failed for notification {NotificationId}; falling back to {FallbackCategory}.",
                notification.Id,
                settings.FallbackCategory);

            return settings.FallbackCategory;
        }
        finally
        {
            if (semaphoreAcquired)
            {
                try
                {
                    _concurrencyLimiter.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }
}
