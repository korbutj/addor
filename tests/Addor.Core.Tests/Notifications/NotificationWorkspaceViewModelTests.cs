using Addor.Core.Notifications;
using Addor.Core.Tray;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Notifications;

public sealed class NotificationWorkspaceViewModelTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-ws-vm-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void TabsAndLiveCounts_FilterAndTrackArchivedSeparately()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("wi:1", 1, NotificationSourceKind.WorkItem, NotificationTriageCategory.Ai, minutesAgo: 4),
            CreateNotification("pr:2", 2, NotificationSourceKind.PullRequest, NotificationTriageCategory.H00man, minutesAgo: 3),
            CreateNotification("wi:3", 3, NotificationSourceKind.WorkItemAssignment, NotificationTriageCategory.Unknown, minutesAgo: 2),
            CreateNotification("pr:4", 4, NotificationSourceKind.PullRequestReviewer, NotificationTriageCategory.Ai, minutesAgo: 1)
        ]);
        service.MarkRead("wi:1");
        service.Archive("pr:4");

        using var vm = new NotificationWorkspaceViewModel(service);

        Assert.Equal(3, vm.TotalCount);
        Assert.Equal(2, vm.UnreadCount);
        Assert.Equal(1, vm.AiCount);
        Assert.Equal(1, vm.H00manCount);
        Assert.Equal(1, vm.ArchivedCount);
        Assert.Equal(["wi:3", "pr:2", "wi:1"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SetTab(NotificationWorkspaceTab.Unread);
        Assert.Equal(["wi:3", "pr:2"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SetTab(NotificationWorkspaceTab.Ai);
        Assert.Equal(["wi:1"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SetTab(NotificationWorkspaceTab.H00man);
        Assert.Equal(["pr:2"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SetTab(NotificationWorkspaceTab.Archived);
        Assert.Equal(["pr:4"], vm.FilteredMentions.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void SearchAndSourceKindFilter_ComposeAcrossAllSearchableFields()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("wi:101", 101, NotificationSourceKind.WorkItem, title: "Fix tray icon", author: "Ada Lovelace", project: "Platform", snippet: "Need check", fullMessage: "Full details about dpi scaling", tags: ["urgent", "ui"], minutesAgo: 5),
            CreateNotification("assign:102", 102, NotificationSourceKind.WorkItemAssignment, title: "Assign build", author: "Grace Hopper", project: "Infra", snippet: "Assigned to you", tags: ["ci"], minutesAgo: 4),
            CreateNotification("pr:201", 201, NotificationSourceKind.PullRequest, title: "Dark mode", author: "Alan Turing", project: "Web", snippet: "@dev review", tags: ["theme"], minutesAgo: 3),
            CreateNotification("rev:202", 202, NotificationSourceKind.PullRequestReviewer, title: "Auth refactor", author: "Linus Torvalds", project: "Security", snippet: "Required reviewer", tags: ["auth"], minutesAgo: 2),
            CreateNotification("cmt:203", 203, NotificationSourceKind.OwnedPullRequestComment, title: "Cache fix", author: "Margaret Hamilton", project: "Core", snippet: "Looks good", tags: ["perf"], minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);

        // Title
        vm.SearchQuery = "tray";
        Assert.Equal(["wi:101"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // Author
        vm.SearchQuery = "grace";
        Assert.Equal(["assign:102"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // FullMessage
        vm.SearchQuery = "DPI SCALING";
        Assert.Equal(["wi:101"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // Project
        vm.SearchQuery = "security";
        Assert.Equal(["rev:202"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // ItemReference / ItemId
        vm.SearchQuery = "PR #203";
        Assert.Equal(["cmt:203"], vm.FilteredMentions.Select(m => m.Id).ToArray());
        vm.SearchQuery = "201";
        Assert.Equal(["pr:201"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // Tags
        vm.SearchQuery = "theme";
        Assert.Equal(["pr:201"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        // Composable source-kind filter + search
        vm.SearchQuery = string.Empty;
        vm.SelectedSourceFilter = NotificationWorkspaceSourceFilter.OwnedPullRequestComment;
        Assert.Equal(["cmt:203"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SelectedSourceFilter = NotificationWorkspaceSourceFilter.PullRequest;
        Assert.Equal(["pr:201"], vm.FilteredMentions.Select(m => m.Id).ToArray());

        vm.SearchQuery = "nonexistent";
        Assert.True(vm.IsEmpty);
        Assert.Equal("No matching notifications", vm.EmptyStateTitle);
    }

    [Fact]
    public void Selection_DoesNotAutoMarkRead_PreservesAcrossUpdates_AndAdvancesWhenFilteredOut()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("wi:1", 1, NotificationSourceKind.WorkItem, minutesAgo: 3),
            CreateNotification("wi:2", 2, NotificationSourceKind.WorkItem, minutesAgo: 2),
            CreateNotification("wi:3", 3, NotificationSourceKind.WorkItem, minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);
        Assert.Null(vm.SelectedMention);

        // Selecting middle item does NOT auto-mark read
        vm.SelectedMention = vm.FilteredMentions[1]; // wi:2
        Assert.True(vm.SelectedMention.IsUnread);
        Assert.Equal(3, service.UnreadCount);

        // New incoming notification preserves selection on wi:2
        service.AddMentions([CreateNotification("wi:4", 4, NotificationSourceKind.WorkItem, minutesAgo: 0)]);
        Assert.Equal("wi:2", vm.SelectedMention?.Id);

        // Archiving selected item wi:2 advances selection to next item (wi:1)
        vm.ToggleArchiveSelected();
        Assert.Equal("wi:1", vm.SelectedMention?.Id);

        // Keyboard navigation helpers
        vm.SelectPrevious(); // wi:3
        Assert.Equal("wi:3", vm.SelectedMention?.Id);
        vm.SelectNext(); // wi:1
        Assert.Equal("wi:1", vm.SelectedMention?.Id);

        // Filtering out all items clears selection cleanly
        vm.SearchQuery = "no-match";
        Assert.Null(vm.SelectedMention);
    }

    [Fact]
    public async Task ActionsAndInitializeFrom_WorkEndToEnd()
    {
        using var service = CreateService(out var browserLauncher);
        var triageService = new FakeTriageService();
        service.AddMentions([
            CreateNotification("wi:1", 1, NotificationSourceKind.WorkItem, NotificationTriageCategory.Ai, minutesAgo: 2),
            CreateNotification("pr:2", 2, NotificationSourceKind.PullRequest, NotificationTriageCategory.H00man, minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(
            service,
            triageService,
            initialFilter: MentionHistoryFilter.H00man,
            initialMentionId: "pr:2");

        Assert.Equal(NotificationWorkspaceTab.H00man, vm.SelectedTab);
        Assert.Equal("pr:2", vm.SelectedMention?.Id);
        Assert.True(vm.IsCategorizeAvailable);
        Assert.Equal("Mark Read", vm.SelectedToggleReadLabel);
        Assert.Equal("Archive", vm.SelectedArchiveLabel);

        // ToggleRead
        vm.ToggleReadSelected();
        Assert.True(vm.SelectedMention!.IsRead);
        Assert.Equal("Mark Unread", vm.SelectedToggleReadLabel);

        // Open
        Assert.True(vm.OpenSelected());
        Assert.Single(browserLauncher.OpenedUrls);

        // Retriage
        await vm.RetriageSelectedAsync();
        Assert.Equal(["pr:2"], triageService.RetriagedIds);

        // InitializeFrom switches filter and selects item
        vm.InitializeFrom(MentionHistoryFilter.All, "wi:1");
        Assert.Equal(NotificationWorkspaceTab.All, vm.SelectedTab);
        Assert.Equal("wi:1", vm.SelectedMention?.Id);

        // MarkAllRead
        vm.MarkAllRead();
        Assert.Equal(0, vm.UnreadCount);

        // Archive & Unarchive
        vm.ArchiveMention("wi:1");
        Assert.Equal(1, vm.ArchivedCount);
        vm.UnarchiveMention("wi:1");
        Assert.Equal(0, vm.ArchivedCount);
    }

    [Fact]
    public async Task Grouping_GroupsPrAndWorkItemsSeparately_SupportsPerCommentNavigationAndGroupActions()
    {
        using var service = CreateService(out var browserLauncher);
        var triageService = new FakeTriageService();
        service.AddMentions([
            CreateNotification("pr:10:c1", 10, NotificationSourceKind.PullRequest, NotificationTriageCategory.Ai, title: "PR 10", author: "Alice", fullMessage: "First PR comment", minutesAgo: 5),
            CreateNotification("pr:10:rev", 10, NotificationSourceKind.PullRequestReviewer, NotificationTriageCategory.H00man, title: "PR 10", author: "Bob", fullMessage: "Reviewer requested", minutesAgo: 3),
            CreateNotification("pr:10:owned", 10, NotificationSourceKind.OwnedPullRequestComment, NotificationTriageCategory.Ai, title: "PR 10", author: "Carol", fullMessage: "Latest PR comment", minutesAgo: 1),
            CreateNotification("wi:10:c1", 10, NotificationSourceKind.WorkItem, NotificationTriageCategory.Unknown, title: "WI 10", author: "Dave", fullMessage: "WI mention", minutesAgo: 4),
            CreateNotification("wia:10", 10, NotificationSourceKind.WorkItemAssignment, NotificationTriageCategory.Unknown, title: "WI 10", author: "Eve", fullMessage: "WI assigned", minutesAgo: 2)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service, triageService);

        // 2 distinct groups even though both have Project="Contoso" and ItemId=10
        Assert.Equal(2, vm.FilteredGroups.Count);
        Assert.Equal(5, vm.TotalCount);
        Assert.Equal(5, vm.UnreadCount);

        var prGroup = vm.FilteredGroups[0];
        var wiGroup = vm.FilteredGroups[1];
        Assert.True(prGroup.IsGrouped);
        Assert.Equal(3, prGroup.Count);
        Assert.Equal(["pr:10:owned", "pr:10:rev", "pr:10:c1"], prGroup.Mentions.Select(m => m.Id).ToArray());

        Assert.True(wiGroup.IsGrouped);
        Assert.Equal(2, wiGroup.Count);
        Assert.Equal(["wia:10", "wi:10:c1"], wiGroup.Mentions.Select(m => m.Id).ToArray());

        // Select PR group -> defaults to newest comment ("pr:10:owned", 1 / 3)
        vm.SelectedGroup = prGroup;
        Assert.True(vm.IsSelectedGroupMultiItem);
        Assert.Equal("1 / 3", vm.SelectedGroupPositionLabel);
        Assert.False(vm.CanGoPreviousComment);
        Assert.True(vm.CanGoNextComment);
        Assert.Equal("pr:10:owned", vm.SelectedMention?.Id);
        Assert.Equal("Latest PR comment", vm.SelectedDisplayBody);

        // Navigate comments inside PR group
        Assert.True(vm.NextComment());
        Assert.Equal("2 / 3", vm.SelectedGroupPositionLabel);
        Assert.Equal("pr:10:rev", vm.SelectedMention?.Id);
        Assert.True(vm.CanGoPreviousComment);
        Assert.True(vm.CanGoNextComment);

        Assert.True(vm.NextComment());
        Assert.Equal("3 / 3", vm.SelectedGroupPositionLabel);
        Assert.Equal("pr:10:c1", vm.SelectedMention?.Id);
        Assert.False(vm.CanGoNextComment);

        Assert.True(vm.PreviousComment());
        Assert.Equal("pr:10:rev", vm.SelectedMention?.Id);

        // Primary actions apply only to active comment ("pr:10:rev")
        vm.ToggleReadSelected();
        Assert.True(vm.SelectedMention!.IsRead);
        Assert.Equal(4, vm.UnreadCount);
        Assert.True(prGroup.IsUnread);
        Assert.True(vm.CanMarkGroupRead);

        await vm.RetriageSelectedAsync();
        Assert.Equal(["pr:10:rev"], triageService.RetriagedIds);

        Assert.True(vm.OpenSelected());
        Assert.Single(browserLauncher.OpenedUrls);

        // Group-level Mark Read marks remaining unread items in PR group
        var marked = vm.MarkGroupRead();
        Assert.Equal(2, marked);
        Assert.False(prGroup.IsUnread);
        Assert.Equal(2, vm.UnreadCount); // only WI group remains unread

        // Live incoming comment merges into PR group while preserving active comment selection
        service.AddMentions([
            CreateNotification("pr:10:c4", 10, NotificationSourceKind.PullRequest, NotificationTriageCategory.Ai, title: "PR 10", author: "Frank", fullMessage: "New comment", minutesAgo: 0)
        ]);
        Assert.Equal(2, vm.FilteredGroups.Count);
        Assert.Equal(4, prGroup.Count);
        Assert.Equal("pr:10:rev", vm.SelectedMention?.Id);

        // SelectById navigates directly to a specific comment inside a group
        Assert.True(vm.SelectById("wi:10:c1"));
        Assert.Same(wiGroup, vm.SelectedGroup);
        Assert.Equal("2 / 2", vm.SelectedGroupPositionLabel);
        Assert.Equal("wi:10:c1", vm.SelectedMention?.Id);

        // Group-level Archive archives all items in WI group and advances selection to PR group
        var archived = vm.ToggleArchiveGroup();
        Assert.Equal(2, archived);
        Assert.Equal(2, vm.ArchivedCount);
        Assert.Single(vm.FilteredGroups);
        Assert.Same(prGroup, vm.SelectedGroup);
    }

    [Fact]
    public void SingleItemGroup_OpensDirectlyInCommentPreview_WithoutBackNavigation()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("wi:1", 1, NotificationSourceKind.WorkItem, priority: NotificationPriority.P1, minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);
        var group = Assert.Single(vm.FilteredGroups);

        vm.SelectedGroup = group;

        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.IsCommentPreviewMode);
        Assert.False(vm.IsGroupListMode);
        Assert.False(vm.CanNavigateBackToGroupList);
        Assert.False(vm.BackToGroupListCommand.CanExecute(null));
        Assert.Equal("1 comment", vm.SelectedGroupCommentsHeaderLabel);

        vm.BackToGroupList();
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.IsCommentPreviewMode);
    }

    [Fact]
    public void MultiItemGroup_OpensInGroupList_AndSupportsDrillDownAndBackNavigation()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("pr:10:c1", 10, NotificationSourceKind.PullRequest, author: "Alice", minutesAgo: 3),
            CreateNotification("pr:10:c2", 10, NotificationSourceKind.PullRequestReviewer, author: "Bob", minutesAgo: 2),
            CreateNotification("pr:10:c3", 10, NotificationSourceKind.OwnedPullRequestComment, author: "Carol", minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);
        var group = Assert.Single(vm.FilteredGroups);

        vm.SelectedGroup = group;

        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.True(vm.IsGroupListMode);
        Assert.False(vm.IsCommentPreviewMode);
        Assert.False(vm.CanNavigateBackToGroupList);
        Assert.False(vm.BackToGroupListCommand.CanExecute(null));
        Assert.Equal("3 comments", vm.SelectedGroupCommentsHeaderLabel);
        Assert.Equal("← Back to comments (3)", vm.BackToCommentsLabel);

        Assert.False(vm.OpenCommentPreviewCommand.CanExecute(null));
        Assert.True(vm.OpenCommentPreviewCommand.CanExecute(group.CommentItems[1]));
        Assert.True(vm.OpenCommentPreviewCommand.CanExecute(group.Mentions[2]));

        vm.OpenCommentPreviewCommand.Execute(group.CommentItems[1]);

        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.IsCommentPreviewMode);
        Assert.False(vm.IsGroupListMode);
        Assert.True(vm.CanNavigateBackToGroupList);
        Assert.True(vm.BackToGroupListCommand.CanExecute(null));
        Assert.Equal("pr:10:c2", vm.SelectedMention?.Id);

        vm.BackToGroupListCommand.Execute(null);

        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.True(vm.IsGroupListMode);
        Assert.False(vm.IsCommentPreviewMode);
        Assert.False(vm.CanNavigateBackToGroupList);
    }

    [Fact]
    public void DeepLink_SelectByIdAndInitialMentionId_OpenMultiItemGroupDirectlyInCommentPreview()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("pr:20:c1", 20, NotificationSourceKind.PullRequest, priority: NotificationPriority.P2, minutesAgo: 3),
            CreateNotification("pr:20:c2", 20, NotificationSourceKind.PullRequest, priority: NotificationPriority.P0, minutesAgo: 2),
            CreateNotification("pr:20:c3", 20, NotificationSourceKind.PullRequest, priority: NotificationPriority.P1, minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service, initialMentionId: "pr:20:c1");

        Assert.Equal("pr:20:c1", vm.SelectedMention?.Id);
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.IsCommentPreviewMode);
        Assert.True(vm.CanNavigateBackToGroupList);
        Assert.Equal(1, vm.CheckedCommentCount); // Default selection applied: only unread P2 checked

        vm.BackToGroupList();
        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.True(vm.IsGroupListMode);

        // Deep-linking into another comment of the same already-selected group opens CommentPreview
        Assert.True(vm.SelectById("pr:20:c2"));
        Assert.Equal("pr:20:c2", vm.SelectedMention?.Id);
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.CanNavigateBackToGroupList);

        // InitializeFrom with mentionId also opens CommentPreview directly
        vm.BackToGroupList();
        vm.InitializeFrom(MentionHistoryFilter.All, "pr:20:c3");
        Assert.Equal("pr:20:c3", vm.SelectedMention?.Id);
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.CanNavigateBackToGroupList);
    }

    [Fact]
    public void DefaultCheckboxSelection_ChecksUnreadMinorFixes_AndQuickSelectCommandsUpdateSelection()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("pr:30:read-p3", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P3, minutesAgo: 7),
            CreateNotification("pr:30:read-p2", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P2, minutesAgo: 6),
            CreateNotification("pr:30:unread-unk", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.Unknown, minutesAgo: 5),
            CreateNotification("pr:30:unread-p1", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P1, minutesAgo: 4),
            CreateNotification("pr:30:unread-p0", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P0, minutesAgo: 3),
            CreateNotification("pr:30:unread-p3", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P3, minutesAgo: 2),
            CreateNotification("pr:30:unread-p2", 30, NotificationSourceKind.PullRequest, priority: NotificationPriority.P2, minutesAgo: 1)
        ]);
        service.MarkRead("pr:30:read-p2");
        service.MarkRead("pr:30:read-p3");

        using var vm = new NotificationWorkspaceViewModel(service);
        var group = Assert.Single(vm.FilteredGroups);
        vm.SelectedGroup = group;

        // Group order is newest-first
        Assert.Equal(2, vm.CheckedCommentCount);
        Assert.True(vm.HasCheckedComments);
        Assert.Equal("2 selected", vm.CheckedCommentsCountLabel);
        Assert.Equal(["pr:30:unread-p2", "pr:30:unread-p3"], group.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Select All
        Assert.True(vm.SelectAllCommentsCommand.CanExecute(null));
        vm.SelectAllCommentsCommand.Execute(null);
        Assert.Equal(7, vm.CheckedCommentCount);
        Assert.Equal("7 selected", vm.CheckedCommentsCountLabel);

        // Select Minor checks all P2/P3 regardless of read status and unchecks P0/P1/Unknown
        Assert.True(vm.SelectMinorCommentsCommand.CanExecute(null));
        vm.SelectMinorCommentsCommand.Execute(null);
        Assert.Equal(4, vm.CheckedCommentCount);
        Assert.Equal(
            ["pr:30:unread-p2", "pr:30:unread-p3", "pr:30:read-p2", "pr:30:read-p3"],
            group.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Clear Selection
        Assert.True(vm.ClearSelectionCommand.CanExecute(null));
        vm.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.CheckedCommentCount);
        Assert.False(vm.HasCheckedComments);
        Assert.Equal("0 selected", vm.CheckedCommentsCountLabel);
        Assert.False(vm.ClearSelectionCommand.CanExecute(null));
        Assert.Empty(group.GetSelectedMentions());
    }

    [Fact]
    public void CheckboxOverrides_PreservedAcrossPreviewTransitionsAndLiveRefresh_ResetOnGroupSwitch_AndPrunedOnRemoval()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("pr:40:p0", 40, NotificationSourceKind.PullRequest, priority: NotificationPriority.P0, minutesAgo: 4),
            CreateNotification("pr:40:p2", 40, NotificationSourceKind.PullRequest, priority: NotificationPriority.P2, minutesAgo: 3),
            CreateNotification("wi:50:1", 50, NotificationSourceKind.WorkItem, priority: NotificationPriority.P2, minutesAgo: 2)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);
        var prGroup = vm.FilteredGroups.Single(g => g.ContainsId("pr:40:p0"));
        var wiGroup = vm.FilteredGroups.Single(g => g.ContainsId("wi:50:1"));

        vm.SelectedGroup = prGroup;
        Assert.Equal(["pr:40:p2"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Manual override: check P0, uncheck P2
        Assert.True(prGroup.SetCommentSelected(" pr:40:p0 ", true));
        Assert.True(prGroup.SetCommentSelected("pr:40:p2", false));
        Assert.False(prGroup.SetCommentSelected("missing", true));
        Assert.Equal(["pr:40:p0"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Preserved across OpenCommentPreview <-> BackToGroupList
        vm.OpenCommentPreview(prGroup.Mentions[0]);
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.Equal(["pr:40:p0"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        vm.BackToGroupList();
        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.Equal(["pr:40:p0"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Live update adds new unread P3 item -> new item default-checked, manual override preserved, DetailMode preserved
        service.AddMentions([
            CreateNotification("pr:40:p3", 40, NotificationSourceKind.PullRequest, priority: NotificationPriority.P3, minutesAgo: 0)
        ]);
        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.Equal(["pr:40:p3", "pr:40:p0"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Archiving pr:40:p0 prunes it from CommentItems and selection
        vm.ArchiveMention("pr:40:p0");
        Assert.Equal(2, prGroup.CommentItems.Count);
        Assert.Equal(["pr:40:p3"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());

        // Shrinking multi-item group down to single item forces CommentPreview
        vm.ArchiveMention("pr:40:p2");
        Assert.False(prGroup.IsGrouped);
        Assert.Equal(WorkspaceDetailMode.CommentPreview, vm.DetailMode);
        Assert.True(vm.IsCommentPreviewMode);
        Assert.False(vm.CanNavigateBackToGroupList);

        // Unarchive to restore multi-item group, manually change selection, then switch groups to verify default reset
        vm.UnarchiveMention("pr:40:p2");
        Assert.True(prGroup.IsGrouped);
        Assert.True(prGroup.SetCommentSelected("pr:40:p2", false));
        Assert.True(prGroup.SetCommentSelected("pr:40:p3", false));
        Assert.Equal(0, vm.CheckedCommentCount);

        vm.SelectedGroup = wiGroup;
        vm.SelectedGroup = prGroup;
        Assert.Equal(WorkspaceDetailMode.GroupList, vm.DetailMode);
        Assert.Equal(["pr:40:p3", "pr:40:p2"], prGroup.GetSelectedMentions().Select(m => m.Id).ToArray());
    }

    [Fact]
    public void SmartRetarget_ResolvesCheckedItemsFirst_ThenActivePreviewItem_OtherwiseDisabled()
    {
        using var service = CreateService(out _);
        service.AddMentions([
            CreateNotification("pr:60:p0", 60, NotificationSourceKind.PullRequest, priority: NotificationPriority.P0, minutesAgo: 3),
            CreateNotification("pr:60:p2", 60, NotificationSourceKind.PullRequest, priority: NotificationPriority.P2, minutesAgo: 2),
            CreateNotification("pr:60:p3", 60, NotificationSourceKind.PullRequest, priority: NotificationPriority.P3, minutesAgo: 1)
        ]);

        using var vm = new NotificationWorkspaceViewModel(service);
        var group = Assert.Single(vm.FilteredGroups);
        vm.SelectedGroup = group;

        // 2 checked in GroupList -> Re-target Selected (2) to Claude
        Assert.True(vm.CanRetargetToClaude);
        Assert.Equal("Re-target Selected (2) to Claude", vm.RetargetButtonLabel);
        Assert.Equal("Re-target 2 selected comment(s) to Claude Code", vm.RetargetButtonTooltip);
        Assert.Equal(["pr:60:p3", "pr:60:p2"], vm.GetRetargetTargets().Select(t => t.Id).ToArray());

        // Direct checkbox toggle raises VM notifications and updates retarget state
        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        group.CommentItems[0].IsSelected = false; // uncheck pr:60:p3
        Assert.Contains(nameof(NotificationWorkspaceViewModel.CheckedCommentCount), changedProps);
        Assert.Contains(nameof(NotificationWorkspaceViewModel.RetargetButtonLabel), changedProps);
        Assert.Equal("Re-target Selected (1) to Claude", vm.RetargetButtonLabel);

        // 0 checked in GroupList -> disabled
        vm.ClearSelectionCommand.Execute(null);
        Assert.False(vm.CanRetargetToClaude);
        Assert.Equal("Re-target to Claude", vm.RetargetButtonLabel);
        Assert.Equal("Check one or more comments or open a comment to re-target to Claude Code", vm.RetargetButtonTooltip);
        Assert.Empty(vm.GetRetargetTargets());

        // 0 checked in CommentPreview -> enabled for active comment
        vm.OpenCommentPreview(group.Mentions[2]); // pr:60:p0
        Assert.True(vm.IsCommentPreviewMode);
        Assert.True(vm.CanRetargetToClaude);
        Assert.Equal("Re-target to Claude", vm.RetargetButtonLabel);
        Assert.Equal("Re-target this comment to Claude Code", vm.RetargetButtonTooltip);
        Assert.Equal(["pr:60:p0"], vm.GetRetargetTargets().Select(t => t.Id).ToArray());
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
        NotificationSourceKind kind,
        NotificationTriageCategory triageCategory = NotificationTriageCategory.Unknown,
        string? title = null,
        string? author = null,
        string? project = null,
        string? snippet = null,
        string? fullMessage = null,
        IReadOnlyList<string>? tags = null,
        int minutesAgo = 1,
        NotificationPriority priority = NotificationPriority.Unknown) => new()
        {
            Id = id,
            SourceKind = kind,
            TriageCategory = triageCategory,
            Priority = priority,
            Tags = tags ?? [],
            ItemId = itemId,
            SourceLabel = kind.ToString(),
            Title = title ?? $"Title {id}",
            Project = project ?? "Contoso",
            AuthorDisplayName = author ?? "Ada Lovelace",
            Snippet = snippet ?? "@user check",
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

    private sealed class FakeTriageService : INotificationTriageService
    {
        public List<string> RetriagedIds { get; } = [];

        public Task<NotificationTriageCategory?> RetriageItemAsync(
            string mentionId,
            TriageEndpointSettings? settingsOverride = null,
            CancellationToken cancellationToken = default)
        {
            RetriagedIds.Add(mentionId);
            return Task.FromResult<NotificationTriageCategory?>(NotificationTriageCategory.Ai);
        }

        public Task<RetriageAllResult> RetriageAllAsync(
            TriageEndpointSettings? settingsOverride = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RetriageAllResult(0, 0, 0, 0, 0));

        public void Dispose()
        {
        }
    }
}
