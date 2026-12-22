using System.Text.RegularExpressions;

namespace Medoz.Voicevox;

/// <summary>
/// ストリーミング応答の生成中に、確定した文の音声合成だけを裏で先行開始する投機的 TTS セッション。
/// - 再生は一切行わない。全文審査に合格したセグメントだけに対して合成済み WAV を再利用する。
/// - 審査 NG や中断・破棄時は先行合成を即座にキャンセルし、未再生のまま破棄する。
/// - 文のパース結果やスタイルが最終セグメントと一致しない場合は通常の合成へ安全にフォールバックする。
/// </summary>
public sealed partial class SpeculativeTts : IDisposable
{
    private readonly ISynthesizer _inner;
    private readonly EmotionStyleMap _styles;
    private readonly IReadOnlyCollection<string> _allowedEmotions;
    private readonly Func<string, bool>? _canPreSynth;
    private readonly int _maxPreSynth;
    private readonly CancellationTokenSource _synthCts;
    private readonly SemaphoreSlim _concurrency;
    private readonly object _lock = new();
    private readonly Queue<(SpeechSegment Segment, Task<byte[]> Task)> _prefetched = new();
    private readonly List<Task> _allTasks = new();
    private string _currentEmotion = "neutral";
    private int _disposed;

    [GeneratedRegex(@"\[[a-zA-Z]+\]")]
    private static partial Regex StrayTagRegex();

    public SpeculativeTts(ISynthesizer inner, EmotionStyleMap styles,
                          IReadOnlyCollection<string> allowedEmotions,
                          CancellationToken outerCt,
                          Func<string, bool>? canPreSynth = null,
                          int maxPreSynth = 4, int maxConcurrency = 1)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _styles = styles ?? throw new ArgumentNullException(nameof(styles));
        _allowedEmotions = allowedEmotions ?? Array.Empty<string>();
        _canPreSynth = canPreSynth;
        _maxPreSynth = Math.Max(1, maxPreSynth);
        _synthCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        _concurrency = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    }

    /// <summary>投機的に合成を開始した文の件数 (観測・テスト用)。</summary>
    public int PrefetchedCount
    {
        get { lock (_lock) { return _allTasks.Count; } }
    }

    /// <summary>
    /// ストリーミング中に句点等で区切れた 1 文を受け取り、安全判定を満たす場合のみ先行合成を開始する。
    /// まだ再生は行わない。
    /// </summary>
    public void OfferSentence(string rawSentence)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(rawSentence)) return;

        EmotionParseResult parsed = EmotionTagParser.Parse(rawSentence);
        if (!string.IsNullOrEmpty(parsed.Emotion))
        {
            _currentEmotion = _allowedEmotions.Contains(parsed.Emotion, StringComparer.OrdinalIgnoreCase)
                ? parsed.Emotion.ToLowerInvariant()
                : "neutral";
        }
        string text = StrayTagRegex().Replace(parsed.Text, string.Empty).Trim();
        if (text.Length == 0) return;
        if (_canPreSynth is not null && !_canPreSynth(text)) return;

        int styleId = _currentEmotion == "neutral" ? _styles.DefaultStyleId : _styles.Resolve(_currentEmotion);
        var segment = new SpeechSegment(text, styleId);

        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _prefetched.Count >= _maxPreSynth) return;
            Task<byte[]> task = StartSynthesisAsync(segment);
            _prefetched.Enqueue((segment, task));
            _allTasks.Add(task);
        }
    }

    /// <summary>
    /// 全文審査に合格したあとの再生フェーズで使う <see cref="ISynthesizer"/> を返す。
    /// 先行合成済みのセグメントは即座に再利用し、不一致分は通常合成へフォールバックする。
    /// </summary>
    public ISynthesizer CreatePlaybackSynthesizer() => new PlaybackSynthesizer(this);

    private async Task<byte[]> StartSynthesisAsync(SpeechSegment segment)
    {
        CancellationToken ct = _synthCts.Token;
        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await _inner.SynthesizeAsync(segment, ct).ConfigureAwait(false);
        }
        finally
        {
            try { _concurrency.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private Task<byte[]>? TryDequeuePrefetched(SpeechSegment segment)
    {
        lock (_lock)
        {
            while (_prefetched.Count > 0)
            {
                var head = _prefetched.Peek();
                if (head.Segment == segment)
                {
                    _prefetched.Dequeue();
                    return head.Task;
                }
                // 先頭が一致しない場合、以降の文境界もずれている可能性があるため残りの先行キューを捨てる
                ClearRemainingLocked();
                return null;
            }
            return null;
        }
    }

    private void ClearRemainingLocked()
    {
        while (_prefetched.Count > 0)
        {
            var (_, task) = _prefetched.Dequeue();
            ObserveFault(task);
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(static t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _synthCts.Cancel(); } catch (ObjectDisposedException) { }

        Task[] tasks;
        lock (_lock)
        {
            ClearRemainingLocked();
            tasks = _allTasks.ToArray();
        }
        foreach (Task t in tasks) ObserveFault(t);

        if (tasks.Length == 0)
        {
            _synthCts.Dispose();
            _concurrency.Dispose();
        }
        else
        {
            _ = Task.WhenAll(tasks).ContinueWith(_ =>
            {
                _synthCts.Dispose();
                _concurrency.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private sealed class PlaybackSynthesizer(SpeculativeTts owner) : ISynthesizer
    {
        public async Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
        {
            if (owner.TryDequeuePrefetched(segment) is { } prefetched)
            {
                return await prefetched.WaitAsync(ct).ConfigureAwait(false);
            }
            return await owner._inner.SynthesizeAsync(segment, ct).ConfigureAwait(false);
        }
    }
}
