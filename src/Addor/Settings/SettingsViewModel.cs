using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Addor.Auth;
using Addor.Configuration;
using Addor.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Addor.Settings;

/// <summary>
/// Represents a selectable notification mode entry in the Settings UI.
/// </summary>
public sealed record NotificationModeOption(NotificationMode Mode, string DisplayName);

/// <summary>
/// Represents a selectable theme mode entry in the Settings UI.
/// </summary>
public sealed record ThemeModeOption(ThemeMode Mode, string DisplayName);

/// <summary>
/// View model backing the Addor Settings dialog with inline validation and live config persistence.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private static readonly char[] ProjectSeparators = [',', ';', '\r', '\n'];

    private static readonly IReadOnlyList<NotificationModeOption> ModeOptions =
    [
        new(NotificationMode.Banner, "Banner popup"),
        new(NotificationMode.NativeToast, "Windows native toast"),
        new(NotificationMode.Silent, "Silent (no popup)")
    ];

    private static readonly IReadOnlyList<ThemeModeOption> ThemeModeOptions =
    [
        new(ThemeMode.System, "System (follow Windows)"),
        new(ThemeMode.Light, "Light"),
        new(ThemeMode.Dark, "Dark")
    ];

    private readonly IConfigService _configService;
    private readonly IStartupRegistrationService _startupRegistrationService;
    private readonly IAzureTenantService? _tenantService;
    private readonly ILogger<SettingsViewModel>? _logger;

    private string _organizationUrl = string.Empty;
    private string _azureTenant = string.Empty;
    private IReadOnlyList<AzureTenantOption> _availableTenants = [];
    private AzureTenantOption? _selectedTenantOption;
    private bool _isLoadingTenants;
    private string? _tenantLookupError;
    private string _projectsText = string.Empty;
    private string _pollIntervalSecondsText = AppConfig.DefaultPollIntervalSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationMode _notificationMode = NotificationMode.Banner;
    private ThemeMode _themeMode = ThemeMode.System;
    private bool _soundEnabled = true;
    private string _customSoundPath = string.Empty;
    private bool _alertOnNewReviewerAssignment = true;
    private bool _alertOnReviewerRemovalOrStatusChange = true;
    private bool _alertOnOwnedPrComments = true;
    private bool _alertOnWorkItemAssignedToMe = true;
    private bool _alertOnWorkItemReassignedAway = true;
    private bool _startWithWindows;

    private string _baselineOrganizationUrl = string.Empty;
    private string _baselineAzureTenant = string.Empty;
    private string _baselineProjectsText = string.Empty;
    private string _baselinePollIntervalSecondsText = AppConfig.DefaultPollIntervalSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationMode _baselineNotificationMode = NotificationMode.Banner;
    private ThemeMode _baselineThemeMode = ThemeMode.System;
    private bool _baselineSoundEnabled = true;
    private string _baselineCustomSoundPath = string.Empty;
    private bool _baselineAlertOnNewReviewerAssignment = true;
    private bool _baselineAlertOnReviewerRemovalOrStatusChange = true;
    private bool _baselineAlertOnOwnedPrComments = true;
    private bool _baselineAlertOnWorkItemAssignedToMe = true;
    private bool _baselineAlertOnWorkItemReassignedAway = true;
    private bool _baselineStartWithWindows;
    private bool _isLoadingConfig;
    private bool _hasChanges;

    private string? _organizationUrlError;
    private string? _pollIntervalError;
    private string? _notificationModeError;
    private string? _themeModeError;
    private string? _customSoundPathError;
    private string? _startupRegistrationWarning;
    private string? _generalError;
    private bool _hasValidationErrors;

    public SettingsViewModel(
        IConfigService configService,
        IStartupRegistrationService startupRegistrationService,
        ILogger<SettingsViewModel>? logger = null,
        IAzureTenantService? tenantService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _startupRegistrationService = startupRegistrationService ?? throw new ArgumentNullException(nameof(startupRegistrationService));
        _tenantService = tenantService;
        _logger = logger;

        LoadFromCurrentConfig();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? SaveSucceeded;

    public event EventHandler? CancelRequested;

    public IReadOnlyList<NotificationModeOption> NotificationModes => ModeOptions;

    public IReadOnlyList<ThemeModeOption> ThemeModes => ThemeModeOptions;

    public string OrganizationUrl
    {
        get => _organizationUrl;
        set => SetEditableProperty(ref _organizationUrl, value ?? string.Empty);
    }

    public string AzureTenant
    {
        get => _azureTenant;
        set => SetEditableProperty(ref _azureTenant, value ?? string.Empty);
    }

    public IReadOnlyList<AzureTenantOption> AvailableTenants
    {
        get => _availableTenants;
        private set
        {
            if (SetProperty(ref _availableTenants, value))
            {
                OnPropertyChanged(nameof(HasAvailableTenants));
            }
        }
    }

    public bool HasAvailableTenants => _availableTenants.Count > 0;

    public AzureTenantOption? SelectedTenantOption
    {
        get => _selectedTenantOption;
        set
        {
            if (SetProperty(ref _selectedTenantOption, value) && value is not null)
            {
                AzureTenant = value.TenantId;
            }
        }
    }

    public bool IsLoadingTenants
    {
        get => _isLoadingTenants;
        private set
        {
            if (SetProperty(ref _isLoadingTenants, value))
            {
                OnPropertyChanged(nameof(CanLoadTenants));
            }
        }
    }

    public bool CanLoadTenants => !IsLoadingTenants && _tenantService is not null;

    public string? TenantLookupError
    {
        get => _tenantLookupError;
        private set => SetProperty(ref _tenantLookupError, value);
    }

    public string ProjectsText
    {
        get => _projectsText;
        set => SetEditableProperty(ref _projectsText, value ?? string.Empty);
    }

    public string PollIntervalSecondsText
    {
        get => _pollIntervalSecondsText;
        set => SetEditableProperty(ref _pollIntervalSecondsText, value ?? string.Empty);
    }

    public NotificationMode NotificationMode
    {
        get => _notificationMode;
        set => SetEditableProperty(ref _notificationMode, value);
    }

    public ThemeMode ThemeMode
    {
        get => _themeMode;
        set => SetEditableProperty(ref _themeMode, value);
    }

    public bool SoundEnabled
    {
        get => _soundEnabled;
        set => SetEditableProperty(ref _soundEnabled, value);
    }

    public string CustomSoundPath
    {
        get => _customSoundPath;
        set => SetEditableProperty(ref _customSoundPath, value ?? string.Empty);
    }

    public bool AlertOnNewReviewerAssignment
    {
        get => _alertOnNewReviewerAssignment;
        set => SetEditableProperty(ref _alertOnNewReviewerAssignment, value);
    }

    public bool AlertOnReviewerRemovalOrStatusChange
    {
        get => _alertOnReviewerRemovalOrStatusChange;
        set => SetEditableProperty(ref _alertOnReviewerRemovalOrStatusChange, value);
    }

    public bool AlertOnOwnedPrComments
    {
        get => _alertOnOwnedPrComments;
        set => SetEditableProperty(ref _alertOnOwnedPrComments, value);
    }

    public bool AlertOnWorkItemAssignedToMe
    {
        get => _alertOnWorkItemAssignedToMe;
        set => SetEditableProperty(ref _alertOnWorkItemAssignedToMe, value);
    }

    public bool AlertOnWorkItemReassignedAway
    {
        get => _alertOnWorkItemReassignedAway;
        set => SetEditableProperty(ref _alertOnWorkItemReassignedAway, value);
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetEditableProperty(ref _startWithWindows, value);
    }

    public bool HasChanges
    {
        get => _hasChanges;
        private set => SetProperty(ref _hasChanges, value);
    }

    public string? OrganizationUrlError
    {
        get => _organizationUrlError;
        private set => SetProperty(ref _organizationUrlError, value);
    }

    public string? PollIntervalError
    {
        get => _pollIntervalError;
        private set => SetProperty(ref _pollIntervalError, value);
    }

    public string? NotificationModeError
    {
        get => _notificationModeError;
        private set => SetProperty(ref _notificationModeError, value);
    }

    public string? ThemeModeError
    {
        get => _themeModeError;
        private set => SetProperty(ref _themeModeError, value);
    }

    public string? CustomSoundPathError
    {
        get => _customSoundPathError;
        private set => SetProperty(ref _customSoundPathError, value);
    }

    public string? StartupRegistrationWarning
    {
        get => _startupRegistrationWarning;
        private set => SetProperty(ref _startupRegistrationWarning, value);
    }

    public string? GeneralError
    {
        get => _generalError;
        private set => SetProperty(ref _generalError, value);
    }

    public bool HasValidationErrors
    {
        get => _hasValidationErrors;
        private set => SetProperty(ref _hasValidationErrors, value);
    }

    /// <summary>
    /// Populates all editable properties from <see cref="IConfigService.Current"/> and clears all errors.
    /// </summary>
    public void LoadFromCurrentConfig()
    {
        var current = _configService.Current;

        _isLoadingConfig = true;
        try
        {
            OrganizationUrl = current.OrganizationUrl ?? string.Empty;
            AzureTenant = current.AzureTenant ?? string.Empty;
            ProjectsText = string.Join(", ", current.Projects ?? []);
            PollIntervalSecondsText = current.PollIntervalSeconds.ToString(CultureInfo.InvariantCulture);
            NotificationMode = current.NotificationMode;
            ThemeMode = current.ThemeMode;
            SoundEnabled = current.SoundEnabled;
            CustomSoundPath = current.CustomSoundPath ?? string.Empty;
            AlertOnNewReviewerAssignment = current.AlertOnNewReviewerAssignment;
            AlertOnReviewerRemovalOrStatusChange = current.AlertOnReviewerRemovalOrStatusChange;
            AlertOnOwnedPrComments = current.AlertOnOwnedPrComments;
            AlertOnWorkItemAssignedToMe = current.AlertOnWorkItemAssignedToMe;
            AlertOnWorkItemReassignedAway = current.AlertOnWorkItemReassignedAway;
            StartWithWindows = current.StartWithWindows;
        }
        finally
        {
            _isLoadingConfig = false;
        }

        CaptureCleanBaseline();
        UpdateHasChanges();
        ClearAllErrors();
    }

    public async Task LoadTenantsAsync(CancellationToken cancellationToken = default)
    {
        if (_tenantService is null || IsLoadingTenants)
        {
            return;
        }

        IsLoadingTenants = true;
        TenantLookupError = null;

        try
        {
            var result = await _tenantService.ListTenantsAsync(cancellationToken).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                TenantLookupError = result.ErrorMessage ?? "Failed to load Azure CLI directories.";
                return;
            }

            AvailableTenants = result.Tenants;
            if (result.Tenants.Count == 0)
            {
                TenantLookupError = "No directories returned by 'az account tenant list'.";
                return;
            }

            var currentTrimmed = AzureTenant.Trim();
            SelectedTenantOption = result.Tenants.FirstOrDefault(t =>
                string.Equals(t.TenantId, currentTrimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.DefaultDomain, currentTrimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.DisplayName, currentTrimmed, StringComparison.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unexpected error while loading Azure CLI directories.");
            TenantLookupError = $"Failed to load directories: {ex.Message}";
        }
        finally
        {
            IsLoadingTenants = false;
        }
    }

    /// <summary>
    /// Validates all fields against <see cref="IConfigService.Validate"/> and updates inline error properties.
    /// </summary>
    public bool Validate() => ValidateAndBuildCandidate(out _);

    /// <summary>
    /// Validates inputs, persists configuration via <see cref="IConfigService"/>, and updates Windows startup registration.
    /// </summary>
    public bool TrySave()
    {
        if (!ValidateAndBuildCandidate(out var candidate))
        {
            return false;
        }

        AppConfig saved;
        try
        {
            saved = _configService.Save(candidate);
        }
        catch (ConfigValidationException ex)
        {
            ApplyValidationErrors(ex.Errors);
            UpdateHasValidationErrors();
            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to save application configuration.");
            GeneralError = $"Failed to save settings: {ex.Message}";
            return false;
        }

        var startupOk = _startupRegistrationService.SetEnabled(saved.StartWithWindows);
        if (!startupOk)
        {
            StartupRegistrationWarning = _startupRegistrationService.LastError
                ?? "Failed to update Windows startup registration.";
            _logger?.LogWarning(
                "Configuration saved, but failed to update Windows startup registration: {StartupError}",
                StartupRegistrationWarning);
        }
        else
        {
            StartupRegistrationWarning = null;
        }

        CaptureCleanBaseline();
        UpdateHasChanges();

        SaveSucceeded?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Requests closing the dialog without modifying persisted configuration or startup registration.
    /// </summary>
    public void Cancel()
    {
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool ValidateAndBuildCandidate(out AppConfig candidate)
    {
        ClearValidationErrors();

        var trimmedPollInterval = PollIntervalSecondsText.Trim();
        var isPollIntervalInteger = int.TryParse(
            trimmedPollInterval,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var pollInterval);

        if (!isPollIntervalInteger)
        {
            PollIntervalError =
                $"Poll interval must be a whole number between {AppConfig.MinPollIntervalSeconds} and {AppConfig.MaxPollIntervalSeconds} seconds.";
        }

        var projects = ProjectsText.Split(
            ProjectSeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        candidate = new AppConfig
        {
            OrganizationUrl = OrganizationUrl,
            AzureTenant = string.IsNullOrWhiteSpace(AzureTenant) ? null : AzureTenant.Trim(),
            Projects = projects,
            PollIntervalSeconds = isPollIntervalInteger ? pollInterval : AppConfig.DefaultPollIntervalSeconds,
            SoundEnabled = SoundEnabled,
            CustomSoundPath = string.IsNullOrWhiteSpace(CustomSoundPath) ? null : CustomSoundPath,
            NotificationMode = NotificationMode,
            ThemeMode = ThemeMode,
            StartWithWindows = StartWithWindows,
            AlertOnNewReviewerAssignment = AlertOnNewReviewerAssignment,
            AlertOnReviewerRemovalOrStatusChange = AlertOnReviewerRemovalOrStatusChange,
            AlertOnOwnedPrComments = AlertOnOwnedPrComments,
            AlertOnWorkItemAssignedToMe = AlertOnWorkItemAssignedToMe,
            AlertOnWorkItemReassignedAway = AlertOnWorkItemReassignedAway
        };

        var validation = _configService.Validate(candidate, allowEmptyOrganizationUrl: false);
        ApplyValidationErrors(validation.Errors);
        UpdateHasValidationErrors();

        return !HasValidationErrors;
    }

    private void ApplyValidationErrors(IReadOnlyList<ConfigValidationError> errors)
    {
        foreach (var error in errors)
        {
            switch (error.Field)
            {
                case nameof(AppConfig.OrganizationUrl):
                    OrganizationUrlError = error.Message;
                    break;
                case nameof(AppConfig.PollIntervalSeconds):
                    if (string.IsNullOrEmpty(PollIntervalError))
                    {
                        PollIntervalError = error.Message;
                    }
                    break;
                case nameof(AppConfig.NotificationMode):
                    NotificationModeError = error.Message;
                    break;
                case nameof(AppConfig.ThemeMode):
                    ThemeModeError = error.Message;
                    break;
                case nameof(AppConfig.CustomSoundPath):
                    CustomSoundPathError = error.Message;
                    break;
                default:
                    GeneralError = string.IsNullOrEmpty(GeneralError)
                        ? error.Message
                        : $"{GeneralError}; {error.Message}";
                    break;
            }
        }
    }

    private void ClearAllErrors()
    {
        ClearValidationErrors();
        StartupRegistrationWarning = null;
    }

    private void ClearValidationErrors()
    {
        OrganizationUrlError = null;
        PollIntervalError = null;
        NotificationModeError = null;
        ThemeModeError = null;
        CustomSoundPathError = null;
        GeneralError = null;
        HasValidationErrors = false;
    }

    private void UpdateHasValidationErrors()
    {
        HasValidationErrors =
            !string.IsNullOrEmpty(OrganizationUrlError) ||
            !string.IsNullOrEmpty(PollIntervalError) ||
            !string.IsNullOrEmpty(NotificationModeError) ||
            !string.IsNullOrEmpty(ThemeModeError) ||
            !string.IsNullOrEmpty(CustomSoundPathError) ||
            !string.IsNullOrEmpty(GeneralError);
    }

    private void CaptureCleanBaseline()
    {
        _baselineOrganizationUrl = _organizationUrl;
        _baselineAzureTenant = _azureTenant;
        _baselineProjectsText = _projectsText;
        _baselinePollIntervalSecondsText = _pollIntervalSecondsText;
        _baselineNotificationMode = _notificationMode;
        _baselineThemeMode = _themeMode;
        _baselineSoundEnabled = _soundEnabled;
        _baselineCustomSoundPath = _customSoundPath;
        _baselineAlertOnNewReviewerAssignment = _alertOnNewReviewerAssignment;
        _baselineAlertOnReviewerRemovalOrStatusChange = _alertOnReviewerRemovalOrStatusChange;
        _baselineAlertOnOwnedPrComments = _alertOnOwnedPrComments;
        _baselineAlertOnWorkItemAssignedToMe = _alertOnWorkItemAssignedToMe;
        _baselineAlertOnWorkItemReassignedAway = _alertOnWorkItemReassignedAway;
        _baselineStartWithWindows = _startWithWindows;
    }

    private void UpdateHasChanges()
    {
        HasChanges =
            !string.Equals(_organizationUrl, _baselineOrganizationUrl, StringComparison.Ordinal) ||
            !string.Equals(_azureTenant, _baselineAzureTenant, StringComparison.Ordinal) ||
            !string.Equals(_projectsText, _baselineProjectsText, StringComparison.Ordinal) ||
            !string.Equals(_pollIntervalSecondsText, _baselinePollIntervalSecondsText, StringComparison.Ordinal) ||
            _notificationMode != _baselineNotificationMode ||
            _themeMode != _baselineThemeMode ||
            _soundEnabled != _baselineSoundEnabled ||
            !string.Equals(_customSoundPath, _baselineCustomSoundPath, StringComparison.Ordinal) ||
            _alertOnNewReviewerAssignment != _baselineAlertOnNewReviewerAssignment ||
            _alertOnReviewerRemovalOrStatusChange != _baselineAlertOnReviewerRemovalOrStatusChange ||
            _alertOnOwnedPrComments != _baselineAlertOnOwnedPrComments ||
            _alertOnWorkItemAssignedToMe != _baselineAlertOnWorkItemAssignedToMe ||
            _alertOnWorkItemReassignedAway != _baselineAlertOnWorkItemReassignedAway ||
            _startWithWindows != _baselineStartWithWindows;
    }

    private bool SetEditableProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
        {
            return false;
        }

        if (!_isLoadingConfig)
        {
            UpdateHasChanges();
        }

        return true;
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName!);
        return true;
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
