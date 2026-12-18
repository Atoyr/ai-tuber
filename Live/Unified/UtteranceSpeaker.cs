using System.Text.RegularExpressions;
using Medoz.Voicevox;

namespace Medoz.Live;

/// <summary>発話1回の結果。<see cref="SpokenText"/> は実際に再生を開始した単位だけを連結したもの。</summary>
public sealed record UtteranceResult(string SpokenText, int StartedSegments, int TotalSegments, Exception? Error)
{
    /// <summary>全単位を最後まで再生したか。</summary>
    public bool Completed => Error is null && StartedSegments == TotalSegments;
}

/// <summary>
/// 審査済みの発話を文単位で合成・再生し、**実際の再生開始・終了**に合わせて字幕イベントと表情を同期する
/// (design.md「アバター、字幕、音声の同期」)。
/// - 字幕 (<see cref="SubtitleStarted"/>) と表情はシンクが再生を開始した時点で出す。合成失敗・再生前の中止では出さない
/// - 終了・中断・失敗 (<see cref="SubtitleEnded"/>) で表情を neutral に戻す
/// - 感情タグは許可値 (VOICEVOX スタイル設定のキー) に正規化し、未知値は neutral。本文中に残ったタグは読み上げない
/// - 例外は投げず <see cref="UtteranceResult.Error"/> で返す (呼び出し側が部分発話を履歴に残せるように)
/// </summary>
public sealed partial class UtteranceSpeaker
{
    private readonly ISynthesizer _synthesizer;
    private readonly IAudioSink _sink;
    private readonly TtsPipeline _pipeline;
    private readonly AvatarSync _avatar;
    private readonly Action<LiveEvent> _raise;

    [GeneratedRegex(@"\[[a-zA-Z]+\]")]
    private static partial Regex StrayTagRegex();

    public UtteranceSpeaker(ISynthesizer synthesizer, IAudioSink sink, AvatarSync avatar, Action<LiveEvent> raise)
    {
        _synthesizer = synthesizer ?? throw new ArgumentNullException(nameof(synthesizer));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _pipeline = new TtsPipeline(_synthesizer, _sink);
        _avatar = avatar ?? throw new ArgumentNullException(nameof(avatar));
        _raise = raise ?? throw new ArgumentNullException(nameof(raise));
    }

    /// <summary>発話テキストを文単位のセグメント (本文・感情・スタイル) に分解する。純粋関数。</summary>
    /// <param name="anomalies">感情タグの異常 (未定義タグ・本文中のタグ) の説明を受け取る。</param>
    public static IReadOnlyList<(SpeechSegment Segment, string Emotion)> BuildSegments(
        string approvedText, EmotionStyleMap styles, IReadOnlyCollection<string> allowedEmotions, List<string>? anomalies = null)
    {
        var result = new List<(SpeechSegment, string)>();
        string current = AvatarSync.Neutral;
        foreach (string sentence in SentenceSplitter.Split(approvedText ?? string.Empty))
        {
            EmotionParseResult parsed = EmotionTagParser.Parse(sentence);
            if (!string.IsNullOrEmpty(parsed.Emotion))
            {
                if (allowedEmotions.Contains(parsed.Emotion, StringComparer.OrdinalIgnoreCase))
                {
                    current = parsed.Emotion.ToLowerInvariant();
                }
                else
                {
                    anomalies?.Add("感情タグが未定義のため neutral で発話しました");
                    current = AvatarSync.Neutral;
                }
            }
            string text = parsed.Text;
            if (StrayTagRegex().IsMatch(text))
            {
                anomalies?.Add("文中の感情タグを読み上げから除外しました");
                text = StrayTagRegex().Replace(text, string.Empty).Trim();
            }
            if (text.Length == 0)
            {
                continue; // タグだけの文
            }
            int style = current == AvatarSync.Neutral ? styles.DefaultStyleId : styles.Resolve(current);
            result.Add((new SpeechSegment(text, style), current));
        }
        return result;
    }

    /// <summary>審査済みテキストを発話する。ct のキャンセル・期限切れは Error (OperationCanceledException) で返す。</summary>
    public async Task<UtteranceResult> SpeakAsync(string utteranceId, string approvedText, EmotionStyleMap styles,
                                                  IReadOnlyCollection<string> allowedEmotions, CancellationToken ct)
    {
        var anomalies = new List<string>();
        var segments = BuildSegments(approvedText, styles, allowedEmotions, anomalies);
        return await SpeakAsync(utteranceId, segments, anomalies, ct);
    }

    // UnifiedSession moderates these exact transformed segments before handing them to the pipeline.
    internal async Task<UtteranceResult> SpeakAsync(string utteranceId,
        IReadOnlyList<(SpeechSegment Segment, string Emotion)> segments, IReadOnlyList<string> anomalies,
        CancellationToken ct, ISynthesizer? synthesizerOverride = null)
    {
        foreach (string anomaly in anomalies)
        {
            _raise(new SessionNotice(DateTimeOffset.Now, "warn", anomaly));
        }
        if (segments.Count == 0)
        {
            return new UtteranceResult(string.Empty, 0, 0, null);
        }

        var started = new SortedDictionary<int, string>();
        var gate = new object();
        void Observe(SegmentPlayback p)
        {
            string emotion = p.Index < segments.Count ? segments[p.Index].Emotion : AvatarSync.Neutral;
            switch (p.Phase)
            {
                case PlaybackPhase.Started:
                    lock (gate) { started[p.Index] = p.Segment.Text; }
                    _avatar.OnPlaybackStarted(emotion);
                    _raise(new SubtitleStarted(DateTimeOffset.Now, utteranceId, p.Index, p.Segment.Text, emotion));
                    break;
                case PlaybackPhase.Completed:
                    // 連続する文の合間で neutral に戻して表情がちらつかないよう、最終文の完了時のみ終了通知する
                    if (p.Index == segments.Count - 1) _avatar.OnPlaybackEnded();
                    _raise(new SubtitleEnded(DateTimeOffset.Now, utteranceId, p.Index, "completed"));
                    break;
                case PlaybackPhase.Cancelled:
                case PlaybackPhase.Failed:
                    _avatar.OnPlaybackEnded();
                    bool wasStarted;
                    lock (gate) { wasStarted = started.ContainsKey(p.Index); }
                    if (wasStarted)
                    {
                        _raise(new SubtitleEnded(DateTimeOffset.Now, utteranceId, p.Index,
                            p.Phase == PlaybackPhase.Cancelled ? "cancelled" : "failed"));
                    }
                    break;
            }
        }

        Exception? error = null;
        var pipeline = synthesizerOverride is null ? _pipeline : new TtsPipeline(synthesizerOverride, _sink);
        try
        {
            await pipeline.RunAsync(ToAsync(segments.Select(s => s.Segment)), Observe, ct);
        }
        catch (Exception ex)
        {
            error = ex;
            _avatar.OnPlaybackEnded(); // 合成失敗などで再生通知が来ない場合も表情を残さない
        }
        string spoken;
        int count;
        lock (gate)
        {
            spoken = string.Concat(started.Values);
            count = started.Count;
        }
        return new UtteranceResult(spoken, count, segments.Count, error);
    }

    private static async IAsyncEnumerable<SpeechSegment> ToAsync(IEnumerable<SpeechSegment> segments)
    {
        foreach (SpeechSegment s in segments)
        {
            yield return s;
        }
        await Task.CompletedTask;
    }
}
