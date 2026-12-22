using System.Collections.Concurrent;
using Medoz.Voicevox;

namespace Medoz.Voicevox.Tests;

public class SpeculativeTtsTests
{
    [Fact]
    public async Task ReusesPrefetchedWavWithoutSynthesizingTwice()
    {
        var inner = new CountingSynthesizer();
        var styles = new EmotionStyleMap(3, new Dictionary<string, int> { ["joy"] = 1 });
        using var speculative = new SpeculativeTts(inner, styles, ["joy"], CancellationToken.None);

        speculative.OfferSentence("[joy]こんにちは！");
        speculative.OfferSentence("今日もよろしくね。");

        var playbackSynth = speculative.CreatePlaybackSynthesizer();
        byte[] wav1 = await playbackSynth.SynthesizeAsync(new SpeechSegment("こんにちは！", 1));
        byte[] wav2 = await playbackSynth.SynthesizeAsync(new SpeechSegment("今日もよろしくね。", 1));

        Assert.Equal([1, 1], wav1);
        Assert.Equal([2, 1], wav2);
        Assert.Equal(2, inner.CallCount);
    }

    [Fact]
    public async Task SkipsPreSynthesisWhenGuardRejectsSentence()
    {
        var inner = new CountingSynthesizer();
        var styles = new EmotionStyleMap(3);
        using var speculative = new SpeculativeTts(inner, styles, [], CancellationToken.None,
            canPreSynth: text => !text.Contains("禁止"));

        speculative.OfferSentence("これは禁止ワード。");

        Assert.Equal(0, speculative.PrefetchedCount);
        Assert.Equal(0, inner.CallCount);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DisposeCancelsInFlightSpeculativeSynthesis()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new BlockingSynthesizer(started, cancelled);
        var styles = new EmotionStyleMap(3);
        var speculative = new SpeculativeTts(inner, styles, [], CancellationToken.None);

        speculative.OfferSentence("長い文だよ。");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        speculative.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FallsBackToInnerSynthesizerOnSegmentMismatch()
    {
        var inner = new CountingSynthesizer();
        var styles = new EmotionStyleMap(3);
        using var speculative = new SpeculativeTts(inner, styles, [], CancellationToken.None);

        speculative.OfferSentence("最初の案。");
        var playbackSynth = speculative.CreatePlaybackSynthesizer();
        byte[] wav = await playbackSynth.SynthesizeAsync(new SpeechSegment("変更後の文。", 3));

        Assert.NotEmpty(wav);
        Assert.Equal(2, inner.CallCount);
    }

    private sealed class CountingSynthesizer : ISynthesizer
    {
        private int _count;
        public int CallCount => Volatile.Read(ref _count);
        public ConcurrentQueue<SpeechSegment> Calls { get; } = new();

        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
        {
            Calls.Enqueue(segment);
            int n = Interlocked.Increment(ref _count);
            return Task.FromResult(new byte[] { (byte)n, (byte)segment.StyleId });
        }
    }

    private sealed class BlockingSynthesizer(TaskCompletionSource started, TaskCompletionSource cancelled) : ISynthesizer
    {
        public async Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return [1];
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        }
    }
}
