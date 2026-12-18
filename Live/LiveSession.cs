using System.Text;
using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

namespace Medoz.Live;

/// <summary>
/// 配信ループ本体 (docs/studio-architecture.md)。
/// これまで Live/Program.cs に in-line で書かれていたループを抽出したもので、
/// CLI (Program.cs) と Studio (Web UI) の両方から同じループを使う。
///
/// 挙動は Program.cs 時代と同一:
/// - <see cref="LiveSessionOptions.CommentBatchSec"/> 秒バッチでコメントを拾う
/// - 最大5件を <see cref="CommentSelector"/> で選び、直近履歴 (historyTurns ターン) で応答生成
/// - <see cref="LiveSessionOptions.FreetalkAfterSec"/> 秒無コメントで自動フリートーク
/// - フィルタ違反時は応答を破棄し、そのターンの user メッセージも履歴から破棄
/// - キャンセル時に発話ログ末尾50件を要約して <see cref="SharedMemory"/> に保存
/// - ストリーミング (文単位・2キューTTS) / 非ストリーミング (一括生成) の両経路
///
/// 安全性 (TODO.md 第1段階):
/// - 既定は安全優先: 応答全体を取得して <see cref="ModerationFilter.Check"/> で審査してから発話する。
///   文をまたぐ違反・判定不能・長すぎる応答は一切発話しない
/// - 低遅延モード (lowLatencySpeech) は確定した文から発話する。既に流れた音声は撤回できない旨を開始時に通知する
/// - 1ターンの生成には期限 (<see cref="LiveSessionLimits.GenerationTimeout"/>)、終了時の要約にも期限
///   (<see cref="LiveSessionLimits.SummaryTimeout"/>) を設け、要約できなくても停止する
/// </summary>
public sealed class LiveSession : IAsyncDisposable
{
    private readonly ICommentSource _source;
    private readonly Persona _persona;
    private readonly ModerationFilter _filter;
    private readonly SharedMemory _memory;
    private readonly string _memorySessionId = Guid.NewGuid().ToString("N");
    private readonly ISynthesizer _synthesizer;
    private readonly IAudioSink _sink;
    private readonly TtsPipeline _ttsPipeline;
    private readonly CommentSelector _selector = new();
    private readonly int _historyTurns;
    private readonly bool _useStreaming;
    private readonly bool _lowLatencySpeech;
    private readonly bool _speculativeTts;
    private readonly LiveSessionLimits _limits;

    private readonly object _optionsLock = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly LiveSessionOptions _options;
    private long _utteranceSeq;
    private int _disposed;

    // 感情スタイルマップは SpeakerId / EmotionStyleIds が変わったときだけ作り直す
    private EmotionStyleMap? _styleMap;
    private int _styleMapSpeakerId = int.MinValue;
    private IReadOnlyDictionary<string, int>? _styleMapStyles;

    /// <summary>現在のセッション状態。</summary>
    public SessionState State { get; private set; } = SessionState.Stopped;

    /// <summary>発話モード ("safe" = 全文審査後に発話 / "lowLatency" = 文単位で即発話・撤回不可)。</summary>
    public string SpeechMode => _lowLatencySpeech ? "lowLatency" : "safe";

    /// <summary>ループ・状態遷移の通知 (UI・コンソールへ)。購読者例外はループを殺さない。</summary>
    public event Action<LiveEvent>? EventRaised;

