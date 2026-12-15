using System.Text.Json.Serialization;

namespace Medoz.AiTuber.Core;

[Flags]
public enum MemoryAudience { Operator = 0, Live = 1, Tweet = 2, Blog = 4, Reflect = 8, Public = 15 }
public enum MemoryStatus { Pending, Approved, Deleted }
public enum MemoryCertainty { Unknown, Reported, Inferred, Confirmed }

/// <summary>Stable provider identity, never a display name. Raw IDs are not persisted.</summary>
public sealed record ViewerIdentity(string Platform, string StableId);

public sealed record MemoryPolicy
{
    public int RetentionDays { get; init; } = 90;
    public int BackupRetentionDays { get; init; } = 7;
    /// <summary>0 disables automatic snapshots; otherwise create at most one per interval, on store use.</summary>
    public int SnapshotIntervalHours { get; init; }
    public bool ViewerMemoryEnabled { get; init; }
    public string ViewerNotice { get; init; } = "";
    public string ViewerDeletionInstructions { get; init; } = "";
    /// <summary>Opt-in (MEMORY_DB_ENCRYPTION=1). Uses memory.enc.sqlite3 and never reads/writes the plaintext DB.</summary>
    public bool EncryptionEnabled { get; init; }
    /// <summary>MEMORY_DB_KEY_FILE. Null means <see cref="MemoryKeyFile.DefaultPath"/>.</summary>
    public string? KeyFile { get; init; }
    /// <summary>MEMORY_DB_KEY (64 hex). Takes precedence over the key file. ToString is redacted; never serialized.</summary>
    [JsonIgnore]
    public MemoryDatabaseKey? DatabaseKey { get; init; }
    public void Validate()
    {
        if (!EncryptionEnabled && (DatabaseKey is not null || !string.IsNullOrWhiteSpace(KeyFile)))
            throw new ArgumentException("MEMORY_DB_KEY / MEMORY_DB_KEY_FILE require MEMORY_DB_ENCRYPTION=1.");
        if (RetentionDays is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(RetentionDays));
        if (BackupRetentionDays is < 0 or > 3650) throw new ArgumentOutOfRangeException(nameof(BackupRetentionDays));
        if (SnapshotIntervalHours is < 0 or > 8760) throw new ArgumentOutOfRangeException(nameof(SnapshotIntervalHours));
        if (ViewerMemoryEnabled && (string.IsNullOrWhiteSpace(ViewerNotice) || string.IsNullOrWhiteSpace(ViewerDeletionInstructions)))
            throw new ArgumentException("Viewer memory requires a public notice and deletion instructions.");
    }
}

public sealed record MemoryRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string PersonaId { get; init; } = "";
    public string Kind { get; init; } = "event";
    public string Summary { get; init; } = "";
    public string SourceSession { get; init; } = "unknown";
    public string SourceEvent { get; init; } = "unknown";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; init; }
    public MemoryAudience Audience { get; init; } = MemoryAudience.Operator;
    public MemoryCertainty Certainty { get; init; } = MemoryCertainty.Unknown;
    public MemoryStatus Status { get; init; } = MemoryStatus.Pending;
    public string? SubjectKey { get; init; }
    public string? FactKey { get; init; }
    /// <summary>Restricted extractor value; null for legacy/operator-specified facts.</summary>
    public string? FactValue { get; init; }
    public string? RelatedId { get; init; }
    public string? Relation { get; init; }
    /// <summary>Opt-in LLM semantic review state: null (not run), "reviewed" or "failed". Never approval.</summary>
    public string? SemanticReview { get; init; }
    /// <summary>Operator-review proposals from semantic review. Not used for recall or automatic conflict keys.</summary>
    public IReadOnlyList<MemoryFactProposal>? ProposedFacts { get; init; }
    public int Revision { get; init; } = 1;
    // Original legacy order/date is retained for exact migration verification and compatibility.
    public string? LegacyDate { get; init; }
    public long Sequence { get; init; }
}

/// <summary>Fact proposal whose evidence is an exact quote of the memory summary. Review-only metadata.</summary>
public sealed record MemoryFactProposal(string Attribute, string Value, string Evidence);

public sealed record MemoryRecall(string Topic, MemoryAudience Audience, ViewerIdentity? Viewer = null,
                                  int MaxCount = 4, int MaxCharacters = 1600);

public sealed class MemoryConflictException : InvalidOperationException
{
    public MemoryConflictException() : base("Memory changed; reload before reviewing or deleting it.") { }
}
