namespace Medoz.Live;

/// <summary>キュー上限で破棄した件数を公開するコメントソース (Studio の状態表示・通知用)。</summary>
public interface IDropCounter
{
    /// <summary>上限超過・不正入力で破棄したコメントの累計件数。</summary>
    long DroppedCount { get; }
}

/// <summary>
/// 上限付きのコメントキュー (スレッドセーフ)。上限を超えたら**古いものから**破棄し、破棄数を数える
/// (配信中は新しいコメントほど価値が高いため)。本文・著者名は <see cref="CommentLimits"/> で切り詰める。
/// Manual / Twitch / YouTube の各ソースで共用する。
/// </summary>
public sealed class BoundedCommentQueue : IDropCounter
{
    /// <summary>既定のキュー上限。</summary>
    public const int DefaultCapacity = 200;

    private readonly object _lock = new();
    private readonly Queue<Comment> _queue = new();
    // Keep IDs after Drain so a reconnect or overlapping page cannot replay a comment.
    private readonly HashSet<(string, string)> _seen = new();
    private readonly Queue<(string, string)> _recent = new();
    private long _dropped;

    public int Capacity { get; }

    public BoundedCommentQueue(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        Capacity = capacity;
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>新規コメントが受理された直後に発火する。</summary>
    public event Action? CommentArrived;

    public int Count
    {
        get { lock (_lock) { return _queue.Count; } }
    }

    /// <summary>1件積む。空の本文は破棄 (false)。上限超過時は最古を破棄して積む。</summary>
    public bool Enqueue(Comment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        Comment? normalized = CommentLimits.Normalize(comment);
        if (normalized is null)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }
        lock (_lock)
        {
            if (normalized.Source is "twitch" or "youtube" && normalized.Id is { Length: > 0 } id)
            {
                var key = (normalized.Source, id);
                if (id.Length > 512 || !_seen.Add(key))
                {
                    Interlocked.Increment(ref _dropped);
                    return false;
                }
                _recent.Enqueue(key);
                if (_recent.Count > Math.Max(Capacity, 1024)) _seen.Remove(_recent.Dequeue());
            }
            _queue.Enqueue(normalized);
            while (_queue.Count > Capacity)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _dropped);
            }
        }
        try { CommentArrived?.Invoke(); } catch { /* 通知先の例外で受信を止めない */ }
        return true;
    }

    /// <summary>古い順に最大 max 件取り出す。</summary>
    public IReadOnlyList<Comment> Drain(int max)
    {
        if (max <= 0)
        {
            return Array.Empty<Comment>();
        }
        var picked = new List<Comment>();
        lock (_lock)
        {
            while (picked.Count < max && _queue.Count > 0)
            {
                picked.Add(_queue.Dequeue());
            }
        }
        return picked;
    }
}

/// <summary>
/// 外部入力 (コメント) の長さ・文字の制限。外部由来の文字列は参照データとして扱い、
/// 改行・制御文字・区切り記号を無害化して LLM への区切りを壊させない (design.md「プロンプトと信頼境界」)。
/// </summary>
public static class CommentLimits
{
    /// <summary>コメント本文の最大文字数 (超過分は切り詰める)。</summary>
    public const int MaxMessageLength = 200;

    /// <summary>著者名の最大文字数。</summary>
    public const int MaxAuthorLength = 40;

    /// <summary>空なら null、それ以外は長さ制限・無害化したコメントを返す。</summary>
    public static Comment? Normalize(Comment comment)
    {
        string message = Sanitize(comment.Message, MaxMessageLength);
        if (message.Length == 0)
        {
            return null;
        }
        string author = Sanitize(comment.Author, MaxAuthorLength);
        // 出所メタデータ (Id / Source / SentAt) は保持する (重複排除・鮮度判定に使う)
        return comment with { Author = author.Length == 0 ? "(名無し)" : author, Message = message };
    }

    /// <summary>改行・制御文字を空白に、区切りに使う記号を全角に置き換え、前後空白を除いて切り詰める。</summary>
    public static string Sanitize(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var chars = new char[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            chars[i] = char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c switch
            {
                '<' => '＜',
                '>' => '＞',
                _ => c,
            };
        }
        string cleaned = new string(chars).Trim();
        if (cleaned.Length > maxLength)
        {
            // サロゲートペアの途中で切らない
            int cut = maxLength;
            if (char.IsHighSurrogate(cleaned[cut - 1]))
            {
                cut--;
            }
            cleaned = cleaned[..cut] + "…";
        }
        return cleaned;
    }
}
