using Medoz.Voicevox;

namespace Medoz.GameCommentary;

/// <summary>
/// VOICEVOX で文単位パイプライン合成し、指定の出力デバイス (VB-CABLE 等) へ再生する発話実装。
/// 1文目を再生しながら次文を先行合成することで、長文実況の初回発話までの遅延を下げる。
/// </summary>
public sealed class VoicevoxSpeaker : IPlaybackAwareSpeaker, IDisposable
{
    private readonly AudioPlayer _player;
    private readonly TtsPipeline _pipeline;
    private readonly int _speakerId;
    private readonly EmotionStyleMap? _styleMap;
    private readonly IReadOnlyCollection<string>? _allowedEmotions;
    private readonly Action<SegmentPlayback, string, string>? _onSegment;
    private long _utteranceSeq;

    /// <param name="styleMap">
    /// Phase H の感情タグ (モード指示) を解釈するマップ。指定すると発話先頭の
    /// <c>[joy]</c> 等を本文から除去し、対応する VOICEVOX スタイルに切り替える。
    /// null なら従来どおり speakerId 固定・タグ処理なし。
    /// </param>
    /// <param name="allowedEmotions">字幕・表情連携で許可する感情タグ集合 (省略時は styleMap のキーまたは neutral)。</param>
    /// <param name="onSegment">各文の再生開始・終了・中断通知 (Studio の字幕・Live2D 表情同期用)。</param>
    public VoicevoxSpeaker(VoicevoxClient voicevox, AudioPlayer player, int speakerId,
                           EmotionStyleMap? styleMap = null,
                           IReadOnlyCollection<string>? allowedEmotions = null,
                           Action<SegmentPlayback, string, string>? onSegment = null)
    {
        ArgumentNullException.ThrowIfNull(voicevox);
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _speakerId = speakerId;
        _styleMap = styleMap;
        _allowedEmotions = allowedEmotions;
        _onSegment = onSegment;
        _pipeline = new TtsPipeline(new VoicevoxSynthesizer(voicevox), new PlayerSink(player));
    }

    public Task SpeakAsync(string text, CancellationToken ct = default)
        => SpeakCoreAsync(text, onPlaybackStarted: null, ct);

    /// <summary>出力デバイスが再生を開始した直後に onPlaybackStarted を呼ぶ (AudioPlayer の開始通知)。</summary>
    public Task SpeakAsync(string text, Action onPlaybackStarted, CancellationToken ct = default)
        => SpeakCoreAsync(text, onPlaybackStarted, ct);

    private async Task SpeakCoreAsync(string text, Action? onPlaybackStarted, CancellationToken ct)
    {
        var segments = BuildSegments(text);
        if (segments.Count == 0) return;

        string utteranceId = $"comm-{Interlocked.Increment(ref _utteranceSeq)}";
        int startedNotified = 0;

        static async IAsyncEnumerable<SpeechSegment> ToAsync(IReadOnlyList<(SpeechSegment Segment, string Emotion)> items)
        {
            await Task.CompletedTask;
            foreach (var item in items) yield return item.Segment;
        }

        await _pipeline.RunAsync(ToAsync(segments), playback =>
        {
            string emotion = playback.Index < segments.Count ? segments[playback.Index].Emotion : "neutral";
            if (playback.Phase == PlaybackPhase.Started && Interlocked.Exchange(ref startedNotified, 1) == 0)
            {
                onPlaybackStarted?.Invoke();
            }
            if (_onSegment is not null)
            {
                try { _onSegment(playback, utteranceId, emotion); }
                catch { /* UI・表情通知の失敗で発話を止めない */ }
            }
        }, ct);
    }

    private List<(SpeechSegment Segment, string Emotion)> BuildSegments(string text)
    {
        var result = new List<(SpeechSegment, string)>();
        string currentEmotion = "neutral";
        foreach (string sentence in SentenceSplitter.Split(text ?? string.Empty))
        {
            EmotionParseResult parsed = EmotionTagParser.Parse(sentence);
            if (!string.IsNullOrEmpty(parsed.Emotion))
            {
                bool allowed = _allowedEmotions is not null
                    ? _allowedEmotions.Contains(parsed.Emotion, StringComparer.OrdinalIgnoreCase)
                    : _styleMap is not null;
                currentEmotion = allowed ? parsed.Emotion.ToLowerInvariant() : "neutral";
            }
            string body = EmotionTagParser.StripTags(parsed.Text);
            if (body.Length == 0) continue;
            int styleId = _styleMap is null || currentEmotion == "neutral"
                ? _speakerId
                : _styleMap.Resolve(currentEmotion);
            result.Add((new SpeechSegment(body, styleId), currentEmotion));
        }
        return result;
    }

    public void Dispose() => _player.Dispose();

    private sealed class PlayerSink(AudioPlayer player) : IPlaybackStartAwareSink
    {
        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => player.PlayWavAsync(wav, ct);
        public Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
            => player.PlayWavAsync(wav, onStarted, ct);
    }
}
