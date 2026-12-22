using Medoz.Voicevox;
using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;

namespace Medoz.GameCommentary;

/// <summary>
/// ゲーム実況の1ステップ (キャプチャ → Vision実況 → フィルタ → 発話) を担うループ本体
/// (Python版 game_commentary.py の main ループ内処理相当)。
/// LLM は <see cref="Persona"/>、キャプチャは <see cref="IWindowCapture"/>、発話は
/// <see cref="ISpeaker"/> に抽象化してあるので、フェイクを注入してテストできる。
/// </summary>
public class CommentaryLoop
{
    private readonly IWindowCapture _capture;
    private readonly Persona _persona;
    private readonly ModerationFilter _filter;
    private readonly ISpeaker _speaker;
    private readonly int _historyLimit;
    private readonly string _displayName;
    private readonly Action<string> _log;
    private readonly int _maxTokens;
    private readonly Action<string>? _onSpeaking;
    private readonly TimeSpan _generationTimeout;
    private readonly TimeSpan _speakTimeout;
    private readonly ICommentaryObserver? _observer;
    private readonly List<string> _history = new();

    // Vision に渡す画像のメディアタイプ (WindowCapture は JPEG を返す)
    private const string ImageMediaType = "image/jpeg";

    /// <summary>
    /// 実況1回の生成 maxTokens の既定値。Python版の 150 では日本語実況が単語レベルで
    /// 途切れるため 500 に引き上げた (AppConfig.CommentaryMaxTokens / COMMENTARY_MAX_TOKENS)。
    /// </summary>
    public const int DefaultMaxTokens = 500;

    /// <summary>実況1回の生成 (キャプチャ + Vision) の既定期限。</summary>
    public static readonly TimeSpan DefaultGenerationTimeout = TimeSpan.FromSeconds(60);

    /// <summary>実況1回の発話 (合成 + 再生) の既定期限。</summary>
    public static readonly TimeSpan DefaultSpeakTimeout = TimeSpan.FromSeconds(90);

    /// <param name="log">
    /// [error] / [skip] の診断ログの出力先。省略時は Console.WriteLine (CLI の従来挙動)。
    /// Studio はここから SSE へ流す。
    /// </param>
    /// <param name="maxTokens">実況1回の生成 maxTokens (AppConfig.CommentaryMaxTokens を渡す)。</param>
    /// <param name="onSpeaking">
    /// 発話開始直前に実況文を受け取るコールバック。省略時は Console.WriteLine (CLI の従来挙動)。
    /// Studio は必ず注入すること: コンソール出力はウィンドウのテキスト選択 (QuickEdit で1クリック
    /// するだけで入る) 中ブロックされるため、既定のままだと実況ループごと凍結して発話が止まる。
    /// </param>
    public CommentaryLoop(IWindowCapture capture, Persona persona, ModerationFilter filter,
                          ISpeaker speaker, int historyLimit = 4, string displayName = "ぷる乃",
                          Action<string>? log = null, int maxTokens = DefaultMaxTokens,
                          Action<string>? onSpeaking = null,
                          TimeSpan? generationTimeout = null, TimeSpan? speakTimeout = null,
                          ICommentaryObserver? observer = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _filter = filter ?? throw new ArgumentNullException(nameof(filter));
        _speaker = speaker ?? throw new ArgumentNullException(nameof(speaker));
        _historyLimit = historyLimit;
        _displayName = displayName;
        _log = log ?? Console.WriteLine;
        _maxTokens = maxTokens;
        _onSpeaking = onSpeaking;
        _generationTimeout = generationTimeout ?? DefaultGenerationTimeout;
        _speakTimeout = speakTimeout ?? DefaultSpeakTimeout;
        _observer = observer;
    }

    // 観測の失敗で実況を止めない
    private void Observe(Action<ICommentaryObserver> notify)
    {
        if (_observer is null) return;
        try { notify(_observer); }
        catch { /* 観測側の不具合は無視する */ }
    }

    /// <summary>直近の実況履歴 (最大 historyLimit 件)。</summary>
    public IReadOnlyList<string> History => _history;

    /// <summary>
    /// 1回分の実況を実行する。生成した実況文を返す。
    /// フィルタ違反・キャプチャ/生成エラー時はログを出して null を返し、履歴は汚さない
    /// (ループを殺さず、次のキャプチャで再試行できるようにする)。
    /// </summary>
    public Task<string?> RunOnceAsync(CancellationToken ct = default) => RunTurnAsync(null, ct);

    /// <summary>取得済みの時系列画像を使い、通常と同じ審査・発話・履歴管理を行う。</summary>
    public Task<string?> RunSequenceAsync(IReadOnlyList<TimedImage> frames, CancellationToken ct)
        => RunTurnAsync(frames ?? throw new ArgumentNullException(nameof(frames)), ct);