    /// <param name="options">実行中に変更可能なパラメータ (初期値)。</param>
    /// <param name="source">コメント取得元。RunAsync 内で Start され、DisposeAsync で破棄される。</param>
    /// <param name="synthesizer">文 → wav の合成 (テスト用にインターフェース受け)。</param>
    /// <param name="sink">wav → 再生 (テスト用にインターフェース受け)。</param>
    /// <param name="historyTurns">Claude に渡す直近会話ターン数 (実行中は変えない)。</param>
    /// <param name="useStreaming">ストリーミング API で生成し、文単位・感情タグ付きで合成するか (実行中は変えない)。</param>
    /// <param name="lowLatencySpeech">
    /// true なら全文審査を待たず確定した文から発話する (低遅延・撤回不可)。既定 false (全文審査後に発話)。
    /// </param>
    /// <param name="limits">期限 (生成・要約) の設定。null なら既定値。</param>
    public LiveSession(LiveSessionOptions options, ICommentSource source,
                       Persona persona, ModerationFilter filter, SharedMemory memory,
                       ISynthesizer synthesizer, IAudioSink sink,
                       int historyTurns = 12, bool useStreaming = true,
                       bool lowLatencySpeech = false, LiveSessionLimits? limits = null,
                       bool speculativeTts = false)
    {
        _options = options?.Clone() ?? throw new ArgumentNullException(nameof(options));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _filter = filter ?? throw new ArgumentNullException(nameof(filter));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _synthesizer = synthesizer ?? throw new ArgumentNullException(nameof(synthesizer));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _historyTurns = historyTurns;
        _useStreaming = useStreaming;
        _lowLatencySpeech = lowLatencySpeech && useStreaming;
        _speculativeTts = speculativeTts && useStreaming && !_lowLatencySpeech;
        _limits = limits ?? new LiveSessionLimits();
        _ttsPipeline = new TtsPipeline(_synthesizer, _sink);
    }

    /// <summary>
    /// VOICEVOX / AudioPlayer を直接受け取る便宜オーバーロード
    /// (CLI・Studio 本番用。中で <see cref="VoicevoxSynthesizer"/> / <see cref="AudioPlayerSink"/> に包む)。
    /// </summary>
    public LiveSession(LiveSessionOptions options, ICommentSource source,
                       Persona persona, ModerationFilter filter, SharedMemory memory,
                       VoicevoxClient voicevox, AudioPlayer player,
                       int historyTurns = 12, bool useStreaming = true,
                       bool lowLatencySpeech = false, LiveSessionLimits? limits = null,
                       bool speculativeTts = false)
        : this(options, source, persona, filter, memory,
               new VoicevoxSynthesizer(voicevox), new AudioPlayerSink(player), historyTurns, useStreaming,
               lowLatencySpeech, limits, speculativeTts)
    {
    }

    /// <summary>実行中パラメータを変更する (スレッドセーフ)。</summary>
    public void UpdateOptions(Action<LiveSessionOptions> mutate)
    {
        if (mutate is null)
        {
            throw new ArgumentNullException(nameof(mutate));
        }
        lock (_optionsLock)
        {
            mutate(_options);
        }
        SignalWake();
    }

    /// <summary>配信ループを実行する。ct のキャンセルでループを抜け、配信メモを保存して終了する。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        SetState(SessionState.Starting);
        try
        {
            await _source.StartAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetState(SessionState.Stopped);
            return;
        }
        catch
        {
            SetState(SessionState.Faulted); // コメントソースの起動失敗。リソースは DisposeAsync で解放される
            throw;
        }
        SetState(SessionState.Running);
        if (MemoryContext.ViewerNotice(_memory) is { } memoryNotice)
            Raise(new SessionNotice(DateTimeOffset.Now, "warn", memoryNotice));
        if (_lowLatencySpeech)
        {
            Raise(new SessionNotice(DateTimeOffset.Now, "warn",
                "低遅延発話モードです: 文ごとに審査して即発話するため、既に流れた音声は撤回できず、後続の文で違反が判明すると残りを中止します。"));
        }

