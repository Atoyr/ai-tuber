using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Medoz.GameCommentary;
using Medoz.MultiLLMClient;

namespace Medoz.Studio.Commentary;

/// <summary>画面端のタイトルバーと常時表示のHUDを除いた低解像度の色の分布。JPEG は送信対象に選ばれた時だけ遅延生成する。</summary>
internal sealed record SceneSample(TimeSpan At, Func<byte[]> EncodeJpeg, Size Size, Color[] Pixels)
{
    private const int Width = RawFrame.ThumbnailWidth, Height = RawFrame.ThumbnailHeight;

    public SceneSample(TimeSpan at, byte[] jpeg, Size size, Color[] pixels)
        : this(at, () => jpeg, size, pixels) { }

    /// <summary>生フレームから JPEG エンコード／デコードを一切行わずにサンプルを作成する。</summary>
    public static SceneSample FromRaw(TimeSpan at, RawFrame raw)
        => new(at, () => raw.EncodeJpeg(), new Size(raw.SourceWidth, raw.SourceHeight), raw.ExtractThumbnail());

    public static SceneSample Decode(TimeSpan at, byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        using var source = new Bitmap(stream);
        using var thumbnail = new Bitmap(Width, Height);
        using (var graphics = Graphics.FromImage(thumbnail))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(source, new Rectangle(0, 0, Width, Height),
                new RectangleF(source.Width * .05f, source.Height * .08f, source.Width * .9f, source.Height * .77f),
                GraphicsUnit.Pixel);
        }
        var pixels = new Color[Width * Height];
        var rect = new Rectangle(0, 0, Width, Height);
        var data = thumbnail.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var raw = new byte[stride * Height];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            for (int y = 0; y < Height; y++)
            {
                int row = y * stride;
                int dst = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int off = row + x * 4;
                    pixels[dst + x] = Color.FromArgb(raw[off + 3], raw[off + 2], raw[off + 1], raw[off]);
                }
            }
        }
        finally { thumbnail.UnlockBits(data); }
        return new(at, jpeg, source.Size, pixels);
    }

    public double Difference(SceneSample other, bool centerOnly = false)
        => RawFrame.Difference(Pixels, other.Pixels, centerOnly);
}

internal sealed record SceneSequence(string Reason, double Change, TimedImage[] Images);

/// <summary>選択ウィンドウごとに最大10秒を保持する。推論待ちのキューは作らない。</summary>
internal sealed class SceneChanges
{
    private readonly List<(SceneSample Frame, double Change)> _samples = [];
    private SceneSample? _last;
    private bool _retry;
    internal int Count => _samples.Count;

    public void Clear()
    {
        _samples.Clear();
        _last = null;
        _retry = false;
    }

    public void RetryAfterInterval() => _retry = true;

    public void Add(SceneSample frame)
    {
        if (_samples.Count > 0)
        {
            var prev = _samples[^1].Frame;
            if (prev.Size != frame.Size || frame.At <= prev.At || (frame.At - prev.At).TotalSeconds > 2)
                Clear();
        }
        double delta = _samples.Count == 0 ? 0 : frame.Difference(_samples[^1].Frame);
        _samples.Add((frame, delta));
        while (_samples.Count > 21 || (frame.At - _samples[0].Frame.At).TotalSeconds > 10)
            _samples.RemoveAt(0);
    }

    public SceneSequence? Select(double intervalSeconds)
    {
        if (_samples.Count < 3) return null;
        var now = _samples[^1].Frame;
        double elapsed = _last is null ? double.PositiveInfinity : (now.At - _last.At).TotalSeconds;
        double minCooldown = Math.Min(10, Math.Max(1, intervalSeconds));
        if (elapsed < minCooldown) return null;

        // 最後の1枚は変化後を確かめるために残す。古い変化や既に扱った場面は選ばない。
        int peak = -1;
        for (int i = _samples.Count - 2; i >= 1; i--)
        {
            var sample = _samples[i];
            if ((now.At - sample.Frame.At).TotalSeconds > 4 || (_last is not null && sample.Frame.At <= _last.At)) break;
            if (sample.Change >= .22 && (peak < 0 || sample.Change > _samples[peak].Change)) peak = i;
        }
        double drift = _last is null ? 0 : now.Difference(_last);
        if (_last is not null && peak < 0)
        {
            if (elapsed < intervalSeconds) return null;
            // 固定メニューの周囲でゆっくり流れる背景だけでは再実況しない。
            if (!_retry && (drift < .08 || now.Difference(_last, centerOnly: true) < .05)) return null;
        }

        int middle = peak >= 0 ? peak : (_samples.Count - 1) / 2;
        int before = peak >= 0 ? Math.Max(0, peak - 3) : 0;
        TimedImage Image(int i)
        {
            var frame = _samples[i].Frame;
            return new(frame.At - now.At, new("image/jpeg", Convert.ToBase64String(frame.EncodeJpeg())));
        }
        var sequence = new SceneSequence(peak >= 0 ? "変化" : _last is null ? "初回" : _retry ? "再試行" : "緩やかな変化",
            peak >= 0 ? _samples[peak].Change : drift, [Image(before), Image(middle), Image(_samples.Count - 1)]);
        // 比較用の小さなサムネイルだけを残し、生ピクセル／JPEG 参照を解放する
        _last = now with { EncodeJpeg = static () => [] };
        _retry = false;
        return sequence;
    }
}
