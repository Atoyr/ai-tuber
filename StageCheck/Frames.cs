using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Medoz.StageCheck;

/// <summary>画像の縮小・グレースケール化と、デスクトップ全体のキャプチャ。</summary>
[SupportedOSPlatform("windows")]
internal static class Frames
{
    /// <summary>JPEG を幅 width に縮小したグレースケール輝度配列にする (高さはアスペクト比を保つ)。</summary>
    public static byte[] ToGray(byte[] jpeg, int width = 64, CaptureRegion? region = null)
    {
        using var ms = new MemoryStream(jpeg);
        using var full = new Bitmap(ms);
        // 領域指定時は縮小前に切り出す (幅64に縮小してから切ると口の周りが数ピクセルしか残らない)
        using var cropped = region is null ? null : Crop(full, region);
        var source = cropped ?? full;
        int height = Math.Max(1, (int)Math.Round((double)source.Height * width / Math.Max(1, source.Width)));
        using var small = new Bitmap(source, width, height);
        var gray = new byte[width * height];
        var data = small.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[data.Stride];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                for (int x = 0; x < width; x++)
                {
                    int b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2];
                    gray[y * width + x] = (byte)((r * 299 + g * 587 + b * 114) / 1000);
                }
            }
        }
        finally
        {
            small.UnlockBits(data);
        }
        return gray;
    }

    private static Bitmap Crop(Bitmap full, CaptureRegion region)
    {
        var (x, y, w, h) = region.ToPixels(full.Width, full.Height);
        return full.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
    }

    /// <summary>
    /// 仮想デスクトップ全体 (全モニタ) を JPEG (幅 maxWidth に縮小、品質80) でキャプチャする。
    /// PrintWindow / WGC で黒くなるアプリのフォールバック。手前のウィンドウや通知も写る点に注意。
    /// </summary>
    public static byte[] CaptureScreenJpeg(int maxWidth = 1600)
    {
        int left = GetSystemMetrics(SM_XVIRTUALSCREEN), top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN), height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("画面の大きさを取得できません (対話セッション外で実行していませんか?)");
        }
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(left, top, 0, 0, new Size(width, height));
        }
        if (width <= maxWidth)
        {
            return EncodeJpeg(bitmap);
        }
        int targetHeight = Math.Max(1, (int)Math.Round((double)height * maxWidth / width));
        using var resized = new Bitmap(bitmap, maxWidth, targetHeight);
        return EncodeJpeg(resized);
    }

    private static byte[] EncodeJpeg(Bitmap bitmap)
    {
        ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
        using var ms = new MemoryStream();
        bitmap.Save(ms, codec, parameters);
        return ms.ToArray();
    }

    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
