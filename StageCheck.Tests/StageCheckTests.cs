using System.Drawing;
using System.Drawing.Imaging;
using Medoz.StageCheck;
using Xunit;

namespace Medoz.StageCheck.Tests;

/// <summary>StageCheck の判定ロジックと引数解析 (実機の画面・音声デバイス・VOICEVOX は使わない)。</summary>
public sealed class StageCheckTests
{
    [Fact]
    public async Task 出力は既存ファイルを上書きせず同じ時刻の既定先も分ける()
    {
        string dir = Path.Combine(Path.GetTempPath(), "stage-artifact-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "report.json");
            await StageArtifacts.WriteAsync(path, [1, 2]);
            await Assert.ThrowsAsync<IOException>(() => StageArtifacts.WriteAsync(path, [3]));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
            var o = new StageCheckOptions(); var now = DateTimeOffset.Now;
            Assert.NotEqual(o.ResolveOutputDir(now), o.ResolveOutputDir(now));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task 再生開始の無い終了や失敗を開始済みとみなさない()
    {
        var neverStarted = new TaskCompletionSource();
        await Assert.ThrowsAsync<InvalidOperationException>(() => StageArtifacts.WaitForPlaybackAsync(Task.CompletedTask, neverStarted.Task));
        await Assert.ThrowsAsync<IOException>(() => StageArtifacts.WaitForPlaybackAsync(Task.FromException(new IOException()), neverStarted.Task));
        await StageArtifacts.WaitForPlaybackAsync(Task.CompletedTask, Task.CompletedTask);
    }

    [Fact]
    public void 一部だけ撮影できた口パクや非数の音量は合格にしない()
    {
        Assert.False(StageArtifacts.JudgeComplete([[0], [0], [0]], [[0], [255]], 3).Pass);
        Assert.True(StageArtifacts.JudgeComplete([[0], [0], [0]], [[0], [255], [0]], 3).Pass);
        Assert.False(MotionMetrics.JudgeAudio(0, double.NaN).Pass);
        Assert.False(MotionMetrics.JudgeAudio(double.NegativeInfinity, 1).Pass);
        Assert.False(MotionMetrics.Judge([0], [double.PositiveInfinity]).Pass);
    }

    [Fact]
    public void 平均絶対差は同じ大きさのフレームだけを比較する()
    {
        Assert.Equal(0, MotionMetrics.MeanAbsDiff([10, 20], [10, 20]));
        Assert.Equal(15, MotionMetrics.MeanAbsDiff([0, 30], [30, 0]) / 2);
        Assert.Throws<ArgumentException>(() => MotionMetrics.MeanAbsDiff([1], [1, 2]));
        Assert.Equal([5.0, 5.0], MotionMetrics.ConsecutiveDiffs([[0], [5], [0]]));
    }

    [Fact]
    public void 口パク判定は発話時の変化が無音時の3倍超かつ下限以上で合格()
    {
        Assert.True(MotionMetrics.Judge([0.4, 0.5], [6.0, 7.0]).Pass);
        Assert.False(MotionMetrics.Judge([2.0, 2.0], [5.0, 5.0]).Pass);      // 無音時も動いている (3倍未満)
        Assert.False(MotionMetrics.Judge([0.0, 0.0], [0.5, 0.5]).Pass);      // 変化が小さすぎる
        Assert.True(MotionMetrics.Judge([0.0, 0.0], [2.0, 2.0]).Pass);       // 無音時が完全に静止
        Assert.False(MotionMetrics.Judge([], [6.0]).Pass);                   // 測れないものは合格にしない
    }

    [Fact]
    public void 音声判定はノイズより十分大きい再生音で合格()
    {
        Assert.True(MotionMetrics.JudgeAudio(0.001, 0.1).Pass);
        Assert.False(MotionMetrics.JudgeAudio(0.05, 0.1).Pass);   // 他の音が鳴っている
        Assert.False(MotionMetrics.JudgeAudio(0, 0.001).Pass);    // 再生音が届いていない
        Assert.True(MotionMetrics.JudgeAudio(0, 0.05).Pass);      // 無音時にデータが来なかった (WASAPI)
        Assert.Equal(0.5, MotionMetrics.Rms([0.5f, -0.5f]), 6);
    }

    [Fact]
    public void 録音バッファはfloat32とPCM16を変換し_それ以外は拒否する()
    {
        byte[] f = BitConverter.GetBytes(0.25f).Concat(BitConverter.GetBytes(-0.5f)).ToArray();
        Assert.Equal([0.25f, -0.5f], MotionMetrics.ToFloatSamples(f, f.Length, isFloat: true, 32));
        byte[] pcm = BitConverter.GetBytes((short)16384);
        Assert.Equal(0.5f, MotionMetrics.ToFloatSamples(pcm, pcm.Length, isFloat: false, 16)[0]);
        Assert.Throws<NotSupportedException>(() => MotionMetrics.ToFloatSamples(pcm, 2, isFloat: false, 24));
    }

    [Fact]
    public void 引数解析_コマンドと値と環境変数()
    {
        var env = new Dictionary<string, string?> { ["VOICEVOX_URL"] = "http://127.0.0.1:1", ["VOICEVOX_SPEAKER_ID"] = "8" };
        var o = StageCheckOptions.Parse(["--lipsync", "PuruPuru", "--text", "テスト", "--frames", "4", "--device", "CABLE"], k => env.GetValueOrDefault(k));
        Assert.Equal(StageCommand.Lipsync, o.Command);
        Assert.Equal(["PuruPuru"], o.Windows);
        Assert.Equal(("テスト", 4, "CABLE", 8, "http://127.0.0.1:1"), (o.Text, o.Frames, o.Device, o.SpeakerId, o.VoicevoxUrl));

        var snap = StageCheckOptions.Parse(["--snapshot", "OBS", "PuruPuru"], _ => null);
        Assert.Equal(["OBS", "PuruPuru"], snap.Windows);
        Assert.Equal(StageCommand.Help, StageCheckOptions.Parse([], _ => null).Command);
        Assert.StartsWith(Path.Combine("artifacts", "stagecheck"), snap.ResolveOutputDir(DateTimeOffset.Now));
    }

    [Theory]
    [InlineData("--snapshot")]
    [InlineData("--lipsync")]
    [InlineData("--audio", "--screen")]
    [InlineData("--frames", "0")]
    [InlineData("--unknown")]
    [InlineData("--audio", "--text", "")]
    public void 不正な引数は利用者向けのメッセージで拒否する(params string[] args)
        => Assert.Throws<ArgumentException>(() => StageCheckOptions.Parse(args, _ => null));

    [Fact]
    public void JPEGを縮小グレースケールにして差分を測れる()
    {
        byte[] black = Jpeg(Color.Black), white = Jpeg(Color.White);
        byte[] a = Frames.ToGray(black), b = Frames.ToGray(white);
        Assert.Equal(64 * 32, a.Length); // 128x64 → 幅64・アスペクト比維持
        Assert.True(MotionMetrics.MeanAbsDiff(a, b) > 200);
        Assert.True(MotionMetrics.MeanAbsDiff(a, Frames.ToGray(black)) < 1);
    }

    [Theory]
    [InlineData("0.4,0.5,0.2")]
    [InlineData("a,0,0.1,0.1")]
    [InlineData("0.9,0,0.2,0.1")]
    [InlineData("0,0,0,0.1")]
    [InlineData("-0.1,0,0.5,0.5")]
    [InlineData("NaN,0,0.5,0.5")]
    public void 画像外や不正な領域指定を拒否する(string region)
        => Assert.Throws<ArgumentException>(() => StageCheckOptions.Parse(["--lipsync", "Puru", "--region", region], _ => null));

    [Fact]
    public void 領域指定は口パクだけで使え画像内のピクセルに収まる()
    {
        var o = StageCheckOptions.Parse(["--lipsync", "Puru", "--region", "0.4,0.5,0.2,0.15"], _ => null);
        Assert.Equal(new CaptureRegion(0.4, 0.5, 0.2, 0.15), o.Region);
        Assert.Throws<ArgumentException>(() => StageCheckOptions.Parse(["--audio", "--region", "0,0,1,1"], _ => null));
        Assert.Null(StageCheckOptions.Parse(["--lipsync", "Puru"], _ => null).Region);
        Assert.Equal((0, 0, 1, 1), new CaptureRegion(0, 0, 0.001, 0.001).ToPixels(100, 100));
        Assert.Equal((99, 99, 1, 1), new CaptureRegion(0.999, 0.999, 0.001, 0.001).ToPixels(100, 100));
        Assert.Equal((0, 0, 100, 50), new CaptureRegion(0, 0, 1, 1).ToPixels(100, 50));
    }

    [Fact]
    public void 領域外の動きは口パクの差分に数えない()
    {
        byte[] still = Jpeg(Color.Black), leftMoved = Jpeg(Color.Black, new Rectangle(0, 0, 64, 64));
        var right = new CaptureRegion(0.5, 0, 0.5, 1);
        var left = new CaptureRegion(0, 0, 0.5, 1);
        Assert.True(MotionMetrics.MeanAbsDiff(Frames.ToGray(still), Frames.ToGray(leftMoved)) > 50); // 全体では動きとして数える
        Assert.True(MotionMetrics.MeanAbsDiff(Frames.ToGray(still, region: right), Frames.ToGray(leftMoved, region: right)) < 5);
        Assert.True(MotionMetrics.MeanAbsDiff(Frames.ToGray(still, region: left), Frames.ToGray(leftMoved, region: left)) > 200);
    }

    private static byte[] Jpeg(Color color, Rectangle? white = null)
    {
        using var bitmap = new Bitmap(128, 64);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(color);
            if (white is { } r) g.FillRectangle(Brushes.White, r);
        }
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Jpeg);
        return ms.ToArray();
    }
}
