using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Settings;

/// <summary>
/// Represents a selectable notification mode entry in the Settings UI.
/// </summary>
public sealed record NotificationModeOption(NotificationMode Mode, string DisplayName);

/// <summary>
/// Represents a selectable theme mode entry in the Settings UI.
/// </summary>
public sealed record ThemeModeOption(ThemeMode Mode, string DisplayName);

/// <summary>
/// Represents a selectable triage fallback category entry in the Settings UI.
/// </summary>
public sealed record TriageFallbackCategoryOption(NotificationTriageCategory Category, string DisplayName);

/// <summary>
/// Represents a selectable terminal preference entry for launching Claude Code sessions.
/// </summary>
public sealed record ClaudeTerminalOption(ClaudeTerminalPreference Preference, string DisplayName);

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

    private static readonly IReadOnlyList<TriageFallbackCategoryOption> TriageFallbackCategoryOptions =
    [
        new(NotificationTriageCategory.H00man, "H00man (safe default)"),
        new(NotificationTriageCategory.Ai, "AI"),
        new(NotificationTriageCategory.Unknown, "None (Unknown)")
    ];

    private static readonly IReadOnlyList<ClaudeTerminalOption> ClaudeTerminalOptions =
    [
        new(ClaudeTerminalPreference.Auto, "Auto (Windows Terminal -> PowerShell -> CMD)"),
        new(ClaudeTerminalPreference.WindowsTerminal, "Windows Terminal (wt.exe)"),
        new(ClaudeTerminalPreference.PowerShell, "PowerShell (pwsh / powershell)"),
        new(ClaudeTerminalPreference.Cmd, "Command Prompt (cmd.exe)")
    ];

    private readonly IConfigService _configService;
    private readonly IStartupRegistrationService _startupRegistrationService;
    private readonly IAzureTenantService? _tenantService;
    private readonly INotificationTriageClassifier? _triageClassifier;
    private readonly INotificationTriageService? _triageService;
    private readonly ILogger<SettingsViewModel>? _logger;
    private readonly IReadOnlyList<SettingsSectionItem> _sections;
    private SettingsSectionItem _selectedSection;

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
    private bool _triageEnabled;
    private string _triageEndpointUrl = AppConfig.DefaultTriageEndpointUrl;
    private string _triageModelName = AppConfig.DefaultTriageModelName;
    private string _triageTimeoutSecondsText = AppConfig.DefaultTriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationTriageCategory _triageFallbackCategory = NotificationTriageCategory.H00man;
    private ClaudeTerminalPreference _claudeTerminalPreference = ClaudeTerminalPreference.Auto;
    private string _claudeCliCommand = AppConfig.DefaultClaudeCliCommand;
    private bool _isTestingTriageConnection;
    private bool _isRetriagingAllItems;
    private string? _triageConnectionStatusMessage;
    private bool _triageConnectionTestSucceeded;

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
    private bool _baselineTriageEnabled;
    private string _baselineTriageEndpointUrl = AppConfig.DefaultTriageEndpointUrl;
    private string _baselineTriageModelName = AppConfig.DefaultTriageModelName;
    private string _baselineTriageTimeoutSecondsText = AppConfig.DefaultTriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationTriageCategory _baselineTriageFallbackCategory = NotificationTriageCategory.H00man;
    private ClaudeTerminalPreference _baselineClaudeTerminalPreference = ClaudeTerminalPreference.Auto;
    private string _baselineClaudeCliCommand = AppConfig.DefaultClaudeCliCommand;
    private IReadOnlyList<RepositoryMapping> _baselineRepositoryMappings = [];
    private bool _isLoadingConfig;
    private bool _hasChanges;

    private string? _organizationUrlError;
    private string? _pollIntervalError;
    private string? _notificationModeError;
    private string? _themeModeError;
    private string? _customSoundPathError;
    private string? _triageEndpointUrlError;
    private string? _triageModelNameError;
    private string? _triageTimeoutError;
    private string? _triageFallbackCategoryError;
    private string? _claudeTerminalPreferenceError;
    private string? _claudeCliCommandError;
    private string? _startupRegistrationWarning;
    private string? _generalError;
    private bool _hasValidationErrors;

    public SettingsViewModel(
        IConfigService configService,
        IStartupRegistrationService startupRegistrationService,
        ILogger<SettingsViewModel>? logger = null,
        IAzureTenantService? tenantService = null,
        INotificationTriageClassifier? triageClassifier = null,
        INotificationTriageService? triageService = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _startupRegistrationService = startupRegistrationService ?? throw new ArgumentNullException(nameof(startupRegistrationService));
        _tenantService = tenantService;
        _triageClassifier = triageClassifier;
        _triageService = triageService;
        _logger = logger;

        _sections =
        [
            new SettingsSectionItem(SettingsSectionId.AzureDevOps, "Azure DevOps", "Organization, directory, projects, and polling"),
            new SettingsSectionItem(SettingsSectionId.NotificationsAndAlerts, "Notifications & Alerts", "Delivery mode, sounds, and alert triggers"),
            new SettingsSectionItem(SettingsSectionId.AppearanceAndStartup, "Appearance & Startup", "App theme and Windows startup"),
            new SettingsSectionItem(SettingsSectionId.LocalAiTriage, "Local AI Triage", "Local Qwen / OpenAI-compatible classifier"),
            new SettingsSectionItem(SettingsSectionId.RepositoriesAndClaudeCode, "Repositories & Claude", "Local repo folders, descriptions, and terminal launch")
        ];
        _selectedSection = _sections[0];
        _selectedSection.IsSelected = true;

        LoadFromCurrentConfig();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? SaveSucceeded;

    public event EventHandler? CancelRequested;

    public IReadOnlyList<NotificationModeOption> NotificationModes => ModeOptions;

    public IReadOnlyList<ThemeModeOption> ThemeModes => ThemeModeOptions;

    public IReadOnlyList<TriageFallbackCategoryOption> TriageFallbackCategories => TriageFallbackCategoryOptions;

    public IReadOnlyList<ClaudeTerminalOption> AvailableClaudeTerminalPreferences => ClaudeTerminalOptions;

    public ObservableCollection<RepositoryMappingEditorViewModel> RepositoryMappings { get; } = [];

    public IReadOnlyList<SettingsSectionItem> Sections => _sections;

    public SettingsSectionItem SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (value is null || ReferenceEquals(_selectedSection, value))
            {
                return;
            }

            var target = _sections.FirstOrDefault(section => ReferenceEquals(section, value))
                ?? _sections.FirstOrDefault(section => section.Id == value.Id);
            if (target is null || ReferenceEquals(_selectedSection, target))
            {
                return;
            }

            _selectedSection.IsSelected = false;
            _selectedSection = target;
            _selectedSection.IsSelected = true;

            OnPropertyChanged(nameof(SelectedSection));
            OnPropertyChanged(nameof(SelectedSectionId));
            OnPropertyChanged(nameof(IsAzureDevOpsSectionSelected));
            OnPropertyChanged(nameof(IsNotificationsAndAlertsSectionSelected));
            OnPropertyChanged(nameof(IsAppearanceAndStartupSectionSelected));
            OnPropertyChanged(nameof(IsLocalAiTriageSectionSelected));
            OnPropertyChanged(nameof(IsRepositoriesAndClaudeCodeSectionSelected));
            OnPropertyChanged(nameof(HasOffScreenValidationErrors));
            OnPropertyChanged(nameof(OffScreenValidationErrorSummary));
        }
    }

    public SettingsSectionId SelectedSectionId
    {
        get => _selectedSection.Id;
        set => SelectSection(value);
    }

    public bool IsAzureDevOpsSectionSelected => _selectedSection.Id == SettingsSectionId.AzureDevOps;

    public bool IsNotificationsAndAlertsSectionSelected => _selectedSection.Id == SettingsSectionId.NotificationsAndAlerts;

    public bool IsAppearanceAndStartupSectionSelected => _selectedSection.Id == SettingsSectionId.AppearanceAndStartup;

    public bool IsLocalAiTriageSectionSelected => _selectedSection.Id == SettingsSectionId.LocalAiTriage;

    public bool IsRepositoriesAndClaudeCodeSectionSelected => _selectedSection.Id == SettingsSectionId.RepositoriesAndClaudeCode;

    public bool HasOffScreenValidationErrors => _sections.Any(IsOffScreenSectionWithErrors);

    public string? OffScreenValidationErrorSummary
    {
        get
        {
            var titles = _sections
                .Where(IsOffScreenSectionWithErrors)
                .Select(section => section.Title)
                .ToArray();

            return titles.Length == 0
                ? null
                : "Validation errors in: " + string.Join(", ", titles);
        }
    }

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

    public bool TriageEnabled
    {
        get => _triageEnabled;
        set => SetEditableProperty(ref _triageEnabled, value);
    }

    public string TriageEndpointUrl
    {
        get => _triageEndpointUrl;
        set => SetEditableProperty(ref _triageEndpointUrl, value ?? string.Empty);
    }

    public string TriageModelName
    {
        get => _triageModelName;
        set => SetEditableProperty(ref _triageModelName, value ?? string.Empty);
    }

    public string TriageTimeoutSecondsText
    {
        get => _triageTimeoutSecondsText;
        set => SetEditableProperty(ref _triageTimeoutSecondsText, value ?? string.Empty);
    }

    public NotificationTriageCategory TriageFallbackCategory
    {
        get => _triageFallbackCategory;
        set => SetEditableProperty(ref _triageFallbackCategory, value);
    }

    public bool IsTestingTriageConnection
    {
        get => _isTestingTriageConnection;
        private set
        {
            if (SetProperty(ref _isTestingTriageConnection, value))
            {
                OnPropertyChanged(nameof(CanTestTriageConnection));
                OnPropertyChanged(nameof(CanRetriageAllItems));
            }
        }
    }

    public bool CanTestTriageConnection => !IsTestingTriageConnection && !IsRetriagingAllItems && _triageClassifier is not null;

    public bool IsRetriagingAllItems
    {
        get => _isRetriagingAllItems;
        private set
        {
            if (SetProperty(ref _isRetriagingAllItems, value))
            {
                OnPropertyChanged(nameof(CanTestTriageConnection));
                OnPropertyChanged(nameof(CanRetriageAllItems));
                OnPropertyChanged(nameof(RetriageAllButtonText));
            }
        }
    }

    public bool CanRetriageAllItems => !IsTestingTriageConnection && !IsRetriagingAllItems && _triageService is not null;

    public string RetriageAllButtonText => IsRetriagingAllItems ? "Categorizing..." : "Categorize All Items";

    public string? TriageConnectionStatusMessage
    {
        get => _triageConnectionStatusMessage;
        private set => SetProperty(ref _triageConnectionStatusMessage, value);
    }

    public bool TriageConnectionTestSucceeded
    {
        get => _triageConnectionTestSucceeded;
        private set => SetProperty(ref _triageConnectionTestSucceeded, value);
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

    public string? TriageEndpointUrlError
    {
        get => _triageEndpointUrlError;
        private set => SetProperty(ref _triageEndpointUrlError, value);
    }

    public string? TriageModelNameError
    {
        get => _triageModelNameError;
        private set => SetProperty(ref _triageModelNameError, value);
    }

    public string? TriageTimeoutError
    {
        get => _triageTimeoutError;
        private set => SetProperty(ref _triageTimeoutError, value);
    }

    public string? TriageFallbackCategoryError
    {
        get => _triageFallbackCategoryError;
        private set => SetProperty(ref _triageFallbackCategoryError, value);
    }

    public ClaudeTerminalPreference ClaudeTerminalPreference
    {
        get => _claudeTerminalPreference;
        set => SetEditableProperty(ref _claudeTerminalPreference, value);
    }

    public string ClaudeCliCommand
    {
        get => _claudeCliCommand;
        set => SetEditableProperty(ref _claudeCliCommand, value ?? string.Empty);
    }

    public string? ClaudeTerminalPreferenceError
    {
        get => _claudeTerminalPreferenceError;
        private set => SetProperty(ref _claudeTerminalPreferenceError, value);
    }

    public string? ClaudeCliCommandError
    {
        get => _claudeCliCommandError;
        private set => SetProperty(ref _claudeCliCommandError, value);
    }

    public RepositoryMappingEditorViewModel AddRepositoryMapping(
        string name = "",
        string localPath = "",
        string description = "")
    {
        var item = new RepositoryMappingEditorViewModel(
            new RepositoryMapping
            {
                Name = name,
                LocalPath = localPath,
                Description = description
            },
            OnRepositoryMappingChanged);
        RepositoryMappings.Add(item);
        if (!_isLoadingConfig)
        {
            UpdateHasChanges();
        }

        return item;
    }

    public void RemoveRepositoryMapping(RepositoryMappingEditorViewModel? mapping)
    {
        if (mapping is null)
        {
            return;
        }

        if (RepositoryMappings.Remove(mapping) && !_isLoadingConfig)
        {
            UpdateHasChanges();
        }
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
    /// Selects the settings category section matching <paramref name="sectionId"/> without affecting dirty state.
    /// </summary>
    public void SelectSection(SettingsSectionId sectionId)
    {
        var section = _sections.FirstOrDefault(item => item.Id == sectionId);
        if (section is not null)
        {
            SelectedSection = section;
        }
    }

    /// <summary>
    /// Returns the <see cref="SettingsSectionItem"/> corresponding to <paramref name="sectionId"/>.
    /// </summary>
    public SettingsSectionItem GetSection(SettingsSectionId sectionId) =>
        _sections.FirstOrDefault(item => item.Id == sectionId)
        ?? throw new ArgumentOutOfRangeException(nameof(sectionId), sectionId, "Unknown settings section.");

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
            TriageEnabled = current.TriageEnabled;
            TriageEndpointUrl = current.TriageEndpointUrl ?? string.Empty;
            TriageModelName = current.TriageModelName ?? string.Empty;
            TriageTimeoutSecondsText = current.TriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            TriageFallbackCategory = current.TriageFallbackCategory;
            ClaudeTerminalPreference = current.ClaudeTerminalPreference;
            ClaudeCliCommand = string.IsNullOrWhiteSpace(current.ClaudeCliCommand)
                ? AppConfig.DefaultClaudeCliCommand
                : current.ClaudeCliCommand;

            RepositoryMappings.Clear();
            foreach (var mapping in current.RepositoryMappings ?? [])
            {
                RepositoryMappings.Add(new RepositoryMappingEditorViewModel(mapping, OnRepositoryMappingChanged));
            }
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
    /// Tests connectivity to the currently configured local AI triage endpoint.
    /// </summary>
    public async Task TestTriageConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_triageClassifier is null || IsTestingTriageConnection || IsRetriagingAllItems)
        {
            return;
        }

        IsTestingTriageConnection = true;
        TriageConnectionStatusMessage = null;
        TriageConnectionTestSucceeded = false;

        try
        {
            var settings = BuildCurrentTriageEndpointSettings();
            var result = await _triageClassifier.TestConnectionAsync(settings, cancellationToken).ConfigureAwait(true);
            TriageConnectionTestSucceeded = result.Succeeded;
            TriageConnectionStatusMessage = result.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unexpected error while testing local AI triage connection.");
            TriageConnectionTestSucceeded = false;
            TriageConnectionStatusMessage = $"Connection test failed: {ex.Message}";
        }
        finally
        {
            IsTestingTriageConnection = false;
        }
    }

    /// <summary>
    /// Re-runs AI categorization for all currently existing notifications using the current triage settings.
    /// </summary>
    public async Task RetriageAllItemsAsync(CancellationToken cancellationToken = default)
    {
        if (_triageService is null || IsTestingTriageConnection || IsRetriagingAllItems)
        {
            return;
        }

        IsRetriagingAllItems = true;
        TriageConnectionStatusMessage = null;
        TriageConnectionTestSucceeded = false;

        try
        {
            var settings = BuildCurrentTriageEndpointSettings();
            var result = await _triageService.RetriageAllAsync(settings, cancellationToken).ConfigureAwait(true);
            TriageConnectionTestSucceeded = true;
            TriageConnectionStatusMessage = result.TotalCount == 0
                ? "No existing items to categorize."
                : $"Categorized {result.TotalCount} item(s): {result.AiCount} AI, {result.H00manCount} H00man.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unexpected error while re-categorizing existing notifications.");
            TriageConnectionTestSucceeded = false;
            TriageConnectionStatusMessage = $"Categorization failed: {ex.Message}";
        }
        finally
        {
            IsRetriagingAllItems = false;
        }
    }

    private TriageEndpointSettings BuildCurrentTriageEndpointSettings()
    {
        var timeoutSeconds = int.TryParse(
                TriageTimeoutSecondsText.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsedTimeout) &&
            parsedTimeout >= AppConfig.MinTriageTimeoutSeconds &&
            parsedTimeout <= AppConfig.MaxTriageTimeoutSeconds
            ? parsedTimeout
            : AppConfig.DefaultTriageTimeoutSeconds;

        return new TriageEndpointSettings(
            TriageEndpointUrl.Trim(),
            TriageModelName.Trim(),
            TimeSpan.FromSeconds(timeoutSeconds),
            TriageFallbackCategory);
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

        var trimmedTriageTimeout = TriageTimeoutSecondsText.Trim();
        var isTriageTimeoutInteger = int.TryParse(
            trimmedTriageTimeout,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var triageTimeout);

        if (!isTriageTimeoutInteger)
        {
            TriageTimeoutError =
                $"Triage timeout must be a whole number between {AppConfig.MinTriageTimeoutSeconds} and {AppConfig.MaxTriageTimeoutSeconds} seconds.";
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
            AlertOnWorkItemReassignedAway = AlertOnWorkItemReassignedAway,
            TriageEnabled = TriageEnabled,
            TriageEndpointUrl = TriageEndpointUrl,
            TriageModelName = TriageModelName,
            TriageTimeoutSeconds = isTriageTimeoutInteger ? triageTimeout : AppConfig.DefaultTriageTimeoutSeconds,
            TriageFallbackCategory = TriageFallbackCategory,
            ClaudeTerminalPreference = ClaudeTerminalPreference,
            ClaudeCliCommand = ClaudeCliCommand,
            RepositoryMappings = RepositoryMappings.Select(m => m.ToModel()).ToArray()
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
                case nameof(AppConfig.TriageEndpointUrl):
                    TriageEndpointUrlError = error.Message;
                    break;
                case nameof(AppConfig.TriageModelName):
                    TriageModelNameError = error.Message;
                    break;
                case nameof(AppConfig.TriageTimeoutSeconds):
                    if (string.IsNullOrEmpty(TriageTimeoutError))
                    {
                        TriageTimeoutError = error.Message;
                    }
                    break;
                case nameof(AppConfig.TriageFallbackCategory):
                    TriageFallbackCategoryError = error.Message;
                    break;
                case nameof(AppConfig.ClaudeTerminalPreference):
                    ClaudeTerminalPreferenceError = error.Message;
                    break;
                case nameof(AppConfig.ClaudeCliCommand):
                    ClaudeCliCommandError = error.Message;
                    break;
                default:
                    if (!TryApplyRepositoryMappingError(error))
                    {
                        GeneralError = string.IsNullOrEmpty(GeneralError)
                            ? error.Message
                            : $"{GeneralError}; {error.Message}";
                    }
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
        TriageEndpointUrlError = null;
        TriageModelNameError = null;
        TriageTimeoutError = null;
        TriageFallbackCategoryError = null;
        ClaudeTerminalPreferenceError = null;
        ClaudeCliCommandError = null;
        foreach (var mapping in RepositoryMappings)
        {
            mapping.NameError = null;
            mapping.LocalPathError = null;
        }
        GeneralError = null;
        HasValidationErrors = false;
        UpdateSectionValidationSummaries();
    }

    private void UpdateHasValidationErrors()
    {
        HasValidationErrors =
            !string.IsNullOrEmpty(OrganizationUrlError) ||
            !string.IsNullOrEmpty(PollIntervalError) ||
            !string.IsNullOrEmpty(NotificationModeError) ||
            !string.IsNullOrEmpty(ThemeModeError) ||
            !string.IsNullOrEmpty(CustomSoundPathError) ||
            !string.IsNullOrEmpty(TriageEndpointUrlError) ||
            !string.IsNullOrEmpty(TriageModelNameError) ||
            !string.IsNullOrEmpty(TriageTimeoutError) ||
            !string.IsNullOrEmpty(TriageFallbackCategoryError) ||
            !string.IsNullOrEmpty(ClaudeTerminalPreferenceError) ||
            !string.IsNullOrEmpty(ClaudeCliCommandError) ||
            RepositoryMappings.Any(m => m.HasErrors) ||
            !string.IsNullOrEmpty(GeneralError);

        UpdateSectionValidationSummaries();
    }

    private void UpdateSectionValidationSummaries()
    {
        GetSection(SettingsSectionId.AzureDevOps).ErrorCount =
            CountNonEmpty(OrganizationUrlError, PollIntervalError);

        GetSection(SettingsSectionId.NotificationsAndAlerts).ErrorCount =
            CountNonEmpty(NotificationModeError, CustomSoundPathError);

        GetSection(SettingsSectionId.AppearanceAndStartup).ErrorCount =
            CountNonEmpty(ThemeModeError);

        GetSection(SettingsSectionId.LocalAiTriage).ErrorCount =
            CountNonEmpty(
                TriageEndpointUrlError,
                TriageModelNameError,
                TriageTimeoutError,
                TriageFallbackCategoryError);

        var repoErrorCount = CountNonEmpty(ClaudeTerminalPreferenceError, ClaudeCliCommandError);
        foreach (var mapping in RepositoryMappings)
        {
            repoErrorCount += CountNonEmpty(mapping.NameError, mapping.LocalPathError);
        }
        GetSection(SettingsSectionId.RepositoriesAndClaudeCode).ErrorCount = repoErrorCount;

        OnPropertyChanged(nameof(HasOffScreenValidationErrors));
        OnPropertyChanged(nameof(OffScreenValidationErrorSummary));
    }

    private bool IsOffScreenSectionWithErrors(SettingsSectionItem section) =>
        section.Id != _selectedSection.Id && section.HasErrors;

    private static int CountNonEmpty(params string?[] errors)
    {
        var count = 0;
        foreach (var error in errors)
        {
            if (!string.IsNullOrEmpty(error))
            {
                count++;
            }
        }

        return count;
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
        _baselineTriageEnabled = _triageEnabled;
        _baselineTriageEndpointUrl = _triageEndpointUrl;
        _baselineTriageModelName = _triageModelName;
        _baselineTriageTimeoutSecondsText = _triageTimeoutSecondsText;
        _baselineTriageFallbackCategory = _triageFallbackCategory;
        _baselineClaudeTerminalPreference = _claudeTerminalPreference;
        _baselineClaudeCliCommand = _claudeCliCommand;
        _baselineRepositoryMappings = RepositoryMappings.Select(m => m.ToModel()).ToArray();
    }

    private void UpdateHasChanges()
    {
        var currentMappings = RepositoryMappings.Select(m => m.ToModel()).ToArray();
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
            _startWithWindows != _baselineStartWithWindows ||
            _triageEnabled != _baselineTriageEnabled ||
            !string.Equals(_triageEndpointUrl, _baselineTriageEndpointUrl, StringComparison.Ordinal) ||
            !string.Equals(_triageModelName, _baselineTriageModelName, StringComparison.Ordinal) ||
            !string.Equals(_triageTimeoutSecondsText, _baselineTriageTimeoutSecondsText, StringComparison.Ordinal) ||
            _triageFallbackCategory != _baselineTriageFallbackCategory ||
            _claudeTerminalPreference != _baselineClaudeTerminalPreference ||
            !string.Equals(_claudeCliCommand, _baselineClaudeCliCommand, StringComparison.Ordinal) ||
            !currentMappings.SequenceEqual(_baselineRepositoryMappings);
    }

    private void OnRepositoryMappingChanged()
    {
        if (!_isLoadingConfig)
        {
            UpdateHasChanges();
        }
    }

    private bool TryApplyRepositoryMappingError(ConfigValidationError error)
    {
        const string prefix = $"{nameof(AppConfig.RepositoryMappings)}[";
        if (!error.Field.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var closeBracket = error.Field.IndexOf(']', prefix.Length);
        if (closeBracket < 0 ||
            !int.TryParse(error.Field[prefix.Length..closeBracket], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
            index < 0 ||
            index >= RepositoryMappings.Count)
        {
            return false;
        }

        var propertySuffix = error.Field[(closeBracket + 1)..];
        var row = RepositoryMappings[index];
        if (string.Equals(propertySuffix, $".{nameof(RepositoryMapping.Name)}", StringComparison.Ordinal))
        {
            row.NameError = error.Message;
            return true;
        }

        if (string.Equals(propertySuffix, $".{nameof(RepositoryMapping.LocalPath)}", StringComparison.Ordinal))
        {
            row.LocalPathError = error.Message;
            return true;
        }

        return false;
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
