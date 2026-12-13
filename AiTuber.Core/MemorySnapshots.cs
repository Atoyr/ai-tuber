using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core;

public sealed record MemorySnapshot(string Id, string PersonaId, DateTimeOffset CreatedAt, string Sha256,
                                    int Format = 1, bool Invalidated = false, string? KeyId = null, bool RemovalPending = false);
public sealed record MemoryBackupStatus(int Snapshots, int InvalidatedCopies, bool LegacySourcePreserved,
                                        bool MigrationCopyPreserved, bool AutomaticSnapshotFailed, bool MigrationCleanupFailed = false);

public sealed partial class SqliteMemoryStore
{
    public string SnapshotDirectory => DatabasePath + ".snapshots";
    private const string SnapshotPrefix = "snapshot:";

    public IReadOnlyList<MemorySnapshot> ListSnapshots()
    {
        using var c = OpenExistingReadOnly();
        if (c is null) return [];
        return Snapshots(c, null);
    }

    public MemoryBackupStatus BackupStatus()
    {
        using var c = OpenExistingReadOnly();
        if (c is null) return new(0, 0, File.Exists(_legacyPath), LegacyBackupCount() > 0, false);
        var snapshots = Snapshots(c, null);
        return new(snapshots.Count, snapshots.Count(s => s.Invalidated), File.Exists(_legacyPath),
            !string.IsNullOrEmpty(Meta(c, null, "backup_path")), Meta(c, null, "snapshot_error") == "1",
            Meta(c, null, "migration_cleanup_error") == "1");
    }

    /// <summary>SQLite online backup, followed by integrity/owner/schema verification, disk flush and SHA256.
    /// Only registered, unchanged snapshots are eligible for managed removal.</summary>
    public MemorySnapshot CreateSnapshot()
    {
        using var writeLease = AcquireWriter();
        using var c = Open();
        return CreateSnapshot(c);
    }

