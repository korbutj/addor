namespace Addor.Core.Configuration;

/// <summary>
/// Controls how desktop notifications are presented for new mentions and reviewer alerts.
/// </summary>
public enum NotificationMode
{
    Banner = 0,
    NativeToast = 1,
    Silent = 2
}
