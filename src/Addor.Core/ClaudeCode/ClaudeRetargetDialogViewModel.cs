using System.ComponentModel;
using System.Runtime.CompilerServices;
using Addor.Core.Configuration;
using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// View model backing the editable Claude Code re-target preview dialog.
/// </summary>
public sealed class ClaudeRetargetDialogViewModel : INotifyPropertyChanged
{
    private readonly MentionNotification _notification;
    private readonly IConfigService _configService;
    private readonly IClaudeRetargetSuggestionService _suggestionService;
    private readonly IClaudeSessionLauncher _sessionLauncher;

    private bool _isLoadingSuggestion;
    private string? _statusBannerText;
    private bool _isFallbackNotice;
    private RepositoryMapping? _selectedRepository;
    private string _targetDirectory = string.Empty;
    private string _promptText = string.Empty;
    private string? _errorMessage;

    public ClaudeRetargetDialogViewModel(
        MentionNotification notification,
        IConfigService configService,
        IClaudeRetargetSuggestionService suggestionService,
        IClaudeSessionLauncher sessionLauncher)
    {
        _notification = notification ?? throw new ArgumentNullException(nameof(notification));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _suggestionService = suggestionService ?? throw new ArgumentNullException(nameof(suggestionService));
        _sessionLauncher = sessionLauncher ?? throw new ArgumentNullException(nameof(sessionLauncher));

        AvailableRepositories = (_configService.Current.RepositoryMappings ?? []).ToArray();
        _promptText = ClaudeRetargetFallbackBuilder.BuildPrompt(_notification);

        var projectMatch = ClaudeRetargetFallbackBuilder.MatchRepositoryByProject(
            _notification.Project,
            AvailableRepositories);
        if (projectMatch is not null)
        {
            _selectedRepository = projectMatch;
            _targetDirectory = projectMatch.LocalPath;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string NotificationTitle => _notification.Title;

    public string ItemReference => $"{_notification.SourceLabel} #{_notification.ItemId}";

    public string SourceBadgeText => _notification.SourceKind switch
    {
        NotificationSourceKind.PullRequest => "PR",
        NotificationSourceKind.WorkItem => "Work Item",
        _ => _notification.SourceLabel
    };

    public string AuthorDisplayName => _notification.AuthorDisplayName;

    public string Project => _notification.Project;

    public IReadOnlyList<RepositoryMapping> AvailableRepositories { get; }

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

    public Task LoadSuggestionAsync(CancellationToken cancellationToken = default) =>
        RequestSuggestionAsync(cancellationToken);

    public Task RegenerateSuggestionAsync(CancellationToken cancellationToken = default) =>
        RequestSuggestionAsync(cancellationToken);

    public ClaudeLaunchResult Launch()
    {
        ErrorMessage = null;
        var config = _configService.Current;
        var result = _sessionLauncher.Launch(new ClaudeLaunchRequest(
            WorkingDirectory: TargetDirectory,
            Prompt: PromptText,
            TerminalPreference: config.ClaudeTerminalPreference,
            ClaudeCliCommand: config.ClaudeCliCommand));

        if (!result.Succeeded)
        {
            ErrorMessage = result.ErrorMessage ?? "Failed to launch Claude Code session.";
        }

        return result;
    }

    private async Task RequestSuggestionAsync(CancellationToken cancellationToken)
    {
        IsLoadingSuggestion = true;
        IsFallbackNotice = false;
        StatusBannerText = "Asking local Qwen for repository and prompt suggestion...";
        ErrorMessage = null;

        try
        {
            var suggestion = await _suggestionService
                .SuggestAsync(_notification, cancellationToken)
                .ConfigureAwait(true);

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
