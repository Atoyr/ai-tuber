using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.Live.Evaluation;

namespace Medoz.Studio.Commentary;

/// <summary>
/// 実況専用モード (<see cref="CommentaryLoop"/>) の観測を、統合セッションと同じ記録形式
/// (<see cref="SessionObservation"/>) に変換する。キャプチャ開始 = 話題選択 (topic)、出力デバイスの
/// 再生開始 = subtitle とし、遅延は統合セッションと同じ「話題選択 → 再生開始」で測る。
/// 再生開始を通知しない発話先のターンは "unobserved" として残し、発話時刻を作らない。
/// </summary>
public sealed class CommentaryObservationAdapter(SessionObservation observation) : ICommentaryObserver
{
    private static string Utterance(string turnId) => turnId + "-u";

    public void TurnStarted(string turnId, DateTimeOffset at)
        => observation.Observe(new TopicSelected(at, turnId, TopicKind.Screen, [], "画面キャプチャ (実況専用モード)"));

    public void PlaybackStarted(string turnId, DateTimeOffset at, string text)
    {
        // 本文は記録しない (subtitle は時刻・区切りのみ)。実況文はキャラクターの発話なので screen として伏せ字付きで残す
        observation.Observe(new SubtitleStarted(at, Utterance(turnId), 0, string.Empty, "neutral"));
        observation.Observe(new ScreenCommentarySpoken(at, text));
    }

    public void PlaybackEnded(string turnId, DateTimeOffset at, string outcome)
        => observation.Observe(new SubtitleEnded(at, Utterance(turnId), 0, outcome));

    public void TurnCompleted(string turnId, DateTimeOffset at, string status, string? spokenText, string? detail, string? failureKind)
        => observation.Observe(new Medoz.Live.TurnCompleted(at, turnId, TopicKind.Screen, status, spokenText, detail)
        {
            FailureKind = failureKind,
        });

    /// <summary>セッションの開始・終了 (沈黙・所要時間の基準)。</summary>
    public void State(SessionState state) => observation.Observe(new SessionStateChanged(DateTimeOffset.Now, state));
}
