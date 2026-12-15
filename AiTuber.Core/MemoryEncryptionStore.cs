using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Medoz.AiTuber.Core;

/// <summary>Encryption is enabled but the plaintext database has not been migrated yet. Nothing was changed.</summary>
public sealed class MemoryEncryptionMigrationRequiredException : IOException
{
    public MemoryEncryptionMigrationRequiredException(string message) : base(message) { }
}

/// <summary>Result of a verified copy (migration, rotation or plaintext export). Paths and fingerprints only.</summary>
public sealed record MemoryEncryptionResult(string Action, string DatabasePath, string? KeyId, int Records,
                                            string LogicalSha256, string? PreservedPath, IReadOnlyList<string> PlaintextCopiesRemaining);

/// <summary>Read-only view of which memory files exist. Never opens the database or prints key material.</summary>
public sealed record MemoryEncryptionStatus(bool EncryptionEnabled, string? KeyId, string? ExpectedKeyId, string ActiveDatabase,
                                            bool EncryptedDatabaseExists, bool PlaintextDatabaseExists, bool PlaintextSnapshotsExist,
                                            bool LegacyJsonExists, int LegacyMigrationBackups, IReadOnlyList<string> RetiredDatabases);

/// <summary>
/// Opt-in database encryption (docs/memory-encryption.md). Every operation works on a new staging copy, verifies it
/// (cipher active, integrity_check, logical SHA256 equal to the source, the old key/no key cannot open it) and only then
/// moves it into place without overwriting. The plaintext source is never modified or deleted.
/// </summary>
public sealed partial class SqliteMemoryStore
{
    private static readonly byte[] PlainHeader = "SQLite format 3\0"u8.ToArray();
    private string KeyIdSidecar => EncryptedDatabasePath + ".keyid";

