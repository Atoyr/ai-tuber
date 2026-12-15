using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Medoz.AiTuber.Core;

/// <summary>
/// 256-bit key for the opt-in encrypted memory database (SQLite3 Multiple Ciphers, default cipher ChaCha20-Poly1305).
/// The raw key never appears in ToString, logs, JSON status or exceptions; only <see cref="KeyId"/> (a one-way
/// fingerprint used to detect a wrong/rotated key) is shown. See docs/memory-encryption.md.
/// </summary>
public sealed class MemoryDatabaseKey
{
    private readonly byte[] _key;

    private MemoryDatabaseKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new MemoryKeyException("A memory database key must be exactly 32 bytes (64 hex characters).");
        _key = key.ToArray();
    }

    public static MemoryDatabaseKey Generate() => new(RandomNumberGenerator.GetBytes(32));

    public static MemoryDatabaseKey FromBytes(ReadOnlySpan<byte> key) => new(key);

    public static MemoryDatabaseKey FromHex(string hex)
    {
        string trimmed = (hex ?? "").Trim();
        if (trimmed.Length != 64 || !trimmed.All(Uri.IsHexDigit))
            throw new MemoryKeyException("MEMORY_DB_KEY must be 64 hex characters (32 bytes).");
        return new(Convert.FromHexString(trimmed));
    }

    /// <summary>Non-secret fingerprint (16 hex). Safe to print and store next to the database.</summary>
    public string KeyId =>
        Convert.ToHexString(SHA256.HashData([.. "aituber-memory-key-id\n"u8, .. _key]))[..16].ToLowerInvariant();

    /// <summary>Passed to sqlite3mc's <c>PRAGMA key</c>. Only lowercase hex characters, so it never needs escaping.</summary>
    internal string Passphrase => Convert.ToHexString(_key).ToLowerInvariant();

    internal byte[] ExportBytes() => _key.ToArray();

    public override string ToString() => $"MemoryDatabaseKey(keyId={KeyId})";
}

/// <summary>Key missing, unreadable, malformed or not matching the encrypted database. Fails closed.</summary>
public sealed class MemoryKeyException : IOException
{
    public MemoryKeyException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Key file for one persona. On Windows the key is wrapped with DPAPI (CurrentUser), so the file is useless on
/// another account/machine. A recovery file (<see cref="WriteRecovery"/>) is unwrapped and must be moved to offline
/// storage by the operator. Files are always created with CreateNew and never overwritten.
/// </summary>
public static class MemoryKeyFile
{
    public const string ProtectionDpapi = "dpapi-current-user";
    public const string ProtectionNone = "none";
    private const int MaxFileBytes = 16 * 1024;
    private static readonly byte[] Entropy = "Medoz.AiTuber.MemoryDatabaseKey.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Envelope(int Format, string Persona, string KeyId, string Protection, string Data, DateTimeOffset Created);

    /// <summary>Default location outside the repository and data/ directory, so copying data/ never copies the key.</summary>
    public static string DefaultPath(string personaId)
    {
        if (string.IsNullOrEmpty(personaId) || personaId.Length > 128 ||
            personaId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')))
            throw new ArgumentException("Key file persona must contain only ASCII letters, digits, '-' or '_'.");
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "ai-tuber", "keys", personaId + ".memory-key.json");
    }

    /// <summary>Resolution order: explicit key (MEMORY_DB_KEY) → key file (MEMORY_DB_KEY_FILE or default path).
    /// Returns null when encryption is disabled. Throws when enabled and no usable key exists.</summary>
    public static MemoryDatabaseKey? Resolve(MemoryPolicy policy, string personaId)
    {
        if (!policy.EncryptionEnabled) return null;
        if (policy.DatabaseKey is not null) return policy.DatabaseKey;
        string path = ResolvePath(policy, personaId);
        if (!File.Exists(path))
            throw new MemoryKeyException(
                $"Memory encryption is enabled but no key file exists at '{path}'. " +
                "Create one with `MemoryTool key init`, restore it with `MemoryTool key import`, or disable MEMORY_DB_ENCRYPTION.");
        return Read(path, personaId);
    }

