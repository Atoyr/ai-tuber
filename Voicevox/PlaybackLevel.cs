using System.Diagnostics;
using NAudio.Wave;

namespace Medoz.Voicevox;

/// <summary>再生中の WAV の音量を短い間隔で通知する。音声そのものは通知しない。</summary>
internal static class PlaybackLevel
{
    internal static async Task RunAsync(byte[] wav, Action<float> observer, CancellationToken ct,
        TimeSpan initialDelay = default)
    {
        if (initialDelay > TimeSpan.Zero)
        {
            await Task.Delay(initialDelay, ct);
        }
        using var reader = new WaveFileReader(new MemoryStream(wav, writable: false));
        var samples = reader.ToSampleProvider();
        int count = Math.Max(1, samples.WaveFormat.SampleRate * samples.WaveFormat.Channels / 20);
        var buffer = new float[count];
        var clock = Stopwatch.StartNew();
        long totalSamples = 0;
        while (!ct.IsCancellationRequested)
        {
            int read = samples.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            double sum = 0;
            for (int i = 0; i < read; i++) sum += buffer[i] * buffer[i];
            try { observer((float)Math.Clamp(Math.Sqrt(sum / read), 0, 1)); } catch { }
            totalSamples += read;
            var due = TimeSpan.FromSeconds((double)totalSamples / samples.WaveFormat.SampleRate / samples.WaveFormat.Channels);
            var delay = due - clock.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        }
    }
}
