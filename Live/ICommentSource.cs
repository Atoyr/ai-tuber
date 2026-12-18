namespace Medoz.Live;

/// <summary>
/// 視聴者コメント1件。
/// 出所のメタデータ (<see cref="Id"/> / <see cref="Source"/> / <see cref="SentAt"/>) は任意で、
/// 取得できるプラットフォーム (Twitch の <c>id</c> タグ、YouTube の message id) だけが設定する。
/// 再接続時の重複排除と鮮度判定に使う (TODO.md 第3段階「再接続と重複」)。
/// </summary>
public record Comment(string Author, string Message)
{
    /// <summary>プラットフォームが付けた安定 ID (例: <c>twitch:abc</c>)。無ければ null (重複判定しない)。</summary>
    public string? Id { get; init; }

    /// <summary>出所 (<c>twitch</c> / <c>youtube</c> / <c>manual</c> 等)。不明なら null。</summary>
    public string? Source { get; init; }

    /// <summary>Stable provider account ID; ephemeral input metadata, excluded from JSON/SSE/logging.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ViewerId { get; init; }

    /// <summary>プラットフォーム上の投稿時刻。不明なら null (受信時刻で代用する)。</summary>
    public DateTimeOffset? SentAt { get; init; }
}

/// <summary>
/// コメント取得元の抽象化。プラットフォーム依存部 (YouTube / コンソール / Twitch...) を差し替え可能にする。
/// </summary>
public interface ICommentSource : IDisposable
{
    /// <summary>バックグラウンドでコメント収集を開始する</summary>
    void Start(CancellationToken ct);
    Task StartAsync(CancellationToken ct) { Start(ct); return Task.CompletedTask; }
    ValueTask StopAsync() { Dispose(); return ValueTask.CompletedTask; }

    /// <summary>溜まっているコメントを最大 max 件取り出す</summary>
    IReadOnlyList<Comment> Drain(int max);
}

/// <summary>コメントソースの接続状態の通知 (切断・再接続・欠落の可能性)。Level は "info" / "warn" / "error"。</summary>
public sealed record CommentSourceNotice(string Source, string Level, string Message, bool PossibleGap = false);

/// <summary>
/// 接続状態を通知できるコメントソース。切断・再接続のたびに <see cref="Notice"/> を発火する。
/// 再接続した場合、切断中のコメントは取得できていない可能性がある (<see cref="CommentSourceNotice.PossibleGap"/>)。
/// </summary>
public interface ICommentSourceDiagnostics
{
    event Action<CommentSourceNotice>? Notice;
}

/// <summary>
/// 新規コメント到着を通知できるコメントソース。
/// 待機中の配信ループを即座に起床させ、応答遅延を下げるために使う。
/// </summary>
public interface ICommentArrivalNotifier
{
    event Action? CommentArrived;
}
