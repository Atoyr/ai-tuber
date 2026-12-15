using System.Collections.Concurrent;
using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.MultiLLMClient;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Commentary;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Studio.Unified;
using Medoz.Voicevox;
using Xunit;

namespace Medoz.Studio.Tests;

/// <summary>Studio の統合セッションホスト (排他・開始失敗・停止・再開始・注入) のテスト。実機は使わない。</summary>
public sealed class UnifiedSessionHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "unified-host-" + Guid.NewGuid().ToString("N"));
    private readonly StudioSettingsStore _settings;
    private readonly SessionCoordinator _coordinator = new();
    private readonly AppConfig _config;

    public UnifiedSessionHostTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"),
            """{"schemaVersion":1,"name":"sample","slug":"sample","voice":{"speakerId":8,"emotionStyles":{"joy":1}}}""");
        File.WriteAllText(Path.Combine(_dir, "soul.md"), "canonical personality");
        File.WriteAllText(Path.Combine(_dir, "live_system.md"), "live mode");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "game mode");
        _config = new AppConfig
        {
            PersonaDir = _dir,
            DataDir = Path.Combine(_dir, "data"),
            AnthropicApiKey = "fake-not-used",
            CaptureIntervalSec = 1,
        };
        _settings = new StudioSettingsStore(Path.Combine(_dir, "studio.json"));
        _settings.Update(s => { s.FreetalkEnabled = false; s.CommentBatchSec = 0.05; s.CaptureIntervalSec = 1; });
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SessionDependencies Dependencies(Chat? chat = null, Func<IWindowCapture>? capture = null, Sink? sink = null,
        Func<ISynthesizer>? synthesizer = null, IAvatarAdapter? avatar = null, TimeSpan? timeout = null)
        => new()
        {
            StopResponseTimeout = timeout,
            LoadConfig = () => _config,
            CreateChatClient = (_, _) => chat ?? new Chat(),
            CreateFarmClient = () => chat ?? new Chat(),
            CreateFarmSynthesizer = _ => new Synth(),
            CreateSynthesizer = _ => synthesizer?.Invoke() ?? new Synth(),
            CreateAudioSink = _ => sink ?? new Sink(),
            CreateCommentSource = (_, _, _) => new EmptySource(),
            CreateCapture = (_, _) => capture?.Invoke() ?? new Capture(),
            CreateAvatarAdapter = _ => avatar,
        };

    [Fact]
    public async Task 配信セッション実行中は409で_停止後に開始でき_停止で発話資源を解放する()
    {
        var events = new ConcurrentQueue<LiveEvent>();
        await using var live = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        await using var unified = new UnifiedSessionHost(_settings, events.Enqueue, _coordinator, Dependencies());

        live.Start("manual", null);
        var conflict = Assert.Throws<LiveSessionHostException>(() => unified.Start("manual", null, null, null, false));
        Assert.Equal(409, conflict.StatusCode);
        await live.StopAsync();

        unified.Start("manual", null, null, null, avatarEnabled: false);
        Assert.Equal(409, Assert.Throws<LiveSessionHostException>(() => live.Start("manual", null)).StatusCode);
        await WaitFor(() => unified.Status().State == "Running");
        unified.InjectComment("viewer", "こんにちは");
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        Assert.Equal(AvatarLinkState.Disabled, unified.Status().Avatar!.State);

        await unified.StopAsync();
        Assert.Null(_coordinator.CurrentOwner);
        Assert.Equal("Stopped", unified.Status().State);
        live.Start("manual", null); // 解放されたので他のセッションが使える
        await live.StopAsync();
    }

    [Fact]
    public async Task FarmDiscardsStaleGameTurnsAndUsesOnlyCurrentConversation()
    {
        var client = new FarmChat();
        var events = new ConcurrentQueue<LiveEvent>();
        var sink = new Sink();
        int revision = 1;
        await using var host = new UnifiedSessionHost(_settings, events.Enqueue, _coordinator, Dependencies(client, sink:sink));
        GameSnapshot Current() => new(revision, $"収穫数{revision}個");
        host.Start("manual", null, null, null, false, Current);
        await WaitFor(() => client.Requests.Count == 1);
        revision = 2;
        host.InjectComment("test", "http://example.invalid", farmOnly:true);
        host.InjectComment("みかん", "プリンは好き？", farmOnly:true);
        client.Release.TrySetResult();
        await WaitFor(() => events.OfType<ReplySpoken>().Count() == 2);
        Assert.True(host.Status().Farm);
        await host.StopAsync(farmOnly:true);

        Assert.Equal(0, client.ImageCalls);
        var requests = client.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Contains("収穫数1個", requests[0].Single().Content);
        Assert.Contains("プリンは好き？", requests[1].Single().Content);
        Assert.Contains("収穫数2個", requests[1].Single().Content);
        Assert.Contains("プリンは好き？", requests[2].First().Content);
        Assert.Contains(events.OfType<TurnCompleted>(), t => t.Status == "stale");
        Assert.Single(events.OfType<CommentsPicked>());
        Assert.Equal(1, sink.MaxConcurrent);
        Assert.False(host.Status().Farm);
        Assert.Null(_coordinator.CurrentOwner);
    }

    private sealed class FarmChat : Chat
    {
        public ConcurrentQueue<ChatMessage[]> Requests { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, CancellationToken ct = default)
        {
            Requests.Enqueue(messages.ToArray());
            await Release.Task.WaitAsync(ct);
            return "[joy]楽しみだね。";
        }
    }

    [Fact]
    public async Task FarmControlsCannotAffectRegularSession()
    {
        await using var host = new UnifiedSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null, "window", null, false,
            () => new GameSnapshot(1, "test")));
        host.Start("manual", null, null, null, false);
        await WaitFor(() => host.Status().State == "Running");
        Assert.Throws<LiveSessionHostException>(() => host.InjectComment("a", "b", farmOnly:true));
        await Assert.ThrowsAsync<LiveSessionHostException>(() => host.StopAsync(farmOnly:true));
        Assert.Equal("Running", host.Status().State);
        await host.StopAsync();
    }

    [Fact]
    public async Task 画面ありで開始すると画面実況とコメント返答の両方を単一の出力で話す()
    {
        var chat = new Chat();
        var sink = new Sink { Delay = TimeSpan.FromMilliseconds(20) };
        var events = new ConcurrentQueue<LiveEvent>();
        await using var unified = new UnifiedSessionHost(_settings, events.Enqueue, _coordinator, Dependencies(chat, sink: sink));

        UnifiedStatus started = unified.Start("manual", null, "fake window", null, avatarEnabled: true);
        Assert.Equal("fake window", started.Window);
        await WaitFor(() => events.OfType<ScreenCommentarySpoken>().Any());
        unified.InjectComment("viewer", "初見です");
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        await unified.StopAsync();

        Assert.Equal(1, sink.MaxConcurrent);
        Assert.True(chat.ImageCalls > 0);
        Assert.Contains(events.OfType<SubtitleStarted>(), s => s.Text.Length > 0);
    }

    [Fact]
    public async Task 開始途中で失敗したらリースと作成済みの資源を解放し_後で開始できる()
    {
        var sink = new Sink();
        bool fail = true;
        await using var unified = new UnifiedSessionHost(_settings, _ => { }, _coordinator,
            Dependencies(sink: sink, capture: () => fail ? throw new InvalidOperationException("ウィンドウが見つかりません") : new Capture()));

        var ex = Assert.Throws<LiveSessionHostException>(() => unified.Start("manual", null, "missing", null, false));
        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("ウィンドウが見つかりません", ex.Message);
        Assert.Null(_coordinator.CurrentOwner);
        Assert.Throws<LiveSessionHostException>(() => unified.InjectComment("a", "b"));

        fail = false;
        unified.Start("manual", null, "fake window", null, false);
        await unified.StopAsync();
        Assert.Equal(1, sink.DisposeCount);
    }

    [Fact]
    public async Task 二重停止は同じ終了処理を待ち_停止後は409()
    {
        await using var unified = new UnifiedSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        unified.Start("manual", null, null, null, false);

        Task<UnifiedStatus> a = unified.StopAsync();
        Task<UnifiedStatus> b = unified.StopAsync();
        await Task.WhenAll(a, b);

        Assert.Same(a, b);
        Assert.Equal(409, (await Assert.ThrowsAsync<LiveSessionHostException>(() => unified.StopAsync())).StatusCode);
    }

    [Fact]
    public async Task 運用表示_停止後も直近の観測値を返し_視聴者情報と記録ファイルを持たない()
    {
        var events = new ConcurrentQueue<LiveEvent>();
        await using var unified = new UnifiedSessionHost(_settings, events.Enqueue, _coordinator, Dependencies());
        Assert.Null(unified.Observation);

        unified.Start("manual", null, null, null, avatarEnabled: false);
        await WaitFor(() => unified.Status().State == "Running");
        unified.InjectComment("viewer_secret_name", "視聴者の本文XYZ");
        await WaitFor(() => events.OfType<ReplySpoken>().Any());
        await unified.StopAsync();

        var observation = Assert.IsType<Medoz.Live.Evaluation.SessionObservation>(unified.Observation);
        Assert.Equal("unified", observation.Header.Mode);
        Assert.Equal("studio", observation.Header.Host);
        Assert.Equal("sample", observation.Header.PersonaSlug);
        Assert.Null(observation.RecordPath); // SESSION_RECORD 未設定では保存しない
        Assert.False(Directory.Exists(Path.Combine(_dir, "data", "sample", "sessions")));
        var metrics = observation.Metrics();
        Assert.Equal(1, metrics.Turns);
        Assert.NotNull(metrics.FirstSpeechSec);

        string summary = System.Text.Json.JsonSerializer.Serialize(Medoz.Studio.Observability.StudioObservation.Summary(observation));
        Assert.DoesNotContain("viewer_secret_name", summary);
        Assert.DoesNotContain("XYZ", summary);
        Assert.DoesNotContain("fake-not-used", summary);
        Assert.DoesNotContain(_dir.Replace("\\", "\\\\"), summary);
        Assert.Contains("\"recording\":false", summary);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) { await Task.Delay(10, cts.Token); }
    }

    [Fact]
    public async Task HungNativeCaptureDefersDisposalAndBlocksFurtherScreenSessionsAcrossCommentOnlyRestarts()
    {
        using var release = new ManualResetEventSlim();
        var capture = new BlockingCapture(release);
        await using var host = new UnifiedSessionHost(_settings, _ => { }, _coordinator, Dependencies(capture: () => capture));
        host.Start("manual", null, "fake", null, false);
        try
        {
            await WaitFor(() => capture.Calls == 1);
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, capture.Disposals);
            Assert.Equal(409, Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null, "fake", null, false)).StatusCode);
            host.Start("manual", null, null, null, false);
            await host.StopAsync();
            Assert.Equal(409, Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null, "fake", null, false)).StatusCode);
        }
        finally { release.Set(); await WaitFor(() => capture.Disposals == 1); }
        Assert.Null(_coordinator.CurrentOwner);
        host.Start("manual", null, null, null, false);
        await host.StopAsync();
    }

    [Fact]
    public async Task AvatarIsDisposedWhenLaterDependencyConstructionFails()
    {
        var adapter = new TrackingAvatar();
        await using var host = new UnifiedSessionHost(_settings, _ => { }, _coordinator,
            Dependencies(synthesizer: () => throw new IOException("synth creation failed"), avatar: adapter));
        Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null, null, null, true));
        Assert.Equal(1, adapter.Disposals);
        Assert.Null(_coordinator.CurrentOwner);
    }

    private sealed class TrackingAvatar : IAvatarAdapter
    {
        public int Disposals;
        public string Name => "tracking";
        public Task<AvatarCapabilities> ConnectAsync(CancellationToken ct) => Task.FromResult(AvatarCapabilities.None);
        public Task SetExpressionAsync(string expression, CancellationToken ct) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposals); return ValueTask.CompletedTask; }
    }

    private sealed class BlockingCapture(ManualResetEventSlim release) : IWindowCapture, IDisposable
    {
        public int Calls, Disposals;
        public string TargetTitle => "fake";
        public byte[] CaptureJpeg() { Interlocked.Increment(ref Calls); release.Wait(); return [1]; }
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    private sealed class EmptySource : ICommentSource
    {
        public void Start(CancellationToken ct) { }
        public IReadOnlyList<Comment> Drain(int max) => [];
        public void Dispose() { }
    }

    [Fact]
    public async Task TimeoutRetainsPlaybackAndLeaseUntilWorkerExits()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Block = release.Task };
        await using var unified = new UnifiedSessionHost(_settings, _ => { }, _coordinator,
            Dependencies(sink: sink, timeout: TimeSpan.FromMilliseconds(50)));
        await using var live = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        unified.Start("manual", null, null, null, false);
        try
        {
            unified.InjectComment("viewer", "こんにちは");
            await WaitFor(() => sink.MaxConcurrent > 0);
            Assert.Equal("Stopping", (await unified.StopAsync()).State);
            Assert.Equal(0, sink.DisposeCount);
            Assert.Equal(409, Assert.Throws<LiveSessionHostException>(() => live.Start("manual", null)).StatusCode);
        }
        finally { release.TrySetResult(); }
        await WaitFor(() => unified.Status().State != "Stopping");
        Assert.Equal(1, sink.DisposeCount);
        live.Start("manual", null);
        await live.StopAsync();
    }

    [Fact]
    public async Task LiveTimeoutRetainsAudioSinkUntilPlaybackExits()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink { Block = release.Task };
        await using var live = new LiveSessionHost(_settings, _ => { }, _coordinator,
            Dependencies(sink: sink, timeout: TimeSpan.FromMilliseconds(50)));
        live.Start("manual", null);
        try
        {
            live.InjectComment("viewer", "こんにちは");
            await WaitFor(() => sink.MaxConcurrent > 0);
            Assert.Equal("Stopping", (await live.StopAsync()).State);
            Assert.Equal("Stopping", live.Status().State);
            Assert.Throws<LiveSessionHostException>(() => live.InjectComment("viewer", "too late"));
            Assert.Equal(0, sink.DisposeCount);
            Assert.Throws<LiveSessionHostException>(() => _coordinator.Acquire("commentary"));
        }
        finally { release.TrySetResult(); }
        await WaitFor(() => _coordinator.CurrentOwner is null);
        Assert.Equal(1, sink.DisposeCount);
    }

    [Fact]
    public async Task CommentaryTimeoutRetainsCaptureUntilCaptureExits()
    {
        using var release = new ManualResetEventSlim();
        var capture = new BlockingCapture(release);
        var states = new ConcurrentQueue<(string State, string? Owner)>();
        await using var game = new CommentarySessionHost(_settings, evt =>
        {
            if (evt is CommentaryStateChanged change) states.Enqueue((change.State, _coordinator.CurrentOwner));
        }, _coordinator, new SessionDependencies
        {
            StopResponseTimeout = TimeSpan.FromMilliseconds(50),
            LoadConfig = () => _config,
            CreateCapture = (_, _) => capture,
            CreateChatClient = (_, _) => new Chat(),
            CreateSpeaker = (_, _, _) => new SilentSpeaker(),
        });
        game.Start("fake");
        try
        {
            await WaitFor(() => Volatile.Read(ref capture.Calls) > 0);
            Assert.Equal("Stopping", (await game.StopAsync()).State);
            Assert.Equal(0, capture.Disposals);
            Assert.Throws<LiveSessionHostException>(() => _coordinator.Acquire("live"));
        }
        finally { release.Set(); }
        await WaitFor(() => _coordinator.CurrentOwner is null);
        await WaitFor(() => states.Any(s => s.State == "Stopped"));
        Assert.Null(states.Last().Owner);
        Assert.Equal(1, capture.Disposals);
    }

    private sealed class SilentSpeaker : ISpeaker
    {
        public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Sink : IAudioSink, IDisposable
    {
        private int _active;
        private int _max;
        public int DisposeCount;
        public Task? Block { get; init; }
        public TimeSpan Delay { get; init; }
        public int MaxConcurrent => Volatile.Read(ref _max);

        public async Task PlayAsync(byte[] wav, CancellationToken ct = default)
        {
            int active = Interlocked.Increment(ref _active);
            if (active > Volatile.Read(ref _max)) { Volatile.Write(ref _max, active); }
            try { if (Block is not null) await Block; if (Delay > TimeSpan.Zero) { await Task.Delay(Delay, ct); } }
            finally { Interlocked.Decrement(ref _active); }
        }

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private sealed class Synth : ISynthesizer
    {
        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default) => Task.FromResult<byte[]>([1]);
    }

    [Fact]
    public async Task トークン使用量_報告するクライアントは累計し_報告しないクライアントは不明と示す()
    {
        var reporting = new ReportingChat();
        await using var unified = new UnifiedSessionHost(_settings, _ => { }, _coordinator, Dependencies(reporting));
        Assert.Null(unified.LlmUsage);

        unified.Start("manual", null, null, null, false);
        await WaitFor(() => unified.Status().State == "Running");
        unified.InjectComment("viewer", "こんにちは");
        await WaitFor(() => unified.LlmUsage is { Responses: > 0 });
        await unified.StopAsync();

        LlmUsageTotals usage = unified.LlmUsage!; // 停止後も直近セッションの値を返す
        Assert.True(usage.Supported);
        Assert.Equal(usage.Responses * 10, usage.InputTokens);
        Assert.Equal(usage.Responses * 3, usage.OutputTokens);

        unified.Start("manual", null, null, null, false); // 新しいセッションは 0 から
        Assert.Equal(0, unified.LlmUsage!.Responses);
        await unified.StopAsync();

        await using var plain = new UnifiedSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        plain.Start("manual", null, null, null, false);
        Assert.False(plain.LlmUsage!.Supported);
        await plain.StopAsync();
    }

    private sealed class ReportingChat : Chat, ILlmUsageReporter
    {
        public event Action<LlmUsage>? UsageReported;

        public override Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, CancellationToken ct = default)
        {
            UsageReported?.Invoke(new LlmUsage("fake", "fake", LlmOperation.Chat, 10, 3));
            return base.GenerateAsync(system, messages, maxTokens, ct);
        }
    }

    private sealed class Capture : IWindowCapture
    {
        public string TargetTitle => "fake window";
        public byte[] CaptureJpeg() => [0xFF, 0xD8];
    }

    private class Chat : IChatClient
    {
        private int _imageCalls;
        public int ImageCalls => Volatile.Read(ref _imageCalls);

        public virtual Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, CancellationToken ct = default) => Task.FromResult("[joy]こんにちは。");

        public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
            int maxTokens = 150, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _imageCalls);
            return Task.FromResult("画面が動いたね。");
        }

        public async IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return await GenerateAsync(system, messages, maxTokens, ct);
        }
        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => throw new NotSupportedException();
    }
}
