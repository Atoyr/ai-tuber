using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>Opt-in memory DB encryption. Temporary directories and generated keys only; never real data.</summary>
public sealed class MemoryEncryptionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-enc-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_dir, "data", "memory.json");
    private static MemoryPolicy Encrypted(MemoryDatabaseKey key) => new() { EncryptionEnabled = true, DatabaseKey = key };
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static MemoryRecord Approved(SqliteMemoryStore store, string text)
    {
        var row = store.AddCandidate(text, "session", "event", MemoryAudience.Live);
        return store.Review(row.Id, row.Revision, row.Summary, row.Audience, row.Certainty, true);
    }

    private static bool FileContains(string path, string text) =>
        Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(text, StringComparison.Ordinal);

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void FailedRotationFingerprintWriteRestoresOriginalDatabase()
    {
        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Approved(store, "rotation rollback aurora");
        string before = Hash(store.DatabasePath);
        string sidecar = store.EncryptedDatabasePath + ".keyid";
        File.Delete(sidecar);
        Directory.CreateDirectory(sidecar); // Simulate an unavailable fingerprint destination after DB publication.
        try
        {
            var error = Record.Exception(() => store.RotateKey(MemoryDatabaseKey.Generate()));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(before, Hash(store.DatabasePath));
            Assert.Equal(key.KeyId, store.VerifyEncrypted().KeyId);
        }
        finally { Directory.Delete(sidecar); }
    }

    [Fact]
    public void ReadOnlyKeyVerificationCanDiagnoseStaleFingerprint()
    {
        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Approved(store, "fingerprint diagnosis aurora");
        File.WriteAllText(store.EncryptedDatabasePath + ".keyid", "{\"keyId\":\"0000000000000000\"}");
        string before = Hash(store.DatabasePath);
        Assert.Throws<MemoryKeyException>(() => store.ReviewList());
        Assert.Equal(key.KeyId, store.VerifyEncrypted().KeyId);
        Assert.Equal(before, Hash(store.DatabasePath));
    }

    [Theory]
    [InlineData("../../outside")]
    [InlineData("C:\\outside")]
    [InlineData("test:stream")]
    public void DefaultKeyPathRejectsUnsafePersona(string persona) =>
        Assert.Throws<ArgumentException>(() => MemoryKeyFile.DefaultPath(persona));

    [Fact]
    public void DefaultIsPlaintextAndUnchanged()
    {
        Assert.False(new MemoryPolicy().EncryptionEnabled);
        var store = new SqliteMemoryStore(Legacy, "test");
        Approved(store, "plain nebula note");
        Assert.False(store.Encrypted);
        Assert.Equal(store.PlaintextDatabasePath, store.DatabasePath);
        Assert.True(SqliteMemoryStore.HasPlaintextHeader(store.DatabasePath));
        Assert.False(File.Exists(store.EncryptedDatabasePath));
    }

    [Fact]
    public void EncryptedStoreHidesContentAndRoundTrips()
    {
        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        var row = Approved(store, "secret aurora telescope");
        Assert.True(store.Encrypted);
        Assert.Equal(store.EncryptedDatabasePath, store.DatabasePath);
        Assert.False(SqliteMemoryStore.HasPlaintextHeader(store.DatabasePath));
        Assert.False(FileContains(store.DatabasePath, "aurora"));
        Assert.False(File.Exists(store.PlaintextDatabasePath));
        Assert.Contains(key.KeyId, File.ReadAllText(store.EncryptedDatabasePath + ".keyid"));
        var reopened = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Assert.Equal(row, Assert.Single(reopened.ReviewList()));
        Assert.Single(reopened.Recall(new("aurora", MemoryAudience.Live)));
        // Plain SQLite cannot read it.
        using var plain = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False;Mode=ReadOnly");
        plain.Open();
        using var cmd = plain.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM memories";
        Assert.Throws<SqliteException>(() => cmd.ExecuteScalar());
    }

    [Fact]
    public void WrongKeyFailsClosedAndRecallReturnsNothing()
    {
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(MemoryDatabaseKey.Generate()));
        Approved(store, "secret aurora telescope");
        byte[] before = File.ReadAllBytes(store.DatabasePath);
        var wrong = new SqliteMemoryStore(Legacy, "test", Encrypted(MemoryDatabaseKey.Generate()));
        Assert.Throws<MemoryKeyException>(() => wrong.ReviewList());
        Assert.Empty(wrong.Recall(new("aurora", MemoryAudience.Live)));
        // Without the fingerprint file the cipher itself still rejects the key.
        File.Delete(store.EncryptedDatabasePath + ".keyid");
        Assert.Throws<MemoryKeyException>(() => wrong.ReviewList());
        Assert.Equal(before, File.ReadAllBytes(store.DatabasePath));
    }

    [Fact]
    public void MixedStatesFailClosedWithoutCreatingFiles()
    {
        var key = MemoryDatabaseKey.Generate();
        var plain = new SqliteMemoryStore(Legacy, "test");
        Approved(plain, "plain only note");
        var enabled = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Assert.Throws<MemoryEncryptionMigrationRequiredException>(() => enabled.ReviewList());
        Assert.Throws<MemoryEncryptionMigrationRequiredException>(() => enabled.PreviewRetention());
        Assert.False(File.Exists(enabled.EncryptedDatabasePath));

        enabled.MigrateToEncrypted();
        // Once encrypted, a plaintext configuration must not silently keep using the stale plaintext file.
        Assert.Throws<MemoryKeyException>(() => plain.ReviewList());
        Assert.Throws<MemoryKeyException>(() => plain.PreviewRetention());
    }

    [Fact]
    public void MigrationIsVerifiedAndNonDestructive()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Legacy)!);
        File.WriteAllText(Legacy, """{"stream_notes":[{"date":"2026-01-01 10:00","summary":"legacy comet note"}],"recent_tweets":[],"recent_posts":[]}""");
        var plain = new SqliteMemoryStore(Legacy, "test");
        var row = Approved(plain, "migrated aurora note");
        plain.CreateSnapshot();
        var plainRows = plain.ReviewList();
        string plainHash = Hash(plain.PlaintextDatabasePath), jsonHash = Hash(Legacy);

        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        var result = store.MigrateToEncrypted();

        Assert.Equal(plainRows.Count, result.Records);
        Assert.Equal(key.KeyId, result.KeyId);
        Assert.Equal(plainHash, Hash(plain.PlaintextDatabasePath));
        Assert.Equal(jsonHash, Hash(Legacy));
        Assert.Contains(plain.PlaintextDatabasePath, result.PlaintextCopiesRemaining);
        Assert.Contains(plain.PlaintextDatabasePath + ".snapshots", result.PlaintextCopiesRemaining);
        Assert.Contains(Legacy, result.PlaintextCopiesRemaining);
        Assert.False(FileContains(store.EncryptedDatabasePath, "aurora"));
        Assert.Equal(plainRows, store.ReviewList());
        Assert.Single(store.Recall(new("aurora", MemoryAudience.Live)));
        Assert.Empty(store.ListSnapshots()); // plaintext snapshots are not adopted by the encrypted registry
        Assert.Equal(result.LogicalSha256, store.VerifyEncrypted().LogicalSha256);
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(Legacy)!), f => Path.GetFileName(f).StartsWith(".encrypting-"));

        // A second run never overwrites.
        byte[] enc = File.ReadAllBytes(store.EncryptedDatabasePath);
        Assert.Throws<IOException>(() => store.MigrateToEncrypted());
        Assert.Equal(enc, File.ReadAllBytes(store.EncryptedDatabasePath));
        Assert.Equal(row.Id, store.ReviewList().Single(r => r.Summary == row.Summary).Id);
    }

    [Fact]
    public void MigrationRefusesHotJournalAndMissingKey()
    {
        var plain = new SqliteMemoryStore(Legacy, "test");
        Approved(plain, "journal note");
        Assert.Throws<InvalidOperationException>(() => plain.MigrateToEncrypted());
        File.WriteAllBytes(plain.PlaintextDatabasePath + "-journal", []);
        try
        {
            var store = new SqliteMemoryStore(Legacy, "test", Encrypted(MemoryDatabaseKey.Generate()));
            Assert.Throws<IOException>(() => store.MigrateToEncrypted());
            Assert.False(File.Exists(store.EncryptedDatabasePath));
        }
        finally { File.Delete(plain.PlaintextDatabasePath + "-journal"); }
    }

    [Fact]
    public void RotationReencryptsKeepsRetiredCopyAndRejectsOldKey()
    {
        var oldKey = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(oldKey));
        Approved(store, "rotation aurora note");
        var rows = store.ReviewList();
        var snapshot = store.CreateSnapshot();
        Assert.Equal(oldKey.KeyId, snapshot.KeyId);

        var newKey = MemoryDatabaseKey.Generate();
        var result = store.RotateKey(newKey);

        Assert.NotNull(result.PreservedPath);
        Assert.True(File.Exists(result.PreservedPath));
        var rotated = new SqliteMemoryStore(Legacy, "test", Encrypted(newKey));
        Assert.Equal(rows, rotated.ReviewList());
        Assert.Throws<MemoryKeyException>(() => new SqliteMemoryStore(Legacy, "test", Encrypted(oldKey)).ReviewList());
        // Retired file is still readable with the old key (operator destroys it after verification).
        using (var c = SqliteMemoryStore.Connect(result.PreservedPath!, oldKey, SqliteOpenMode.ReadOnly))
            Assert.Equal(result.LogicalSha256, SqliteMemoryStore.LogicalDigest(c).Sha256);
        Assert.Contains(result.PreservedPath!.Split(Path.DirectorySeparatorChar).Last(), rotated.EncryptionStatusReport().RetiredDatabases);

        // Snapshot taken before rotation needs the retired key.
        string manifest = Path.Combine(rotated.SnapshotDirectory, snapshot.Id + ".snapshot.json");
        Assert.Throws<MemoryKeyException>(() => SqliteMemoryStore.RestoreSnapshot(manifest, Path.Combine(_dir, "r1", "memory.json"), "test", Encrypted(newKey)));
        string restored = SqliteMemoryStore.RestoreSnapshot(manifest, Path.Combine(_dir, "r2", "memory.json"), "test", Encrypted(newKey), snapshotKey: oldKey);
        Assert.False(SqliteMemoryStore.HasPlaintextHeader(restored));
        Assert.Single(new SqliteMemoryStore(Path.Combine(_dir, "r2", "memory.json"), "test", Encrypted(newKey)).ReviewList());
        Assert.Throws<ArgumentException>(() => rotated.RotateKey(newKey));
    }

    [Fact]
    public void EncryptedSnapshotsAreEncryptedAndCanBeRestoredDecrypted()
    {
        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Approved(store, "snapshot aurora note");
        var snapshot = store.CreateSnapshot();
        string file = Path.Combine(store.SnapshotDirectory, snapshot.Id + ".sqlite3");
        Assert.False(SqliteMemoryStore.HasPlaintextHeader(file));
        Assert.False(FileContains(file, "aurora"));
        string manifest = Path.Combine(store.SnapshotDirectory, snapshot.Id + ".snapshot.json");
        string decrypted = SqliteMemoryStore.RestoreSnapshot(manifest, Path.Combine(_dir, "plain-restore", "memory.json"), "test", new MemoryPolicy(), snapshotKey: key);
        Assert.True(SqliteMemoryStore.HasPlaintextHeader(decrypted));
        Assert.Equal(MemoryStatus.Pending, new SqliteMemoryStore(Path.Combine(_dir, "plain-restore", "memory.json"), "test").ReviewList().Single().Status);
    }

    [Fact]
    public void ExportPlaintextWritesVerifiedCopyIntoNewDirectoryOnly()
    {
        var key = MemoryDatabaseKey.Generate();
        var store = new SqliteMemoryStore(Legacy, "test", Encrypted(key));
        Approved(store, "export aurora note");
        byte[] enc = File.ReadAllBytes(store.EncryptedDatabasePath);
        string target = Path.Combine(_dir, "exported", "memory.json");
        var result = store.ExportPlaintext(target);
        Assert.Equal(enc, File.ReadAllBytes(store.EncryptedDatabasePath)); // export never writes the source
        Assert.True(SqliteMemoryStore.HasPlaintextHeader(result.DatabasePath));
        var exported = new SqliteMemoryStore(target, "test").ReviewList();
        var expected = store.ReviewList();
        Assert.Equal(expected.Count, exported.Count);
        Assert.Equal(expected[0], exported[0]);
        Assert.Throws<IOException>(() => store.ExportPlaintext(target));
    }

    [Fact]
    public void KeyFileRoundTripNeverOverwritesAndRejectsTampering()
    {
        var key = MemoryDatabaseKey.Generate();
        string path = Path.Combine(_dir, "keys", "test.memory-key.json");
        MemoryKeyFile.Write(path, key, "test");
        string text = File.ReadAllText(path);
        Assert.DoesNotContain(key.Passphrase, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(OperatingSystem.IsWindows() ? MemoryKeyFile.ProtectionDpapi : MemoryKeyFile.ProtectionNone, text);
        Assert.Equal(key.KeyId, MemoryKeyFile.Read(path, "test").KeyId);
        Assert.Throws<IOException>(() => MemoryKeyFile.Write(path, MemoryDatabaseKey.Generate(), "test"));
        Assert.Equal(text, File.ReadAllText(path));
        Assert.Throws<MemoryKeyException>(() => MemoryKeyFile.Read(path, "other"));

        var policy = new MemoryPolicy { EncryptionEnabled = true, KeyFile = path };
        var store = new SqliteMemoryStore(Legacy, "test", policy);
        Approved(store, "keyfile aurora note");
        Assert.Equal(key.KeyId, store.KeyId);

        string recovery = Path.Combine(_dir, "offline", "recovery.json");
        MemoryKeyFile.WriteRecovery(recovery, key, "test");
        Assert.Contains(MemoryKeyFile.ProtectionNone, File.ReadAllText(recovery));
        Assert.Equal(key.KeyId, MemoryKeyFile.Read(recovery, "test").KeyId);

        string tampered = Path.Combine(_dir, "keys", "tampered.json");
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(recovery))!;
        var bytes = Convert.FromBase64String(doc["Data"].GetString()!);
        bytes[0] ^= 0xFF;
        var changed = doc.ToDictionary(p => p.Key, p => (object)p.Value);
        changed["Data"] = Convert.ToBase64String(bytes);
        File.WriteAllText(tampered, JsonSerializer.Serialize(changed));
        Assert.Throws<MemoryKeyException>(() => MemoryKeyFile.Read(tampered, "test"));
    }

    [Fact]
    public void MissingKeyFileFailsBeforeTouchingDisk()
    {
        var policy = new MemoryPolicy { EncryptionEnabled = true, KeyFile = Path.Combine(_dir, "keys", "absent.json") };
        var ex = Assert.Throws<MemoryKeyException>(() => new SqliteMemoryStore(Legacy, "test", policy));
        Assert.Contains("MemoryTool key init", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_dir, "data")));
    }

    [Fact]
    public void KeyMaterialIsNeverPrintedAndKeyRequiresOptIn()
    {
        var key = MemoryDatabaseKey.Generate();
        var policy = Encrypted(key);
        Assert.DoesNotContain(key.Passphrase, policy.ToString(), StringComparison.OrdinalIgnoreCase);
        string json = JsonSerializer.Serialize(policy); // Studio's /api/memory returns the policy
        Assert.DoesNotContain(key.Passphrase, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DatabaseKey", json);
        Assert.Contains(key.KeyId, key.ToString());
        Assert.Throws<ArgumentException>(() => new MemoryPolicy { DatabaseKey = key }.Validate());
        Assert.Throws<ArgumentException>(() => new MemoryPolicy { KeyFile = "x.json" }.Validate());
        Assert.Throws<MemoryKeyException>(() => MemoryDatabaseKey.FromHex("abc"));
        Assert.Equal(key.KeyId, MemoryDatabaseKey.FromHex(key.Passphrase.ToUpperInvariant()).KeyId);
    }

    [Fact]
    public void SharedMemoryUsesEncryptedStoreWhenEnabled()
    {
        var key = MemoryDatabaseKey.Generate();
        var memory = new SharedMemory(Legacy, personaId: "test", policy: Encrypted(key));
        memory.AddTweet("encrypted tweet text");
        Assert.Equal("encrypted tweet text", memory.Load().RecentTweets.Single());
        Assert.False(FileContains(memory.Store.DatabasePath, "encrypted tweet"));
        Assert.Equal(new MemoryRetentionPreviewShape(true, 1), Shape(memory.Store.PreviewRetention()));
    }

    private sealed record MemoryRetentionPreviewShape(bool Exists, int Active);
    private static MemoryRetentionPreviewShape Shape(RetentionPreview p) => new(p.DatabaseExists, p.ActiveRecords);
}
