using System.Text.Json;
using Medoz.Live;
using Medoz.Live.Evaluation;
using Medoz.AiTuber.Core.Evaluation;

namespace Medoz.Studio.Events;

/// <summary>SSE で配信する1イベント (event 名 + JSON data)。</summary>
public sealed record SseEvent(string Name, string Data)
{
    internal (string Id, int Segment)? Speech { get; init; }

    /// <summary>SSE ワイヤ形式 (<c>event: ...\ndata: ...\n\n</c>) にする。data 内の改行も規約どおり分割する。</summary>
    public string ToWireFormat()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("event: ").Append(Name).Append('\n');
        foreach (string line in Data.Split('\n'))
        {
            sb.Append("data: ").Append(line).Append('\n');
        }
        sb.Append('\n');
        return sb.ToString();
    }
}

/// <summary>
/// <see cref="LiveEvent"/> → SSE イベントへの変換 (docs/studio-architecture.md の契約)。
/// pure static にしてユニットテスト対象にする。JSON はキャメルケース。
/// </summary>
public static class SseEventMapper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// LiveEvent を SSE イベントに変換する。<see cref="SessionStateChanged"/> は
    /// state イベント (アプリ状態と合成) として別経路で流すため null を返す。
    /// </summary>
    public static SseEvent? Map(LiveEvent liveEvent) => Map(liveEvent, synced: false);

    /// <summary>
    /// <paramref name="synced"/> が true (統合セッション) なら、reply / commentary に <c>synced: true</c> を付ける。
    /// 統合セッションの字幕は実際の再生開始に合わせた <c>subtitle</c> イベントで出すため、配信画面は synced な
    /// reply / commentary を字幕にしない (二重表示を防ぐ)。会話ログには従来どおり出す。
    /// </summary>
    public static SseEvent? Map(LiveEvent liveEvent, bool synced) => liveEvent switch
    {
        ReplySpoken spoken when synced => new SseEvent("reply", JsonSerializer.Serialize(new
        {
            at = spoken.At,
            text = spoken.Text,
            synced = true,
        }, JsonOptions)),
        ScreenCommentarySpoken screen => new SseEvent("commentary", JsonSerializer.Serialize(new
        {
            at = screen.At,
            text = screen.Text,
            synced = true,
        }, JsonOptions)),
        SubtitleStarted subtitle => new SseEvent("subtitle", JsonSerializer.Serialize(new
        {
            at = subtitle.At,
            utteranceId = subtitle.UtteranceId,
            segment = subtitle.Segment,
            text = subtitle.Text,
            emotion = subtitle.Emotion,
        }, JsonOptions)) { Speech = (subtitle.UtteranceId, subtitle.Segment) },
        SubtitleEnded ended => new SseEvent("subtitle-end", JsonSerializer.Serialize(new
        {
            at = ended.At,
            utteranceId = ended.UtteranceId,
            segment = ended.Segment,
            outcome = ended.Outcome,
        }, JsonOptions)) { Speech = (ended.UtteranceId, ended.Segment) },
        TopicSelected topic => new SseEvent("topic", JsonSerializer.Serialize(new
        {
            at = topic.At,
            turnId = topic.TurnId,
            kind = topic.Kind.ToString(),
            eventIds = topic.EventIds,
            reason = topic.Reason,
        }, JsonOptions)),
        TurnCompleted turn => new SseEvent("turn", JsonSerializer.Serialize(new
        {
            at = turn.At,
            turnId = turn.TurnId,
            kind = turn.Kind.ToString(),
            status = turn.Status,
            text = turn.SpokenText,
            detail = LogRedactor.Default.Redact(turn.Detail),
        }, JsonOptions)),
        AvatarStatusChanged avatar => new SseEvent("avatar", JsonSerializer.Serialize(new
        {
            at = avatar.At,
            state = avatar.Status.State.ToString(),
            adapter = avatar.Status.Adapter,
            detail = LogRedactor.Default.Redact(avatar.Status.Detail),
            expression = avatar.Status.Expression,
        }, JsonOptions)),
        CommentsPicked picked => new SseEvent("comments", JsonSerializer.Serialize(new
        {
            at = picked.At,
            comments = picked.Comments.Select(c => new { author = c.Author, text = c.Message }).ToArray(),
        }, JsonOptions)),
        ReplySpoken spoken => new SseEvent("reply", JsonSerializer.Serialize(new
        {
            at = spoken.At,
            text = spoken.Text,
        }, JsonOptions)),
        ReplySkipped skipped => new SseEvent("skip", JsonSerializer.Serialize(new
        {
            at = skipped.At,
            reason = LogRedactor.Default.Redact(SessionObservation.StripRejectedText(skipped.Reason)),
        }, JsonOptions)),
        FreeTalkTriggered freetalk => new SseEvent("freetalk", JsonSerializer.Serialize(new
        {
            at = freetalk.At,
        }, JsonOptions)),
        StreamNoteSaved note => new SseEvent("note", JsonSerializer.Serialize(new
        {
            at = note.At,
            summary = note.Summary,
            reviewRequired = true,
        }, JsonOptions)),
        SessionNotice notice => Log(notice.At, notice.Level, notice.Message),
        SessionStateChanged => null, // state イベントとして別経路 (アプリ状態と合成) で流す
        _ => null,
    };

    /// <summary>live / voicevox / purupuru / commentary の状態を合成した state イベントを作る。</summary>
    public static SseEvent State(string live, string voicevox, string purupuru, string commentary,
                                 string unified = "Stopped")
        => new("state", JsonSerializer.Serialize(new { live, voicevox, purupuru, commentary, unified }, JsonOptions));

    /// <summary>ゲーム実況の発話 (commentary イベント) を作る。</summary>
    public static SseEvent Commentary(DateTimeOffset at, string text, bool synced = false)
        => synced
            ? new("commentary", JsonSerializer.Serialize(new { at, text, synced = true }, JsonOptions))
            : new("commentary", JsonSerializer.Serialize(new { at, text }, JsonOptions));

    /// <summary>システムメッセージの log イベントを作る。</summary>
    public static SseEvent Log(DateTimeOffset at, string level, string message)
        => new("log", JsonSerializer.Serialize(new { at, level, message = LogRedactor.Default.Redact(message) }, JsonOptions));
}
