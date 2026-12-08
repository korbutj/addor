using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;

namespace Addor.Notifications;

/// <summary>
/// Abstraction for displaying native Windows toast notifications and routing user activations.
/// </summary>
public interface INativeToastAdapter : IDisposable
{
    void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions);

    bool HandleActivation(string? arguments);
}

/// <summary>
/// Displays <see cref="ToastScenario.Reminder"/> Windows toast notifications via
/// <see cref="ToastContentBuilder"/> and routes toast/button activations back to <see cref="INotificationService"/>.
/// </summary>
public sealed class WindowsNativeToastAdapter : INativeToastAdapter
{
    private const string ToastGroup = "addor-mentions";

    private readonly INotificationService _notificationService;
    private readonly ILogger<WindowsNativeToastAdapter>? _logger;
    private bool _isActivationSubscribed;
    private int _disposed;

    public WindowsNativeToastAdapter(
        INotificationService notificationService,
        ILogger<WindowsNativeToastAdapter>? logger = null,
        bool registerActivationHandler = true)
    {
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _logger = logger;

        if (registerActivationHandler)
        {
            try
            {
                ToastNotificationManagerCompat.OnActivated += OnToastActivated;
                _isActivationSubscribed = true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to subscribe to Windows toast activation events.");
            }
        }
    }

    public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        foreach (var mention in mentions)
        {
            if (mention is null || string.IsNullOrWhiteSpace(mention.Id))
            {
                continue;
            }

            try
            {
                var builder = CreateToastBuilder(mention);
                var tag = ComputeToastTag(mention.Id);

                builder.Show(toast =>
                {
                    toast.Tag = tag;
                    toast.Group = ToastGroup;
                });
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Failed to display native Windows toast for mention {MentionId}.",
                    mention.Id);
            }
        }
    }

    public bool HandleActivation(string? arguments)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return false;
        }

        if (!ToastActivationParser.TryParse(arguments, out var command) || command is null)
        {
            _logger?.LogDebug("Ignored unrecognized Windows toast activation arguments: '{Arguments}'.", arguments);
            return false;
        }

        return command.Action switch
        {
            ToastActivationAction.Open => _notificationService.OpenMention(command.MentionId),
            ToastActivationAction.Snooze => _notificationService.Snooze(
                command.MentionId,
                command.SnoozeDuration ?? TimeSpan.FromMinutes(ToastActivationParser.DefaultSnoozeMinutes)),
            ToastActivationAction.Dismiss => _notificationService.Dismiss(command.MentionId),
            _ => false
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_isActivationSubscribed)
        {
            try
            {
                ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Ignored error while unsubscribing Windows toast activation handler.");
            }
            finally
            {
                _isActivationSubscribed = false;
            }
        }
    }

    internal static ToastContentBuilder CreateToastBuilder(MentionNotificationViewModel mention)
    {
        ArgumentNullException.ThrowIfNull(mention);

        var openArgs = ToastActivationParser.BuildArguments(ToastActivationAction.Open, mention.Id);
        var snoozeArgs = ToastActivationParser.BuildArguments(
            ToastActivationAction.Snooze,
            mention.Id,
            TimeSpan.FromMinutes(ToastActivationParser.DefaultSnoozeMinutes));
        var dismissArgs = ToastActivationParser.BuildArguments(ToastActivationAction.Dismiss, mention.Id);

        var headerText = $"{mention.SourceBadgeText} {mention.ItemReference}: {mention.Title}".Trim();
        var bodyText = FormatBodyText(mention);

        return new ToastContentBuilder()
            .SetToastScenario(ToastScenario.Reminder)
            .AddToastActivationInfo(openArgs, ToastActivationType.Foreground)
            .AddText(headerText)
            .AddText(bodyText)
            .AddButton(new ToastButton("Open in Browser", openArgs))
            .AddButton(new ToastButton("Snooze 15m", snoozeArgs))
            .AddButton(new ToastButton("Dismiss", dismissArgs))
            .AddAudio(new ToastAudio { Silent = true });
    }

    internal static string ComputeToastTag(string mentionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(mentionId));
        return Convert.ToHexString(hash)[..16];
    }

    private static string FormatBodyText(MentionNotificationViewModel mention)
    {
        var sanitizedPreview = AlertBannerLayoutCalculator.SanitizePreview(mention.Snippet);
        var author = mention.AuthorDisplayName?.Trim();

        if (!string.IsNullOrWhiteSpace(author) && !string.IsNullOrWhiteSpace(sanitizedPreview))
        {
            return $"{author}: {sanitizedPreview}";
        }

        if (!string.IsNullOrWhiteSpace(sanitizedPreview))
        {
            return sanitizedPreview;
        }

        if (!string.IsNullOrWhiteSpace(author))
        {
            return author;
        }

        return mention.Project;
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        try
        {
            HandleActivation(e.Argument);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unhandled exception while processing Windows toast activation.");
        }
    }
}
