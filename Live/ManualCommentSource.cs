namespace Medoz.Live;

/// <summary>
/// UI から任意のコメントを差し込むためのコメントソース (docs/studio-architecture.md)。
/// <see cref="Enqueue"/> はスレッドセーフ。<see cref="Start"/> は何もしない
/// (外部から Enqueue されるのを待つだけ)。console モードや Studio のテストコメント注入に使う。
/// キューは上限付き (<see cref="BoundedCommentQueue"/>): 超過分は古いものから破棄し、件数を数える。
/// </summary>
public sealed class ManualCommentSource : ICommentSource, IDropCounter, ICommentArrivalNotifier
{
    private readonly BoundedCommentQueue _queue;

    public ManualCommentSource(int capacity = BoundedCommentQueue.DefaultCapacity)
    {
        _queue = new BoundedCommentQueue(capacity);
    }

    /// <inheritdoc />
    public event Action? CommentArrived
    {
        add => _queue.CommentArrived += value;
        remove => _queue.CommentArrived -= value;
    }

    /// <summary>コメントを1件積む (スレッドセーフ)。空の本文は破棄して false。</summary>
    public bool Enqueue(Comment comment)
        => _queue.Enqueue(comment ?? throw new ArgumentNullException(nameof(comment)));

    /// <summary>上限超過・空コメントで破棄した件数。</summary>
    public long DroppedCount => _queue.DroppedCount;

    public void Start(CancellationToken ct)
    {
        // 外部 (UI) からの Enqueue を待つだけなので何もしない
    }

    public IReadOnlyList<Comment> Drain(int max) => _queue.Drain(max);

    public void Dispose() => GC.SuppressFinalize(this);
}
