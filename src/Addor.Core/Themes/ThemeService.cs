using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Themes;

/// <summary>
/// Resolves the effective theme from <see cref="IConfigService"/> and <see cref="ISystemThemeProvider"/>
/// and raises <see cref="ThemeChanged"/> only when <see cref="CurrentTheme"/> actually changes.
/// </summary>
public sealed class ThemeService : IThemeService
{
    private readonly IConfigService _configService;
    private readonly ISystemThemeProvider _systemThemeProvider;
    private readonly ILogger<ThemeService> _logger;
    private readonly object _syncRoot = new();

    private ThemeMode _configuredMode;
    private EffectiveTheme _currentTheme;
    private bool _disposed;

    public ThemeService(
        IConfigService configService,
        ISystemThemeProvider systemThemeProvider,
        ILogger<ThemeService>? logger = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _systemThemeProvider = systemThemeProvider ?? throw new ArgumentNullException(nameof(systemThemeProvider));
        _logger = logger ?? NullLogger<ThemeService>.Instance;

        _configuredMode = _configService.Current.ThemeMode;
        _currentTheme = ResolveEffectiveTheme(_configuredMode);

        _configService.ConfigChanged += OnConfigChanged;
        _systemThemeProvider.SystemThemeChanged += OnSystemThemeChanged;
    }

    public ThemeMode ConfiguredMode
    {
        get
        {
            lock (_syncRoot)
            {
                return _configuredMode;
            }
        }
    }

    public EffectiveTheme CurrentTheme
    {
        get
        {
            lock (_syncRoot)
            {
                return _currentTheme;
            }
        }
    }

    public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _configService.ConfigChanged -= OnConfigChanged;
        _systemThemeProvider.SystemThemeChanged -= OnSystemThemeChanged;
    }

    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e)
    {
        ReevaluateTheme(e.NewConfig.ThemeMode);
    }

    private void OnSystemThemeChanged(object? sender, EventArgs e)
    {
        ReevaluateTheme();
    }

    private void ReevaluateTheme(ThemeMode? updatedMode = null)
    {
        ThemeChangedEventArgs? changedArgs = null;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            var configuredMode = updatedMode ?? _configService.Current.ThemeMode;
            var nextTheme = ResolveEffectiveTheme(configuredMode);
            var previousTheme = _currentTheme;

            _configuredMode = configuredMode;

            if (nextTheme != previousTheme)
            {
                _currentTheme = nextTheme;
                changedArgs = new ThemeChangedEventArgs(previousTheme, nextTheme, configuredMode);
            }
        }

        if (changedArgs is not null)
        {
            _logger.LogInformation(
                "Effective theme changed from {PreviousTheme} to {CurrentTheme} (configured mode: {ConfiguredMode}).",
                changedArgs.PreviousTheme,
                changedArgs.CurrentTheme,
                changedArgs.ConfiguredMode);

            ThemeChanged?.Invoke(this, changedArgs);
        }
    }

    private EffectiveTheme ResolveEffectiveTheme(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => EffectiveTheme.Light,
        ThemeMode.Dark => EffectiveTheme.Dark,
        ThemeMode.System => _systemThemeProvider.GetSystemTheme(),
        _ => _systemThemeProvider.GetSystemTheme()
    };
}
