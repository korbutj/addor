using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class AutoRetargetOptionsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-autoretarget-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Defaults_AreSafeOptInWithP2P3AndInteractiveSafeMode()
    {
        var config = AppConfig.CreateDefault();

        Assert.NotNull(config.AutoRetarget);
        Assert.False(config.AutoRetarget.Enabled);
        Assert.Equal([NotificationPriority.P2, NotificationPriority.P3], config.AutoRetarget.EligiblePriorities);
        Assert.False(config.AutoRetarget.RequireAiTriageCategory);
        Assert.True(config.AutoRetarget.IncludeOwnedPrComments);
        Assert.True(config.AutoRetarget.IncludePrMentions);
        Assert.Equal(RetargetModelCatalog.ClaudeMidModel, config.AutoRetarget.DefaultModel);
        Assert.Equal(AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback, config.AutoRetarget.ModelSelectionMode);
        Assert.Equal(AutoRetargetPermissionMode.Interactive, config.AutoRetarget.PermissionMode);
        Assert.False(config.AutoRetarget.AutoCommit);
        Assert.False(config.AutoRetarget.AutoPush);
        Assert.False(config.AutoRetarget.AutoRespondToPrComment);
    }

    [Fact]
    public void JsonConfigService_RoundTripsAutoRetargetSettingsAndHandlesLegacyJson()
    {
        Directory.CreateDirectory(_tempDir);
        var legacyPath = Path.Combine(_tempDir, "legacy-config.json");
        File.WriteAllText(
            legacyPath,
            """
            {
              "organizationUrl": "https://dev.azure.com/contoso",
              "triageEnabled": true
            }
            """);

        var legacyService = new JsonConfigService(legacyPath, NullLogger<JsonConfigService>.Instance);
        var loadedLegacy = legacyService.Load();
        Assert.False(loadedLegacy.AutoRetarget.Enabled);
        Assert.Equal([NotificationPriority.P2, NotificationPriority.P3], loadedLegacy.AutoRetarget.EligiblePriorities);
        Assert.Equal(AutoRetargetSettings.DefaultClaudeModel, loadedLegacy.AutoRetarget.DefaultModel);

        var savedPath = Path.Combine(_tempDir, "saved-config.json");
        var saveService = new JsonConfigService(savedPath, NullLogger<JsonConfigService>.Instance);
        var customConfig = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AutoRetarget = new AutoRetargetSettings
            {
                Enabled = true,
                EligiblePriorities = [NotificationPriority.P3, NotificationPriority.P1, NotificationPriority.P1],
                RequireAiTriageCategory = true,
                IncludeOwnedPrComments = true,
                IncludePrMentions = false,
                DefaultModel = "  claude-opus-5-5  ",
                ModelSelectionMode = AutoRetargetModelSelectionMode.AlwaysUseDefaultModel,
                PermissionMode = AutoRetargetPermissionMode.Auto,
                AutoCommit = true,
                AutoPush = true,
                AutoRespondToPrComment = true
            }
        };

        var saved = saveService.Save(customConfig);
        Assert.Equal([NotificationPriority.P1, NotificationPriority.P3], saved.AutoRetarget.EligiblePriorities);
        Assert.Equal("claude-opus-5-5", saved.AutoRetarget.DefaultModel);

        var reloadedService = new JsonConfigService(savedPath, NullLogger<JsonConfigService>.Instance);
        var reloaded = reloadedService.Load();
        Assert.Equal(saved, reloaded);
        Assert.Equal(saved.GetHashCode(), reloaded.GetHashCode());
        Assert.True(reloaded.AutoRetarget.Enabled);
        Assert.True(reloaded.AutoRetarget.AutoCommit);
        Assert.True(reloaded.AutoRetarget.AutoPush);
        Assert.True(reloaded.AutoRetarget.AutoRespondToPrComment);
        Assert.Equal(AutoRetargetPermissionMode.Auto, reloaded.AutoRetarget.PermissionMode);
    }

    [Fact]
    public void Validator_RejectsInvalidAutoRetargetCombinations()
    {
        var baseConfig = new AppConfig { OrganizationUrl = "https://dev.azure.com/contoso" };

        var pushWithoutCommit = AppConfigValidator.Validate(baseConfig with
        {
            AutoRetarget = new AutoRetargetSettings { AutoCommit = false, AutoPush = true }
        });
        Assert.False(pushWithoutCommit.IsValid);
        Assert.Contains(pushWithoutCommit.Errors, e => e.Field == "AutoRetarget.AutoPush");

        var enabledNoPriorities = AppConfigValidator.Validate(baseConfig with
        {
            AutoRetarget = new AutoRetargetSettings { Enabled = true, EligiblePriorities = [] }
        });
        Assert.False(enabledNoPriorities.IsValid);
        Assert.Contains(enabledNoPriorities.Errors, e => e.Field == "AutoRetarget.EligiblePriorities");

        var enabledNoSources = AppConfigValidator.Validate(baseConfig with
        {
            AutoRetarget = new AutoRetargetSettings
            {
                Enabled = true,
                IncludeOwnedPrComments = false,
                IncludePrMentions = false
            }
        });
        Assert.False(enabledNoSources.IsValid);
        Assert.Contains(enabledNoSources.Errors, e => e.Field == "AutoRetarget.IncludeOwnedPrComments");

        var invalidModelControlChar = AppConfigValidator.Validate(baseConfig with
        {
            AutoRetarget = new AutoRetargetSettings { DefaultModel = "claude\nopus" }
        });
        Assert.False(invalidModelControlChar.IsValid);
        Assert.Contains(invalidModelControlChar.Errors, e => e.Field == "AutoRetarget.DefaultModel");

        var invalidEnums = AppConfigValidator.Validate(baseConfig with
        {
            AutoRetarget = new AutoRetargetSettings
            {
                ModelSelectionMode = (AutoRetargetModelSelectionMode)99,
                PermissionMode = (AutoRetargetPermissionMode)99
            }
        });
        Assert.False(invalidEnums.IsValid);
        Assert.Contains(invalidEnums.Errors, e => e.Field == "AutoRetarget.ModelSelectionMode");
        Assert.Contains(invalidEnums.Errors, e => e.Field == "AutoRetarget.PermissionMode");
    }

    [Fact]
    public void EligibilityPolicy_WithConfigService_ReactsDynamicallyToCheckboxesAndCategoryFilter()
    {
        var configService = new MutableConfigService(new AppConfig
        {
            AutoRetarget = new AutoRetargetSettings
            {
                Enabled = false,
                EligiblePriorities = [NotificationPriority.P1, NotificationPriority.P2],
                IncludeOwnedPrComments = true,
                IncludePrMentions = false,
                RequireAiTriageCategory = true
            }
        });
        var policy = new ClaudeAutoLaunchEligibilityPolicy(configService);

        var ownedP1Ai = CreatePrNotification(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P1, NotificationTriageCategory.Ai);
        var ownedP1Human = CreatePrNotification(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P1, NotificationTriageCategory.H00man);
        var mentionP2Ai = CreatePrNotification(NotificationSourceKind.PullRequest, NotificationPriority.P2, NotificationTriageCategory.Ai);
        var ownedP3Ai = CreatePrNotification(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P3, NotificationTriageCategory.Ai);

        Assert.False(policy.IsEligible(ownedP1Ai));

        configService.Current = configService.Current with
        {
            AutoRetarget = configService.Current.AutoRetarget with { Enabled = true }
        };

        Assert.True(policy.IsEligible(ownedP1Ai));
        Assert.False(policy.IsEligible(ownedP1Human));
        Assert.False(policy.IsEligible(mentionP2Ai));
        Assert.False(policy.IsEligible(ownedP3Ai));

        configService.Current = configService.Current with
        {
            AutoRetarget = configService.Current.AutoRetarget with
            {
                EligiblePriorities = [NotificationPriority.P0, NotificationPriority.P3],
                IncludePrMentions = true,
                RequireAiTriageCategory = false
            }
        };

        Assert.False(policy.IsEligible(ownedP1Ai));
        Assert.True(policy.IsEligible(ownedP3Ai));
        Assert.True(policy.IsEligible(CreatePrNotification(NotificationSourceKind.PullRequest, NotificationPriority.P0, NotificationTriageCategory.H00man)));
    }

    [Fact]
    public async Task AutoLaunchService_WhenDisabled_ReturnsSkippedDisabledWithoutCallingSuggestionOrLauncher()
    {
        var suggestionCalls = 0;
        var launcher = new RecordingSessionLauncher();
        var service = new ClaudeAutoLaunchService(
            new MutableConfigService(new AppConfig
            {
                OrganizationUrl = "https://dev.azure.com/contoso",
                AutoRetarget = new AutoRetargetSettings { Enabled = false },
                RepositoryMappings = [new RepositoryMapping { Name = "addor-repo", LocalPath = @"C:\repos\addor" }]
            }),
            new DelegateSuggestionService((_, _) =>
            {
                suggestionCalls++;
                return Task.FromResult(new ClaudeRetargetSuggestion("addor-repo", @"C:\repos\addor", "Fix", null, true, null));
            }),
            launcher,
            directoryExists: _ => true);

        var result = await service.TryAutoLaunchAsync(
            CreatePrNotification(NotificationSourceKind.PullRequest, NotificationPriority.P2, NotificationTriageCategory.Ai));

        Assert.False(result.Launched);
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedDisabled, result.Status);
        Assert.Equal(0, suggestionCalls);
        Assert.Empty(launcher.Requests);
    }

    [Theory]
    [InlineData(AutoRetargetModelSelectionMode.AlwaysUseDefaultModel, "claude-opus-5-5", RetargetModelLevel.Low, "claude-opus-5-5")]
    [InlineData(AutoRetargetModelSelectionMode.AlwaysUseDefaultModel, "custom-claude-model", RetargetModelLevel.High, "custom-claude-model")]
    [InlineData(AutoRetargetModelSelectionMode.AlwaysUseDefaultModel, "", RetargetModelLevel.High, null)]
    [InlineData(AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback, "claude-opus-5-5", RetargetModelLevel.Low, RetargetModelCatalog.ClaudeLowModel)]
    [InlineData(AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback, "claude-opus-5-5", null, "claude-opus-5-5")]
    [InlineData(AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback, "", null, RetargetModelCatalog.ClaudeLowModel)]
    public async Task AutoLaunchService_ModelSelectionModeAndPermissionMode_AreForwardedToLauncher(
        AutoRetargetModelSelectionMode mode,
        string defaultModel,
        RetargetModelLevel? suggestedLevel,
        string? expectedModel)
    {
        var launcher = new RecordingSessionLauncher();
        var configService = new MutableConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AutoRetarget = new AutoRetargetSettings
            {
                Enabled = true,
                EligiblePriorities = [NotificationPriority.P3],
                DefaultModel = defaultModel,
                ModelSelectionMode = mode,
                PermissionMode = AutoRetargetPermissionMode.Auto
            },
            RepositoryMappings = [new RepositoryMapping { Name = "addor-repo", LocalPath = @"C:\repos\addor" }]
        });

        var service = new ClaudeAutoLaunchService(
            configService,
            new DelegateSuggestionService((_, _) => Task.FromResult(
                new ClaudeRetargetSuggestion("addor-repo", @"C:\repos\addor", "Fix typo.", "Simple", true, null, suggestedLevel))),
            launcher,
            directoryExists: _ => true);

        var result = await service.TryAutoLaunchAsync(
            CreatePrNotification(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P3, NotificationTriageCategory.Ai));

        Assert.True(result.Launched);
        Assert.Equal(expectedModel, result.Model);
        var request = Assert.Single(launcher.Requests);
        Assert.Equal(expectedModel, request.Model);
        Assert.Equal("auto", request.PermissionMode);
    }

    [Theory]
    [InlineData(AutoRetargetPermissionMode.Interactive, null)]
    [InlineData(AutoRetargetPermissionMode.AcceptEdits, "acceptEdits")]
    [InlineData(AutoRetargetPermissionMode.Auto, "auto")]
    [InlineData(AutoRetargetPermissionMode.BypassPermissions, "bypassPermissions")]
    public void SessionLauncher_PassesPermissionModeFlagForClaudeOnly(
        AutoRetargetPermissionMode mode,
        string? expectedCliValue)
    {
        Assert.Equal(expectedCliValue, AutoRetargetSettings.GetClaudePermissionModeCliValue(mode));

        var starter = new RecordingTerminalProcessStarter(availableExecutables: ["pwsh.exe"]);
        var launcher = new ClaudeSessionLauncher(starter, NullLogger<ClaudeSessionLauncher>.Instance, Path.Combine(_tempDir, "prompts"));

        var claudeResult = launcher.Launch(new ClaudeLaunchRequest(
            WorkingDirectory: @"C:\repos\addor",
            Prompt: "Fix PR comment",
            TerminalPreference: ClaudeTerminalPreference.PowerShell,
            Agent: RetargetAgent.Claude,
            Model: "claude-sonnet-5-5",
            PermissionMode: expectedCliValue));

        Assert.True(claudeResult.Succeeded);
        var claudeStartInfo = Assert.Single(starter.StartedProcesses);
        var decodedScript = DecodePowerShellEncodedCommand(claudeStartInfo.Arguments);
        if (expectedCliValue is null)
        {
            Assert.DoesNotContain("--permission-mode", decodedScript, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"'--permission-mode' '{expectedCliValue}'", decodedScript, StringComparison.Ordinal);
        }

        // CMD fallback path without PowerShell
        var cmdStarter = new RecordingTerminalProcessStarter(availableExecutables: ["cmd.exe"]);
        var cmdLauncher = new ClaudeSessionLauncher(cmdStarter, NullLogger<ClaudeSessionLauncher>.Instance, Path.Combine(_tempDir, "prompts-cmd"));
        var cmdResult = cmdLauncher.Launch(new ClaudeLaunchRequest(
            WorkingDirectory: @"C:\repos\addor",
            Prompt: "Fix PR comment",
            TerminalPreference: ClaudeTerminalPreference.Cmd,
            Agent: RetargetAgent.Claude,
            Model: "claude-sonnet-5-5",
            PermissionMode: expectedCliValue));
        Assert.True(cmdResult.Succeeded);
        var cmdArgs = Assert.Single(cmdStarter.StartedProcesses).Arguments;
        if (expectedCliValue is null)
        {
            Assert.DoesNotContain("--permission-mode", cmdArgs, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"--permission-mode \"{expectedCliValue}\"", cmdArgs, StringComparison.Ordinal);
        }

        // Codex ignores Claude permission mode
        var codexStarter = new RecordingTerminalProcessStarter(availableExecutables: ["pwsh.exe"]);
        var codexLauncher = new ClaudeSessionLauncher(codexStarter, NullLogger<ClaudeSessionLauncher>.Instance, Path.Combine(_tempDir, "prompts-codex"));
        var codexResult = codexLauncher.Launch(new ClaudeLaunchRequest(
            WorkingDirectory: @"C:\repos\addor",
            Prompt: "Fix PR comment",
            TerminalPreference: ClaudeTerminalPreference.PowerShell,
            Agent: RetargetAgent.Codex,
            Model: RetargetModelCatalog.CodexMidModel,
            PermissionMode: "auto"));
        Assert.True(codexResult.Succeeded);
        var codexScript = DecodePowerShellEncodedCommand(Assert.Single(codexStarter.StartedProcesses).Arguments);
        Assert.DoesNotContain("--permission-mode", codexScript, StringComparison.Ordinal);
    }

    [Fact]
    public void PromptBuilder_GeneratesExpectedInstructionsForAllAutomationCombinations()
    {
        var config = new AppConfig { OrganizationUrl = "https://dev.azure.com/contoso/" };
        var notification = CreatePrNotification(
            NotificationSourceKind.OwnedPullRequestComment,
            NotificationPriority.P2,
            NotificationTriageCategory.Ai,
            sourceBranch: "feature/fix-retry");

        // 1. Safe mode (all OFF)
        var safePrompt = ClaudeAutoRetargetPromptBuilder.BuildPrompt(
            "Fix the retry delay.",
            notification,
            config,
            new AutoRetargetSettings { AutoCommit = false, AutoPush = false, AutoRespondToPrComment = false });
        Assert.StartsWith("Fix the retry delay.", safePrompt, StringComparison.Ordinal);
        Assert.Contains("PR Source Branch: feature/fix-retry", safePrompt, StringComparison.Ordinal);
        Assert.Contains("PR Thread ID: 17", safePrompt, StringComparison.Ordinal);
        Assert.Contains("Do NOT run `git commit` or `git push`", safePrompt, StringComparison.Ordinal);
        Assert.Contains("Do NOT post a reply to the Azure DevOps PR comment thread", safePrompt, StringComparison.Ordinal);
        Assert.Contains("wait for the user to approve before posting", safePrompt, StringComparison.Ordinal);

        // 2. AutoCommit ON, AutoPush OFF, AutoRespond ON
        var commitAndReplyPrompt = ClaudeAutoRetargetPromptBuilder.BuildPrompt(
            "Fix the retry delay.",
            notification,
            config,
            new AutoRetargetSettings { AutoCommit = true, AutoPush = false, AutoRespondToPrComment = true });
        Assert.Contains("Automatic commit is ON (push is OFF)", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("do NOT run `git push`", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("Automatic PR reply is ON", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("ready locally and pending push", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("do NOT resolve or close the PR thread", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("https://dev.azure.com/contoso/Core/_apis/git/repositories/repo-guid-1/pullRequests/42/threads/17/comments?api-version=7.1", commitAndReplyPrompt, StringComparison.Ordinal);
        Assert.Contains("\"parentCommentId\":99", commitAndReplyPrompt, StringComparison.Ordinal);

        // 3. Full automation: AutoCommit + AutoPush + AutoRespond
        var fullPrompt = ClaudeAutoRetargetPromptBuilder.BuildPrompt(
            "Fix the retry delay.",
            notification,
            config,
            new AutoRetargetSettings { AutoCommit = true, AutoPush = true, AutoRespondToPrComment = true });
        Assert.Contains("Automatic commit and push are ON", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("`origin feature/fix-retry`", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("NEVER force-push", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("NEVER push to `main`, `master`", fullPrompt, StringComparison.Ordinal);
        Assert.Contains("pushed commit SHA", fullPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void PromptBuilder_FallsBackToParsingNotificationKeyForCoordinates()
    {
        var keyOnlyNotification = new MentionNotification
        {
            Id = "pr-owned-comment:repo-abc:88:thread:12:comment:34",
            SourceKind = NotificationSourceKind.OwnedPullRequestComment,
            ItemId = 88,
            SourceLabel = "PR Comment",
            Title = "Update docs",
            Project = "My Project",
            RepositoryName = "docs-repo",
            MentionedAtUtc = DateTimeOffset.UtcNow
        };

        var coords = ClaudeAutoRetargetPromptBuilder.ResolveCoordinates(keyOnlyNotification);
        Assert.Equal("repo-abc", coords.RepositoryId);
        Assert.Equal(12, coords.ThreadId);
        Assert.Equal(34, coords.CommentId);

        var prompt = ClaudeAutoRetargetPromptBuilder.BuildPrompt(
            "Fix doc typo",
            keyOnlyNotification,
            new AppConfig { OrganizationUrl = "https://dev.azure.com/contoso" },
            new AutoRetargetSettings { AutoRespondToPrComment = true });

        Assert.Contains("https://dev.azure.com/contoso/My%20Project/_apis/git/repositories/repo-abc/pullRequests/88/threads/12/comments?api-version=7.1", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void PullRequestBranchAndThreadMetadata_PropagatesThroughExtractorsAndNotificationState()
    {
        Assert.Equal("feature/auto-retarget", AzureDevOpsPrClient.NormalizeBranchName("refs/heads/feature/auto-retarget"));
        Assert.Equal("main", AzureDevOpsPrClient.NormalizeBranchName("main"));
        Assert.Null(AzureDevOpsPrClient.NormalizeBranchName("   "));

        var userId = Guid.NewGuid();
        var pr = new PullRequestInfo
        {
            PullRequestId = 77,
            Title = "Refactor poller",
            RepositoryId = "repo-77",
            RepositoryName = "addor",
            ProjectName = "Platform",
            Status = "active",
            CreatedById = userId.ToString(),
            SourceBranch = "feature/auto-retarget"
        };
        var thread = new PullRequestThread
        {
            Id = 55,
            PullRequestId = 77,
            RepositoryId = "repo-77",
            Comments =
            [
                new PullRequestComment
                {
                    Id = 66,
                    ThreadId = 55,
                    CommentType = "text",
                    AuthorId = Guid.NewGuid().ToString(),
                    AuthorDisplayName = "Reviewer",
                    Content = $"@<{userId}> please rename this variable",
                    PublishedDate = DateTimeOffset.UtcNow
                }
            ]
        };

        var mention = Assert.Single(new PullRequestMentionExtractor()
            .ExtractMentions(pr, [thread], userId, "https://dev.azure.com/contoso"));
        Assert.Equal("feature/auto-retarget", mention.SourceBranch);
        var mentionNotif = MentionNotification.FromPullRequestMention(mention);
        Assert.Equal("repo-77", mentionNotif.RepositoryId);
        Assert.Equal(55, mentionNotif.ThreadId);
        Assert.Equal(66, mentionNotif.CommentId);
        Assert.Equal("feature/auto-retarget", mentionNotif.SourceBranch);

        var owned = Assert.Single(new PullRequestOwnedCommentExtractor()
            .ExtractOwnedComments(pr, [thread], userId, "https://dev.azure.com/contoso"));
        Assert.Equal("feature/auto-retarget", owned.SourceBranch);
        var ownedNotif = MentionNotification.FromOwnedPullRequestCommentAlert(owned);
        Assert.Equal("repo-77", ownedNotif.RepositoryId);
        Assert.Equal(55, ownedNotif.ThreadId);
        Assert.Equal(66, ownedNotif.CommentId);
        Assert.Equal("feature/auto-retarget", ownedNotif.SourceBranch);

        var vm = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = ownedNotif.Id,
            SourceKind = ownedNotif.SourceKind,
            ItemId = ownedNotif.ItemId,
            SourceLabel = ownedNotif.SourceLabel,
            Title = ownedNotif.Title,
            Project = ownedNotif.Project,
            RepositoryName = ownedNotif.RepositoryName,
            RepositoryId = ownedNotif.RepositoryId,
            ThreadId = ownedNotif.ThreadId,
            CommentId = ownedNotif.CommentId,
            SourceBranch = ownedNotif.SourceBranch,
            MentionedAtUtc = ownedNotif.MentionedAtUtc,
            ReceivedAtUtc = DateTimeOffset.UtcNow
        });

        var roundTripped = vm.ToNotification();
        Assert.Equal("repo-77", roundTripped.RepositoryId);
        Assert.Equal(55, roundTripped.ThreadId);
        Assert.Equal(66, roundTripped.CommentId);
        Assert.Equal("feature/auto-retarget", roundTripped.SourceBranch);
    }

    [Fact]
    public void SettingsViewModel_AutoRetargetRoundTripCascadingAndValidation()
    {
        Directory.CreateDirectory(_tempDir);
        var configService = new JsonConfigService(Path.Combine(_tempDir, "settings-vm.json"), NullLogger<JsonConfigService>.Instance);
        configService.Load();

        var vm = new SettingsViewModel(configService, new StubStartupRegistrationService(), NullLogger<SettingsViewModel>.Instance);

        Assert.False(vm.AutoRetargetEnabled);
        Assert.False(vm.AutoRetargetIncludeP0);
        Assert.False(vm.AutoRetargetIncludeP1);
        Assert.True(vm.AutoRetargetIncludeP2);
        Assert.True(vm.AutoRetargetIncludeP3);
        Assert.False(vm.AutoRetargetCanAutoPush);
        Assert.Null(vm.AutoRetargetTriageDisabledWarning);

        vm.OrganizationUrl = "https://dev.azure.com/contoso";
        vm.AutoRetargetEnabled = true;
        Assert.NotNull(vm.AutoRetargetTriageDisabledWarning);
        Assert.True(vm.HasChanges);

        // Enabling triage clears the warning
        vm.TriageEnabled = true;
        Assert.Null(vm.AutoRetargetTriageDisabledWarning);

        // Cascading AutoCommit -> AutoPush
        vm.AutoRetargetAutoCommit = true;
        Assert.True(vm.AutoRetargetCanAutoPush);
        vm.AutoRetargetAutoPush = true;
        vm.AutoRetargetAutoCommit = false;
        Assert.False(vm.AutoRetargetAutoPush);
        Assert.False(vm.AutoRetargetCanAutoPush);

        // Validation failure when no priority levels are selected
        vm.AutoRetargetIncludeP2 = false;
        vm.AutoRetargetIncludeP3 = false;
        Assert.False(vm.TrySave());
        Assert.NotNull(vm.AutoRetargetEligiblePrioritiesError);
        Assert.True(vm.GetSection(SettingsSectionId.RepositoriesAndClaudeCode).HasErrors);

        // Fix and save full configuration
        vm.AutoRetargetIncludeP1 = true;
        vm.AutoRetargetIncludeP2 = true;
        vm.AutoRetargetRequireAiTriageCategory = true;
        vm.AutoRetargetDefaultModel = "claude-opus-5-5";
        vm.AutoRetargetModelSelectionMode = AutoRetargetModelSelectionMode.AlwaysUseDefaultModel;
        vm.AutoRetargetPermissionMode = AutoRetargetPermissionMode.Auto;
        vm.AutoRetargetAutoCommit = true;
        vm.AutoRetargetAutoPush = true;
        vm.AutoRetargetAutoRespondToPrComment = true;

        Assert.True(vm.TrySave());
        Assert.False(vm.HasChanges);
        Assert.Contains("High autonomy", vm.AutoRetargetAutonomySummary, StringComparison.Ordinal);

        var saved = configService.Current.AutoRetarget;
        Assert.True(saved.Enabled);
        Assert.Equal([NotificationPriority.P1, NotificationPriority.P2], saved.EligiblePriorities);
        Assert.True(saved.RequireAiTriageCategory);
        Assert.Equal("claude-opus-5-5", saved.DefaultModel);
        Assert.Equal(AutoRetargetModelSelectionMode.AlwaysUseDefaultModel, saved.ModelSelectionMode);
        Assert.Equal(AutoRetargetPermissionMode.Auto, saved.PermissionMode);
        Assert.True(saved.AutoCommit);
        Assert.True(saved.AutoPush);
        Assert.True(saved.AutoRespondToPrComment);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static MentionNotification CreatePrNotification(
        NotificationSourceKind sourceKind,
        NotificationPriority priority,
        NotificationTriageCategory category,
        string? sourceBranch = "feature/pr-branch") => new()
        {
            Id = sourceKind == NotificationSourceKind.OwnedPullRequestComment
                ? "pr-owned-comment:repo-guid-1:42:thread:17:comment:99"
                : "pr:repo-guid-1:42:thread:17:comment:99",
            SourceKind = sourceKind,
            Priority = priority,
            TriageCategory = category,
            ItemId = 42,
            SourceLabel = sourceKind == NotificationSourceKind.OwnedPullRequestComment ? "PR Comment" : "Pull Request",
            Title = "Fix minor naming issue",
            Project = "Core",
            RepositoryName = "addor-repo",
            RepositoryId = "repo-guid-1",
            ThreadId = 17,
            CommentId = 99,
            SourceBranch = sourceBranch,
            AuthorDisplayName = "Alice",
            Snippet = "Please adjust retry delay.",
            FullMessage = "Please adjust retry delay to 500ms.",
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/42?discussionId=17",
            MentionedAtUtc = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero)
        };

    private static string DecodePowerShellEncodedCommand(string arguments)
    {
        const string marker = "-EncodedCommand ";
        var idx = arguments.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Expected {marker} in '{arguments}'.");
        var base64 = arguments[(idx + marker.Length)..].Trim();
        return Encoding.Unicode.GetString(Convert.FromBase64String(base64));
    }

    private sealed class MutableConfigService(AppConfig initial) : IConfigService
    {
        public string ConfigFilePath => "memory://config.json";

        public AppConfig Current { get; set; } = initial;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config)
        {
            Current = AppConfigValidator.Normalize(config);
            return Current;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            AppConfigValidator.Validate(config, allowEmptyOrganizationUrl);
    }

    private sealed class DelegateSuggestionService(
        Func<MentionNotification, CancellationToken, Task<ClaudeRetargetSuggestion>> handler) : IClaudeRetargetSuggestionService
    {
        public Task<ClaudeRetargetSuggestion> SuggestAsync(MentionNotification notification, CancellationToken cancellationToken = default) =>
            handler(notification, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(MentionNotification notification, ClaudeRetargetRegenerationContext? regenerationContext, CancellationToken cancellationToken = default) =>
            handler(notification, cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(IReadOnlyList<MentionNotification> notifications, CancellationToken cancellationToken = default) =>
            handler(notifications[0], cancellationToken);

        public Task<ClaudeRetargetSuggestion> SuggestAsync(IReadOnlyList<MentionNotification> notifications, ClaudeRetargetRegenerationContext? regenerationContext, CancellationToken cancellationToken = default) =>
            handler(notifications[0], cancellationToken);
    }

    private sealed class RecordingSessionLauncher : IClaudeSessionLauncher
    {
        public List<ClaudeLaunchRequest> Requests { get; } = [];

        public ClaudeLaunchResult Launch(ClaudeLaunchRequest request)
        {
            Requests.Add(request);
            return ClaudeLaunchResult.Success("wt.exe");
        }
    }

    private sealed class RecordingTerminalProcessStarter(params string[] availableExecutables) : ITerminalProcessStarter
    {
        private readonly HashSet<string> _available = new(availableExecutables, StringComparer.OrdinalIgnoreCase);

        public List<ProcessStartInfo> StartedProcesses { get; } = [];

        public bool DirectoryExists(string path) => true;

        public bool ExecutableExists(string executableName) => _available.Contains(executableName);

        public bool TryStart(ProcessStartInfo startInfo, out string? errorMessage)
        {
            StartedProcesses.Add(startInfo);
            errorMessage = null;
            return true;
        }
    }

    private sealed class StubStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
        public bool Reconcile(bool startWithWindows) => true;
    }
}
