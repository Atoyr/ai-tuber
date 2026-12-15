namespace Medoz.Live;

/// <summary>配信セッションの状態。UI・CLI から状態バッジ表示に使う。</summary>
public enum SessionState
{
    /// <summary>コメントソースの起動中 (RunAsync の入り口)</summary>
    Starting,

    /// <summary>配信ループ稼働中</summary>
    Running,

    /// <summary>停止処理中 (キャンセル受理後・配信メモ保存中)</summary>
    Stopping,

    /// <summary>正常停止</summary>
    Stopped,

    /// <summary>予期しない例外で停止</summary>
    Faulted,
}

/// <summary>
/// 配信ループが発火する UI 非依存のイベント (docs/studio-architecture.md の定義)。
/// CLI は Console.WriteLine に、Studio は SSE に流す。
/// </summary>
public abstract record LiveEvent(DateTimeOffset At);

/// <summary>この回で応答対象に選ばれたコメント群。</summary>
public record CommentsPicked(DateTimeOffset At, IReadOnlyList<Comment> Comments) : LiveEvent(At);

/// <summary>コメントが途切れ、自動フリートークを開始した。</summary>
public record FreeTalkTriggered(DateTimeOffset At) : LiveEvent(At);

/// <summary>応答を発話した (発話済みの本文)。</summary>
public record ReplySpoken(DateTimeOffset At, string Text) : LiveEvent(At);

/// <summary>応答を破棄した (フィルタ違反・発話内容なし等)。<see cref="Reason"/> は理由の文言。</summary>
public record ReplySkipped(DateTimeOffset At, string Reason) : LiveEvent(At);

/// <summary>セッション状態が遷移した。</summary>
public record SessionStateChanged(DateTimeOffset At, SessionState State) : LiveEvent(At);

/// <summary>配信終了時に配信メモ (発話ログ要約) を保存した。</summary>
public record StreamNoteSaved(DateTimeOffset At, string Summary) : LiveEvent(At);

/// <summary>運用者向けの通知 (発話モードの注意・キュー破棄・タイムアウトなど)。Level は "info" / "warn" / "error"。</summary>
public record SessionNotice(DateTimeOffset At, string Level, string Message) : LiveEvent(At);

// ---- 統合セッション (コメント + 画面。TODO.md 第3段階) ----

/// <summary>このターンの話題を決めた。<see cref="EventIds"/> は選んだ入力イベント (コメント ID・画面 ID)。</summary>
public record TopicSelected(DateTimeOffset At, string TurnId, TopicKind Kind, IReadOnlyList<string> EventIds, string Reason)
    : LiveEvent(At);

/// <summary>
/// 発話の1単位 (文) を実際に再生し始めた。字幕と表情はこの時点で表示する。
/// 合成・審査に失敗した単位や再生前に中止した単位では発火しない。
/// </summary>
public record SubtitleStarted(DateTimeOffset At, string UtteranceId, int Segment, string Text, string Emotion)
    : LiveEvent(At);

/// <summary>発話単位の再生が終わった。Outcome は "completed" / "cancelled" / "failed"。</summary>
public record SubtitleEnded(DateTimeOffset At, string UtteranceId, int Segment, string Outcome) : LiveEvent(At);

/// <summary>画面を実況した (実際に再生を開始した部分だけの本文)。</summary>
public record ScreenCommentarySpoken(DateTimeOffset At, string Text) : LiveEvent(At);

/// <summary>
/// 1ターンの結果。Status は "spoken" (全文再生) / "partial" (途中で中断・失敗。再生開始した部分だけ記録) /
/// "rejected" (審査で不許可) / "failed" (生成・合成・取得の失敗) / "timeout" / "empty"。
/// </summary>
public record TurnCompleted(DateTimeOffset At, string TurnId, TopicKind Kind, string Status, string? SpokenText, string? Detail)
    : LiveEvent(At)
{
    /// <summary>Failure classification also applies to partial playback: timeout / failure / cancelled.</summary>
    public string? FailureKind { get; init; }
    /// <summary>Do not recycle recalled facts into history or fresh summary candidates.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesRecalledMemory { get; init; }
}

/// <summary>アバター連携の状態が変わった。</summary>
public record AvatarStatusChanged(DateTimeOffset At, AvatarStatus Status) : LiveEvent(At);

/// <summary>
/// コメントを破棄した (TODO.md 第5段階の観測用)。Reason は "queue" (受信キューの上限) / "expired" (期限切れ) /
/// "duplicate" (重複) / "overflow" (待ち上限)。<see cref="Count"/> は今回の件数。SSE には流さない (通知は SessionNotice)。
/// </summary>
public record CommentsDiscarded(DateTimeOffset At, string Reason, long Count) : LiveEvent(At);
