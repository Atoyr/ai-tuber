using System.Collections.Concurrent;
using System.Text;

namespace Medoz.Voicevox.Tests;

public class TtsPipelineTests
{
    // ---- フェイク ----
    private sealed class DelegateSynth : ISynthesizer
    {
        private readonly Func<SpeechSegment, Task<byte[]>> _fn;
        public DelegateSynth(Func<SpeechSegment, Task<byte[]>> fn) => _fn = fn;
        public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default) => _fn(segment);
    }

    private sealed class DelegateSink : IAudioSink
    {
        private readonly Func<byte[], CancellationToken, Task> _fn;
        public DelegateSink(Func<byte[], CancellationToken, Task> fn) => _fn = fn;
        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => _fn(wav, ct);
    }

    private static async IAsyncEnumerable<SpeechSegment> Segments(params string[] texts)
    {
        foreach (string t in texts)
        {
            await Task.Yield();
            yield return new SpeechSegment(t, 3);
        }
    }

    private static byte[] Wav(string s) => Encoding.UTF8.GetBytes(s);
    private static string Text(byte[] wav) => Encoding.UTF8.GetString(wav);

    [Fact]
    public async Task RunAsync_再生順は入力順を保つ()
    {
        var playLog = new List<string>();
        var synth = new DelegateSynth(seg => Task.FromResult(Wav(seg.Text)));
        var sink = new DelegateSink((wav, _) => { playLog.Add(Text(wav)); return Task.CompletedTask; });
        var pipeline = new TtsPipeline(synth, sink);

        await pipeline.RunAsync(Segments("a", "b", "c", "d"));

        Assert.Equal(new[] { "a", "b", "c", "d" }, playLog);
    }

    [Fact]
    public async Task RunAsync_再生中に次の文の合成が並行して進む()
    {
        var synthLog = new ConcurrentQueue<string>();
        var firstPlayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPlay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playLog = new ConcurrentQueue<string>();

        var synth = new DelegateSynth(seg =>
        {
            synthLog.Enqueue(seg.Text);
            return Task.FromResult(Wav(seg.Text));
        });
        var sink = new DelegateSink(async (wav, _) =>
        {
            string s = Text(wav);
            if (s == "one")
            {
                firstPlayStarted.SetResult();
                await releaseFirstPlay.Task; // 1件目の再生をテストが解放するまでブロック
            }
            playLog.Enqueue(s);
        });
        var pipeline = new TtsPipeline(synth, sink);

        Task run = pipeline.RunAsync(Segments("one", "two", "three"));

        await firstPlayStarted.Task; // "one" の再生が始まり、ブロック中

        // 再生がブロックされている間に、後続の合成が進む (並行) ことを確認する
        await WaitUntil(() => synthLog.Count == 3, TimeSpan.FromSeconds(5));
        Assert.Contains("two", synthLog);
        Assert.Contains("three", synthLog);
        Assert.Empty(playLog); // まだ1件も再生完了していない (one がブロック中)

        releaseFirstPlay.SetResult();
        await run;

        Assert.Equal(new[] { "one", "two", "three" }, playLog);
    }

    [Fact]
    public async Task RunAsync_キャンセルで停止する()
    {
        using var cts = new CancellationTokenSource();
        var synth = new DelegateSynth(seg => Task.FromResult(Wav(seg.Text)));
        var sink = new DelegateSink(async (_, ct) => await Task.Delay(Timeout.Infinite, ct)); // 永遠に再生し続ける
        var pipeline = new TtsPipeline(synth, sink);

        Task run = pipeline.RunAsync(Segments("x", "y", "z"), cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task RunAsync_供給側の例外を伝播し再生を打ち切る()
    {
        var playLog = new ConcurrentQueue<string>();
        var synth = new DelegateSynth(seg => Task.FromResult(Wav(seg.Text)));
        var sink = new DelegateSink((wav, _) => { playLog.Enqueue(Text(wav)); return Task.CompletedTask; });
        var pipeline = new TtsPipeline(synth, sink);

        async IAsyncEnumerable<SpeechSegment> Faulting()
        {
            await Task.Yield();
            yield return new SpeechSegment("ok", 3);
            throw new InvalidOperationException("boom");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.RunAsync(Faulting()));
    }

    private static async Task WaitUntil(Func<bool> cond, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed > timeout)
            {
                throw new TimeoutException("条件が時間内に満たされませんでした");
            }
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ProducerFailureCancelsActivePlaybackAndNeverPlaysBufferedSegments()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var played = new ConcurrentQueue<string>();
        var sink = new DelegateSink(async (wav, ct) =>
        {
            played.Enqueue(Text(wav)); started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct);
        });
        async IAsyncEnumerable<SpeechSegment> Faulting()
        {
            yield return new("first", 3);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            yield return new("buffered", 3);
            throw new InvalidOperationException("producer failed");
        }
        var pipeline = new TtsPipeline(new DelegateSynth(s => Task.FromResult(Wav(s.Text))), sink);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.RunAsync(Faulting()).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["first"], played);
    }

    [Fact]
    public async Task NonCooperativeSynthesisCannotBlockCancellationOrPlayItsLateResult()
    {
        var late = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pipeline = new TtsPipeline(new DelegateSynth(_ => late.Task),
            new DelegateSink((_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; }));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.RunAsync(Segments("first"), cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        late.SetResult([1]);
        Assert.Equal(0, calls);
    }

    // ---- 再生状態の通知 (字幕・表情の同期用) ----

    private sealed class StartAwareSink(Func<int, bool> failBeforeStart) : IPlaybackStartAwareSink
    {
        private int _n;
        public Task PlayAsync(byte[] wav, CancellationToken ct = default) => PlayAsync(wav, () => { }, ct);

        public Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
        {
            if (failBeforeStart(_n++))
            {
                throw new InvalidOperationException("device");
            }
            onStarted();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RunAsync_Observer_実際に再生開始した単位だけStartedを通知する()
    {
        var log = new ConcurrentQueue<string>();
        var pipeline = new TtsPipeline(new DelegateSynth(seg => Task.FromResult(Wav(seg.Text))),
                                       new StartAwareSink(n => n == 1));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pipeline.RunAsync(Segments("a", "b", "c"), p => log.Enqueue($"{p.Index}:{p.Segment.Text}:{p.Phase}")));

        Assert.Equal(new[] { "0:a:Started", "0:a:Completed", "1:b:Failed" }, log);
    }

    [Fact]
    public async Task RunAsync_Observer_キャンセルはCancelledを通知し例外を伝える()
    {
        var log = new ConcurrentQueue<string>();
        using var cts = new CancellationTokenSource();
        var sink = new DelegateSink(async (_, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); });
        var pipeline = new TtsPipeline(new DelegateSynth(seg => Task.FromResult(Wav(seg.Text))), sink);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.RunAsync(Segments("a", "b"), p => log.Enqueue($"{p.Index}:{p.Phase}"), cts.Token));

        Assert.Equal(new[] { "0:Started", "0:Cancelled" }, log);
    }

    [Fact]
    public async Task RunAsync_Observerの例外は再生を止めない()
    {
        var played = new ConcurrentQueue<string>();
        var sink = new DelegateSink((wav, _) => { played.Enqueue(Text(wav)); return Task.CompletedTask; });
        var pipeline = new TtsPipeline(new DelegateSynth(seg => Task.FromResult(Wav(seg.Text))), sink);

        await pipeline.RunAsync(Segments("a", "b"), _ => throw new Exception("ui"));

        Assert.Equal(new[] { "a", "b" }, played);
    }
    [Fact]
    public async Task PlaybackFaultSurvivesCancellationOfPendingSynthesis()
    {
        var pending = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synth = new DelegateSynth(s =>
        {
            if (s.Text == "first") return Task.FromResult(Wav(s.Text));
            started.SetResult();
            return pending.Task;
        });
        var sink = new DelegateSink(async (_, _) => { await started.Task; throw new IOException("device"); });
        var pipeline = new TtsPipeline(synth, sink);
        await Assert.ThrowsAsync<IOException>(() => pipeline.RunAsync(Segments("first", "second")).WaitAsync(TimeSpan.FromSeconds(3)));
        pending.SetCanceled();
    }

    [Fact]
    public async Task PlaybackFaultSurvivesFullQueueCancellation()
    {
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synth = new DelegateSynth(s =>
        {
            if (s.Text == "third") third.TrySetResult();
            return Task.FromResult(Wav(s.Text));
        });
        var sink = new DelegateSink(async (_, _) => { await third.Task; throw new IOException("device"); });
        var pipeline = new TtsPipeline(synth, sink, capacity: 1);
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            pipeline.RunAsync(Segments("first", "second", "third")).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("device", failure.Message);
    }
}
