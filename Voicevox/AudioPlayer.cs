using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Medoz.Voicevox;

/// <summary>
/// wav バイト列を指定の出力デバイスに再生する。
/// デバイスはフレンドリー名の部分一致(大文字小文字無視)で選択する。
/// 同一フォーマットの連続再生では <see cref="WasapiOut"/> を常駐再利用し、文間ギャップと再初期化負荷を抑える。
/// </summary>
public class AudioPlayer : IDisposable
{
    public const int DefaultLatencyMs = 60;

    private readonly MMDevice _device;
    private readonly object _gate = new();
    private bool _disposed, _playing;
    private readonly Action<float>? _onLevel;
    private readonly int _latencyMs;
    private WasapiOut? _output;
    private MeteredWaveStreamProvider? _provider;
    private WaveFormat? _activeFormat;

    public string DeviceName => _device.FriendlyName;

    public AudioPlayer(string deviceNameFragment, Action<float>? onLevel = null, int latencyMs = DefaultLatencyMs)
    {
        _onLevel = onLevel;
        _latencyMs = Math.Clamp(latencyMs, 20, 500);
        if (string.IsNullOrEmpty(deviceNameFragment))
        {
            throw new ArgumentNullException(nameof(deviceNameFragment), "Device name fragment cannot be null or empty");
        }

        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        try
        {
            var names = devices.Select(d => d.FriendlyName).ToList();
            int index = FindDeviceIndex(names, deviceNameFragment);
            if (index < 0) throw new InvalidOperationException(
                $"'{deviceNameFragment}' を含む出力デバイスが見つかりません。\n利用可能: [{string.Join(", ", names)}]");
            _device = devices[index];
            devices.RemoveAt(index);
        }
        finally { foreach (var device in devices) device.Dispose(); }
    }

    /// <summary>
    /// アクティブな出力デバイスのフレンドリー名一覧を返す。
    /// </summary>
    public static IReadOnlyList<string> GetOutputDeviceNames()
    {
        using var enumerator = new MMDeviceEnumerator();
        var names = new List<string>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device) names.Add(device.FriendlyName);
        }
        return names;
    }

    internal static int FindDeviceIndex(IReadOnlyList<string> deviceNames, string nameFragment)
    {
        for (var i = 0; i < deviceNames.Count; i++)
        {
            if (deviceNames[i].Contains(nameFragment, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// wav バイト列を再生し、再生完了まで待機する。
    /// </summary>
    public Task PlayWavAsync(byte[] wavData, CancellationToken cancellationToken = default)
        => PlayWavAsync(wavData, onStarted: null, cancellationToken);

    /// <summary>
    /// wav バイト列を再生し、再生完了まで待機する。<paramref name="onStarted"/> は出力デバイスで
    /// 再生を開始した直後に呼ぶ (字幕・表情を実際の再生開始に合わせるため)。
    /// </summary>
    public async Task PlayWavAsync(byte[] wavData, Action? onStarted, CancellationToken cancellationToken = default)
    {
        if (wavData is null || wavData.Length == 0)
        {
            throw new ArgumentNullException(nameof(wavData), "Wav data cannot be null or empty");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_playing) throw new InvalidOperationException("音声を再生中です。");
            _playing = true;
        }
        try { await PlayCoreAsync(wavData, onStarted, cancellationToken); }
        finally
        {
            WasapiOut? outputToDispose = null;
            MeteredWaveStreamProvider? providerToCancel = null;
            bool disposeDevice = false;
            lock (_gate)
            {
                _playing = false;
                if (_disposed)
                {
                    outputToDispose = _output;
                    providerToCancel = _provider;
                    _output = null;
                    _provider = null;
                    _activeFormat = null;
                    disposeDevice = true;
                }
            }
            DisposeOutput(outputToDispose, providerToCancel);
            if (disposeDevice) _device.Dispose();
        }
    }

    private async Task PlayCoreAsync(byte[] wavData, Action? onStarted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (format, samples) = MeteredWaveStreamProvider.DecodeWavSamples(wavData);
        var provider = EnsureOutput(format);
        await provider.Enqueue(samples, onStarted, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private MeteredWaveStreamProvider EnsureOutput(WaveFormat format)
    {
        WasapiOut? oldOutput = null;
        MeteredWaveStreamProvider? oldProvider = null;
        MeteredWaveStreamProvider provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_output is not null && _provider is not null &&
                _activeFormat is not null &&
                _activeFormat.SampleRate == format.SampleRate &&
                _activeFormat.Channels == format.Channels &&
                _output.PlaybackState == PlaybackState.Playing)
            {
                return _provider;
            }

            oldOutput = _output;
            oldProvider = _provider;
            _output = null;
            _provider = null;
            _activeFormat = null;

            provider = new MeteredWaveStreamProvider(format, _onLevel);
            var output = new WasapiOut(_device, AudioClientShareMode.Shared, false, _latencyMs);
            output.PlaybackStopped += (_, e) => OnOutputStopped(output, provider, e.Exception);
            try
            {
                output.Init(provider);
                output.Play();
            }
            catch
            {
                output.Dispose();
                provider.CancelAll();
                throw;
            }

            _output = output;
            _provider = provider;
            _activeFormat = format;
        }
        DisposeOutput(oldOutput, oldProvider);
        return provider;
    }

    private void OnOutputStopped(WasapiOut output, MeteredWaveStreamProvider provider, Exception? error)
    {
        bool detached = false;
        lock (_gate)
        {
            if (ReferenceEquals(_output, output))
            {
                _output = null;
                _provider = null;
                _activeFormat = null;
                detached = true;
            }
        }
        if (error is not null)
        {
            provider.FailAll(error);
        }
        else if (detached)
        {
            provider.FailAll(new InvalidOperationException("音声出力デバイスが予期せず停止しました。"));
        }
        if (detached)
        {
            try { output.Dispose(); } catch { }
        }
    }

    private static void DisposeOutput(WasapiOut? output, MeteredWaveStreamProvider? provider)
    {
        provider?.CancelAll();
        if (output is not null)
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        WasapiOut? outputToDispose = null;
        MeteredWaveStreamProvider? providerToCancel = null;
        bool disposeDevice = false;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_playing)
            {
                outputToDispose = _output;
                providerToCancel = _provider;
                _output = null;
                _provider = null;
                _activeFormat = null;
                disposeDevice = true;
            }
        }
        DisposeOutput(outputToDispose, providerToCancel);
        if (disposeDevice) _device.Dispose();
        GC.SuppressFinalize(this);
    }
}
