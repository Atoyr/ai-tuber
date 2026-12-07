namespace Medoz.AiTuber.Core;

/// <summary>Scoped history for duplicate avoidance plus bounded, reviewed topic recall.
/// A missing topic uses the newest approved stream note in this audience only.</summary>
public sealed record MemoryTopicContext(MemoryData History, string ReferencePrompt);

public partial class SharedMemory
{
    public MemoryTopicContext ForTopic(MemoryAudience audience, string? topic = null)
    {
        if (audience is not (MemoryAudience.Tweet or MemoryAudience.Blog or MemoryAudience.Reflect))
            throw new ArgumentException("This context is only for publishing and reflection.", nameof(audience));
        try
        {
            var history = Load(audience);
            topic ??= history.StreamNotes.LastOrDefault()?.Summary;
            // Stream context comes exclusively from ranked recall. Published history remains for deduplication.
            history.StreamNotes.Clear();
            string prompt = string.IsNullOrWhiteSpace(topic) ? "" : Store.RecallPrompt(new(topic, audience));
            return new(history, prompt);
        }
        catch (Exception)
        {
            // Unavailable/corrupt/wrong-persona stores never fall back to raw JSON or unscoped history.
            return new(new MemoryData(), "");
        }
    }
}
