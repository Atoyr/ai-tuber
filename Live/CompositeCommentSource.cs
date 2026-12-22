namespace Medoz.Live;

/// <summary>
/// 複数のコメントソースを1つに束ねる (docs/studio-architecture.md)。
/// Studio では「選択したプラットフォームソース + <see cref="ManualCommentSource"/>」の合成で起動し、
/// 配信中にテストコメントを差し込めるようにする。Start / Drain / Dispose を各ソースへ委譲する。
/// </summary>
public sealed class CompositeCommentSource : ICommentSource, IDropCounter, ICommentSourceDiagnostics, ICommentArrivalNotifier
{
    private readonly IReadOnlyList<ICommentSource> _sources;

    public CompositeCommentSource(params ICommentSource[] sources)
    {
        if (sources is null)
        {
            throw new ArgumentNullException(nameof(sources));
        }
        _sources = sources.ToArray();
        foreach (var diagnostics in _sources.OfType<ICommentSourceDiagnostics>())
        {
            diagnostics.Notice += Forward;
        }
        foreach (var notifier in _sources.OfType<ICommentArrivalNotifier>())
        {
            notifier.CommentArrived += ForwardArrival;
        }
    }

    /// <summary>束ねた各ソースの接続通知を中継する。</summary>
    public event Action<CommentSourceNotice>? Notice;

    /// <inheritdoc />
    public event Action? CommentArrived;

    private void Forward(CommentSourceNotice notice)
    {
        try { Notice?.Invoke(notice); }
        catch { /* 通知先の例外でソースを止めない */ }
    }

    private void ForwardArrival()
    {
        try { CommentArrived?.Invoke(); }
        catch { /* 通知先の例外でソースを止めない */ }
    }

    public void Start(CancellationToken ct)
    {
        foreach (var source in _sources)
        {
            source.Start(ct);
        }
    }

    /// <summary>各ソースから順に集めて合計最大 max 件を返す。</summary>
    public IReadOnlyList<Comment> Drain(int max)
    {
        if (max <= 0)
        {
            return Array.Empty<Comment>();
        }
        var picked = new List<Comment>();
        foreach (var source in _sources)
        {
            if (picked.Count >= max)
            {
                break;
            }
            picked.AddRange(source.Drain(max - picked.Count));
        }
        return picked;
    }

    /// <summary>各ソースの破棄件数の合計。</summary>
    public long DroppedCount => _sources.OfType<IDropCounter>().Sum(s => s.DroppedCount);

    public async Task StartAsync(CancellationToken ct)
    {
        foreach (var source in _sources) await source.StartAsync(ct);
    }

    public async ValueTask StopAsync()
    {
        foreach (var source in _sources)
        {
            if (source is ICommentSourceDiagnostics diagnostics) diagnostics.Notice -= Forward;
            if (source is ICommentArrivalNotifier notifier) notifier.CommentArrived -= ForwardArrival;
            try { await source.StopAsync(); }
            catch { /* Continue closing independent sources. */ }
        }
    }

    public void Dispose()
    {
        foreach (var source in _sources)
        {
            try
            {
                source.Dispose();
            }
            catch
            {
                // 個々の Dispose 失敗で他のソースの破棄を止めない
            }
        }
    }
}
