using NAudio.Wave;

namespace Medoz.Voicevox;

/// <summary>
/// 常駐 <see cref="WasapiOut"/> へ連続して PCM サンプルを供給しつつ、
/// 再生スレッドが実際に読み出したサンプルから直接 20Hz RMS 音量を算出する <see cref="ISampleProvider"/>。
/// - 文と文の間で出力デバイスを再初期化しないため、文間ギャップが発生しない。
/// - 無音時は 0 を埋め続けてデバイスを暖機維持し、無音遷移時に 1 回だけ音量 0 を通知する。
/// - WAV の二重デコードや別スレッドの独立タイマーを排除する。
/// </summary>
public sealed class MeteredWaveStreamProvider : ISampleProvider
{
    private readonly object _lock = new();
    private readonly Queue<Segment> _queue = new();
    private readonly Action<float>? _onLevel;
    private readonly int _levelStepSamples;
    private Segment? _current;
    private double _rmsSumSq;
    private int _rmsCount;
    private bool _emittedActiveLevel;
    private bool _closed;

    public WaveFormat WaveFormat { get; }

    public MeteredWaveStreamProvider(WaveFormat waveFormat, Action<float>? onLevel = null)
    {
        WaveFormat = waveFormat ?? throw new ArgumentNullException(nameof(waveFormat));
        _onLevel = onLevel;
        _levelStepSamples = Math.Max(1, waveFormat.SampleRate * waveFormat.Channels / 20);
    }

    /// <summary>WAV バイト列を 1 回だけデコードして IEEE float サンプル列とフォーマットを得る。</summary>
    public static (WaveFormat Format, float[] Samples) DecodeWavSamples(byte[] wavData)
    {
        if (wavData is null || wavData.Length == 0)
            throw new ArgumentNullException(nameof(wavData), "Wav data cannot be null or empty");

        using var stream = new MemoryStream(wavData, writable: false);
        using var reader = new WaveFileReader(stream);
        ISampleProvider provider = reader.ToSampleProvider();
        int estimatedSamples = (int)Math.Min(int.MaxValue / 4, Math.Max(1024, reader.Length / Math.Max(1, reader.WaveFormat.BitsPerSample / 8)));
        var list = new List<float>(estimatedSamples);
        var chunk = new float[4096];
        int read;
        while ((read = provider.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i < read; i++) list.Add(chunk[i]);
        }
        return (provider.WaveFormat, list.ToArray());
    }