    internal static SqliteConnection Connect(string path, MemoryDatabaseKey? key, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5, Password = key?.Passphrase ?? "",
        }.ToString());
        try
        {
            connection.Open();
            // A provider without encryption silently ignores PRAGMA key and would write plaintext: refuse instead.
            if (key is not null && Scalar(connection, null, "PRAGMA cipher") is not string { Length: > 0 })
                throw new MemoryKeyException("The SQLite provider has no encryption support; refusing to open an encrypted memory database.");
            // Read page 1 now so a wrong key fails here rather than in the middle of an operation.
            Scalar(connection, null, "SELECT count(*) FROM sqlite_master");
            return connection;
        }
        catch (SqliteException ex) when (key is not null && ex.SqliteErrorCode == 26)
        {
            connection.Dispose();
            throw new MemoryKeyException($"Key {key.KeyId} does not open '{Path.GetFileName(path)}' (wrong or rotated key, or not an encrypted file).", ex);
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>Fail closed on mixed states, so memories are never split between two files or resurrected.</summary>
    private void EnsureEncryptionLayout(bool checkFingerprint = true)
    {
        if (_key is null)
        {
            if (File.Exists(EncryptedDatabasePath))
                throw new MemoryKeyException("An encrypted memory database exists for this persona. Set MEMORY_DB_ENCRYPTION=1 with its key; " +
                    "the plaintext database is not used. To leave encryption, use `MemoryTool encryption export-plaintext`.");
            return;
        }
        if (!File.Exists(EncryptedDatabasePath) && File.Exists(PlaintextDatabasePath))
            throw new MemoryEncryptionMigrationRequiredException("Encryption is enabled but only the plaintext memory database exists. " +
                "Stop all apps and run `MemoryTool encryption migrate` (the plaintext file is preserved).");
        string? expected = checkFingerprint ? ExpectedKeyId() : null;
        if (expected is not null && expected != _key.KeyId)
            throw new MemoryKeyException($"The encrypted memory database expects key {expected}, but key {_key.KeyId} was supplied.");
        if (File.Exists(EncryptedDatabasePath) && HasPlaintextHeader(EncryptedDatabasePath))
            throw new MemoryKeyException("The encrypted memory database file is plaintext; refusing to use it.");
    }

    private void RecordNewEncryptedDatabase()
    {
        if (HasPlaintextHeader(EncryptedDatabasePath)) throw new MemoryKeyException("Encryption did not take effect; refusing to continue.");
        if (ExpectedKeyId() is null) WriteKeyIdSidecar(_key!.KeyId);
    }

    private string? ExpectedKeyId()
    {
        if (!File.Exists(KeyIdSidecar)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(KeyIdSidecar));
            string? id = doc.RootElement.GetProperty("keyId").GetString();
            return id is { Length: 16 } && id.All(Uri.IsHexDigit) ? id : throw new FormatException();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        { throw new MemoryKeyException("The key fingerprint file next to the encrypted database is damaged.", ex); }
    }

    private void WriteKeyIdSidecar(string keyId)
    {
        string temp = KeyIdSidecar + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new { format = 1, keyId }));
            File.Move(temp, KeyIdSidecar, overwrite: true); // Non-secret fingerprint only.
        }
        finally { DeleteIfCreated(temp); }
    }

    private static string HashShared(string path)
    {
        // SQLite keeps its own handle open for writing; share access while our write lock blocks other writers.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static bool HasPlaintextHeader(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[16];
        return file.ReadAtLeast(header, 16, throwOnEndOfStream: false) == 16 && header.SequenceEqual(PlainHeader);
    }

    private static readonly string[] CopyManagedKeys = ["snapshot_last", "snapshot_error", "encrypted_from_sha256", "encrypted_at", "decrypted_at"];
    private static bool IsCopyManaged(string key) => key.StartsWith(SnapshotPrefix, StringComparison.Ordinal) || CopyManagedKeys.Contains(key);

    /// <summary>Order-independent of file layout: schema, user_version, every memory row and every non-copy metadata row.</summary>
    internal static (string Sha256, int Records) LogicalDigest(SqliteConnection c)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(object? value)
        {
            string text = value switch
            {
                null or DBNull => "\u0000null",
                byte[] bytes => "b:" + Convert.ToHexString(bytes),
                IFormattable f => "n:" + f.ToString(null, CultureInfo.InvariantCulture),
                _ => "s:" + value,
            };
            hash.AppendData(Encoding.UTF8.GetBytes(text.Length.ToString(CultureInfo.InvariantCulture) + ":" + text));
        }
        Add(Scalar(c, null, "PRAGMA user_version"));
        using (var cmd = Command(c, null, "SELECT type,name,sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type,name"))
        using (var r = cmd.ExecuteReader()) while (r.Read()) for (int i = 0; i < 3; i++) Add(r.GetValue(i));
        int records = 0;
        using (var cmd = Command(c, null, "SELECT id,persona,kind,status,expires,audience,subject,sequence,summary,document FROM memories ORDER BY id"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) { records++; for (int i = 0; i < r.FieldCount; i++) Add(r.GetValue(i)); }
        using (var cmd = Command(c, null, "SELECT key,value FROM metadata ORDER BY key"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) if (!IsCopyManaged(r.GetString(0))) { Add(r.GetValue(0)); Add(r.GetValue(1)); }
        return (Convert.ToHexString(hash.GetHashAndReset()), records);
    }

    private void ValidateSource(SqliteConnection c)
    {
        if (Convert.ToInt64(Scalar(c, null, "PRAGMA user_version")) != 1 || Meta(c, null, "owner") != PersonaId ||
            (Scalar(c, null, "PRAGMA integrity_check") as string) != "ok")
            throw new InvalidDataException("Memory database owner, schema or integrity verification failed; nothing was changed.");
    }

    private static void RequireNoHotJournal(string path)
    {
        if (File.Exists(path + "-journal") || File.Exists(path + "-wal"))
            throw new IOException("A journal file exists. Stop all apps and open the store once normally so SQLite can recover it; nothing was changed.");
    }

    /// <summary>Backup into a new staging file opened with the source key, optionally adjust it, then rekey to the target.</summary>
    private static void CopyInto(string sourcePath, MemoryDatabaseKey? sourceKey, string stagingPath, MemoryDatabaseKey? targetKey,
                                 Action<SqliteConnection>? adjust = null)
    {
        using (new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var source = Connect(sourcePath, sourceKey, SqliteOpenMode.ReadOnly);
        using var destination = Connect(stagingPath, sourceKey, SqliteOpenMode.ReadWrite);
        source.BackupDatabase(destination);
        Exec(destination, null, "PRAGMA secure_delete=ON; PRAGMA synchronous=FULL;");
        adjust?.Invoke(destination);
        if (sourceKey?.KeyId != targetKey?.KeyId)
        {
            // Lowercase hex or empty: no quoting issues. rekey='' decrypts; rekey on a plaintext file encrypts it.
            Exec(destination, null, $"PRAGMA rekey='{targetKey?.Passphrase ?? ""}'");
        }
    }

    private static void VerifyCopy(string path, MemoryDatabaseKey? key, MemoryDatabaseKey? mustNotOpen, string expectedDigest, string personaId)
    {
        if ((key is null) != HasPlaintextHeader(path)) throw new InvalidDataException("Staging copy has the wrong encryption state.");
        using (var c = Connect(path, key, SqliteOpenMode.ReadOnly))
        {
            if ((Scalar(c, null, "PRAGMA integrity_check") as string) != "ok" || Meta(c, null, "owner") != personaId)
                throw new InvalidDataException("Staging copy failed integrity/owner verification.");
            if (LogicalDigest(c).Sha256 != expectedDigest) throw new InvalidDataException("Staging copy content differs from the source.");
        }
        if (key is not null)
        {
            // The previous key (or no key) must not open the new file.
            try
            {
                using var other = Connect(path, mustNotOpen, SqliteOpenMode.ReadOnly);
                throw new InvalidDataException("Staging copy is readable without the new key.");
            }
            catch (Exception ex) when (ex is MemoryKeyException or SqliteException) { }
        }
        using var flush = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        flush.Flush(flushToDisk: true);
    }

    private string Staging(string label) => Path.Combine(Path.GetDirectoryName(DatabasePath)!, $".{label}-{Guid.NewGuid():N}.sqlite3");

    private static void DeleteIfCreated(string path)
    {
        // Only the exact staging file reserved by this invocation (CreateNew) is removed.
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Plaintext → encrypted. Requires encryption enabled with a key, the plaintext DB present and no encrypted DB.
    /// Holds the legacy lock and a write transaction on the source (other writers time out) while copying and verifying.
    /// The plaintext DB, its snapshots, the legacy JSON and migration backups are left untouched and reported.
    /// </summary>
    public MemoryEncryptionResult MigrateToEncrypted()
    {
        if (_key is null) throw new InvalidOperationException("Set MEMORY_DB_ENCRYPTION=1 and provide a key before migrating.");
        if (File.Exists(EncryptedDatabasePath)) throw new IOException("An encrypted memory database already exists; nothing was overwritten.");
        if (!File.Exists(PlaintextDatabasePath)) throw new FileNotFoundException("No plaintext memory database to migrate.");
        RequireNoHotJournal(PlaintextDatabasePath);
        using var legacyLock = SafeFile.AcquireLock(_legacyPath + ".lock", SharedMemory.LockTimeout);
        using var writer = Connect(PlaintextDatabasePath, null, SqliteOpenMode.ReadWrite);
        using var hold = writer.BeginTransaction(deferred: false); // Blocks other writers until verification ends.
        string digest; int records;
        using (var reader = Connect(PlaintextDatabasePath, null, SqliteOpenMode.ReadOnly))
        {
            ValidateSource(reader);
            (digest, records) = LogicalDigest(reader);
        }
        string sourceHash = HashShared(PlaintextDatabasePath);
        string staging = Staging("encrypting");
        try
        {
            CopyInto(PlaintextDatabasePath, null, staging, _key, c =>
            {
                // Plaintext snapshot files stay with the plaintext DB; the encrypted store starts its own registry.
                using var tx = c.BeginTransaction(deferred: false);
                Exec(c, tx, "DELETE FROM metadata WHERE key LIKE 'snapshot:%' OR key IN ('snapshot_last','snapshot_error')");
                SetMeta(c, tx, "encrypted_from_sha256", sourceHash);
                SetMeta(c, tx, "encrypted_at", DateTimeOffset.UtcNow.ToString("O"));
                tx.Commit();
            });
            VerifyCopy(staging, _key, null, digest, PersonaId);
            if (HashShared(PlaintextDatabasePath) != sourceHash) throw new InvalidDataException("Source changed during migration; aborted.");
            File.Move(staging, EncryptedDatabasePath, overwrite: false);
            WriteKeyIdSidecar(_key.KeyId);
        }
        catch { DeleteIfCreated(staging); throw; }
        hold.Rollback();
        return new("migrate", EncryptedDatabasePath, _key.KeyId, records, digest, PlaintextDatabasePath, PlaintextCopies());
    }

    /// <summary>
    /// Re-encrypts with <paramref name="newKey"/> into a verified copy, then renames the current file to
    /// <c>.retired-&lt;oldKeyId&gt;-&lt;time&gt;</c> (kept, still readable with the old key) and moves the copy into place.
    /// The rename fails while another process has the database open. The caller replaces the key file afterwards.
    /// Snapshots keep their old key id; restore them with the retired key file.
    /// </summary>
    public MemoryEncryptionResult RotateKey(MemoryDatabaseKey newKey)
    {
        ArgumentNullException.ThrowIfNull(newKey);
        if (_key is null) throw new InvalidOperationException("Key rotation requires encryption to be enabled.");
        if (newKey.KeyId == _key.KeyId) throw new ArgumentException("The new key equals the current key.");
        if (!File.Exists(EncryptedDatabasePath)) throw new FileNotFoundException("No encrypted memory database to rotate.");
        EnsureEncryptionLayout();
        RequireNoHotJournal(EncryptedDatabasePath);
        using var legacyLock = SafeFile.AcquireLock(_legacyPath + ".lock", SharedMemory.LockTimeout);
        string staging = Staging("rekeying");
        string retired = EncryptedDatabasePath + $".retired-{_key.KeyId}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        string digest; int records;
        try
        {
            using (var writer = Connect(EncryptedDatabasePath, _key, SqliteOpenMode.ReadWrite))
            using (var hold = writer.BeginTransaction(deferred: false))
            {
                using (var reader = Connect(EncryptedDatabasePath, _key, SqliteOpenMode.ReadOnly))
                {
                    ValidateSource(reader);
                    (digest, records) = LogicalDigest(reader);
                }
                CopyInto(EncryptedDatabasePath, _key, staging, newKey);
                VerifyCopy(staging, newKey, _key, digest, PersonaId);
                hold.Rollback();
            }
            File.Move(EncryptedDatabasePath, retired, overwrite: false);
        }
        catch { DeleteIfCreated(staging); throw; }
        bool installed = false;
        try
        {
            // Detect a write that slipped in between releasing the lock and the rename.
            using (var check = Connect(retired, _key, SqliteOpenMode.ReadOnly))
                if (LogicalDigest(check).Sha256 != digest) throw new InvalidDataException("Database changed during rotation; rolled back.");
            File.Move(staging, EncryptedDatabasePath, overwrite: false);
            installed = true;
            WriteKeyIdSidecar(newKey.KeyId);
        }
        catch
        {
            // Fingerprint publication can fail after installing the new DB. Restore the old active DB;
            // never leave the caller believing rotation failed while the database requires the new key.
            if (installed) File.Move(EncryptedDatabasePath, staging, overwrite: false);
            if (!File.Exists(EncryptedDatabasePath)) File.Move(retired, EncryptedDatabasePath, overwrite: false);
            DeleteIfCreated(staging);
            throw;
        }
        return new("rotate", EncryptedDatabasePath, newKey.KeyId, records, digest, retired, PlaintextCopies());
    }

    /// <summary>Opens the encrypted DB read-only with the configured key and checks integrity. No changes.</summary>
    public MemoryEncryptionResult VerifyEncrypted()
    {
        if (_key is null) throw new InvalidOperationException("Encryption is not enabled.");
        // Verify actual decryption even when a crash left a stale/damaged sidecar. Normal opens still fail closed.
        EnsureEncryptionLayout(checkFingerprint: false);
        if (!File.Exists(EncryptedDatabasePath)) throw new FileNotFoundException("No encrypted memory database.");
        using var c = Connect(EncryptedDatabasePath, _key, SqliteOpenMode.ReadOnly);
        ValidateSource(c);
        var (digest, records) = LogicalDigest(c);
        return new("verify", EncryptedDatabasePath, _key.KeyId, records, digest, null, PlaintextCopies());
    }

    /// <summary>Leave encryption: decrypted, verified copy into a NEW directory (like restore). The encrypted DB is kept.</summary>
    public MemoryEncryptionResult ExportPlaintext(string destinationLegacyPath)
    {
        if (_key is null) throw new InvalidOperationException("Encryption is not enabled.");
        EnsureEncryptionLayout();
        if (!File.Exists(EncryptedDatabasePath)) throw new FileNotFoundException("No encrypted memory database.");
        var target = new SqliteMemoryStore(destinationLegacyPath, PersonaId, _policy with { EncryptionEnabled = false, DatabaseKey = null, KeyFile = null }, _filter);
        string directory = Path.GetDirectoryName(target.DatabasePath)!;
        if (Directory.Exists(directory) || File.Exists(directory)) throw new IOException("Export requires a new destination directory.");
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(directory, $".decrypting-{Guid.NewGuid():N}.sqlite3");
        string digest; int records;
        using (var c = Connect(EncryptedDatabasePath, _key, SqliteOpenMode.ReadOnly))
        {
            ValidateSource(c);
            (digest, records) = LogicalDigest(c);
        }
        try
        {
            CopyInto(EncryptedDatabasePath, _key, staging, null, c =>
            {
                using var tx = c.BeginTransaction(deferred: false);
                Exec(c, tx, "DELETE FROM metadata WHERE key LIKE 'snapshot:%' OR key IN ('snapshot_last','snapshot_error')");
                SetMeta(c, tx, "decrypted_at", DateTimeOffset.UtcNow.ToString("O"));
                tx.Commit();
            });
            VerifyCopy(staging, null, null, digest, PersonaId);
            File.Move(staging, target.DatabasePath, overwrite: false);
        }
        catch { DeleteIfCreated(staging); throw; }
        return new("export-plaintext", target.DatabasePath, null, records, digest, EncryptedDatabasePath, [target.DatabasePath]);
    }

    public MemoryEncryptionStatus EncryptionStatusReport()
    {
        string directory = Path.GetDirectoryName(EncryptedDatabasePath)!;
        string[] retired = Directory.Exists(directory)
            ? Directory.GetFiles(directory, Path.GetFileName(EncryptedDatabasePath) + ".retired-*").Select(f => Path.GetFileName(f)).ToArray()
            : [];
        string? expected = null;
        try { expected = ExpectedKeyId(); } catch (MemoryKeyException) { expected = "damaged"; }
        return new(_key is not null, _key?.KeyId, expected, Path.GetFileName(DatabasePath), File.Exists(EncryptedDatabasePath),
            File.Exists(PlaintextDatabasePath), Directory.Exists(PlaintextDatabasePath + ".snapshots"), File.Exists(_legacyPath),
            LegacyBackupCount(), retired);
    }

    private int LegacyBackupCount()
    {
        string directory = Path.GetDirectoryName(_legacyPath)!;
        return Directory.Exists(directory) ? Directory.GetFiles(directory, Path.GetFileName(_legacyPath) + ".migration-*.bak").Length : 0;
    }

    /// <summary>Plaintext copies that encryption does not cover. Reported for the operator; never deleted here.</summary>
    private IReadOnlyList<string> PlaintextCopies()
    {
        var list = new List<string>();
        if (File.Exists(PlaintextDatabasePath)) list.Add(PlaintextDatabasePath);
        if (Directory.Exists(PlaintextDatabasePath + ".snapshots")) list.Add(PlaintextDatabasePath + ".snapshots");
        if (File.Exists(_legacyPath)) list.Add(_legacyPath);
        string directory = Path.GetDirectoryName(_legacyPath)!;
        if (Directory.Exists(directory)) list.AddRange(Directory.GetFiles(directory, Path.GetFileName(_legacyPath) + ".migration-*.bak"));
        return list;
    }
}
