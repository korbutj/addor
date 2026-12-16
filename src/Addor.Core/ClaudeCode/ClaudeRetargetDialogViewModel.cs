using System.ComponentModel;
using System.Runtime.CompilerServices;
using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Display option for selecting a target coding agent.
/// </summary>
public sealed record RetargetAgentOption(RetargetAgent Agent, string DisplayName);

/// <summary>
/// View model backing the editable coding agent re-target preview dialog.
/// </summary>
public sealed class ClaudeRetargetDialogViewModel : INotifyPropertyChanged
{
    private static readonly IReadOnlyList<RetargetAgentOption> AgentOptions =
    [
        new(RetargetAgent.Claude, RetargetModelCatalog.GetDisplayName(RetargetAgent.Claude)),
        new(RetargetAgent.Codex, RetargetModelCatalog.GetDisplayName(RetargetAgent.Codex))
    ];

    private readonly IReadOnlyList<MentionNotification> _notifications;
    private readonly IConfigService _configService;
    private readonly IClaudeRetargetSuggestionService _suggestionService;
    private readonly IClaudeSessionLauncher _sessionLauncher;

    private bool _isLoadingSuggestion;
    private string? _statusBannerText;
    private bool _isFallbackNotice;
    private RepositoryMapping? _selectedRepository;
    private string _targetDirectory = string.Empty;
    private RetargetAgent _selectedAgent;
    private string _selectedModel = string.Empty;
    private RetargetModelLevel? _suggestedModelLevel;
    private string _promptText = string.Empty;
    private string? _errorMessage;
    private string _lastRegenerationExtraContext = string.Empty;

    public ClaudeRetargetDialogViewModel(
        MentionNotification notification,
        IConfigService configService,
        IClaudeRetargetSuggestionService suggestionService,
        IClaudeSessionLauncher sessionLauncher)
        : this(
            [notification ?? throw new ArgumentNullException(nameof(notification))],
            configService,
            suggestionService,
            sessionLauncher)
    {
    }

    public ClaudeRetargetDialogViewModel(
        IReadOnlyList<MentionNotification> notifications,
        IConfigService configService,
        IClaudeRetargetSuggestionService suggestionService,
        IClaudeSessionLauncher sessionLauncher)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        if (notifications.Count == 0)
        {
            throw new ArgumentException("At least one notification is required.", nameof(notifications));
        }

        _notifications = notifications.ToArray();
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _suggestionService = suggestionService ?? throw new ArgumentNullException(nameof(suggestionService));
        _sessionLauncher = sessionLauncher ?? throw new ArgumentNullException(nameof(sessionLauncher));

        var defaultAgent = _configService.Current.DefaultRetargetAgent;
        _selectedAgent = Enum.IsDefined(defaultAgent) ? defaultAgent : RetargetAgent.Claude;

        AvailableRepositories = (_configService.Current.RepositoryMappings ?? []).ToArray();
        _promptText = ClaudeRetargetFallbackBuilder.BuildPrompt(_notifications);

