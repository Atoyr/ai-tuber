using System.Collections.Concurrent;
using Medoz.AiTuber.Core;
using Medoz.Live;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

namespace Medoz.Live.Tests;

/// <summary>統合セッション (コメント + 画面・単一の発話経路) と、字幕・表情の再生同期のテスト。</summary>
public sealed class UnifiedSessionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Dictionary<string, int> Styles = new() { ["joy"] = 1, ["sad"] = 22 };

    private readonly string _dir;
    private readonly PersonaPackage _package;

    public UnifiedSessionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aituber-unified-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"),
            """{ "schemaVersion": 1, "name": "テスト", "slug": "test", "voice": { "speakerId": 3, "emotionStyles": {} } }""");
        File.WriteAllText(Path.Combine(_dir, "soul.md"), "テスト人格");
        File.WriteAllText(Path.Combine(_dir, "live_system.md"), "配信モード");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "実況モード");
        _package = PersonaPackage.Load(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    // ---- 発話単位の同期 (UtteranceSpeaker) ----

    [Fact]
    public void 未定義の感情タグはneutralにし_文中のタグは読み上げない()
    {
        var anomalies = new List<string>();
        var segments = UtteranceSpeaker.BuildSegments("[joy]やったね。[angry]むむ。途中に[sad]タグ。",
            new EmotionStyleMap(3, Styles), Styles.Keys, anomalies);

        Assert.Equal(["joy", "neutral", "neutral"], segments.Select(s => s.Emotion));
        Assert.Equal([1, 3, 3], segments.Select(s => s.Segment.StyleId));
        Assert.Equal("途中にタグ。", segments[2].Segment.Text);
        Assert.Equal(2, anomalies.Count);
    }

    [Fact]
    public async Task 字幕と表情は実際に再生を開始した単位だけに出し_合成失敗以降は出さない()
    {
        var events = new ConcurrentQueue<LiveEvent>();
        var adapter = new FakeAvatar(supportsExpressions: true);
        await using var avatar = new AvatarSync(adapter);
        await avatar.StartAsync(CancellationToken.None);
        var synth = new FakeSynth { FailWhen = t => t.Contains("二文目"), BeforeFailure = () => WaitFor(() => events.OfType<SubtitleStarted>().Any()) };
        var sink = new FakeSink();
        var speaker = new UtteranceSpeaker(synth, sink, avatar, events.Enqueue);

        UtteranceResult result = await speaker.SpeakAsync("u1", "[joy]一文目。二文目。三文目。",
            new EmotionStyleMap(3, Styles), Styles.Keys, CancellationToken.None);

        Assert.Equal("一文目。", result.SpokenText);
        Assert.Equal(1, result.StartedSegments);
        Assert.Equal(3, result.TotalSegments);
        Assert.NotNull(result.Error);
        var subtitles = events.OfType<SubtitleStarted>().ToList();
        Assert.Equal(["一文目。"], subtitles.Select(s => s.Text));
        Assert.Equal("joy", subtitles[0].Emotion);
        Assert.Equal("completed", events.OfType<SubtitleEnded>().Single().Outcome);
        await WaitFor(() => adapter.Calls.Contains("reset"));
        Assert.Equal(AvatarSync.Neutral, avatar.DesiredExpression);
    }

    [Fact]
    public async Task 再生デバイスが開始前に失敗したら字幕を出さない()
    {
        var events = new ConcurrentQueue<LiveEvent>();
        await using var avatar = new AvatarSync(null, enabled: false);
        var sink = new FakeSink { FailBeforeStart = true };
        var speaker = new UtteranceSpeaker(new FakeSynth(), sink, avatar, events.Enqueue);

        UtteranceResult result = await speaker.SpeakAsync("u1", "こんにちは。",
            new EmotionStyleMap(3, Styles), Styles.Keys, CancellationToken.None);

        Assert.Equal(string.Empty, result.SpokenText);
        Assert.Empty(events.OfType<SubtitleStarted>());
        Assert.Empty(events.OfType<SubtitleEnded>());
    }

    // ---- アバター連携 (AvatarSync) ----

    [Fact]
    public async Task 表情は再生開始で設定し終了でneutralに戻す_未知の感情はneutral()
    {
        var adapter = new FakeAvatar(supportsExpressions: true);
        await using var avatar = new AvatarSync(adapter);
        await avatar.StartAsync(CancellationToken.None);
        Assert.Equal(AvatarLinkState.Active, avatar.Status.State);

        avatar.OnPlaybackStarted("joy");
        avatar.OnPlaybackEnded();
        avatar.OnPlaybackStarted("unknown-emotion");

        await WaitFor(() => adapter.Calls.Count >= 3);
        Assert.Equal(["connect", "set:joy", "reset"], adapter.Calls.Take(3));
        Assert.Equal(AvatarSync.Neutral, avatar.Normalize("unknown-emotion"));
    }

    [Fact]
    public async Task アダプタが失敗しても呼び出し側は待たずに続き_状態はErrorになる()
    {
        var adapter = new FakeAvatar(supportsExpressions: true) { Hang = true, Throw = true };
        var statuses = new ConcurrentQueue<AvatarStatus>();
        await using var avatar = new AvatarSync(adapter, callTimeout: TimeSpan.FromMilliseconds(100), onStatus: statuses.Enqueue);
        adapter.Hang = false;
        await avatar.StartAsync(CancellationToken.None);
        adapter.Hang = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        avatar.OnPlaybackStarted("joy"); // 音声経路はアダプタを待たない
        avatar.OnPlaybackEnded();
        Assert.True(sw.ElapsedMilliseconds < 50);

        await WaitFor(() => avatar.Status.State == AvatarLinkState.Error);
        Assert.Contains(statuses, s => s.State == AvatarLinkState.Error);
    }

    [Fact]
    public async Task 終了通知が来なくても保持上限でneutralに戻す()
    {
        var adapter = new FakeAvatar(supportsExpressions: true);
        await using var avatar = new AvatarSync(adapter, maxHold: TimeSpan.FromMilliseconds(100));
        await avatar.StartAsync(CancellationToken.None);

        avatar.OnPlaybackStarted("sad");

        await WaitFor(() => adapter.Calls.Contains("reset"));
        Assert.Equal(AvatarSync.Neutral, avatar.DesiredExpression);
    }

    [Fact]
    public async Task 無効化時と表情非対応のアダプタでは表情操作を一切呼ばない()
    {
        var disabledAdapter = new FakeAvatar(supportsExpressions: true);
        await using (var disabled = new AvatarSync(disabledAdapter, enabled: false))
        {
            await disabled.StartAsync(CancellationToken.None);
            disabled.OnPlaybackStarted("joy");
            Assert.Equal(AvatarLinkState.Disabled, disabled.Status.State);
        }
        Assert.Empty(disabledAdapter.Calls);

        var unsupported = new FakeAvatar(supportsExpressions: false);
        await using var avatar = new AvatarSync(unsupported);
        await avatar.StartAsync(CancellationToken.None);
        avatar.OnPlaybackStarted("joy");
        avatar.OnPlaybackEnded();
        await Task.Delay(50);
        Assert.Equal(AvatarLinkState.Unsupported, avatar.Status.State);
        Assert.Equal(["connect"], unsupported.Calls);
    }

    [Fact]
    public async Task PuruPuruアダプタは疎通確認だけ行い表情操作は非対応と報告する()
    {
        var handler = new RecordingHandler();
        await using var adapter = new PuruPuruAvatarAdapter("http://127.0.0.1:8223", new HttpClient(handler));

        AvatarCapabilities caps = await adapter.ConnectAsync(CancellationToken.None);
        await adapter.SetExpressionAsync("joy", CancellationToken.None);

        Assert.False(caps.SupportsExpressions);
        Assert.Equal(["GET /"], handler.Requests); // 存在しない API は呼ばない
    }

    [Fact]
    public async Task PuruPuruに接続できなければErrorで音声は続行する()
    {
        var handler = new RecordingHandler { Fail = true };
        await using var avatar = new AvatarSync(new PuruPuruAvatarAdapter("http://127.0.0.1:8223", new HttpClient(handler)));

        await avatar.StartAsync(CancellationToken.None);
        avatar.OnPlaybackStarted("joy");

        Assert.Equal(AvatarLinkState.Error, avatar.Status.State);
    }

    // ---- 統合セッション ----

    [Fact]
    public async Task コメントと画面の両方に反応し_発話は一度に一つだけ再生される()
    {
        var chat = new FakeChat
        {
            Reply = _ => "[joy]コメントありがとう。また来てね。",
            ImageReply = () => "敵が来たよ。",
        };
        var manual = new ManualCommentSource();
        var screen = new FakeScreen();
        var sink = new FakeSink { PlayDelay = TimeSpan.FromMilliseconds(30) };
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, screen, sink, events);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("viewer0", "こんにちは"));
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        manual.Enqueue(new Comment("viewer1", "初見です"));
        await WaitFor(() => events.OfType<ScreenCommentarySpoken>().Any() && events.OfType<ReplySpoken>().Count() >= 2);
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal(1, sink.MaxConcurrent);
        Assert.True(chat.ImageCalls > 0);
        // 字幕の開始と終了が交互に並ぶ (重なって表示されない)
        var subtitleOrder = events.Where(e => e is SubtitleStarted or SubtitleEnded).ToList();
        for (int i = 0; i < subtitleOrder.Count - 1; i += 2)
        {
            Assert.IsType<SubtitleStarted>(subtitleOrder[i]);
            Assert.IsType<SubtitleEnded>(subtitleOrder[i + 1]);
        }
        // 各ターンに選択理由と結果が付く
        Assert.All(events.OfType<TopicSelected>(), t => Assert.False(string.IsNullOrEmpty(t.Reason)));
        Assert.Contains(events.OfType<TurnCompleted>(), t => t.Kind == TopicKind.Screen && t.Status == "spoken");
        Assert.Equal(SessionState.Stopped, session.State);
    }

    [Fact]
    public async Task 画面取得に失敗してもコメントのみで続行し理由を通知する()
    {
        var chat = new FakeChat { Reply = _ => "はーい。" };
        var manual = new ManualCommentSource();
        var screen = new FakeScreen { Fail = true };
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, screen, new FakeSink(), events);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("a", "やあ"));
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal(0, chat.ImageCalls);
        Assert.Contains(events.OfType<SessionNotice>(), n => n.Level == "warn" && n.Message.Contains("コメントのみで続行"));
        Assert.Contains("画面を取得できません", session.Stats().ScreenStatus);
    }

    [Fact]
    public async Task 画像入力に非対応のプロバイダ契約ならキャプチャも画像生成もしない()
    {
        var chat = new FakeChat { Reply = _ => "はーい。" };
        var manual = new ManualCommentSource();
        var screen = new FakeScreen();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, screen, new FakeSink(), events,
            contract: LlmProviderContracts.For("claude", visionOverride: false));

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("a", "やあ"));
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal(0, screen.Captures);
        Assert.Equal(0, chat.ImageCalls);
        Assert.False(session.ScreenAvailable);
        Assert.Contains(events.OfType<SessionNotice>(), n => n.Message.Contains("画像入力が無効"));
    }

    [Fact]
    public async Task 実行中に画像非対応と分かったら画面実況を止めコメントは続ける()
    {
        var chat = new FakeChat
        {
            Reply = _ => "はーい。",
            ImageReply = () => throw new NotSupportedException("vision not supported"),
        };
        var manual = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, new FakeScreen(), new FakeSink(), events);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        await WaitFor(() => !session.ScreenAvailable);
        manual.Enqueue(new Comment("a", "やあ"));
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal(1, chat.ImageCalls);
        Assert.Equal(1, session.Stats().LlmErrors["Unsupported"]);
    }

    [Fact]
    public async Task 審査に通らない応答は発話せず字幕も出さない()
    {
        var chat = new FakeChat { Reply = _ => "禁止ワードを含む応答。" };
        var manual = new ManualCommentSource();
        var sink = new FakeSink();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, null, sink, events, banned: ["禁止ワード"]);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("a", "やあ"));
        await WaitFor(() => events.OfType<TurnCompleted>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal("rejected", events.OfType<TurnCompleted>().First().Status);
        Assert.Equal(0, sink.Plays);
        Assert.Empty(events.OfType<SubtitleStarted>());
        Assert.Empty(events.OfType<ReplySpoken>());
    }

    [Fact]
    public async Task 合成が途中で失敗したら再生した文だけを履歴に残す()
    {
        var chat = new FakeChat { Reply = _ => "一文目。失敗する二文目。" };
        var manual = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        var synth = new FakeSynth { FailWhen = t => t.Contains("失敗"), BeforeFailure = () => WaitFor(() => events.OfType<SubtitleStarted>().Any()) };
        await using var session = CreateSession(chat, manual, null, new FakeSink(), events, synth: synth);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("a", "最初"));
        await WaitFor(() => events.OfType<TurnCompleted>().Any());
        manual.Enqueue(new Comment("b", "次"));
        await WaitFor(() => chat.Calls.Count >= 2);
        cts.Cancel();
        await run.WaitAsync(Timeout);

        TurnCompleted first = events.OfType<TurnCompleted>().First();
        Assert.Equal("partial", first.Status);
        Assert.Equal("一文目。", first.SpokenText);
        Assert.Contains(chat.Calls[1], m => m.Role == "assistant" && m.Content == "一文目。");
    }

    [Fact]
    public async Task 再生中に停止すると速やかに止まり_再生した部分だけ記録して表情をneutralに戻す()
    {
        var chat = new FakeChat { Reply = _ => "[joy]長い発話の一文目。二文目。" };
        var manual = new ManualCommentSource();
        var sink = new FakeSink { PlayDelay = TimeSpan.FromSeconds(30) };
        var adapter = new FakeAvatar(supportsExpressions: true);
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, manual, null, sink, events, avatar: adapter);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("a", "やあ"));
        await WaitFor(() => events.OfType<SubtitleStarted>().Any());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Stopped, session.State);
        Assert.Equal("cancelled", events.OfType<SubtitleEnded>().Single().Outcome);
        TurnCompleted turn = events.OfType<TurnCompleted>().Single();
        Assert.Equal("partial", turn.Status);
        Assert.Equal("長い発話の一文目。", turn.SpokenText);
        await WaitFor(() => adapter.Calls.LastOrDefault() == "reset");
    }

    [Fact]
    public async Task コメントソースの再接続通知は欠落の可能性として配信ログに流れる()
    {
        var chat = new FakeChat { Reply = _ => "はーい。" };
        var source = new NotifyingSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, null, new FakeSink(), events);

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        await WaitFor(() => session.State == SessionState.Running);
        source.Raise(new CommentSourceNotice("twitch", "warn", "再接続しました", PossibleGap: true));
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Contains(events.OfType<SessionNotice>(), n => n.Message.Contains("コメント欠落の可能性"));
    }

    [Theory]
    [InlineData(false, "safe first。for[joy]bidden。")]
    [InlineData(true, "safe first。for[joy]bidden。")]
    [InlineData(false, "safe first。person[joy]@example.com")]
    [InlineData(true, "safe first。person[joy]@example.com")]
    [InlineData(false, "safe first。090[joy]12345678")]
    [InlineData(true, "safe first。090[joy]12345678")]
    [InlineData(false, "safe first。sk-[joy]syntheticcredential12345")]
    [InlineData(true, "safe first。sk-[joy]syntheticcredential12345")]
    public async Task TransformedSpeechIsModeratedInFullBeforeAnySynthesis(bool screenTurn, string raw)
    {
        var filter = new ModerationFilter(["forbidden"]);
        Assert.True(filter.Check(raw, ModerationPurpose.LiveSpeech).Allowed);
        var chat = new FakeChat { Reply = _ => raw, ImageReply = () => raw };
        var source = new ManualCommentSource();
        var sink = new FakeSink();
        var synth = new FakeSynth();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, screenTurn ? new FakeScreen() : null,
            sink, events, banned: ["forbidden"], synth: synth);
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        try
        {
            if (!screenTurn) source.Enqueue(new Comment("viewer", "hello"));
            await WaitFor(() => events.OfType<TurnCompleted>().Any());
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(Timeout);
        }

        Assert.All(events.OfType<TurnCompleted>(), t => Assert.Equal("rejected", t.Status));
        Assert.Empty(synth.Segments); // Even the safe first sentence must never enter synthesis.
        Assert.Equal(0, sink.Plays);
        Assert.Empty(events.OfType<SubtitleStarted>());
        Assert.Empty(events.OfType<ReplySpoken>());
        Assert.Empty(events.OfType<ScreenCommentarySpoken>());
        Assert.Empty(events.OfType<StreamNoteSaved>());
        Assert.DoesNotContain(events.OfType<SessionNotice>(), n => n.Message.Contains(raw));
    }

    [Fact]
    public async Task PlaybackStartupFailureDoesNotEmitSubtitlesOrEnterLaterHistory()
    {
        var chat = new FakeChat { Reply = _ => "Unheard answer。" };
        var source = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, null, new FakeSink { FailBeforeStart = true }, events);
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        try
        {
            source.Enqueue(new Comment("viewer", "first request"));
            await WaitFor(() => events.OfType<TurnCompleted>().Count() == 1);
            source.Enqueue(new Comment("viewer", "second request"));
            await WaitFor(() => events.OfType<TurnCompleted>().Count() == 2);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(Timeout);
        }

        Assert.All(events.OfType<TurnCompleted>(), t =>
        {
            Assert.Equal("failed", t.Status);
            Assert.Null(t.SpokenText);
        });
        Assert.Empty(events.OfType<SubtitleStarted>());
        Assert.Empty(events.OfType<SubtitleEnded>());
        Assert.Empty(events.OfType<ReplySpoken>());
        Assert.Empty(events.OfType<StreamNoteSaved>());
        var laterMessage = Assert.Single(chat.Calls[1]);
        Assert.Equal("user", laterMessage.Role);
        Assert.Contains("second request", laterMessage.Content);
        Assert.DoesNotContain("first request", laterMessage.Content);
    }

    // ---- 組み立て ----

    [Fact]
    public async Task RelevantRecallIsTemporaryAndDeletedFactsCannotBeRecycled()
    {
        var memory = new SharedMemory(Path.Combine(_dir, "recall.json"));
        var candidate = memory.Store.AddCandidate("nebula hidden milestone", "s", "e", MemoryAudience.Live);
        var approved = memory.Store.Review(candidate.Id, candidate.Revision, candidate.Summary, candidate.Audience, candidate.Certainty, true);
        var chat = new FakeChat { Reply = messages => messages.Last().Content.Contains("hidden milestone") ? "nebula recalled answer." : "fresh reply." };
        var source = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, null, new FakeSink(), events, memory: memory);
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        source.Enqueue(new("viewer", "nebula"));
        await WaitFor(() => events.OfType<TurnCompleted>().Any(t => t.Status == "spoken"));
        Assert.True(events.OfType<TurnCompleted>().First().UsesRecalledMemory);
        memory.Store.Delete(approved.Id, approved.Revision);
        source.Enqueue(new("viewer", "cooking"));
        await WaitFor(() => events.OfType<TurnCompleted>().Count(t => t.Status == "spoken") == 2);
        cts.Cancel(); await run.WaitAsync(Timeout);
        Assert.DoesNotContain("nebula", string.Join(" ", chat.Calls[1].Select(m => m.Content)));
        Assert.All(chat.Calls.Skip(1), call => Assert.DoesNotContain("recalled answer", string.Join(" ", call.Select(m => m.Content))));
        Assert.DoesNotContain(memory.Store.ReviewList(), r => r.Status != MemoryStatus.Deleted && r.Summary.Contains("nebula"));
    }

    [Fact]
    public async Task CommentArrival_WakesSessionImmediately_WithoutWaitingFullTickSec()
    {
        var chat = new FakeChat { Reply = _ => "すぐ返事したよ。" };
        var source = new ManualCommentSource();
        var sink = new FakeSink();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, null, sink, events);
        session.UpdateOptions(o => o with { TickSec = 10.0 });

        using var cts = new CancellationTokenSource();
        var run = session.RunAsync(cts.Token);
        await WaitFor(() => session.State == SessionState.Running);
        await Task.Delay(50);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        source.Enqueue(new Comment("viewer", "おーい"));
        await WaitFor(() => events.OfType<TurnCompleted>().Any(t => t.Status == "spoken"));
        sw.Stop();

        cts.Cancel();
        await run.WaitAsync(Timeout);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected quick wake, took {sw.Elapsed}");
    }

    [Fact]
    public async Task AsyncScreenSourceReturningNull_SkipsStaticFramesWithoutCallingVisionOrFaulting()
    {
        var chat = new FakeChat();
        var source = new ManualCommentSource();
        var screen = new StaticNullAsyncScreen();
        var sink = new FakeSink();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = CreateSession(chat, source, screen, sink, events);

        using var cts = new CancellationTokenSource();
        var run = session.RunAsync(cts.Token);
        await WaitFor(() => screen.Calls >= 3);
        cts.Cancel();
        await run.WaitAsync(Timeout);

        Assert.Equal(0, chat.ImageCalls);
        Assert.True(session.ScreenAvailable);
    }

    private sealed class StaticNullAsyncScreen : IAsyncScreenSource
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string Name => "static-game";
        public byte[] CaptureJpeg() => throw new InvalidOperationException("Sync path should not be used");
        public Task<byte[]?> CaptureChangedJpegAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<byte[]?>(null);
        }
    }

    private UnifiedSession CreateSession(FakeChat chat, ICommentSource source, IScreenSource? screen, FakeSink sink,
                                         ConcurrentQueue<LiveEvent> events, LlmProviderContract? contract = null,
                                         string[]? banned = null, FakeSynth? synth = null, FakeAvatar? avatar = null, SharedMemory? memory = null)
    {
        var options = new UnifiedSessionOptions
        {
            TickSec = 0.02,
            CaptureIntervalSec = 0.02,
            EmotionStyleIds = Styles,
            Topics = new TopicSelectionOptions
            {
                FreetalkEnabled = false,
                ScreenMinIntervalSec = 0.05,
                ScreenAfterCommentTurns = 1,
            },
        };
        var session = new UnifiedSession(options, source, screen,
            new Persona(chat, _package, "live_system.md"),
            screen is null ? null : new Persona(chat, _package, "game_system.md"),
            new ModerationFilter(banned ?? []), memory ?? new SharedMemory(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")),
            synth ?? new FakeSynth(), sink, new AvatarSync(avatar, avatar is not null),
            contract ?? LlmProviderContracts.For("claude"),
            limits: new UnifiedSessionLimits { SummaryTimeout = TimeSpan.FromSeconds(2) });
        session.EventRaised += events.Enqueue;
        return session;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }

    // ---- フェイク ----

    private sealed class FakeChat : IChatClient
    {
        public Func<IReadOnlyList<ChatMessage>, string> Reply { get; init; } = _ => "はい。";
        public Func<string> ImageReply { get; init; } = () => "画面だよ。";
        public List<ChatMessage[]> Calls { get; } = new();
        private int _imageCalls;
        public int ImageCalls => Volatile.Read(ref _imageCalls);

        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages, int maxTokens = 300,
                                          CancellationToken ct = default)
        {
            // 終了時の配信メモ要約は記録しない
            if (messages.Count == 1 && messages[0].Content.StartsWith("以下は今日の配信", StringComparison.Ordinal))
            {
                return Task.FromResult("要約。");
            }
            lock (Calls) { Calls.Add(messages.ToArray()); }
            return Task.FromResult(Reply(messages));
        }

        public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text, int maxTokens = 150,
                                                   CancellationToken ct = default)
        {
            Interlocked.Increment(ref _imageCalls);
            return Task.FromResult(ImageReply());
        }

        public IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
                                                            int maxTokens = 300, CancellationToken ct = default)
            => throw new NotSupportedException();

        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => throw new NotSupportedException();
    }

    private sealed class FakeSynth : ISynthesizer
    {
        public ConcurrentQueue<SpeechSegment> Segments { get; } = new();
        public Func<string, bool> FailWhen { get; init; } = _ => false;
        public Func<Task>? BeforeFailure { get; init; }

        public async Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
        {
            Segments.Enqueue(segment);
            if (FailWhen(segment.Text))
            {
                if (BeforeFailure is not null) await BeforeFailure();
                throw new HttpRequestException("VOICEVOX 合成失敗");
            }
            return [1];
        }
    }

    private sealed class FakeSink : IPlaybackStartAwareSink
    {
        private int _active;
        private int _maxConcurrent;
        private int _plays;
        public TimeSpan PlayDelay { get; init; } = TimeSpan.Zero;
        public bool FailBeforeStart { get; init; }
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);
        public int Plays => Volatile.Read(ref _plays);

        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => PlayAsync(wav, () => { }, ct);

        public async Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
        {
            if (FailBeforeStart)
            {
                throw new InvalidOperationException("デバイス初期化失敗");
            }
            int active = Interlocked.Increment(ref _active);
            try
            {
                int max;
                do { max = _maxConcurrent; }
                while (active > max && Interlocked.CompareExchange(ref _maxConcurrent, active, max) != max);
                Interlocked.Increment(ref _plays);
                onStarted();
                if (PlayDelay > TimeSpan.Zero)
                {
                    await Task.Delay(PlayDelay, ct);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    private sealed class FakeScreen : IScreenSource
    {
        private int _captures;
        public bool Fail { get; init; }
        public int Captures => Volatile.Read(ref _captures);
        public string Name => "fake game";

        public byte[] CaptureJpeg()
        {
            Interlocked.Increment(ref _captures);
            return Fail ? throw new InvalidOperationException("ウィンドウが見つかりません") : new byte[] { 0xFF, 0xD8 };
        }
    }

    private sealed class FakeAvatar(bool supportsExpressions) : IAvatarAdapter
    {
        public ConcurrentQueue<string> CallLog { get; } = new();
        public List<string> Calls => CallLog.ToList();
        public bool Throw { get; set; }
        public bool Hang { get; set; }
        public string Name => "fake";

        public Task<AvatarCapabilities> ConnectAsync(CancellationToken ct)
        {
            CallLog.Enqueue("connect");
            return Task.FromResult(supportsExpressions
                ? new AvatarCapabilities(true, ["joy", "sad"])
                : AvatarCapabilities.None);
        }

        public Task SetExpressionAsync(string expression, CancellationToken ct) => Act($"set:{expression}", ct);
        public Task ResetAsync(CancellationToken ct) => Act("reset", ct);

        private async Task Act(string call, CancellationToken ct)
        {
            if (Hang)
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            if (Throw)
            {
                throw new IOException("avatar disconnected");
            }
            CallLog.Enqueue(call);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NotifyingSource : ICommentSource, ICommentSourceDiagnostics
    {
        public event Action<CommentSourceNotice>? Notice;
        public void Raise(CommentSourceNotice notice) => Notice?.Invoke(notice);
        public void Start(CancellationToken ct) { }
        public IReadOnlyList<Comment> Drain(int max) => [];
        public void Dispose() { }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();
        public bool Fail { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Fail
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"))
                : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
