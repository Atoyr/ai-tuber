using Medoz.AiTuber.Core;

namespace Medoz.TwitterBot;

/// <summary>
/// 1回分の「生成 → 審査 → 公開 → 結果記録」(design.md「投稿、障害、運用」)。
/// - 本番時は公開ログに未解決 (成否不明) の操作があれば生成もせずに中止する (重複投稿を防ぐ・LLM 呼び出しを節約)
/// - 公開は <see cref="PublishCoordinator"/> 経由で操作 ID と成功/失敗/成否不明を記録する
/// - 公開確定後だけ SQLite に履歴を反映する。dry-run では送信先を呼ばない。
/// </summary>
public sealed class TweetPublishService
{
    public const string Kind = "tweet";

    private readonly TweetGenerator _generator;
    private readonly ITweetPoster _poster;
    private readonly SharedMemory _memory;
    private readonly PublishLog _log;
    private readonly bool _dryRun;

    public TweetPublishService(TweetGenerator generator, ITweetPoster poster, SharedMemory memory,
                               PublishLog log, bool dryRun)
    {
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _poster = poster ?? throw new ArgumentNullException(nameof(poster));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dryRun = dryRun;
    }

    /// <summary>1回投稿する。生成に失敗したら null (今回はスキップ)。</summary>
    public async Task<PublishOutcome?> PostOnceAsync(DateTime now, CancellationToken ct = default)
    {
        var coordinator = new PublishCoordinator(_log, Kind);
        if (!_dryRun && _log.Unresolved(Kind).Count > 0)
        {
            return PublishCoordinator.Blocked();
        }

        string? text = await _generator.GenerateAsync(now, ct, preview: _dryRun);
        if (text is null)
        {
            return null;
        }

        if (_dryRun)
        {
            await (_poster as DryRunTweetPoster ?? new DryRunTweetPoster()).PostAsync(text, ct);
            return PublishCoordinator.Preview();
        }
        return await coordinator.PublishWithIdAsync(text, false, c => _poster.PostWithIdAsync(text, c), ct, _memory, text);
    }
}