        var initialProject = ClaudeRetargetFallbackBuilder.FindFirstProject(_notifications);
        var projectMatch = ClaudeRetargetFallbackBuilder.MatchRepositoryByProject(
            initialProject,
            AvailableRepositories);
        if (projectMatch is not null)
        {
            _selectedRepository = projectMatch;
            _targetDirectory = projectMatch.LocalPath;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private MentionNotification PrimaryNotification => _notifications[0];

    public IReadOnlyList<MentionNotification> Notifications => _notifications;

    public bool IsBatch => _notifications.Count > 1;

    public int NotificationCount => _notifications.Count;

    public string DialogTitle => IsBatch
        ? $"Re-target {_notifications.Count} Notifications to Coding Agent"
        : "Re-target Notification to Coding Agent";

    public string BatchBadgeText => IsBatch ? $"{_notifications.Count} comments" : string.Empty;

    public string NotificationTitle => PrimaryNotification.Title;

    public string ItemReference => $"{PrimaryNotification.SourceLabel} #{PrimaryNotification.ItemId}";

    public string SourceBadgeText => PrimaryNotification.SourceKind switch
    {
        NotificationSourceKind.PullRequest => "PR",
        NotificationSourceKind.WorkItem => "Work Item",
        _ => PrimaryNotification.SourceLabel
    };

    public string AuthorDisplayName => IsBatch
        ? $"{_notifications.Count} comments selected"
        : PrimaryNotification.AuthorDisplayName;

    public string Project => ClaudeRetargetFallbackBuilder.FindFirstProject(_notifications) ?? PrimaryNotification.Project;

    public IReadOnlyList<RepositoryMapping> AvailableRepositories { get; }

    public IReadOnlyList<RetargetAgentOption> AvailableAgents => AgentOptions;

    public IReadOnlyList<string> AvailableModels => RetargetModelCatalog.GetSuggestedModels(SelectedAgent);

    public RetargetAgent SelectedAgent
    {
        get => _selectedAgent;
        set
        {
            var previousAgent = _selectedAgent;
            if (!SetProperty(ref _selectedAgent, value))
            {
                return;
            }

            RetargetModelLevel? targetLevel = RetargetModelCatalog.TryGetLevel(previousAgent, _selectedModel, out var currentTier)
                ? currentTier
                : _suggestedModelLevel;

            OnPropertyChanged(nameof(AvailableModels));
            OnPropertyChanged(nameof(LaunchButtonText));
            SelectedModel = targetLevel.HasValue
                ? RetargetModelCatalog.GetModelForLevel(value, targetLevel.Value)
                : string.Empty;
        }
    }

    public string SelectedModel
    {
        get => _selectedModel;
        set => SetProperty(ref _selectedModel, value ?? string.Empty);
    }

    public RetargetModelLevel? SuggestedModelLevel
    {
        get => _suggestedModelLevel;
        private set
        {
            if (SetProperty(ref _suggestedModelLevel, value))
            {
                OnPropertyChanged(nameof(SuggestedModelLevelText));
            }
        }
    }

    public string? SuggestedModelLevelText => _suggestedModelLevel.HasValue
        ? $"AI suggested level: {RetargetModelCatalog.GetLevelDisplayLabel(_suggestedModelLevel.Value)}"
        : null;

    public string LaunchButtonText => RetargetModelCatalog.GetLaunchButtonText(SelectedAgent);

    public bool IsLoadingSuggestion
    {
        get => _isLoadingSuggestion;
        private set
        {
            if (SetProperty(ref _isLoadingSuggestion, value))
            {
                OnPropertyChanged(nameof(CanLaunch));
                OnPropertyChanged(nameof(CanRegenerate));
            }
        }
    }

    public string? StatusBannerText
    {
        get => _statusBannerText;
        private set => SetProperty(ref _statusBannerText, value);
    }

    public bool IsFallbackNotice
    {
        get => _isFallbackNotice;
        private set => SetProperty(ref _isFallbackNotice, value);
    }

    public RepositoryMapping? SelectedRepository
    {
        get => _selectedRepository;
        set
        {
            if (SetProperty(ref _selectedRepository, value) && value is not null)
            {
                TargetDirectory = value.LocalPath;
            }
        }
    }

    public string TargetDirectory
    {
        get => _targetDirectory;
        set
        {
            if (SetProperty(ref _targetDirectory, value ?? string.Empty))
            {
                ErrorMessage = null;
                OnPropertyChanged(nameof(CanLaunch));
            }
        }
    }

    public string PromptText
    {
        get => _promptText;
        set => SetProperty(ref _promptText, value ?? string.Empty);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public bool CanLaunch => !IsLoadingSuggestion && !string.IsNullOrWhiteSpace(TargetDirectory);

    public bool CanRegenerate => !IsLoadingSuggestion;

    public string LastRegenerationExtraContext
    {
        get => _lastRegenerationExtraContext;
        private set => SetProperty(ref _lastRegenerationExtraContext, value ?? string.Empty);
    }

    public Task LoadSuggestionAsync(CancellationToken cancellationToken = default) =>
        RequestSuggestionAsync(isRegenerate: false, extraContext: null, cancellationToken);

    public Task RegenerateSuggestionAsync(CancellationToken cancellationToken = default) =>
        RegenerateSuggestionAsync(extraContext: null, cancellationToken);

    public Task RegenerateSuggestionAsync(string? extraContext, CancellationToken cancellationToken = default)
    {
        LastRegenerationExtraContext = extraContext ?? string.Empty;
        return RequestSuggestionAsync(isRegenerate: true, extraContext: extraContext, cancellationToken);
    }

    public ClaudeLaunchResult Launch()
    {
        ErrorMessage = null;
        var config = _configService.Current;
        var cliCommand = RetargetModelCatalog.GetCliCommand(SelectedAgent, config);
        var model = string.IsNullOrWhiteSpace(SelectedModel) ? null : SelectedModel.Trim();
        var result = _sessionLauncher.Launch(new ClaudeLaunchRequest(
            WorkingDirectory: TargetDirectory,
            Prompt: PromptText,
            TerminalPreference: config.ClaudeTerminalPreference,
            ClaudeCliCommand: cliCommand,
            Agent: SelectedAgent,
            Model: model));

        if (!result.Succeeded)
        {
            ErrorMessage = result.ErrorMessage ?? $"Failed to launch {RetargetModelCatalog.GetDisplayName(SelectedAgent)} session.";
        }

        return result;
    }

    private async Task RequestSuggestionAsync(
        bool isRegenerate,
        string? extraContext,
        CancellationToken cancellationToken)
    {
        IsLoadingSuggestion = true;
        IsFallbackNotice = false;
        StatusBannerText = "Asking AI for repository and prompt suggestion...";
        ErrorMessage = null;

        try
        {
            ClaudeRetargetRegenerationContext? regenerationContext = null;
            if (isRegenerate && !string.IsNullOrWhiteSpace(extraContext))
            {
                var currentModelLevel = RetargetModelCatalog.TryGetLevel(SelectedAgent, SelectedModel, out var level)
                    ? level
                    : SuggestedModelLevel;
                regenerationContext = new ClaudeRetargetRegenerationContext(
                    ExtraContext: extraContext.Trim(),
                    CurrentRepositoryName: SelectedRepository?.Name,
                    CurrentModelLevel: currentModelLevel,
                    CurrentPrompt: PromptText);
            }

            var suggestion = await _suggestionService
                .SuggestAsync(_notifications, regenerationContext, cancellationToken)
                .ConfigureAwait(true);

            if (isRegenerate && !suggestion.UsedAi)
            {
                IsFallbackNotice = true;
                StatusBannerText = suggestion.FallbackReason ?? "Using deterministic suggestion.";
                return;
            }

            var matched = FindMatchingRepository(suggestion);
            if (matched is not null)
            {
                SelectedRepository = matched;
                TargetDirectory = matched.LocalPath;
            }
            else if (!string.IsNullOrWhiteSpace(suggestion.SuggestedLocalPath))
            {
                TargetDirectory = suggestion.SuggestedLocalPath;
            }

            if (!string.IsNullOrWhiteSpace(suggestion.SuggestedPrompt))
            {
                PromptText = suggestion.SuggestedPrompt;
            }

            SuggestedModelLevel = suggestion.SuggestedModelLevel;
            SelectedModel = suggestion.SuggestedModelLevel.HasValue
                ? RetargetModelCatalog.GetModelForLevel(SelectedAgent, suggestion.SuggestedModelLevel.Value)
                : string.Empty;

            IsFallbackNotice = !suggestion.UsedAi;
            StatusBannerText = suggestion.UsedAi
                ? (string.IsNullOrWhiteSpace(suggestion.Reasoning)
                    ? "Suggested by local AI."
                    : $"AI suggestion: {suggestion.Reasoning}")
                : (suggestion.FallbackReason ?? "Using deterministic suggestion.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusBannerText = "Suggestion request cancelled.";
            IsFallbackNotice = true;
        }
        finally
        {
            IsLoadingSuggestion = false;
        }
    }

    private RepositoryMapping? FindMatchingRepository(ClaudeRetargetSuggestion suggestion)
    {
        if (!string.IsNullOrWhiteSpace(suggestion.SuggestedRepositoryName))
        {
            var byName = AvailableRepositories.FirstOrDefault(r =>
                string.Equals(r.Name, suggestion.SuggestedRepositoryName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        if (!string.IsNullOrWhiteSpace(suggestion.SuggestedLocalPath))
        {
            return AvailableRepositories.FirstOrDefault(r =>
                string.Equals(r.LocalPath, suggestion.SuggestedLocalPath, StringComparison.OrdinalIgnoreCase));
        }

        return null;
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