        var history = new List<ChatMessage>();   // Claude に渡す会話履歴
        var topicsLog = new List<string>();       // 配信メモ用の発話ログ
        var lastActivity = DateTime.UtcNow;
        Exception? fault = null;
        if (_source is ICommentArrivalNotifier arrivalNotifier)
        {
            arrivalNotifier.CommentArrived += SignalWake;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                LiveSessionOptions snap = SnapshotOptions();
                bool woken = await _wake.WaitAsync(snap.CommentBatchInterval, ct);
                if (woken && !snap.Paused && snap.CommentBatchSec > 0.2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                }

                if (snap.Paused)
                {
                    // 一時停止中は応答生成もフリートークもしない。コメントは溜めたまま (Drain しない)。
                    // 再開直後に無コメント扱いで即フリートークしないよう、活動時刻も進めておく。
                    lastActivity = DateTime.UtcNow;
                    continue;
                }

                ReportDroppedComments();

                // 溜まっているコメントを広めに拾い、優先度 (初見・質問優先) で最大5件を選ぶ
                var drained = DropExpired(_source.Drain(50), snap.CommentMaxAgeSec);
                var comments = _selector.Select(drained, 5);
                string userMessage;
                if (comments.Count > 0)
                {
                    var visible = LiveMessages.ForDisplay(comments, _filter);
                    if (visible.Count > 0) Raise(new CommentsPicked(DateTimeOffset.Now, visible));
                    userMessage = LiveMessages.BuildUserMessage(comments);
                    lastActivity = DateTime.UtcNow;
                }
                else if (snap.FreetalkEnabled &&
                         (DateTime.UtcNow - lastActivity).TotalSeconds > snap.FreetalkAfterSec)
                {
                    Raise(new FreeTalkTriggered(DateTimeOffset.Now));
                    userMessage = LiveMessages.FreetalkPrompt;
                    lastActivity = DateTime.UtcNow;
                }
                else
                {
                    continue;
                }

                var request = MemoryContext.ForTurn(_memory, [.. history, new ChatMessage("user", userMessage)], comments,
                    message => Raise(new SessionNotice(DateTimeOffset.Now, "warn", message)));
                bool usesRecalledMemory = request[^1].Content != userMessage;
                string? reply = await RunTurnAsync(request, snap, ct);
                if (reply is null)
                {
                    continue;
                }

                if (!usesRecalledMemory) LiveMessages.CommitTurn(history, userMessage, reply, _historyTurns);
                if (!_memory.Store.Policy.ViewerMemoryEnabled && !usesRecalledMemory) topicsLog.Add(reply);
                Raise(new ReplySpoken(DateTimeOffset.Now, reply));
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C / Stop による正常終了
        }
        catch (Exception ex)
        {
            fault = ex;
        }
        finally
        {
            if (_source is ICommentArrivalNotifier n)
            {
                n.CommentArrived -= SignalWake;
            }
            SetState(SessionState.Stopping);
            await SaveStreamNoteAsync(topicsLog);
            SetState(fault is null ? SessionState.Stopped : SessionState.Faulted);
        }

