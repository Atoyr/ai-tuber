using System.Text.Encodings.Web;
using System.Text.Json;
using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.StageCheck;
using Medoz.Voicevox;

// StageCheck: 配信最終段 (VB-CABLE → PuruPuruPNGTuber → OBS) を人の目・耳の代わりに確認するローカル専用ツール
// (docs/e2e-test-architecture.md)。外部投稿・配信開始はしない。出力は artifacts/stagecheck/<日時>/ (gitignore 済み)。
// exit code: 0 = 成功/合格、1 = 判定が不合格、2 = 引数・環境の不備 (デバイス/ウィンドウ未発見、VOICEVOX 未起動など)

StageCheckOptions options;
try
{
    options = StageCheckOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(StageCheckOptions.Usage);
    return 2;
}

if (options.Command == StageCommand.Help)
{
    Console.WriteLine(StageCheckOptions.Usage);
    return 0;
}

var json = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    using var speechLock = options.Command is StageCommand.Audio or StageCommand.Lipsync
        ? SpeechResourceLock.TryAcquire(SpeechResourceLock.DefaultPath(AppConfig.LoadFromEnvironment().DataDir), "StageCheck", out _) : null;
    if (options.Command is StageCommand.Audio or StageCommand.Lipsync && speechLock is null)
        throw new InvalidOperationException("他の Live / Studio / 実況が音声を使用中です。停止後に検証してください。");
    switch (options.Command)
    {
        case StageCommand.ListWindows:
            foreach (string title in WindowCapture.GetVisibleWindowTitles())
            {
                Console.WriteLine(title);
            }
            return 0;

        case StageCommand.Snapshot:
        {
            string dir = PrepareOutput();
            var files = new List<object>();
            int index = 1;
            foreach (string fragment in options.Windows)
            {
                var capture = CreateCapture(fragment);
                using var owned = capture as IDisposable;
                string name = StageCheckOptions.FrameName("window", index++);
                await StageArtifacts.WriteAsync(Path.Combine(dir, name), capture.CaptureJpeg(), cts.Token);
                files.Add(new { window = fragment, file = name });
            }
            return WriteReport(dir, new { mode = "snapshot", captureMethod = options.CaptureMethod, frames = files }, pass: true);
        }

        case StageCommand.Screen:
        {
            string dir = PrepareOutput();
            await StageArtifacts.WriteAsync(Path.Combine(dir, "screen.jpg"), Frames.CaptureScreenJpeg(), cts.Token);
            return WriteReport(dir, new { mode = "screen", frames = new[] { "screen.jpg" } }, pass: true);
        }

        case StageCommand.Lipsync:
            return await LipsyncAsync();

        case StageCommand.Audio:
            return await AudioAsync();
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("中断しました");
    return 2;
}
catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or NotSupportedException or ArgumentException)
{
    // デバイス/ウィンドウ未発見は候補一覧付きのメッセージ (AudioPlayer / WindowFinder と同じ UX)
    Console.Error.WriteLine($"[error] {ex.Message}");
    return 2;
}
return 2;

string PrepareOutput()
{
    string dir = options.ResolveOutputDir(DateTimeOffset.Now);
    if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
        throw new IOException("出力先が空ではありません。新しいディレクトリを指定してください。");
    Directory.CreateDirectory(dir);
    return dir;
}

IWindowCapture CreateCapture(string fragment)
    => WindowCaptureFactory.Create(options.CaptureMethod, fragment, 800);

int WriteReport(string dir, object report, bool pass)
{
    string path = Path.Combine(dir, "report.json");
    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        JsonSerializer.Serialize(output, report, json);
    Console.WriteLine($"{(pass ? "PASS" : "FAIL")}: {path}");
    return pass ? 0 : 1;
}

async Task<byte[]> SynthesizeAsync()
    => await new VoicevoxClient(options.VoicevoxUrl).SynthesizeAsync(options.Text, options.SpeakerId, cts.Token);

