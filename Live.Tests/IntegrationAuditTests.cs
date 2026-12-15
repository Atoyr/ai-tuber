using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Medoz.AiTuber.Core;
using Medoz.Live.Evaluation;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

namespace Medoz.Live.Tests;

public sealed class IntegrationAuditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-audit-" + Guid.NewGuid().ToString("N"));
    private readonly PersonaPackage _package;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    public IntegrationAuditTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"), """{"schemaVersion":1,"name":"test","slug":"test","voice":{"speakerId":3,"emotionStyles":{}}}""");
        File.WriteAllText(Path.Combine(_dir, "soul.md"), "test soul");
        File.WriteAllText(Path.Combine(_dir, "live_system.md"), "live mode");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "screen mode");
        _package = PersonaPackage.Load(_dir);
    }
    public void Dispose() => Directory.Delete(_dir, true);
    private SharedMemory Memory() => new(Path.Combine(_dir, "memory.json"));
    private UnifiedSession Session(Chat chat, ICommentSource source, ConcurrentQueue<LiveEvent> events, IScreenSource? screen = null,
        UnifiedSessionLimits? limits = null)
    {
        var session = new UnifiedSession(new UnifiedSessionOptions
        {
            TickSec = 0.01, CaptureIntervalSec = 0.01, Topics = new TopicSelectionOptions { FreetalkEnabled = false },
        }, source, screen, new Persona(chat, _package, "live_system.md"),
            screen is null ? null : new Persona(chat, _package, "game_system.md"), new ModerationFilter([]), Memory(),
            new Synth(), new Sink(), new AvatarSync(null, false), LlmProviderContracts.For("claude"), limits: limits);
        session.EventRaised += events.Enqueue;
        return session;
    }
    private static async Task Until(Func<bool> predicate)
    {
        using var cts = new CancellationTokenSource(Deadline);
        while (!predicate()) await Task.Delay(5, cts.Token);
    }

    [Fact]
    public async Task NonCooperativeGenerationTimesOutAndLateResultCannotSpeak()
    {
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var chat = new Chat { Reply = _ => Interlocked.Increment(ref calls) == 1 ? late.Task : Task.FromResult("safe reply。") };
        var source = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = Session(chat, source, events, limits: new UnifiedSessionLimits { GenerationTimeout = TimeSpan.FromMilliseconds(80) });
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        source.Enqueue(new Comment("viewer", "first"));
        await Until(() => events.OfType<TurnCompleted>().Any(t => t.Status == "timeout"));
        source.Enqueue(new Comment("viewer", "second"));
        await Until(() => events.OfType<ReplySpoken>().Any());
        late.SetResult("sk-ant-synthetic-secret12345");
        cts.Cancel();
        await run.WaitAsync(Deadline);
        Assert.Single(events.OfType<ReplySpoken>());
        Assert.Equal(1, session.Stats().LlmErrors["Timeout"]);
        Assert.DoesNotContain(events.OfType<SubtitleStarted>(), e => e.Text.Contains("sk-ant"));
    }

    [Fact]
    public async Task NonCooperativeSummaryCannotBlockStopOrSaveAfterTimeout()
    {
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new Chat { Summary = () => late.Task };
        var source = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = Session(chat, source, events, limits: new UnifiedSessionLimits { SummaryTimeout = TimeSpan.FromMilliseconds(80) });
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        source.Enqueue(new Comment("viewer", "hello"));
        await Until(() => events.OfType<ReplySpoken>().Any());
        cts.Cancel();
        await run.WaitAsync(Deadline);
        late.SetResult("late summary");
        Assert.Equal(SessionState.Stopped, session.State);
        Assert.Empty(Memory().Store.ReviewList());
        Assert.Contains(events.OfType<ReplySkipped>(), e => e.Reason.Contains("配信メモ生成が期限"));
    }

    [Fact]
    public async Task HungCaptureIsNeverRetriedAndItsLifetimeRemainsVisibleAfterStop()
    {
        using var release = new ManualResetEventSlim();
        var screen = new BlockingScreen(release);
        var source = new ManualCommentSource();
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = Session(new Chat(), source, events, screen,
            new UnifiedSessionLimits { CaptureTimeout = TimeSpan.FromMilliseconds(60) });
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        try
        {
            await Until(() => screen.Calls == 1 && !session.ScreenAvailable);
            source.Enqueue(new Comment("viewer", "hello"));
            await Until(() => events.OfType<ReplySpoken>().Any());
            Assert.Equal(1, screen.Calls);
            cts.Cancel();
            await run.WaitAsync(Deadline);
            Assert.False(session.CaptureCompletion.IsCompleted);
        }
        finally
        {
            cts.Cancel(); release.Set();
            await session.CaptureCompletion.WaitAsync(Deadline);
            await run.WaitAsync(Deadline);
        }
    }

    [Fact]
    public async Task FailedSourceStartUnsubscribesDiagnosticsAndDisposesOnlyOnce()
    {
        var source = new FailingSource();
        var session = Session(new Chat(), source, new());
        await Assert.ThrowsAsync<IOException>(() => session.RunAsync(CancellationToken.None));
        Assert.Equal(0, source.Subscriptions);
        Assert.Equal(SessionState.Faulted, session.State);
        await session.DisposeAsync(); await session.DisposeAsync();
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task AvatarConnectionAndDisposalHaveDeadlinesEvenWhenAdapterIgnoresCancellation()
    {
        var adapter = new StalledAvatar();
        var avatar = new AvatarSync(adapter, callTimeout: TimeSpan.FromMilliseconds(50));
        await avatar.StartAsync(CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(AvatarLinkState.Error, avatar.Status.State);
        await Task.WhenAll(avatar.DisposeAsync().AsTask(), avatar.DisposeAsync().AsTask()).WaitAsync(Deadline);
        Assert.Equal(1, adapter.Disposals);
        adapter.LateConnect.TrySetResult(AvatarCapabilities.None);
        adapter.LateDispose.TrySetResult();
    }

    [Theory]
    [InlineData("contact person@example.com。")]
    [InlineData("sk-ant-synthetic-credential12345。")]
    public async Task LowLatencyPathUsesFullPurposeModerationAndDoesNotExposeRejectedPayload(string unsafeText)
    {
        var source = new ManualCommentSource();
        var chat = new Chat { StreamText = unsafeText };
        var events = new ConcurrentQueue<LiveEvent>();
        await using var session = new LiveSession(new LiveSessionOptions { CommentBatchSec = 0.01, FreetalkEnabled = false },
            source, new Persona(chat, _package, "live_system.md"), new ModerationFilter([]), Memory(), new Synth(), new Sink(), lowLatencySpeech: true);
        session.EventRaised += events.Enqueue;
        using var cts = new CancellationTokenSource();
        Task run = session.RunAsync(cts.Token);
        source.Enqueue(new Comment("viewer", "hello"));
        await Until(() => events.OfType<ReplySkipped>().Any());
        cts.Cancel(); await run.WaitAsync(Deadline);
        Assert.Empty(events.OfType<ReplySpoken>());
        Assert.DoesNotContain(events.OfType<ReplySkipped>(), e => e.Reason.Contains(unsafeText));
    }

    [Fact]
    public void TruncatedObservationDoesNotClaimFullSessionTotalsOrFirstSpeech()
    {
        var start = DateTimeOffset.UtcNow;
        using var observation = new SessionObservation(new() { Mode = "unified", StartedAt = start });
        observation.Observe(new SessionStateChanged(start, SessionState.Running));
        for (int i = 0; i < SessionObservation.MaxEvents + 10; i++)
            observation.Observe(new ReplySpoken(start.AddSeconds(i), "reply"));
        var metrics = observation.Metrics();
        Assert.True(metrics.DroppedEvents > 0);
        Assert.Null(metrics.FirstSpeechSec);
        Assert.Equal("firstAudio", metrics.LatencyBasis);
        Assert.Contains(metrics.Unmeasured, text => text.Contains("直近"));
    }

    private sealed class Chat : IChatClient
    {
        public Func<CancellationToken, Task<string>> Reply { get; init; } = _ => Task.FromResult("safe reply。");
        public Func<Task<string>> Summary { get; init; } = () => Task.FromResult("summary。");
        public string StreamText { get; init; } = "safe reply。";
        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages, int maxTokens = 300, CancellationToken ct = default)
            => messages.Count == 1 && messages[0].Content.StartsWith("以下は今日の配信") ? Summary() : Reply(ct);
        public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text, int maxTokens = 150, CancellationToken ct = default) => Reply(ct);
        public async IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages, int maxTokens = 300,
            [EnumeratorCancellation] CancellationToken ct = default) { await Task.CompletedTask; yield return StreamText; }
        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => throw new NotSupportedException();
    }
    private sealed class Synth : ISynthesizer { public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default) => Task.FromResult<byte[]>([1]); }
    private sealed class Sink : IAudioSink { public Task PlayAsync(byte[] wav, CancellationToken ct = default) => Task.CompletedTask; }
    private sealed class BlockingScreen(ManualResetEventSlim release) : IScreenSource
    {
        public int Calls;
        public string Name => "fake";
        public byte[] CaptureJpeg() { Interlocked.Increment(ref Calls); release.Wait(); return [1]; }
    }
    private sealed class FailingSource : ICommentSource, ICommentSourceDiagnostics
    {
        public int Subscriptions, Disposals;
        public event Action<CommentSourceNotice>? Notice { add => Subscriptions++; remove => Subscriptions--; }
        public void Start(CancellationToken ct) => throw new IOException("start failed");
        public IReadOnlyList<Comment> Drain(int max) => [];
        public void Dispose() => Disposals++;
    }
    private sealed class StalledAvatar : IAvatarAdapter
    {
        public readonly TaskCompletionSource<AvatarCapabilities> LateConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource LateDispose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public string Name => "stalled";
        public Task<AvatarCapabilities> ConnectAsync(CancellationToken ct) => LateConnect.Task;
        public Task SetExpressionAsync(string expression, CancellationToken ct) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposals); return new ValueTask(LateDispose.Task); }
    }
}
