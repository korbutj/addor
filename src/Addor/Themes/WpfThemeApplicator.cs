using Addor.Core.Themes;
using System.IO.Packaging;
using System.Runtime.CompilerServices;
using System.Windows;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Themes;

/// <summary>
/// Loads Light/Dark WPF resource dictionaries and swaps them cleanly on the active resource dictionary.
/// </summary>
public sealed class WpfThemeApplicator : IWpfThemeApplicator
{
    internal const string LightThemePackUri = "pack://application:,,,/addor;component/Themes/LightTheme.xaml";
    internal const string DarkThemePackUri = "pack://application:,,,/addor;component/Themes/DarkTheme.xaml";

    private readonly IThemeService _themeService;
    private readonly IUiThreadDispatcher _uiThreadDispatcher;
    private readonly Func<ResourceDictionary?> _resourceDictionaryProvider;
    private readonly ILogger<WpfThemeApplicator> _logger;
    private readonly object _syncRoot = new();

    private ResourceDictionary? _activeThemeDictionary;
    private bool _initialized;
    private bool _disposed;

    public WpfThemeApplicator(
        IThemeService themeService,
        IUiThreadDispatcher uiThreadDispatcher,
        Func<ResourceDictionary?>? resourceDictionaryProvider = null,
        ILogger<WpfThemeApplicator>? logger = null)
    {
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _uiThreadDispatcher = uiThreadDispatcher ?? throw new ArgumentNullException(nameof(uiThreadDispatcher));
        _resourceDictionaryProvider = resourceDictionaryProvider ?? (() => System.Windows.Application.Current?.Resources);
        _logger = logger ?? NullLogger<WpfThemeApplicator>.Instance;
    }

    public void Initialize()
    {
        lock (_syncRoot)
        {
            if (_disposed || _initialized)
            {
                return;
            }

            _initialized = true;
            _themeService.ThemeChanged += OnThemeChanged;
        }

        ApplyTheme(_themeService.CurrentTheme);
    }

    public void ApplyTheme(EffectiveTheme theme)
    {
        if (_disposed)
        {
            return;
        }

        var targetResources = _resourceDictionaryProvider();
        if (targetResources is null)
        {
            _logger.LogDebug(
                "Skipping WPF theme application for {Theme} because no target ResourceDictionary is available.",
                theme);
            return;
        }

        _activeThemeDictionary = ApplyThemeCore(targetResources, theme, _activeThemeDictionary);
        _logger.LogInformation("Applied WPF theme {Theme}.", theme);
    }

    public void Dispose()
    {
        bool shouldUnsubscribe;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldUnsubscribe = _initialized;
        }

        if (shouldUnsubscribe)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }
    }

    internal static ResourceDictionary LoadThemeDictionary(EffectiveTheme theme)
    {
        var uri = GetThemeUri(theme);
        return new ResourceDictionary { Source = uri };
    }

    internal static void ApplyTheme(ResourceDictionary targetResources, EffectiveTheme theme)
    {
        ArgumentNullException.ThrowIfNull(targetResources);
        _ = ApplyThemeCore(targetResources, theme, trackedDictionary: null);
    }

    private static ResourceDictionary ApplyThemeCore(
        ResourceDictionary targetResources,
        EffectiveTheme theme,
        ResourceDictionary? trackedDictionary)
    {
        var nextDictionary = LoadThemeDictionary(theme);
        var merged = targetResources.MergedDictionaries;

        var matchingIndices = new List<int>();
        for (var i = 0; i < merged.Count; i++)
        {
            var existing = merged[i];
            if (ReferenceEquals(existing, trackedDictionary) || IsThemeDictionary(existing))
            {
                matchingIndices.Add(i);
            }
        }

        if (matchingIndices.Count == 0)
        {
            merged.Add(nextDictionary);
        }
        else
        {
            var firstIndex = matchingIndices[0];
            merged[firstIndex] = nextDictionary;

            for (var i = matchingIndices.Count - 1; i >= 1; i--)
            {
                merged.RemoveAt(matchingIndices[i]);
            }
        }

        return nextDictionary;
    }

    private static Uri GetThemeUri(EffectiveTheme theme)
    {
        EnsurePackUriSchemeRegistered();
        var uriString = theme == EffectiveTheme.Dark ? DarkThemePackUri : LightThemePackUri;
        return new Uri(uriString, UriKind.Absolute);
    }

    private static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        var source = dictionary.Source;
        if (source is null || !source.IsAbsoluteUri)
        {
            return false;
        }

        EnsurePackUriSchemeRegistered();
        var lightUri = new Uri(LightThemePackUri, UriKind.Absolute);
        var darkUri = new Uri(DarkThemePackUri, UriKind.Absolute);

        return Uri.Compare(source, lightUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0 ||
               Uri.Compare(source, darkUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static void EnsurePackUriSchemeRegistered()
    {
        if (!UriParser.IsKnownScheme(PackUriHelper.UriSchemePack))
        {
            _ = PackUriHelper.UriSchemePack;
        }

        // Ensure WPF's Application static initializer has registered the application:// pack container
        // even when themes are loaded before an Application instance exists (e.g., in unit tests).
        RuntimeHelpers.RunClassConstructor(typeof(System.Windows.Application).TypeHandle);
    }

    private void OnThemeChanged(object? sender, ThemeChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _uiThreadDispatcher.Invoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            ApplyTheme(e.CurrentTheme);
        });
    }
}
