using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Routes raised mention notifications to the currently configured presentation channel and alert sound player.
/// </summary>
public interface INotificationDispatcher
{
    void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions);
}

/// <summary>
/// Dispatches mention notifications dynamically according to <see cref="IConfigService.Current"/>:
/// <see cref="NotificationMode.Banner"/>, <see cref="NotificationMode.NativeToast"/>, or <see cref="NotificationMode.Silent"/>.
/// </summary>
public sealed class NotificationDispatcher : INotificationDispatcher
{
    private readonly IConfigService _configService;
    private readonly IAlertBannerManager _bannerManager;
    private readonly INativeToastAdapter _nativeToastAdapter;
    private readonly IAlertSoundPlayer _soundPlayer;
    private readonly ILogger<NotificationDispatcher>? _logger;

    public NotificationDispatcher(
        IConfigService configService,
        IAlertBannerManager bannerManager,
        INativeToastAdapter nativeToastAdapter,
        IAlertSoundPlayer soundPlayer,
        ILogger<NotificationDispatcher>? logger = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _bannerManager = bannerManager ?? throw new ArgumentNullException(nameof(bannerManager));
        _nativeToastAdapter = nativeToastAdapter ?? throw new ArgumentNullException(nameof(nativeToastAdapter));
        _soundPlayer = soundPlayer ?? throw new ArgumentNullException(nameof(soundPlayer));
        _logger = logger;
    }

    public void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);

        if (mentions.Count == 0)
        {
            return;
        }

        var mode = _configService.Current.NotificationMode;
        switch (mode)
        {
            case NotificationMode.Silent:
                _logger?.LogDebug("Suppressed {Count} notification(s) because NotificationMode is Silent.", mentions.Count);
                return;

            case NotificationMode.Banner:
                _bannerManager.ShowMentions(mentions);
                _soundPlayer.TryPlayAlertSound();
                break;

            case NotificationMode.NativeToast:
                _nativeToastAdapter.ShowMentions(mentions);
                _soundPlayer.TryPlayAlertSound();
                break;

            default:
                _logger?.LogWarning("Unknown NotificationMode '{Mode}'. Falling back to Banner mode.", mode);
                _bannerManager.ShowMentions(mentions);
                _soundPlayer.TryPlayAlertSound();
                break;
        }
    }
}
