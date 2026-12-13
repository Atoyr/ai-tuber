namespace Medoz.Live;

/// <summary>1ターンで何に反応するか。</summary>
public enum TopicKind
{
    /// <summary>候補なし (待つ)。</summary>
    None,

    /// <summary>一時停止中 (候補は保持したまま)。</summary>
    Paused,

    /// <summary>コメントに返答する。</summary>
    Comments,

    /// <summary>最新の画面を実況する。</summary>
    Screen,

    /// <summary>無言が続いたのでフリートーク。</summary>
    FreeTalk,

    /// <summary>ゲームから直接届いた状態の変化を実況する。</summary>
    Game,
}

/// <summary>キャプチャした画面 1 枚。最新の 1 枚だけを保持し、古いものは蓄積しない。</summary>
public sealed record ScreenFrame(string Id, DateTimeOffset CapturedAt, byte[] Jpeg, string MediaType = "image/jpeg");

/// <summary>選択待ちのコメント (入力イベント)。</summary>
/// <param name="EventId">イベント ID (プラットフォーム ID があればそれ、無ければ採番)。</param>
/// <param name="Comment">本文と出所。</param>
/// <param name="ReceivedAt">このセッションが受け取った時刻。</param>
/// <param name="FirstSeen">このセッションで初めて発言した作者か。</param>
public sealed record PendingComment(string EventId, Comment Comment, DateTimeOffset ReceivedAt, bool FirstSeen)
{
    /// <summary>鮮度の基準時刻。投稿時刻が受信時刻より古ければ投稿時刻 (再接続で古いコメントが届いた場合)。</summary>
    public DateTimeOffset Origin => Comment.SentAt is DateTimeOffset sent && sent < ReceivedAt ? sent : ReceivedAt;
}

/// <summary>
/// 話題選択の重みと期限。既定値は暫定で、実機の配信で調整する (design.md「表現と話題選択」)。
/// </summary>
public sealed record TopicSelectionOptions
{
    /// <summary>この秒数より古いコメントは破棄する (返答しても会話にならないため)。</summary>
    public double CommentMaxAgeSec { get; init; } = 90;

    /// <summary>この秒数より古い画面は実況しない。</summary>
    public double ScreenMaxAgeSec { get; init; } = 20;

    /// <summary>コメントが続いても、このターン数ごとに画面実況を割り込ませる (画面側の飢餓防止)。</summary>
    public int ScreenAfterCommentTurns { get; init; } = 3;

    /// <summary>画面実況どうしの最短間隔 (秒)。</summary>
    public double ScreenMinIntervalSec { get; init; } = 12;

    /// <summary>1ターンで LLM に渡すコメントの最大件数。</summary>
    public int MaxCommentsPerTurn { get; init; } = 5;

    /// <summary>1ターンに同じ作者から選ぶ最大件数 (連投の抑制)。</summary>
    public int MaxPerAuthorPerTurn { get; init; } = 1;

    /// <summary>選択待ちコメントの上限。超えたら古いものから破棄する。</summary>
    public int PendingCapacity { get; init; } = 200;

    /// <summary>初見の加点。</summary>
    public double FirstSeenWeight { get; init; } = 2;

    /// <summary>質問 (? を含む) の加点。</summary>
    public double QuestionWeight { get; init; } = 1;

    /// <summary>待ち時間 1 分あたりの加点 (古くから待つコメントを選ばれやすくする)。</summary>
    public double WaitWeightPerMinute { get; init; } = 3;

    /// <summary>直前のターンで選ばれた作者の減点 (連投で独占させない)。</summary>
    public double RecentAuthorPenalty { get; init; } = 1.5;

    /// <summary>無言がこの秒数を超えたらフリートーク。</summary>
    public double FreetalkAfterSec { get; init; } = 45;

    /// <summary>フリートークを行うか。</summary>
    public bool FreetalkEnabled { get; init; } = true;
}

