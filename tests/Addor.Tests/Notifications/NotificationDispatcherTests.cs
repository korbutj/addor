using Addor.Core.Configuration;
using Addor.Notifications;
using Addor.Core.Notifications;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Toolkit.Uwp.Notifications;
using Xunit;

namespace Addor.Tests.Notifications;

public sealed class NotificationDispatcherTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-dispatcher-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Theory]
    [InlineData(ToastActivationAction.Open, "wi:123:comment:456", null)]
    [InlineData(ToastActivationAction.Snooze, "wi:123:comment:456", 15)]
    [InlineData(ToastActivationAction.Snooze, "pr:repo-1:42:thread:3:comment:9", 5)]
    [InlineData(ToastActivationAction.Snooze, "pr:repo-1:42:thread:3:comment:9", 30)]
    [InlineData(ToastActivationAction.Dismiss, "pr:repo-1:42:thread:3:comment:9", null)]
    [InlineData(ToastActivationAction.Open, "id&with=special;chars%20+more", null)]
    [InlineData(ToastActivationAction.Snooze, "id&with=special;chars%20+more", 15)]
    public void ToastActivationParser_RoundTripsActionsAndSpecialCharacters(
        ToastActivationAction action,
        string mentionId,
        int? snoozeMinutes)
    {
        TimeSpan? snoozeDuration = snoozeMinutes is int mins ? TimeSpan.FromMinutes(mins) : null;

        var arguments = ToastActivationParser.BuildArguments(action, mentionId, snoozeDuration);
        var parsed = ToastActivationParser.TryParse(arguments, out var command);

        Assert.True(parsed);
        Assert.NotNull(command);
        Assert.Equal(action, command.Action);
        Assert.Equal(mentionId, command.MentionId);
        Assert.Equal(snoozeDuration, command.SnoozeDuration);
    }

    [Theory]
    [InlineData("action=snooze&id=wi%3A1%3Acomment%3A2", 15)]
    [InlineData("action=snooze&id=wi%3A1%3Acomment%3A2&minutes=invalid", 15)]
    [InlineData("action=snooze&id=wi%3A1%3Acomment%3A2&minutes=0", 15)]
    [InlineData("action=snooze&id=wi%3A1%3Acomment%3A2&minutes=-10", 15)]
    [InlineData("action=snooze;id=wi%3A123%3Acomment%3A456;minutes=20", 20)]
    public void ToastActivationParser_SnoozeDefaultsTo15MinutesWhenMissingOrInvalidAndSupportsSemicolons(
        string rawArguments,
        int expectedMinutes)
    {
        var parsed = ToastActivationParser.TryParse(rawArguments, out var command);

        Assert.True(parsed);
        Assert.NotNull(command);
        Assert.Equal(ToastActivationAction.Snooze, command.Action);
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), command.SnoozeDuration);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("?")]
    [InlineData("malformed")]
    [InlineData("action=open")]
    [InlineData("action=open&id=   ")]
    [InlineData("action=unknown&id=wi:1:comment:1")]
    [InlineData("id=wi:1:comment:1")]
    public void ToastActivationParser_ReturnsFalseForMalformedOrIncompleteArguments(string? rawArguments)
    {
        var parsed = ToastActivationParser.TryParse(rawArguments, out var command);

        Assert.False(parsed);
        Assert.Null(command);
    }

    [Fact]
    public void WindowsNativeToastAdapter_CreateToastBuilder_BuildsReminderToastWithSilentAudioAndExpectedButtons()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);

        var added = service.AddMentions([
            CreateNotification(
                "pr:repo-1:42:thread:3:comment:9",
                42,
                timeProvider.GetUtcNow(),
                NotificationSourceKind.PullRequest,
                snippet: "  @user\r\n  please   check  this PR  ")
        ]);
        var mention = Assert.Single(added);

        var content = WindowsNativeToastAdapter.CreateToastBuilder(mention).GetToastContent();

        Assert.Equal(ToastScenario.Reminder, content.Scenario);
        Assert.True(content.Audio?.Silent);
        Assert.Equal(
            ToastActivationParser.BuildArguments(ToastActivationAction.Open, mention.Id),
            content.Launch);

        var texts = content.Visual.BindingGeneric.Children.OfType<AdaptiveText>().Select(t => t.Text).ToList();
        Assert.Contains(texts, t => t == $"PR PR #42: {mention.Title}");
        Assert.Contains(texts, t => t == "Ada Lovelace: @user please check this PR");

        var actions = Assert.IsType<ToastActionsCustom>(content.Actions);
        Assert.Equal(3, actions.Buttons.Count);

        var openButton = Assert.IsType<ToastButton>(actions.Buttons[0]);
        Assert.Equal("Open in Browser", openButton.Content);
        Assert.Equal(ToastActivationParser.BuildArguments(ToastActivationAction.Open, mention.Id), openButton.Arguments);

        var snoozeButton = Assert.IsType<ToastButton>(actions.Buttons[1]);
        Assert.Equal("Snooze 15m", snoozeButton.Content);
        Assert.Equal(
            ToastActivationParser.BuildArguments(ToastActivationAction.Snooze, mention.Id, TimeSpan.FromMinutes(15)),
            snoozeButton.Arguments);

        var dismissButton = Assert.IsType<ToastButton>(actions.Buttons[2]);
        Assert.Equal("Dismiss", dismissButton.Content);
        Assert.Equal(ToastActivationParser.BuildArguments(ToastActivationAction.Dismiss, mention.Id), dismissButton.Arguments);
    }

    [Fact]
    public void WindowsNativeToastAdapter_HandleActivation_RoutesOpenSnoozeAndDismissToNotificationService()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out var browserLauncher);
        using var adapter = new WindowsNativeToastAdapter(
            service,
            NullLogger<WindowsNativeToastAdapter>.Instance,
            registerActivationHandler: false);

        var m1 = CreateNotification("wi:123:comment:456", 123, timeProvider.GetUtcNow());
        var m2 = CreateNotification("pr:repo-1:42:thread:3:comment:9", 42, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequest);
        var m3 = CreateNotification("pr:repo-1:99:reviewer:guid", 99, timeProvider.GetUtcNow(), NotificationSourceKind.PullRequestReviewer);
        service.AddMentions([m1, m2, m3]);

        Assert.Equal(3, service.UnreadCount);

        // Open -> opens browser, marks opened & read, decrements unread count
        var openHandled = adapter.HandleActivation(ToastActivationParser.BuildArguments(ToastActivationAction.Open, m1.Id));
        Assert.True(openHandled);
        Assert.Equal([m1.DeepLinkUrl], browserLauncher.OpenedUrls);
        var vm1 = service.FindById(m1.Id);
        Assert.NotNull(vm1);
        Assert.True(vm1.IsOpened);
        Assert.True(vm1.IsRead);
        Assert.Equal(2, service.UnreadCount);

        // Snooze 15m -> sets snooze until +15m and re-raises on expiry
        var snoozeHandled = adapter.HandleActivation(
            ToastActivationParser.BuildArguments(ToastActivationAction.Snooze, m2.Id, TimeSpan.FromMinutes(15)));
        Assert.True(snoozeHandled);
        var vm2 = service.FindById(m2.Id);
        Assert.NotNull(vm2);
        Assert.True(vm2.IsSnoozed);
        Assert.Equal(timeProvider.GetUtcNow().AddMinutes(15), vm2.SnoozedUntilUtc);

        var retriggered = new List<NotificationRaisedEventArgs>();
        service.NotificationRaised += (_, e) => retriggered.Add(e);
        timeProvider.Advance(TimeSpan.FromMinutes(15));
        var snoozeEvent = Assert.Single(retriggered);
        Assert.True(snoozeEvent.IsSnoozeRetrigger);
        Assert.Equal(m2.Id, Assert.Single(snoozeEvent.Mentions).Id);

        // Dismiss -> sets dismissed, leaves unread
        var dismissHandled = adapter.HandleActivation(ToastActivationParser.BuildArguments(ToastActivationAction.Dismiss, m3.Id));
        Assert.True(dismissHandled);
        var vm3 = service.FindById(m3.Id);
        Assert.NotNull(vm3);
        Assert.True(vm3.IsDismissed);
        Assert.True(vm3.IsUnread);
        Assert.Equal(2, service.UnreadCount);

        // Unknown / invalid arguments -> returns false
        Assert.False(adapter.HandleActivation("invalid"));
        Assert.False(adapter.HandleActivation(ToastActivationParser.BuildArguments(ToastActivationAction.Open, "wi:999:comment:1")));
    }

    [Fact]
    public void AlertSoundPlayer_RespectsSoundEnabledAndSilentMode()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var configService = new FakeConfigService(new AppConfig
        {
            SoundEnabled = false,
            NotificationMode = NotificationMode.Banner
        });

        var playedPaths = new List<string?>();
        using var player = new AlertSoundPlayer(
            configService,
            timeProvider,
            throttleWindow: TimeSpan.FromSeconds(2),
            playAction: playedPaths.Add,
            NullLogger<AlertSoundPlayer>.Instance);

        Assert.False(player.TryPlayAlertSound());
        Assert.Empty(playedPaths);

        // Switching to Silent with SoundEnabled = true still suppresses sound
        configService.Current = new AppConfig
        {
            SoundEnabled = true,
            NotificationMode = NotificationMode.Silent
        };
        Assert.False(player.TryPlayAlertSound());
        Assert.Empty(playedPaths);

        // Switching back to Banner plays immediately (muted/silent calls did not consume throttle window)
        configService.Current = new AppConfig
        {
            SoundEnabled = true,
            NotificationMode = NotificationMode.Banner
        };
        Assert.True(player.TryPlayAlertSound());
        Assert.Single(playedPaths);
    }

    [Fact]
    public void AlertSoundPlayer_ThrottlesBurstMentionsWithinCooldownAndPlaysAgainAfterCooldown()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var configService = new FakeConfigService(new AppConfig
        {
            SoundEnabled = true,
            NotificationMode = NotificationMode.Banner
        });

        var playCount = 0;
        using var player = new AlertSoundPlayer(
            configService,
            timeProvider,
            throttleWindow: TimeSpan.FromSeconds(2),
            playAction: _ => playCount++,
            NullLogger<AlertSoundPlayer>.Instance);

        // Simultaneous burst -> plays only once
        Assert.True(player.TryPlayAlertSound());
        Assert.False(player.TryPlayAlertSound());
        Assert.False(player.TryPlayAlertSound());
        Assert.Equal(1, playCount);

        // Still within 2s window
        timeProvider.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.False(player.TryPlayAlertSound());
        Assert.Equal(1, playCount);

        // Cooldown elapsed (2s total) -> plays again
        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(player.TryPlayAlertSound());
        Assert.Equal(2, playCount);
    }

    [Fact]
    public void AlertSoundPlayer_UsesExistingCustomSoundPathAndFallsBackToNullWhenMissing()
    {
        Directory.CreateDirectory(_tempDir);
        var customSoundPath = Path.Combine(_tempDir, "mention.wav");
        File.WriteAllBytes(customSoundPath, [0x52, 0x49, 0x46, 0x46]);

        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var configService = new FakeConfigService(new AppConfig
        {
            SoundEnabled = true,
            CustomSoundPath = customSoundPath,
            NotificationMode = NotificationMode.Banner
        });

        var playedPaths = new List<string?>();
        using var player = new AlertSoundPlayer(
            configService,
            timeProvider,
            throttleWindow: TimeSpan.FromSeconds(2),
            playAction: playedPaths.Add,
            NullLogger<AlertSoundPlayer>.Instance);

        Assert.True(player.TryPlayAlertSound());
        Assert.Equal([customSoundPath], playedPaths);

        // Missing file path falls back to null (default system sound)
        timeProvider.Advance(TimeSpan.FromSeconds(3));
        configService.Current = configService.Current with
        {
            CustomSoundPath = Path.Combine(_tempDir, "does-not-exist.wav")
        };

        Assert.True(player.TryPlayAlertSound());
        Assert.Equal([customSoundPath, null], playedPaths);
    }

    [Fact]
    public void AlertSoundPlayer_UsesExistingCustomMp3SoundPathAndFallsBackToNullWhenMissing()
    {
        Directory.CreateDirectory(_tempDir);
        var customMp3Path = Path.Combine(_tempDir, "mention.mp3");
        File.WriteAllBytes(customMp3Path, [0x49, 0x44, 0x33, 0x03]);

        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        var configService = new FakeConfigService(new AppConfig
        {
            SoundEnabled = true,
            CustomSoundPath = customMp3Path,
            NotificationMode = NotificationMode.Banner
        });

        var playedPaths = new List<string?>();
        using var player = new AlertSoundPlayer(
            configService,
            timeProvider,
            throttleWindow: TimeSpan.FromSeconds(2),
            playAction: playedPaths.Add,
            NullLogger<AlertSoundPlayer>.Instance);

        Assert.True(player.TryPlayAlertSound());
        Assert.Equal([customMp3Path], playedPaths);

        // Missing MP3 file falls back to null (default system sound)
        timeProvider.Advance(TimeSpan.FromSeconds(3));
        configService.Current = configService.Current with
        {
            CustomSoundPath = Path.Combine(_tempDir, "does-not-exist.mp3")
        };

        Assert.True(player.TryPlayAlertSound());
        Assert.Equal([customMp3Path, null], playedPaths);
    }

    [Theory]
    [InlineData(@"C:\sounds\alert.mp3", true)]
    [InlineData(@"C:\sounds\ALERT.MP3", true)]
    [InlineData(@"C:\sounds\alert.wav", false)]
    [InlineData(@"C:\sounds\alert", false)]
    public void AlertSoundPlayer_IsMp3File_DetectsMp3ExtensionCaseInsensitively(string path, bool expected)
    {
        Assert.Equal(expected, AlertSoundPlayer.IsMp3File(path));
    }

    [Fact]
    public void SettingsWindow_SoundFileDialogFilter_IncludesWavAndMp3()
    {
        Assert.Contains("*.wav", Addor.Settings.SettingsWindow.SoundFileDialogFilter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("*.mp3", Addor.Settings.SettingsWindow.SoundFileDialogFilter, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NotificationDispatcher_RoutesDynamicallyAcrossBannerNativeToastAndSilentWithoutRestart()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        using var service = CreateNotificationService(timeProvider, out _);
        var mentions = service.AddMentions([
            CreateNotification("wi:1:comment:1", 1, timeProvider.GetUtcNow())
        ]);

        var configService = new FakeConfigService(new AppConfig
        {
            NotificationMode = NotificationMode.Banner,
            SoundEnabled = true
        });
        var bannerManager = new FakeAlertBannerManager();
        var toastAdapter = new FakeNativeToastAdapter();
        var soundPlayer = new FakeAlertSoundPlayer();

        var dispatcher = new NotificationDispatcher(
            configService,
            bannerManager,
            toastAdapter,
            soundPlayer,
            NullLogger<NotificationDispatcher>.Instance);

        // Empty list does nothing
        dispatcher.Dispatch([]);
        Assert.Empty(bannerManager.ShownBatches);
        Assert.Empty(toastAdapter.ShownBatches);
        Assert.Equal(0, soundPlayer.CallCount);

        // 1. Banner mode
        dispatcher.Dispatch(mentions);
        Assert.Single(bannerManager.ShownBatches);
        Assert.Empty(toastAdapter.ShownBatches);
        Assert.Equal(1, soundPlayer.CallCount);

        // 2. Toggle to NativeToast immediately without restart
        configService.Current = configService.Current with { NotificationMode = NotificationMode.NativeToast };
        dispatcher.Dispatch(mentions);
        Assert.Single(bannerManager.ShownBatches);
        Assert.Single(toastAdapter.ShownBatches);
        Assert.Equal(2, soundPlayer.CallCount);

        // 3. Toggle to Silent -> suppresses both visual popup and sound
        configService.Current = configService.Current with { NotificationMode = NotificationMode.Silent };
        dispatcher.Dispatch(mentions);
        Assert.Single(bannerManager.ShownBatches);
        Assert.Single(toastAdapter.ShownBatches);
        Assert.Equal(2, soundPlayer.CallCount);

        // 4. Toggle back to Banner -> resumes banner + sound
        configService.Current = configService.Current with { NotificationMode = NotificationMode.Banner };
        dispatcher.Dispatch(mentions);
        Assert.Equal(2, bannerManager.ShownBatches.Count);
        Assert.Single(toastAdapter.ShownBatches);
        Assert.Equal(3, soundPlayer.CallCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private NotificationService CreateNotificationService(
        TimeProvider timeProvider,
        out FakeBrowserLauncher browserLauncher)
    {
        Directory.CreateDirectory(_tempDir);
        browserLauncher = new FakeBrowserLauncher();
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        return new NotificationService(
            store,
            browserLauncher,
            timeProvider,
            new InlineUiThreadDispatcher(),
            NullLogger<NotificationService>.Instance);
    }

    private static MentionNotification CreateNotification(
        string id,
        int itemId,
        DateTimeOffset mentionedAtUtc,
        NotificationSourceKind kind = NotificationSourceKind.WorkItem,
        string snippet = "@user please review") => new()
        {
            Id = id,
            SourceKind = kind,
            ItemId = itemId,
            SourceLabel = kind switch
            {
                NotificationSourceKind.WorkItem => "Bug",
                NotificationSourceKind.PullRequest => "Pull Request",
                NotificationSourceKind.PullRequestReviewer => "PR Reviewer",
                _ => "Notification"
            },
            Title = $"Title for {id}",
            Project = "Contoso",
            AuthorDisplayName = "Ada Lovelace",
            Snippet = snippet,
            DeepLinkUrl = $"https://dev.azure.com/contoso/Contoso/_workitems/edit/{itemId}",
            MentionedAtUtc = mentionedAtUtc
        };

    private sealed class FakeConfigService(AppConfig initialConfig) : IConfigService
    {
        public string ConfigFilePath => "config.json";

        public AppConfig Current { get; set; } = initialConfig;

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config)
        {
            var old = Current;
            Current = config;
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(old, config));
            return config;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
    }

    private sealed class FakeAlertBannerManager : IAlertBannerManager
    {
        public List<IReadOnlyList<MentionNotificationViewModel>> ShownBatches { get; } = [];

        public int VisibleCount => 0;

        public int QueuedCount => 0;

        public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions) =>
            ShownBatches.Add(mentions.ToList());

        public void DismissBanner(string mentionId)
        {
        }

        public void DismissAll()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeNativeToastAdapter : INativeToastAdapter
    {
        public List<IReadOnlyList<MentionNotificationViewModel>> ShownBatches { get; } = [];

        public void ShowMentions(IEnumerable<MentionNotificationViewModel> mentions) =>
            ShownBatches.Add(mentions.ToList());

        public bool HandleActivation(string? arguments) => false;

        public void Dispose()
        {
        }
    }

    private sealed class FakeAlertSoundPlayer : IAlertSoundPlayer
    {
        public int CallCount { get; private set; }

        public bool TryPlayAlertSound()
        {
            CallCount++;
            return true;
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

    private sealed class InlineUiThreadDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow = initialUtcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, _utcNow + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue(_utcNow);
            }
        }

        private sealed class FakeTimer(
            FakeTimeProvider owner,
            TimerCallback callback,
            object? state,
            DateTimeOffset? triggerAt) : ITimer
        {
            private DateTimeOffset? _triggerAt = triggerAt;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _triggerAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : owner.GetUtcNow() + dueTime;
                return true;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _triggerAt is not { } target || now < target)
                {
                    return;
                }

                _triggerAt = null;
                callback(state);
            }

            public void Dispose()
            {
                _disposed = true;
                _triggerAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
