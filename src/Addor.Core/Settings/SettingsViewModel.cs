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
/// Represents a selectable AI triage provider entry in the Settings UI.
/// </summary>
public sealed record TriageProviderOption(TriageProvider Provider, string DisplayName);

/// <summary>
/// Represents a selectable CLI triage output mode entry in the Settings UI.
/// </summary>
public sealed record TriageCliOutputModeOption(TriageCliOutputMode Mode, string DisplayName);

/// <summary>
/// Represents a selectable triage fallback category entry in the Settings UI.
/// </summary>
public sealed record TriageFallbackCategoryOption(NotificationTriageCategory Category, string DisplayName);

/// <summary>
/// Represents a selectable terminal preference entry for launching coding agent sessions.
/// </summary>
public sealed record ClaudeTerminalOption(ClaudeTerminalPreference Preference, string DisplayName);

/// <summary>
/// Represents a selectable default coding agent entry for notification re-targeting.
/// </summary>
public sealed record RetargetAgentSettingsOption(RetargetAgent Agent, string DisplayName);

/// <summary>
/// Display item for selecting how automatic PR re-targeting picks a Claude model.
/// </summary>
public sealed record AutoRetargetModelSelectionModeOption(AutoRetargetModelSelectionMode Mode, string DisplayName);

/// <summary>
/// Display item for selecting the Claude CLI permission mode during automatic re-targeting.
/// </summary>
public sealed record AutoRetargetPermissionModeOption(AutoRetargetPermissionMode Mode, string DisplayName);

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

    private static readonly IReadOnlyList<TriageProviderOption> TriageProviderOptions =
    [
        new(TriageProvider.Local, "Local AI (OpenAI-compatible HTTP)"),
        new(TriageProvider.OpenAi, "OpenAI API (GPT)"),
        new(TriageProvider.Anthropic, "Anthropic API (Claude)"),
        new(TriageProvider.ClaudeCli, "Claude CLI (local process)"),
        new(TriageProvider.CodexCli, "Codex CLI (local process)"),
        new(TriageProvider.CustomCli, "Custom CLI (local process)")
    ];

    private static readonly IReadOnlyList<TriageCliOutputModeOption> TriageCliOutputModeOptions =
    [
        new(TriageCliOutputMode.Stdout, "Read directly from CLI stdout"),
        new(TriageCliOutputMode.MarkdownFile, "Save response to .md file and read")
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

    private static readonly IReadOnlyList<RetargetAgentSettingsOption> RetargetAgentOptions =
    [
        new(RetargetAgent.Claude, RetargetModelCatalog.GetDisplayName(RetargetAgent.Claude)),
        new(RetargetAgent.Codex, RetargetModelCatalog.GetDisplayName(RetargetAgent.Codex))
    ];

    private static readonly IReadOnlyList<AutoRetargetModelSelectionModeOption> AutoRetargetModelSelectionModeOptions =
    [
        new(AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback, "AI-suggested tier (fallback to default model)"),
        new(AutoRetargetModelSelectionMode.AlwaysUseDefaultModel, "Always use default model")
    ];

    private static readonly IReadOnlyList<AutoRetargetPermissionModeOption> AutoRetargetPermissionModeOptions =
    [
        new(AutoRetargetPermissionMode.Interactive, "Interactive (ask before edits and commands)"),
        new(AutoRetargetPermissionMode.AcceptEdits, "Accept Edits (auto-accept file edits, confirm commands)"),
        new(AutoRetargetPermissionMode.Auto, "Auto-Accept (Claude Code --permission-mode auto)"),
        new(AutoRetargetPermissionMode.BypassPermissions, "Full Auto-Accept (--permission-mode bypassPermissions)")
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
    private TriageProvider _triageProvider = TriageProvider.Local;
    private string _triageEndpointUrl = AppConfig.DefaultTriageEndpointUrl;
    private string _triageModelName = AppConfig.DefaultTriageModelName;
    private string _triageApiKey = string.Empty;
    private string _triageCliCommand = string.Empty;
    private string _triageCliArguments = string.Empty;
    private TriageCliOutputMode _triageCliOutputMode = TriageCliOutputMode.Stdout;
    private string _triageCliOutputDirectory = string.Empty;
    private string _triageCliWorkingDirectory = string.Empty;
    private string _triageTimeoutSecondsText = AppConfig.DefaultTriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationTriageCategory _triageFallbackCategory = NotificationTriageCategory.H00man;
    private ClaudeTerminalPreference _claudeTerminalPreference = ClaudeTerminalPreference.Auto;
    private RetargetAgent _defaultRetargetAgent = RetargetAgent.Claude;
    private string _claudeCliCommand = AppConfig.DefaultClaudeCliCommand;
    private string _codexCliCommand = AppConfig.DefaultCodexCliCommand;
    private bool _autoRetargetEnabled;
    private bool _autoRetargetIncludeP0;
    private bool _autoRetargetIncludeP1;
    private bool _autoRetargetIncludeP2 = true;
    private bool _autoRetargetIncludeP3 = true;
    private bool _autoRetargetRequireAiTriageCategory;
    private bool _autoRetargetIncludeOwnedPrComments = true;
    private bool _autoRetargetIncludePrMentions = true;
    private string _autoRetargetDefaultModel = AutoRetargetSettings.DefaultClaudeModel;
    private AutoRetargetModelSelectionMode _autoRetargetModelSelectionMode = AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback;
    private AutoRetargetPermissionMode _autoRetargetPermissionMode = AutoRetargetPermissionMode.Interactive;
    private bool _autoRetargetAutoCommit;
    private bool _autoRetargetAutoPush;
    private bool _autoRetargetAutoRespondToPrComment;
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
    private TriageProvider _baselineTriageProvider = TriageProvider.Local;
    private string _baselineTriageEndpointUrl = AppConfig.DefaultTriageEndpointUrl;
    private string _baselineTriageModelName = AppConfig.DefaultTriageModelName;
    private string _baselineTriageApiKey = string.Empty;
    private string _baselineTriageCliCommand = string.Empty;
    private string _baselineTriageCliArguments = string.Empty;
    private TriageCliOutputMode _baselineTriageCliOutputMode = TriageCliOutputMode.Stdout;
    private string _baselineTriageCliOutputDirectory = string.Empty;
    private string _baselineTriageCliWorkingDirectory = string.Empty;
    private string _baselineTriageTimeoutSecondsText = AppConfig.DefaultTriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    private NotificationTriageCategory _baselineTriageFallbackCategory = NotificationTriageCategory.H00man;
    private ClaudeTerminalPreference _baselineClaudeTerminalPreference = ClaudeTerminalPreference.Auto;
    private RetargetAgent _baselineDefaultRetargetAgent = RetargetAgent.Claude;
    private string _baselineClaudeCliCommand = AppConfig.DefaultClaudeCliCommand;
    private string _baselineCodexCliCommand = AppConfig.DefaultCodexCliCommand;
    private bool _baselineAutoRetargetEnabled;
    private bool _baselineAutoRetargetIncludeP0;
    private bool _baselineAutoRetargetIncludeP1;
    private bool _baselineAutoRetargetIncludeP2 = true;
    private bool _baselineAutoRetargetIncludeP3 = true;
    private bool _baselineAutoRetargetRequireAiTriageCategory;
    private bool _baselineAutoRetargetIncludeOwnedPrComments = true;
    private bool _baselineAutoRetargetIncludePrMentions = true;
    private string _baselineAutoRetargetDefaultModel = AutoRetargetSettings.DefaultClaudeModel;
    private AutoRetargetModelSelectionMode _baselineAutoRetargetModelSelectionMode = AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback;
    private AutoRetargetPermissionMode _baselineAutoRetargetPermissionMode = AutoRetargetPermissionMode.Interactive;
    private bool _baselineAutoRetargetAutoCommit;
    private bool _baselineAutoRetargetAutoPush;
    private bool _baselineAutoRetargetAutoRespondToPrComment;
    private IReadOnlyList<RepositoryMapping> _baselineRepositoryMappings = [];
    private bool _isLoadingConfig;
    private bool _hasChanges;

    private string? _organizationUrlError;
    private string? _pollIntervalError;
    private string? _notificationModeError;
    private string? _themeModeError;
    private string? _customSoundPathError;
    private string? _triageProviderError;
    private string? _triageEndpointUrlError;
    private string? _triageModelNameError;
    private string? _triageApiKeyError;
    private string? _triageCliCommandError;
    private string? _triageCliOutputModeError;
    private string? _triageCliOutputDirectoryError;
    private string? _triageCliWorkingDirectoryError;
    private string? _triageTimeoutError;
    private string? _triageFallbackCategoryError;
    private string? _claudeTerminalPreferenceError;
    private string? _defaultRetargetAgentError;
    private string? _claudeCliCommandError;
    private string? _codexCliCommandError;
    private string? _autoRetargetEligiblePrioritiesError;
    private string? _autoRetargetSourcesError;
    private string? _autoRetargetDefaultModelError;
    private string? _autoRetargetModelSelectionModeError;
    private string? _autoRetargetPermissionModeError;
    private string? _autoRetargetAutoPushError;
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
            new SettingsSectionItem(SettingsSectionId.LocalAiTriage, "AI Triage", "Local AI, cloud APIs, or local CLI processes"),
            new SettingsSectionItem(SettingsSectionId.RepositoriesAndClaudeCode, "Repositories & Coding Agents", "Local repo folders, descriptions, and agent launch")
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

    public IReadOnlyList<TriageProviderOption> TriageProviders => TriageProviderOptions;

    public IReadOnlyList<string> TriageModelOptions => AppConfig.GetSuggestedTriageModels(_triageProvider);

    public IReadOnlyList<TriageCliOutputModeOption> TriageCliOutputModes => TriageCliOutputModeOptions;

    public IReadOnlyList<TriageFallbackCategoryOption> TriageFallbackCategories => TriageFallbackCategoryOptions;

    public IReadOnlyList<ClaudeTerminalOption> AvailableClaudeTerminalPreferences => ClaudeTerminalOptions;

    public IReadOnlyList<RetargetAgentSettingsOption> AvailableRetargetAgents => RetargetAgentOptions;

    public IReadOnlyList<AutoRetargetModelSelectionModeOption> AvailableAutoRetargetModelSelectionModes =>
        AutoRetargetModelSelectionModeOptions;

    public IReadOnlyList<AutoRetargetPermissionModeOption> AvailableAutoRetargetPermissionModes =>
        AutoRetargetPermissionModeOptions;

    public IReadOnlyList<string> AutoRetargetClaudeModelOptions =>
        RetargetModelCatalog.GetSuggestedModels(RetargetAgent.Claude);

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
        set
        {
            if (SetEditableProperty(ref _triageEnabled, value))
            {
                OnPropertyChanged(nameof(AutoRetargetTriageDisabledWarning));
            }
        }
    }

    public TriageProvider TriageProvider
    {
        get => _triageProvider;
        set
        {
            var previousProvider = _triageProvider;
            if (!SetEditableProperty(ref _triageProvider, value))
            {
                return;
            }

            if (!_isLoadingConfig)
            {
                ApplyProviderDefaultsIfUnmodified(previousProvider, value);
            }

            OnPropertyChanged(nameof(IsHttpTriageProvider));
            OnPropertyChanged(nameof(IsCliTriageProvider));
            OnPropertyChanged(nameof(IsCliMarkdownOutputMode));
            OnPropertyChanged(nameof(TriageModelOptions));
            OnPropertyChanged(nameof(TriageEndpointUrlHint));
            OnPropertyChanged(nameof(TriageModelNameHint));
            OnPropertyChanged(nameof(TriageApiKeyLabel));
            OnPropertyChanged(nameof(TriageApiKeyHint));
            OnPropertyChanged(nameof(TriageCliCommandHint));
            OnPropertyChanged(nameof(TriageCliArgumentsHint));
            OnPropertyChanged(nameof(IsTriageApiKeyRequired));
        }
    }

    public bool IsHttpTriageProvider => _triageProvider.IsHttpProvider();

    public bool IsCliTriageProvider => _triageProvider.IsCliProvider();

    public bool IsCliMarkdownOutputMode => IsCliTriageProvider && _triageCliOutputMode == TriageCliOutputMode.MarkdownFile;

    public string TriageCliCommand
    {
        get => _triageCliCommand;
        set => SetEditableProperty(ref _triageCliCommand, value ?? string.Empty);
    }

    public string TriageCliArguments
    {
        get => _triageCliArguments;
        set => SetEditableProperty(ref _triageCliArguments, value ?? string.Empty);
    }

    public TriageCliOutputMode TriageCliOutputMode
    {
        get => _triageCliOutputMode;
        set
        {
            var previousMode = _triageCliOutputMode;
            if (!SetEditableProperty(ref _triageCliOutputMode, value))
            {
                return;
            }

            if (!_isLoadingConfig && _triageProvider.IsCliProvider())
            {
                ApplyCliOutputModeDefaultArgumentsIfUnmodified(_triageProvider, previousMode, value);
            }

            OnPropertyChanged(nameof(IsCliMarkdownOutputMode));
        }
    }

    public string TriageCliOutputDirectory
    {
        get => _triageCliOutputDirectory;
        set => SetEditableProperty(ref _triageCliOutputDirectory, value ?? string.Empty);
    }

    public string TriageCliWorkingDirectory
    {
        get => _triageCliWorkingDirectory;
        set => SetEditableProperty(ref _triageCliWorkingDirectory, value ?? string.Empty);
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

    public string TriageApiKey
    {
        get => _triageApiKey;
        set => SetEditableProperty(ref _triageApiKey, value ?? string.Empty);
    }

    public bool IsTriageApiKeyRequired => _triageProvider is TriageProvider.OpenAi or TriageProvider.Anthropic;

    public string TriageEndpointUrlHint => _triageProvider switch
    {
        TriageProvider.OpenAi => "OpenAI API base URL (default: https://api.openai.com/v1).",
        TriageProvider.Anthropic => "Anthropic API base URL (default: https://api.anthropic.com/v1).",
        _ => "OpenAI-compatible base URL (for example, http://localhost:11434/v1 for Ollama, LM Studio, or llama.cpp)."
    };

    public string TriageModelNameHint => _triageProvider switch
    {
        TriageProvider.OpenAi => "Fast, low-cost GPT model (for example, gpt-4o-mini, gpt-4.1-mini, or gpt-4.1-nano).",
        TriageProvider.Anthropic => "Fast, low-cost Claude model (for example, claude-haiku-4-5 or claude-3-5-haiku-latest).",
        TriageProvider.ClaudeCli => "Model passed to {model} (for example, claude-haiku-5-5, claude-sonnet-5-5, or claude-opus-5-5).",
        TriageProvider.CodexCli => "Model passed to {model} (for example, gpt-6-luna, gpt-6.2-sol, or gpt-6.1-terra).",
        TriageProvider.CustomCli => "Optional model name substituted whenever {model} is used in CLI arguments.",
        _ => "Local model identifier (for example, qwen2.5:7b or llama3.2)."
    };

    public string TriageCliCommandHint => _triageProvider switch
    {
        TriageProvider.ClaudeCli => "Executable name or full path for Claude CLI (default: claude).",
        TriageProvider.CodexCli => "Executable name or full path for Codex CLI (default: codex).",
        _ => "Executable name or full path for your local CLI process."
    };

    public string TriageCliArgumentsHint =>
        "Placeholders: {model}, {outputFile} (.md path), {promptFile} (temp .md prompt), {prompt}. If {prompt}/{promptFile} are omitted, the prompt is piped via stdin.";

    public string TriageApiKeyLabel => _triageProvider switch
    {
        TriageProvider.OpenAi => "OpenAI API Key",
        TriageProvider.Anthropic => "Anthropic API Key",
        _ => "API Key (optional)"
    };

    public string TriageApiKeyHint => _triageProvider switch
    {
        TriageProvider.OpenAi => "Stored locally in Addor's config and sent as Authorization: Bearer.",
        TriageProvider.Anthropic => "Stored locally in Addor's config and sent as x-api-key.",
        _ => "Optional bearer token for secured local proxies; leave blank for Ollama or LM Studio."
    };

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

    public string? TriageProviderError
    {
        get => _triageProviderError;
        private set => SetProperty(ref _triageProviderError, value);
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

    public string? TriageApiKeyError
    {
        get => _triageApiKeyError;
        private set => SetProperty(ref _triageApiKeyError, value);
    }

    public string? TriageCliCommandError
    {
        get => _triageCliCommandError;
        private set => SetProperty(ref _triageCliCommandError, value);
    }

    public string? TriageCliOutputModeError
    {
        get => _triageCliOutputModeError;
        private set => SetProperty(ref _triageCliOutputModeError, value);
    }

    public string? TriageCliOutputDirectoryError
    {
        get => _triageCliOutputDirectoryError;
        private set => SetProperty(ref _triageCliOutputDirectoryError, value);
    }

    public string? TriageCliWorkingDirectoryError
    {
        get => _triageCliWorkingDirectoryError;
        private set => SetProperty(ref _triageCliWorkingDirectoryError, value);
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

    public RetargetAgent DefaultRetargetAgent
    {
        get => _defaultRetargetAgent;
        set => SetEditableProperty(ref _defaultRetargetAgent, value);
    }

    public string ClaudeCliCommand
    {
        get => _claudeCliCommand;
        set => SetEditableProperty(ref _claudeCliCommand, value ?? string.Empty);
    }

    public string CodexCliCommand
    {
        get => _codexCliCommand;
        set => SetEditableProperty(ref _codexCliCommand, value ?? string.Empty);
    }

    public string? ClaudeTerminalPreferenceError
    {
        get => _claudeTerminalPreferenceError;
        private set => SetProperty(ref _claudeTerminalPreferenceError, value);
    }

    public string? DefaultRetargetAgentError
    {
        get => _defaultRetargetAgentError;
        private set => SetProperty(ref _defaultRetargetAgentError, value);
    }

    public string? ClaudeCliCommandError
    {
        get => _claudeCliCommandError;
        private set => SetProperty(ref _claudeCliCommandError, value);
    }

    public string? CodexCliCommandError
    {
        get => _codexCliCommandError;
        private set => SetProperty(ref _codexCliCommandError, value);
    }

    public bool AutoRetargetEnabled
    {
        get => _autoRetargetEnabled;
        set
        {
            if (SetEditableProperty(ref _autoRetargetEnabled, value))
            {
                OnPropertyChanged(nameof(AutoRetargetCanAutoPush));
                OnPropertyChanged(nameof(AutoRetargetTriageDisabledWarning));
                OnPropertyChanged(nameof(AutoRetargetRespondWithoutPushHint));
                OnPropertyChanged(nameof(AutoRetargetAutonomySummary));
            }
        }
    }

    public bool AutoRetargetIncludeP0
    {
        get => _autoRetargetIncludeP0;
        set => SetEditableProperty(ref _autoRetargetIncludeP0, value);
    }

    public bool AutoRetargetIncludeP1
    {
        get => _autoRetargetIncludeP1;
        set => SetEditableProperty(ref _autoRetargetIncludeP1, value);
    }

    public bool AutoRetargetIncludeP2
    {
        get => _autoRetargetIncludeP2;
        set => SetEditableProperty(ref _autoRetargetIncludeP2, value);
    }

    public bool AutoRetargetIncludeP3
    {
        get => _autoRetargetIncludeP3;
        set => SetEditableProperty(ref _autoRetargetIncludeP3, value);
    }

    public bool AutoRetargetRequireAiTriageCategory
    {
        get => _autoRetargetRequireAiTriageCategory;
        set => SetEditableProperty(ref _autoRetargetRequireAiTriageCategory, value);
    }

    public bool AutoRetargetIncludeOwnedPrComments
    {
        get => _autoRetargetIncludeOwnedPrComments;
        set => SetEditableProperty(ref _autoRetargetIncludeOwnedPrComments, value);
    }

    public bool AutoRetargetIncludePrMentions
    {
        get => _autoRetargetIncludePrMentions;
        set => SetEditableProperty(ref _autoRetargetIncludePrMentions, value);
    }

    public string AutoRetargetDefaultModel
    {
        get => _autoRetargetDefaultModel;
        set => SetEditableProperty(ref _autoRetargetDefaultModel, value ?? string.Empty);
    }

    public AutoRetargetModelSelectionMode AutoRetargetModelSelectionMode
    {
        get => _autoRetargetModelSelectionMode;
        set => SetEditableProperty(ref _autoRetargetModelSelectionMode, value);
    }

    public AutoRetargetPermissionMode AutoRetargetPermissionMode
    {
        get => _autoRetargetPermissionMode;
        set
        {
            if (SetEditableProperty(ref _autoRetargetPermissionMode, value))
            {
                OnPropertyChanged(nameof(AutoRetargetPermissionModeHint));
            }
        }
    }

    public bool AutoRetargetAutoCommit
    {
        get => _autoRetargetAutoCommit;
        set
        {
            if (!SetEditableProperty(ref _autoRetargetAutoCommit, value))
            {
                return;
            }

            if (!value && !_isLoadingConfig && _autoRetargetAutoPush)
            {
                AutoRetargetAutoPush = false;
            }

            OnPropertyChanged(nameof(AutoRetargetCanAutoPush));
            OnPropertyChanged(nameof(AutoRetargetRespondWithoutPushHint));
            OnPropertyChanged(nameof(AutoRetargetAutonomySummary));
        }
    }

    public bool AutoRetargetAutoPush
    {
        get => _autoRetargetAutoPush;
        set
        {
            if (SetEditableProperty(ref _autoRetargetAutoPush, value))
            {
                OnPropertyChanged(nameof(AutoRetargetRespondWithoutPushHint));
                OnPropertyChanged(nameof(AutoRetargetAutonomySummary));
            }
        }
    }

    public bool AutoRetargetAutoRespondToPrComment
    {
        get => _autoRetargetAutoRespondToPrComment;
        set
        {
            if (SetEditableProperty(ref _autoRetargetAutoRespondToPrComment, value))
            {
                OnPropertyChanged(nameof(AutoRetargetRespondWithoutPushHint));
                OnPropertyChanged(nameof(AutoRetargetAutonomySummary));
            }
        }
    }

    public bool AutoRetargetCanAutoPush => _autoRetargetEnabled && _autoRetargetAutoCommit;

    public string? AutoRetargetTriageDisabledWarning =>
        _autoRetargetEnabled && !_triageEnabled
            ? "AI Triage is currently disabled. Enable AI Triage in Local AI Triage so incoming PR comments are classified before automatic re-targeting can run."
            : null;

    public string? AutoRetargetRespondWithoutPushHint =>
        _autoRetargetEnabled && _autoRetargetAutoRespondToPrComment && !_autoRetargetAutoPush
            ? "Automatic push is off: PR replies will note that the fix is ready locally and pending push."
            : null;

    public string AutoRetargetPermissionModeHint => _autoRetargetPermissionMode switch
    {
        AutoRetargetPermissionMode.AcceptEdits => "Passes --permission-mode acceptEdits: file edits are accepted automatically while shell commands still ask for confirmation.",
        AutoRetargetPermissionMode.Auto => "Passes --permission-mode auto: Claude Code auto-accepts safe actions according to its built-in auto mode.",
        AutoRetargetPermissionMode.BypassPermissions => "Caution: passes --permission-mode bypassPermissions, skipping all tool confirmation prompts in the launched terminal.",
        _ => "Default interactive mode: Claude Code asks for confirmation before file edits and shell commands."
    };

    public string AutoRetargetAutonomySummary
    {
        get
        {
            if (!_autoRetargetEnabled)
            {
                return "Disabled: PR comments will not auto-launch Claude Code sessions.";
            }

            var autoActions = new List<string>();
            var manualActions = new List<string>();

            if (_autoRetargetAutoCommit) autoActions.Add("commit"); else manualActions.Add("commit");
            if (_autoRetargetAutoPush) autoActions.Add("push to the PR branch"); else manualActions.Add("push");
            if (_autoRetargetAutoRespondToPrComment) autoActions.Add("reply to the PR thread (reply-only)"); else manualActions.Add("reply");

            if (autoActions.Count == 0)
            {
                return "Safe mode: Claude edits the local working tree only and waits for you to commit, push, and reply.";
            }

            if (manualActions.Count == 0)
            {
                return "High autonomy: Claude will automatically commit, push to the PR branch, and reply to the PR thread (without resolving it).";
            }

            return $"Claude will automatically {string.Join(", ", autoActions)}, and wait for you to {string.Join(" and ", manualActions)}.";
        }
    }

    public string? AutoRetargetEligiblePrioritiesError
    {
        get => _autoRetargetEligiblePrioritiesError;
        private set => SetProperty(ref _autoRetargetEligiblePrioritiesError, value);
    }

    public string? AutoRetargetSourcesError
    {
        get => _autoRetargetSourcesError;
        private set => SetProperty(ref _autoRetargetSourcesError, value);
    }

    public string? AutoRetargetDefaultModelError
    {
        get => _autoRetargetDefaultModelError;
        private set => SetProperty(ref _autoRetargetDefaultModelError, value);
    }

    public string? AutoRetargetModelSelectionModeError
    {
        get => _autoRetargetModelSelectionModeError;
        private set => SetProperty(ref _autoRetargetModelSelectionModeError, value);
    }

    public string? AutoRetargetPermissionModeError
    {
        get => _autoRetargetPermissionModeError;
        private set => SetProperty(ref _autoRetargetPermissionModeError, value);
    }

    public string? AutoRetargetAutoPushError
    {
        get => _autoRetargetAutoPushError;
        private set => SetProperty(ref _autoRetargetAutoPushError, value);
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
            TriageProvider = current.TriageProvider;
            TriageEndpointUrl = current.TriageEndpointUrl ?? string.Empty;
            TriageModelName = current.TriageModelName ?? string.Empty;
            TriageApiKey = current.TriageApiKey ?? string.Empty;
            TriageCliCommand = current.TriageCliCommand ?? string.Empty;
            TriageCliArguments = current.TriageCliArguments ?? string.Empty;
            TriageCliOutputMode = current.TriageCliOutputMode;
            TriageCliOutputDirectory = current.TriageCliOutputDirectory ?? string.Empty;
            TriageCliWorkingDirectory = current.TriageCliWorkingDirectory ?? string.Empty;
            TriageTimeoutSecondsText = current.TriageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            TriageFallbackCategory = current.TriageFallbackCategory;
            ClaudeTerminalPreference = current.ClaudeTerminalPreference;
            DefaultRetargetAgent = Enum.IsDefined(current.DefaultRetargetAgent)
                ? current.DefaultRetargetAgent
                : RetargetAgent.Claude;
            ClaudeCliCommand = string.IsNullOrWhiteSpace(current.ClaudeCliCommand)
                ? AppConfig.DefaultClaudeCliCommand
                : current.ClaudeCliCommand;
            CodexCliCommand = string.IsNullOrWhiteSpace(current.CodexCliCommand)
                ? AppConfig.DefaultCodexCliCommand
                : current.CodexCliCommand;

            var autoRetarget = current.AutoRetarget ?? new AutoRetargetSettings();
            var eligiblePriorities = autoRetarget.EligiblePriorities ?? [];
            AutoRetargetEnabled = autoRetarget.Enabled;
            AutoRetargetIncludeP0 = eligiblePriorities.Contains(NotificationPriority.P0);
            AutoRetargetIncludeP1 = eligiblePriorities.Contains(NotificationPriority.P1);
            AutoRetargetIncludeP2 = eligiblePriorities.Contains(NotificationPriority.P2);
            AutoRetargetIncludeP3 = eligiblePriorities.Contains(NotificationPriority.P3);
            AutoRetargetRequireAiTriageCategory = autoRetarget.RequireAiTriageCategory;
            AutoRetargetIncludeOwnedPrComments = autoRetarget.IncludeOwnedPrComments;
            AutoRetargetIncludePrMentions = autoRetarget.IncludePrMentions;
            AutoRetargetDefaultModel = autoRetarget.DefaultModel ?? string.Empty;
            AutoRetargetModelSelectionMode = Enum.IsDefined(autoRetarget.ModelSelectionMode)
                ? autoRetarget.ModelSelectionMode
                : AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback;
            AutoRetargetPermissionMode = Enum.IsDefined(autoRetarget.PermissionMode)
                ? autoRetarget.PermissionMode
                : AutoRetargetPermissionMode.Interactive;
            AutoRetargetAutoCommit = autoRetarget.AutoCommit;
            AutoRetargetAutoPush = autoRetarget.AutoPush;
            AutoRetargetAutoRespondToPrComment = autoRetarget.AutoRespondToPrComment;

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
            TriageFallbackCategory,
            TriageProvider,
            string.IsNullOrWhiteSpace(TriageApiKey) ? null : TriageApiKey.Trim(),
            string.IsNullOrWhiteSpace(TriageCliCommand) ? null : TriageCliCommand.Trim(),
            TriageCliArguments.Trim(),
            TriageCliOutputMode,
            string.IsNullOrWhiteSpace(TriageCliOutputDirectory) ? null : TriageCliOutputDirectory.Trim(),
            string.IsNullOrWhiteSpace(TriageCliWorkingDirectory) ? null : TriageCliWorkingDirectory.Trim());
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
            TriageProvider = TriageProvider,
            TriageEndpointUrl = TriageEndpointUrl,
            TriageModelName = TriageModelName,
            TriageApiKey = string.IsNullOrWhiteSpace(TriageApiKey) ? null : TriageApiKey.Trim(),
            TriageCliCommand = TriageCliCommand,
            TriageCliArguments = TriageCliArguments,
            TriageCliOutputMode = TriageCliOutputMode,
            TriageCliOutputDirectory = string.IsNullOrWhiteSpace(TriageCliOutputDirectory) ? null : TriageCliOutputDirectory,
            TriageCliWorkingDirectory = string.IsNullOrWhiteSpace(TriageCliWorkingDirectory) ? null : TriageCliWorkingDirectory,
            TriageTimeoutSeconds = isTriageTimeoutInteger ? triageTimeout : AppConfig.DefaultTriageTimeoutSeconds,
            TriageFallbackCategory = TriageFallbackCategory,
            ClaudeTerminalPreference = ClaudeTerminalPreference,
            DefaultRetargetAgent = DefaultRetargetAgent,
            ClaudeCliCommand = ClaudeCliCommand,
            CodexCliCommand = CodexCliCommand,
            AutoRetarget = BuildAutoRetargetSettings(),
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
                case nameof(AppConfig.TriageProvider):
                    TriageProviderError = error.Message;
                    break;
                case nameof(AppConfig.TriageEndpointUrl):
                    TriageEndpointUrlError = error.Message;
                    break;
                case nameof(AppConfig.TriageModelName):
                    TriageModelNameError = error.Message;
                    break;
                case nameof(AppConfig.TriageApiKey):
                    TriageApiKeyError = error.Message;
                    break;
                case nameof(AppConfig.TriageCliCommand):
                    TriageCliCommandError = error.Message;
                    break;
                case nameof(AppConfig.TriageCliOutputMode):
                    TriageCliOutputModeError = error.Message;
                    break;
                case nameof(AppConfig.TriageCliOutputDirectory):
                    TriageCliOutputDirectoryError = error.Message;
                    break;
                case nameof(AppConfig.TriageCliWorkingDirectory):
                    TriageCliWorkingDirectoryError = error.Message;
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
                case nameof(AppConfig.DefaultRetargetAgent):
                    DefaultRetargetAgentError = error.Message;
                    break;
                case nameof(AppConfig.ClaudeCliCommand):
                    ClaudeCliCommandError = error.Message;
                    break;
                case nameof(AppConfig.CodexCliCommand):
                    CodexCliCommandError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.EligiblePriorities)}":
                    AutoRetargetEligiblePrioritiesError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.IncludeOwnedPrComments)}":
                    AutoRetargetSourcesError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.DefaultModel)}":
                    AutoRetargetDefaultModelError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.ModelSelectionMode)}":
                    AutoRetargetModelSelectionModeError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.PermissionMode)}":
                    AutoRetargetPermissionModeError = error.Message;
                    break;
                case $"{nameof(AppConfig.AutoRetarget)}.{nameof(AutoRetargetSettings.AutoPush)}":
                    AutoRetargetAutoPushError = error.Message;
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
        TriageProviderError = null;
        TriageEndpointUrlError = null;
        TriageModelNameError = null;
        TriageApiKeyError = null;
        TriageCliCommandError = null;
        TriageCliOutputModeError = null;
        TriageCliOutputDirectoryError = null;
        TriageCliWorkingDirectoryError = null;
        TriageTimeoutError = null;
        TriageFallbackCategoryError = null;
        ClaudeTerminalPreferenceError = null;
        DefaultRetargetAgentError = null;
        ClaudeCliCommandError = null;
        CodexCliCommandError = null;
        AutoRetargetEligiblePrioritiesError = null;
        AutoRetargetSourcesError = null;
        AutoRetargetDefaultModelError = null;
        AutoRetargetModelSelectionModeError = null;
        AutoRetargetPermissionModeError = null;
        AutoRetargetAutoPushError = null;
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
            !string.IsNullOrEmpty(TriageProviderError) ||
            !string.IsNullOrEmpty(TriageEndpointUrlError) ||
            !string.IsNullOrEmpty(TriageModelNameError) ||
            !string.IsNullOrEmpty(TriageApiKeyError) ||
            !string.IsNullOrEmpty(TriageCliCommandError) ||
            !string.IsNullOrEmpty(TriageCliOutputModeError) ||
            !string.IsNullOrEmpty(TriageCliOutputDirectoryError) ||
            !string.IsNullOrEmpty(TriageCliWorkingDirectoryError) ||
            !string.IsNullOrEmpty(TriageTimeoutError) ||
            !string.IsNullOrEmpty(TriageFallbackCategoryError) ||
            !string.IsNullOrEmpty(ClaudeTerminalPreferenceError) ||
            !string.IsNullOrEmpty(DefaultRetargetAgentError) ||
            !string.IsNullOrEmpty(ClaudeCliCommandError) ||
            !string.IsNullOrEmpty(CodexCliCommandError) ||
            !string.IsNullOrEmpty(AutoRetargetEligiblePrioritiesError) ||
            !string.IsNullOrEmpty(AutoRetargetSourcesError) ||
            !string.IsNullOrEmpty(AutoRetargetDefaultModelError) ||
            !string.IsNullOrEmpty(AutoRetargetModelSelectionModeError) ||
            !string.IsNullOrEmpty(AutoRetargetPermissionModeError) ||
            !string.IsNullOrEmpty(AutoRetargetAutoPushError) ||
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
                TriageProviderError,
                TriageEndpointUrlError,
                TriageModelNameError,
                TriageApiKeyError,
                TriageCliCommandError,
                TriageCliOutputModeError,
                TriageCliOutputDirectoryError,
                TriageCliWorkingDirectoryError,
                TriageTimeoutError,
                TriageFallbackCategoryError);

        var repoErrorCount = CountNonEmpty(
            ClaudeTerminalPreferenceError,
            DefaultRetargetAgentError,
            ClaudeCliCommandError,
            CodexCliCommandError,
            AutoRetargetEligiblePrioritiesError,
            AutoRetargetSourcesError,
            AutoRetargetDefaultModelError,
            AutoRetargetModelSelectionModeError,
            AutoRetargetPermissionModeError,
            AutoRetargetAutoPushError);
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
        _baselineTriageProvider = _triageProvider;
        _baselineTriageEndpointUrl = _triageEndpointUrl;
        _baselineTriageModelName = _triageModelName;
        _baselineTriageApiKey = _triageApiKey;
        _baselineTriageCliCommand = _triageCliCommand;
        _baselineTriageCliArguments = _triageCliArguments;
        _baselineTriageCliOutputMode = _triageCliOutputMode;
        _baselineTriageCliOutputDirectory = _triageCliOutputDirectory;
        _baselineTriageCliWorkingDirectory = _triageCliWorkingDirectory;
        _baselineTriageTimeoutSecondsText = _triageTimeoutSecondsText;
        _baselineTriageFallbackCategory = _triageFallbackCategory;
        _baselineClaudeTerminalPreference = _claudeTerminalPreference;
        _baselineDefaultRetargetAgent = _defaultRetargetAgent;
        _baselineClaudeCliCommand = _claudeCliCommand;
        _baselineCodexCliCommand = _codexCliCommand;
        _baselineAutoRetargetEnabled = _autoRetargetEnabled;
        _baselineAutoRetargetIncludeP0 = _autoRetargetIncludeP0;
        _baselineAutoRetargetIncludeP1 = _autoRetargetIncludeP1;
        _baselineAutoRetargetIncludeP2 = _autoRetargetIncludeP2;
        _baselineAutoRetargetIncludeP3 = _autoRetargetIncludeP3;
        _baselineAutoRetargetRequireAiTriageCategory = _autoRetargetRequireAiTriageCategory;
        _baselineAutoRetargetIncludeOwnedPrComments = _autoRetargetIncludeOwnedPrComments;
        _baselineAutoRetargetIncludePrMentions = _autoRetargetIncludePrMentions;
        _baselineAutoRetargetDefaultModel = _autoRetargetDefaultModel;
        _baselineAutoRetargetModelSelectionMode = _autoRetargetModelSelectionMode;
        _baselineAutoRetargetPermissionMode = _autoRetargetPermissionMode;
        _baselineAutoRetargetAutoCommit = _autoRetargetAutoCommit;
        _baselineAutoRetargetAutoPush = _autoRetargetAutoPush;
        _baselineAutoRetargetAutoRespondToPrComment = _autoRetargetAutoRespondToPrComment;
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
            _triageProvider != _baselineTriageProvider ||
            !string.Equals(_triageEndpointUrl, _baselineTriageEndpointUrl, StringComparison.Ordinal) ||
            !string.Equals(_triageModelName, _baselineTriageModelName, StringComparison.Ordinal) ||
            !string.Equals(_triageApiKey, _baselineTriageApiKey, StringComparison.Ordinal) ||
            !string.Equals(_triageCliCommand, _baselineTriageCliCommand, StringComparison.Ordinal) ||
            !string.Equals(_triageCliArguments, _baselineTriageCliArguments, StringComparison.Ordinal) ||
            _triageCliOutputMode != _baselineTriageCliOutputMode ||
            !string.Equals(_triageCliOutputDirectory, _baselineTriageCliOutputDirectory, StringComparison.Ordinal) ||
            !string.Equals(_triageCliWorkingDirectory, _baselineTriageCliWorkingDirectory, StringComparison.Ordinal) ||
            !string.Equals(_triageTimeoutSecondsText, _baselineTriageTimeoutSecondsText, StringComparison.Ordinal) ||
            _triageFallbackCategory != _baselineTriageFallbackCategory ||
            _claudeTerminalPreference != _baselineClaudeTerminalPreference ||
            _defaultRetargetAgent != _baselineDefaultRetargetAgent ||
            !string.Equals(_claudeCliCommand, _baselineClaudeCliCommand, StringComparison.Ordinal) ||
            !string.Equals(_codexCliCommand, _baselineCodexCliCommand, StringComparison.Ordinal) ||
            _autoRetargetEnabled != _baselineAutoRetargetEnabled ||
            _autoRetargetIncludeP0 != _baselineAutoRetargetIncludeP0 ||
            _autoRetargetIncludeP1 != _baselineAutoRetargetIncludeP1 ||
            _autoRetargetIncludeP2 != _baselineAutoRetargetIncludeP2 ||
            _autoRetargetIncludeP3 != _baselineAutoRetargetIncludeP3 ||
            _autoRetargetRequireAiTriageCategory != _baselineAutoRetargetRequireAiTriageCategory ||
            _autoRetargetIncludeOwnedPrComments != _baselineAutoRetargetIncludeOwnedPrComments ||
            _autoRetargetIncludePrMentions != _baselineAutoRetargetIncludePrMentions ||
            !string.Equals(_autoRetargetDefaultModel, _baselineAutoRetargetDefaultModel, StringComparison.Ordinal) ||
            _autoRetargetModelSelectionMode != _baselineAutoRetargetModelSelectionMode ||
            _autoRetargetPermissionMode != _baselineAutoRetargetPermissionMode ||
            _autoRetargetAutoCommit != _baselineAutoRetargetAutoCommit ||
            _autoRetargetAutoPush != _baselineAutoRetargetAutoPush ||
            _autoRetargetAutoRespondToPrComment != _baselineAutoRetargetAutoRespondToPrComment ||
            !currentMappings.SequenceEqual(_baselineRepositoryMappings);
    }

    private AutoRetargetSettings BuildAutoRetargetSettings()
    {
        var priorities = new List<NotificationPriority>(4);
        if (_autoRetargetIncludeP0) priorities.Add(NotificationPriority.P0);
        if (_autoRetargetIncludeP1) priorities.Add(NotificationPriority.P1);
        if (_autoRetargetIncludeP2) priorities.Add(NotificationPriority.P2);
        if (_autoRetargetIncludeP3) priorities.Add(NotificationPriority.P3);

        return new AutoRetargetSettings
        {
            Enabled = _autoRetargetEnabled,
            EligiblePriorities = priorities.ToArray(),
            RequireAiTriageCategory = _autoRetargetRequireAiTriageCategory,
            IncludeOwnedPrComments = _autoRetargetIncludeOwnedPrComments,
            IncludePrMentions = _autoRetargetIncludePrMentions,
            DefaultModel = _autoRetargetDefaultModel,
            ModelSelectionMode = _autoRetargetModelSelectionMode,
            AutoCommit = _autoRetargetAutoCommit,
            AutoPush = _autoRetargetAutoPush,
            AutoRespondToPrComment = _autoRetargetAutoRespondToPrComment,
            PermissionMode = _autoRetargetPermissionMode
        };
    }

    private void ApplyProviderDefaultsIfUnmodified(TriageProvider previousProvider, TriageProvider nextProvider)
    {
        if (nextProvider.IsHttpProvider())
        {
            var currentEndpoint = _triageEndpointUrl.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(currentEndpoint) ||
                string.Equals(currentEndpoint, AppConfig.GetDefaultTriageEndpointUrl(previousProvider), StringComparison.OrdinalIgnoreCase) ||
                IsKnownDefaultTriageEndpoint(currentEndpoint))
            {
                TriageEndpointUrl = AppConfig.GetDefaultTriageEndpointUrl(nextProvider);
            }
        }

        if (nextProvider.IsCliProvider())
        {
            var currentCommand = _triageCliCommand.Trim();
            if (string.IsNullOrEmpty(currentCommand) ||
                string.Equals(currentCommand, AppConfig.GetDefaultTriageCliCommand(previousProvider), StringComparison.OrdinalIgnoreCase) ||
                IsKnownDefaultTriageCliCommand(currentCommand))
            {
                TriageCliCommand = AppConfig.GetDefaultTriageCliCommand(nextProvider);
            }

            var currentArgs = _triageCliArguments.Trim();
            if (string.IsNullOrEmpty(currentArgs) ||
                string.Equals(currentArgs, AppConfig.GetDefaultTriageCliArguments(previousProvider, _triageCliOutputMode), StringComparison.OrdinalIgnoreCase) ||
                IsKnownDefaultTriageCliArguments(currentArgs))
            {
                TriageCliArguments = AppConfig.GetDefaultTriageCliArguments(nextProvider, _triageCliOutputMode);
            }
        }

        var currentModel = _triageModelName.Trim();
        if (string.IsNullOrEmpty(currentModel) ||
            string.Equals(currentModel, AppConfig.GetDefaultTriageModelName(previousProvider), StringComparison.OrdinalIgnoreCase) ||
            AppConfig.GetSuggestedTriageModels(previousProvider).Contains(currentModel, StringComparer.OrdinalIgnoreCase) ||
            IsKnownDefaultTriageModel(currentModel))
        {
            TriageModelName = AppConfig.GetDefaultTriageModelName(nextProvider);
        }
    }

    private void ApplyCliOutputModeDefaultArgumentsIfUnmodified(
        TriageProvider provider,
        TriageCliOutputMode previousMode,
        TriageCliOutputMode nextMode)
    {
        var currentArgs = _triageCliArguments.Trim();
        if (string.IsNullOrEmpty(currentArgs) ||
            string.Equals(currentArgs, AppConfig.GetDefaultTriageCliArguments(provider, previousMode), StringComparison.OrdinalIgnoreCase) ||
            IsKnownDefaultTriageCliArguments(currentArgs))
        {
            TriageCliArguments = AppConfig.GetDefaultTriageCliArguments(provider, nextMode);
        }
    }

    private static bool IsKnownDefaultTriageEndpoint(string endpointUrl) =>
        string.Equals(endpointUrl, AppConfig.DefaultTriageEndpointUrl, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(endpointUrl, AppConfig.DefaultOpenAiTriageEndpointUrl, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(endpointUrl, AppConfig.DefaultAnthropicTriageEndpointUrl, StringComparison.OrdinalIgnoreCase);

    private static bool IsKnownDefaultTriageModel(string modelName) =>
        string.Equals(modelName, AppConfig.DefaultTriageModelName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(modelName, AppConfig.DefaultOpenAiTriageModelName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(modelName, AppConfig.DefaultAnthropicTriageModelName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(modelName, AppConfig.DefaultClaudeCliTriageModelName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(modelName, AppConfig.DefaultCodexCliTriageModelName, StringComparison.OrdinalIgnoreCase);

    private static bool IsKnownDefaultTriageCliCommand(string command) =>
        string.Equals(command, AppConfig.DefaultClaudeCliTriageCommand, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(command, AppConfig.DefaultCodexCliTriageCommand, StringComparison.OrdinalIgnoreCase);

    private static bool IsKnownDefaultTriageCliArguments(string arguments) =>
        string.Equals(arguments, AppConfig.DefaultClaudeCliTriageArguments, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arguments, AppConfig.DefaultCodexCliTriageArgumentsStdout, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arguments, AppConfig.DefaultCodexCliTriageArgumentsMarkdown, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arguments, "{outputFile}", StringComparison.OrdinalIgnoreCase);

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
