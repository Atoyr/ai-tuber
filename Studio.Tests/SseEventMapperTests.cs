using System.Text.Json;
using Medoz.Live;
using Medoz.Studio.Events;
using Xunit;

namespace Medoz.Studio.Tests;

/// <summary>
/// LiveEvent → SSE JSON 変換のテスト (docs/studio-architecture.md の SSE イベント形式)。
/// フロントエンド (wwwroot/app.js) はこの契約で実装されているため、event 名とキー名を厳守する。
/// </summary>
public class SseEventMapperTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 15, 20, 31, 5, TimeSpan.FromHours(9));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void CommentsPickedはcommentsイベントになる()
    {
        var comments = new[] { new Comment("viewer1", "初見です"), new Comment("viewer2", "こんばんは") };

        var sseEvent = SseEventMapper.Map(new CommentsPicked(At, comments));

        Assert.NotNull(sseEvent);
        Assert.Equal("comments", sseEvent!.Name);
        var data = Parse(sseEvent.Data);
        Assert.Contains("2026-07-15T20:31:05", data.GetProperty("at").GetString());
        var list = data.GetProperty("comments").EnumerateArray().ToArray();
        Assert.Equal(2, list.Length);
        Assert.Equal("viewer1", list[0].GetProperty("author").GetString());
        Assert.Equal("初見です", list[0].GetProperty("text").GetString());
    }

    [Fact]
    public void ReplySpokenはreplyイベントになる()
    {
        var sseEvent = SseEventMapper.Map(new ReplySpoken(At, "[joy]こんばんは!"));

        Assert.NotNull(sseEvent);
        Assert.Equal("reply", sseEvent!.Name);
        Assert.Equal("[joy]こんばんは!", Parse(sseEvent.Data).GetProperty("text").GetString());
    }

    [Fact]
    public void ReplySkippedはskipイベントになる()
    {
        var sseEvent = SseEventMapper.Map(new ReplySkipped(At, "フィルタに掛かった応答"));

        Assert.NotNull(sseEvent);
        Assert.Equal("skip", sseEvent!.Name);
        Assert.Equal("フィルタに掛かった応答", Parse(sseEvent.Data).GetProperty("reason").GetString());
    }

    [Fact]
    public void FreeTalkTriggeredはfreetalkイベントになる()
    {
        var sseEvent = SseEventMapper.Map(new FreeTalkTriggered(At));

        Assert.NotNull(sseEvent);
        Assert.Equal("freetalk", sseEvent!.Name);
        Assert.Contains("2026-07-15T20:31:05", Parse(sseEvent.Data).GetProperty("at").GetString());
    }

    [Fact]
    public void StreamNoteSavedはnoteイベントになる()
    {
        var sseEvent = SseEventMapper.Map(new StreamNoteSaved(At, "今日は初配信だった"));

        Assert.NotNull(sseEvent);
        Assert.Equal("note", sseEvent!.Name);
        Assert.Equal("今日は初配信だった", Parse(sseEvent.Data).GetProperty("summary").GetString());
        Assert.True(Parse(sseEvent.Data).GetProperty("reviewRequired").GetBoolean());
    }

    [Fact]
    public void SessionStateChangedはnullを返しstateイベントは合成経由で流す()
    {
        // live 単独の状態変化はアプリ状態と合成した state イベントとして別経路で流す
        Assert.Null(SseEventMapper.Map(new SessionStateChanged(At, SessionState.Running)));
    }

    [Fact]
    public void Stateイベントは4セクションの状態を1つのJSONに合成する()
    {
        var sseEvent = SseEventMapper.State("Running", "Running", "RunningExternal", "Stopped");

        Assert.Equal("state", sseEvent.Name);
        var data = Parse(sseEvent.Data);
        Assert.Equal("Running", data.GetProperty("live").GetString());
        Assert.Equal("Running", data.GetProperty("voicevox").GetString());
        Assert.Equal("RunningExternal", data.GetProperty("purupuru").GetString());
        Assert.Equal("Stopped", data.GetProperty("commentary").GetString());
    }

    [Fact]
    public void Commentaryイベントはゲーム実況の発話を持つ()
    {
        var sseEvent = SseEventMapper.Commentary(At, "[joy]敵が出てきたよ!");

        Assert.Equal("commentary", sseEvent.Name);
        Assert.Equal("[joy]敵が出てきたよ!", Parse(sseEvent.Data).GetProperty("text").GetString());
    }

    [Fact]
    public void Logイベントはlevelとmessageを持つ()
    {
        var sseEvent = SseEventMapper.Log(At, "error", "起動に失敗しました");

        Assert.Equal("log", sseEvent.Name);
        var data = Parse(sseEvent.Data);
        Assert.Equal("error", data.GetProperty("level").GetString());
        Assert.Equal("起動に失敗しました", data.GetProperty("message").GetString());
    }

    // ---- 統合セッション (字幕は実際の再生開始に同期) ----

    [Fact]
    public void 統合セッションの字幕イベントは再生単位のIDと感情を持つ()
    {
        var started = SseEventMapper.Map(new SubtitleStarted(At, "t1-u", 0, "こんにちは。", "joy"), synced: true)!;
        var ended = SseEventMapper.Map(new SubtitleEnded(At, "t1-u", 0, "cancelled"), synced: true)!;

        Assert.Equal("subtitle", started.Name);
        Assert.Equal("t1-u", Parse(started.Data).GetProperty("utteranceId").GetString());
        Assert.Equal("joy", Parse(started.Data).GetProperty("emotion").GetString());
        Assert.Equal("subtitle-end", ended.Name);
        Assert.Equal("cancelled", Parse(ended.Data).GetProperty("outcome").GetString());
    }

    [Fact]
    public void 統合セッションのreplyとcommentaryはsyncedで配信画面の二重字幕を防ぐ()
    {
        var reply = SseEventMapper.Map(new ReplySpoken(At, "はーい"), synced: true)!;
        var screen = SseEventMapper.Map(new ScreenCommentarySpoken(At, "敵だ"), synced: true)!;
        var legacy = SseEventMapper.Map(new ReplySpoken(At, "はーい"))!;

        Assert.True(Parse(reply.Data).GetProperty("synced").GetBoolean());
        Assert.Equal("commentary", screen.Name);
        Assert.True(Parse(screen.Data).GetProperty("synced").GetBoolean());
        Assert.False(Parse(legacy.Data).TryGetProperty("synced", out _)); // 従来の Live は変わらない
    }

    [Fact]
    public void 話題選択とターン結果とアバター状態もイベントになる()
    {
        var topic = SseEventMapper.Map(new TopicSelected(At, "t1", TopicKind.Screen, ["s3"], "コメントが無いため"), true)!;
        var turn = SseEventMapper.Map(new TurnCompleted(At, "t1", TopicKind.Screen, "partial", "前半。", "停止により中断"), true)!;
        var avatar = SseEventMapper.Map(new AvatarStatusChanged(At,
            new AvatarStatus(AvatarLinkState.Unsupported, "PuruPuru", "neutral 固定", "neutral")), true)!;

        Assert.Equal("s3", Parse(topic.Data).GetProperty("eventIds")[0].GetString());
        Assert.Equal("Screen", Parse(topic.Data).GetProperty("kind").GetString());
        Assert.Equal("partial", Parse(turn.Data).GetProperty("status").GetString());
        Assert.Equal("Unsupported", Parse(avatar.Data).GetProperty("state").GetString());
    }

    [Fact]
    public void Stateイベントは統合セッションの状態も含む()
    {
        var data = Parse(SseEventMapper.State("Stopped", "Running", "Running", "Stopped", "Running").Data);
        Assert.Equal("Running", data.GetProperty("unified").GetString());
    }
}
