using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Medoz.GameCommentary;

/// <summary>
/// 静止画・ポーズ画面での無駄な Vision LLM 呼び出しを防ぐ軽量な変化検知ゲート。
/// 48x27 の低解像度サムネイル差分を計算し、閾値以上の変化があったフレームだけを通過させる。
/// </summary>
public sealed class ScreenChangeGate
{
    private readonly double _minChangeRatio;
    private readonly object _lock = new();
    private Color[]? _lastThumb;
    private Size _lastSize;

    /// <param name="minChangeRatio">変化ありとみなす画素割合の下限 (既定 0.03 = 3%)。</param>
    public ScreenChangeGate(double minChangeRatio = 0.03)
    {
        _minChangeRatio = Math.Clamp(minChangeRatio, 0.0, 1.0);
    }

    public void Reset()
    {
        lock (_lock)
        {
            _lastThumb = null;
            _lastSize = Size.Empty;
        }
    }

    /// <summary>生フレームを判定し、変化があれば true を返す (JPEG エンコード不要)。</summary>
    public bool ShouldEmit(RawFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Evaluate(frame.ExtractThumbnail(), new Size(frame.SourceWidth, frame.SourceHeight));
    }

    /// <summary>JPEG フレームを判定し、変化があれば true を返す (PrintWindow 等のフォールバック用)。</summary>
    public bool ShouldEmitJpeg(byte[] jpeg)
    {
        if (jpeg is null || jpeg.Length == 0) return false;
        try
        {
            var (thumb, size) = DecodeThumbnail(jpeg);
            return Evaluate(thumb, size);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            // テスト用ダミーバイト列など画像としてデコードできない場合はスキップせず通過させる
            return true;
        }
    }

    private bool Evaluate(Color[] thumb, Size size)
    {
        lock (_lock)
        {
            if (_lastThumb is null || _lastSize != size)
            {
                _lastThumb = thumb;
                _lastSize = size;
                return true;
            }
            double diff = RawFrame.Difference(thumb, _lastThumb);
            if (diff < _minChangeRatio) return false;
            _lastThumb = thumb;
            _lastSize = size;
            return true;
        }
    }

    private static (Color[] Pixels, Size Size) DecodeThumbnail(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        using var source = new Bitmap(stream);
        using var thumbnail = new Bitmap(RawFrame.ThumbnailWidth, RawFrame.ThumbnailHeight);
        using (var g = Graphics.FromImage(thumbnail))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(source, new Rectangle(0, 0, RawFrame.ThumbnailWidth, RawFrame.ThumbnailHeight),
                new RectangleF(source.Width * 0.05f, source.Height * 0.08f, source.Width * 0.90f, source.Height * 0.77f),
                GraphicsUnit.Pixel);
        }
        var pixels = new Color[RawFrame.ThumbnailWidth * RawFrame.ThumbnailHeight];
        var data = thumbnail.LockBits(new Rectangle(0, 0, RawFrame.ThumbnailWidth, RawFrame.ThumbnailHeight),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var raw = new byte[stride * RawFrame.ThumbnailHeight];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            for (int y = 0; y < RawFrame.ThumbnailHeight; y++)
            {
                int row = y * stride;
                int dst = y * RawFrame.ThumbnailWidth;
                for (int x = 0; x < RawFrame.ThumbnailWidth; x++)
                {
                    int off = row + x * 4;
                    pixels[dst + x] = Color.FromArgb(raw[off + 3], raw[off + 2], raw[off + 1], raw[off]);
                }
            }
        }
        finally { thumbnail.UnlockBits(data); }
        return (pixels, source.Size);
    }
}
