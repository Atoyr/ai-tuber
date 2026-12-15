using Medoz.AiTuber.Core;
using Medoz.GameCommentary;

namespace Medoz.GameCommentary.Tests;

/// <summary>実況専用モードの再生開始観測 (<see cref="ICommentaryObserver"/>)。実機は使わない。</summary>
public sealed class CommentaryObservationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "commentary-observe-" + Guid.NewGuid().ToString("N"));

    public CommentaryObservationTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"),
            """{ "schemaVersion": 1, "name": "t", "slug": "t", "voice": { "speakerId": 3, "emotionStyles": {} } }""");
        File.WriteAllText(Path.Combine(_dir, "soul.md"), "人格");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "実況");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private CommentaryLoop Loop(ISpeaker speaker, Recorder observer, string reply = "敵が来た!",
                                FakeWindowCapture? capture = null, TimeSpan? speakTimeout = null)
        => new(capture ?? new FakeWindowCapture(),
               new Persona(new FakeChatClient(reply), PersonaPackage.Load(_dir), "game_system.md"),
               new ModerationFilter(["禁止"]), speaker, log: _ => { }, onSpeaking: _ => { },
               speakTimeout: speakTimeout, observer: observer);

    [Fact]
    public async Task 再生開始を通知する発話先では開始から再生開始までと終了を記録する()
    {
        var observer = new Recorder();
        await Loop(new AwareSpeaker(), observer).RunOnceAsync();

        Assert.Equal(["start", "playback", "end:completed", "turn:spoken"], observer.Steps);
        Assert.Equal("敵が来た!", observer.SpokenText);
        Assert.All(observer.Turns, t => Assert.Equal(observer.Turns[0], t)); // 同じ turnId
    }

    [Fact]
    public async Task 再生開始を通知しない発話先では話したと断定しない()
    {
        var observer = new Recorder();
        await Loop(new FakeSpeaker(), observer).RunOnceAsync();

        Assert.Equal(["start", "turn:unobserved"], observer.Steps);
        Assert.Null(observer.SpokenText);
    }

    [Fact]
    public async Task 再生前の合成失敗は失敗_再生後の失敗は部分発話として記録する()
    {
        var before = new Recorder();
        var failed = Loop(new AwareSpeaker { FailBeforeStart = true }, before);
        await failed.RunOnceAsync();
        Assert.Empty(failed.History);
        Assert.Equal(["start", "turn:failed"], before.Steps);

        var after = new Recorder();
        var interrupted = Loop(new AwareSpeaker { FailAfterStart = true }, after);
        await interrupted.RunOnceAsync();
        Assert.Equal("敵が来た!", Assert.Single(interrupted.History));
        Assert.Equal(["start", "playback", "end:failed", "turn:partial"], after.Steps);
        Assert.Equal("failure", after.FailureKind);
    }

    [Fact]
    public async Task 発話の期限切れは再生開始の有無で区別する()
    {
        var observer = new Recorder();
        await Loop(new AwareSpeaker { HangAfterStart = true }, observer, speakTimeout: TimeSpan.FromMilliseconds(50)).RunOnceAsync();

        Assert.Equal(["start", "playback", "end:cancelled", "turn:partial"], observer.Steps);
        Assert.Equal("timeout", observer.FailureKind);
    }

    [Fact]
    public async Task 審査不許可とキャプチャ失敗は再生なしで記録する()
    {
        var rejected = new Recorder();
        await Loop(new AwareSpeaker(), rejected, reply: "禁止の話").RunOnceAsync();
        Assert.Equal(["start", "turn:rejected"], rejected.Steps);

        var failed = new Recorder();
        await Loop(new AwareSpeaker(), failed, capture: new FakeWindowCapture(toThrow: new InvalidOperationException("x"))).RunOnceAsync();
        Assert.Equal(["start", "turn:failed"], failed.Steps);
    }

    [Fact]
    public async Task 停止で中断した再生は部分発話として記録して停止を伝える()
    {
        var observer = new Recorder();
        using var cts = new CancellationTokenSource();
        var speaker = new AwareSpeaker { HangAfterStart = true, OnStarted = cts.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Loop(speaker, observer).RunOnceAsync(cts.Token));

        Assert.Equal(["start", "playback", "end:cancelled", "turn:partial"], observer.Steps);
        Assert.Equal("cancelled", observer.FailureKind);
    }

    [Fact]
    public async Task 観測側の例外は実況と発話を止めない()
    {
        var speaker = new AwareSpeaker();
        string? result = await Loop(speaker, new Recorder { Throw = true }).RunOnceAsync();

        Assert.Equal("敵が来た!", result);
        Assert.Equal(1, speaker.Calls);
    }

    private sealed class AwareSpeaker : IPlaybackAwareSpeaker
    {
        public bool FailBeforeStart { get; init; }
        public bool FailAfterStart { get; init; }
        public bool HangAfterStart { get; init; }
        public Action? OnStarted { get; init; }
        public int Calls;

        public Task SpeakAsync(string text, CancellationToken ct = default) => SpeakAsync(text, () => { }, ct);

        public async Task SpeakAsync(string text, Action onPlaybackStarted, CancellationToken ct = default)
        {
            Calls++;
            if (FailBeforeStart) throw new InvalidOperationException("synthesis failed");
            onPlaybackStarted();
            OnStarted?.Invoke();
            if (FailAfterStart) throw new InvalidOperationException("device lost");
            if (HangAfterStart) await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task 遅れて届いた再生開始を完了後の発話として記録しない()
    {
        var observer = new Recorder();
        var speaker = new LateSpeaker();
        await Loop(speaker, observer).RunOnceAsync();
        speaker.Start!();
        Assert.Equal(["start", "turn:unobserved"], observer.Steps);
    }

    [Fact]
    public async Task 生成前の停止も未発話のキャンセルとして記録する()
    {
        var observer = new Recorder();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Loop(new AwareSpeaker(), observer).RunOnceAsync(cts.Token));
        Assert.Equal(["start", "turn:cancelled"], observer.Steps);
        Assert.Null(observer.SpokenText);
    }

    private sealed class LateSpeaker : IPlaybackAwareSpeaker
    {
        public Action? Start;
        public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task SpeakAsync(string text, Action onPlaybackStarted, CancellationToken ct = default)
        { Start = onPlaybackStarted; return Task.CompletedTask; }
    }

    private sealed class Recorder : ICommentaryObserver
    {
        public List<string> Steps { get; } = [];
        public List<string> Turns { get; } = [];
        public string? SpokenText { get; private set; }
        public string? FailureKind { get; private set; }
        public bool Throw { get; init; }

        private void Add(string turnId, string step)
        {
            lock (Steps) { Steps.Add(step); Turns.Add(turnId); }
            if (Throw) throw new InvalidOperationException("observer bug");
        }

        public void TurnStarted(string turnId, DateTimeOffset at) => Add(turnId, "start");
        public void PlaybackStarted(string turnId, DateTimeOffset at, string text) => Add(turnId, "playback");
        public void PlaybackEnded(string turnId, DateTimeOffset at, string outcome) => Add(turnId, "end:" + outcome);

        public void TurnCompleted(string turnId, DateTimeOffset at, string status, string? spokenText, string? detail, string? failureKind)
        {
            SpokenText = spokenText;
            FailureKind = failureKind;
            Add(turnId, "turn:" + status);
        }
    }
}