        if (fault is not null)
        {
            // 致命例外は CLI (従来どおりクラッシュ) / Studio (Faulted 検知) の双方が拾えるよう再スロー
            throw fault;
        }
    }

    /// <summary>
    /// 1ターン分の生成・審査・発話。発話した本文を返す。破棄・失敗時は理由を通知して null。
    /// セッション自体のキャンセル (ct) は OperationCanceledException として伝播する。
    /// </summary>
    private async Task<string?> RunTurnAsync(List<ChatMessage> history, LiveSessionOptions snap, CancellationToken ct)
    {
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turnCts.CancelAfter(_limits.GenerationTimeout);
        try
        {
            if (_lowLatencySpeech)
            {
                return await RunLowLatencyTurnAsync(history, snap, turnCts.Token);
            }

            // 安全優先: 応答全体を取得 → 全文審査 → 発話 (投機的 TTS 有効時は生成と合成を裏で重ね、審査合格後に即再生)
            var styleMap = GetStyleMap(snap);
            var allowedEmotions = snap.AllowedEmotions ?? snap.EmotionStyleIds.Keys.ToArray();
            using SpeculativeTts? speculative = _speculativeTts
                ? new SpeculativeTts(_synthesizer, styleMap, allowedEmotions, turnCts.Token,
                    text => _filter.Check(text, ModerationPurpose.LiveSpeech).Allowed)
                : null;

            string full = _useStreaming
                ? await CollectAsync(_persona.GenerateStreamAsync(history, maxTokens: 200, turnCts.Token), speculative, turnCts.Token)
                : await _persona.GenerateAsync(history, maxTokens: 200, turnCts.Token).WaitAsync(turnCts.Token);
            full = full.Trim();
            if (full.Length == 0)
            {
                return null; // 発話内容なし: 履歴を汚さず次へ (通知はしない。従来挙動)
            }
            ModerationResult verdict = _filter.Check(full, ModerationPurpose.LiveSpeech);
            if (!verdict.Allowed)
            {
                Raise(new ReplySkipped(DateTimeOffset.Now, $"フィルタに掛かった応答 ({verdict.Reason})"));
                return null;
            }

            var segments = UtteranceSpeaker.BuildSegments(full, styleMap, allowedEmotions);
            if (segments.Count == 0) return null;
            string finalText = string.Concat(segments.Select(s => s.Segment.Text));
            if (!_filter.Check(finalText, ModerationPurpose.LiveSpeech).Allowed ||
                segments.Any(s => !_filter.Check(s.Segment.Text, ModerationPurpose.LiveSpeech).Allowed))
                throw new FilterViolationException("");
            string utteranceId = $"live-{Interlocked.Increment(ref _utteranceSeq)}";
            var startedIndices = new HashSet<int>();
            var started = new StringBuilder();
            async IAsyncEnumerable<SpeechSegment> Approved()
            {
                await Task.CompletedTask;
                foreach (var part in segments) yield return part.Segment;
            }
            var pipeline = speculative is null
                ? _ttsPipeline
                : new TtsPipeline(speculative.CreatePlaybackSynthesizer(), _sink);
            try
            {
                await pipeline.RunAsync(Approved(), p =>
                {
                    string emotion = p.Index < segments.Count ? segments[p.Index].Emotion : AvatarSync.Neutral;
                    switch (p.Phase)
                    {
                        case PlaybackPhase.Started:
                            started.Append(p.Segment.Text);
                            startedIndices.Add(p.Index);
                            Raise(new SubtitleStarted(DateTimeOffset.Now, utteranceId, p.Index, p.Segment.Text, emotion));
                            break;
                        case PlaybackPhase.Completed:
                            Raise(new SubtitleEnded(DateTimeOffset.Now, utteranceId, p.Index, "completed"));
                            break;
                        case PlaybackPhase.Cancelled:
                        case PlaybackPhase.Failed:
                            if (startedIndices.Contains(p.Index))
                            {
                                Raise(new SubtitleEnded(DateTimeOffset.Now, utteranceId, p.Index,
                                    p.Phase == PlaybackPhase.Cancelled ? "cancelled" : "failed"));
                            }
                            break;
                    }
                }, turnCts.Token);
            }
            catch (Exception) when (started.Length > 0 && !ct.IsCancellationRequested)
            {
                Raise(new SessionNotice(DateTimeOffset.Now, "warn", "途中で再生が中断されました。開始済みの部分だけを履歴に残します。"));
            }
            return started.Length == 0 ? null : started.ToString();
        }
        catch (FilterViolationException ex)
        {
            Raise(new ReplySkipped(DateTimeOffset.Now, ex.Message));
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Raise(new ReplySkipped(DateTimeOffset.Now,
                $"応答の生成・発話が期限 ({_limits.GenerationTimeout.TotalSeconds:0}秒) を超えたため中止しました"));
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // LLM / VOICEVOX / 再生の一時的な失敗はそのターンだけ諦めてループを続ける
            Raise(new ReplySkipped(DateTimeOffset.Now, $"応答の生成・発話に失敗しました: {LlmErrorClassifier.Describe(LlmErrorClassifier.Classify(ex))}"));
            return null;
        }
    }

    // 低遅延: トークン → 文分割 → 文ごとに審査 → 即合成・再生。既に再生した文は撤回できない。
    private async Task<string?> RunLowLatencyTurnAsync(List<ChatMessage> history, LiveSessionOptions snap, CancellationToken ct)
    {
        var spoken = new StringBuilder();
        var segments = LiveSpeech.ToSegmentsAsync(
            _persona.GenerateStreamAsync(history, maxTokens: 200, ct),
            _filter, GetStyleMap(snap), spoken, ct);
        try
        {
            await _ttsPipeline.RunAsync(segments, ct);
        }
        catch (Exception ex) when (spoken.Length > 0 && ex is not OperationCanceledException)
        {
            // 途中失敗: 一部は既に流れている可能性がある (撤回不可) ことを明示する
            Raise(new SessionNotice(DateTimeOffset.Now, "warn",
                "応答の途中で中止しました。中止前に流れた音声は撤回できません。"));
            throw;
        }
        return spoken.Length == 0 ? null : spoken.ToString();
    }

    private static async Task<string> CollectAsync(IAsyncEnumerable<string> tokens, SpeculativeTts? speculative, CancellationToken ct)
    {
        var sb = new StringBuilder();
        int maxBytes = ModerationFilter.MaxLengthFor(ModerationPurpose.LiveSpeech) * 4;
        if (speculative is null)
        {
            await foreach (string token in CancellableTokens(tokens, ct))
            {
                sb.Append(token);
                if (sb.Length > maxBytes) break; // 異常に長い応答は審査で落ちるので、それ以上読まない (メモリ保護)
            }
            return sb.ToString();
        }

        async IAsyncEnumerable<string> Tap()
        {
            await foreach (string token in CancellableTokens(tokens, ct))
            {
                sb.Append(token);
                yield return token;
                if (sb.Length > maxBytes) yield break;
            }
        }
        await foreach (string sentence in SentenceSplitter.SplitAsync(Tap(), ct))
        {
            speculative.OfferSentence(sentence);
        }
        return sb.ToString();
    }

    internal static async IAsyncEnumerable<string> CancellableTokens(IAsyncEnumerable<string> tokens,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var enumerator = tokens.GetAsyncEnumerator(ct);
        Task<bool>? pending = null;
        try
        {
            while (await (pending = enumerator.MoveNextAsync().AsTask()).WaitAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                yield return enumerator.Current;
            }
        }
        finally
        {
            // Async iterators cannot be disposed while MoveNext is still running. Dispose after it settles;
            // never block session shutdown on a provider that ignores cancellation.
            if (pending is { IsCompleted: false })
            {
                _ = pending.ContinueWith(async t =>
                {
                    _ = t.Exception;
                    try { await enumerator.DisposeAsync(); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
            }
            else
            {
                try { await enumerator.DisposeAsync(); } catch { }
            }
        }
    }

    private void SignalWake()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    // 配信メモを生成して SharedMemory に保存する (発話ログ末尾50件を要約)。topicsLog が空なら何もしない。
    private async Task SaveStreamNoteAsync(List<string> topicsLog)
    {
        if (topicsLog.Count == 0)
        {
            return;
        }
        var summaryRequest = new List<ChatMessage>
        {
            new("user", LiveMessages.BuildSummaryRequest(topicsLog)),
        };
        // 要約には期限を設ける (LLM が応答しなくても停止できるように)
        using var summaryCts = new CancellationTokenSource(_limits.SummaryTimeout);
        try
        {
            string summary = await _persona.SummarizeAsync(summaryRequest, maxTokens: 150, summaryCts.Token).WaitAsync(summaryCts.Token);
            ModerationResult verdict = _filter.Check(summary, ModerationPurpose.Summary);
            if (!verdict.Allowed)
            {
                Raise(new ReplySkipped(DateTimeOffset.Now, $"配信メモを保存しませんでした ({verdict.Reason})"));
                return;
            }
            _memory.AddStreamCandidate(summary, _memorySessionId);
            Raise(new StreamNoteSaved(DateTimeOffset.Now, summary));
        }
        catch (OperationCanceledException)
        {
            Raise(new ReplySkipped(DateTimeOffset.Now,
                $"配信メモ生成が期限 ({_limits.SummaryTimeout.TotalSeconds:0}秒) を超えたため保存せずに停止しました"));
        }
        catch (Exception ex)
        {
            // 配信メモ生成失敗はループを落とさない (ログ相当は Skipped 理由として通知)
            Raise(new ReplySkipped(DateTimeOffset.Now, $"配信メモ生成失敗: {LlmErrorClassifier.Describe(LlmErrorClassifier.Classify(ex))}"));
        }
    }

    private long _reportedDrops;

    /// <summary>コメントキューの上限超過で破棄した件数 (ソースが <see cref="IDropCounter"/> を実装していれば)。</summary>
    public long DroppedComments => (_source as IDropCounter)?.DroppedCount ?? 0;

    // 前回通知以降にキュー上限で破棄されたコメントがあれば通知する
    private void ReportDroppedComments()
    {
        long dropped = DroppedComments;
        if (dropped > _reportedDrops)
        {
            Raise(new SessionNotice(DateTimeOffset.Now, "warn",
                $"コメントが多すぎるため古いものから {dropped - _reportedDrops} 件破棄しました (累計 {dropped} 件)"));
            Raise(new CommentsDiscarded(DateTimeOffset.Now, "queue", dropped - _reportedDrops));
            _reportedDrops = dropped;
        }
    }

    private long _expiredComments;

    /// <summary>投稿時刻が古すぎて破棄したコメントの累計件数。</summary>
    public long ExpiredComments => Interlocked.Read(ref _expiredComments);

    // 投稿時刻が分かり、maxAgeSec より古いコメントを破棄して通知する (TODO.md 第1段階「入力・イベントの上限」の時間期限)
    private IReadOnlyList<Comment> DropExpired(IReadOnlyList<Comment> comments, double maxAgeSec)
    {
        if (maxAgeSec <= 0 || comments.Count == 0)
        {
            return comments;
        }
        DateTimeOffset now = DateTimeOffset.Now;
        var fresh = comments.Where(c => c.SentAt is not { } sent || (now - sent).TotalSeconds <= maxAgeSec).ToList();
        int expired = comments.Count - fresh.Count;
        if (expired > 0)
        {
            Interlocked.Add(ref _expiredComments, expired);
            Raise(new SessionNotice(now, "info",
                $"投稿から {maxAgeSec:0} 秒を過ぎたコメントを {expired} 件破棄しました (累計 {ExpiredComments} 件)"));
            Raise(new CommentsDiscarded(now, "expired", expired));
        }
        return fresh;
    }

    private LiveSessionOptions SnapshotOptions()
    {
        lock (_optionsLock)
        {
            return _options.Clone();
        }
    }

    // ループスレッド専用。SpeakerId / EmotionStyleIds が変わったときだけ EmotionStyleMap を作り直す。
    private EmotionStyleMap GetStyleMap(LiveSessionOptions snap)
    {
        if (_styleMap is null || _styleMapSpeakerId != snap.SpeakerId ||
            !ReferenceEquals(_styleMapStyles, snap.EmotionStyleIds))
        {
            _styleMap = new EmotionStyleMap(snap.SpeakerId, snap.StyleSpeakerId is int owner && owner != snap.SpeakerId ? null : snap.EmotionStyleIds);
            _styleMapSpeakerId = snap.SpeakerId;
            _styleMapStyles = snap.EmotionStyleIds;
        }
        return _styleMap;
    }

    private void SetState(SessionState state)
    {
        State = state;
        Raise(new SessionStateChanged(DateTimeOffset.Now, state));
    }

    private void Raise(LiveEvent liveEvent)
    {
        Action<LiveEvent>? handler = EventRaised;
        if (handler is null)
        {
            return;
        }
        foreach (Delegate d in handler.GetInvocationList())
        {
            try
            {
                ((Action<LiveEvent>)d)(liveEvent);
            }
            catch
            {
                // 購読者 (UI・ログ) の例外で配信ループを殺さない
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_source is ICommentArrivalNotifier arrivalNotifier)
        {
            arrivalNotifier.CommentArrived -= SignalWake;
        }
        try
        {
            // コメントソースは RunAsync 内で Start する = このセッションが所有するので破棄する
            await _source.StopAsync();
        }
        finally
        {
            _wake.Dispose();
        }
    }
}

/// <summary>配信ループの期限設定 (停止の期限。TODO.md 第1段階)。</summary>
public sealed record LiveSessionLimits
{
    /// <summary>1ターンの生成・合成・再生の上限。超えたらそのターンを破棄して次へ。</summary>
    public TimeSpan GenerationTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>終了時の配信メモ要約の上限。超えたら保存せず停止する。</summary>
    public TimeSpan SummaryTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
