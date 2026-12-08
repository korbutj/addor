using System.Text.Json;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class WorkItemMentionAndStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-mention-store-tests-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_tempDir, "seen-mentions.json");

    [Fact]
    public void CreateMentionKey_FormatsDeterministicallyAndValidatesPositiveIds()
    {
        var key = WorkItemMention.CreateMentionKey(1234, 56);
        Assert.Equal("wi:1234:comment:56", key);
        Assert.Equal(key, WorkItemMention.CreateMentionKey(1234, 56));

        Assert.Throws<ArgumentOutOfRangeException>(() => WorkItemMention.CreateMentionKey(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkItemMention.CreateMentionKey(-5, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkItemMention.CreateMentionKey(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkItemMention.CreateMentionKey(1, -2));
    }

    [Fact]
    public void WorkItemMention_RecordSupportsValueEqualityAndAllProperties()
    {
        var mentionedAt = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var first = new WorkItemMention
        {
            MentionKey = WorkItemMention.CreateMentionKey(42, 7),
            WorkItemId = 42,
            WorkItemType = "Bug",
            Title = "Fix tray tooltip truncation",
            Project = "Platform",
            CommentId = 7,
            AuthorDisplayName = "Ada Lovelace",
            AuthorUniqueName = "ada@contoso.com",
            MentionedAt = mentionedAt,
            Snippet = "@Jaroslaw please check the stack trace",
            DeepLinkUrl = "https://dev.azure.com/contoso/Platform/_workitems/edit/42"
        };

        var second = first with { };
        var modified = first with { CommentId = 8, MentionKey = WorkItemMention.CreateMentionKey(42, 8) };

        Assert.Equal(first, second);
        Assert.NotEqual(first, modified);
        Assert.Equal("wi:42:comment:7", first.MentionKey);
        Assert.Equal("Platform", first.Project);
        Assert.Equal("ada@contoso.com", first.AuthorUniqueName);
    }

    [Fact]
    public void FirstRun_WhenStateFileMissing_IsNotInitializedAndDoesNotCreateFileOnRead()
    {
        var store = new JsonSeenMentionStore(StatePath);

        Assert.False(store.IsInitialized);
        Assert.Equal(0, store.Count);
        Assert.False(store.IsSeen("wi:10:comment:1"));
        Assert.Equal(["wi:10:comment:1"], store.FilterUnseen(["wi:10:comment:1"]));
        Assert.False(File.Exists(StatePath));
        Assert.False(Directory.Exists(_tempDir));
    }

    [Fact]
    public void MarkInitialized_PersistsInitializedEmptyStateDistinctFromFirstLaunch()
    {
        var store = new JsonSeenMentionStore(StatePath);

        store.MarkInitialized();

        Assert.True(store.IsInitialized);
        Assert.Equal(0, store.Count);
        Assert.True(File.Exists(StatePath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        var reloaded = new JsonSeenMentionStore(StatePath);
        Assert.True(reloaded.IsInitialized);
        Assert.Equal(0, reloaded.Count);
    }

    [Fact]
    public void MarkSeen_PersistsAtomicallyAndReloadsAcrossInstances()
    {
        var timeProvider = new StubTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(StatePath, timeProvider);

        Assert.True(store.MarkSeen("wi:100:comment:1"));
        var batchAdded = store.MarkSeen(["wi:100:comment:2", "wi:101:comment:3"]);

        Assert.Equal(2, batchAdded);
        Assert.True(store.IsInitialized);
        Assert.Equal(3, store.Count);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        using (var doc = JsonDocument.Parse(File.ReadAllText(StatePath)))
        {
            Assert.Equal(JsonSeenMentionStore.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("initialized").GetBoolean());
            Assert.Equal(3, doc.RootElement.GetProperty("entries").GetArrayLength());
        }

        var reloaded = new JsonSeenMentionStore(StatePath, timeProvider);
        Assert.True(reloaded.IsInitialized);
        Assert.Equal(3, reloaded.Count);
        Assert.True(reloaded.IsSeen("wi:100:comment:1"));
        Assert.True(reloaded.IsSeen("wi:100:comment:2"));
        Assert.True(reloaded.IsSeen("wi:101:comment:3"));
    }

    [Fact]
    public void Deduplication_IsCaseInsensitiveAndPreservesFirstSeenOrderInFilterUnseen()
    {
        var store = new JsonSeenMentionStore(StatePath);
        Assert.Throws<ArgumentException>(() => store.MarkSeen("   "));

        Assert.True(store.MarkSeen("WI:10:Comment:1"));
        Assert.False(store.MarkSeen("wi:10:comment:1"));
        Assert.True(store.IsSeen("wi:10:COMMENT:1"));
        Assert.False(store.IsSeen("   "));

        var batchAdded = store.MarkSeen(["wi:10:comment:1", " ", "wi:20:comment:2", "WI:20:COMMENT:2"]);
        Assert.Equal(1, batchAdded);
        Assert.Equal(2, store.Count);

        var unseen = store.FilterUnseen([
            "",
            "wi:10:comment:1",
            "wi:30:comment:3",
            "WI:20:COMMENT:2",
            "wi:40:comment:4",
            "WI:30:COMMENT:3",
            "wi:50:comment:5"
        ]);

        Assert.Equal(["wi:30:comment:3", "wi:40:comment:4", "wi:50:comment:5"], unseen);
    }

    [Fact]
    public void BoundedRetentionByCount_EvictsOldestEntriesAndPersistsNewest()
    {
        var timeProvider = new StubTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(StatePath, timeProvider, maxRetainedEntries: 3);

        store.MarkSeen("wi:1:comment:1");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        store.MarkSeen("wi:2:comment:2");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        store.MarkSeen("wi:3:comment:3");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        store.MarkSeen("wi:4:comment:4");
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        store.MarkSeen("wi:5:comment:5");

        Assert.Equal(3, store.Count);
        Assert.False(store.IsSeen("wi:1:comment:1"));
        Assert.False(store.IsSeen("wi:2:comment:2"));
        Assert.True(store.IsSeen("wi:3:comment:3"));
        Assert.True(store.IsSeen("wi:4:comment:4"));
        Assert.True(store.IsSeen("wi:5:comment:5"));

        var reloaded = new JsonSeenMentionStore(StatePath, timeProvider, maxRetainedEntries: 3);
        Assert.Equal(3, reloaded.Count);
        Assert.False(reloaded.IsSeen("wi:1:comment:1"));
        Assert.False(reloaded.IsSeen("wi:2:comment:2"));
        Assert.True(reloaded.IsSeen("wi:3:comment:3"));
        Assert.True(reloaded.IsSeen("wi:4:comment:4"));
        Assert.True(reloaded.IsSeen("wi:5:comment:5"));
    }

    [Fact]
    public void BoundedRetentionByAge_PrunesExpiredEntriesWhenTimeAdvances()
    {
        var timeProvider = new StubTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new JsonSeenMentionStore(
            StatePath,
            timeProvider,
            maxRetainedEntries: 100,
            maxRetentionAge: TimeSpan.FromDays(7));

        store.MarkSeen("wi:1:comment:1");
        timeProvider.Advance(TimeSpan.FromDays(5));
        store.MarkSeen("wi:2:comment:2");

        // At +8 days from start: entry 1 is 8 days old (> 7d, expired), entry 2 is 3 days old (retained).
        timeProvider.Advance(TimeSpan.FromDays(3));

        Assert.False(store.IsSeen("wi:1:comment:1"));
        Assert.True(store.IsSeen("wi:2:comment:2"));
        Assert.Equal(1, store.Count);

        store.MarkSeen("wi:3:comment:3");
        var reloaded = new JsonSeenMentionStore(
            StatePath,
            timeProvider,
            maxRetainedEntries: 100,
            maxRetentionAge: TimeSpan.FromDays(7));
        Assert.Equal(2, reloaded.Count);
        Assert.False(reloaded.IsSeen("wi:1:comment:1"));
        Assert.True(reloaded.IsSeen("wi:2:comment:2"));
        Assert.True(reloaded.IsSeen("wi:3:comment:3"));
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("null")]
    [InlineData("""{"schemaVersion": 999, "initialized": true, "entries": []}""")]
    [InlineData("""{"schemaVersion": 1, "initialized": true}""")]
    public void Load_WhenStateFileCorruptOrUnsupported_BacksUpFileAndResetsToUninitialized(string rawContents)
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(StatePath, rawContents);

        var store = new JsonSeenMentionStore(StatePath);

        Assert.False(store.IsInitialized);
        Assert.Equal(0, store.Count);
        Assert.False(File.Exists(StatePath));

        var backups = Directory.GetFiles(_tempDir, "seen-mentions.json.corrupt.*.bak");
        var backup = Assert.Single(backups);
        Assert.Equal(rawContents, File.ReadAllText(backup));

        // Subsequent writes succeed cleanly after recovery.
        Assert.True(store.MarkSeen("wi:77:comment:9"));
        Assert.True(store.IsInitialized);
        Assert.True(File.Exists(StatePath));
        Assert.True(new JsonSeenMentionStore(StatePath).IsSeen("wi:77:comment:9"));
    }

    [Fact]
    public void Load_WhenFileDeletedExternally_ResetsInMemoryStateToUninitialized()
    {
        var store = new JsonSeenMentionStore(StatePath);
        store.MarkSeen("wi:9:comment:1");
        Assert.True(store.IsInitialized);
        Assert.Equal(1, store.Count);

        File.Delete(StatePath);
        store.Load();

        Assert.False(store.IsInitialized);
        Assert.Equal(0, store.Count);
        Assert.False(store.IsSeen("wi:9:comment:1"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
