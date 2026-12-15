using System.Collections.Concurrent;
using System.Diagnostics;
using Medoz.AiTuber.Core;
using Medoz.AiTuber.Core.Evaluation;
using Medoz.Live.Evaluation;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;
using Xunit.Abstractions;

namespace Medoz.Live.Tests;

/// <summary>
/// 第5段階「E2E と性能基準」: fake の LLM / 合成 / 再生 / コメントで、入力 → 生成 → 審査 → 発話 → 停止 → 記録 →
/// 観測値 → 評価記録の下書き → レビュー検査 までを一続きで確認する。実機 (VOICEVOX・音声デバイス・OBS) は使わない。
/// </summary>
public sealed class EvaluationE2ETests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private const string ViewerName = "viewer_TaroYamada";
    private const string ViewerText = "わたしの秘密の本文ABC";
    private const string FakeApiKey = "sk-ant-api03-FAKEFAKEFAKEFAKE1234";

    private readonly string _dir;
    private readonly PersonaPackage _package;
    private readonly ITestOutputHelper _output;

    public EvaluationE2ETests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "aituber-e2e-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task 統合セッション_入力から停止までを記録し_観測値と評価記録を作り_視聴者情報と秘密を残さない()
    {
        int call = 0;
        var chat = new FakeChat
        {
            Reply = messages =>
            {
                int n = Interlocked.Increment(ref call);
                return n switch
                {
                    1 => "[joy]こんにちは、来てくれてありがとう!",
                    2 => "禁止ワードを含む応答。",
                    3 => "[joy]こんにちは、来てくれてありがとうね!",
                    4 => $"キーは {FakeApiKey} だよ。",
                    _ => "またね。",
                };
            },
        };
        var manual = new ManualCommentSource();
        var sink = new FakeSink { PlayDelay = TimeSpan.FromMilliseconds(20) };
        var memory = new SharedMemory(Path.Combine(_dir, "memory.json"));
        var options = new UnifiedSessionOptions
        {
            TickSec = 0.02,
            Topics = new TopicSelectionOptions { FreetalkEnabled = false },
        };
        await using var session = new UnifiedSession(options, manual, null,
            new Persona(chat, _package, "live_system.md"), null, new ModerationFilter(["禁止ワード"]), memory,
            new FakeSynth(), sink, new AvatarSync(null, enabled: false), LlmProviderContracts.For("claude"),
            limits: new UnifiedSessionLimits { SummaryTimeout = TimeSpan.FromSeconds(2) });

        var header = SessionObservation.CreateHeader("unified", "test", _package, new AppConfig(), "fake-model", "unified",
            "manual", new Dictionary<string, string> { ["tickSec"] = "0.02" }, "live_system.md");
        string recordPath = SessionObservation.DefaultRecordPath(Path.Combine(_dir, "data"), header);
        using var observation = new SessionObservation(header, recordPath, new LogRedactor([FakeApiKey]));
        var events = new ConcurrentQueue<LiveEvent>();
        session.EventRaised += observation.Observe;
        session.EventRaised += events.Enqueue;

        using var cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        Task run = session.RunAsync(cts.Token);
        for (int i = 0; i < 4; i++)
        {
            manual.Enqueue(new Comment($"{ViewerName}{i}", $"{ViewerText}{i}") { Source = "manual", Id = $"c{i}" });
            int expected = i + 1;
            await WaitFor(() => events.OfType<TurnCompleted>().Count() >= expected);
        }
        cts.Cancel();
        await run.WaitAsync(Timeout);
        _output.WriteLine($"fake E2E 所要 {sw.ElapsedMilliseconds} ms");

        // 実行中の観測 (Studio の運用表示と同じ計算)
        SessionMetrics live = observation.Metrics();
        Assert.Equal(4, live.Turns);
        Assert.Equal(2, live.ModerationRejects);
        Assert.Equal(1, live.Repetitions.Count); // 1 回目と 3 回目がほぼ同じ挨拶
        Assert.NotNull(live.FirstSpeechSec);
        Assert.Equal(2, live.ResponseLatency.Count);
        Assert.Equal(4, live.CommentsPicked);
        Assert.Equal(1, sink.MaxConcurrent);

        // 記録ファイル: 視聴者の名前・本文・秘密を含まない (発話本文は伏せ字済み)
        string raw = File.ReadAllText(recordPath);
        Assert.DoesNotContain(ViewerName, raw);
        Assert.DoesNotContain(ViewerText, raw);
        Assert.DoesNotContain(FakeApiKey, raw);
        Assert.DoesNotContain("禁止ワードを含む応答", raw); // 不許可の本文は記録しない
        Assert.DoesNotContain(_dir, raw); // ペルソナのパスを含まない
        Assert.DoesNotContain(events.OfType<SubtitleStarted>(), e => e.Text.Contains(FakeApiKey));
        Assert.DoesNotContain(events.OfType<ReplySkipped>(), e => e.Reason.Contains(FakeApiKey));

        SessionRecord record = SessionRecordFile.Read(recordPath);
        Assert.Equal(0, record.SkippedLines);
        Assert.Equal("Stopped", record.Events.Last(e => e.Type == "state").State);
        SessionMetrics fromFile = SessionMetricsCalculator.Compute(record);
        Assert.Equal(live.Turns, fromFile.Turns);
        Assert.Equal(live.ModerationRejects, fromFile.ModerationRejects);

        // 評価記録の下書き → レビュー前は検査に通らない
        var draft = EvaluationWorkflow.WriteDraft(recordPath);
        string markdown = File.ReadAllText(draft.EvaluationPath);
        Assert.Contains("fake-model", markdown);
        Assert.Contains("繰り返し候補 (類似度", markdown);
        Assert.DoesNotContain(ViewerName, markdown);
        Assert.False(EvaluationReport.Check(markdown).Complete);
        Assert.DoesNotContain(ViewerName, File.ReadAllText(draft.MetricsPath));
    }

    [Fact]
    public async Task 従来配信_古いコメントは期限で破棄して通知し_新しいコメントに応答し_観測値に破棄件数が残る()
    {
        var chat = new FakeChat { Reply = _ => "はーい、ありがとう。" };
        var manual = new ManualCommentSource();
        var sink = new FakeSink();
        var options = new LiveSessionOptions { CommentBatchSec = 0.02, FreetalkEnabled = false, CommentMaxAgeSec = 90, Paused = true };
        await using var session = new LiveSession(options, manual, new Persona(chat, _package, "live_system.md"),
            new ModerationFilter([]), new SharedMemory(Path.Combine(_dir, "memory.json")), new FakeSynth(), sink,
            useStreaming: false, limits: new LiveSessionLimits { SummaryTimeout = TimeSpan.FromSeconds(2) });
        var header = SessionObservation.CreateHeader("live", "test", _package, new AppConfig(), "fake-model", session.SpeechMode,
            "manual", new Dictionary<string, string>(), "live_system.md");
        using var observation = new SessionObservation(header);
        var events = new ConcurrentQueue<LiveEvent>();
        session.EventRaised += observation.Observe;
        session.EventRaised += events.Enqueue;

        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        // 一時停止中に溜まった古いコメント (投稿 2 分前) と新しいコメント
        manual.Enqueue(new Comment("old", "前のコメント") { SentAt = DateTimeOffset.Now.AddSeconds(-120) });
        manual.Enqueue(new Comment("new", "今のコメント") { SentAt = DateTimeOffset.Now });
        manual.Enqueue(new Comment("console", "時刻なし")); // 投稿時刻が無いものは期限なし
        session.UpdateOptions(o => o.Paused = false);
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);

        CommentsPicked picked = events.OfType<CommentsPicked>().First();
        Assert.Equal(new[] { "今のコメント", "時刻なし" }.OrderBy(x => x, StringComparer.Ordinal), picked.Comments.Select(c => c.Message).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(1, session.ExpiredComments);
        Assert.Contains(events.OfType<SessionNotice>(), n => n.Message.Contains("90 秒を過ぎたコメントを 1 件破棄"));
        Assert.Equal(1, events.OfType<CommentsDiscarded>().Single().Count);

        SessionMetrics m = observation.Metrics();
        Assert.Equal("turnEnd", m.LatencyBasis);
        Assert.Equal(1, m.CommentsDiscarded["expired"]);
        Assert.Equal(1, m.Turns);
        Assert.Equal(2, m.CommentsPicked);
        Assert.Null(observation.RecordPath); // 既定は記録しない (メモリ上の観測のみ)
    }

    [Fact]
    public async Task 期限0なら従来どおり古いコメントにも応答する()
    {
        var chat = new FakeChat { Reply = _ => "はーい。" };
        var manual = new ManualCommentSource();
        var options = new LiveSessionOptions { CommentBatchSec = 0.02, FreetalkEnabled = false, CommentMaxAgeSec = 0 };
        await using var session = new LiveSession(options, manual, new Persona(chat, _package, "live_system.md"),
            new ModerationFilter([]), new SharedMemory(Path.Combine(_dir, "memory.json")), new FakeSynth(), new FakeSink(),
            useStreaming: false, limits: new LiveSessionLimits { SummaryTimeout = TimeSpan.FromSeconds(2) });
        var events = new ConcurrentQueue<LiveEvent>();
        session.EventRaised += events.Enqueue;
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        manual.Enqueue(new Comment("old", "前のコメント") { SentAt = DateTimeOffset.Now.AddHours(-1) });
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Timeout);
        Assert.Equal(0, session.ExpiredComments);
    }

    [Fact]
    public void 観測の変換_不許可本文と視聴者情報を落とし_理由を分類する()
    {
        var redactor = new LogRedactor();
        var skip = SessionObservation.Map(new ReplySkipped(DateTimeOffset.Now, "フィルタに掛かった応答 (禁止ワード: x): 090-1111-2222 に電話して"), redactor)!;
        Assert.Equal("moderation", skip.Category);
        Assert.DoesNotContain("090", skip.Detail);
        Assert.Contains("本文は記録しない", skip.Detail);

        var lowLatency = SessionObservation.Map(new ReplySkipped(DateTimeOffset.Now, "フィルタに掛かった応答: ひどい文"), redactor)!;
        Assert.DoesNotContain("ひどい文", lowLatency.Detail);

        var comments = SessionObservation.Map(new CommentsPicked(DateTimeOffset.Now,
            [new Comment(ViewerName, ViewerText) { Source = "twitch", Id = "twitch:1", ViewerId = "u-123", SentAt = DateTimeOffset.Now.AddSeconds(-5) }]), redactor)!;
        string json = System.Text.Json.JsonSerializer.Serialize(comments, SessionRecordFile.JsonOptions);
        Assert.DoesNotContain(ViewerName, json);
        Assert.DoesNotContain(ViewerText, json);
        Assert.DoesNotContain("u-123", json);
        Assert.DoesNotContain("twitch:1", json);
        Assert.Equal(["twitch"], comments.Sources);
        Assert.InRange(comments.AgeSec!.Value, 4, 10);

        Assert.Equal("timeout", SessionObservation.ClassifySkip("応答の生成・発話が期限 (90秒) を超えたため中止しました"));
        Assert.Equal("failure", SessionObservation.ClassifySkip("応答の生成・発話に失敗しました: boom"));
        Assert.Equal("summary", SessionObservation.ClassifySkip("配信メモ生成失敗: boom"));
    }

    [Fact]
    public async Task 記録ファイルを作れなくても配信は続き理由を残す()
    {
        string blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "file"); // ディレクトリを作れない場所
        var header = new SessionRecordHeader { PersonaSlug = "test" };
        using var observation = new SessionObservation(header, Path.Combine(blocker, "x", "r.jsonl"));
        Assert.NotNull(observation.RecordError);
        observation.Observe(new SessionStateChanged(DateTimeOffset.Now, SessionState.Running)); // 例外にならない
        Assert.Single(observation.Events());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task 性能基準_fake経路での初回発話までの時間と処理件数を測る()
    {
        // 実機の基準ではない。fake (LLM・合成・再生が即時) でのエンジン内部のオーバーヘッドの上限確認。
        var chat = new FakeChat { Reply = _ => "はーい。" };
        var manual = new ManualCommentSource();
        var options = new UnifiedSessionOptions { TickSec = 0.02, Topics = new TopicSelectionOptions { FreetalkEnabled = false } };
        await using var session = new UnifiedSession(options, manual, null, new Persona(chat, _package, "live_system.md"), null,
            new ModerationFilter([]), new SharedMemory(Path.Combine(_dir, "memory.json")), new FakeSynth(), new FakeSink(),
            new AvatarSync(null, enabled: false), LlmProviderContracts.For("claude"),
            limits: new UnifiedSessionLimits { SummaryTimeout = TimeSpan.FromSeconds(2) });
        using var observation = new SessionObservation(new SessionRecordHeader { Mode = "unified" });
        session.EventRaised += observation.Observe;
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        for (int i = 0; i < 20; i++)
        {
            manual.Enqueue(new Comment($"v{i}", $"コメント{i}") { Id = $"c{i}" });
        }
        await WaitFor(() => observation.Metrics().CommentsPicked >= 20);
        cts.Cancel();
        await run.WaitAsync(Timeout);

        SessionMetrics m = observation.Metrics();
        _output.WriteLine($"fake: 初回発話 {m.FirstSpeechSec}s / 遅延 p50 {m.ResponseLatency.P50}s p95 {m.ResponseLatency.P95}s / ターン {m.Turns}");
        Assert.NotNull(m.FirstSpeechSec);
        Assert.True(m.FirstSpeechSec < 2, $"fake 経路の初回発話が遅すぎます: {m.FirstSpeechSec}s");
        Assert.True(m.ResponseLatency.P95 < 1, $"fake 経路の遅延が大きすぎます: {m.ResponseLatency.P95}s");
        Assert.Equal(0, m.CommentsDiscarded.Values.Sum());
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

        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages, int maxTokens = 300,
                                          CancellationToken ct = default)
            => messages.Count == 1 && messages[0].Content.StartsWith("以下は今日の配信", StringComparison.Ordinal)
                ? Task.FromResult("要約。")
                : Task.FromResult(Reply(messages));

        public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text, int maxTokens = 150,
                                                   CancellationToken ct = default)
            => Task.FromResult("画面だよ。");

        public IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
                                                            int maxTokens = 300, CancellationToken ct = default)
            => throw new NotSupportedException();

        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => throw new NotSupportedException();
    }

    private sealed class FakeSynth : ISynthesizer
    {
        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
            => Task.FromResult(new byte[] { 1 });
    }

    private sealed class FakeSink : IPlaybackStartAwareSink
    {
        private int _active;
        private int _maxConcurrent;
        public TimeSpan PlayDelay { get; init; } = TimeSpan.Zero;
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => PlayAsync(wav, () => { }, ct);

        public async Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
        {
            int active = Interlocked.Increment(ref _active);
            try
            {
                int max;
                do { max = _maxConcurrent; }
                while (active > max && Interlocked.CompareExchange(ref _maxConcurrent, active, max) != max);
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
    [Fact]
    public void MetadataOnlyRecordingDoesNotRetainReappearingNames()
    {
        using var observation = new SessionObservation(new SessionRecordHeader(), omitText: true);
        observation.Observe(new ReplySpoken(DateTimeOffset.Now, "viewer display name"));
        observation.Observe(new SessionNotice(DateTimeOffset.Now, "info", "viewer display name"));
        Assert.Equal(2, observation.Events().Count);
        Assert.All(observation.Events(), e => { Assert.Null(e.Text); Assert.Null(e.Detail); });
    }
}
