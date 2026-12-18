using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Medoz.Voicevox;

/// <summary>
/// wav バイト列を指定の出力デバイスに再生する。
/// デバイスはフレンドリー名の部分一致(大文字小文字無視)で選択する。
/// </summary>
public class AudioPlayer : IDisposable
{
    public const int DefaultLatencyMs = 60;

    private readonly MMDevice _device;
    private readonly object _gate = new();
    private bool _disposed, _playing;
    private readonly Action<float>? _onLevel;
    private readonly int _latencyMs;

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
    /// wav バイト列を再生し、再生完了まで待機する。<paramref name="onStarted"/> は出力デバイスの初期化が済み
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
            lock (_gate)
            {
                _playing = false;
                if (_disposed) _device.Dispose();
            }
        }
    }

    private async Task PlayCoreAsync(byte[] wavData, Action? onStarted, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(wavData);
        using var reader = new WaveFileReader(stream);
        using var output = new WasapiOut(_device, AudioClientShareMode.Shared, false, _latencyMs);

        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is not null)
            {
                tcs.TrySetException(e.Exception);
            }
            else
            {
                tcs.TrySetResult(null);
            }
        };

        cancellationToken.ThrowIfCancellationRequested();
        output.Init(reader);
        output.Play();
        onStarted?.Invoke();
        using var levelCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? levelTask = _onLevel is null
            ? null
            : PlaybackLevel.RunAsync(wavData, _onLevel, levelCts.Token, TimeSpan.FromMilliseconds(_latencyMs));
        try
        {
            using (cancellationToken.Register(() => output.Stop()))
            {
                await tcs.Task;
            }
        }
        finally
        {
            levelCts.Cancel();
            if (levelTask is not null)
            {
                try { await levelTask; } catch { /* 口パクの失敗で音声を止めない */ }
                try { _onLevel!(0); } catch { }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_playing) _device.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
