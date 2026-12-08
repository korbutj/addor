using Addor.Core.Settings;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Themes;
using Addor.Core.Themes;
using Addor.Tray;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;

namespace Addor.Settings;

/// <summary>
/// WPF implementation of <see cref="ISettingsWindowHandle"/> wrapping <see cref="SettingsWindow"/>.
/// </summary>
public sealed class WpfSettingsWindowHandle : ISettingsWindowHandle
{
    private readonly SettingsWindow _window;

    public WpfSettingsWindowHandle(SettingsWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public event EventHandler? Closed
    {
        add => _window.Closed += value;
        remove => _window.Closed -= value;
    }

    public void Show() => _window.Show();

    public void FocusAndActivate()
    {
        if (_window.WindowState == System.Windows.WindowState.Minimized)
        {
            _window.WindowState = System.Windows.WindowState.Normal;
        }

        _window.Activate();
        _window.Focus();
    }

    public void Close() => _window.Close();
}

/// <summary>
/// Manages the single-instance lifecycle of the Settings window on the UI thread.
/// </summary>
public sealed class SettingsWindowService : ISettingsWindowService
{
    private readonly IConfigService _configService;
    private readonly IStartupRegistrationService _startupRegistrationService;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly ILogger<SettingsWindowService> _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly IAzureTenantService? _tenantService;
    private readonly IThemeService? _themeService;
    private readonly INotificationTriageClassifier? _triageClassifier;
    private readonly INotificationTriageService? _triageService;
    private readonly Func<SettingsViewModel, ISettingsWindowHandle> _windowFactory;

    private ISettingsWindowHandle? _activeWindow;

    public SettingsWindowService(
        IConfigService configService,
        IStartupRegistrationService startupRegistrationService,
        IUiThreadDispatcher uiDispatcher,
        ILogger<SettingsWindowService> logger,
        ILoggerFactory? loggerFactory = null,
        Func<SettingsViewModel, ISettingsWindowHandle>? windowFactory = null,
        IAzureTenantService? tenantService = null,
        IThemeService? themeService = null,
        INotificationTriageClassifier? triageClassifier = null,
        INotificationTriageService? triageService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _startupRegistrationService = startupRegistrationService ?? throw new ArgumentNullException(nameof(startupRegistrationService));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory = loggerFactory;
        _tenantService = tenantService;
        _themeService = themeService;
        _triageClassifier = triageClassifier;
        _triageService = triageService;
        _windowFactory = windowFactory ?? (viewModel => new WpfSettingsWindowHandle(new SettingsWindow(viewModel, _themeService)));
    }

    public bool IsOpen => Volatile.Read(ref _activeWindow) is not null;

    public void ShowOrActivate()
    {
        _uiDispatcher.Invoke(() =>
        {
            var existing = Volatile.Read(ref _activeWindow);
            if (existing is not null)
            {
                _logger.LogDebug("Settings window is already open; focusing existing window.");
                existing.FocusAndActivate();
                return;
            }

            _configService.Load();

            var viewModelLogger = _loggerFactory?.CreateLogger<SettingsViewModel>();
            var viewModel = new SettingsViewModel(
                _configService,
                _startupRegistrationService,
                viewModelLogger,
                _tenantService,
                _triageClassifier,
                _triageService);
            var window = _windowFactory(viewModel);

            void OnWindowClosed(object? sender, EventArgs args)
            {
                window.Closed -= OnWindowClosed;
                if (ReferenceEquals(Volatile.Read(ref _activeWindow), window))
                {
                    Volatile.Write(ref _activeWindow, null);
                }
            }

            window.Closed += OnWindowClosed;
            Volatile.Write(ref _activeWindow, window);

            try
            {
                window.Show();
                _logger.LogInformation("Opened Settings window.");
            }
            catch
            {
                window.Closed -= OnWindowClosed;
                if (ReferenceEquals(Volatile.Read(ref _activeWindow), window))
                {
                    Volatile.Write(ref _activeWindow, null);
                }

                throw;
            }
        });
    }

    public bool OpenIfFirstRun()
    {
        _configService.Load();
        if (!string.IsNullOrWhiteSpace(_configService.Current.OrganizationUrl))
        {
            return false;
        }

        _logger.LogInformation("Organization URL is empty; opening Settings window for first-run configuration.");
        ShowOrActivate();
        return true;
    }
}
