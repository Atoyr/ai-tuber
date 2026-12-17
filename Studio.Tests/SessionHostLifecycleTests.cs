using System.Collections.Concurrent;

using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.MultiLLMClient;
using Medoz.Studio.Commentary;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Voicevox;

using Xunit;

namespace Medoz.Studio.Tests;

public sealed class SessionHostLifecycleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "host-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly StudioSettingsStore _settings;
    private readonly SessionCoordinator _coordinator = new();
    private AppConfig _config;

    public SessionHostLifecycleTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "persona.json"), """{"schemaVersion":1,"name":"sample","slug":"sample","voice":{"speakerId":8,"emotionStyles":{}}}""");
        File.WriteAllText(Path.Combine(_dir, "soul.md"), "canonical personality");
        File.WriteAllText(Path.Combine(_dir, "live_system.md"), "live mode");
        File.WriteAllText(Path.Combine(_dir, "game_system.md"), "game mode");
        _config = new AppConfig
        {
            PersonaDir = _dir,
            DataDir = Path.Combine(_dir, "data"),
            AnthropicApiKey = "fake-not-used",
            CaptureIntervalSec = 3600
        };
        _settings = new StudioSettingsStore(Path.Combine(_dir, "studio.json"));
        _settings.Update(s => { s.FreetalkEnabled = false; s.CommentBatchSec = 0.5; });
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SessionDependencies Dependencies(Source? source = null, Sink? sink = null,
                                              Capture? capture = null, Speaker? speaker = null)
        => new()
        {
            LoadConfig = () => _config,
            CreateChatClient = (_, _) => new ChatClient(),
            CreateSynthesizer = _ => new Synthesizer(),
            CreateAudioSink = _ => sink ?? new Sink(),
            CreateCommentSource = (_, _, _) => source ?? new Source(),
            CreateCapture = (_, _) => capture ?? new Capture(),
            CreateSpeaker = (_, _, _) => speaker ?? new Speaker(),
        };

    [Fact]
    public async Task ConcurrentLiveAndCommentaryStart_OnlyOneOwnsSpeech_ThenOtherCanStart()
    {
        await using var live = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        await using var game = new CommentarySessionHost(_settings, _ => { }, _coordinator, Dependencies());
        var outcomes = await Task.WhenAll(
            Task.Run(() => Attempt(() => live.Start("manual", null))),
            Task.Run(() => Attempt(() => game.Start("fake window"))));
        Assert.Equal(1, outcomes.Count(x => x == 200));
        Assert.Equal(1, outcomes.Count(x => x == 409));
        if (_coordinator.CurrentOwner == "live")
        {
            await live.StopAsync();
            game.Start("fake window");
            await game.StopAsync();
        }
        else
        {
            await game.StopAsync();
            live.Start("manual", null);
            await live.StopAsync();
        }
        Assert.Null(_coordinator.CurrentOwner);

        static int Attempt(Action action)
        {
            try { action(); return 200; }
            catch (LiveSessionHostException ex) { return ex.StatusCode; }
        }
    }

    [Fact]
    public async Task Live_DoubleStopSharesCleanup_AndCanRestart()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source { OnDispose = () => { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(5)); } };
        var sink = new Sink();
        await using var host = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies(source, sink));
        host.Start("manual", null);
        await WaitFor(() => host.Status().State == "Running");
        Assert.Equal(409, Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null)).StatusCode);
        Task<LiveStatus> first = host.StopAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<LiveStatus> second = host.StopAsync();
        release.Set();
        Assert.Same(first, second);
        Assert.Equal("Stopped", (await first.WaitAsync(TimeSpan.FromSeconds(5))).State);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, sink.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
        host.Start("manual", null);
        await host.StopAsync();
    }

    [Fact]
    public void StudioRuntime_SelectsPersonaAndProviderBeforeApplyingExplicitOverrides()
    {
        var config = _config with
        {
            PersonaDir = Path.Combine(_dir, "missing"),
            SpeakerId = 22,
            SpeakerIdFromEnv = true,
            GeminiModel = "gemini-custom"
        };
        var studio = new StudioSettingsData { PersonaDir = _dir, LlmProvider = "gemini", SpeakerId = 33 };
        var resolved = StudioActivityRuntime.Load(config, studio, "live_system.md");
        Assert.Equal("sample", resolved.Runtime.Package.Manifest.Slug);
        Assert.Equal("gemini", resolved.Runtime.Config.LlmProvider);
        Assert.Equal("gemini-custom", resolved.Effective.LlmModel);
        Assert.Equal(22, resolved.Runtime.Config.SpeakerId);
        Assert.Equal(33, resolved.Effective.SpeakerId);
        Assert.Contains("canonical personality", resolved.Runtime.CreatePersona(new ChatClient()).SystemPrompt);
    }

    [Fact]
    public async Task ActivePersonaName_IsASnapshot_WhileSettingsPreviewUsesNextSelection()
    {
        await using var host = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies());
        host.Start("manual", null);
        await WaitFor(() => host.Status().State == "Running");
        string manifest = Path.Combine(_dir, "persona.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"name\":\"sample\"", "\"name\":\"next-persona\""));
        host.EffectiveSettings();
        Assert.Equal("sample", host.Status().PersonaName);
        Assert.Equal("next-persona", (await host.StopAsync()).PersonaName);
        host.Start("manual", null);
        Assert.Equal("next-persona", host.Status().PersonaName);
        await host.StopAsync();
    }

    [Fact]
    public async Task Live_SourceFault_StopReleasesResources_AndRestartRecovers()
    {
        var source = new Source { FailStart = true };
        var sink = new Sink();
        await using var host = new LiveSessionHost(_settings, _ => { }, _coordinator, Dependencies(source, sink));
        host.Start("manual", null);
        await WaitFor(() => host.Status().State == "Faulted");
        Assert.Equal("Faulted", (await host.StopAsync()).State);
        Assert.Null(_coordinator.CurrentOwner);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, sink.DisposeCount);
        source.FailStart = false;
        host.Start("manual", null);
        await WaitFor(() => host.Status().State == "Running");
        Assert.Equal("Stopped", (await host.StopAsync()).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Live_MigrationWarnings_AreDeliveredToStudioEvents(bool legacyOnly)
    {
        File.WriteAllText(Path.Combine(_dir, "character.md"), "legacy personality");
        if (legacyOnly) { File.Delete(Path.Combine(_dir, "soul.md")); }
        var events = new ConcurrentQueue<LiveEvent>();
        await using var host = new LiveSessionHost(_settings, events.Enqueue, _coordinator, Dependencies());
        host.Start("manual", null);
        Assert.Contains(events.OfType<SessionNotice>(), notice => notice.Level == "warn" &&
            notice.Message.Contains("soul.md") && notice.Message.Contains("character.md"));
        await host.StopAsync();
    }

    [Fact]
    public async Task Live_DependencyCreationFailure_DisposesSource_AndReleasesLease()
    {
        var source = new Source();
        var dependencies = new SessionDependencies
        {
            LoadConfig = () => _config,
            CreateCommentSource = (_, _, _) => source,
            CreateChatClient = (_, _) => new ChatClient(),
            CreateAudioSink = _ => throw new InvalidOperationException("no audio device"),
        };
        await using var host = new LiveSessionHost(_settings, _ => { }, _coordinator, dependencies);
        Assert.Equal(400, Assert.Throws<LiveSessionHostException>(() => host.Start("manual", null)).StatusCode);
        Assert.Equal(1, source.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
    }

    [Fact]
    public async Task Commentary_DoubleStopDisposesCapture_EvenWhenSpeakerDisposeFails()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new Capture();
        var speaker = new Speaker
        {
            OnDispose = () =>
        {
            entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(5));
            throw new IOException("fake cleanup failure");
        }
        };
        await using var host = new CommentarySessionHost(_settings, _ => { }, _coordinator,
            Dependencies(capture: capture, speaker: speaker));
        host.Start("fake window");
        Task<CommentaryStatus> first = host.StopAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<CommentaryStatus> second = host.StopAsync();
        release.Set();
        Assert.Same(first, second);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, speaker.DisposeCount);
        Assert.Equal(1, capture.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
        speaker.OnDispose = null;
        host.Start("fake window");
        await host.StopAsync();
    }

    [Fact]
    public async Task Commentary_FatalLoopFailure_IsFaulted_AndCanRestartAfterStop()
    {
        // A broken internal configuration makes history bookkeeping fail outside the recoverable generation path.
        _config = _config with { CommentaryHistoryLimit = -1 };
        var capture = new Capture();
        await using var host = new CommentarySessionHost(_settings, _ => { }, _coordinator,
            Dependencies(capture: capture));
        host.Start("fake window");
        await WaitFor(() => host.Status().State == "Faulted");
        Assert.Equal("Faulted", (await host.StopAsync()).State);
        Assert.Equal(1, capture.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
        _config = _config with { CommentaryHistoryLimit = 4 };
        host.Start("fake window");
        Assert.Equal("Running", host.Status().State);
        Assert.Equal("Stopped", (await host.StopAsync()).State);
    }

    [Fact]
    public async Task LocalVision_UsesSelectedWindowWithoutCloudCredentialsOrSavedProvider()
    {
        _settings.Update(s => { s.LlmProvider = "gemini"; s.LlmModel = "saved-model"; });
        var played = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new Capture();
        int cloudCalls = 0;
        var dependencies = new SessionDependencies
        {
            LoadConfig = () => _config with { AnthropicApiKey = "", GeminiApiKey = "" },
            CreateChatClient = (_, _) => { cloudCalls++; throw new InvalidOperationException(); },
            CreateLocalVisionClient = () => new ChatClient(),
            CreateCapture = (_, window) => { Assert.Equal("Minecraft", window); return capture; },
            CreateSpeaker = (_, _, _) => new AwareSpeaker(played),
        };
        await using var host = new CommentarySessionHost(_settings, _ => { }, _coordinator, dependencies);
        host.Start("Minecraft");
        await played.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync();
        Assert.Equal(0, cloudCalls);
        Assert.Equal("local", host.Observation!.Header.Provider);
        Assert.Equal("potofu-vision", host.Observation.Header.Model);
        Assert.Equal("saved-model", _settings.Current().LlmModel);
        Assert.Equal(1, capture.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
    }

    [Fact]
    public async Task LocalVision_DoesNotFallBackToCloudOnStartupFailure()
    {
        int cloudCalls = 0;
        var dependencies = new SessionDependencies
        {
            LoadConfig = () => _config,
            CreateChatClient = (_, _) => { cloudCalls++; return new ChatClient(); },
            CreateLocalVisionClient = () => throw new InvalidOperationException("offline"),
            CreateCapture = (_, _) => throw new InvalidOperationException("unexpected capture"),
        };
        await using var host = new CommentarySessionHost(_settings, _ => { }, _coordinator, dependencies);
        var error = Assert.Throws<LiveSessionHostException>(() => host.Start("Minecraft"));
        Assert.Contains("offline", error.Message);
        Assert.Equal(0, cloudCalls);
        Assert.Null(_coordinator.CurrentOwner);
    }

    [Fact]
    public async Task LocalSequence_KeepsSamplingDuringInferenceAndCancelsBeforeDisposingCapture()
    {
        using var image = new System.Drawing.Bitmap(96, 54);
        using var data = new MemoryStream();
        image.Save(data, System.Drawing.Imaging.ImageFormat.Jpeg);
        var capture = new Capture { Jpeg = data.ToArray() };
        var vision = new SequenceClient();
        var dependencies = new SessionDependencies
        {
            LoadConfig = () => _config,
            CreateLocalVisionClient = () => vision,
            CreateCapture = (config, _) => { Assert.Equal(448, config.MaxImageWidth); return capture; },
            CreateSpeaker = (_, _, _) => new Speaker(),
        };
        await using var host = new CommentarySessionHost(_settings, _ => { }, _coordinator, dependencies);
        host.Start("Minecraft");
        var frames = await vision.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int samples = Volatile.Read(ref capture.Samples);
        await WaitUntil(() => Volatile.Read(ref capture.Samples) > samples);
        Assert.Equal(3, frames.Count);
        Assert.True(frames[0].Offset < frames[1].Offset && frames[1].Offset < TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, frames[2].Offset);
        await host.StopAsync();
        Assert.Equal(1, vision.Calls);
        Assert.True(vision.Token.IsCancellationRequested);
        Assert.Equal(1, capture.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
    }

    [Fact]
    public async Task Commentary_SpeakerCreationFailure_DisposesCapture_AndCanRetry()
    {
        var capture = new Capture();
        bool fail = true;
        var dependencies = new SessionDependencies
        {
            LoadConfig = () => _config,
            CreateChatClient = (_, _) => new ChatClient(),
            CreateCapture = (_, _) => capture,
            CreateSpeaker = (_, _, _) => fail ? throw new IOException("fake speaker creation failure") : new Speaker(),
        };
        await using var host = new CommentarySessionHost(_settings, _ => throw new Exception("UI failed"),
            _coordinator, dependencies);
        Assert.Equal(400, Assert.Throws<LiveSessionHostException>(() => host.Start("fake window")).StatusCode);
        Assert.Equal(1, capture.DisposeCount);
        Assert.Null(_coordinator.CurrentOwner);
        fail = false;
        host.Start("fake window");
        await host.StopAsync();
        Assert.Null(_coordinator.CurrentOwner);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { await Task.Delay(10, cts.Token); }
    }

    private sealed class Source : ICommentSource
    {
        public bool FailStart { get; set; }
        public int DisposeCount;
        public Action? OnDispose { get; init; }
        public void Start(CancellationToken ct) { if (FailStart) { throw new IOException("source fault"); } }
        public IReadOnlyList<Comment> Drain(int max) => [];
        public void Dispose() { Interlocked.Increment(ref DisposeCount); OnDispose?.Invoke(); }
    }
    private sealed class Sink : IAudioSink, IDisposable
    {
        public int DisposeCount;
        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }
    private sealed class Synthesizer : ISynthesizer
    {
        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default) => Task.FromResult<byte[]>([1]);
    }
    [Fact]
    public async Task Commentary_ObservesCaptureToPlaybackStartLatency_AndKeepsLastObservationAfterStop()
    {
        var played = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new ConcurrentQueue<CommentaryEvent>();
        var deps = Dependencies();
        deps = new SessionDependencies
        {
            LoadConfig = deps.LoadConfig,
            CreateChatClient = deps.CreateChatClient,
            CreateSynthesizer = deps.CreateSynthesizer,
            CreateAudioSink = deps.CreateAudioSink,
            CreateCommentSource = deps.CreateCommentSource,
            CreateCapture = deps.CreateCapture,
            CreateSpeaker = (_, _, _) => new AwareSpeaker(played),
        };
        await using var host = new CommentarySessionHost(_settings, logs.Enqueue, _coordinator, deps);
        Assert.Null(host.Observation);

        host.Start("fake window");
        await played.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.StopAsync();

        var observation = host.Observation!;
        Assert.Equal("commentary", observation.Header.Mode);
        Assert.Null(observation.RecordPath); // SESSION_RECORD 未設定ではファイルを作らない
        var metrics = observation.Metrics();
        Assert.Equal("firstAudio", metrics.LatencyBasis);
        Assert.True(metrics.ResponseLatency.Count >= 1);
        Assert.NotNull(metrics.FirstSpeechSec);
        Assert.True(metrics.TurnsByStatus.GetValueOrDefault("spoken") >= 1);
        Assert.DoesNotContain(logs.OfType<CommentaryLogMessage>(), l => l.Message.Contains("再生開始を通知しない"));

        // 再生開始を通知しない発話先は unobserved とし、遅延を作らない
        await using var plain = new CommentarySessionHost(_settings, logs.Enqueue, _coordinator, Dependencies());
        plain.Start("fake window");
        await WaitUntil(() => plain.Observation!.Metrics().Turns >= 1);
        await plain.StopAsync();
        var plainMetrics = plain.Observation!.Metrics();
        Assert.Equal(0, plainMetrics.ResponseLatency.Count);
        Assert.True(plainMetrics.TurnsByStatus.GetValueOrDefault("unobserved") >= 1);
        Assert.Contains(logs.OfType<CommentaryLogMessage>(), l => l.Message.Contains("再生開始を通知しない"));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    private sealed class AwareSpeaker(TaskCompletionSource played) : IPlaybackAwareSpeaker
    {
        public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public async Task SpeakAsync(string text, Action onPlaybackStarted, CancellationToken ct = default)
        {
            await Task.Delay(5, ct);
            onPlaybackStarted();
            played.TrySetResult();
        }
    }

    private sealed class Capture : IWindowCapture, IDisposable
    {
        public int DisposeCount;
        public int Samples;
        public byte[] Jpeg { get; init; } = [1];
        public string TargetTitle => "fake window";
        public byte[] CaptureJpeg() { Interlocked.Increment(ref Samples); return Jpeg; }
        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }
    private sealed class Speaker : ISpeaker, IDisposable
    {
        public int DisposeCount;
        public Action? OnDispose { get; set; }
        public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { Interlocked.Increment(ref DisposeCount); OnDispose?.Invoke(); }
    }
    private sealed class SequenceClient : ChatClient, IImageSequenceClient
    {
        public TaskCompletionSource<IReadOnlyList<TimedImage>> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public CancellationToken Token;
        public async Task<string> GenerateWithImagesAsync(string system, IReadOnlyList<TimedImage> frames, string text,
            int maxTokens, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Token = ct;
            Started.TrySetResult(frames);
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }
    }
    private class ChatClient : IChatClient
    {
        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, CancellationToken ct = default) => Task.FromResult("safe reply");
        public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
            int maxTokens = 150, CancellationToken ct = default) => Task.FromResult("safe commentary");
        public IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
            int maxTokens = 300, CancellationToken ct = default) => throw new NotSupportedException();
        public void SetModel(string model) { }
        public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetModelsAsync() => throw new NotSupportedException();
    }
}
