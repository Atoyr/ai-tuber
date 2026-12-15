using System.Globalization;

namespace Medoz.StageCheck;

/// <summary>
/// 口パク判定に使う画像内の領域 (左上 X・Y と幅・高さを画像に対する割合 0〜1 で指定)。
/// 画面全体の差分だと揺れ・まばたき・背景アニメも「動き」に数えるため、口の周りに絞って誤判定を減らす。
/// 口の位置を自動検出するものではない (運用者が silent フレームを見て指定する)。
/// </summary>
public sealed record CaptureRegion(double X, double Y, double Width, double Height)
{
    /// <summary>"x,y,w,h" (例 "0.4,0.55,0.2,0.15") を解析する。範囲外・非数・はみ出しは利用者向けの例外。</summary>
    public static CaptureRegion Parse(string value)
    {
        var parts = value.Split(',');
        if (parts.Length != 4) throw new ArgumentException($"--region は x,y,w,h (0〜1 の割合) で指定してください: {value}");
        var n = new double[4];
        for (int i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out n[i]) || !double.IsFinite(n[i]))
                throw new ArgumentException($"--region の値が数値ではありません: {value}");
        }
        var region = new CaptureRegion(n[0], n[1], n[2], n[3]);
        if (n[0] < 0 || n[1] < 0 || n[2] <= 0 || n[3] <= 0 || n[0] + n[2] > 1.0000001 || n[1] + n[3] > 1.0000001)
            throw new ArgumentException($"--region は画像内 (0〜1、x+w≤1、y+h≤1、幅と高さは正) にしてください: {value}");
        return region;
    }

    /// <summary>ピクセル矩形に変換する。最低 1x1 ピクセルで、必ず画像内に収まる。</summary>
    public (int X, int Y, int Width, int Height) ToPixels(int imageWidth, int imageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0) throw new ArgumentOutOfRangeException(nameof(imageWidth));
        int x = Math.Clamp((int)Math.Floor(X * imageWidth), 0, imageWidth - 1);
        int y = Math.Clamp((int)Math.Floor(Y * imageHeight), 0, imageHeight - 1);
        int w = Math.Clamp((int)Math.Round(Width * imageWidth), 1, imageWidth - x);
        int h = Math.Clamp((int)Math.Round(Height * imageHeight), 1, imageHeight - y);
        return (x, y, w, h);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X},{Y},{Width},{Height}");
}
