using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>
/// The verified migration backup is deleted only after the purge decision commits. A rolled-back purge keeps the file
/// (and the metadata that says it is preserved stays true); a crash after commit is completed by the next open;
/// a copy changed in between is kept and reported; a restored store never acts on the source store's purge.
/// </summary>
public sealed class MigrationBackupPurgeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-backup-purge-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_dir, "source", "memory.json");
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private (SqliteMemoryStore Store, string Backup) Migrated()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Legacy)!);
        File.WriteAllText(Legacy, "{\"recent_tweets\":[\"original\"]}");
        var store = new SqliteMemoryStore(Legacy, "test");
        store.Initialize();
        string backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Legacy)!, "*.migration-*.bak"));
        Assert.True(store.BackupStatus().MigrationCopyPreserved);
        return (store, backup);
    }

    private static object? Raw(SqliteMemoryStore s, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s.DatabasePath, Pooling = false }.ToString());
        c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar();
    }

    [Fact]
    public void RolledBackOperatorPurgeKeepsTheBackupAndItsStatus()
    {
        var (store, backup) = Migrated();
        byte[] bytes = File.ReadAllBytes(backup);

        store.BeforeMutationCommitForTest = () => throw new IOException("simulated failure before commit");
        Assert.Throws<IOException>(() => store.PurgeMigrationBackup());
        store.BeforeMutationCommitForTest = null;

        Assert.Equal(bytes, File.ReadAllBytes(backup));
        Assert.True(store.BackupStatus().MigrationCopyPreserved);

        Assert.True(store.PurgeMigrationBackup());
        Assert.False(File.Exists(backup));
        Assert.False(store.BackupStatus().MigrationCopyPreserved);
        Assert.True(File.Exists(Legacy)); // the original JSON is never touched
    }

    [Fact]
    public void RolledBackRetentionPurgeKeepsTheBackup()
    {
        var (store, backup) = Migrated();
        Raw(store, "UPDATE metadata SET value='2000-01-01T00:00:00+00:00' WHERE key='backup_created'");

        store.BeforeMutationCommitForTest = () => throw new IOException("simulated failure before commit");
        Assert.Throws<IOException>(() => store.ApplyRetention());
        store.BeforeMutationCommitForTest = null;

        Assert.True(File.Exists(backup));
        Assert.True(store.BackupStatus().MigrationCopyPreserved);

        store.ApplyRetention();
        Assert.False(File.Exists(backup));
        Assert.False(store.BackupStatus().MigrationCleanupFailed);
    }

    [Fact]
    public void CrashAfterCommitIsCompletedByTheNextOpen()
    {
        var (store, backup) = Migrated();
        store.SkipPostCommitCleanupForTest = true;
        Assert.True(store.PurgeMigrationBackup());
        Assert.True(File.Exists(backup)); // the process "died" before deleting the file
        Assert.Equal(backup, Raw(store, "SELECT value FROM metadata WHERE key='backup_purge_pending'"));

        var next = new SqliteMemoryStore(Legacy, "test");
        next.ApplyRetention();

        Assert.False(File.Exists(backup));
        Assert.Equal("", Raw(next, "SELECT value FROM metadata WHERE key='backup_purge_pending'"));
        Assert.False(next.BackupStatus().MigrationCleanupFailed);
        Assert.True(File.Exists(Legacy));
    }

    [Fact]
    public void CopyChangedBetweenCommitAndCleanupIsPreservedAndReported()
    {
        var (store, backup) = Migrated();
        store.SkipPostCommitCleanupForTest = true;
        store.PurgeMigrationBackup();
        File.WriteAllText(backup, "operator-modified");

        var next = new SqliteMemoryStore(Legacy, "test");
        next.ApplyRetention();

        Assert.Equal("operator-modified", File.ReadAllText(backup));
        Assert.True(next.BackupStatus().MigrationCleanupFailed);
    }

    [Fact]
    public void RestoredStoreNeverCarriesTheSourcePurgeDecision()
    {
        var (store, backup) = Migrated();
        store.SkipPostCommitCleanupForTest = true;
        store.PurgeMigrationBackup();
        var snapshot = store.CreateSnapshot(); // taken while the purge is committed but not yet finished
        string manifest = Path.Combine(store.SnapshotDirectory, snapshot.Id + ".snapshot.json");

        string restoredLegacy = Path.Combine(_dir, "restored", "memory.json");
        SqliteMemoryStore.RestoreSnapshot(manifest, restoredLegacy, "test");
        var restored = new SqliteMemoryStore(restoredLegacy, "test");
        restored.ReviewList();

        Assert.True(File.Exists(backup)); // only the owning store may delete its own backup
        Assert.Null(Raw(restored, "SELECT value FROM metadata WHERE key='backup_purge_pending'"));
    }
}