// 口パク: 無音で N フレーム → 発話しながら N フレーム → 連続フレーム差分を比較
async Task<int> LipsyncAsync()
{
    string fragment = options.Windows[0];
    var capture = CreateCapture(fragment);
    using var ownedCapture = capture as IDisposable;
    byte[] wav = await SynthesizeAsync(); // 先に合成して、無音区間の後すぐ再生できるようにする
    string dir = PrepareOutput();

    var silentNames = new List<string>();
    var silentGray = new List<byte[]>();
    for (int i = 1; i <= options.Frames; i++)
    {
        byte[] jpeg = capture.CaptureJpeg();
        string name = StageCheckOptions.FrameName("silent", i);
        await StageArtifacts.WriteAsync(Path.Combine(dir, name), jpeg, cts.Token);
        silentNames.Add(name);
        silentGray.Add(Frames.ToGray(jpeg, region: options.Region));
        await Task.Delay(options.IntervalMs, cts.Token);
    }

    using var player = new AudioPlayer(options.Device);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
    playbackCts.CancelAfter(TimeSpan.FromSeconds(90));
    Task play = player.PlayWavAsync(wav, () => started.TrySetResult(), playbackCts.Token);
    await StageArtifacts.WaitForPlaybackAsync(play, started.Task, playbackCts.Token);

    var speakingNames = new List<string>();
    var speakingGray = new List<byte[]>();
    for (int i = 1; i <= options.Frames && !play.IsCompleted; i++)
    {
        byte[] jpeg = capture.CaptureJpeg();
        string name = StageCheckOptions.FrameName("speaking", i);
        await StageArtifacts.WriteAsync(Path.Combine(dir, name), jpeg, cts.Token);
        speakingNames.Add(name);
        speakingGray.Add(Frames.ToGray(jpeg, region: options.Region));
        await Task.Delay(options.IntervalMs, cts.Token);
    }
    await play;

    var verdict = StageArtifacts.JudgeComplete(silentGray, speakingGray, options.Frames);
    Console.WriteLine($"無音時 {verdict.SilentMeanDiff:0.00} / 発話時 {verdict.SpeakingMeanDiff:0.00} / {verdict.Reason}");
    return WriteReport(dir, new
    {
        mode = "lipsync",
        window = fragment,
        captureMethod = options.CaptureMethod,
        device = player.DeviceName,
        text = options.Text,
        intervalMs = options.IntervalMs,
        region = options.Region?.ToString(), // null = 画像全体 (口以外の動きも数える)
        silentMeanDiff = verdict.SilentMeanDiff,
        speakingMeanDiff = verdict.SpeakingMeanDiff,
        ratio = verdict.Ratio,
        pass = verdict.Pass,
        reason = verdict.Reason,
        playbackStarted = started.Task.IsCompleted,
        frames = new { silent = silentNames, speaking = speakingNames },
    }, verdict.Pass);
}

// 音声経路: ループバック録音で無音時ノイズ → 再生中の RMS を測る (録音データは保存しない)
async Task<int> AudioAsync()
{
    byte[] wav = await SynthesizeAsync();
    string dir = PrepareOutput();
    using var meter = new LoopbackMeter(options.Device);
    await Task.Delay(1000, cts.Token);
    double noise = meter.TakeRms();

    using var player = new AudioPlayer(options.Device);
    bool started = false;
    using var playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
    playbackCts.CancelAfter(TimeSpan.FromSeconds(90));
    await player.PlayWavAsync(wav, () => { started = true; meter.TakeRms(); }, playbackCts.Token);
    double speaking = meter.TakeRms();

    var verdict = MotionMetrics.JudgeAudio(noise, speaking);
    Console.WriteLine($"無音時 RMS {verdict.NoiseRms:0.0000} / 再生中 RMS {verdict.SpeakingRms:0.0000} / {verdict.Reason}");
    return WriteReport(dir, new
    {
        mode = "audio",
        device = meter.DeviceName,
        text = options.Text,
        noiseRms = verdict.NoiseRms,
        speakingRms = verdict.SpeakingRms,
        ratio = verdict.Ratio,
        pass = verdict.Pass && started,
        reason = started ? verdict.Reason : "再生開始の通知がありませんでした",
    }, verdict.Pass && started);
}
