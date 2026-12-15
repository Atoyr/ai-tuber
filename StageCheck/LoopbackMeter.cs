using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Medoz.StageCheck;

/// <summary>
/// 再生デバイスのループバック録音 (WASAPI) で、そのデバイスに実際に流れた音の RMS を測る。
/// 録音したサンプルはメモリ上で RMS にするだけで、ファイルには保存しない。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LoopbackMeter : IDisposable
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly MMDevice _device;
    private int _disposed;
    private readonly object _lock = new();
    private double _sumSquares;
    private long _count;

    public string DeviceName { get; }

    public LoopbackMeter(string deviceFragment)
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        try
        {
            _device = devices.FirstOrDefault(d => d.FriendlyName.Contains(deviceFragment, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"'{deviceFragment}' を含む出力デバイスが見つかりません。\n利用可能: [{string.Join(", ", devices.Select(d => d.FriendlyName))}]");
            DeviceName = _device.FriendlyName;
            _capture = new WasapiLoopbackCapture(_device);
            devices.Remove(_device);
        }
        finally { foreach (var other in devices) other.Dispose(); }
        bool isFloat = _capture.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (_capture.WaveFormat is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        int bits = _capture.WaveFormat.BitsPerSample;
        _capture.DataAvailable += (_, e) =>
        {
            float[] samples = MotionMetrics.ToFloatSamples(e.Buffer, e.BytesRecorded, isFloat, bits);
            double sum = 0;
            foreach (float s in samples) sum += (double)s * s;
            lock (_lock)
            {
                _sumSquares += sum;
                _count += samples.Length;
            }
        };
        _capture.StartRecording();
    }

    /// <summary>現在までの区間の RMS を返して区間をリセットする。何も流れていなければ 0 (WASAPI は無音時にデータを送らないことがある)。</summary>
    public double TakeRms()
    {
        lock (_lock)
        {
            double rms = _count == 0 ? 0 : Math.Sqrt(_sumSquares / _count);
            _sumSquares = 0;
            _count = 0;
            return rms;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _capture.StopRecording(); } catch { }
        try { _capture.Dispose(); } finally { _device.Dispose(); }
    }
}
