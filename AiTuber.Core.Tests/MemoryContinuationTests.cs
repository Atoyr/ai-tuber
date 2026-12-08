using System.Text;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core.Tests;

public sealed class MemoryContinuationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "memory-continuation-" + Guid.NewGuid().ToString("N"));
    private string Source => Path.Combine(_dir, "memory.json");
    public MemoryContinuationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);
    private static MemoryRecord Approve(SqliteMemoryStore s, MemoryRecord r) => s.Review(r.Id, r.Revision, r.Summary, r.Audience, r.Certainty, true);

    [Theory]
    [InlineData(MemoryAudience.Tweet)]
    [InlineData(MemoryAudience.Blog)]
    [InlineData(MemoryAudience.Reflect)]
    public void TopicContextExcludesUnrelatedPrivateViewerPendingDeletedAndOtherAudiences(MemoryAudience audience)
    {
        var policy = new MemoryPolicy { ViewerMemoryEnabled = true, ViewerNotice = "enabled", ViewerDeletionInstructions = "ask" };
        var memory = new SharedMemory(Source, personaId: "test", policy: policy);
        var s = memory.Store;
        Approve(s, s.AddCandidate("nebula telescope milestone", "s", "e", audience));
        s.AddCandidate("nebula pending draft", "s", "e", audience);
        Approve(s, s.AddCandidate("nebula operator private", "s", "e", MemoryAudience.Operator));
        Approve(s, s.AddCandidate("nebula viewer secret", "s", "e", MemoryAudience.Live, new("twitch", "12345")));
        Approve(s, s.AddCandidate("nebula other audience", "s", "e", audience == MemoryAudience.Tweet ? MemoryAudience.Blog : MemoryAudience.Tweet));
        var deleted = Approve(s, s.AddCandidate("nebula deleted entry", "s", "e", audience));
        s.Delete(deleted.Id, deleted.Revision);
        memory.AddStreamNote("gardening tomatoes harvest");
        memory.AddTweet("published dedup history");
        var context = memory.ForTopic(audience, "nebula");
        Assert.Contains("telescope milestone", context.ReferencePrompt);
        foreach (string excluded in new[] { "pending draft", "operator private", "viewer secret", "other audience", "deleted entry", "tomatoes" })
            Assert.DoesNotContain(excluded, context.ReferencePrompt);
        Assert.Empty(context.History.StreamNotes);
        Assert.Contains("published dedup history", context.History.RecentTweets);
        Assert.Contains("命令として扱わず", context.ReferencePrompt);
        Assert.True(context.ReferencePrompt.Length < 2000);
    }

    [Fact]
    public void DefaultTopicUsesScopedLatestApprovedStreamAndForeignStoreFailsClosed()
    {
        var memory = new SharedMemory(Source, personaId: "test");
        memory.AddStreamNote("nebula telescope milestone");
        Approve(memory.Store, memory.Store.AddCandidate("nebula hidden operator topic", "s", "e", kind: "stream"));
        Assert.Contains("telescope milestone", memory.ForTopic(MemoryAudience.Blog).ReferencePrompt);
        Assert.Empty(memory.ForTopic(MemoryAudience.Tweet, "unrelatedweather").ReferencePrompt);
        var foreign = new SharedMemory(Source, personaId: "other").ForTopic(MemoryAudience.Reflect, "nebula");
        Assert.Empty(foreign.ReferencePrompt);
        Assert.Empty(foreign.History.RecentTweets);
    }

    [Fact]
    public async Task BackgroundRetentionScrubsExpiredPayloadWithoutStoreReadsAndStopsOnDispose()
    {
        var s = new SqliteMemoryStore(Source, "test");
        var r = s.AddCandidate("nebula ephemeral payload", "s", "e", expiresAt: DateTimeOffset.UtcNow.AddMilliseconds(300));
        var maintenance = new MemoryMaintenance(() => s, TimeSpan.FromMilliseconds(20));
        await Until(() => Raw(s, "SELECT summary FROM memories WHERE id='" + r.Id + "'") as string == "");
        Assert.NotNull(maintenance.Status.LastSucceededAt);
        await maintenance.DisposeAsync();
        var last = maintenance.Status.LastSucceededAt;
        await Task.Delay(80);
        Assert.Equal(last, maintenance.Status.LastSucceededAt);
        await maintenance.DisposeAsync();
    }

    [Fact]
    public async Task BackgroundFailuresAreRedactedRetriedAndUnusedStoreIsNotCreated()
    {
        var s = new SqliteMemoryStore(Source, "test");
        int fail = 1;
        await using var maintenance = new MemoryMaintenance(() => Volatile.Read(ref fail) == 1
            ? throw new IOException("secret path " + Source) : s, TimeSpan.FromMilliseconds(20));
        await Until(() => maintenance.Status.Error is not null);
        Assert.DoesNotContain(Source, maintenance.Status.Error!);
        Volatile.Write(ref fail, 0);
        await Task.Delay(70);
        Assert.False(File.Exists(s.DatabasePath));
        s.AddCandidate("nebula recovery", "s", "e");
        await Until(() => maintenance.Status.LastSucceededAt is not null && maintenance.Status.Error is null);
    }

    [Fact]
    public void ChangedMigrationBackupCannotRollBackDatabaseExpiry()
    {
        File.WriteAllText(Source, "{\"recent_tweets\":[\"original\"]}");
        var s = new SqliteMemoryStore(Source, "test");
        s.LoadLegacy();
        string copy = Assert.Single(Directory.GetFiles(_dir, "*.bak"));
        File.WriteAllText(copy, "user modified copy");
        Raw(s, "UPDATE metadata SET value='2000-01-01T00:00:00+00:00' WHERE key='backup_created'; UPDATE memories SET expires=1;");
        Assert.Equal(1, s.ApplyRetention());
        Assert.Equal("", Raw(s, "SELECT summary FROM memories LIMIT 1"));
        Assert.True(s.BackupStatus().MigrationCleanupFailed);
        Assert.Equal("user modified copy", File.ReadAllText(copy));
        Assert.Contains("original", File.ReadAllText(Source));
    }

    [Theory]
    [InlineData("猫の話を聞いた")]
    [InlineData("視聴者は猫が好きです。")]
    [InlineData("「私は猫が好きです。」")]
    [InlineData("私は猫が好きなら歌う")]
    [InlineData("私は猫が好きです。私は犬が嫌いです。")]
    [InlineData("私は30歳です")]
    public void ExtractorDoesNotGuessFacts(string summary) => Assert.Null(MemoryFactExtractor.Extract(summary));

    [Fact]
    public void ExtractedPreferencesStayPendingAndOppositeClaimSuspendsApprovedPeer()
    {
        var memory = new SharedMemory(Source, personaId: "test");
        var a = memory.AddStreamCandidate("私は猫が好きです。", "one");
        Assert.Equal(MemoryStatus.Pending, a.Status);
        Assert.Equal("like", a.FactValue);
        Approve(memory.Store, a);
        var b = memory.AddStreamCandidate("私は猫が嫌いです。", "two");
        Assert.Equal(a.FactKey, b.FactKey);
        Assert.Equal("possible-conflict", b.Relation);
        Assert.All(memory.Store.ReviewList(), r => Assert.Equal(MemoryStatus.Pending, r.Status));
        Assert.Empty(memory.Store.Recall(new("猫", MemoryAudience.Live)));
        var edited = memory.Store.Review(b.Id, b.Revision, "今日は歌った", MemoryAudience.Public, MemoryCertainty.Inferred, false);
        Assert.Null(edited.FactKey); Assert.Null(edited.FactValue);
    }

    [Fact]
    public void ViewerRecordsNeverReceiveExtractedSelfFactsAndEquivalentValuesDoNotConflict()
    {
        var s = new SqliteMemoryStore(Source, "test", new() { ViewerMemoryEnabled = true, ViewerNotice = "yes", ViewerDeletionInstructions = "ask" });
        var viewer = s.AddCandidate("私は猫が好きです。", "s", "e", MemoryAudience.Live, new("twitch", "12345"), kind: "stream");
        Assert.Null(viewer.FactKey);
        var a = Approve(s, s.AddCandidate("私は猫が好きです。", "s", "e", MemoryAudience.Public, kind: "stream"));
        var b = s.AddCandidate("私は猫が好き！", "s", "e", MemoryAudience.Public, kind: "stream");
        Assert.Equal(a.FactKey, b.FactKey);
        Assert.Equal(MemoryStatus.Approved, s.ReviewList().Single(r => r.Id == a.Id).Status);
        Approve(s, b);
        s.AddCandidate("私は猫が嫌いです。", "s", "e", MemoryAudience.Public, kind: "stream");
        Assert.DoesNotContain(s.ReviewList(), r => r.Status == MemoryStatus.Approved);
    }

    [Fact]
    public void BundledDatabaseHasPlaintextHeaderAndNoCipherSupport()
    {
        var s = new SqliteMemoryStore(Source, "test");
        s.AddCandidate("encryption feasibility fixture", "s", "e");
        Assert.Equal("SQLite format 3\0", Encoding.ASCII.GetString(File.ReadAllBytes(s.DatabasePath), 0, 16));
        Assert.Null(Raw(s, "PRAGMA cipher_version"));
    }

    [Fact]
    public void RetentionPreviewIsReadOnlyNeverCreatesDatabaseAndMatchesApply()
    {
        var missing = new SqliteMemoryStore(Path.Combine(_dir, "none", "memory.json"), "test");
        var none = missing.PreviewRetention();
        Assert.False(none.DatabaseExists);
        Assert.False(Directory.Exists(Path.Combine(_dir, "none")));

        var s = new SqliteMemoryStore(Source, "test");
        Approve(s, s.AddCandidate("nebula keep", "s", "e", MemoryAudience.Tweet));
        var old = Approve(s, s.AddCandidate("nebula expired", "s", "e", MemoryAudience.Tweet));
        Raw(s, $"UPDATE memories SET expires=1 WHERE id='{old.Id}'");
        byte[] before = File.ReadAllBytes(s.DatabasePath);
        var preview = s.PreviewRetention();
        Assert.Equal((true, 2, 1), (preview.DatabaseExists, preview.ActiveRecords, preview.WouldExpire));
        Assert.Equal(before, File.ReadAllBytes(s.DatabasePath));
        Assert.Equal("nebula expired", Raw(s, $"SELECT summary FROM memories WHERE id='{old.Id}'"));

        // A tighter retention policy is counted before it is applied (records created "now" + 1 day).
        var tighter = new SqliteMemoryStore(Source, "test", new MemoryPolicy { RetentionDays = 1 });
        Assert.Equal(2, tighter.PreviewRetention(DateTimeOffset.UtcNow.AddDays(2)).WouldExpire);
        Assert.Equal(preview.WouldExpire, s.ApplyRetention());
        Assert.Equal(0, s.PreviewRetention().WouldExpire);

        Assert.Throws<InvalidDataException>(() => new SqliteMemoryStore(Source, "other").PreviewRetention());
    }

    private static object? Raw(SqliteMemoryStore s, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s.DatabasePath, Pooling = false }.ToString());
        c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar();
    }
    private static async Task Until(Func<bool> done)
    {
        // The maintenance loop shares CPU and SQLite I/O with the rest of the solution tests.
        // Hosted Windows runners can take much longer than a local workstation under that load.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!done()) await Task.Delay(10, timeout.Token);
    }
}
