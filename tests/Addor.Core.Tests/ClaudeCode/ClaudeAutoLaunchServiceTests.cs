using System.Collections.Concurrent;
using System.IO;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.PullRequests;
using Addor.Core.Reliability;
using Addor.Core.Shell;
using Addor.Core.Themes;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Addor.Core.WorkItems;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeAutoLaunchServiceTests
{
    private static readonly TimeSpan AsyncWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyList<RepositoryMapping> DefaultMappings =
    [
        new RepositoryMapping
        {
            Name = "addor-repo",
            LocalPath = @"C:\repos\addor",
            Description = "Addor desktop tray app"
        },
        new RepositoryMapping
        {
            Name = "payments-api",
            LocalPath = @"C:\repos\payments-service",
            Description = "Payments microservice"
        }
    ];

    [Theory]
    [InlineData(NotificationSourceKind.PullRequest, NotificationPriority.P2, true)]
    [InlineData(NotificationSourceKind.PullRequest, NotificationPriority.P3, true)]
    [InlineData(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P2, true)]
    [InlineData(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P3, true)]
    [InlineData(NotificationSourceKind.PullRequest, NotificationPriority.P0, false)]
    [InlineData(NotificationSourceKind.PullRequest, NotificationPriority.P1, false)]
    [InlineData(NotificationSourceKind.PullRequest, NotificationPriority.Unknown, false)]
    [InlineData(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P0, false)]
    [InlineData(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P1, false)]
    [InlineData(NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.Unknown, false)]
    [InlineData(NotificationSourceKind.WorkItem, NotificationPriority.P2, false)]
    [InlineData(NotificationSourceKind.WorkItem, NotificationPriority.P3, false)]
    [InlineData(NotificationSourceKind.WorkItemAssignment, NotificationPriority.P2, false)]
    [InlineData(NotificationSourceKind.WorkItemAssignment, NotificationPriority.P3, false)]
    [InlineData(NotificationSourceKind.PullRequestReviewer, NotificationPriority.P2, false)]
    [InlineData(NotificationSourceKind.PullRequestReviewer, NotificationPriority.P3, false)]
    public void EligibilityPolicy_DefaultRules_MatchOnlyP2AndP3PrCommentNotifications(
        NotificationSourceKind sourceKind,
        NotificationPriority priority,
        bool expectedEligible)
    {
        var policy = new ClaudeAutoLaunchEligibilityPolicy();
        var notification = CreatePrNotification("n-1", sourceKind, priority);

        Assert.Equal(expectedEligible, policy.IsEligible(notification));
    }

    [Fact]
    public void EligibilityPolicy_NullNotification_ThrowsArgumentNullException()
    {
        var policy = new ClaudeAutoLaunchEligibilityPolicy();

        Assert.Throws<ArgumentNullException>(() => policy.IsEligible(null!));
    }

    [Fact]
    public async Task EligibilityPolicy_Extensibility_SupportsCustomSourceKindsAndCustomPolicy()
    {
        var expandedPolicy = new ClaudeAutoLaunchEligibilityPolicy(
            eligibleSourceKinds:
            [
                NotificationSourceKind.PullRequest,
                NotificationSourceKind.OwnedPullRequestComment,
                NotificationSourceKind.WorkItem
            ]);

        var workItemP2 = CreatePrNotification(
            "wi-1",
            NotificationSourceKind.WorkItem,
            NotificationPriority.P2,
            repositoryName: "addor-repo");

        var suggestionService = new StubSuggestionService((_, _) => Task.FromResult(
            new ClaudeRetargetSuggestion(
                "addor-repo",
                @"C:\repos\addor",
                "Fix bug in work item.",
                "Matched",
                UsedAi: true,
                FallbackReason: null,
                SuggestedModelLevel: RetargetModelLevel.Low)));
        var launcher = new RecordingSessionLauncher();
        var service = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            suggestionService,
            launcher,
            expandedPolicy,
            NullLogger<ClaudeAutoLaunchService>.Instance,
            directoryExists: _ => true);

        var result = await service.TryAutoLaunchAsync(workItemP2);

        Assert.True(result.Launched);
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, result.Status);
        Assert.Single(launcher.Requests);

        var customPolicyService = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            suggestionService,
            new RecordingSessionLauncher(),
            new DelegateEligibilityPolicy(n => n.SourceKind == NotificationSourceKind.WorkItemAssignment && n.Priority == NotificationPriority.P3),
            NullLogger<ClaudeAutoLaunchService>.Instance,
            directoryExists: _ => true);

        var assignmentResult = await customPolicyService.TryAutoLaunchAsync(
            CreatePrNotification("assign-1", NotificationSourceKind.WorkItemAssignment, NotificationPriority.P3, repositoryName: "addor-repo"));
        var prResult = await customPolicyService.TryAutoLaunchAsync(
            CreatePrNotification("pr-1", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo"));

        Assert.Equal(ClaudeAutoLaunchStatus.Launched, assignmentResult.Status);
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedIneligible, prResult.Status);
    }

    [Theory]
    [InlineData(NotificationPriority.P2, RetargetModelLevel.Low, RetargetModelCatalog.ClaudeLowModel)]
    [InlineData(NotificationPriority.P3, RetargetModelLevel.Mid, RetargetModelCatalog.ClaudeMidModel)]
    [InlineData(NotificationPriority.P2, RetargetModelLevel.High, RetargetModelCatalog.ClaudeHighModel)]
    [InlineData(NotificationPriority.P3, null, RetargetModelCatalog.ClaudeLowModel)]
    [InlineData(NotificationPriority.P2, null, RetargetModelCatalog.ClaudeMidModel)]
    public async Task TryAutoLaunchAsync_ResolvesClaudeModelAndBuildsExpectedLaunchRequest(
        NotificationPriority priority,
        RetargetModelLevel? suggestedLevel,
        string expectedModel)
    {
        var suggestionService = new StubSuggestionService((_, _) => Task.FromResult(
            new ClaudeRetargetSuggestion(
                "addor-repo",
                @"C:\repos\addor",
                "  Address PR nitpick on line 12.  ",
                "Reason",
                UsedAi: true,
                FallbackReason: null,
                SuggestedModelLevel: suggestedLevel)));
        var launcher = new RecordingSessionLauncher();
        var config = CreateConfig(
            terminalPreference: ClaudeTerminalPreference.PowerShell,
            claudeCliCommand: @"C:\tools\claude.cmd");
        var service = new ClaudeAutoLaunchService(
            new StubConfigService(config),
            suggestionService,
            launcher,
            directoryExists: path => string.Equals(path, @"C:\repos\addor", StringComparison.OrdinalIgnoreCase));

        var notification = CreatePrNotification("pr-model", NotificationSourceKind.PullRequest, priority, repositoryName: "addor-repo");

        var result = await service.TryAutoLaunchAsync(notification);

        Assert.True(result.Launched);
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, result.Status);
        Assert.Equal(@"C:\repos\addor", result.WorkingDirectory);
        Assert.Equal(expectedModel, result.Model);
        Assert.Equal("wt.exe", result.LaunchedTerminal);

        var request = Assert.Single(launcher.Requests);
        Assert.Equal(@"C:\repos\addor", request.WorkingDirectory);
        Assert.StartsWith("Address PR nitpick on line 12.", request.Prompt, StringComparison.Ordinal);
        Assert.Contains("## PR Context & Automation Instructions", request.Prompt, StringComparison.Ordinal);
        Assert.Contains("Do NOT run `git commit` or `git push`", request.Prompt, StringComparison.Ordinal);
        Assert.Contains("Do NOT post a reply to the Azure DevOps PR comment thread", request.Prompt, StringComparison.Ordinal);
        Assert.Equal(ClaudeTerminalPreference.PowerShell, request.TerminalPreference);
        Assert.Equal(@"C:\tools\claude.cmd", request.ClaudeCliCommand);
        Assert.Equal(RetargetAgent.Claude, request.Agent);
        Assert.Equal(expectedModel, request.Model);
        Assert.Null(request.PermissionMode);
    }

    [Fact]
    public async Task TryAutoLaunchAsync_WhenSuggestedPromptIsBlank_UsesFallbackPrompt()
    {
        var suggestionService = new StubSuggestionService((_, _) => Task.FromResult(
            new ClaudeRetargetSuggestion(
                "addor-repo",
                @"C:\repos\addor",
                "   ",
                null,
                UsedAi: false,
                FallbackReason: "Offline",
                SuggestedModelLevel: null)));
        var launcher = new RecordingSessionLauncher();
        var service = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            suggestionService,
            launcher,
            directoryExists: _ => true);

        var notification = CreatePrNotification(
            "pr-fallback-prompt",
            NotificationSourceKind.OwnedPullRequestComment,
            NotificationPriority.P3,
            repositoryName: "addor-repo");

        var result = await service.TryAutoLaunchAsync(notification);

        Assert.True(result.Launched);
        var request = Assert.Single(launcher.Requests);
        Assert.Contains("PR Comment #42", request.Prompt, StringComparison.Ordinal);
        Assert.Contains(notification.Title, request.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryAutoLaunchAsync_DirectoryResolution_CoversMetadataUrlLeafAmbiguityPrecedenceAndFallbacks()
    {
        // 1. Exact case-insensitive match via RepositoryName
        var launcher1 = new RecordingSessionLauncher();
        var service1 = CreateService(launcher1, _ => true, usedAi: false, suggestedRepo: null, suggestedPath: null);
        var r1 = await service1.TryAutoLaunchAsync(
            CreatePrNotification("d1", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "  ADDOR-REPO  "));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r1.Status);
        Assert.Equal(@"C:\repos\addor", r1.WorkingDirectory);

        // 2. Extraction from _git/{repo}/pullrequest/... URL (including URL-encoded name) when RepositoryName is empty
        var encodedMapping = new RepositoryMapping { Name = "my repo", LocalPath = @"C:\repos\my-repo", Description = "Encoded" };
        var launcher2 = new RecordingSessionLauncher();
        var service2 = CreateService(launcher2, _ => true, usedAi: false, suggestedRepo: null, suggestedPath: null, mappings: [encodedMapping]);
        var r2 = await service2.TryAutoLaunchAsync(
            CreatePrNotification(
                "d2",
                NotificationSourceKind.PullRequest,
                NotificationPriority.P2,
                repositoryName: string.Empty,
                deepLinkUrl: "https://dev.azure.com/contoso/Core/_git/my%20repo/pullrequest/99?threadId=3"));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r2.Status);
        Assert.Equal(@"C:\repos\my-repo", r2.WorkingDirectory);

        // 3. Unambiguous leaf folder name match when mapping Name differs from PR repo name
        var launcher3 = new RecordingSessionLauncher();
        var service3 = CreateService(launcher3, _ => true, usedAi: false, suggestedRepo: null, suggestedPath: null);
        var r3 = await service3.TryAutoLaunchAsync(
            CreatePrNotification("d3", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "payments-service"));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r3.Status);
        Assert.Equal(@"C:\repos\payments-service", r3.WorkingDirectory);

        // 4. Ambiguous leaf folder name across 2 mappings with no AI match -> SkippedUnmappedRepository
        var ambiguousMappings = new[]
        {
            new RepositoryMapping { Name = "team-a", LocalPath = @"C:\team-a\shared-lib\" },
            new RepositoryMapping { Name = "team-b", LocalPath = @"D:\team-b\shared-lib" }
        };
        var launcher4 = new RecordingSessionLauncher();
        var service4 = CreateService(launcher4, _ => true, usedAi: true, suggestedRepo: null, suggestedPath: null, mappings: ambiguousMappings);
        var r4 = await service4.TryAutoLaunchAsync(
            CreatePrNotification("d4", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "shared-lib"));
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedUnmappedRepository, r4.Status);
        Assert.Empty(launcher4.Requests);

        // 5. PR repo metadata takes precedence over conflicting AI-suggested repository
        var launcher5 = new RecordingSessionLauncher();
        var service5 = CreateService(launcher5, _ => true, usedAi: true, suggestedRepo: "payments-api", suggestedPath: @"C:\repos\payments-service");
        var r5 = await service5.TryAutoLaunchAsync(
            CreatePrNotification("d5", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r5.Status);
        Assert.Equal(@"C:\repos\addor", r5.WorkingDirectory);

        // 6. Fallback to AI-suggested repository by Name and by LocalPath when PR repo does not match directly and UsedAi == true
        var launcher6 = new RecordingSessionLauncher();
        var service6 = CreateService(launcher6, _ => true, usedAi: true, suggestedRepo: "payments-api", suggestedPath: null);
        var r6 = await service6.TryAutoLaunchAsync(
            CreatePrNotification("d6", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "unmapped-name"));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r6.Status);
        Assert.Equal(@"C:\repos\payments-service", r6.WorkingDirectory);

        var launcher7 = new RecordingSessionLauncher();
        var service7 = CreateService(launcher7, _ => true, usedAi: true, suggestedRepo: null, suggestedPath: @"C:\REPOS\ADDOR");
        var r7 = await service7.TryAutoLaunchAsync(
            CreatePrNotification("d7", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "unmapped-name"));
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, r7.Status);
        Assert.Equal(@"C:\repos\addor", r7.WorkingDirectory);

        // 7. Unmapped repo when UsedAi == false and fallback matched project name while RepositoryName names an unmapped repo
        var projectMatchedMapping = new RepositoryMapping { Name = "Core", LocalPath = @"C:\repos\core" };
        var launcher8 = new RecordingSessionLauncher();
        var service8 = CreateService(
            launcher8,
            _ => true,
            usedAi: false,
            suggestedRepo: "Core",
            suggestedPath: @"C:\repos\core",
            mappings: [projectMatchedMapping]);
        var r8 = await service8.TryAutoLaunchAsync(
            CreatePrNotification("d8", NotificationSourceKind.PullRequest, NotificationPriority.P2, project: "Core", repositoryName: "other-unmapped-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedUnmappedRepository, r8.Status);
        Assert.Empty(launcher8.Requests);

        // 8. Missing local directory on disk -> SkippedMissingDirectory and does NOT invoke launcher
        var launcher9 = new RecordingSessionLauncher();
        var service9 = CreateService(launcher9, _ => false, usedAi: true, suggestedRepo: "addor-repo", suggestedPath: @"C:\repos\addor");
        var r9 = await service9.TryAutoLaunchAsync(
            CreatePrNotification("d9", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedMissingDirectory, r9.Status);
        Assert.Equal(@"C:\repos\addor", r9.WorkingDirectory);
        Assert.Empty(launcher9.Requests);
    }

    [Fact]
    public void TryExtractRepositoryNameFromUrl_HandlesDriveRootEdgeCasesAndInvalidUrls()
    {
        Assert.Equal("my repo", ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl("https://dev.azure.com/org/proj/_git/my%20repo/pullrequest/12"));
        Assert.Equal("repo", ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl("https://dev.azure.com/org/proj/_git/repo/"));
        Assert.Null(ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl("https://dev.azure.com/org/proj/_git/"));
        Assert.Null(ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl("https://dev.azure.com/org/proj/_workitems/edit/12"));
        Assert.Null(ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl("not-a-url"));
        Assert.Null(ClaudeAutoLaunchService.TryExtractRepositoryNameFromUrl(null));

        // Drive root mapping should never leaf-match repo name "C:"
        var driveRootMapping = new RepositoryMapping { Name = "root", LocalPath = @"C:\" };
        var suggestion = new ClaudeRetargetSuggestion(null, null, "prompt", null, UsedAi: false, FallbackReason: null);
        var resolved = ClaudeAutoLaunchService.ResolveRepositoryMapping(
            CreatePrNotification("d-drive", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "C:"),
            suggestion,
            [driveRootMapping]);
        Assert.Null(resolved);
    }

    [Fact]
    public async Task TryAutoLaunchAsync_DeduplicatesByCaseAndWhitespace_AndConcurrentCallsLaunchOnce()
    {
        var suggestionCalls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suggestionService = new StubSuggestionService(async (_, ct) =>
        {
            Interlocked.Increment(ref suggestionCalls);
            await gate.Task.WaitAsync(ct);
            return new ClaudeRetargetSuggestion(
                "addor-repo",
                @"C:\repos\addor",
                "Fix PR comment.",
                null,
                UsedAi: true,
                FallbackReason: null,
                SuggestedModelLevel: RetargetModelLevel.Low);
        });
        var launcher = new RecordingSessionLauncher();
        var service = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            suggestionService,
            launcher,
            directoryExists: _ => true);

        var firstNotification = CreatePrNotification("  PR:repo1:10:thread:1:comment:2  ", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo");
        var duplicateNotification = CreatePrNotification("pr:REPO1:10:THREAD:1:COMMENT:2", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo");

        var task1 = service.TryAutoLaunchAsync(firstNotification);
        var task2 = service.TryAutoLaunchAsync(duplicateNotification);

        gate.SetResult();
        var results = await Task.WhenAll(task1, task2);

        Assert.Single(results, r => r.Status == ClaudeAutoLaunchStatus.Launched);
        Assert.Single(results, r => r.Status == ClaudeAutoLaunchStatus.SkippedDuplicate);

        var thirdResult = await service.TryAutoLaunchAsync(duplicateNotification);
        Assert.Equal(ClaudeAutoLaunchStatus.SkippedDuplicate, thirdResult.Status);
        Assert.Equal(1, suggestionCalls);
        Assert.Single(launcher.Requests);
    }

    [Fact]
    public async Task TryAutoLaunchAsync_WhenCancelledDuringSuggestion_AllowsSubsequentAttempt()
    {
        var launcher = new RecordingSessionLauncher();
        var notification = CreatePrNotification("pr-cancel-1", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo");

        using var cts = new CancellationTokenSource();
        var firstAttempt = new StubSuggestionService(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(50, ct);
            return new ClaudeRetargetSuggestion("addor-repo", @"C:\repos\addor", "unused", null, true, null);
        });
        var secondAttempt = new StubSuggestionService((_, _) => Task.FromResult(new ClaudeRetargetSuggestion(
            "addor-repo",
            @"C:\repos\addor",
            "Fix PR comment.",
            null,
            UsedAi: true,
            FallbackReason: null,
            SuggestedModelLevel: RetargetModelLevel.Mid)));

        var cancellableService = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            new SequentialSuggestionService(firstAttempt, secondAttempt),
            launcher,
            directoryExists: _ => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancellableService.TryAutoLaunchAsync(notification, cts.Token));

        Assert.Empty(launcher.Requests);

        var secondResult = await cancellableService.TryAutoLaunchAsync(notification, CancellationToken.None);
        Assert.Equal(ClaudeAutoLaunchStatus.Launched, secondResult.Status);
        Assert.Single(launcher.Requests);
    }

    [Fact]
    public async Task TryAutoLaunchAsync_ErrorHandling_ReturnsExpectedFailureStatusWithoutThrowing()
    {
        // 1. SuggestAsync throws
        var throwingSuggestion = new StubSuggestionService((_, _) => throw new InvalidOperationException("AI exploded"));
        var launcher1 = new RecordingSessionLauncher();
        var service1 = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            throwingSuggestion,
            launcher1,
            directoryExists: _ => true);

        var suggestFail = await service1.TryAutoLaunchAsync(
            CreatePrNotification("err-1", NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.SuggestionFailed, suggestFail.Status);
        Assert.False(suggestFail.Launched);
        Assert.Empty(launcher1.Requests);

        // 2. Launch returns Failure
        var okSuggestion = new StubSuggestionService((_, _) => Task.FromResult(
            new ClaudeRetargetSuggestion("addor-repo", @"C:\repos\addor", "Prompt", null, true, null, RetargetModelLevel.Low)));
        var failingLauncher = new RecordingSessionLauncher(_ => ClaudeLaunchResult.Failure("wt.exe not found"));
        var service2 = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            okSuggestion,
            failingLauncher,
            directoryExists: _ => true);

        var launchFail1 = await service2.TryAutoLaunchAsync(
            CreatePrNotification("err-2", NotificationSourceKind.PullRequest, NotificationPriority.P3, repositoryName: "addor-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.LaunchFailed, launchFail1.Status);
        Assert.False(launchFail1.Launched);
        Assert.Contains("wt.exe not found", launchFail1.Detail, StringComparison.Ordinal);

        // 3. Launch throws
        var throwingLauncher = new RecordingSessionLauncher(_ => throw new SystemException("Process start failed"));
        var service3 = new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig()),
            okSuggestion,
            throwingLauncher,
            directoryExists: _ => true);

        var launchFail2 = await service3.TryAutoLaunchAsync(
            CreatePrNotification("err-3", NotificationSourceKind.OwnedPullRequestComment, NotificationPriority.P2, repositoryName: "addor-repo"));
        Assert.Equal(ClaudeAutoLaunchStatus.LaunchFailed, launchFail2.Status);
        Assert.False(launchFail2.Launched);
        Assert.Contains("Process start failed", launchFail2.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotificationCoordinator_Integration_AutoLaunchesEligibleP2P3PrCommentsOnly()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 5);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(CreateConfig(triageEnabled: true));

        var classifier = new DelegateTriageClassifier((notification, _, _) => notification.Id switch
        {
            var id when id.Contains("comment:1", StringComparison.Ordinal) =>
                Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, ["nit"], NotificationPriority.P2)),
            var id when id.Contains("comment:2", StringComparison.Ordinal) =>
                Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, ["typo"], NotificationPriority.P3)),
            var id when id.Contains("comment:3", StringComparison.Ordinal) =>
                Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.H00man, ["blocker"], NotificationPriority.P1)),
            var id when id.Contains("reviewer", StringComparison.Ordinal) =>
                Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.H00man, ["review"], NotificationPriority.P2)),
            _ =>
                Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, ["bug"], NotificationPriority.P2))
        });

        var suggestionService = new StubSuggestionService((notification, _) => Task.FromResult(
            new ClaudeRetargetSuggestion(
                notification.RepositoryName,
                null,
                $"Suggested prompt for {notification.Id}",
                "Auto-matched",
                UsedAi: true,
                FallbackReason: null,
                SuggestedModelLevel: notification.Priority == NotificationPriority.P3 ? RetargetModelLevel.Low : RetargetModelLevel.Mid)));

        var launcher = new RecordingSessionLauncher(expectedCount: 2);
        var autoLaunchService = new ClaudeAutoLaunchService(
            configService,
            suggestionService,
            launcher,
            directoryExists: _ => true);

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier,
            autoLaunchService: autoLaunchService);

        await coordinator.StartAsync(CancellationToken.None);

        prPoller.RaiseMentions(
            new PullRequestMention
            {
                MentionKey = PullRequestMention.CreateMentionKey("repo1", 101, 1, 1),
                PullRequestId = 101,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "Clean up tray menu",
                ThreadId = 1,
                CommentId = 1,
                AuthorDisplayName = "Alice",
                Snippet = "@me please rename helper",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/101"
            },
            new PullRequestMention
            {
                MentionKey = PullRequestMention.CreateMentionKey("repo1", 102, 1, 3),
                PullRequestId = 102,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "Fix auth race",
                ThreadId = 1,
                CommentId = 3,
                AuthorDisplayName = "Bob",
                Snippet = "@me critical race condition",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/102"
            });

        prPoller.RaiseOwnedComments(new OwnedPullRequestCommentAlert
        {
            AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey("repo2", 201, 2, 2),
            PullRequestId = 201,
            RepositoryId = "repo2",
            RepositoryName = "payments-api",
            ProjectName = "Payments",
            PullRequestTitle = "Update payment retry",
            ThreadId = 2,
            CommentId = 2,
            AuthorDisplayName = "Carol",
            Snippet = "Typo in XML doc comment",
            CommentTimestamp = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Payments/_git/payments-api/pullrequest/201"
        });

        prPoller.RaiseReviewerAlerts(new PullRequestReviewerAlert
        {
            AlertKey = PullRequestReviewerAlert.CreateReviewerAlertKey("repo1", 301, Guid.NewGuid()),
            PullRequestId = 301,
            RepositoryId = "repo1",
            RepositoryName = "addor-repo",
            ProjectName = "Core",
            PullRequestTitle = "Review PR",
            CreatorDisplayName = "Dave",
            PullRequestCreatedAt = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/301"
        });

        wiPoller.RaiseMentions(new WorkItemMention
        {
            MentionKey = WorkItemMention.CreateMentionKey(401, 4),
            WorkItemId = 401,
            WorkItemType = "Bug",
            Title = "Minor UI issue",
            Project = "Core",
            CommentId = 4,
            AuthorDisplayName = "Eve",
            MentionedAt = DateTimeOffset.UtcNow,
            Snippet = "@me adjust padding",
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/401"
        });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);
        await launcher.WaitForExpectedAsync(AsyncWaitTimeout);

        // Give any stray async work a brief moment to verify no extra launches happen.
        await Task.Delay(100);

        Assert.Equal(5, dispatcher.DispatchedMentions.Count);
        Assert.Equal(2, launcher.Requests.Count);

        var prLaunch = Assert.Single(launcher.Requests, r => r.WorkingDirectory == @"C:\repos\addor");
        Assert.Equal(RetargetModelCatalog.ClaudeMidModel, prLaunch.Model);
        Assert.Contains("comment:1", prLaunch.Prompt, StringComparison.Ordinal);

        var ownedLaunch = Assert.Single(launcher.Requests, r => r.WorkingDirectory == @"C:\repos\payments-service");
        Assert.Equal(RetargetModelCatalog.ClaudeLowModel, ownedLaunch.Model);
        Assert.Contains("comment:2", ownedLaunch.Prompt, StringComparison.Ordinal);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NotificationCoordinator_Integration_DuplicateNotificationInServiceDoesNotAutoLaunch()
    {
        var duplicateKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 1);
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        notificationService.AddMentions(
        [
            CreatePrNotification(duplicateKey, NotificationSourceKind.PullRequest, NotificationPriority.P2, repositoryName: "addor-repo")
        ]);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 1);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(CreateConfig(triageEnabled: true));
        var classifier = new DelegateTriageClassifier((_, _, _) =>
            Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, [], NotificationPriority.P2)));
        var autoLaunch = new RecordingAutoLaunchService(expectedCount: 1);

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier,
            autoLaunchService: autoLaunch);

        await coordinator.StartAsync(CancellationToken.None);

        var freshKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 2);
        prPoller.RaiseMentions(
            new PullRequestMention
            {
                MentionKey = duplicateKey,
                PullRequestId = 10,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "Existing PR",
                ThreadId = 1,
                CommentId = 1,
                AuthorDisplayName = "Alice",
                Snippet = "Already seen",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/10"
            },
            new PullRequestMention
            {
                MentionKey = freshKey,
                PullRequestId = 10,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "Existing PR",
                ThreadId = 1,
                CommentId = 2,
                AuthorDisplayName = "Bob",
                Snippet = "Brand new comment",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/10"
            });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);
        await autoLaunch.WaitForExpectedAsync(AsyncWaitTimeout);
        await Task.Delay(50);

        var launched = Assert.Single(autoLaunch.ReceivedNotifications);
        Assert.Equal(freshKey, launched.Id);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NotificationCoordinator_Integration_AutoLaunchExceptionDoesNotBlockDispatchOrSubsequentItems()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 2);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(CreateConfig(triageEnabled: true));
        var classifier = new DelegateTriageClassifier((_, _, _) =>
            Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, [], NotificationPriority.P2)));

        var autoLaunch = new RecordingAutoLaunchService(
            expectedCount: 2,
            handler: (n, _) =>
            {
                if (n.Id.Contains("comment:1", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated auto-launch crash");
                }

                return Task.FromResult(new ClaudeAutoLaunchResult(ClaudeAutoLaunchStatus.Launched));
            });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier,
            autoLaunchService: autoLaunch);

        await coordinator.StartAsync(CancellationToken.None);

        prPoller.RaiseMentions(
            new PullRequestMention
            {
                MentionKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 1),
                PullRequestId = 10,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "PR",
                ThreadId = 1,
                CommentId = 1,
                AuthorDisplayName = "Alice",
                Snippet = "First",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/10"
            },
            new PullRequestMention
            {
                MentionKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 2),
                PullRequestId = 10,
                RepositoryId = "repo1",
                RepositoryName = "addor-repo",
                ProjectName = "Core",
                PullRequestTitle = "PR",
                ThreadId = 1,
                CommentId = 2,
                AuthorDisplayName = "Bob",
                Snippet = "Second",
                CommentTimestamp = DateTimeOffset.UtcNow,
                DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/10"
            });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);
        await autoLaunch.WaitForExpectedAsync(AsyncWaitTimeout);

        Assert.Equal(2, dispatcher.DispatchedMentions.Count);
        Assert.Equal(2, autoLaunch.ReceivedNotifications.Count);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NotificationCoordinator_Integration_StopAsyncCancelsInFlightAutoLaunchCleanly()
    {
        var store = new InMemoryStateStore();
        using var notificationService = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        var dispatcher = new RecordingNotificationDispatcher(expectedCount: 1);
        var tray = new StubTrayController();
        var wiPoller = new StubWorkItemPoller();
        var prPoller = new StubPullRequestPoller();
        var configService = new StubConfigService(CreateConfig(triageEnabled: true));
        var classifier = new DelegateTriageClassifier((_, _, _) =>
            Task.FromResult(new NotificationTriageResult(NotificationTriageCategory.Ai, [], NotificationPriority.P2)));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var autoLaunch = new RecordingAutoLaunchService(
            expectedCount: 1,
            handler: async (_, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return new ClaudeAutoLaunchResult(ClaudeAutoLaunchStatus.Launched);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            });

        using var coordinator = new NotificationCoordinator(
            notificationService,
            dispatcher,
            tray,
            wiPoller,
            prPoller,
            NullLogger<NotificationCoordinator>.Instance,
            configService,
            classifier,
            autoLaunchService: autoLaunch);

        await coordinator.StartAsync(CancellationToken.None);

        prPoller.RaiseMentions(new PullRequestMention
        {
            MentionKey = PullRequestMention.CreateMentionKey("repo1", 10, 1, 1),
            PullRequestId = 10,
            RepositoryId = "repo1",
            RepositoryName = "addor-repo",
            ProjectName = "Core",
            PullRequestTitle = "PR",
            ThreadId = 1,
            CommentId = 1,
            AuthorDisplayName = "Alice",
            Snippet = "Cancel test",
            CommentTimestamp = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/10"
        });

        await dispatcher.WaitForExpectedAsync(AsyncWaitTimeout);
        await started.Task.WaitAsync(AsyncWaitTimeout);

        await coordinator.StopAsync(CancellationToken.None);
        await cancelled.Task.WaitAsync(AsyncWaitTimeout);
    }

    [Fact]
    public void AddAddorCore_RegistersAutoLaunchServicesAndWiresNotificationCoordinator()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"addor-di-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAddorCore(
                logDirectory: Path.Combine(tempRoot, "logs"),
                configFilePath: Path.Combine(tempRoot, "config.json"),
                seenMentionsFilePath: Path.Combine(tempRoot, "seen.json"),
                notificationStateFilePath: Path.Combine(tempRoot, "notifications.json"),
                workItemAssignmentsFilePath: Path.Combine(tempRoot, "assignments.json"),
                workspaceWindowStateFilePath: Path.Combine(tempRoot, "workspace.json"));

            services.AddSingleton<ITrayController, StubTrayController>();
            services.AddSingleton<IAlertBannerManager, StubAlertBannerManager>();
            services.AddSingleton<IAlertSoundPlayer, StubAlertSoundPlayer>();
            services.AddSingleton<INativeToastAdapter, StubNativeToastAdapter>();
            services.AddSingleton<IRegistryRunKeyStore, StubRegistryRunKeyStore>();
            services.AddSingleton<ISystemPowerAndNetworkEvents, StubSystemPowerAndNetworkEvents>();
            services.AddSingleton<ISystemThemeProvider, StubSystemThemeProvider>();
            services.AddSingleton<IWpfThemeApplicator, StubWpfThemeApplicator>();

            using var provider = services.BuildServiceProvider();

            var policy = provider.GetRequiredService<IClaudeAutoLaunchEligibilityPolicy>();
            var autoLaunchService = provider.GetRequiredService<IClaudeAutoLaunchService>();
            var coordinator = provider.GetRequiredService<NotificationCoordinator>();

            Assert.IsType<ClaudeAutoLaunchEligibilityPolicy>(policy);
            Assert.IsType<ClaudeAutoLaunchService>(autoLaunchService);
            Assert.NotNull(coordinator);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void RepositoryName_FlowsThroughNotificationModelsStatePromptAndFallback()
    {
        var prNotification = MentionNotification.FromPullRequestMention(new PullRequestMention
        {
            MentionKey = PullRequestMention.CreateMentionKey("r1", 12, 1, 5),
            PullRequestId = 12,
            RepositoryId = "r1",
            RepositoryName = "payments-api",
            ProjectName = "Core",
            PullRequestTitle = "Fix retry",
            ThreadId = 1,
            CommentId = 5,
            AuthorDisplayName = "Alice",
            Snippet = "Nit",
            CommentTimestamp = DateTimeOffset.UtcNow,
            DeepLinkUrl = "https://dev.azure.com/org/Core/_git/payments-api/pullrequest/12"
        });
        Assert.Equal("payments-api", prNotification.RepositoryName);

        var ownedNotification = MentionNotification.FromOwnedPullRequestCommentAlert(new OwnedPullRequestCommentAlert
        {
            AlertKey = OwnedPullRequestCommentAlert.CreateAlertKey("r1", 12, 1, 6),
            PullRequestId = 12,
            RepositoryId = "r1",
            RepositoryName = "payments-api",
            ProjectName = "Core",
            PullRequestTitle = "Fix retry",
            ThreadId = 1,
            CommentId = 6,
            AuthorDisplayName = "Bob",
            Snippet = "Typo",
            CommentTimestamp = DateTimeOffset.UtcNow
        });
        Assert.Equal("payments-api", ownedNotification.RepositoryName);

        var reviewerNotification = MentionNotification.FromPullRequestReviewerAlert(new PullRequestReviewerAlert
        {
            AlertKey = PullRequestReviewerAlert.CreateReviewerAlertKey("r1", 12, Guid.NewGuid()),
            PullRequestId = 12,
            RepositoryId = "r1",
            RepositoryName = "payments-api",
            ProjectName = "Core",
            PullRequestTitle = "Fix retry",
            CreatorDisplayName = "Carol",
            PullRequestCreatedAt = DateTimeOffset.UtcNow
        });
        Assert.Equal("payments-api", reviewerNotification.RepositoryName);

        var store = new InMemoryStateStore();
        using var service = new NotificationService(
            store,
            new StubBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);

        var vm = Assert.Single(service.AddMentions([prNotification]));
        Assert.Equal("payments-api", vm.RepositoryName);
        Assert.Equal("payments-api", vm.ToNotification().RepositoryName);
        Assert.Equal("payments-api", vm.ToStateEntry().RepositoryName);
        Assert.Equal("payments-api", Assert.Single(store.Load()).RepositoryName);

        // Legacy v1 state entry with null/missing RepositoryName remains safe
        var legacyVm = MentionNotificationViewModel.FromStateEntry(new NotificationStateEntry
        {
            Id = "legacy-1",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 1,
            SourceLabel = "Bug",
            Title = "Legacy",
            MentionedAtUtc = DateTimeOffset.UtcNow,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            RepositoryName = null!
        });
        Assert.Equal(string.Empty, legacyVm.RepositoryName);

        var singlePrompt = OpenAiCompatibleClaudeRetargetSuggestionService.BuildUserPrompt(prNotification, DefaultMappings);
        Assert.Contains("Project: Core\r\nRepository: payments-api", singlePrompt.Replace("\r\n", "\r\n", StringComparison.Ordinal), StringComparison.Ordinal);

        var batchPrompt = OpenAiCompatibleClaudeRetargetSuggestionService.BuildBatchUserPrompt([prNotification, ownedNotification], DefaultMappings);
        Assert.Contains("Repository: payments-api", batchPrompt, StringComparison.Ordinal);

        var fallback = ClaudeRetargetFallbackBuilder.BuildFallback(prNotification, DefaultMappings, "AI disabled");
        Assert.Equal("payments-api", fallback.SuggestedRepositoryName);
        Assert.Equal(@"C:\repos\payments-service", fallback.SuggestedLocalPath);
    }

    private static ClaudeAutoLaunchService CreateService(
        RecordingSessionLauncher launcher,
        Func<string, bool> directoryExists,
        bool usedAi,
        string? suggestedRepo,
        string? suggestedPath,
        IReadOnlyList<RepositoryMapping>? mappings = null)
    {
        var suggestionService = new StubSuggestionService((_, _) => Task.FromResult(
            new ClaudeRetargetSuggestion(
                suggestedRepo,
                suggestedPath,
                "Suggested starter prompt",
                null,
                UsedAi: usedAi,
                FallbackReason: usedAi ? null : "Fallback",
                SuggestedModelLevel: null)));

        return new ClaudeAutoLaunchService(
            new StubConfigService(CreateConfig(mappings: mappings)),
            suggestionService,
            launcher,
            directoryExists: directoryExists);
    }

    private static AppConfig CreateConfig(
        bool triageEnabled = true,
        ClaudeTerminalPreference terminalPreference = ClaudeTerminalPreference.Auto,
        string claudeCliCommand = "claude",
        IReadOnlyList<RepositoryMapping>? mappings = null,
        AutoRetargetSettings? autoRetarget = null) => new()
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = triageEnabled,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen3:8b",
            TriageTimeoutSeconds = 8,
            ClaudeTerminalPreference = terminalPreference,
            ClaudeCliCommand = claudeCliCommand,
            AutoRetarget = autoRetarget ?? new AutoRetargetSettings
            {
                Enabled = true,
                DefaultModel = string.Empty
            },
            RepositoryMappings = mappings ?? DefaultMappings
        };

    private static MentionNotification CreatePrNotification(
        string id,
        NotificationSourceKind sourceKind,
        NotificationPriority priority,
        string project = "Core",
        string repositoryName = "addor-repo",
        string deepLinkUrl = "https://dev.azure.com/contoso/Core/_git/addor-repo/pullrequest/42") => new()
        {
            Id = id,
            SourceKind = sourceKind,
            Priority = priority,
            ItemId = 42,
            SourceLabel = sourceKind == NotificationSourceKind.OwnedPullRequestComment ? "PR Comment" : "Pull Request",
            Title = "Fix minor naming issue",
            Project = project,
            RepositoryName = repositoryName,
            AuthorDisplayName = "Alice",
            Snippet = "Nit: rename helper method",
            FullMessage = "Nit: rename helper method for clarity.",
            DeepLinkUrl = deepLinkUrl,
            MentionedAtUtc = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero)
        };

    private sealed class DelegateEligibilityPolicy(Func<MentionNotification, bool> predicate) : IClaudeAutoLaunchEligibilityPolicy
    {
        public bool IsEligible(MentionNotification notification) => predicate(notification);
    }

    private sealed class StubSuggestionService(
        Func<MentionNotification, CancellationToken, Task<ClaudeRetargetSuggestion>> handler)
        : IClaudeRetargetSuggestionService
    {
        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default) =>
            handler(notification, cancellationToken);
    }

    private sealed class SequentialSuggestionService(params IClaudeRetargetSuggestionService[] services)
        : IClaudeRetargetSuggestionService
    {
        private int _index;

        public Task<ClaudeRetargetSuggestion> SuggestAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default)
        {
            var idx = Math.Min(Interlocked.Increment(ref _index) - 1, services.Length - 1);
            return services[idx].SuggestAsync(notification, cancellationToken);
        }
    }

    private sealed class RecordingSessionLauncher(
        Func<ClaudeLaunchRequest, ClaudeLaunchResult>? resultFactory = null,
        int expectedCount = 0) : IClaudeSessionLauncher
    {
        private readonly TaskCompletionSource _expectedReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();

        public List<ClaudeLaunchRequest> Requests { get; } = [];

        public ClaudeLaunchResult Launch(ClaudeLaunchRequest request)
        {
            lock (_gate)
            {
                Requests.Add(request);
                if (expectedCount > 0 && Requests.Count >= expectedCount)
                {
                    _expectedReached.TrySetResult();
                }
            }

            return resultFactory is not null
                ? resultFactory(request)
                : ClaudeLaunchResult.Success("wt.exe");
        }

        public Task WaitForExpectedAsync(TimeSpan timeout) => _expectedReached.Task.WaitAsync(timeout);
    }

    private sealed class RecordingAutoLaunchService(
        int expectedCount,
        Func<MentionNotification, CancellationToken, Task<ClaudeAutoLaunchResult>>? handler = null) : IClaudeAutoLaunchService
    {
        private readonly TaskCompletionSource _expectedReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<MentionNotification> ReceivedNotifications { get; } = new();

        public async Task<ClaudeAutoLaunchResult> TryAutoLaunchAsync(
            MentionNotification notification,
            CancellationToken cancellationToken = default)
        {
            ReceivedNotifications.Enqueue(notification);
            if (ReceivedNotifications.Count >= expectedCount)
            {
                _expectedReached.TrySetResult();
            }

            if (handler is not null)
            {
                return await handler(notification, cancellationToken).ConfigureAwait(false);
            }

            return new ClaudeAutoLaunchResult(ClaudeAutoLaunchStatus.Launched);
        }

        public Task WaitForExpectedAsync(TimeSpan timeout) => _expectedReached.Task.WaitAsync(timeout);
    }

    private sealed class DelegateTriageClassifier(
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

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current => current;
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged { add { } remove { } }
        public AppConfig Load() => current;
        public AppConfig Save(AppConfig config) => config;
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class InMemoryStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];
        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();
        public void Save(IReadOnlyList<NotificationStateEntry> entries) => _entries = entries.ToList();
    }

    private sealed class StubBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class RecordingNotificationDispatcher(int expectedCount) : INotificationDispatcher
    {
        private readonly TaskCompletionSource _expectedReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();

        public List<MentionNotificationViewModel> DispatchedMentions { get; } = [];

        public void Dispatch(IReadOnlyList<MentionNotificationViewModel> mentions)
        {
            lock (_gate)
            {
                DispatchedMentions.AddRange(mentions);
                if (DispatchedMentions.Count >= expectedCount)
                {
                    _expectedReached.TrySetResult();
                }
            }
        }

        public Task WaitForExpectedAsync(TimeSpan timeout) => _expectedReached.Task.WaitAsync(timeout);
    }

    private sealed class StubTrayController : ITrayController
    {
        public TrayStatus CurrentStatus => TrayStatus.Healthy;
        public DateTimeOffset? SnoozeUntil => null;
        public string TooltipText => string.Empty;
        public bool IsInitialized => true;
        public int UnreadCount { get; private set; }
        public event EventHandler<TrayActionEventArgs>? ActionRequested { add { } remove { } }
        public event EventHandler? CheckNowRequested { add { } remove { } }
        public event EventHandler? RecentMentionsRequested { add { } remove { } }
        public event EventHandler? SettingsRequested { add { } remove { } }
        public event EventHandler? RunAzLoginRequested { add { } remove { } }
        public event EventHandler? OpenLogsRequested { add { } remove { } }
        public event EventHandler? ExitRequested { add { } remove { } }
        public event EventHandler<TrayStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public event EventHandler<SnoozeChangedEventArgs>? SnoozeChanged { add { } remove { } }
        public void Initialize() { }
        public void SetStatus(TrayStatus status, string? detail = null) { }
        public void SetUnreadCount(int unreadCount) => UnreadCount = unreadCount;
        public void Snooze(SnoozePreset preset) { }
        public void SnoozeUntilTime(DateTimeOffset until) { }
        public void ResumeFromSnooze() { }
        public void ShowWarningAlert(string title, string message, TrayAction? clickAction = null) { }
        public void SetAzLoginActionState(bool enabled, string? label = null) { }
        public void Dispose() { }
    }

    private sealed class StubWorkItemPoller : IWorkItemMentionPoller
    {
        public bool IsRunning => false;
        public bool IsPolling => false;
        public event EventHandler<WorkItemMentionsDetectedEventArgs>? MentionsDetected;
        public event EventHandler<WorkItemAssignmentAlertsDetectedEventArgs>? AssignmentAlertsDetected { add { } remove { } }
        public event EventHandler<WorkItemPollCompletedEventArgs>? PollCompleted { add { } remove { } }
        public Task<WorkItemPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkItemPollResult
            {
                Outcome = WorkItemPollOutcome.Succeeded,
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow
            });
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RaiseMentions(params WorkItemMention[] mentions) =>
            MentionsDetected?.Invoke(this, new WorkItemMentionsDetectedEventArgs(mentions, DateTimeOffset.UtcNow));
    }

    private sealed class StubPullRequestPoller : IPullRequestPollingService
    {
        public bool IsRunning => false;
        public bool IsPolling => false;
        public event EventHandler<PullRequestMentionsDetectedEventArgs>? MentionsDetected;
        public event EventHandler<PullRequestReviewerAlertsDetectedEventArgs>? ReviewerAlertsDetected;
        public event EventHandler<PullRequestOwnedCommentAlertsDetectedEventArgs>? OwnedPrCommentAlertsDetected;
        public event EventHandler<PullRequestPollCompletedEventArgs>? PollCompleted { add { } remove { } }
        public Task<PullRequestPollResult> PollOnceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PullRequestPollResult
            {
                Outcome = PullRequestPollOutcome.Succeeded,
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow
            });
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RaiseMentions(params PullRequestMention[] mentions) =>
            MentionsDetected?.Invoke(this, new PullRequestMentionsDetectedEventArgs(mentions, DateTimeOffset.UtcNow));
        public void RaiseReviewerAlerts(params PullRequestReviewerAlert[] alerts) =>
            ReviewerAlertsDetected?.Invoke(this, new PullRequestReviewerAlertsDetectedEventArgs(alerts, DateTimeOffset.UtcNow));
        public void RaiseOwnedComments(params OwnedPullRequestCommentAlert[] alerts) =>
            OwnedPrCommentAlertsDetected?.Invoke(this, new PullRequestOwnedCommentAlertsDetectedEventArgs(alerts, DateTimeOffset.UtcNow));
    }

    private sealed class StubAlertBannerManager : IAlertBannerManager
    {
        public int VisibleCount => 0;
        public int QueuedCount => 0;
        public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions) { }
        public void DismissBanner(string mentionId) { }
        public void DismissAll() { }
        public void Dispose() { }
    }

    private sealed class StubAlertSoundPlayer : IAlertSoundPlayer
    {
        public bool TryPlayAlertSound() => false;
    }

    private sealed class StubNativeToastAdapter : INativeToastAdapter
    {
        public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions) { }
        public bool HandleActivation(string? arguments) => false;
        public void Dispose() { }
    }

    private sealed class StubRegistryRunKeyStore : IRegistryRunKeyStore
    {
        public string? GetValue(string valueName) => null;
        public void SetValue(string valueName, string value) { }
        public void DeleteValue(string valueName) { }
    }

    private sealed class StubSystemPowerAndNetworkEvents : ISystemPowerAndNetworkEvents
    {
        public event EventHandler<SystemPowerModeEventArgs>? PowerModeChanged { add { } remove { } }
        public event EventHandler<NetworkAvailabilityEventArgs>? NetworkAvailabilityChanged { add { } remove { } }
        public bool IsNetworkAvailable => true;
        public void Dispose() { }
    }

    private sealed class StubSystemThemeProvider : ISystemThemeProvider
    {
        public EffectiveTheme GetSystemTheme() => EffectiveTheme.Dark;
        public event EventHandler? SystemThemeChanged { add { } remove { } }
    }

    private sealed class StubWpfThemeApplicator : IWpfThemeApplicator
    {
        public void Initialize() { }
        public void ApplyTheme(EffectiveTheme theme) { }
        public void Dispose() { }
    }
}
