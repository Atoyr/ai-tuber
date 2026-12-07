using Medoz.AiTuber.Core;

namespace Medoz.TwitterBot;

/// <summary>
/// 1回分の「生成 → 審査 → 公開 → 結果記録」(design.md「投稿、障害、運用」)。
/// - 本番時は公開ログに未解決 (成否不明) の操作があれば生成もせずに中止する (重複投稿を防ぐ・LLM 呼び出しを節約)
/// - 公開は <see cref="PublishCoordinator"/> 経由で操作 ID と成功/失敗/成否不明を記録する
/// - 確定成功 (と従来どおり dry-run) のときだけ memory.json の直近ツイートに記録する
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
            // 生成前に止める (メッセージは coordinator と同じ文面を使う)
            return await coordinator.PublishAsync("", dryRun: false, _ => Task.CompletedTask, ct);
        }

        string? text = await _generator.GenerateAsync(now, ct);
        if (text is null)
        {
            return null;
        }

        PublishOutcome outcome = await coordinator.PublishAsync(text, _dryRun, c => _poster.PostAsync(text, c), ct);
        if (outcome.Status is PublishStatus.Succeeded or PublishStatus.DryRun)
        {
            _memory.AddTweet(text);
        }
        return outcome;
    }
}
