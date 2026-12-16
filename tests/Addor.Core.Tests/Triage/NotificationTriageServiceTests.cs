using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.Settings;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class NotificationTriageServiceTests
{
    [Fact]
    public async Task RetriageItemAsync_ClassifiesExistingUnknownItem_PersistsAndUpdatesHistoryViewModel()
    {
        var store = new InMemoryStateStore();
        using var notificationService = CreateNotificationService(store);
        notificationService.AddMentions([
            CreateNotification("wi-1", NotificationSourceKind.PullRequest, "Fix typo in README", NotificationTriageCategory.Unknown)
        ]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = false,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 8,
            TriageFallbackCategory = NotificationTriageCategory.H00man
        });

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var classifier = new DelegateTriageClassifier(async (_, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return NotificationTriageCategory.Ai;
        });

        using var triageService = new NotificationTriageService(
            notificationService,
            classifier,
            configService,
            new InlineDispatcher(),
            NullLogger<NotificationTriageService>.Instance);

        using var historyVm = new MentionHistoryViewModel(notificationService, triageService);
        Assert.True(historyVm.IsCategorizeAvailable);
        historyVm.SetFilter(MentionHistoryFilter.Ai);
        Assert.Empty(historyVm.FilteredMentions);

        var vm = notificationService.FindById("wi-1")!;
        Assert.True(vm.IsUncategorized);
        Assert.False(vm.HasTriageCategory);

        var retriageTask = historyVm.RetriageItemAsync("wi-1");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsTriaging);

        release.SetResult();
        await retriageTask;

        Assert.False(vm.IsTriaging);
        Assert.False(vm.IsUncategorized);
        Assert.True(vm.HasTriageCategory);
        Assert.Equal(NotificationTriageCategory.Ai, vm.TriageCategory);
        Assert.Equal("AI", vm.TriageBadgeText);
        Assert.Equal(1, historyVm.AiCount);
        Assert.Single(historyVm.FilteredMentions);

        var persisted = Assert.Single(store.Load());
        Assert.Equal(NotificationTriageCategory.Ai, persisted.TriageCategory);
    }

    [Fact]
    public async Task RetriageItemAsync_MissingOrBlankId_ReturnsNullWithoutCallingClassifier()
    {
        var store = new InMemoryStateStore();
        using var notificationService = CreateNotificationService(store);
        var configService = new StubConfigService(new AppConfig());
        var classifier = new DelegateTriageClassifier((_, _, _) =>
            throw new InvalidOperationException("Classifier should not be called."));

        using var triageService = new NotificationTriageService(
            notificationService,
            classifier,
            configService,
            new InlineDispatcher(),
            NullLogger<NotificationTriageService>.Instance);

        Assert.Null(await triageService.RetriageItemAsync(""));
        Assert.Null(await triageService.RetriageItemAsync("missing-id"));
    }

    [Fact]
    public async Task RetriageAllAsync_ClassifiesAllItemsWithBoundedConcurrency_AndSavesOnce()
    {
        var store = new InMemoryStateStore();
        using var notificationService = CreateNotificationService(store);
        notificationService.AddMentions([
            CreateNotification("pr-1", NotificationSourceKind.PullRequest, "Fix typo", NotificationTriageCategory.Unknown),
            CreateNotification("wi-1", NotificationSourceKind.WorkItem, "Approve release", NotificationTriageCategory.Ai),
            CreateNotification("pr-2", NotificationSourceKind.PullRequest, "Rename local var", NotificationTriageCategory.H00man)
        ]);

        var savesBefore = store.SaveCount;
        var configService = new StubConfigService(new AppConfig
        {
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 8,
            TriageFallbackCategory = NotificationTriageCategory.H00man
        });

        var currentConcurrency = 0;
        var maxObservedConcurrency = 0;
        var classifier = new DelegateTriageClassifier(async (notification, _, ct) =>
        {
            var active = Interlocked.Increment(ref currentConcurrency);
            UpdateMax(ref maxObservedConcurrency, active);
            try
            {
                await Task.Delay(25, ct);
                return notification.SourceKind == NotificationSourceKind.PullRequest
                    ? NotificationTriageCategory.Ai
                    : NotificationTriageCategory.H00man;
            }
            finally
            {
                Interlocked.Decrement(ref currentConcurrency);
            }
        });

        using var triageService = new NotificationTriageService(
            notificationService,
            classifier,
            configService,
            new InlineDispatcher(),
            NullLogger<NotificationTriageService>.Instance,
            maxConcurrency: 2);

        var result = await triageService.RetriageAllAsync();

        Assert.Equal(3, result.TotalCount);
        Assert.Equal(3, result.UpdatedCount);
        Assert.Equal(2, result.AiCount);
        Assert.Equal(1, result.H00manCount);
        Assert.Equal(0, result.UnknownCount);
        Assert.InRange(maxObservedConcurrency, 1, 2);
        Assert.Equal(savesBefore + 1, store.SaveCount);

        Assert.Equal(NotificationTriageCategory.Ai, notificationService.FindById("pr-1")!.TriageCategory);
        Assert.Equal(NotificationTriageCategory.H00man, notificationService.FindById("wi-1")!.TriageCategory);
        Assert.Equal(NotificationTriageCategory.Ai, notificationService.FindById("pr-2")!.TriageCategory);
    }

    [Fact]
    public async Task RetriageAllAsync_PropagatesPriorityToNotificationServiceAndPersistedStore()
    {
        var store = new InMemoryStateStore();
        using var notificationService = CreateNotificationService(store);
        notificationService.AddMentions([
            CreateNotification("pr-1", NotificationSourceKind.PullRequest, "Fix typo", NotificationTriageCategory.Unknown),
            CreateNotification("wi-1", NotificationSourceKind.WorkItem, "Critical outage", NotificationTriageCategory.Unknown)
        ]);

        var configService = new StubConfigService(new AppConfig
        {
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 8,
            TriageFallbackCategory = NotificationTriageCategory.H00man
        });

        var classifier = new PriorityDelegateTriageClassifier((notification, _, _) =>
            Task.FromResult(notification.SourceKind == NotificationSourceKind.PullRequest
                ? new NotificationTriageResult(NotificationTriageCategory.Ai, ["Alice"], NotificationPriority.P3)
                : new NotificationTriageResult(NotificationTriageCategory.H00man, ["Bob"], NotificationPriority.P0)));

        using var triageService = new NotificationTriageService(
            notificationService,
            classifier,
            configService,
            new InlineDispatcher(),
            NullLogger<NotificationTriageService>.Instance);

        var result = await triageService.RetriageAllAsync();

        Assert.Equal(2, result.UpdatedCount);
        var prVm = notificationService.FindById("pr-1")!;
        var wiVm = notificationService.FindById("wi-1")!;
        Assert.Equal(NotificationPriority.P3, prVm.Priority);
        Assert.True(prVm.IsMinorFix);
        Assert.Equal(NotificationPriority.P0, wiVm.Priority);
        Assert.False(wiVm.IsMinorFix);

        var persisted = store.Load();
        Assert.Equal(NotificationPriority.P3, persisted.Single(e => e.Id == "pr-1").Priority);
        Assert.Equal(NotificationPriority.P0, persisted.Single(e => e.Id == "wi-1").Priority);
    }

    [Fact]
    public async Task SettingsViewModel_RetriageAllItemsAsync_UsesCurrentUiSettingsAndUpdatesStatus()
    {
        var store = new InMemoryStateStore();
        using var notificationService = CreateNotificationService(store);
        notificationService.AddMentions([
            CreateNotification("pr-10", NotificationSourceKind.PullRequest, "Minor nit", NotificationTriageCategory.Unknown),
            CreateNotification("wi-20", NotificationSourceKind.WorkItem, "Architecture review", NotificationTriageCategory.Unknown)
        ]);

        var configService = new StubConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 8,
            TriageFallbackCategory = NotificationTriageCategory.H00man
        });

        TriageEndpointSettings? capturedSettings = null;
        var classifier = new DelegateTriageClassifier((notification, settings, _) =>
        {
            capturedSettings = settings;
            return Task.FromResult(notification.SourceKind == NotificationSourceKind.PullRequest
                ? NotificationTriageCategory.Ai
                : NotificationTriageCategory.H00man);
        });

        using var triageService = new NotificationTriageService(
            notificationService,
            classifier,
            configService,
            new InlineDispatcher(),
            NullLogger<NotificationTriageService>.Instance);

        var settingsVm = new SettingsViewModel(
            configService,
            new StubStartupRegistrationService(),
            NullLogger<SettingsViewModel>.Instance,
            triageClassifier: classifier,
            triageService: triageService);

        settingsVm.TriageEndpointUrl = "http://localhost:1234/v1";
        settingsVm.TriageModelName = "qwen3:8b";
        settingsVm.TriageTimeoutSecondsText = "12";

        Assert.True(settingsVm.CanRetriageAllItems);
        Assert.Equal("Categorize All Items", settingsVm.RetriageAllButtonText);

        await settingsVm.RetriageAllItemsAsync();

        Assert.NotNull(capturedSettings);
        Assert.Equal("http://localhost:1234/v1", capturedSettings!.EndpointUrl);
        Assert.Equal("qwen3:8b", capturedSettings.ModelName);
        Assert.Equal(TimeSpan.FromSeconds(12), capturedSettings.Timeout);
        Assert.True(settingsVm.TriageConnectionTestSucceeded);
        Assert.Equal("Categorized 2 item(s): 1 AI, 1 H00man.", settingsVm.TriageConnectionStatusMessage);
        Assert.False(settingsVm.IsRetriagingAllItems);
        Assert.True(settingsVm.CanRetriageAllItems);
    }

    private static NotificationService CreateNotificationService(INotificationStateStore store) =>
        new(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineDispatcher(),
            NullLogger<NotificationService>.Instance);

    private static MentionNotification CreateNotification(
        string id,
        NotificationSourceKind sourceKind,
        string title,
        NotificationTriageCategory category) =>
        new()
        {
            Id = id,
            SourceKind = sourceKind,
            TriageCategory = category,
            ItemId = 42,
            SourceLabel = sourceKind == NotificationSourceKind.PullRequest ? "Pull Request" : "Work Item",
            Title = title,
            Project = "Contoso",
            AuthorDisplayName = "Alex",
            Snippet = title,
            FullMessage = title,
            DeepLinkUrl = "https://dev.azure.com/contoso",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

    private static void UpdateMax(ref int target, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    private sealed class InMemoryStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];

        public int SaveCount { get; private set; }

        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();

        public void Save(IReadOnlyList<NotificationStateEntry> entries)
        {
            SaveCount++;
            _entries = entries.ToList();
        }
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class InlineDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class StubConfigService(AppConfig initial) : IConfigService
    {
        public string ConfigFilePath => "test-config.json";

        public AppConfig Current { get; private set; } = initial;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config)
        {
            var previous = Current;
            Current = config;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(previous, config));
            return config;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class StubStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;

        public bool IsEnabled() => false;

        public bool SetEnabled(bool enabled) => true;

        public bool Reconcile(bool startWithWindows) => true;
    }

    private sealed class DelegateTriageClassifier(
        Func<MentionNotification, TriageEndpointSettings, CancellationToken, Task<NotificationTriageCategory>> handler)
        : INotificationTriageClassifier
    {
        public Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            handler(notification, settings, cancellationToken);

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TriageConnectionTestResult(true, "OK"));
    }

    private sealed class PriorityDelegateTriageClassifier(
        Func<MentionNotification, TriageEndpointSettings, CancellationToken, Task<NotificationTriageResult>> handler)
        : INotificationTriageClassifier
    {
        public async Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            (await handler(notification, settings, cancellationToken).ConfigureAwait(false)).Category;

        public Task<NotificationTriageResult> ClassifyAndTagAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            handler(notification, settings, cancellationToken);

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TriageConnectionTestResult(true, "OK"));
    }
}
