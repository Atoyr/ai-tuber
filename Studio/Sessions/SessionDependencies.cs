using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

namespace Medoz.Studio.Sessions;

/// <summary>ホストが所有する外部依存の生成。テストでは実機やネットワークを使わず差し替えられる。</summary>
public sealed class SessionDependencies
{
    public SessionDependencies(Action<float>? onAudioLevel = null, Action<LiveEvent>? onSpeechEvent = null)
    {
        CreateAudioSink = device => new OwnedAudioSink(new AudioPlayer(device, onAudioLevel));
        CreateSpeaker = (config, device, speakerId) =>
        {
            var startedIndices = new HashSet<int>();
            var gate = new object();
            return new VoicevoxSpeaker(
                CreateLocalVisionClient is null ? new VoicevoxClient(config.VoicevoxUrl) : FarmGame.LocalVoicevox(config.VoicevoxUrl),
                new AudioPlayer(device, onAudioLevel),
                speakerId,
                new EmotionStyleMap(speakerId, config.StylesFor(speakerId)),
                config.AllowedEmotions,
                onSpeechEvent is null ? null : (playback, utteranceId, emotion) =>
                {
                    switch (playback.Phase)
                    {
                        case PlaybackPhase.Started:
                            lock (gate) { startedIndices.Add(playback.Index); }
                            onSpeechEvent(new SubtitleStarted(DateTimeOffset.Now, utteranceId, playback.Index, playback.Segment.Text, emotion));
                            break;
                        case PlaybackPhase.Completed:
                            onSpeechEvent(new SubtitleEnded(DateTimeOffset.Now, utteranceId, playback.Index, "completed"));
                            break;
                        case PlaybackPhase.Cancelled:
                        case PlaybackPhase.Failed:
                            bool wasStarted;
                            lock (gate) { wasStarted = startedIndices.Contains(playback.Index); }
                            if (wasStarted)
                            {
                                onSpeechEvent(new SubtitleEnded(DateTimeOffset.Now, utteranceId, playback.Index,
                                    playback.Phase == PlaybackPhase.Cancelled ? "cancelled" : "failed"));
                            }
                            break;
                    }
                });
        };
    }
    public TimeSpan? StopResponseTimeout { get; init; }
    public Func<AppConfig> LoadConfig { get; init; } = AppConfig.LoadFromEnvironment;
    public Func<ActivityRuntime, string, IChatClient> CreateChatClient { get; init; }
        = (runtime, model) => runtime.CreateChatClient(model);
    public Func<AppConfig, ISynthesizer> CreateSynthesizer { get; init; }
        = config => new VoicevoxSynthesizer(new VoicevoxClient(config.VoicevoxUrl));
    public Func<IChatClient> CreateFarmClient { get; init; } = () => new Unified.FarmAiClient();
    public Func<IChatClient>? CreateLocalVisionClient { get; init; }
    public Func<AppConfig, ISynthesizer> CreateFarmSynthesizer { get; init; }
        = config => FarmGame.LocalSynthesizer(config.VoicevoxUrl);
    public Func<string, IAudioSink> CreateAudioSink { get; init; }
    public Func<AppConfig, string, IWindowCapture> CreateCapture { get; init; }
        = (config, window) => WindowCaptureFactory.Create(config.CaptureMethod, window, config.MaxImageWidth);
    public Func<AppConfig, string, int, ISpeaker> CreateSpeaker { get; init; }
    public Func<string, string?, AppConfig, ICommentSource>? CreateCommentSource { get; init; }

    /// <summary>統合セッションのアバターアダプタ (既定: PURUPURU_URL の PuruPuru。表情 API が無いため neutral 固定)。</summary>
    public Func<AppConfig, IAvatarAdapter?> CreateAvatarAdapter { get; init; }
        = _ => new PuruPuruAvatarAdapter(
            Environment.GetEnvironmentVariable("PURUPURU_URL") is { Length: > 0 } url ? url : "http://127.0.0.1:8223");

    private sealed class OwnedAudioSink(AudioPlayer player) : IPlaybackStartAwareSink, IDisposable
    {
        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => player.PlayWavAsync(wav, ct);
        public Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
            => player.PlayWavAsync(wav, onStarted, ct);
        public void Dispose() => player.Dispose();
    }
}