/// <summary>選択結果。<see cref="Reason"/> は選択理由 (Studio と検証用)。</summary>
public sealed record TopicDecision(TopicKind Kind, IReadOnlyList<PendingComment> Comments, ScreenFrame? Screen, string Reason)
{
    public static TopicDecision Nothing(string reason) => new(TopicKind.None, Array.Empty<PendingComment>(), null, reason);

    /// <summary>選ばれた入力イベントの ID。</summary>
    public IReadOnlyList<string> EventIds => Kind switch
    {
        TopicKind.Comments => Comments.Select(c => c.EventId).ToArray(),
        TopicKind.Screen when Screen is not null => new[] { Screen.Id },
        _ => Array.Empty<string>(),
    };
}

/// <summary>選択器の累計カウンタ。</summary>
public sealed record TopicCounters(long Expired, long Duplicates, long Overflow, long StaleScreens, int Pending);

/// <summary>
/// コメントと画面の話題選択 (TODO.md 第3段階「話題の選択」)。スレッドセーフ。
///
/// 判断順 (design.md):
/// 1. 一時停止は最優先 (候補は保持)
/// 2. 有効なコメントがあれば、鮮度・質問・初見・待ち時間と連投制限で選ぶ。
///    ただしコメントが <see cref="TopicSelectionOptions.ScreenAfterCommentTurns"/> ターン続き、有効な画面があれば画面を選ぶ
/// 3. コメントが無ければ、期限内でまだ実況していない画面
/// 4. どちらも無く無言が続いたらフリートーク
///
/// 期限切れコメント・期限切れ画面は捨てる。同じ ID のコメント (再接続・再試行による重複) は 1 度しか受け付けない。
/// </summary>
public sealed class TopicSelector
{
    private readonly object _lock = new();
    private readonly List<PendingComment> _pending = new();
    private readonly HashSet<string> _recentIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentIdOrder = new();
    private readonly int _recentIdCapacity;
    private readonly HashSet<string> _seenAuthors = new(StringComparer.Ordinal);
    private HashSet<string> _lastTurnAuthors = new(StringComparer.Ordinal);
    private TopicSelectionOptions _options;
    private ScreenFrame? _screen;
    private string? _lastScreenId;
    private DateTimeOffset? _lastScreenTurnAt;
    private DateTimeOffset _lastActivity;
    private int _consecutiveCommentTurns;
    private long _sequence;
    private long _expired;
    private long _duplicates;
    private long _overflow;
    private long _staleScreens;

    public TopicSelector(TopicSelectionOptions? options, DateTimeOffset startedAt, int recentIdCapacity = 5000)
    {
        _options = options ?? new TopicSelectionOptions();
        _lastActivity = startedAt;
        _recentIdCapacity = Math.Max(1, recentIdCapacity);
    }

