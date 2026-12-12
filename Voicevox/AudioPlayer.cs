using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Medoz.Voicevox;

/// <summary>
/// wav バイト列を指定の出力デバイスに再生する。
/// デバイスはフレンドリー名の部分一致(大文字小文字無視)で選択する。
/// </summary>
public class AudioPlayer : IDisposable
{
    private readonly MMDevice _device;
    private readonly Action<float>? _onLevel;

    public string DeviceName => _device.FriendlyName;

    public AudioPlayer(string deviceNameFragment, Action<float>? onLevel = null)
    {
        _onLevel = onLevel;
        if (string.IsNullOrEmpty(deviceNameFragment))
        {
            throw new ArgumentNullException(nameof(deviceNameFragment), "Device name fragment cannot be null or empty");
        }

        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        var index = FindDeviceIndex(devices.Select(d => d.FriendlyName).ToList(), deviceNameFragment);
        if (index < 0)
        {
            throw new InvalidOperationException(
                $"'{deviceNameFragment}' を含む出力デバイスが見つかりません。\n" +
                $"利用可能: [{string.Join(", ", devices.Select(d => d.FriendlyName))}]");
        }
        _device = devices[index];
    }

    /// <summary>
    /// アクティブな出力デバイスのフレンドリー名一覧を返す。
    /// </summary>
    public static IReadOnlyList<string> GetOutputDeviceNames()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => d.FriendlyName)
            .ToList();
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

        using var stream = new MemoryStream(wavData);
        using var reader = new WaveFileReader(stream);
        using var output = new WasapiOut(_device, AudioClientShareMode.Shared, false, 200);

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
        Task? levelTask = _onLevel is null ? null : PlaybackLevel.RunAsync(wavData, _onLevel, levelCts.Token);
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
        _device.Dispose();
        GC.SuppressFinalize(this);
    }
}