    /// <summary>1 セグメント分のサンプル列を再生キューへ積み、再生完了またはキャンセルまで待つタスクを返す。</summary>
    public Task Enqueue(float[] samples, Action? onStarted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ct.ThrowIfCancellationRequested();

        if (samples.Length == 0)
        {
            try { onStarted?.Invoke(); } catch { }
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var segment = new Segment(samples, onStarted, tcs, ct);

        lock (_lock)
        {
            if (_closed) throw new ObjectDisposedException(nameof(MeteredWaveStreamProvider));
            _queue.Enqueue(segment);
        }

        if (ct.CanBeCanceled)
        {
            segment.Registration = ct.Register(() =>
            {
                bool canceledNow = false;
                lock (_lock)
                {
                    if (!segment.Completed)
                    {
                        segment.Cancelled = true;
                        segment.Completed = true;
                        canceledNow = true;
                        if (ReferenceEquals(_current, segment)) _current = null;
                    }
                }
                if (canceledNow)
                {
                    segment.Completion.TrySetCanceled(ct);
                    EmitSilenceIfNeeded();
                }
            });
        }

        return segment.Completion.Task;
    }

    /// <summary>再生デバイス異常時などに、実行中および待機中の全セグメントへ例外を伝播する。</summary>
    public void FailAll(Exception error)
    {
        List<Segment> affected;
        lock (_lock)
        {
            _closed = true;
            affected = DrainPendingLocked();
        }
        foreach (var seg in affected)
        {
            seg.Registration.Dispose();
            seg.Completion.TrySetException(error);
        }
        EmitSilenceIfNeeded();
    }

    /// <summary>破棄時に待機中の全セグメントをキャンセルする。</summary>
    public void CancelAll()
    {
        List<Segment> affected;
        lock (_lock)
        {
            _closed = true;
            affected = DrainPendingLocked();
        }
        foreach (var seg in affected)
        {
            seg.Registration.Dispose();
            seg.Completion.TrySetCanceled();
        }
        EmitSilenceIfNeeded();
    }

    public int Read(float[] buffer, int offset, int count)
    {
        List<Action>? startedCallbacks = null;
        List<Segment>? completedSegments = null;
        int written = 0;

        lock (_lock)
        {
            while (written < count)
            {
                while (_current is null && _queue.Count > 0)
                {
                    var next = _queue.Dequeue();
                    if (!next.Cancelled && !next.Completed)
                    {
                        _current = next;
                        break;
                    }
                }

                if (_current is null)
                {
                    Array.Clear(buffer, offset + written, count - written);
                    written = count;
                    break;
                }

                if (!_current.Started)
                {
                    _current.Started = true;
                    if (_current.OnStarted is { } cb)
                    {
                        startedCallbacks ??= [];
                        startedCallbacks.Add(cb);
                    }
                }

                int remaining = _current.Samples.Length - _current.Position;
                int take = Math.Min(remaining, count - written);
                Array.Copy(_current.Samples, _current.Position, buffer, offset + written, take);
                _current.Position += take;
                written += take;

                if (_current.Position >= _current.Samples.Length)
                {
                    _current.Completed = true;
                    completedSegments ??= [];
                    completedSegments.Add(_current);
                    _current = null;
                }
            }
        }

        // ロック外で通知・完了処理を実行 (オーディオスレッドでのロック競合を防ぐ)
        if (startedCallbacks is not null)
        {
            foreach (var cb in startedCallbacks)
            {
                try { cb(); } catch { }
            }
        }
        if (completedSegments is not null)
        {
            foreach (var seg in completedSegments)
            {
                seg.Registration.Dispose();
                seg.Completion.TrySetResult(null);
            }
        }

        if (_onLevel is not null)
        {
            MeterSamples(buffer, offset, written);
        }

        return written;
    }

    private void MeterSamples(float[] buffer, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float s = buffer[offset + i];
            _rmsSumSq += s * s;
            _rmsCount++;
            if (_rmsCount >= _levelStepSamples)
            {
                float rms = (float)Math.Clamp(Math.Sqrt(_rmsSumSq / _rmsCount), 0, 1);
                _rmsSumSq = 0;
                _rmsCount = 0;
                if (rms > 0f)
                {
                    _emittedActiveLevel = true;
                    SafeNotifyLevel(rms);
                }
                else if (_emittedActiveLevel)
                {
                    _emittedActiveLevel = false;
                    SafeNotifyLevel(0f);
                }
            }
        }
    }

    private void EmitSilenceIfNeeded()
    {
        _rmsSumSq = 0;
        _rmsCount = 0;
        if (_emittedActiveLevel)
        {
            _emittedActiveLevel = false;
            SafeNotifyLevel(0f);
        }
    }

    private void SafeNotifyLevel(float level)
    {
        if (_onLevel is null) return;
        try { _onLevel(level); } catch { /* 口パク通知の失敗で音声を止めない */ }
    }

    private List<Segment> DrainPendingLocked()
    {
        var list = new List<Segment>();
        if (_current is not null && !_current.Completed)
        {
            _current.Completed = true;
            list.Add(_current);
        }
        _current = null;
        while (_queue.Count > 0)
        {
            var seg = _queue.Dequeue();
            if (!seg.Completed)
            {
                seg.Completed = true;
                list.Add(seg);
            }
        }
        return list;
    }

    private sealed class Segment(float[] samples, Action? onStarted, TaskCompletionSource<object?> completion, CancellationToken ct)
    {
        public float[] Samples { get; } = samples;
        public Action? OnStarted { get; } = onStarted;
        public TaskCompletionSource<object?> Completion { get; } = completion;
        public CancellationToken Token { get; } = ct;
        public CancellationTokenRegistration Registration { get; set; }
        public int Position;
        public bool Started;
        public bool Cancelled;
        public bool Completed;
    }
}
