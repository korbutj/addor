using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Addor.Core.ClaudeCode;
using Addor.Core.Notifications;
using Addor.Core.Tray;
using Addor.Notifications;
using Addor.Themes;
using Addor.Core.Themes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class NotificationWorkspaceWindowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-ws-ui-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void Window_BindsMasterDetailControls_AppliesThemeResources_AndHandlesActions()
    {
        RunOnStaThread(() =>
        {
            using var service = CreateService(out var browserLauncher);
            service.AddMentions([
                CreateNotification("wi:1", 1, "First item", "## Markdown heading\n\nBody text", minutesAgo: 2),
                CreateNotification("pr:2", 2, "Second item", "PR comment", minutesAgo: 1)
            ]);

            var retargetService = new FakeRetargetDialogService();
            var themeService = new FakeThemeService(EffectiveTheme.Dark);
            using var vm = new NotificationWorkspaceViewModel(service);
            var window = new NotificationWorkspaceWindow(vm, retargetService, themeService)
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000
            };
            WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Dark);

            try
            {
                window.Show();
                window.SetListPaneWidth(410);
                Assert.Equal(410, window.CurrentListPaneWidth);

                Assert.Equal(2, window.MasterListBox.Items.Count);
                Assert.Equal(Visibility.Visible, window.RetargetToClaudeButton.Visibility);
                Assert.Equal(ResizeMode.CanResize, window.ResizeMode);

                // Select first item via ViewModel (no auto-mark read)
                vm.SelectNext();
                Assert.Equal("pr:2", vm.SelectedMention?.Id);
                Assert.True(vm.SelectedMention!.IsUnread);

                // Navigate Down -> wi:1
                vm.SelectNext();
                Assert.Equal("wi:1", vm.SelectedMention?.Id);
                Assert.Contains("Markdown heading", vm.SelectedDisplayBody);

                // Open via command
                window.OpenInBrowserButton.Command!.Execute(null);
                Assert.Single(browserLauncher.OpenedUrls);
                Assert.True(vm.SelectedMention!.IsRead);

                // Toggle read via command
                window.ToggleReadButton.Command!.Execute(null);
                Assert.True(vm.SelectedMention!.IsUnread);

                // Archive via command
                window.ToggleArchiveButton.Command!.Execute(null);
                Assert.Equal(1, vm.ArchivedCount);
                Assert.Equal("pr:2", vm.SelectedMention?.Id);

                // Retarget to Claude button
                window.RetargetToClaudeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Single(retargetService.ShownNotifications);
                Assert.Equal("pr:2", retargetService.ShownNotifications[0].Id);

                // Switch to Light theme cleanly
                themeService.RaiseThemeChanged(EffectiveTheme.Light);
                new WpfThemeApplicator(
                    themeService,
                    new SynchronousUiThreadDispatcher(),
                    resourceDictionaryProvider: () => window.Resources).ApplyTheme(EffectiveTheme.Light);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Window_KeyboardShortcuts_NavigateOpenToggleReadArchiveAndSearch()
    {
        RunOnStaThread(() =>
        {
            using var service = CreateService(out var browserLauncher);
            service.AddMentions([
                CreateNotification("wi:1", 1, "Alpha", "Body 1", minutesAgo: 2),
                CreateNotification("wi:2", 2, "Beta", "Body 2", minutesAgo: 1)
            ]);

            using var vm = new NotificationWorkspaceViewModel(service);
            var window = new NotificationWorkspaceWindow(vm);
            WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Dark);

            try
            {
                // Down -> wi:2
                RaiseKeyDown(window, Key.Down);
                Assert.Equal("wi:2", vm.SelectedMention?.Id);

                // Down -> wi:1
                RaiseKeyDown(window, Key.Down);
                Assert.Equal("wi:1", vm.SelectedMention?.Id);

                // Up -> wi:2
                RaiseKeyDown(window, Key.Up);
                Assert.Equal("wi:2", vm.SelectedMention?.Id);

                // R -> ToggleRead (marks read)
                RaiseKeyDown(window, Key.R);
                Assert.True(vm.SelectedMention!.IsRead);

                // Enter -> Open
                RaiseKeyDown(window, Key.Enter);
                Assert.Single(browserLauncher.OpenedUrls);

                // A -> Archive
                RaiseKeyDown(window, Key.A);
                Assert.Equal(1, vm.ArchivedCount);
                Assert.Equal("wi:1", vm.SelectedMention?.Id);

                // Esc -> clears search query
                vm.SearchQuery = "Alpha";
                RaiseKeyDown(window, Key.Escape);
                Assert.Equal(string.Empty, vm.SearchQuery);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Window_GroupedNotifications_ShowGroupList_DrillDownAndBackPreserveCheckboxes()
    {
        RunOnStaThread(() =>
        {
            using var service = CreateService(out _);
            service.AddMentions([
                new MentionNotification
                {
                    Id = "pr:77:c1",
                    SourceKind = NotificationSourceKind.PullRequest,
                    ItemId = 77,
                    SourceLabel = "PR",
                    Title = "Grouped PR",
                    Project = "Contoso",
                    AuthorDisplayName = "Alice",
                    Snippet = "First comment",
                    FullMessage = "First comment body",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_git/repo/pullrequest/77",
                    MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                    Priority = NotificationPriority.P1
                },
                new MentionNotification
                {
                    Id = "pr:77:c2",
                    SourceKind = NotificationSourceKind.OwnedPullRequestComment,
                    ItemId = 77,
                    SourceLabel = "PR Comment",
                    Title = "Grouped PR",
                    Project = "Contoso",
                    AuthorDisplayName = "Bob",
                    Snippet = "Second minor comment",
                    FullMessage = "Second comment body",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_git/repo/pullrequest/77",
                    MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                    Priority = NotificationPriority.P2
                },
                CreateNotification("wi:88", 88, "Single WI", "Single body", minutesAgo: 2)
            ]);

            using var vm = new NotificationWorkspaceViewModel(service);
            var window = new NotificationWorkspaceWindow(vm)
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000
            };
            WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Dark);

            try
            {
                window.Show();
                window.UpdateLayout();
                // 2 grouped cards in master list (PR #77 with 2 comments + WI #88 with 1 item)
                Assert.Equal(2, window.MasterListBox.Items.Count);

                // Select PR #77 group -> opens in Group List mode
                RaiseKeyDown(window, Key.Down);
                window.UpdateLayout();

                Assert.Equal("pr:77:c2", vm.SelectedMention?.Id);
                Assert.Equal(Visibility.Visible, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.CommentPreviewPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.BackToCommentsBar.Visibility);
                Assert.Equal(Visibility.Visible, window.MarkGroupReadButton.Visibility);
                Assert.Equal(Visibility.Visible, window.ToggleArchiveGroupButton.Visibility);
                Assert.Equal("2 comments", window.GroupCommentsHeaderText.Text);
                Assert.Equal(2, window.GroupCommentsItemsControl.Items.Count);
                // Default selection checks only P2/P3 minor unread item (pr:77:c2)
                Assert.Equal("1 selected", window.SelectedCommentsCountText.Text);

                // Clicking the CheckBox inside a row toggles selection without drilling into preview
                var firstRowContainer = (FrameworkElement)window.GroupCommentsItemsControl.ItemContainerGenerator.ContainerFromIndex(0);
                var firstRowCheckBox = FindVisualChild<System.Windows.Controls.CheckBox>(firstRowContainer);
                Assert.NotNull(firstRowCheckBox);
                var firstRowCard = FindVisualChild<Border>(firstRowContainer);
                Assert.NotNull(firstRowCard);

                RaiseMouseLeftButtonUp(firstRowCard!, firstRowCheckBox!);
                Assert.Equal(Visibility.Visible, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.CommentPreviewPanel.Visibility);

                // Clicking the row card outside the CheckBox opens Comment Preview for that row (pr:77:c2)
                RaiseMouseLeftButtonUp(firstRowCard!, firstRowCard!);
                window.UpdateLayout();
                Assert.Equal("pr:77:c2", vm.SelectedMention?.Id);
                Assert.Equal(Visibility.Collapsed, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.CommentPreviewPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.BackToCommentsBar.Visibility);
                Assert.Equal("← Back to comments (2)", window.BackToCommentsButton.Content);

                // Back button returns to Group List while preserving checkbox state
                vm.SelectedGroup!.CommentItems[1].IsSelected = true;
                window.BackToCommentsButton.Command!.Execute(null);
                window.UpdateLayout();
                Assert.Equal(Visibility.Visible, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.CommentPreviewPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.BackToCommentsBar.Visibility);
                Assert.Equal("2 selected", window.SelectedCommentsCountText.Text);

                // Drill into second comment via VM and return via Backspace key
                vm.OpenCommentPreview(vm.SelectedGroup.Mentions[1]);
                window.UpdateLayout();
                Assert.Equal("pr:77:c1", vm.SelectedMention?.Id);
                Assert.Equal(Visibility.Visible, window.CommentPreviewPanel.Visibility);

                RaiseKeyDown(window, Key.Back);
                window.UpdateLayout();
                Assert.Equal(Visibility.Visible, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.CommentPreviewPanel.Visibility);
                Assert.Equal("2 selected", window.SelectedCommentsCountText.Text);

                // Mark Group Read button
                window.MarkGroupReadButton.Command!.Execute(null);
                Assert.Equal(1, vm.UnreadCount); // only WI #88 remains unread

                // Down -> Single WI #88 opens directly in Comment Preview with no back bar or group buttons
                RaiseKeyDown(window, Key.Down);
                window.UpdateLayout();
                Assert.Equal("wi:88", vm.SelectedMention?.Id);
                Assert.Equal(Visibility.Collapsed, window.GroupListPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.CommentPreviewPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.BackToCommentsBar.Visibility);
                Assert.Equal(Visibility.Collapsed, window.MarkGroupReadButton.Visibility);
                Assert.Equal(Visibility.Collapsed, window.ToggleArchiveGroupButton.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Window_QuickSelectButtonsAndBatchRetarget_UpdateUiAndPassExpectedNotifications()
    {
        RunOnStaThread(() =>
        {
            using var service = CreateService(out _);
            service.AddMentions([
                new MentionNotification
                {
                    Id = "pr:99:p0",
                    SourceKind = NotificationSourceKind.PullRequest,
                    ItemId = 99,
                    SourceLabel = "PR",
                    Title = "Batch Retarget PR",
                    Project = "Contoso",
                    AuthorDisplayName = "Alice",
                    Snippet = "Critical bug",
                    FullMessage = "Fix null dereference",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_git/repo/pullrequest/99",
                    MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
                    Priority = NotificationPriority.P0
                },
                new MentionNotification
                {
                    Id = "pr:99:p2",
                    SourceKind = NotificationSourceKind.OwnedPullRequestComment,
                    ItemId = 99,
                    SourceLabel = "PR Comment",
                    Title = "Batch Retarget PR",
                    Project = "Contoso",
                    AuthorDisplayName = "Bob",
                    Snippet = "Rename var",
                    FullMessage = "Rename x to count",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_git/repo/pullrequest/99",
                    MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                    Priority = NotificationPriority.P2
                },
                new MentionNotification
                {
                    Id = "pr:99:p3",
                    SourceKind = NotificationSourceKind.OwnedPullRequestComment,
                    ItemId = 99,
                    SourceLabel = "PR Comment",
                    Title = "Batch Retarget PR",
                    Project = "Contoso",
                    AuthorDisplayName = "Carol",
                    Snippet = "Typo in comment",
                    FullMessage = "Fix typo",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Contoso/_git/repo/pullrequest/99",
                    MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                    Priority = NotificationPriority.P3
                }
            ]);

            var retargetService = new FakeRetargetDialogService();
            using var vm = new NotificationWorkspaceViewModel(service);
            var window = new NotificationWorkspaceWindow(vm, retargetService)
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000
            };
            WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Light);

            try
            {
                window.Show();
                RaiseKeyDown(window, Key.Down);
                window.UpdateLayout();

                // Default selection: 2 minor comments (P3 and P2)
                Assert.Equal("2 selected", window.SelectedCommentsCountText.Text);
                Assert.True(window.RetargetToClaudeButton.IsEnabled);
                Assert.Equal("Re-target Selected (2) to Claude", window.RetargetToClaudeButton.Content);

                // Clear -> 0 selected, button disabled in Group List mode
                window.ClearSelectionButton.Command!.Execute(null);
                Assert.Equal("0 selected", window.SelectedCommentsCountText.Text);
                Assert.False(window.RetargetToClaudeButton.IsEnabled);
                Assert.Equal("Re-target to Claude", window.RetargetToClaudeButton.Content);

                // All -> 3 selected
                window.SelectAllCommentsButton.Command!.Execute(null);
                Assert.Equal("3 selected", window.SelectedCommentsCountText.Text);
                Assert.True(window.RetargetToClaudeButton.IsEnabled);
                Assert.Equal("Re-target Selected (3) to Claude", window.RetargetToClaudeButton.Content);

                // Minor (P2+) -> 2 selected (P3, P2)
                window.SelectMinorCommentsButton.Command!.Execute(null);
                Assert.Equal("2 selected", window.SelectedCommentsCountText.Text);
                Assert.Equal("Re-target Selected (2) to Claude", window.RetargetToClaudeButton.Content);

                // Click Re-target button -> passes batch of 2 checked comments
                window.RetargetToClaudeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Single(retargetService.ShownBatches);
                Assert.Equal(["pr:99:p3", "pr:99:p2"], retargetService.ShownBatches[0].Select(n => n.Id).ToArray());

                // Clear checkboxes, open P0 comment preview -> Re-target uses active comment
                window.ClearSelectionButton.Command!.Execute(null);
                var p0Mention = vm.SelectedGroup!.Mentions.Single(m => m.Id == "pr:99:p0");
                vm.OpenCommentPreview(p0Mention);
                window.UpdateLayout();

                Assert.True(window.RetargetToClaudeButton.IsEnabled);
                Assert.Equal("Re-target to Claude", window.RetargetToClaudeButton.Content);
                window.RetargetToClaudeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(2, retargetService.ShownBatches.Count);
                Assert.Equal(["pr:99:p0"], retargetService.ShownBatches[1].Select(n => n.Id).ToArray());
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void RaiseMouseLeftButtonUp(UIElement target, object source)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            Source = source
        };
        target.RaiseEvent(args);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                return typed;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static void RaiseKeyDown(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target) ?? new DummyPresentationSource();
        var args = new System.Windows.Input.KeyEventArgs(
            Keyboard.PrimaryDevice,
            source,
            0,
            key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(args);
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

    private NotificationService CreateService(out FakeBrowserLauncher browserLauncher)
    {
        browserLauncher = new FakeBrowserLauncher();
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        return new NotificationService(
            store,
            browserLauncher,
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);
    }

    private static MentionNotification CreateNotification(
        string id,
        int itemId,
        string title,
        string fullMessage,
        int minutesAgo) => new()
        {
            Id = id,
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = itemId,
            SourceLabel = "Bug",
            Title = title,
            Project = "Contoso",
            AuthorDisplayName = "Ada Lovelace",
            Snippet = "Snippet",
            FullMessage = fullMessage,
            DeepLinkUrl = $"https://dev.azure.com/contoso/Contoso/_workitems/edit/{itemId}",
            MentionedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)
        };

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeBrowserLauncher : IBrowserLauncher
    {
        public List<string> OpenedUrls { get; } = [];

        public bool TryOpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }
    }

    private sealed class FakeRetargetDialogService : IClaudeRetargetDialogService
    {
        public List<MentionNotification> ShownNotifications { get; } = [];

        public List<IReadOnlyList<MentionNotification>> ShownBatches { get; } = [];

        public void ShowRetargetDialog(MentionNotification notification)
        {
            ShownNotifications.Add(notification);
            ShownBatches.Add([notification]);
        }

        public void ShowRetargetDialog(IReadOnlyList<MentionNotification> notifications)
        {
            var copy = notifications.ToArray();
            ShownNotifications.AddRange(copy);
            ShownBatches.Add(copy);
        }
    }

    private sealed class DummyPresentationSource : PresentationSource
    {
        public override System.Windows.Media.Visual RootVisual { get; set; } = new System.Windows.Media.DrawingVisual();

        public override bool IsDisposed => false;

        protected override System.Windows.Media.CompositionTarget? GetCompositionTargetCore() => null;
    }

    private sealed class FakeThemeService(EffectiveTheme currentTheme) : IThemeService
    {
        public Addor.Core.Configuration.ThemeMode ConfiguredMode => Addor.Core.Configuration.ThemeMode.System;

        public EffectiveTheme CurrentTheme { get; private set; } = currentTheme;

        public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

        public void RaiseThemeChanged(EffectiveTheme next)
        {
            var prev = CurrentTheme;
            CurrentTheme = next;
            ThemeChanged?.Invoke(this, new ThemeChangedEventArgs(prev, next, ConfiguredMode));
        }

        public void Dispose() => ThemeChanged = null;
    }
}
