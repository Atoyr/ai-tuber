using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core.Tests;

public sealed class MemorySnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-snapshots-" + Guid.NewGuid().ToString("N"));
    private SqliteMemoryStore Store(MemoryPolicy? policy = null) => new(Path.Combine(_dir, "source", "memory.json"), "test", policy);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
    private static MemoryRecord Approved(SqliteMemoryStore store, string text)
    {
        var row = store.AddCandidate(text, "session", "event", MemoryAudience.Live);
        return store.Review(row.Id, row.Revision, row.Summary, row.Audience, row.Certainty, true);
    }
    private string Manifest(SqliteMemoryStore store, MemorySnapshot snapshot) => Path.Combine(store.SnapshotDirectory, snapshot.Id + ".snapshot.json");

    [Fact]
    public void SnapshotRestoresExactRecordsIntoNewDirectoryWithNoAutomaticRecall()
    {
        var store = Store();
        var row = Approved(store, "nebula telescope");
        var snapshot = store.CreateSnapshot();
        Assert.Single(store.ListSnapshots());
        byte[] original = File.ReadAllBytes(store.DatabasePath);
        string legacy = Path.Combine(_dir, "recovered", "memory.json");
        string recovered = SqliteMemoryStore.RestoreSnapshot(Manifest(store, snapshot), legacy, "test");
        Assert.Equal(Path.ChangeExtension(legacy, ".sqlite3"), recovered);
        var restored = new SqliteMemoryStore(legacy, "test");
        var actual = Assert.Single(restored.ReviewList());
        Assert.Equal(row.Id, actual.Id);
        Assert.Equal(row.Summary, actual.Summary);
        Assert.Equal(MemoryStatus.Pending, actual.Status);
        Assert.Equal(MemoryAudience.Operator, actual.Audience);
        Assert.Empty(restored.Recall(new("nebula", MemoryAudience.Live)));
        Assert.Empty(restored.ListSnapshots());
        Assert.Equal(original, File.ReadAllBytes(store.DatabasePath));
        Assert.Throws<IOException>(() => SqliteMemoryStore.RestoreSnapshot(Manifest(store, snapshot), legacy, "test"));
        Assert.Equal(actual, restored.ReviewList().Single());
    }

    [Fact]
    public void DeletionPurgesOnlyRegisteredUnchangedSnapshotsAndNeverUserFiles()
    {
        var store = Store();
        var row = Approved(store, "nebula private detail");
        var snapshot = store.CreateSnapshot();
        string userCopy = Path.Combine(store.SnapshotDirectory, "user-owned.sqlite3");
        File.WriteAllText(userCopy, "user file");
        store.Delete(row.Id, row.Revision);
        Assert.Empty(store.ListSnapshots());
        Assert.False(File.Exists(Manifest(store, snapshot)));
        Assert.Equal("user file", File.ReadAllText(userCopy));
        Assert.Empty(store.Recall(new("nebula", MemoryAudience.Live)));
    }

    [Fact]
    public void ChangedCopyIsPreservedAndReportedWhileAuthoritativeDeletionStillSucceeds()
    {
        var store = Store();
        var row = Approved(store, "nebula private detail");
        var snapshot = store.CreateSnapshot();
        string path = Path.Combine(store.SnapshotDirectory, snapshot.Id + ".sqlite3");
        File.AppendAllText(path, "operator change");
        store.Delete(row.Id, row.Revision);
        Assert.Equal(MemoryStatus.Deleted, store.ReviewList().Single().Status);
        Assert.EndsWith("operator change", File.ReadAllText(path));
        Assert.Equal(1, store.BackupStatus().InvalidatedCopies);
        Assert.Throws<InvalidDataException>(() => SqliteMemoryStore.RestoreSnapshot(Manifest(store, snapshot), Path.Combine(_dir, "restore", "memory.json"), "test"));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("hash")]
    [InlineData("schema")]
    public void RestoreRejectsForeignModifiedOrUnknownSchemaWithoutCreatingTarget(string damage)
    {
        var store = Store(); Approved(store, "nebula");
        var snapshot = store.CreateSnapshot();
        string manifest = Manifest(store, snapshot);
        if (damage == "hash") File.AppendAllText(Path.Combine(store.SnapshotDirectory, snapshot.Id + ".sqlite3"), "damage");
        if (damage == "schema")
        {
            string path = Path.Combine(store.SnapshotDirectory, snapshot.Id + ".sqlite3");
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version=99"; cmd.ExecuteNonQuery();
            }
            using var stream = File.OpenRead(path);
            snapshot = snapshot with { Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) };
            File.WriteAllText(manifest, JsonSerializer.Serialize(snapshot));
        }
        string target = Path.Combine(_dir, "rejected", "memory.json");
        Assert.Throws<InvalidDataException>(() => SqliteMemoryStore.RestoreSnapshot(manifest, target, damage == "owner" ? "other" : "test"));
        Assert.False(Directory.Exists(Path.GetDirectoryName(target)));
    }

    [Fact]
    public void AutomaticSnapshotsAreOptInRateLimitedAndInvalidatedByReviewOrRetention()
    {
        var store = Store(); var row = Approved(store, "nebula");
        Assert.Empty(store.ListSnapshots());
        store = Store(new MemoryPolicy { SnapshotIntervalHours = 24 });
        Assert.Empty(store.ListSnapshots()); // inspection never triggers maintenance
        store.ApplyRetention();
        Assert.Single(store.ListSnapshots());
        Assert.Single(store.ListSnapshots());
        store.Review(row.Id, row.Revision, "nebula edited", MemoryAudience.Operator, row.Certainty, false);
        Assert.Empty(store.ListSnapshots());
        var snapshot = store.CreateSnapshot();
        store.ApplyRetention(DateTimeOffset.UtcNow.AddDays(100));
        Assert.False(File.Exists(Manifest(store, snapshot)));
        Assert.Equal(MemoryStatus.Deleted, store.ReviewList().Single().Status);
    }

    [Fact]
    public void BackupFailureDoesNotPreventDeletionAndIsVisible()
    {
        var store = Store(); var row = Approved(store, "nebula");
        File.WriteAllText(store.SnapshotDirectory, "user file blocks snapshot directory");
        store = Store(new MemoryPolicy { SnapshotIntervalHours = 1 });
        store.Delete(row.Id, row.Revision);
        Assert.Equal(MemoryStatus.Deleted, store.ReviewList().Single().Status);
        Assert.True(store.BackupStatus().AutomaticSnapshotFailed);
        Assert.Equal("user file blocks snapshot directory", File.ReadAllText(store.SnapshotDirectory));
    }

    [Fact]
    public async Task OnlineSnapshotsAreConsistentWhileIndependentConnectionsAppend()
    {
        var store = Store();
        store.Initialize();
        string source = Path.Combine(_dir, "source", "memory.json");
        var writerA = new SharedMemory(source, 10000, "test");
        var writerB = new SharedMemory(source, 10000, "test");
        var snapshots = new List<(int Committed, MemorySnapshot Snapshot)>();
        // Bound contention to one round so a writer cannot reacquire the lock for all 40 writes.
        for (int i = 0; i < 40; i++)
        {
            int round = i;
            var a = Task.Run(() => writerA.AddTweet($"writer-a-{round}"));
            var b = Task.Run(() => writerB.AddTweet($"writer-b-{round}"));
            if (round is 10 or 20 or 30)
            {
                var backup = Task.Run(() => Store().CreateSnapshot());
                await Task.WhenAll(a, b, backup);
                snapshots.Add((round * 2, await backup));
            }
            else
            {
                await Task.WhenAll(a, b);
            }
        }

        var history = store.LoadLegacy().RecentTweets;
        Assert.Equal(80, history.Count);
        Assert.Equal(3, snapshots.Count);
        foreach (var (committed, snapshot) in snapshots)
        {
            string path = Path.Combine(_dir, "restore-" + committed, "memory.json");
            SqliteMemoryStore.RestoreSnapshot(Manifest(store, snapshot), path, "test");
            var rows = new SqliteMemoryStore(path, "test").ReviewList();
            // A snapshot includes all earlier rounds and zero, one or both writes from this round.
            Assert.InRange(rows.Count, committed, committed + 2);
            Assert.Equal(history.TakeLast(rows.Count), rows.Select(r => r.Summary));
            Assert.All(rows, r => Assert.Equal(MemoryStatus.Pending, r.Status));
            Assert.Equal(rows.Count, rows.Select(r => r.Id).Distinct().Count());
        }
    }
}
