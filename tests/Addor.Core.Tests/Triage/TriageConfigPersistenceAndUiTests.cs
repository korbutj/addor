using System.Text.Json;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Logging;
using Addor.Core.Notifications;
using Addor.Core.Settings;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class TriageConfigPersistenceAndUiTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-triage-ui-tests-{Guid.NewGuid():N}");

    private string ConfigPath => Path.Combine(_tempDir, "config.json");
    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void AppConfig_DefaultsEqualsAndGetHashCode_CoverAllFiveTriageFields()
    {
        var defaults = AppConfig.CreateDefault();

        Assert.False(defaults.TriageEnabled);
        Assert.Equal(AppConfig.DefaultTriageEndpointUrl, defaults.TriageEndpointUrl);
        Assert.Equal("http://localhost:11434/v1", defaults.TriageEndpointUrl);
        Assert.Equal(AppConfig.DefaultTriageModelName, defaults.TriageModelName);
        Assert.Equal("qwen2.5:7b", defaults.TriageModelName);
        Assert.Equal(AppConfig.DefaultTriageTimeoutSeconds, defaults.TriageTimeoutSeconds);
        Assert.Equal(8, defaults.TriageTimeoutSeconds);
        Assert.Equal(NotificationTriageCategory.H00man, defaults.TriageFallbackCategory);

        var baseline = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 12,
            TriageFallbackCategory = NotificationTriageCategory.Ai
        };

        var identical = baseline with { };
        Assert.True(baseline.Equals(identical));
        Assert.Equal(baseline, identical);
        Assert.Equal(baseline.GetHashCode(), identical.GetHashCode());

        AppConfig[] mutatedVariants =
        [
            baseline with { TriageEnabled = false },
            baseline with { TriageEndpointUrl = "http://localhost:8080/v1" },
            baseline with { TriageModelName = "qwen2.5:7b" },
            baseline with { TriageTimeoutSeconds = 15 },
            baseline with { TriageFallbackCategory = NotificationTriageCategory.H00man }
        ];

        foreach (var variant in mutatedVariants)
        {
            Assert.False(baseline.Equals(variant));
            Assert.NotEqual(baseline, variant);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void AppConfigValidator_TriageTimeoutRange_Enforces2To60Seconds(int timeoutSeconds, bool expectedValid)
    {
        var config = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = timeoutSeconds
        };

        var result = AppConfigValidator.Validate(config);

        Assert.Equal(expectedValid, result.IsValid);
        if (!expectedValid)
        {
            Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.TriageTimeoutSeconds));
        }
    }

    [Fact]
    public void AppConfigValidator_RequiresEndpointAndModelOnlyWhenTriageEnabled_AndRejectsInvalidUrls()
    {
        var disabledEmpty = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = false,
            TriageEndpointUrl = string.Empty,
            TriageModelName = string.Empty
        };
        Assert.True(AppConfigValidator.Validate(disabledEmpty).IsValid);

        var enabledMissingEndpointAndModel = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "   ",
            TriageModelName = "   "
        };
        var missingResult = AppConfigValidator.Validate(enabledMissingEndpointAndModel);
        Assert.False(missingResult.IsValid);
        Assert.Contains(missingResult.Errors, e => e.Field == nameof(AppConfig.TriageEndpointUrl));
        Assert.Contains(missingResult.Errors, e => e.Field == nameof(AppConfig.TriageModelName));

        var invalidUrl = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "ftp://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b"
        };
        var invalidUrlResult = AppConfigValidator.Validate(invalidUrl);
        Assert.False(invalidUrlResult.IsValid);
        Assert.Contains(invalidUrlResult.Errors, e => e.Field == nameof(AppConfig.TriageEndpointUrl));

        var validConfig = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "  http://localhost:11434/v1/  ",
            TriageModelName = "  qwen2.5:7b  "
        };
        Assert.True(AppConfigValidator.Validate(validConfig).IsValid);
        var normalized = AppConfigValidator.Normalize(validConfig);
        Assert.Equal("http://localhost:11434/v1", normalized.TriageEndpointUrl);
        Assert.Equal("qwen2.5:7b", normalized.TriageModelName);
    }

    [Fact]
    public void JsonNotificationStateStore_LegacyV1WithoutTriageCategory_LoadsUnknown_AndRoundTripsAiAndH00man()
    {
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "entries": [
                {
                  "id": "wi:1:comment:1",
                  "sourceKind": "WorkItem",
                  "itemId": 1,
                  "sourceLabel": "Bug",
                  "title": "Legacy entry",
                  "project": "Core",
                  "authorDisplayName": "Alice",
                  "snippet": "@dev check",
                  "deepLinkUrl": "https://dev.azure.com/contoso/Core/_workitems/edit/1",
                  "mentionedAtUtc": "2026-12-08T10:00:00+00:00",
                  "receivedAtUtc": "2026-12-08T10:01:00+00:00",
                  "isOpened": false,
                  "isRead": false
                }
              ]
            }
            """;
        File.WriteAllText(StatePath, legacyJson);

        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var legacyLoaded = store.Load();
        var legacyEntry = Assert.Single(legacyLoaded);
        Assert.Equal(NotificationTriageCategory.Unknown, legacyEntry.TriageCategory);

        var t0 = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
        var entries = new List<NotificationStateEntry>
        {
            new()
            {
                Id = "pr:r1:10:thread:1:comment:1",
                SourceKind = NotificationSourceKind.PullRequest,
                TriageCategory = NotificationTriageCategory.Ai,
                ItemId = 10,
                SourceLabel = "Pull Request",
                Title = "Fix typo",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0
            },
            new()
            {
                Id = "wi:20:comment:2",
                SourceKind = NotificationSourceKind.WorkItem,
                TriageCategory = NotificationTriageCategory.H00man,
                ItemId = 20,
                SourceLabel = "User Story",
                Title = "Clarify requirement",
                MentionedAtUtc = t0.AddMinutes(1),
                ReceivedAtUtc = t0.AddMinutes(1)
            }
        };

        store.Save(entries);

        using (var doc = JsonDocument.Parse(File.ReadAllText(StatePath)))
        {
            var jsonEntries = doc.RootElement.GetProperty("entries");
            Assert.Equal("Ai", jsonEntries[0].GetProperty("triageCategory").GetString());
            Assert.Equal("H00man", jsonEntries[1].GetProperty("triageCategory").GetString());
        }

        var reloaded = new JsonNotificationStateStore(StatePath).Load();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal(NotificationTriageCategory.Ai, reloaded[0].TriageCategory);
        Assert.Equal(NotificationTriageCategory.H00man, reloaded[1].TriageCategory);
    }

    [Theory]
    [InlineData(NotificationTriageCategory.Ai, "AI", true)]
    [InlineData(NotificationTriageCategory.H00man, "H00man", true)]
    [InlineData(NotificationTriageCategory.Unknown, "", false)]
    public void MentionAndAlertBannerViewModels_ExposeExpectedTriageBadgeAndForwardedProperties(
        NotificationTriageCategory category,
        string expectedBadgeText,
        bool expectedHasCategory)
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var mentionVm = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = $"wi:5:comment:{(int)category}",
            SourceKind = NotificationSourceKind.WorkItem,
            TriageCategory = category,
            ItemId = 5,
            SourceLabel = "Bug",
            Title = "Test badge",
            MentionedAtUtc = now.AddMinutes(-2),
            ReceivedAtUtc = now
        });

        Assert.Equal(category, mentionVm.TriageCategory);
        Assert.Equal(expectedBadgeText, mentionVm.TriageBadgeText);
        Assert.Equal(expectedHasCategory, mentionVm.HasTriageCategory);

        var bannerVm = new AlertBannerViewModel(mentionVm, now);
        Assert.Equal(category, bannerVm.TriageCategory);
        Assert.Equal(expectedBadgeText, bannerVm.TriageBadgeText);
        Assert.Equal(expectedHasCategory, bannerVm.HasTriageCategory);
    }

    [Fact]
    public void MentionHistoryViewModel_FiltersCountsEmptyStatesAndLiveUpdates_WorkForAllUnreadAiAndH00man()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new JsonNotificationStateStore(StatePath);
        using var service = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new InlineUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        using var viewModel = new MentionHistoryViewModel(service);
        var changedProps = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        // Initial empty states across all 4 filters
        Assert.True(viewModel.IsAllFilterSelected);
        Assert.False(viewModel.IsUnreadFilterSelected);
        Assert.False(viewModel.IsAiFilterSelected);
        Assert.False(viewModel.IsH00manFilterSelected);
        Assert.Equal(0, viewModel.AiCount);
        Assert.Equal(0, viewModel.H00manCount);
        Assert.Equal("No mentions yet", viewModel.EmptyStateTitle);

        viewModel.SetFilter(MentionHistoryFilter.Ai);
        Assert.True(viewModel.IsAiFilterSelected);
        Assert.False(viewModel.IsAllFilterSelected);
        Assert.Equal("No AI mentions", viewModel.EmptyStateTitle);
        Assert.Equal("No mentions triaged as AI.", viewModel.EmptyStateMessage);

        viewModel.SetFilter(MentionHistoryFilter.H00man);
        Assert.True(viewModel.IsH00manFilterSelected);
        Assert.False(viewModel.IsAiFilterSelected);
        Assert.Equal("No H00man mentions", viewModel.EmptyStateTitle);
        Assert.Equal("No mentions triaged as H00man.", viewModel.EmptyStateMessage);

        // Live add while H00man filter is active: H00man appears in FilteredMentions, AI does not
        var t0 = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        changedProps.Clear();
        service.AddMentions([
            CreateMention("m-ai-1", 1, NotificationTriageCategory.Ai, t0),
            CreateMention("m-human-1", 2, NotificationTriageCategory.H00man, t0.AddMinutes(1)),
            CreateMention("m-unknown-1", 3, NotificationTriageCategory.Unknown, t0.AddMinutes(2))
        ]);

        Assert.Equal(1, viewModel.AiCount);
        Assert.Equal(1, viewModel.H00manCount);
        Assert.Equal(3, viewModel.TotalCount);
        Assert.Contains(nameof(MentionHistoryViewModel.AiCount), changedProps);
        Assert.Contains(nameof(MentionHistoryViewModel.H00manCount), changedProps);
        Assert.Contains(nameof(MentionHistoryViewModel.IsEmpty), changedProps);
        var h00manItem = Assert.Single(viewModel.FilteredMentions);
        Assert.Equal("m-human-1", h00manItem.Id);

        // Switch to Ai filter and add another AI mention live
        viewModel.SetFilter(MentionHistoryFilter.Ai);
        var initialAi = Assert.Single(viewModel.FilteredMentions);
        Assert.Equal("m-ai-1", initialAi.Id);

        changedProps.Clear();
        service.AddMentions([CreateMention("m-ai-2", 4, NotificationTriageCategory.Ai, t0.AddMinutes(3))]);

        Assert.Equal(2, viewModel.AiCount);
        Assert.Equal(1, viewModel.H00manCount);
        Assert.Contains(nameof(MentionHistoryViewModel.AiCount), changedProps);
        Assert.Equal(["m-ai-2", "m-ai-1"], viewModel.FilteredMentions.Select(m => m.Id).ToArray());

        // Mark one read and check Unread and All filters
        service.MarkRead("m-ai-1");
        viewModel.SetFilter(MentionHistoryFilter.Unread);
        Assert.True(viewModel.IsUnreadFilterSelected);
        Assert.Equal(3, viewModel.FilteredMentions.Count);
        Assert.DoesNotContain(viewModel.FilteredMentions, m => m.Id == "m-ai-1");

        viewModel.SetFilter(MentionHistoryFilter.All);
        Assert.True(viewModel.IsAllFilterSelected);
        Assert.Equal(4, viewModel.FilteredMentions.Count);
    }

    [Fact]
    public void SettingsViewModel_LoadsSavesAndTracksDirtyStateForTriageFields()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 12,
            TriageFallbackCategory = NotificationTriageCategory.Ai
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        Assert.True(viewModel.TriageEnabled);
        Assert.Equal("http://localhost:11434/v1", viewModel.TriageEndpointUrl);
        Assert.Equal("qwen3:8b", viewModel.TriageModelName);
        Assert.Equal("12", viewModel.TriageTimeoutSecondsText);
        Assert.Equal(NotificationTriageCategory.Ai, viewModel.TriageFallbackCategory);
        Assert.False(viewModel.HasChanges);

        // Dirty tracking for each triage field
        viewModel.TriageEnabled = false;
        Assert.True(viewModel.HasChanges);
        viewModel.TriageEnabled = true;
        Assert.False(viewModel.HasChanges);

        viewModel.TriageEndpointUrl = "http://localhost:1234/v1";
        Assert.True(viewModel.HasChanges);
        viewModel.TriageEndpointUrl = "http://localhost:11434/v1";
        Assert.False(viewModel.HasChanges);

        viewModel.TriageModelName = "qwen2.5:14b";
        Assert.True(viewModel.HasChanges);
        viewModel.TriageModelName = "qwen3:8b";
        Assert.False(viewModel.HasChanges);

        viewModel.TriageTimeoutSecondsText = "20";
        Assert.True(viewModel.HasChanges);
        viewModel.TriageTimeoutSecondsText = "12";
        Assert.False(viewModel.HasChanges);

        viewModel.TriageFallbackCategory = NotificationTriageCategory.H00man;
        Assert.True(viewModel.HasChanges);
        viewModel.TriageFallbackCategory = NotificationTriageCategory.Ai;
        Assert.False(viewModel.HasChanges);

        // Edit and save
        viewModel.TriageEndpointUrl = "  http://127.0.0.1:11434/v1/  ";
        viewModel.TriageModelName = "  qwen3:14b  ";
        viewModel.TriageTimeoutSecondsText = "25";
        viewModel.TriageFallbackCategory = NotificationTriageCategory.H00man;
        Assert.True(viewModel.HasChanges);

        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasChanges);
        Assert.False(viewModel.HasValidationErrors);

        var reloaded = new JsonConfigService(ConfigPath).Load();
        Assert.True(reloaded.TriageEnabled);
        Assert.Equal("http://127.0.0.1:11434/v1", reloaded.TriageEndpointUrl);
        Assert.Equal("qwen3:14b", reloaded.TriageModelName);
        Assert.Equal(25, reloaded.TriageTimeoutSeconds);
        Assert.Equal(NotificationTriageCategory.H00man, reloaded.TriageFallbackCategory);
    }

    [Theory]
    [InlineData("", "", "abc")]
    [InlineData("ftp://localhost:11434/v1", "   ", "1")]
    [InlineData("not-a-url", "", "61")]
    public void SettingsViewModel_InvalidTriageInputs_PopulateInlineErrorsAndBlockSave(
        string endpointUrl,
        string modelName,
        string timeoutText)
    {
        var configService = new JsonConfigService(ConfigPath);
        var initial = configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = false
        });
        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        viewModel.TriageEnabled = true;
        viewModel.TriageEndpointUrl = endpointUrl;
        viewModel.TriageModelName = modelName;
        viewModel.TriageTimeoutSecondsText = timeoutText;

        var saved = viewModel.TrySave();

        Assert.False(saved);
        Assert.True(viewModel.HasValidationErrors);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.TriageEndpointUrlError));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.TriageModelNameError));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.TriageTimeoutError));
        Assert.Equal(initial, configService.Current);
    }

    [Fact]
    public async Task SettingsViewModel_TestTriageConnectionAsync_ReportsSuccessFailureAndExceptionStates()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 10
        });

        var classifier = new FakeTriageClassifier();
        var viewModel = new SettingsViewModel(
            configService,
            new FakeStartupRegistrationService(),
            triageClassifier: classifier);

        Assert.True(viewModel.CanTestTriageConnection);

        classifier.NextResult = new TriageConnectionTestResult(true, "Connected to 'qwen3:8b' (12 ms).", TimeSpan.FromMilliseconds(12));
        await viewModel.TestTriageConnectionAsync();

        Assert.False(viewModel.IsTestingTriageConnection);
        Assert.True(viewModel.CanTestTriageConnection);
        Assert.True(viewModel.TriageConnectionTestSucceeded);
        Assert.Equal("Connected to 'qwen3:8b' (12 ms).", viewModel.TriageConnectionStatusMessage);
        Assert.NotNull(classifier.LastSettings);
        Assert.Equal("http://localhost:11434/v1", classifier.LastSettings.EndpointUrl);
        Assert.Equal("qwen3:8b", classifier.LastSettings.ModelName);
        Assert.Equal(TimeSpan.FromSeconds(10), classifier.LastSettings.Timeout);

        classifier.NextResult = new TriageConnectionTestResult(false, "Endpoint returned HTTP 500.");
        await viewModel.TestTriageConnectionAsync();

        Assert.False(viewModel.IsTestingTriageConnection);
        Assert.False(viewModel.TriageConnectionTestSucceeded);
        Assert.Equal("Endpoint returned HTTP 500.", viewModel.TriageConnectionStatusMessage);

        classifier.NextException = new InvalidOperationException("Unexpected failure");
        await viewModel.TestTriageConnectionAsync();

        Assert.False(viewModel.IsTestingTriageConnection);
        Assert.False(viewModel.TriageConnectionTestSucceeded);
        Assert.Contains("Unexpected failure", viewModel.TriageConnectionStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AppConfigValidator_CloudProvidersRequireApiKeyWhenEnabled_LocalDoesNot()
    {
        var openAiMissingKey = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.OpenAi,
            TriageEndpointUrl = AppConfig.DefaultOpenAiTriageEndpointUrl,
            TriageModelName = AppConfig.DefaultOpenAiTriageModelName,
            TriageApiKey = "   "
        };

        var openAiResult = AppConfigValidator.Validate(openAiMissingKey);
        Assert.False(openAiResult.IsValid);
        Assert.Contains(openAiResult.Errors, e => e.Field == nameof(AppConfig.TriageApiKey));

        var anthropicWithKey = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.Anthropic,
            TriageEndpointUrl = AppConfig.DefaultAnthropicTriageEndpointUrl,
            TriageModelName = AppConfig.DefaultAnthropicTriageModelName,
            TriageApiKey = "sk-ant-valid-test-key"
        };

        Assert.True(AppConfigValidator.Validate(anthropicWithKey).IsValid);

        var openAiDisabledWithoutKey = openAiMissingKey with { TriageEnabled = false };
        Assert.True(AppConfigValidator.Validate(openAiDisabledWithoutKey).IsValid);
    }

    [Fact]
    public async Task SettingsViewModel_SwitchingProviderSwapsDefaultUrlAndModel_AndPersistsProviderAndApiKey()
    {
        var configService = new JsonConfigService(ConfigPath, NullLogger<JsonConfigService>.Instance);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.Local
        });

        var fakeClassifier = new FakeTriageClassifier();
        var viewModel = new SettingsViewModel(
            configService,
            new FakeStartupRegistrationService(),
            triageClassifier: fakeClassifier);

        Assert.Equal(TriageProvider.Local, viewModel.TriageProvider);
        Assert.Equal(AppConfig.DefaultTriageEndpointUrl, viewModel.TriageEndpointUrl);
        Assert.Equal(AppConfig.DefaultTriageModelName, viewModel.TriageModelName);

        viewModel.TriageProvider = TriageProvider.OpenAi;
        Assert.Equal(AppConfig.DefaultOpenAiTriageEndpointUrl, viewModel.TriageEndpointUrl);
        Assert.Equal(AppConfig.DefaultOpenAiTriageModelName, viewModel.TriageModelName);

        viewModel.TriageProvider = TriageProvider.Anthropic;
        Assert.Equal(AppConfig.DefaultAnthropicTriageEndpointUrl, viewModel.TriageEndpointUrl);
        Assert.Equal(AppConfig.DefaultAnthropicTriageModelName, viewModel.TriageModelName);

        // Missing API key fails validation inline
        Assert.False(viewModel.TrySave());
        Assert.False(string.IsNullOrWhiteSpace(viewModel.TriageApiKeyError));

        viewModel.TriageApiKey = "  sk-ant-test-key-9876543210  ";
        await viewModel.TestTriageConnectionAsync();
        Assert.NotNull(fakeClassifier.LastSettings);
        Assert.Equal(TriageProvider.Anthropic, fakeClassifier.LastSettings!.Provider);
        Assert.Equal("sk-ant-test-key-9876543210", fakeClassifier.LastSettings.ApiKey);

        Assert.True(viewModel.TrySave());
        Assert.Null(viewModel.TriageApiKeyError);

        var reloaded = new JsonConfigService(ConfigPath, NullLogger<JsonConfigService>.Instance).Load();
        Assert.Equal(TriageProvider.Anthropic, reloaded.TriageProvider);
        Assert.Equal(AppConfig.DefaultAnthropicTriageEndpointUrl, reloaded.TriageEndpointUrl);
        Assert.Equal(AppConfig.DefaultAnthropicTriageModelName, reloaded.TriageModelName);
        Assert.Equal("sk-ant-test-key-9876543210", reloaded.TriageApiKey);
    }

    [Fact]
    public void LogSecretRedactor_RedactsAnthropicAndOpenAiApiKeys()
    {
        var input = """x-api-key: sk-ant-api03-1234567890abcdef123456 and {"triageApiKey":"sk-proj-abcdef1234567890abcdef"}""";

        var redacted = LogSecretRedactor.Redact(input);

        Assert.DoesNotContain("sk-ant-api03-1234567890abcdef123456", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-abcdef1234567890abcdef", redacted, StringComparison.Ordinal);
        Assert.Contains(LogSecretRedactor.RedactedPlaceholder, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsViewModel_TriageModelOptions_UpdatesPerSelectedProviderAndResetsCuratedModelsOnSwitch()
    {
        Directory.CreateDirectory(_tempDir);
        var configService = new JsonConfigService(ConfigPath, NullLogger<JsonConfigService>.Instance);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.ClaudeCli,
            TriageCliCommand = AppConfig.DefaultClaudeCliTriageCommand,
            TriageCliArguments = AppConfig.DefaultClaudeCliTriageArguments,
            TriageModelName = "claude-haiku-5-5"
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        Assert.Contains("claude-opus-5-5", viewModel.TriageModelOptions);
        Assert.Contains("claude-sonnet-5-5", viewModel.TriageModelOptions);
        Assert.Contains("claude-haiku-5-5", viewModel.TriageModelOptions);

        viewModel.TriageModelName = "claude-sonnet-5-5";
        viewModel.TriageProvider = TriageProvider.CodexCli;

        Assert.Equal(AppConfig.DefaultCodexCliTriageModelName, viewModel.TriageModelName);
        Assert.Contains("gpt-6-luna", viewModel.TriageModelOptions);
        Assert.Contains("gpt-6.2-sol", viewModel.TriageModelOptions);
        Assert.Contains("gpt-6.1-terra", viewModel.TriageModelOptions);

        viewModel.TriageProvider = TriageProvider.CustomCli;
        Assert.Empty(viewModel.TriageModelOptions);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static MentionNotification CreateMention(
        string id,
        int itemId,
        NotificationTriageCategory triageCategory,
        DateTimeOffset mentionedAtUtc) => new()
        {
            Id = id,
            SourceKind = NotificationSourceKind.WorkItem,
            TriageCategory = triageCategory,
            ItemId = itemId,
            SourceLabel = "Bug",
            Title = $"Item {itemId}",
            Project = "Core",
            AuthorDisplayName = "Alice",
            Snippet = "@dev check",
            DeepLinkUrl = $"https://dev.azure.com/contoso/Core/_workitems/edit/{itemId}",
            MentionedAtUtc = mentionedAtUtc
        };

    private sealed class FakeTriageClassifier : INotificationTriageClassifier
    {
        public TriageEndpointSettings? LastSettings { get; private set; }
        public TriageConnectionTestResult NextResult { get; set; } = new(true, "OK", TimeSpan.FromMilliseconds(1));
        public Exception? NextException { get; set; }

        public Task<NotificationTriageCategory> ClassifyAsync(
            MentionNotification notification,
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(NotificationTriageCategory.H00man);

        public Task<TriageConnectionTestResult> TestConnectionAsync(
            TriageEndpointSettings settings,
            CancellationToken cancellationToken = default)
        {
            LastSettings = settings;
            if (NextException is not null)
            {
                var ex = NextException;
                NextException = null;
                throw ex;
            }

            return Task.FromResult(NextResult);
        }
    }

    private sealed class FakeStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
        public bool Reconcile(bool startWithWindows) => true;
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class InlineUiThreadDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;
        public void Invoke(Action action) => action();
        public void BeginInvoke(Action action) => action();
    }
}
