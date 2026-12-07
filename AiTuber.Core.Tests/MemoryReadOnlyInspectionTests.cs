using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core.Tests;

public sealed class MemoryReadOnlyInspectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-inspection-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_dir, "memory.json");
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private Dictionary<string, string> Files() => Directory.GetFiles(_dir, "*", SearchOption.AllDirectories)
        .ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));

    [Fact]
    public void InspectionDoesNotImportLegacyJsonOrCreateDirectories()
    {
        var store = new SqliteMemoryStore(Legacy, "test");
        Assert.Empty(store.SemanticReviewQueue());
        Assert.Null(store.PrepareSemanticReview("absent"));
        Assert.Empty(store.ListSnapshots());
        Assert.False(store.BackupStatus().LegacySourcePreserved);
        Assert.False(Directory.Exists(_dir));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Legacy, "{\"stream_notes\":[]}");
        var before = Files();
        Assert.Empty(store.SemanticReviewQueue());
        Assert.Empty(store.ListSnapshots());
        Assert.True(store.BackupStatus().LegacySourcePreserved);
        Assert.Equal(before.OrderBy(p => p.Key), Files().OrderBy(p => p.Key));
    }

    [Fact]
    public void InspectionNeverExpiresRecordsOrCreatesAutomaticSnapshots()
    {
        var store = new SqliteMemoryStore(Legacy, "test");
        var row = store.AddCandidate("aurora observation", "session", "event", MemoryAudience.Live);
        using (var c = SqliteMemoryStore.Connect(store.DatabasePath, null, SqliteOpenMode.ReadWrite))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE memories SET expires=0";
            cmd.ExecuteNonQuery();
        }
        var inspect = new SqliteMemoryStore(Legacy, "test", new MemoryPolicy { SnapshotIntervalHours = 1 });
        var before = Files();
        Assert.Empty(inspect.SemanticReviewQueue());
        Assert.Null(inspect.PrepareSemanticReview(row.Id));
        Assert.Empty(inspect.ListSnapshots());
        Assert.Equal(0, inspect.BackupStatus().Snapshots);
        Assert.Equal(before.OrderBy(p => p.Key), Files().OrderBy(p => p.Key));
    }
}
