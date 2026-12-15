using Medoz.Voicevox;
using NAudio.Wave;

namespace Medoz.Voicevox.Tests;

public class PlaybackLevelTests
{
    private static byte[] Wav(short value, int milliseconds = 100)
    {
        using var buffer = new MemoryStream();
        using (var writer = new WaveFileWriter(buffer, new WaveFormat(16000, 16, 1)))
        {
            for (int i = 0; i < 16000 * milliseconds / 1000; i++) writer.WriteSample(value / 32768f);
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task EmitsBoundedLevelsFromAudioWithoutSendingTheAudio()
    {
        var levels = new List<float>();
        await PlaybackLevel.RunAsync(Wav(16384), levels.Add, CancellationToken.None);
        Assert.Equal(2, levels.Count);
        Assert.All(levels, level => Assert.InRange(level, 0.49f, 0.51f));
    }

    [Fact]
    public async Task SilenceProducesZeroAndObserverFailuresDoNotStopMeasurement()
    {
        int count = 0;
        await PlaybackLevel.RunAsync(Wav(0), value => { Assert.Equal(0, value); count++; throw new Exception(); }, CancellationToken.None);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task CancellationStopsBeforeTheNextLevel()
    {
        using var cts = new CancellationTokenSource();
        int count = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlaybackLevel.RunAsync(Wav(16384), _ => { count++; cts.Cancel(); }, cts.Token));
        Assert.Equal(1, count);
    }
}
