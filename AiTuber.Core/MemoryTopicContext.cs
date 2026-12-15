namespace Medoz.AiTuber.Core;

/// <summary>Scoped history for duplicate avoidance plus bounded, reviewed topic recall.
/// A missing topic uses the newest approved stream note in this audience only.</summary>
public sealed record MemoryTopicContext(MemoryData History, string ReferencePrompt, bool HistoryAvailable = true, bool RecallAvailable = true);

public partial class SharedMemory
{
    public MemoryTopicContext ForTopic(MemoryAudience audience, string? topic = null, bool readOnly = true)
    {
        if (audience is not (MemoryAudience.Tweet or MemoryAudience.Blog or MemoryAudience.Reflect))
            throw new ArgumentException("This context is only for publishing and reflection.", nameof(audience));
        MemoryData history;
        try
        {
            if (!readOnly && !File.Exists(Store.DatabasePath)) Store.Initialize();
            history = Load(audience);
        }
        catch (Exception) { return new(new(), "", false, false); }
        topic ??= history.StreamNotes.LastOrDefault()?.Summary;
        history.StreamNotes.Clear();
        if (string.IsNullOrWhiteSpace(topic)) return new(history, "");
        try
        {
            return new(history, Store.RecallPrompt(new(topic, audience), readOnly, throwOnError: true));
        }
        catch (Exception) { return new(history, "", RecallAvailable: false); }
    }
}
