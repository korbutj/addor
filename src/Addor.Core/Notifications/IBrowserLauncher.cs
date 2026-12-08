using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Launches external HTTP/HTTPS deep-link URLs in the user's default browser.
/// </summary>
public interface IBrowserLauncher
{
    bool TryOpenUrl(string url);
}

/// <summary>
/// Default <see cref="IBrowserLauncher"/> implementation using Windows shell execution.
/// </summary>
public sealed class ShellBrowserLauncher : IBrowserLauncher
{
    private readonly ILogger<ShellBrowserLauncher>? _logger;

    public ShellBrowserLauncher(ILogger<ShellBrowserLauncher>? logger = null)
    {
        _logger = logger;
    }

    public bool TryOpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _logger?.LogWarning("Cannot open notification URL because it is null or empty.");
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            _logger?.LogWarning("Refusing to open invalid or unsupported notification URL: {Url}", url);
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            };

            using var process = Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to launch browser for notification URL {Url}", uri.AbsoluteUri);
            return false;
        }
    }
}