    private async Task<string?> RunTurnAsync(IReadOnlyList<TimedImage>? frames, CancellationToken ct)
    {
        // A bad session configuration is fatal, unlike a transient synthesis failure.
        ArgumentOutOfRangeException.ThrowIfNegative(_historyLimit);
        string comment;
        string turnId = Guid.NewGuid().ToString("N")[..12];
        Observe(o => o.TurnStarted(turnId, DateTimeOffset.Now));
        using var generationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        generationCts.CancelAfter(_generationTimeout);
        try
        {
            ct.ThrowIfCancellationRequested();
            string userText = frames is null
                ? CommentaryMessages.BuildUserText(_history, _historyLimit)
                : CommentaryMessages.CommentaryRequest;
            var generation = frames is null
                ? _persona.GenerateWithImageAsync(new ImageContent(ImageMediaType, Convert.ToBase64String(_capture.CaptureJpeg())),
                    userText, _maxTokens, generationCts.Token)
                : _persona.GenerateWithImagesAsync(frames, userText, _maxTokens, generationCts.Token);
            comment = await generation.WaitAsync(generationCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 期限切れ: このキャプチャは諦めて次へ (停止要求ではない)
            _log($"[error] 実況の生成が期限 ({_generationTimeout.TotalSeconds:0}秒) を超えました (次のキャプチャで再試行)");
            Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "timeout", null, "実況の生成が期限切れ", "timeout"));
            return null;
        }
        catch (OperationCanceledException)
        {
            Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "cancelled", null, "生成前または生成中に停止", "cancelled"));
            throw; // 終了要求はそのまま伝える
        }
        catch (Exception ex)
        {
            // キャプチャ or 生成の失敗: 履歴を汚さずスキップして次へ
            _log($"[error] {ex.GetType().Name} (次のキャプチャで再試行)");
            Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "failed", null,
                $"キャプチャまたは生成に失敗 ({LlmErrorClassifier.Describe(LlmErrorClassifier.Classify(ex))})", "failure"));
            return null;
        }

        ModerationResult verdict = _filter.Check(comment, ModerationPurpose.Commentary);
        if (frames is not null && verdict.Allowed)
        {
            comment = CommentaryMessages.TrimRepeatedCommentary(comment, _history);
            if (comment.Length == 0)
            {
                _log("[skip] 直近の実況と重なるため発話を省略しました");
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "empty", null, "実況の重複", null));
                return null;
            }
        }
        string original = comment;
        if (verdict.Allowed)
        {
            comment = EmotionTagParser.StripTags(comment);
            verdict = _filter.Check(comment, ModerationPurpose.Commentary);
            if (verdict.Allowed)
                verdict = SentenceSplitter.Split(comment).Select(t => _filter.Check(t, ModerationPurpose.Commentary))
                    .FirstOrDefault(v => !v.Allowed) ?? verdict;
        }
        if (!verdict.Allowed)
        {
            // フィルタ違反・空・長すぎる・判定不能: 応答を破棄し履歴にも入れない (発話しない)
            _log($"[skip] フィルタに掛かった実況 ({verdict.Reason})");
            Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, string.IsNullOrWhiteSpace(comment) ? "empty" : "rejected",
                null, verdict.Reason, null));
            return null;
        }

        void Commit()
        {
            _history.Add(comment);
            if (_history.Count > _historyLimit)
                _history.RemoveRange(0, _history.Count - _historyLimit);
            if (_onSpeaking is not null) _onSpeaking(comment);
            else Console.WriteLine($"{_displayName}: {comment}");
        }

        using var speakCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        speakCts.CancelAfter(_speakTimeout);
        object playbackGate = new();
        bool playbackStarted = false, playbackClosed = false;
        bool aware = _speaker is IPlaybackAwareSpeaker;
        void OnPlaybackStarted()
        {
            lock (playbackGate)
            {
                if (playbackStarted || playbackClosed) return;
                playbackStarted = true;
                Commit();
                Observe(o => o.PlaybackStarted(turnId, DateTimeOffset.Now, comment));
            }
        }
        bool ClosePlayback()
        {
            lock (playbackGate) { playbackClosed = true; return playbackStarted; }
        }
        try
        {
            if (_speaker is IPlaybackAwareSpeaker awareSpeaker)
            {
                await awareSpeaker.SpeakAsync(awareSpeaker is VoicevoxSpeaker ? original : comment, OnPlaybackStarted, speakCts.Token);
            }
            else
            {
                await _speaker.SpeakAsync(comment, speakCts.Token);
                Commit(); // --no-voice 等は表示成功時に確定
            }
            if (ClosePlayback())
            {
                Observe(o => o.PlaybackEnded(turnId, DateTimeOffset.Now, "completed"));
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "spoken", comment, null, null));
            }
            else
            {
                // 再生開始を通知しない発話先 (--no-voice 等) では「話した」と断定しない
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "unobserved", null,
                    aware ? "発話は終わったが再生開始の通知が無かった" : "発話先が再生開始を通知しない", null));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log($"[error] 発話が期限 ({_speakTimeout.TotalSeconds:0}秒) を超えたため中止しました");
            CompleteFailedSpeech("timeout", "発話が期限切れ");
        }
        catch (OperationCanceledException)
        {
            if (ClosePlayback())
            {
                Observe(o => o.PlaybackEnded(turnId, DateTimeOffset.Now, "cancelled"));
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "partial", comment, "停止で中断", "cancelled"));
            }
            else Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "cancelled", null, "再生前に停止", "cancelled"));
            throw;
        }
        catch (Exception ex)
        {
            // 発話の失敗はログのみ。実況自体は成立しているので履歴には残す
            _log($"[error] 発話に失敗: {ex.GetType().Name}");
            CompleteFailedSpeech("failure", "合成または再生に失敗");
        }

        void CompleteFailedSpeech(string failureKind, string detail)
        {
            if (ClosePlayback())
            {
                Observe(o => o.PlaybackEnded(turnId, DateTimeOffset.Now, failureKind == "timeout" ? "cancelled" : "failed"));
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, "partial", comment, detail, failureKind));
            }
            else
            {
                Observe(o => o.TurnCompleted(turnId, DateTimeOffset.Now, failureKind == "timeout" ? "timeout" : "failed",
                    null, detail, failureKind));
            }
        }

        return comment;
    }
}