    public static string ResolvePath(MemoryPolicy policy, string personaId) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(policy.KeyFile) ? DefaultPath(personaId) : policy.KeyFile);

    public static MemoryDatabaseKey Read(string path, string personaId)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new MemoryKeyException($"Key file not found: '{path}'.");
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.Length > MaxFileBytes)
                throw new MemoryKeyException("Key file must be a small regular file (links are not followed).");
            var envelope = JsonSerializer.Deserialize<Envelope>(File.ReadAllText(path))
                ?? throw new MemoryKeyException("Key file is empty.");
            if (envelope.Format != 1) throw new MemoryKeyException("Unsupported key file format.");
            if (envelope.Persona != personaId) throw new MemoryKeyException("Key file belongs to another persona.");
            byte[] data = Convert.FromBase64String(envelope.Data);
            byte[] raw = envelope.Protection switch
            {
                ProtectionDpapi when OperatingSystem.IsWindows() => Unprotect(data),
                ProtectionDpapi => throw new MemoryKeyException("A DPAPI key file can only be opened by the same Windows user."),
                ProtectionNone => RequirePrivate(path, data),
                _ => throw new MemoryKeyException("Unknown key protection."),
            };
            MemoryDatabaseKey key;
            try { key = MemoryDatabaseKey.FromBytes(raw); }
            finally { CryptographicOperations.ZeroMemory(raw); }
            if (key.KeyId != envelope.KeyId) throw new MemoryKeyException("Key file is damaged (fingerprint mismatch).");
            return key;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or CryptographicException or NotSupportedException)
        {
            // Never echo file contents.
            throw new MemoryKeyException($"Key file '{path}' is unreadable ({ex.GetType().Name}).", ex);
        }
    }

    /// <summary>Protected (DPAPI on Windows) key file for normal operation. Never overwrites an existing file.</summary>
    public static void Write(string path, MemoryDatabaseKey key, string personaId) =>
        WriteEnvelope(path, key, personaId, protect: OperatingSystem.IsWindows());

    /// <summary>Unwrapped recovery copy. Move it to offline storage (password manager / removable media) and delete
    /// the local copy; anyone with this file can read the encrypted memory.</summary>
    public static void WriteRecovery(string path, MemoryDatabaseKey key, string personaId) =>
        WriteEnvelope(path, key, personaId, protect: false);

    private static void WriteEnvelope(string path, MemoryDatabaseKey key, string personaId, bool protect)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] raw = key.ExportBytes();
        try
        {
            byte[] data = protect && OperatingSystem.IsWindows() ? Protect(raw) : raw.ToArray();
            var envelope = new Envelope(1, personaId, key.KeyId, protect ? ProtectionDpapi : ProtectionNone,
                Convert.ToBase64String(data), DateTimeOffset.UtcNow);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = OperatingSystem.IsWindows() && !protect
                ? CreatePrivateRecovery(path) : new FileStream(path, options);
            stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, Json)));
            stream.Flush(flushToDisk: true);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivateRecovery(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new MemoryKeyException("Unable to determine recovery key owner.");
        var acl = new FileSecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        // Set permissions at creation, before writing even the first byte.
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.None, acl);
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyPrivateRecovery(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new FileInfo(path).GetAccessControl();
        var allowed = new HashSet<SecurityIdentifier>
        {
            identity.User ?? throw new MemoryKeyException("Unable to determine recovery key owner."),
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !allowed.Contains(owner) || acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                    !allowed.Contains((SecurityIdentifier)rule.IdentityReference)))
            throw new MemoryKeyException("The recovery file must have a private Windows ACL.");
    }

    private static byte[] RequirePrivate(string path, byte[] data)
    {
        if (OperatingSystem.IsWindows()) VerifyPrivateRecovery(path);
        else
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0)
                throw new MemoryKeyException("Unprotected key file must not be readable by group/others (chmod 600).");
        }
        return data;
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(byte[] raw) => ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}
