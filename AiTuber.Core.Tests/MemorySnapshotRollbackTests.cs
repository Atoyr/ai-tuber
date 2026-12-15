namespace Medoz.AiTuber.Core.Tests;

/// <summary>
/// Snapshot files are removed only after the invalidating mutation commits. A rolled-back mutation (on any
/// invalidation path) must leave every snapshot file and registry entry intact; a crash after commit must be
/// completed by the next open.
/// </summary>
public sealed class MemorySnapshotRollbackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-snapshot-rollback-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_dir, "source", "memory.json");
    private SqliteMemoryStore Store() => new(Legacy, "test", new MemoryPolicy { ViewerMemoryEnabled = true, ViewerNotice = "enabled", ViewerDeletionInstructions = "ask" });
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static readonly ViewerIdentity Viewer = new("twitch", "12345");

    private static MemoryRecord Approved(SqliteMemoryStore store, string text, string? factKey = null)
    {
        var row = store.AddCandidate(text, "session", "event", MemoryAudience.Live, factKey: factKey);
        return store.Review(row.Id, row.Revision, row.Summary, row.Audience, row.Certainty, true);
    }

    private string SnapshotFile(SqliteMemoryStore store, MemorySnapshot s) => Path.Combine(store.SnapshotDirectory, s.Id + ".sqlite3");
    private string ManifestFile(SqliteMemoryStore store, MemorySnapshot s) => Path.Combine(store.SnapshotDirectory, s.Id + ".snapshot.json");

    /// <summary>Prepare data for the path, snapshot it, and return the invalidating mutation.</summary>
    private static Action Arrange(SqliteMemoryStore store, string path)
    {
        switch (path)
        {
            case "delete":
            {
                var row = Approved(store, "nebula private detail");
                return () => store.Delete(row.Id, row.Revision);
            }
            case "review":
            {
                var row = Approved(store, "nebula detail");
                return () => store.Review(row.Id, row.Revision, "nebula edited", MemoryAudience.Operator, row.Certainty, false);
            }
            case "delete-viewer":
            {
                store.AddCandidate("viewer likes cats", "session", "comment", MemoryAudience.Live, Viewer);
                return () => store.DeleteViewer(Viewer);
            }
            case "conflict":
            {
                Approved(store, "favorite color is blue", factKey: "favorite.color");
                return () => store.AddCandidate("favorite color is red", "session", "event", MemoryAudience.Live, factKey: "favorite.color");
            }
            case "update-legacy":
            {
                store.UpdateLegacy(d => d.RecentTweets.Add("old tweet"));
                return () => store.UpdateLegacy(d => d.RecentTweets.Clear());
            }
            case "retention":
            {
                Approved(store, "nebula detail");
                return () => store.ApplyRetention(DateTimeOffset.UtcNow.AddDays(1000));
            }
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("review")]
    [InlineData("delete-viewer")]
    [InlineData("conflict")]
    [InlineData("update-legacy")]
    [InlineData("retention")]
    public void RolledBackMutationKeepsSnapshotsAndCommittedRetryRemovesThem(string path)
    {
        var store = Store();
        var mutate = Arrange(store, path);
        var snapshot = store.CreateSnapshot();
        byte[] bytes = File.ReadAllBytes(SnapshotFile(store, snapshot));
        var before = store.ReviewList();

        store.BeforeMutationCommitForTest = () => throw new IOException("simulated failure before commit");
        Assert.Throws<IOException>(mutate);
        store.BeforeMutationCommitForTest = null;

        // Nothing changed: memory, snapshot files and registry are exactly as before.
        Assert.Equal(before, store.ReviewList());
        Assert.Equal(bytes, File.ReadAllBytes(SnapshotFile(store, snapshot)));
        Assert.True(File.Exists(ManifestFile(store, snapshot)));
        Assert.Equal(snapshot, Assert.Single(store.ListSnapshots()));
        // And it is still a usable recovery point.
        SqliteMemoryStore.RestoreSnapshot(ManifestFile(store, snapshot), Path.Combine(_dir, "restore-" + path, "memory.json"), "test");

        mutate();

        Assert.False(File.Exists(SnapshotFile(store, snapshot)));
        Assert.False(File.Exists(ManifestFile(store, snapshot)));
        Assert.Empty(store.ListSnapshots());
    }

    [Fact]
    public void ValidationFailureAfterTrimmingKeepsSnapshots()
    {
        // The reported scenario: a compatibility update tombstones a trimmed row, then rejects the new text.
        var store = Store();
        store.UpdateLegacy(d => { for (int i = 0; i < 20; i++) d.RecentTweets.Add($"tweet {i}"); });
        var snapshot = store.CreateSnapshot();

        Assert.Throws<ArgumentException>(() => store.UpdateLegacy(d =>
        {
            d.RecentTweets.RemoveAt(d.RecentTweets.Count - 1);
            d.RecentTweets.Insert(0, "病歴の話");
        }));

        Assert.True(File.Exists(SnapshotFile(store, snapshot)));
        Assert.Equal(snapshot, Assert.Single(store.ListSnapshots()));
        Assert.Equal(20, store.LoadLegacy().RecentTweets.Count);
    }

    [Fact]
    public void CrashAfterCommitIsCompletedByTheNextOpen()
    {
        var store = Store();
        var row = Approved(store, "nebula private detail");
        var snapshot = store.CreateSnapshot();

        store.SkipPostCommitCleanupForTest = true; // the process "dies" between commit and file removal
        store.Delete(row.Id, row.Revision);

        Assert.True(File.Exists(SnapshotFile(store, snapshot)));
        Assert.True(Assert.Single(store.ListSnapshots()).RemovalPending);

        var next = Store(); // a later process
        next.ApplyRetention();

        Assert.False(File.Exists(SnapshotFile(next, snapshot)));
        Assert.False(File.Exists(ManifestFile(next, snapshot)));
        Assert.Empty(next.ListSnapshots());
    }

    [Fact]
    public void PendingRemovalOfAModifiedCopyIsPreservedAndReported()
    {
        var store = Store();
        var row = Approved(store, "nebula private detail");
        var snapshot = store.CreateSnapshot();
        File.AppendAllText(SnapshotFile(store, snapshot), "operator change");

        store.Delete(row.Id, row.Revision);

        Assert.EndsWith("operator change", File.ReadAllText(SnapshotFile(store, snapshot)));
        var listed = Assert.Single(store.ListSnapshots());
        Assert.True(listed.Invalidated);
        Assert.False(listed.RemovalPending);
        Assert.Equal(1, store.BackupStatus().InvalidatedCopies);
    }

    [Fact]
    public void RolledBackSemanticContradictionKeepsSnapshotsAndCommittedRetryRemovesThem()
    {
        var store = Store();
        var peer = Approved(store, "the streamer loves spicy curry");
        var candidate = store.AddCandidate("the streamer said they enjoy quiet mornings", "s2", "summary", MemoryAudience.Live);
        candidate = store.ReviewList().Single(r => r.Id == candidate.Id);
        var verdict = new SemanticVerdict(new Dictionary<string, SemanticRelationKind> { [peer.Id] = SemanticRelationKind.Contradiction },
            Array.Empty<MemoryFactProposal>());
        var snapshot = store.CreateSnapshot();
        var before = store.ReviewList();

        store.BeforeMutationCommitForTest = () => throw new IOException("simulated failure before commit");
        Assert.Throws<IOException>(() => store.ApplySemanticReview(candidate.Id, candidate.Revision, verdict));
        store.BeforeMutationCommitForTest = null;

        Assert.Equal(before, store.ReviewList());
        Assert.True(File.Exists(SnapshotFile(store, snapshot)));
        Assert.Equal(snapshot, Assert.Single(store.ListSnapshots()));

        store.ApplySemanticReview(candidate.Id, candidate.Revision, verdict);

        Assert.Equal(MemoryStatus.Pending, store.ReviewList().Single(r => r.Id == peer.Id).Status);
        Assert.False(File.Exists(SnapshotFile(store, snapshot)));
        Assert.Empty(store.ListSnapshots());
    }
}
