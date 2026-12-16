using System.Windows;
using Addor.ClaudeCode;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Themes;
using Xunit;

namespace Addor.Tests.ClaudeCode;

public sealed class ClaudeRetargetDialogWindowTests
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
        Snippet = "Add cancellation support.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_git/addor/pullrequest/99?comment=2",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 12, 5, 0, TimeSpan.Zero)
    };

    [Fact]
    public void Window_BindsDialogTitleAndBatchBadge_InSingleAndBatchModes()
    {
        RunOnStaThread(() =>
        {
            var configService = new StubConfigService(new AppConfig
            {
                RepositoryMappings =
                [
                    new RepositoryMapping { Name = "Addor", LocalPath = @"C:\repos\addor", Description = "Tray app" }
                ]
            });
            var suggestionService = new StubSuggestionService(new ClaudeRetargetSuggestion(
                "Addor",
                @"C:\repos\addor",
                "Consolidated prompt.",
                "Matched Addor.",
                true,
                null,
                RetargetModelLevel.Mid));
            var launcher = new StubSessionLauncher(ClaudeLaunchResult.Success("wt.exe"));

            var singleVm = new ClaudeRetargetDialogViewModel(FirstNotification, configService, suggestionService, launcher);
            var singleWindow = CreateOffscreenWindow(singleVm);
            try
            {
                singleWindow.Show();
                Assert.Equal("Re-target Notification to Coding Agent", singleWindow.Title);
                Assert.Equal(Visibility.Collapsed, singleWindow.BatchBadge.Visibility);
            }
            finally
            {
                singleWindow.Close();
            }

            IReadOnlyList<MentionNotification> batch = [FirstNotification, SecondNotification];
            var batchVm = new ClaudeRetargetDialogViewModel(batch, configService, suggestionService, launcher);
            var batchWindow = CreateOffscreenWindow(batchVm);
            try
            {
                batchWindow.Show();
                Assert.Equal("Re-target 2 Notifications to Coding Agent", batchWindow.Title);
                Assert.Equal(Visibility.Visible, batchWindow.BatchBadge.Visibility);
                Assert.Equal("2 comments", batchWindow.BatchBadgeTextBlock.Text);
            }
            finally
            {
                batchWindow.Close();
            }
        });
    }

    private static ClaudeRetargetDialogWindow CreateOffscreenWindow(ClaudeRetargetDialogViewModel vm)
    {
        var window = new ClaudeRetargetDialogWindow(vm)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000
        };
        WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Dark);
        return window;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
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

    private sealed class StubSessionLauncher(ClaudeLaunchResult result) : IClaudeSessionLauncher
    {
        public ClaudeLaunchResult Launch(ClaudeLaunchRequest request) => result;
    }
}
