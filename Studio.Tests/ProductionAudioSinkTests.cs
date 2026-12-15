using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Medoz.Live;
using Medoz.Studio.Sessions;
using Medoz.Voicevox;
using Xunit;

namespace Medoz.Studio.Tests;

public sealed class ProductionAudioSinkTests
{
    [Fact]
    public async Task ProductionWrapperDoesNotAnnouncePlaybackWhenAudioIsRejectedBeforeDeviceInitialization()
    {
        // AudioPlayer rejects empty WAV data before accessing _device. An uninitialized instance
        // exercises the real production wrapper and that guard without enumerating or opening devices.
        var player = (AudioPlayer)RuntimeHelpers.GetUninitializedObject(typeof(AudioPlayer));
        var wrapper = typeof(SessionDependencies).GetNestedType("OwnedAudioSink", BindingFlags.NonPublic)!;
        var sink = Assert.IsAssignableFrom<IAudioSink>(Activator.CreateInstance(wrapper, player));
        var events = new ConcurrentQueue<LiveEvent>();
        await using var avatar = new AvatarSync(null, enabled: false);
        var speaker = new UtteranceSpeaker(new EmptyAudioSynthesizer(), sink, avatar, events.Enqueue);

        UtteranceResult result = await speaker.SpeakAsync("u", "Unheard answer。",
            new EmotionStyleMap(3, new Dictionary<string, int>()), [], CancellationToken.None);

        Assert.IsType<ArgumentNullException>(result.Error);
        Assert.Equal(0, result.StartedSegments);
        Assert.Empty(result.SpokenText);
        Assert.Empty(events.OfType<SubtitleStarted>());
        Assert.Empty(events.OfType<SubtitleEnded>());
        // The player owns no native resources in this test and must not be disposed through _device.
    }

    private sealed class EmptyAudioSynthesizer : ISynthesizer
    {
        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());
    }
}
