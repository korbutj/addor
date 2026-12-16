using System.Windows;
using Addor.Core.Notifications;
using Addor.Core.Themes;
using Addor.Core.Tray;
using Addor.Notifications;
using Addor.Themes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class NotificationWorkspaceServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-ws-svc-tests-{Guid.NewGuid():N}");

    private string NotificationStatePath => Path.Combine(_tempDir, "notifications-state.json");
    private string WorkspaceStatePath => Path.Combine(_tempDir, "workspace-window-state.json");

    [Fact]
    public void Service_SingleInstanceLifecycle_RestoresClampedBounds_ActivatesExisting_AndSavesOnClose()
    {
        using var notificationService = CreateNotificationService();
        var stateStore = new JsonWorkspaceWindowStateStore(WorkspaceStatePath);
        stateStore.Save(new WorkspaceWindowState
        {
            Left = 2400, // Off-screen for 1920x1040 work area
            Top = 100,
            Width = 1000,
            Height = 700,
            IsMaximized = false,
            ListPaneWidth = 410
        });

        var createdHandles = new List<FakeWindowHandle>();
        var createdViewModels = new List<NotificationWorkspaceViewModel>();

        using var workspaceService = new NotificationWorkspaceService(
            notificationService,
            stateStore,
            new SynchronousUiThreadDispatcher(),
            windowFactory: vm =>
            {
                createdViewModels.Add(vm);
                var handle = new FakeWindowHandle();
                createdHandles.Add(handle);
                return handle;
            },
            workAreaProvider: _ => new Rect(0, 0, 1920, 1040));

        Assert.False(workspaceService.IsOpen);

        workspaceService.ShowOrActivate(MentionHistoryFilter.Unread);

        Assert.True(workspaceService.IsOpen);
        Assert.Single(createdHandles);
        var handle = createdHandles[0];
        Assert.Equal(1, handle.ShowAndActivateCalls);
        Assert.Equal(NotificationWorkspaceTab.Unread, createdViewModels[0].SelectedTab);

        // Bounds clamped to 1920x1040 work area
        Assert.Equal(920, handle.AppliedBounds.Left);
        Assert.Equal(100, handle.AppliedBounds.Top);
        Assert.Equal(1000, handle.AppliedBounds.Width);
        Assert.Equal(700, handle.AppliedBounds.Height);
        Assert.Equal(410, handle.AppliedBounds.ListPaneWidth);

        // Repeat ShowOrActivate reuses existing window and updates filter
        workspaceService.ShowOrActivate(MentionHistoryFilter.Ai);
        Assert.Single(createdHandles);
        Assert.Equal(2, handle.ShowAndActivateCalls);
        Assert.Equal(NotificationWorkspaceTab.Ai, createdViewModels[0].SelectedTab);

        // Closing persists captured state
        handle.NextCapturedState = new WorkspaceWindowState
        {
            Left = 150,
            Top = 80,
            Width = 1200,
            Height = 800,
            IsMaximized = true,
            ListPaneWidth = 440
        };
        workspaceService.Close();

        Assert.False(workspaceService.IsOpen);
        var persisted = stateStore.Load();
        Assert.Equal(150, persisted.Left);
        Assert.Equal(80, persisted.Top);
        Assert.Equal(1200, persisted.Width);
        Assert.Equal(800, persisted.Height);
        Assert.True(persisted.IsMaximized);
        Assert.Equal(440, persisted.ListPaneWidth);
    }

    [Fact]
    public void PopoverExpandButton_TransfersFilterToWorkspace_ClosesPopover_AndSyncsStateAcrossWindows()
    {
        RunOnStaThread(() =>
        {
            using var notificationService = CreateNotificationService();
            notificationService.AddMentions([
                new MentionNotification
                {
                    Id = "wi:1",
                    SourceKind = NotificationSourceKind.WorkItem,
                    TriageCategory = NotificationTriageCategory.Ai,
                    ItemId = 1,
                    SourceLabel = "Bug",
                    Title = "AI item",
                    AuthorDisplayName = "Ada",
                    Snippet = "Check this",
                    DeepLinkUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/1",
                    MentionedAtUtc = DateTimeOffset.UtcNow
                }
            ]);

            var stateStore = new JsonWorkspaceWindowStateStore(WorkspaceStatePath);
            NotificationWorkspaceViewModel? capturedWorkspaceVm = null;
            FakeWindowHandle? capturedWorkspaceHandle = null;

            using var workspaceService = new NotificationWorkspaceService(
                notificationService,
                stateStore,
                new SynchronousUiThreadDispatcher(),
                windowFactory: vm =>
                {
                    capturedWorkspaceVm = vm;
                    capturedWorkspaceHandle = new FakeWindowHandle();
                    return capturedWorkspaceHandle;
                },
                workAreaProvider: _ => new Rect(0, 0, 1920, 1040));

            using var historyVm = new MentionHistoryViewModel(notificationService);
            historyVm.SetFilter(MentionHistoryFilter.Ai);

            var popoverClosed = false;
            var popover = new MentionHistoryWindow(
                historyVm,
                retargetDialogService: null,
                onExpandToWorkspace: filter => workspaceService.ShowOrActivate(filter))
            {
                ShowInTaskbar = false,
                Left = -10000,
                Top = -10000
            };
            popover.Closed += (_, _) => popoverClosed = true;
            WpfThemeApplicator.ApplyTheme(popover.Resources, EffectiveTheme.Dark);
            popover.Show();

            Assert.Equal(Visibility.Visible, popover.ExpandWorkspaceButton.Visibility);
            popover.ExpandWorkspaceButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Assert.True(popoverClosed);
            Assert.True(workspaceService.IsOpen);
            Assert.NotNull(capturedWorkspaceVm);
            Assert.Equal(NotificationWorkspaceTab.Ai, capturedWorkspaceVm.SelectedTab);

            // Live cross-window state sync: archiving in workspace updates popover & persisted store
            capturedWorkspaceVm.ArchiveMention("wi:1");
            Assert.Equal(0, historyVm.TotalCount);
            Assert.Equal(0, historyVm.AiCount);
            Assert.Equal(1, capturedWorkspaceVm.ArchivedCount);

            var reloadedStore = new JsonNotificationStateStore(NotificationStatePath).Load();
            Assert.Single(reloadedStore);
            Assert.True(reloadedStore[0].IsArchived);
        });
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

    private NotificationService CreateNotificationService()
    {
        var store = new JsonNotificationStateStore(NotificationStatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        return new NotificationService(
            store,
            new FakeBrowserLauncher(),
            TimeProvider.System,
            new SynchronousUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeBrowserLauncher : IBrowserLauncher
    {
        public bool TryOpenUrl(string url) => true;
    }

    private sealed class FakeWindowHandle : INotificationWorkspaceWindowHandle
    {
        public event EventHandler? Closed;

        public WorkspaceWindowBounds AppliedBounds { get; private set; }

        public bool AppliedMaximized { get; private set; }

        public int ShowAndActivateCalls { get; private set; }

        public WorkspaceWindowState NextCapturedState { get; set; } = new();

        public void ApplyBounds(WorkspaceWindowBounds bounds, bool isMaximized)
        {
            AppliedBounds = bounds;
            AppliedMaximized = isMaximized;
        }

        public WorkspaceWindowState CaptureState() => NextCapturedState;

        public void ShowAndActivate() => ShowAndActivateCalls++;

        public void Close() => Closed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FakeThemeService : IThemeService
    {
        public Addor.Core.Configuration.ThemeMode ConfiguredMode => Addor.Core.Configuration.ThemeMode.System;

        public EffectiveTheme CurrentTheme => EffectiveTheme.Dark;

        public event EventHandler<ThemeChangedEventArgs>? ThemeChanged
        {
            add { }
            remove { }
        }

        public void Dispose() { }
    }
}