    private MemorySnapshot CreateSnapshot(SqliteConnection c)
    {
        EnsureOrdinaryDirectory(SnapshotDirectory);
        using var tx = c.BeginTransaction(deferred: false); // Serializes snapshot registration with mutations.
        string id = Guid.NewGuid().ToString("N");
        string path = Path.Combine(SnapshotDirectory, id + ".sqlite3");
        string manifest = Path.Combine(SnapshotDirectory, id + ".snapshot.json");
        bool madeDatabase = false, madeManifest = false;
        try
        {
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            madeDatabase = true;
            // A separate read connection can back up while the main connection holds a RESERVED lock.
            // Do not call BackupDatabase on the connection with an active write transaction.
            // Snapshots of an encrypted store are encrypted with the same key; the manifest records its key id.
            using (var source = ReadOnly(DatabasePath, _key))
            using (var destination = Connect(path, _key, SqliteOpenMode.ReadWrite))
            {
                source.BackupDatabase(destination);
            }
            if (_key is not null && HasPlaintextHeader(path)) throw new InvalidDataException("Snapshot of an encrypted store was not encrypted.");
            ValidateSnapshotDatabase(path, PersonaId, _key);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) file.Flush(true);
            var snapshot = new MemorySnapshot(id, PersonaId, DateTimeOffset.UtcNow, HashFile(path), KeyId: _key?.KeyId);
            string json = JsonSerializer.Serialize(snapshot, Json);
            using (var file = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                madeManifest = true;
                file.Write(System.Text.Encoding.UTF8.GetBytes(json));
                file.Flush(true);
            }
            SetMeta(c, tx, SnapshotPrefix + id, json);
            SetMeta(c, tx, "snapshot_last", snapshot.CreatedAt.ToString("O"));
            SetMeta(c, tx, "snapshot_error", "0");
            tx.Commit();
            return snapshot;
        }
        catch
        {
            // These exact paths were reserved by this invocation; never delete a pre-existing file.
            if (madeManifest) File.Delete(manifest);
            if (madeDatabase) File.Delete(path);
            throw;
        }
    }

    private void MaintainSnapshots(SqliteConnection c)
    {
        using (var tx = c.BeginTransaction(deferred: false))
        {
            foreach (var s in Snapshots(c, tx).Where(s => !s.Invalidated && !s.RemovalPending && s.CreatedAt.AddDays(_policy.BackupRetentionDays) <= DateTimeOffset.UtcNow))
                MarkForRemoval(c, tx, s);
            tx.Commit();
        }
        FinishSnapshotRemovals(c);
        if (_policy.SnapshotIntervalHours == 0 || _policy.BackupRetentionDays == 0) return;
        if (DateTimeOffset.TryParse(Meta(c, null, "snapshot_last"), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var last) && last.AddHours(_policy.SnapshotIntervalHours) > DateTimeOffset.UtcNow) return;
        try { CreateSnapshot(c); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            // Backup failure is visible to the operator but must not turn privacy deletion into a no-op.
            using var tx = c.BeginTransaction(deferred: false);
            SetMeta(c, tx, "snapshot_error", "1");
            tx.Commit();
        }
    }

    private static List<MemorySnapshot> Snapshots(SqliteConnection c, SqliteTransaction? tx)
    {
        using var cmd = Command(c, tx, "SELECT value FROM metadata WHERE key LIKE 'snapshot:%' ORDER BY key");
        using var reader = cmd.ExecuteReader();
        var result = new List<MemorySnapshot>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<MemorySnapshot>(reader.GetString(0), Json)
            ?? throw new InvalidDataException("Invalid snapshot registry."));
        return result;
    }

    /// <summary>Marks every live snapshot for removal inside the caller's transaction. Files are NOT touched here:
    /// they are removed by <see cref="FinishSnapshotRemovals"/> only after that transaction commits. A rollback (validation
    /// failure, exception, crash before commit) also rolls back the mark, so snapshots are never lost for a change that
    /// did not happen. A crash after commit leaves the mark durable and the next <see cref="Open"/> completes the removal.</summary>
    private void InvalidateSnapshots(SqliteConnection c, SqliteTransaction tx)
    {
        foreach (var s in Snapshots(c, tx).Where(s => !s.Invalidated && !s.RemovalPending)) MarkForRemoval(c, tx, s);
    }

    private static void MarkForRemoval(SqliteConnection c, SqliteTransaction tx, MemorySnapshot s) =>
        SetMeta(c, tx, SnapshotPrefix + s.Id, JsonSerializer.Serialize(s with { RemovalPending = true }, Json));

    /// <summary>Test seam: simulates a crash between a committed mutation and the post-commit file removal
    /// (snapshot files and the migration backup).</summary>
    internal bool SkipPostCommitCleanupForTest { get; set; }

    /// <summary>Test seam: runs immediately before a mutation commits (throwing simulates a rollback on that path).</summary>
    internal Action? BeforeMutationCommitForTest { get; set; }

    /// <summary>Commit a mutation, then remove the files (snapshots, migration backup) whose removal it committed.</summary>
    private void CommitMutation(SqliteConnection c, SqliteTransaction tx)
    {
        BeforeMutationCommitForTest?.Invoke();
        tx.Commit();
        FinishPostCommitCleanup(c);
    }

    /// <summary>File removals requested by committed transactions. Also run on every open, so a crash between a
    /// commit and its file removal is completed by the next process.</summary>
    private void FinishPostCommitCleanup(SqliteConnection c)
    {
        FinishSnapshotRemovals(c);
        FinishMigrationBackupPurge(c);
    }

    /// <summary>Removes files of snapshots whose removal mark is committed. Never throws: the mutation that requested
    /// the removal is already durable, and a failure here leaves the mark for the next open to retry.</summary>
    private void FinishSnapshotRemovals(SqliteConnection c)
    {
        if (SkipPostCommitCleanupForTest) return;
        try
        {
            using var tx = c.BeginTransaction(deferred: false);
            foreach (var s in Snapshots(c, tx).Where(s => s.RemovalPending && !s.Invalidated)) RemoveSnapshot(c, tx, s);
            tx.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            // Retried on the next Open; the committed mark keeps the snapshot excluded from managed retention.
        }
    }

    private void RemoveSnapshot(SqliteConnection c, SqliteTransaction tx, MemorySnapshot s)
    {
        try
        {
            ValidateManifest(s, PersonaId);
            EnsureOrdinaryDirectory(SnapshotDirectory);
            string path = Path.Combine(SnapshotDirectory, s.Id + ".sqlite3");
            string manifest = Path.Combine(SnapshotDirectory, s.Id + ".snapshot.json");
            if (File.Exists(path))
            {
                EnsureOrdinaryFile(path);
                if (HashFile(path) != s.Sha256) throw new InvalidDataException("Snapshot changed.");
            }
            if (File.Exists(manifest))
            {
                EnsureOrdinaryFile(manifest);
                if (JsonSerializer.Deserialize<MemorySnapshot>(File.ReadAllText(manifest), Json) != s with { RemovalPending = false })
                    throw new InvalidDataException("Snapshot manifest changed.");
            }
            // Files have exact registry-derived names and verified contents; no wildcard deletion.
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(manifest)) File.Delete(manifest);
            Exec(c, tx, "DELETE FROM metadata WHERE key=$k", ("$k", SnapshotPrefix + s.Id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Preserve modified/user-owned copies and still allow deletion from the authoritative database.
            SetMeta(c, tx, SnapshotPrefix + s.Id, JsonSerializer.Serialize(s with { Invalidated = true, RemovalPending = false }, Json));
        }
    }

    /// <summary>Recover only into a new, empty directory; never overwrite the current or damaged database.
    /// Every surviving record is quarantined as Pending/Operator, because an old backup may predate a deletion
    /// or consent change. Operator reconciliation and review is required before any recall or publication.</summary>
    /// <param name="snapshotKey">Key of an encrypted snapshot when it differs from the destination policy's key
    /// (e.g. the retired key file after rotation). The destination is encrypted iff <paramref name="policy"/> enables it.</param>
    public static string RestoreSnapshot(string manifestPath, string destinationLegacyPath, string personaId,
                                         MemoryPolicy? policy = null, ModerationFilter? filter = null,
                                         MemoryDatabaseKey? snapshotKey = null)
    {
        manifestPath = Path.GetFullPath(manifestPath);
        EnsureOrdinaryFile(manifestPath);
        if (new FileInfo(manifestPath).Length > 16384) throw new InvalidDataException("Snapshot manifest is too large.");
        var snapshot = JsonSerializer.Deserialize<MemorySnapshot>(File.ReadAllText(manifestPath), Json)
            ?? throw new InvalidDataException("Invalid snapshot manifest.");
        ValidateManifest(snapshot, personaId);
        if (Path.GetFileName(manifestPath) != snapshot.Id + ".snapshot.json") throw new InvalidDataException("Unexpected snapshot filename.");
        string sourcePath = Path.Combine(Path.GetDirectoryName(manifestPath)!, snapshot.Id + ".sqlite3");
        EnsureOrdinaryFile(sourcePath);
        // Keep the verified file pinned against writes/renames throughout validation and recovery.
        using var sourceFile = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(sourceFile)) != snapshot.Sha256) throw new InvalidDataException("Snapshot hash mismatch.");
        var store = new SqliteMemoryStore(destinationLegacyPath, personaId, policy, filter);
        MemoryDatabaseKey? sourceKey = snapshot.KeyId is null ? null : snapshotKey ?? store._key;
        if (snapshot.KeyId is not null && sourceKey?.KeyId != snapshot.KeyId)
            throw new MemoryKeyException($"Snapshot is encrypted with key {snapshot.KeyId}; supply that key (e.g. the retired key file).");
        if ((sourceKey is null) != HasPlaintextHeader(sourcePath)) throw new InvalidDataException("Snapshot encryption state does not match its manifest.");
        ValidateSnapshotDatabase(sourcePath, personaId, sourceKey);
        string directory = Path.GetDirectoryName(store.DatabasePath)!;
        if (Directory.Exists(directory) || File.Exists(directory)) throw new IOException("Recovery requires a new destination directory.");
        Directory.CreateDirectory(directory);
        string stagingPath = Path.Combine(directory, ".recovering-" + Guid.NewGuid().ToString("N") + ".sqlite3");
        CopyInto(sourcePath, sourceKey, stagingPath, store._key);
        using (var destination = Connect(stagingPath, store._key, SqliteOpenMode.ReadWrite))
        {
            Exec(destination, null, "PRAGMA secure_delete=ON; PRAGMA synchronous=FULL;");
            using var tx = destination.BeginTransaction(deferred: false);
            foreach (var row in Read(destination, tx, "SELECT document FROM memories WHERE status<>2"))
                Put(destination, tx, row with { Status = MemoryStatus.Pending, Audience = MemoryAudience.Operator,
                    Revision = row.Revision + 1, UpdatedAt = DateTimeOffset.UtcNow });
            Exec(destination, tx, "DELETE FROM metadata WHERE key LIKE 'snapshot:%' OR key IN ('backup_path','backup_created','legacy_sha256','backup_purge_pending','snapshot_last','snapshot_error')");
            SetMeta(destination, tx, "restored_from", snapshot.Id);
            tx.Commit();
        }
        ValidateSnapshotDatabase(stagingPath, personaId, store._key);
        File.Move(stagingPath, store.DatabasePath, overwrite: false);
        if (store._key is not null) store.WriteKeyIdSidecar(store._key.KeyId);
        // Apply current expiry limits and content policy before exposing the recovered store.
        store.ApplyRetention();
        ValidateSnapshotDatabase(store.DatabasePath, personaId, store._key);
        return store.DatabasePath;
    }

    private static void ValidateManifest(MemorySnapshot s, string personaId)
    {
        if (s.Format != 1 || s.Invalidated || s.PersonaId != personaId || !Guid.TryParseExact(s.Id, "N", out _) ||
            s.Sha256 is null || s.Sha256.Length != 64 || s.Sha256.Any(ch => !Uri.IsHexDigit(ch)))
            throw new InvalidDataException("Unsupported, invalidated or foreign snapshot.");
    }

    private static void ValidateSnapshotDatabase(string path, string personaId, MemoryDatabaseKey? key)
    {
        using var c = ReadOnly(path, key);
        if (Convert.ToInt64(Scalar(c, null, "PRAGMA user_version")) != 1 || Meta(c, null, "owner") != personaId ||
            Meta(c, null, "migrated") != "1" || (Scalar(c, null, "PRAGMA integrity_check") as string) != "ok")
            throw new InvalidDataException("Snapshot integrity, owner or schema verification failed.");
        foreach (var row in Read(c, null, "SELECT document FROM memories"))
            if (row is null || row.PersonaId != personaId || !Enum.IsDefined(row.Status) || row.Summary is null)
                throw new InvalidDataException("Invalid snapshot record.");
    }

    private static SqliteConnection ReadOnly(string path, MemoryDatabaseKey? key) => Connect(path, key, SqliteOpenMode.ReadOnly);
    private static string HashFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    private static void EnsureOrdinaryFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Linked files are not managed snapshot files.");
    }
    private static void EnsureOrdinaryDirectory(string path)
    {
        Directory.CreateDirectory(path);
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked snapshot directories are not supported.");
    }
}
