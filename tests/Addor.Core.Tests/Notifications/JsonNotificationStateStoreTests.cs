using System.Text.Json;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Notifications;

public sealed class JsonNotificationStateStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-notif-store-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "notifications-state.json");

    [Fact]
    public void AppPaths_ExposesDefaultNotificationStateFilePath()
    {
        Assert.EndsWith(
            Path.Combine("addor", "notifications-state.json"),
            AppPaths.DefaultNotificationStateFilePath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_WhenFileMissing_ReturnsEmptyAndDoesNotCreateFileOrDirectory()
    {
        var store = new JsonNotificationStateStore(StatePath);

        var loaded = store.Load();

        Assert.Empty(loaded);
        Assert.False(File.Exists(StatePath));
        Assert.False(Directory.Exists(_tempDir));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsAllPropertiesAtomicallyWithSchemaVersion1()
    {
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var t0 = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        var entries = new List<NotificationStateEntry>
        {
            new()
            {
                Id = "wi:42:comment:7",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = 42,
                SourceLabel = "Bug",
                Title = "Fix tray icon",
                Project = "Platform",
                AuthorDisplayName = "Ada Lovelace",
                Snippet = "@dev please take a look",
                FullMessage = "@dev please take a look\n\nLine 2\nLine 3",
                DeepLinkUrl = "https://dev.azure.com/contoso/Platform/_workitems/edit/42",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0.AddMinutes(1),
                IsOpened = true,
                IsRead = true,
                OpenedAtUtc = t0.AddMinutes(2),
                DismissedAtUtc = t0.AddMinutes(2),
                SnoozedUntilUtc = null
            },
            new()
            {
                Id = "pr:repo1:99:reviewer:abc",
                SourceKind = NotificationSourceKind.PullRequestReviewer,
                ItemId = 99,
                SourceLabel = "PR Reviewer",
                Title = "Add notification center",
                Project = "Web",
                AuthorDisplayName = "Grace Hopper",
                Snippet = "Assigned as required reviewer",
                DeepLinkUrl = "https://dev.azure.com/contoso/Web/_git/app/pullrequest/99",
                MentionedAtUtc = t0.AddMinutes(-10),
                ReceivedAtUtc = t0,
                IsOpened = false,
                IsRead = false,
                OpenedAtUtc = null,
                DismissedAtUtc = t0.AddMinutes(3),
                SnoozedUntilUtc = t0.AddMinutes(30)
            }
        };

        store.Save(entries);

        Assert.True(File.Exists(StatePath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        using (var doc = JsonDocument.Parse(File.ReadAllText(StatePath)))
        {
            Assert.Equal(JsonNotificationStateStore.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("entries").GetArrayLength());
        }

        var reloaded = new JsonNotificationStateStore(StatePath).Load();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal(entries[0], reloaded[0]);
        Assert.Equal(entries[1], reloaded[1]);
    }

    [Fact]
    public void Save_EnforcesBoundedRetention_KeepingNewestEntries()
    {
        var store = new JsonNotificationStateStore(StatePath);
        var baseTime = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

        var entries = Enumerable.Range(1, 215)
            .Select(i => new NotificationStateEntry
            {
                Id = $"wi:{i}:comment:1",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = i,
                SourceLabel = "Task",
                Title = $"Item {i}",
                MentionedAtUtc = baseTime.AddMinutes(i),
                ReceivedAtUtc = baseTime.AddMinutes(i)
            })
            .ToList();

        store.Save(entries);
        var reloaded = store.Load();

        Assert.Equal(JsonNotificationStateStore.DefaultMaxRetainedEntries, reloaded.Count);
        Assert.DoesNotContain(reloaded, e => e.ItemId <= 15);
        Assert.Contains(reloaded, e => e.ItemId == 16);
        Assert.Contains(reloaded, e => e.ItemId == 215);
        Assert.Equal(215, reloaded[0].ItemId);
    }

    [Fact]
    public void Save_DeduplicatesCaseInsensitivelyAndSkipsBlankIds()
    {
        var store = new JsonNotificationStateStore(StatePath);
        var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

        store.Save(
        [
            new NotificationStateEntry
            {
                Id = "  WI:10:Comment:1  ",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = 10,
                SourceLabel = "Bug",
                Title = "First",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0
            },
            new NotificationStateEntry
            {
                Id = "wi:10:comment:1",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = 10,
                SourceLabel = "Bug",
                Title = "Duplicate",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0
            },
            new NotificationStateEntry
            {
                Id = "   ",
                SourceKind = NotificationSourceKind.WorkItem,
                ItemId = 11,
                SourceLabel = "Bug",
                Title = "Invalid",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0
            }
        ]);

        var loaded = store.Load();
        var item = Assert.Single(loaded);
        Assert.Equal("WI:10:Comment:1", item.Id);
        Assert.Equal("First", item.Title);
    }

    [Fact]
    public void Load_LegacySchemaVersion1WithoutFullMessage_DeserializesWithNullFullMessage()
    {
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "entries": [
                {
                  "id": "wi:42:comment:7",
                  "sourceKind": "WorkItem",
                  "itemId": 42,
                  "sourceLabel": "Bug",
                  "title": "Legacy notification",
                  "project": "Platform",
                  "authorDisplayName": "Ada Lovelace",
                  "snippet": "@dev please take a look",
                  "deepLinkUrl": "https://dev.azure.com/contoso/Platform/_workitems/edit/42",
                  "mentionedAtUtc": "2026-12-07T12:00:00+00:00",
                  "receivedAtUtc": "2026-12-07T12:01:00+00:00",
                  "isOpened": false,
                  "isRead": false
                }
              ]
            }
            """;

        File.WriteAllText(StatePath, legacyJson);

        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var loaded = store.Load();

        var entry = Assert.Single(loaded);
        Assert.Equal("wi:42:comment:7", entry.Id);
        Assert.Equal("@dev please take a look", entry.Snippet);
        Assert.Null(entry.FullMessage);
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("null")]
    [InlineData("{\"schemaVersion\": 999, \"entries\": []}")]
    [InlineData("{\"schemaVersion\": 0, \"entries\": []}")]
    [InlineData("{\"schemaVersion\": 1}")]
    public void Load_WhenFileIsCorruptOrInvalid_BacksUpFileAndReturnsEmpty(string content)
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(StatePath, content);

        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var loaded = store.Load();

        Assert.Empty(loaded);
        Assert.False(File.Exists(StatePath));

        var backups = Directory.GetFiles(_tempDir, "notifications-state.json.corrupt.*.bak");
        Assert.Single(backups);
        Assert.Equal(content, File.ReadAllText(backups[0]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("/relative/path")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("javascript:alert(1)")]
    public void ShellBrowserLauncher_RejectsInvalidOrNonHttpUrls(string url)
    {
        var launcher = new ShellBrowserLauncher(NullLogger<ShellBrowserLauncher>.Instance);

        var launched = launcher.TryOpenUrl(url);

        Assert.False(launched);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsArchivedAtUtc_AndDefaultsMissingToUnarchived()
    {
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var t0 = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

        var archivedEntry = new NotificationStateEntry
        {
            Id = "wi:10:comment:1",
            SourceKind = NotificationSourceKind.WorkItem,
            ItemId = 10,
            SourceLabel = "Bug",
            Title = "Archived item",
            MentionedAtUtc = t0,
            ReceivedAtUtc = t0,
            ArchivedAtUtc = t0.AddMinutes(5)
        };

        store.Save([archivedEntry]);

        var reloaded = store.Load();
        Assert.Single(reloaded);
        Assert.Equal(t0.AddMinutes(5), reloaded[0].ArchivedAtUtc);
        Assert.True(reloaded[0].IsArchived);

        // Legacy JSON without archivedAtUtc property loads cleanly as unarchived.
        var legacyJson = """
            {
              "schemaVersion": 1,
              "entries": [
                {
                  "id": "wi:11:comment:1",
                  "sourceKind": "WorkItem",
                  "itemId": 11,
                  "sourceLabel": "Bug",
                  "title": "Legacy item",
                  "mentionedAtUtc": "2026-12-14T10:00:00Z",
                  "receivedAtUtc": "2026-12-14T10:00:00Z",
                  "isOpened": false,
                  "isRead": false
                }
              ]
            }
            """;
        File.WriteAllText(StatePath, legacyJson);

        var legacyLoaded = store.Load();
        Assert.Single(legacyLoaded);
        Assert.Null(legacyLoaded[0].ArchivedAtUtc);
        Assert.False(legacyLoaded[0].IsArchived);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPriority_AndDefaultsMissingLegacyPriorityToUnknown()
    {
        var store = new JsonNotificationStateStore(StatePath, logger: NullLogger<JsonNotificationStateStore>.Instance);
        var t0 = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

        var entries = new List<NotificationStateEntry>
        {
            new()
            {
                Id = "pr:10:comment:1",
                SourceKind = NotificationSourceKind.PullRequest,
                TriageCategory = NotificationTriageCategory.Ai,
                Priority = NotificationPriority.P2,
                ItemId = 10,
                SourceLabel = "PR",
                Title = "Minor typo",
                MentionedAtUtc = t0,
                ReceivedAtUtc = t0
            },
            new()
            {
                Id = "wi:11:comment:1",
                SourceKind = NotificationSourceKind.WorkItem,
                TriageCategory = NotificationTriageCategory.H00man,
                Priority = NotificationPriority.P0,
                ItemId = 11,
                SourceLabel = "Bug",
                Title = "Critical prod outage",
                MentionedAtUtc = t0.AddMinutes(-1),
                ReceivedAtUtc = t0
            }
        };

        store.Save(entries);

        var json = File.ReadAllText(StatePath);
        Assert.Contains("\"priority\": \"P2\"", json, StringComparison.Ordinal);
        Assert.Contains("\"priority\": \"P0\"", json, StringComparison.Ordinal);

        var reloaded = store.Load();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal(NotificationPriority.P2, reloaded[0].Priority);
        Assert.Equal(NotificationPriority.P0, reloaded[1].Priority);

        const string legacyJsonWithoutPriority = """
            {
              "schemaVersion": 1,
              "entries": [
                {
                  "id": "wi:99:comment:1",
                  "sourceKind": "WorkItem",
                  "triageCategory": "H00man",
                  "itemId": 99,
                  "sourceLabel": "Bug",
                  "title": "Legacy entry without priority",
                  "mentionedAtUtc": "2026-12-16T10:00:00Z",
                  "receivedAtUtc": "2026-12-16T10:00:00Z",
                  "isOpened": false,
                  "isRead": false
                }
              ]
            }
            """;
        File.WriteAllText(StatePath, legacyJsonWithoutPriority);

        var legacyLoaded = store.Load();
        var legacyEntry = Assert.Single(legacyLoaded);
        Assert.Equal(NotificationPriority.Unknown, legacyEntry.Priority);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
