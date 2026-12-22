using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Medoz.GameCommentary;

/// <summary>
/// 縮小済み BGRA 生ピクセルを保持するフレーム。
/// 変化検知サムネイル (48x27) を JPEG エンコード無しで直接生成し、
/// LLM へ実際に送るフレームだけを遅延 JPEG エンコードする。
/// </summary>
public sealed record RawFrame(int SourceWidth, int SourceHeight, int Width, int Height, byte[] BgraPixels)
{
    public const int ThumbnailWidth = 48;
    public const int ThumbnailHeight = 27;

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>フルサイズ BGRA バッファを maxWidth に合わせて縮小した <see cref="RawFrame"/> を生成する。</summary>
    public static RawFrame FromFullBgra(int srcWidth, int srcHeight, byte[] srcBgra, int maxWidth)
    {
        (int dstW, int dstH) = ImageScaling.FitWidth(srcWidth, srcHeight, maxWidth);
        if (dstW == srcWidth && dstH == srcHeight)
        {
            return new RawFrame(srcWidth, srcHeight, dstW, dstH, srcBgra);
        }

        var dst = new byte[dstW * dstH * 4];
        int srcStride = srcWidth * 4;
        for (int y = 0; y < dstH; y++)
        {
            int sy = (int)((y + 0.5) * srcHeight / dstH);
            if (sy >= srcHeight) sy = srcHeight - 1;
            int srcRow = sy * srcStride;
            int dstRow = y * dstW * 4;
            for (int x = 0; x < dstW; x++)
            {
                int sx = (int)((x + 0.5) * srcWidth / dstW);
                if (sx >= srcWidth) sx = srcWidth - 1;
                int s = srcRow + sx * 4;
                int d = dstRow + x * 4;
                dst[d] = srcBgra[s];
                dst[d + 1] = srcBgra[s + 1];
                dst[d + 2] = srcBgra[s + 2];
                dst[d + 3] = 255;
            }
        }
        return new RawFrame(srcWidth, srcHeight, dstW, dstH, dst);
    }

    /// <summary>
    /// 画面端のタイトルバーと常時表示 HUD (左右各5%、上8%、下15%) を除いた 48x27 サムネイルを生ピクセルから直接抽出する。
    /// GDI+ Bitmap の生成も JPEG デコードも行わない。
    /// </summary>
    public Color[] ExtractThumbnail()
    {
        var pixels = new Color[ThumbnailWidth * ThumbnailHeight];
        double cropX = Width * 0.05;
        double cropY = Height * 0.08;
        double cropW = Math.Max(1.0, Width * 0.90);
        double cropH = Math.Max(1.0, Height * 0.77);
        int stride = Width * 4;

        for (int ty = 0; ty < ThumbnailHeight; ty++)
        {
            int sy = Math.Clamp((int)(cropY + (ty + 0.5) * cropH / ThumbnailHeight), 0, Height - 1);
            int row = sy * stride;
            int dst = ty * ThumbnailWidth;
            for (int tx = 0; tx < ThumbnailWidth; tx++)
            {
                int sx = Math.Clamp((int)(cropX + (tx + 0.5) * cropW / ThumbnailWidth), 0, Width - 1);
                int off = row + sx * 4;
                pixels[dst + tx] = Color.FromArgb(255, BgraPixels[off + 2], BgraPixels[off + 1], BgraPixels[off]);
            }
        }
        return pixels;
    }

    /// <summary>2枚の 48x27 サムネイル間で大きく色が変化した画素の割合 (0..1) を返す。</summary>
    public static double Difference(Color[] a, Color[] b, bool centerOnly = false)
    {
        int dx = centerOnly ? ThumbnailWidth / 3 : 0;
        int dy = centerOnly ? ThumbnailHeight / 3 : 0;
        int changed = 0;
        for (int y = dy; y < ThumbnailHeight - dy; y++)
        for (int x = dx; x < ThumbnailWidth - dx; x++)
        {
            int i = y * ThumbnailWidth + x;
            Color pa = a[i], pb = b[i];
            if (Math.Abs(pa.R - pb.R) + Math.Abs(pa.G - pb.G) + Math.Abs(pa.B - pb.B) >= 90)
                changed++;
        }
        return (double)changed / ((ThumbnailWidth - 2 * dx) * (ThumbnailHeight - 2 * dy));
    }

    /// <summary>必要なフレームだけを遅延 JPEG エンコードする (品質 80 既定)。</summary>
    public byte[] EncodeJpeg(long quality = 80L)
    {
        using var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        var rect = new Rectangle(0, 0, Width, Height);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int dstStride = Math.Abs(data.Stride);
            int srcStride = Width * 4;
            if (dstStride == srcStride)
            {
                Marshal.Copy(BgraPixels, 0, data.Scan0, BgraPixels.Length);
            }
            else
            {
                for (int y = 0; y < Height; y++)
                {
                    Marshal.Copy(BgraPixels, y * srcStride, data.Scan0 + y * dstStride, srcStride);
                }
            }
        }
        finally { bmp.UnlockBits(data); }

        using var ms = new MemoryStream();
        if (JpegCodec is not null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 10L, 100L));
            bmp.Save(ms, JpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }
}
