using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeRetargetDialogViewModelBatchTests
{
    private static readonly MentionNotification FirstNotification = new()
    {
        Id = "pr-99-c1",
        SourceKind = NotificationSourceKind.PullRequest,
        ItemId = 99,
        SourceLabel = "PR",
        Title = "Refactor notification pipeline",
        Project = "Addor",
        AuthorDisplayName = "Sam",
        Priority = NotificationPriority.P2,
        Snippet = "Please split coordinator logic.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/99?comment=1",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)
    };

    private static readonly MentionNotification SecondNotification = new()
    {
        Id = "pr-99-c2",
        SourceKind = NotificationSourceKind.PullRequest,
        ItemId = 99,
        SourceLabel = "PR",
        Title = "Refactor notification pipeline",
        Project = "Addor",
        AuthorDisplayName = "Alex",
        Priority = NotificationPriority.P1,
        Snippet = "Add cancellation support to dispatcher.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/99?comment=2",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 12, 5, 0, TimeSpan.Zero)
    };

    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping { Name = "Addor", LocalPath = @"C:\repos\addor", Description = "Tray app" },
        new RepositoryMapping { Name = "Backend", LocalPath = @"C:\repos\backend", Description = "API" }
    ];

    [Fact]
    public void Constructor_SingleItem_SetsSingleItemMetadataAndNonBatchFlags()
    {
        var configService = new StubConfigService(new AppConfig { RepositoryMappings = SampleMappings });
        var suggestionService = new CapturingBatchSuggestionService(
            new ClaudeRetargetSuggestion("Addor", @"C:\repos\addor", "Single", null, true, null));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        var vm = new ClaudeRetargetDialogViewModel(FirstNotification, configService, suggestionService, launcher);

        Assert.False(vm.IsBatch);
        Assert.Equal(1, vm.NotificationCount);
        Assert.Equal("Re-target Notification to Coding Agent", vm.DialogTitle);
        Assert.Equal(string.Empty, vm.BatchBadgeText);
        Assert.Equal("Sam", vm.AuthorDisplayName);
        Assert.Equal(ClaudeRetargetFallbackBuilder.BuildPrompt(FirstNotification), vm.PromptText);
    }

    [Fact]
    public async Task BatchMode_ExposesBatchMetadataInitialPromptLoadAndRegenerate()
    {
        var configService = new StubConfigService(new AppConfig
        {
            RepositoryMappings = SampleMappings,
            DefaultRetargetAgent = RetargetAgent.Claude
        });
        var suggestionService = new CapturingBatchSuggestionService(
            new ClaudeRetargetSuggestion(
                "Backend",
                @"C:\repos\backend",
                "Consolidated AI prompt for both comments.",
                "Matched backend repo.",
                true,
                null,
                RetargetModelLevel.High),
            new ClaudeRetargetSuggestion(
                "Addor",
                @"C:\repos\addor",
                "Refined batch prompt with unit tests.",
                "Adjusted per instructions.",
                true,
                null,
                RetargetModelLevel.Mid));
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        IReadOnlyList<MentionNotification> batch = [FirstNotification, SecondNotification];
        var vm = new ClaudeRetargetDialogViewModel(batch, configService, suggestionService, launcher);

        Assert.True(vm.IsBatch);
        Assert.Equal(2, vm.NotificationCount);
        Assert.Equal(2, vm.Notifications.Count);
        Assert.Equal("Re-target 2 Notifications to Coding Agent", vm.DialogTitle);
        Assert.Equal("2 comments", vm.BatchBadgeText);
        Assert.Equal("2 comments selected", vm.AuthorDisplayName);
        Assert.Equal("Addor", vm.SelectedRepository?.Name);
        Assert.Equal(@"C:\repos\addor", vm.TargetDirectory);
        Assert.Contains("1. [P2] Sam: Please split coordinator logic.", vm.PromptText, StringComparison.Ordinal);
        Assert.Contains("2. [P1] Alex: Add cancellation support to dispatcher.", vm.PromptText, StringComparison.Ordinal);

        await vm.LoadSuggestionAsync();

        Assert.Single(suggestionService.CapturedBatches);
        Assert.Equal(2, suggestionService.CapturedBatches[0].Count);
        Assert.Null(suggestionService.CapturedContexts[0]);
        Assert.Equal("Backend", vm.SelectedRepository?.Name);
        Assert.Equal(@"C:\repos\backend", vm.TargetDirectory);
        Assert.Equal("Consolidated AI prompt for both comments.", vm.PromptText);
        Assert.Equal(RetargetModelLevel.High, vm.SuggestedModelLevel);
        Assert.Equal(RetargetModelCatalog.ClaudeHighModel, vm.SelectedModel);

        await vm.RegenerateSuggestionAsync("Focus on unit tests");

        Assert.Equal(2, suggestionService.CapturedBatches.Count);
        Assert.Equal(2, suggestionService.CapturedBatches[1].Count);
        var regenContext = suggestionService.CapturedContexts[1];
        Assert.NotNull(regenContext);
        Assert.Equal("Focus on unit tests", regenContext!.ExtraContext);
        Assert.Equal("Backend", regenContext.CurrentRepositoryName);
        Assert.Equal(RetargetModelLevel.High, regenContext.CurrentModelLevel);
        Assert.Equal("Consolidated AI prompt for both comments.", regenContext.CurrentPrompt);

        Assert.Equal("Addor", vm.SelectedRepository?.Name);
        Assert.Equal("Refined batch prompt with unit tests.", vm.PromptText);
        Assert.Equal(RetargetModelLevel.Mid, vm.SuggestedModelLevel);
    }

    [Fact]
    public void Constructor_EmptyBatch_ThrowsArgumentException()
    {
        var configService = new StubConfigService(new AppConfig());
        var suggestionService = new CapturingBatchSuggestionService();
        var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

        Assert.Throws<ArgumentException>(() => new ClaudeRetargetDialogViewModel(
            Array.Empty<MentionNotification>(),
            configService,
            suggestionService,
            launcher));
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

    private sealed class CapturingBatchSuggestionService(params ClaudeRetargetSuggestion[] suggestions)
        : IClaudeRetargetSuggestionService
    {
        private int _index;

        public List<IReadOnlyList<MentionNotification>> CapturedBatches { get; } = [];
        public List<ClaudeRetargetRegenerationContext?> CapturedContexts { get; } = [];

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default) =>
            SuggestAsync([notification], null, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            ClaudeRetargetRegenerationContext? regenerationContext,
            CancellationToken cancellationToken = default) =>
            SuggestAsync([notification], regenerationContext, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            IReadOnlyList<MentionNotification> notifications,
            CancellationToken cancellationToken = default) =>
            SuggestAsync(notifications, null, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            IReadOnlyList<MentionNotification> notifications,
            ClaudeRetargetRegenerationContext? regenerationContext,
            CancellationToken cancellationToken = default)
        {
            CapturedBatches.Add(notifications);
            CapturedContexts.Add(regenerationContext);
            var item = suggestions[Math.Min(_index, suggestions.Length - 1)];
            _index++;
            return Task.FromResult(item);
        }
    }

    private sealed class StubSessionLauncher(ClaudeLaunchResult result) : IClaudeSessionLauncher
    {
        public ClaudeLaunchResult Launch(ClaudeLaunchRequest request) => result;
    }
}
