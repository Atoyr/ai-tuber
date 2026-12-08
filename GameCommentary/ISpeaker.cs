namespace Medoz.GameCommentary;

/// <summary>
/// 実況テキストを発話する抽象。VOICEVOX 発話 (<see cref="VoicevoxSpeaker"/>) と、
/// コンソール出力のみの dry-run (<see cref="NullSpeaker"/>) を差し替えられるようにする。
/// </summary>
public interface ISpeaker
{
    Task SpeakAsync(string text, CancellationToken ct = default);
}

/// <summary>--no-voice 用。発話せず何もしない (コンソール出力はループ側が行う)。</summary>
public sealed class NullSpeaker : ISpeaker
{
    public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// 出力デバイスで実際に再生を開始した時点を通知できる発話先 (実況専用モードの再生開始観測)。
/// 合成に失敗した・再生前に止めた発話では <c>onPlaybackStarted</c> を呼ばない。
/// </summary>
public interface IPlaybackAwareSpeaker : ISpeaker
{
    Task SpeakAsync(string text, Action onPlaybackStarted, CancellationToken ct = default);
}

/// <summary>
/// 実況1回 (キャプチャ → 生成 → 審査 → 発話) の観測。統合セッションと同じ「話題選択 → 再生開始」の遅延を
/// 実況専用モードでも測れるようにする。実装の例外は実況ループに影響させない。
/// </summary>
public interface ICommentaryObserver
{
    /// <summary>キャプチャを開始した (統合セッションの話題選択に相当)。</summary>
    void TurnStarted(string turnId, DateTimeOffset at);

    /// <summary>出力デバイスで再生を開始した。<see cref="IPlaybackAwareSpeaker"/> でない発話先では呼ばれない。</summary>
    void PlaybackStarted(string turnId, DateTimeOffset at, string text);

    /// <summary>再生が終わった。outcome は "completed" / "cancelled" / "failed"。</summary>
    void PlaybackEnded(string turnId, DateTimeOffset at, string outcome);

    /// <summary>
    /// 1回の結果。status は "spoken" (再生開始を観測し最後まで再生) / "partial" (再生開始後に中断・失敗) /
    /// "unobserved" (発話先が再生開始を通知しないため再生を確認できない) / "rejected" / "failed" / "timeout" / "empty"。
    /// failureKind は partial / 失敗の分類 ("timeout" / "failure" / "cancelled")。
    /// </summary>
    void TurnCompleted(string turnId, DateTimeOffset at, string status, string? spokenText, string? detail, string? failureKind);
}
