using System.Drawing;
using System.Windows.Forms;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class TrayUnreadBadgeTests
{
    [Theory]
    [InlineData(null, "Addor - Healthy")]
    [InlineData(0, "Addor - All caught up")]
    [InlineData(-4, "Addor - All caught up")]
    [InlineData(1, "Addor - 1 unread mention")]
    [InlineData(3, "Addor - 3 unread mentions")]
    [InlineData(99, "Addor - 99 unread mentions")]
    public void TooltipFormatter_HealthyStatusFormatsUnreadSummary(int? unreadCount, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);

        var result = TrayTooltipFormatter.Format(
            TrayStatus.Healthy,
            snoozeUntil: null,
            TimeZoneInfo.Utc,
            now,
            detail: null,
            unreadCount: unreadCount);

        Assert.Equal(expected, result);
        Assert.True(result.Length <= TrayTooltipFormatter.MaxTooltipLength);
    }

    [Fact]
    public void TooltipFormatter_NonHealthyStatusesIncludeUnreadSuffixWhenItFitsAndClampAt63Chars()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);

        var polling = TrayTooltipFormatter.Format(TrayStatus.Polling, null, TimeZoneInfo.Utc, now, unreadCount: 3);
        var paused = TrayTooltipFormatter.Format(TrayStatus.Paused, now.AddMinutes(30), TimeZoneInfo.Utc, now, unreadCount: 2);
        var authExpired = TrayTooltipFormatter.Format(TrayStatus.AuthExpired, null, TimeZoneInfo.Utc, now, unreadCount: 5);
        var longHealthy = TrayTooltipFormatter.Format(TrayStatus.Healthy, null, TimeZoneInfo.Utc, now, unreadCount: 1_000_000_000);
        var longDetail = TrayTooltipFormatter.Format(
            TrayStatus.Polling,
            null,
            TimeZoneInfo.Utc,
            now,
            detail: new string('a', 90),
            unreadCount: 4);

        Assert.Equal("Addor - Checking for mentions... (3 unread)", polling);
        Assert.Equal("Addor - Paused (until 14:30) (2 unread)", paused);
        Assert.Equal("Addor - Azure CLI sign-in required (5 unread)", authExpired);
        Assert.True(longHealthy.Length <= TrayTooltipFormatter.MaxTooltipLength);
        Assert.Equal(TrayTooltipFormatter.MaxTooltipLength, longDetail.Length);
        Assert.EndsWith("...", longDetail);
    }

    [Theory]
    [InlineData(-5, "")]
    [InlineData(0, "")]
    [InlineData(1, "1")]
    [InlineData(5, "5")]
    [InlineData(9, "9")]
    [InlineData(10, "9+")]
    [InlineData(42, "9+")]
    public void TrayIconSet_FormatBadgeText_FormatsZeroSingleDigitsAndOverflow(int unreadCount, string expected)
    {
        Assert.Equal(expected, TrayIconSet.FormatBadgeText(unreadCount));
    }

    [Fact]
    public void TrayIconSet_GetIcon_CachesBaseAndBadgedIconsAndRevertsToExactBaseIconAtZero()
    {
        using var iconSet = new TrayIconSet();

        foreach (var status in Enum.GetValues<TrayStatus>())
        {
            var baseIcon = iconSet.GetIcon(status);
            var zeroIcon = iconSet.GetIcon(status, 0);
            var negativeIcon = iconSet.GetIcon(status, -2);

            Assert.Same(baseIcon, zeroIcon);
            Assert.Same(baseIcon, negativeIcon);

            var badge1 = iconSet.GetIcon(status, 1);
            var badge1Again = iconSet.GetIcon(status, 1);
            var badge9 = iconSet.GetIcon(status, 9);
            var badge10 = iconSet.GetIcon(status, 10);
            var badge99 = iconSet.GetIcon(status, 99);

            Assert.NotSame(baseIcon, badge1);
            Assert.Same(badge1, badge1Again);
            Assert.NotSame(badge1, badge9);
            Assert.Same(badge10, badge99);
            Assert.Same(baseIcon, iconSet.GetIcon(status, 0));

            Assert.False(IconsHaveIdenticalPixels(baseIcon, badge1));
            Assert.False(IconsHaveIdenticalPixels(badge1, badge10));
            Assert.True(HasBadgeCrimsonPixel(badge1));
            Assert.True(HasBadgeCrimsonPixel(badge10));
        }
    }

    [Fact]
    public void TrayIconSet_RepeatedBadgeUpdatesAndCreation_DoNotThrowOrExhaustHandles()
    {
        using var iconSet = new TrayIconSet();
        var baseIcon = iconSet.GetIcon(TrayStatus.Healthy);

        for (int i = 0; i < 200; i++)
        {
            int count = i % 25;
            var icon = iconSet.GetIcon(TrayStatus.Healthy, count);
            Assert.NotNull(icon);
            if (count == 0)
            {
                Assert.Same(baseIcon, icon);
            }
        }

        for (int i = 1; i <= 100; i++)
        {
            using var dynamicIcon = TrayIconSet.CreateBadgedIcon(TrayStatus.Polling, i);
            Assert.Equal(32, dynamicIcon.Width);
            Assert.Equal(32, dynamicIcon.Height);
        }
    }

    [Fact]
    public void SetUnreadCount_UpdatesUnreadBadgeTooltipAndRevertsToBaseIconAtZero()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var baseHealthyIcon = controller.NotifyIcon!.Icon!;
        Assert.Equal(0, controller.UnreadCount);
        Assert.Equal("Addor - Healthy", controller.TooltipText);

        controller.SetUnreadCount(1);
        Assert.Equal(1, controller.UnreadCount);
        Assert.Equal("Addor - 1 unread mention", controller.TooltipText);
        Assert.Equal("Addor - 1 unread mention", controller.NotifyIcon.Text);
        Assert.NotSame(baseHealthyIcon, controller.NotifyIcon.Icon);

        controller.SetUnreadCount(12);
        Assert.Equal(12, controller.UnreadCount);
        Assert.Equal("Addor - 12 unread mentions", controller.TooltipText);
        Assert.Equal("Addor - 12 unread mentions", controller.NotifyIcon.Text);

        controller.SetStatus(TrayStatus.Polling);
        Assert.Equal("Addor - Checking for mentions... (12 unread)", controller.TooltipText);

        controller.SetStatus(TrayStatus.Healthy);
        Assert.Equal("Addor - 12 unread mentions", controller.TooltipText);

        controller.SetUnreadCount(-5);
        Assert.Equal(0, controller.UnreadCount);
        Assert.Equal("Addor - All caught up", controller.TooltipText);
        Assert.Equal("Addor - All caught up", controller.NotifyIcon.Text);
        Assert.Same(baseHealthyIcon, controller.NotifyIcon.Icon);
    }

    [Fact]
    public void NotificationServiceIntegration_TracksUnreadCountLifecycleAndUnsubscribesOnDispose()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        var stateStore = new InMemoryNotificationStateStore();
        var browserLauncher = new RecordingBrowserLauncher();
        using var notificationService = new NotificationService(stateStore, browserLauncher, timeProvider, dispatcher);
        notificationService.Load();

        var controller = new TrayController(
            NullLogger<TrayController>.Instance,
            timeProvider,
            dispatcher,
            notificationService);
        controller.Initialize();

        var baseHealthyIcon = controller.NotifyIcon!.Icon!;
        Assert.Equal(0, controller.UnreadCount);
        Assert.Equal("Addor - All caught up", controller.TooltipText);
        Assert.Same(baseHealthyIcon, controller.NotifyIcon.Icon);

        notificationService.AddMentions(
        [
            CreateMention("m1", 101, "https://dev.azure.com/org/proj/_workitems/edit/101"),
            CreateMention("m2", 102, "https://dev.azure.com/org/proj/_workitems/edit/102")
        ]);

        Assert.Equal(2, controller.UnreadCount);
        Assert.Equal("Addor - 2 unread mentions", controller.TooltipText);
        Assert.NotSame(baseHealthyIcon, controller.NotifyIcon.Icon);

        Assert.True(notificationService.OpenMention("m1"));
        Assert.Equal(1, controller.UnreadCount);
        Assert.Equal("Addor - 1 unread mention", controller.TooltipText);

        Assert.Equal(1, notificationService.MarkAllRead());
        Assert.Equal(0, controller.UnreadCount);
        Assert.Equal("Addor - All caught up", controller.TooltipText);
        Assert.Same(baseHealthyIcon, controller.NotifyIcon.Icon);

        controller.Dispose();

        // After disposal, subsequent notification updates must not mutate or throw on the disposed tray controller.
        notificationService.AddMentions(
        [
            CreateMention("m3", 103, "https://dev.azure.com/org/proj/_workitems/edit/103")
        ]);

        Assert.Equal(1, notificationService.UnreadCount);
        Assert.Equal(0, controller.UnreadCount);
    }

    [Fact]
    public void LeftClickOnNotifyIcon_DispatchesRecentMentionsActionOnce_AndIgnoresRightClick()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var dispatcher = new InlineUiThreadDispatcher();
        using var controller = new TrayController(NullLogger<TrayController>.Instance, timeProvider, dispatcher);
        controller.Initialize();

        var actions = new List<TrayAction>();
        var recentMentionsEvents = 0;
        controller.ActionRequested += (_, e) => actions.Add(e.Action);
        controller.RecentMentionsRequested += (_, _) => recentMentionsEvents++;

        controller.OnNotifyIconMouseClick(controller.NotifyIcon, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0));
        Assert.Empty(actions);
        Assert.Equal(0, recentMentionsEvents);

        controller.OnNotifyIconMouseClick(controller.NotifyIcon, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0));
        Assert.Equal([TrayAction.RecentMentions], actions);
        Assert.Equal(1, recentMentionsEvents);
    }

    private static MentionNotification CreateMention(string id, int itemId, string url)
    {
        return new MentionNotification
        {
            Id = id,
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = itemId,
            SourceLabel = "Bug",
            Title = $"Item {itemId}",
            Project = "Core",
            AuthorDisplayName = "Alex",
            Snippet = "@you please check",
            DeepLinkUrl = url,
            MentionedAtUtc = new DateTimeOffset(2026, 12, 7, 9, 55, 0, TimeSpan.Zero)
        };
    }

    private static bool IconsHaveIdenticalPixels(Icon first, Icon second)
    {
        using var bmp1 = first.ToBitmap();
        using var bmp2 = second.ToBitmap();
        if (bmp1.Width != bmp2.Width || bmp1.Height != bmp2.Height)
        {
            return false;
        }

        for (int y = 0; y < bmp1.Height; y++)
        {
            for (int x = 0; x < bmp1.Width; x++)
            {
                if (bmp1.GetPixel(x, y).ToArgb() != bmp2.GetPixel(x, y).ToArgb())
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool HasBadgeCrimsonPixel(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        for (int y = 14; y < bmp.Height; y++)
        {
            for (int x = 10; x < bmp.Width; x++)
            {
                var pixel = bmp.GetPixel(x, y);
                if (pixel.A > 200 && pixel.R >= 200 && pixel.G <= 60 && pixel.B <= 60)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class InlineUiThreadDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => initialUtcNow;
    }

    private sealed class InMemoryNotificationStateStore : INotificationStateStore
    {
        private List<NotificationStateEntry> _entries = [];

        public IReadOnlyList<NotificationStateEntry> Load() => _entries.ToList();

        public void Save(IReadOnlyList<NotificationStateEntry> entries)
        {
            _entries = entries.ToList();
        }
    }

    private sealed class RecordingBrowserLauncher : IBrowserLauncher
    {
        public List<string> OpenedUrls { get; } = [];

        public bool TryOpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }
    }
}
