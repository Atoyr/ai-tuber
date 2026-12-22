using Medoz.Voicevox;
using NAudio.Wave;

namespace Medoz.Voicevox.Tests;

public class MeteredWaveStreamProviderTests
{
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1);

    [Fact]
    public async Task PlaysConsecutiveSegmentsGaplessly_FiresOnStarted_AndMetersDirectRms()
    {
        var levels = new List<float>();
        var provider = new MeteredWaveStreamProvider(Format, levels.Add);

        int started1 = 0, started2 = 0;
        var seg1 = Enumerable.Repeat(0.5f, 800).ToArray(); // 50ms at 16kHz
        var seg2 = Enumerable.Repeat(0.25f, 800).ToArray(); // 50ms at 16kHz

        Task t1 = provider.Enqueue(seg1, () => Interlocked.Increment(ref started1), CancellationToken.None);
        Task t2 = provider.Enqueue(seg2, () => Interlocked.Increment(ref started2), CancellationToken.None);

        // Read both segments in a single pull + trailing silence
        var buf = new float[2400];
        int read = provider.Read(buf, 0, buf.Length);

        Assert.Equal(2400, read);
        await t1;
        await t2;
        Assert.Equal(1, started1);
        Assert.Equal(1, started2);
        // Zero gap between seg1 (0..799) and seg2 (800..1599), then silence (1600..2399)
        Assert.Equal(0.5f, buf[799], 0.001f);
        Assert.Equal(0.25f, buf[800], 0.001f);
        Assert.Equal(0f, buf[1600], 0.001f);

        // Levels: 0.5, 0.25, then a single 0.0 on transition to silence (no repeated zeros)
        Assert.Equal(3, levels.Count);
        Assert.InRange(levels[0], 0.49f, 0.51f);
        Assert.InRange(levels[1], 0.24f, 0.26f);
        Assert.Equal(0f, levels[2]);

        // Additional idle silence pulls do not spam duplicate zeros
        provider.Read(buf, 0, 1600);
        Assert.Equal(3, levels.Count);
    }

    [Fact]
    public async Task MidSegmentCancellation_StopsPlaybackAndEmitsSilence()
    {
        var levels = new List<float>();
        var provider = new MeteredWaveStreamProvider(Format, levels.Add);
        using var cts = new CancellationTokenSource();

        var seg = Enumerable.Repeat(0.5f, 1600).ToArray();
        Task task = provider.Enqueue(seg, null, cts.Token);

        var buf = new float[800];
        provider.Read(buf, 0, 800);
        Assert.False(task.IsCompleted);
        Assert.Single(levels);
        Assert.InRange(levels[0], 0.49f, 0.51f);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(0f, levels[^1]);

        provider.Read(buf, 0, 800);
        Assert.All(buf, sample => Assert.Equal(0f, sample));
    }

    [Fact]
    public async Task FailAll_PropagatesDeviceErrorToQueuedSegments()
    {
        var provider = new MeteredWaveStreamProvider(Format);
        Task t1 = provider.Enqueue(new float[800], null, CancellationToken.None);

        provider.FailAll(new InvalidOperationException("device lost"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => t1);
        Assert.Equal("device lost", ex.Message);
    }

    [Fact]
    public void DecodeWavSamples_ExtractsFormatAndNormalizedSamples()
    {
        using var ms = new MemoryStream();
        using (var writer = new WaveFileWriter(ms, new WaveFormat(24000, 16, 1)))
        {
            for (int i = 0; i < 240; i++) writer.WriteSample(0.5f);
        }
        var (format, samples) = MeteredWaveStreamProvider.DecodeWavSamples(ms.ToArray());

        Assert.Equal(24000, format.SampleRate);
        Assert.Equal(1, format.Channels);
        Assert.Equal(240, samples.Length);
        Assert.InRange(samples[0], 0.49f, 0.51f);
    }
}
