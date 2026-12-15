using System.Globalization;
using System.Text.Json.Serialization;

namespace Medoz.AiTuber.Core;

/// <summary>配信メモ1件。JSONキーは Python版 memory.json と互換</summary>
public record StreamNote(
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("summary")] string Summary);

/// <summary>公開したブログ記事1件の記録 (重複回避用)</summary>
public record PostNote(
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("title")] string Title);

/// <summary>data/memory.json の中身</summary>
public class MemoryData
{
    [JsonPropertyName("stream_notes")]
    public List<StreamNote> StreamNotes { get; set; } = new();

    /// <summary>直近ツイート本文 (新しい順)</summary>
    [JsonPropertyName("recent_tweets")]
    public List<string> RecentTweets { get; set; } = new();

    /// <summary>直近に公開したブログ記事 (新しい順)</summary>
    [JsonPropertyName("recent_posts")]
    public List<PostNote> RecentPosts { get; set; } = new();
}

/// <summary>
/// SQLite-backed shared history and reviewed memories. The legacy JSON path is an import source,
/// never an output file. Generated live summaries are pending candidates until operator review.
/// </summary>
public partial class SharedMemory
{
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private readonly int _recentTweetsKeep;
    public string FilePath { get; }
    public SqliteMemoryStore Store { get; }

    public SharedMemory(string path, int recentTweetsKeep = 20, string? personaId = null,
                        MemoryPolicy? policy = null, ModerationFilter? filter = null)
    {
        FilePath = path;
        if (recentTweetsKeep is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(recentTweetsKeep));
        _recentTweetsKeep = recentTweetsKeep;
        Store = new SqliteMemoryStore(path, personaId ?? "default", policy, filter);
    }

    // Compatibility history comes from SQLite. Original JSON is a preserved import source only.
    public MemoryData Load() => Store.LoadLegacy();
    public MemoryData Load(MemoryAudience audience, bool readOnly = true)
    {
        var data = Store.LoadLegacy(audience, readOnly);
        // Publishing/reflection context remains bounded even when a large legacy file was imported.
        data.StreamNotes = data.StreamNotes.TakeLast(10).ToList();
        data.RecentTweets = data.RecentTweets.Take(_recentTweetsKeep).ToList();
        data.RecentPosts = data.RecentPosts.Take(10).ToList();
        return data;
    }
    public void Save(MemoryData memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        Update(data =>
        {
            data.StreamNotes = memory.StreamNotes;
            data.RecentTweets = memory.RecentTweets;
            data.RecentPosts = memory.RecentPosts;
        });
    }
    public MemoryData Update(Action<MemoryData> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return Store.UpdateLegacy(mutate);
    }

    /// <summary>Explicit operator/compatibility history insertion. Generated summaries use AddStreamCandidate.</summary>
    public void AddStreamNote(string summary) => AddStreamNote(summary, DateTime.Now);
    public void AddStreamNote(string summary, DateTime now) => Update(memory =>
    {
        memory.StreamNotes.Add(new StreamNote(now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), summary));
        if (memory.StreamNotes.Count > 10) memory.StreamNotes.RemoveRange(0, memory.StreamNotes.Count - 10);
    });
    public MemoryRecord AddStreamCandidate(string summary, string sessionId) =>
        Store.AddCandidate(summary, sessionId, "played-summary", MemoryAudience.Public, kind: "stream");
    public void AddPost(string title) => AddPost(title, DateTime.Now);
    public void AddPost(string title, DateTime now) => Update(memory =>
    {
        memory.RecentPosts.Insert(0, new PostNote(now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), title));
        if (memory.RecentPosts.Count > 10) memory.RecentPosts.RemoveRange(10, memory.RecentPosts.Count - 10);
    });
    internal void RecordPublication(string id, string kind, string text, DateTimeOffset date) =>
        Store.UpdateLegacy(data =>
        {
            if (date.AddDays(Store.Policy.RetentionDays) <= DateTimeOffset.UtcNow) return;
            if (kind == "tweet")
            {
                data.RecentTweets.Insert(0, text);
                data.RecentTweets = data.RecentTweets.Take(_recentTweetsKeep).ToList();
            }
            else
            {
                data.RecentPosts.Insert(0, new(date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), text));
                data.RecentPosts = data.RecentPosts.Take(10).ToList();
            }
        }, id);

    public void AddTweet(string text) => Update(memory =>
    {
        memory.RecentTweets.Insert(0, text);
        if (memory.RecentTweets.Count > _recentTweetsKeep) memory.RecentTweets.RemoveRange(_recentTweetsKeep, memory.RecentTweets.Count - _recentTweetsKeep);
    });
}

public sealed class MemoryCorruptedException : IOException
{
    public MemoryCorruptedException(string message, Exception inner) : base(message, inner) { }
}
