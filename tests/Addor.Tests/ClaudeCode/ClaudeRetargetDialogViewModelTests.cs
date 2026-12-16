using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Notifications;
using Xunit;

namespace Addor.Tests.ClaudeCode;

public sealed class ClaudeRetargetDialogViewModelTests
{
    private static readonly MentionNotification SampleNotification = new()
    {
        Id = "pr-99",
        SourceKind = NotificationSourceKind.PullRequest,
        ItemId = 99,
        SourceLabel = "PR",
        Title = "Refactor notification pipeline",
        Project = "Addor",
        AuthorDisplayName = "Sam",
        Snippet = "Please split coordinator logic.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/99",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)
    };

    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping { Name = "Addor", LocalPath = @"C:\repos\addor", Description = "Tray app" },
        new RepositoryMapping { Name = "Backend", LocalPath = @"C:\repos\backend", Description = "API" }
    ];

    [Fact]
    public async Task LoadSuggestionAsync_PopulatesRepositoryDirectoryPromptAndBanner()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings
        });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: "Backend",
            SuggestedLocalPath: @"C:\repos\backend",
            SuggestedPrompt: "Inspect API changes for PR #99.",
            Reasoning: "Notification references backend API.",
            UsedAi: true,
            FallbackReason: null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();

        Assert.False(vm.IsLoadingSuggestion);
        Assert.False(vm.IsFallbackNotice);
        Assert.Contains("Notification references backend API.", vm.StatusBannerText, StringComparison.Ordinal);
        Assert.Equal("Backend", vm.SelectedRepository?.Name);
        Assert.Equal(@"C:\repos\backend", vm.TargetDirectory);
        Assert.Equal("Inspect API changes for PR #99.", vm.PromptText);
        Assert.True(vm.CanLaunch);
    }

    [Fact]
    public async Task LoadSuggestionAsync_WhenFallback_SetsFallbackNotice()
    {
        var configService = new StubConfigService(new AppConfig { RepositoryMappings = SampleMappings });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: "Addor",
            SuggestedLocalPath: @"C:\repos\addor",
            SuggestedPrompt: "Fallback prompt",
            Reasoning: null,
            UsedAi: false,
            FallbackReason: "Local AI triage is disabled."));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();

        Assert.True(vm.IsFallbackNotice);
        Assert.Equal("Local AI triage is disabled.", vm.StatusBannerText);
    }

    [Fact]
    public void EditingRepoDirectoryAndPrompt_PassesEditedValuesVerbatimToLauncher()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            ClaudeTerminalPreference = ClaudeTerminalPreference.PowerShell,
            ClaudeCliCommand = "claude-custom"
        });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            null, null, "Initial", null, false, null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("pwsh.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);

        vm.SelectedRepository = SampleMappings[1];
        Assert.Equal(@"C:\repos\backend", vm.TargetDirectory);

        vm.TargetDirectory = @"D:\custom\worktree";
        vm.PromptText = "Line 1\nLine 2 \"quoted\"";

        var result = vm.Launch();

        Assert.True(result.Succeeded);
        Assert.Null(vm.ErrorMessage);
        Assert.NotNull(launcher.LastRequest);
        Assert.Equal(@"D:\custom\worktree", launcher.LastRequest!.WorkingDirectory);
        Assert.Equal("Line 1\nLine 2 \"quoted\"", launcher.LastRequest.Prompt);
        Assert.Equal(ClaudeTerminalPreference.PowerShell, launcher.LastRequest.TerminalPreference);
        Assert.Equal("claude-custom", launcher.LastRequest.ClaudeCliCommand);
    }

    [Fact]
    public void Launch_WhenLauncherFails_SurfacesErrorMessage()
    {
        var configService = new StubConfigService(new AppConfig { RepositoryMappings = SampleMappings });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            null, null, "Initial", null, false, null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Failure("Directory not found"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        vm.TargetDirectory = @"C:\missing";

        var result = vm.Launch();

        Assert.False(result.Succeeded);
        Assert.Equal("Directory not found", vm.ErrorMessage);
    }

    [Fact]
    public void FullMessageAndAlertBannerViewModels_ExposeCanRetargetToClaudeAndInvokeCallback()
    {
        var fullMessageCalled = false;
        var fullMessageVm = new FullMessageViewModel(
            "PR",
            "PR #99",
            "Title",
            "Sam",
            "Body",
            onOpenInBrowser: null,
            onRetargetToClaude: () => fullMessageCalled = true);

        Assert.True(fullMessageVm.CanRetargetToClaude);
        fullMessageVm.RetargetToClaude();
        Assert.True(fullMessageCalled);

        var fullMessageWithoutCallback = new FullMessageViewModel("PR", "PR #99", "Title", "Sam", "Body");
        Assert.False(fullMessageWithoutCallback.CanRetargetToClaude);

        var mentionVm = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = SampleNotification.Id,
            SourceKind = SampleNotification.SourceKind,
            ItemId = SampleNotification.ItemId,
            SourceLabel = SampleNotification.SourceLabel,
            Title = SampleNotification.Title,
            Project = SampleNotification.Project,
            AuthorDisplayName = SampleNotification.AuthorDisplayName,
            Snippet = SampleNotification.Snippet,
            FullMessage = SampleNotification.FullMessage,
            DeepLinkUrl = SampleNotification.DeepLinkUrl,
            MentionedAtUtc = SampleNotification.MentionedAtUtc,
            ReceivedAtUtc = SampleNotification.MentionedAtUtc
        });
        string? bannerRetargetId = null;
        var bannerVm = new AlertBannerViewModel(
            mentionVm,
            DateTimeOffset.UtcNow,
            onRetargetToClaude: id => bannerRetargetId = id);

        Assert.True(bannerVm.CanRetargetToClaude);
        bannerVm.RetargetToClaude();
        Assert.Equal("pr-99", bannerRetargetId);
    }

    [Fact]
    public async Task LoadSuggestionAsync_MapsSuggestedModelLevelAndRespectsDefaultAgent()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Codex,
            CodexCliCommand = "codex-cli"
        });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            SuggestedRepositoryName: "Backend",
            SuggestedLocalPath: @"C:\repos\backend",
            SuggestedPrompt: "Fix API",
            Reasoning: "High complexity",
            UsedAi: true,
            FallbackReason: null,
            SuggestedModelLevel: RetargetModelLevel.High));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        Assert.Equal(RetargetAgent.Codex, vm.SelectedAgent);
        Assert.Equal("Launch Codex", vm.LaunchButtonText);

        await vm.LoadSuggestionAsync();

        Assert.Equal(RetargetModelLevel.High, vm.SuggestedModelLevel);
        Assert.Equal(RetargetModelCatalog.CodexHighModel, vm.SelectedModel);
        Assert.Contains("high", vm.SuggestedModelLevelText, StringComparison.OrdinalIgnoreCase);

        vm.Launch();
        Assert.NotNull(launcher.LastRequest);
        Assert.Equal(RetargetAgent.Codex, launcher.LastRequest!.Agent);
        Assert.Equal("codex-cli", launcher.LastRequest.ClaudeCliCommand);
        Assert.Equal(RetargetModelCatalog.CodexHighModel, launcher.LastRequest.Model);
    }

    [Fact]
    public async Task SwitchingAgent_PreservesKnownTierOrFallsBackToAiTier()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Claude
        });
        var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
            "Addor", @"C:\repos\addor", "Prompt", "Low", true, null, RetargetModelLevel.Low));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();
        Assert.Equal(RetargetModelCatalog.ClaudeLowModel, vm.SelectedModel);

        // User picks High tier on Claude, then switches to Codex -> preserves High tier
        vm.SelectedModel = RetargetModelCatalog.ClaudeHighModel;
        vm.SelectedAgent = RetargetAgent.Codex;
        Assert.Equal(RetargetModelCatalog.CodexHighModel, vm.SelectedModel);
        Assert.Equal("Launch Codex", vm.LaunchButtonText);

        // User enters custom model, then switches back to Claude -> falls back to AI-suggested Low tier
        vm.SelectedModel = "my-custom-codex-model";
        vm.SelectedAgent = RetargetAgent.Claude;
        Assert.Equal(RetargetModelCatalog.ClaudeLowModel, vm.SelectedModel);
        Assert.Equal("Launch Claude Code", vm.LaunchButtonText);
    }

    [Fact]
    public async Task RegenerateSuggestionAsync_KeepsSelectedAgentAndUpdatesModelFromRegeneratedLevel()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Claude
        });
        var suggestionService = new SequencedSuggestionService(
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "First", "Mid", true, null, RetargetModelLevel.Mid),
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "Second", "No level", true, null, null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();
        Assert.Equal(RetargetModelCatalog.ClaudeMidModel, vm.SelectedModel);

        vm.SelectedAgent = RetargetAgent.Codex;
        Assert.Equal(RetargetModelCatalog.CodexMidModel, vm.SelectedModel);

        await vm.RegenerateSuggestionAsync();
        Assert.Equal(RetargetAgent.Codex, vm.SelectedAgent);
        Assert.Null(vm.SuggestedModelLevel);
        Assert.Equal(string.Empty, vm.SelectedModel);

        vm.Launch();
        Assert.Null(launcher.LastRequest!.Model);
    }

    [Fact]
    public async Task RegenerateSuggestionAsync_WithExtraContext_RemembersExtraContextAndPassesCurrentDraft()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Claude
        });
        var suggestionService = new CapturingSuggestionService(
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "Initial prompt", "Initial", true, null, RetargetModelLevel.Mid),
            new ClaudeRetargetSuggestion("Backend", @"C:\repos\backend", "Refined prompt", "Updated", true, null, RetargetModelLevel.High),
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "Fresh prompt", "Fresh", true, null, RetargetModelLevel.Low));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();
        Assert.Equal(string.Empty, vm.LastRegenerationExtraContext);
        Assert.Null(suggestionService.CapturedContexts[0]);

        vm.PromptText = "User edited prompt";
        vm.SelectedModel = RetargetModelCatalog.ClaudeHighModel;

        await vm.RegenerateSuggestionAsync("  Focus on unit tests  ");

        Assert.Equal("  Focus on unit tests  ", vm.LastRegenerationExtraContext);
        var captured = suggestionService.CapturedContexts[1];
        Assert.NotNull(captured);
        Assert.Equal("Focus on unit tests", captured!.ExtraContext);
        Assert.Equal("Addor", captured.CurrentRepositoryName);
        Assert.Equal(RetargetModelLevel.High, captured.CurrentModelLevel);
        Assert.Equal("User edited prompt", captured.CurrentPrompt);

        Assert.Equal("Backend", vm.SelectedRepository?.Name);
        Assert.Equal(@"C:\repos\backend", vm.TargetDirectory);
        Assert.Equal("Refined prompt", vm.PromptText);
        Assert.Equal(RetargetModelLevel.High, vm.SuggestedModelLevel);

        await vm.RegenerateSuggestionAsync("   ");

        Assert.Equal("   ", vm.LastRegenerationExtraContext);
        Assert.Null(suggestionService.CapturedContexts[2]);
        Assert.Equal("Fresh prompt", vm.PromptText);
    }

    [Fact]
    public async Task RegenerateSuggestionAsync_WhenFallback_PreservesExistingDraftAndShowsFallbackReason()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Claude
        });
        var suggestionService = new SequencedSuggestionService(
            new ClaudeRetargetSuggestion("Backend", @"C:\repos\backend", "Original prompt", "Initial", true, null, RetargetModelLevel.High),
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "Fallback prompt", null, false, "AI request failed: HTTP 503", null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(SampleNotification, configService, suggestionService, launcher);
        await vm.LoadSuggestionAsync();
        vm.PromptText = "User edited prompt";

        await vm.RegenerateSuggestionAsync("Please focus on tests");

        Assert.Equal("Backend", vm.SelectedRepository?.Name);
        Assert.Equal(@"C:\repos\backend", vm.TargetDirectory);
        Assert.Equal(RetargetModelCatalog.ClaudeHighModel, vm.SelectedModel);
        Assert.Equal(RetargetModelLevel.High, vm.SuggestedModelLevel);
        Assert.Equal("User edited prompt", vm.PromptText);
        Assert.True(vm.IsFallbackNotice);
        Assert.Equal("AI request failed: HTTP 503", vm.StatusBannerText);
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current => current;
#pragma warning disable CS0067
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
#pragma warning restore CS0067
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
        public AppConfig Load() => current;
        public AppConfig Save(AppConfig config) => config;
    }

    private sealed class StubSuggestionService(ClaudeRetargetSuggestion suggestion) : IClaudeRetargetSuggestionService
    {
        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(suggestion);
    }

    private sealed class SequencedSuggestionService(params ClaudeRetargetSuggestion[] suggestions) : IClaudeRetargetSuggestionService
    {
        private int _index;

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default) =>
            SuggestAsync(notification, null, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            ClaudeRetargetRegenerationContext? regenerationContext,
            CancellationToken cancellationToken = default)
        {
            var item = suggestions[Math.Min(_index, suggestions.Length - 1)];
            _index++;
            return Task.FromResult(item);
        }
    }

    private sealed class CapturingSuggestionService(params ClaudeRetargetSuggestion[] suggestions) : IClaudeRetargetSuggestionService
    {
        private int _index;
        public List<ClaudeRetargetRegenerationContext?> CapturedContexts { get; } = [];

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default) =>
            SuggestAsync(notification, null, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            ClaudeRetargetRegenerationContext? regenerationContext,
            CancellationToken cancellationToken = default)
        {
            CapturedContexts.Add(regenerationContext);
            var item = suggestions[Math.Min(_index, suggestions.Length - 1)];
            _index++;
            return Task.FromResult(item);
        }
    }

    private sealed class StubSessionLauncher(ClaudeLaunchResult result) : IClaudeSessionLauncher
    {
        public ClaudeLaunchRequest? LastRequest { get; private set; }

        public ClaudeLaunchResult Launch(ClaudeLaunchRequest request)
        {
            LastRequest = request;
            return result;
        }
    }
}