    /// <summary>重み・期限を差し替える (実行中の設定変更)。</summary>
    public void UpdateOptions(TopicSelectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_lock)
        {
            _options = options;
        }
    }

    /// <summary>累計カウンタ。</summary>
    public TopicCounters Counters
    {
        get
        {
            lock (_lock)
            {
                return new TopicCounters(_expired, _duplicates, _overflow, _staleScreens, _pending.Count);
            }
        }
    }

    /// <summary>
    /// コメントを受け付ける。ID 付きで既に受け付けた ID は重複として捨てる。追加した件数を返す。
    /// </summary>
    public int AddComments(IEnumerable<Comment> comments, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(comments);
        int added = 0;
        lock (_lock)
        {
            foreach (Comment comment in comments)
            {
                if (comment is null)
                {
                    continue;
                }
                if (comment.Id is { Length: > 0 } id)
                {
                    if (!RememberId(id))
                    {
                        _duplicates++;
                        continue;
                    }
                }
                string eventId = comment.Id is { Length: > 0 } ? comment.Id : $"c{++_sequence}";
                bool firstSeen = _seenAuthors.Add(AuthorKey(comment));
                if (_seenAuthors.Count > 10_000)
                {
                    _seenAuthors.Clear(); // 上限 (長時間配信でのメモリ保護)。初見判定は近似になる
                }
                _pending.Add(new PendingComment(eventId, comment, now, firstSeen));
                added++;
            }
            while (_pending.Count > _options.PendingCapacity)
            {
                _pending.RemoveAt(0); // 古いものから
                _overflow++;
            }
        }
        return added;
    }

    /// <summary>最新の画面を差し替える (古い画面は捨てる)。</summary>
    public void OfferScreen(ScreenFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_lock)
        {
            if (_screen is not null && _screen.Id != _lastScreenId)
            {
                _staleScreens++; // 実況されないまま新しい画面に置き換わった
            }
            _screen = frame;
        }
    }

    /// <summary>発話があった (無言時間の起点を更新する)。</summary>
    public void NoteActivity(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (now > _lastActivity)
            {
                _lastActivity = now;
            }
        }
    }

    /// <summary>次のターンの話題を決める。選んだコメント・画面は消費される。</summary>
    /// <param name="screenUsable">画面実況を候補にしてよいか (画像入力対応・キャプチャ有効・レート制限中でない)。</param>
    public TopicDecision Decide(DateTimeOffset now, bool paused, bool screenUsable, bool gameDue = false)
    {
        lock (_lock)
        {
            TopicSelectionOptions o = _options;
            ExpireLocked(now, o);
            if (paused)
            {
                _lastActivity = now; // 再開直後にフリートークしない
                return new TopicDecision(TopicKind.Paused, Array.Empty<PendingComment>(), null, "一時停止中");
            }

            ScreenFrame? screen = screenUsable ? FreshScreenLocked(now, o) : null;
            bool screenDue = screen is not null && (_lastScreenTurnAt is not DateTimeOffset last ||
                                                    (now - last).TotalSeconds >= o.ScreenMinIntervalSec);
            bool hasComments = _pending.Count > 0;
            if (gameDue && (!hasComments || _consecutiveCommentTurns >= Math.Max(1, o.ScreenAfterCommentTurns)))
            {
                _consecutiveCommentTurns = 0;
                _lastActivity = now;
                return new TopicDecision(TopicKind.Game, [], null, "ゲームの進行を実況");
            }

            if (hasComments && screenDue && _consecutiveCommentTurns >= Math.Max(1, o.ScreenAfterCommentTurns))
            {
                return TakeScreenLocked(screen!, now,
                    $"コメントへの返答が {_consecutiveCommentTurns} ターン続いたため画面を実況 (待ちコメント {_pending.Count} 件は保持)");
            }
            if (hasComments)
            {
                return TakeCommentsLocked(now, o);
            }
            if (screenDue)
            {
                return TakeScreenLocked(screen!, now, "コメントが無いため最新の画面を実況");
            }
            if (o.FreetalkEnabled && (now - _lastActivity).TotalSeconds > o.FreetalkAfterSec)
            {
                _lastActivity = now;
                _consecutiveCommentTurns = 0;
                return new TopicDecision(TopicKind.FreeTalk, Array.Empty<PendingComment>(), null,
                    $"コメント・画面の候補が無く {o.FreetalkAfterSec:0} 秒以上無言のためフリートーク");
            }
            return TopicDecision.Nothing(screenUsable ? "候補なし" : "コメント待ち (画面実況は無効)");
        }
    }

    /// <summary>コメントの優先度スコア (純粋関数。テスト用に公開)。</summary>
    public static double Score(PendingComment c, DateTimeOffset now, TopicSelectionOptions o, bool authorPickedLastTurn)
    {
        double score = 0;
        if (c.FirstSeen) { score += o.FirstSeenWeight; }
        if (IsQuestion(c.Comment.Message)) { score += o.QuestionWeight; }
        score += Math.Max(0, (now - c.Origin).TotalMinutes) * o.WaitWeightPerMinute;
        if (authorPickedLastTurn) { score -= o.RecentAuthorPenalty; }
        return score;
    }

    private TopicDecision TakeCommentsLocked(DateTimeOffset now, TopicSelectionOptions o)
    {
        var ranked = _pending
            .Select((c, index) => (Comment: c, Index: index,
                                   Score: Score(c, now, o, _lastTurnAuthors.Contains(AuthorKey(c.Comment)))))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index) // 同点は先着順
            .ToList();

        var perAuthor = new Dictionary<string, int>(StringComparer.Ordinal);
        var picked = new List<(PendingComment Comment, int Index)>();
        foreach (var x in ranked)
        {
            if (picked.Count >= Math.Max(1, o.MaxCommentsPerTurn))
            {
                break;
            }
            string author = AuthorKey(x.Comment.Comment);
            perAuthor.TryGetValue(author, out int count);
            if (count >= Math.Max(1, o.MaxPerAuthorPerTurn))
            {
                continue; // 同じ作者の連投は次のターン以降に回す (期限内なら残る)
            }
            perAuthor[author] = count + 1;
            picked.Add((x.Comment, x.Index));
        }

        var pickedSet = picked.Select(p => p.Comment).ToHashSet();
        _pending.RemoveAll(pickedSet.Contains);
        _lastTurnAuthors = perAuthor.Keys.ToHashSet(StringComparer.Ordinal);
        _consecutiveCommentTurns++;
        _lastActivity = now;

        // LLM には到着順で渡す (会話として読みやすい)
        var ordered = picked.OrderBy(p => p.Index).Select(p => p.Comment).ToArray();
        string reason = $"コメント {ordered.Length} 件を選択 (待ち {_pending.Count} 件。初見・質問・待ち時間で優先、同一作者は 1 ターン {o.MaxPerAuthorPerTurn} 件まで)";
        return new TopicDecision(TopicKind.Comments, ordered, null, reason);
    }

    private TopicDecision TakeScreenLocked(ScreenFrame screen, DateTimeOffset now, string reason)
    {
        _lastScreenId = screen.Id;
        _lastScreenTurnAt = now;
        _consecutiveCommentTurns = 0;
        _lastTurnAuthors.Clear();
        _lastActivity = now;
        return new TopicDecision(TopicKind.Screen, Array.Empty<PendingComment>(), screen,
            $"{reason} (画面 {Math.Max(0, (now - screen.CapturedAt).TotalSeconds):0.0} 秒前)");
    }

    private ScreenFrame? FreshScreenLocked(DateTimeOffset now, TopicSelectionOptions o)
    {
        if (_screen is null || _screen.Id == _lastScreenId)
        {
            return null; // 未取得・同じ画面は二度実況しない
        }
        if ((now - _screen.CapturedAt).TotalSeconds > o.ScreenMaxAgeSec)
        {
            _staleScreens++;
            _lastScreenId = _screen.Id; // 古い画面は捨てる (数え直さない)
            return null;
        }
        return _screen;
    }

    private void ExpireLocked(DateTimeOffset now, TopicSelectionOptions o)
    {
        int removed = _pending.RemoveAll(c => (now - c.Origin).TotalSeconds > o.CommentMaxAgeSec);
        _expired += removed;
    }

    // ID を記憶する。既知なら false。上限を超えたら古い ID から忘れる。
    private bool RememberId(string id)
    {
        if (!_recentIds.Add(id))
        {
            return false;
        }
        _recentIdOrder.Enqueue(id);
        while (_recentIdOrder.Count > _recentIdCapacity)
        {
            _recentIds.Remove(_recentIdOrder.Dequeue());
        }
        return true;
    }

    private static string AuthorKey(Comment c) => (c.Source ?? string.Empty) + "\u001f" + c.Author;

    private static bool IsQuestion(string? message)
        => !string.IsNullOrEmpty(message) && (message.Contains('?') || message.Contains('？'));
}
