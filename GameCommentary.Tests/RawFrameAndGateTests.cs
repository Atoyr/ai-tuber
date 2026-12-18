using System.Drawing;
using Medoz.GameCommentary;

namespace Medoz.GameCommentary.Tests;

public class RawFrameAndGateTests
{
    private static RawFrame MakeSolid(int w, int h, Color bg, Color? hud = null)
    {
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            Color c = hud is { } hColor && y >= (int)(h * 0.88) ? hColor : bg;
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 4;
                pixels[off] = c.B;
                pixels[off + 1] = c.G;
                pixels[off + 2] = c.R;
                pixels[off + 3] = 255;
            }
        }
        return RawFrame.FromFullBgra(w, h, pixels, maxWidth: 448);
    }

    [Fact]
    public void RawFrame_Downscales_ExtractsHudCroppedThumbnail_AndEncodesValidJpeg()
    {
        var frameA = MakeSolid(896, 480, Color.Blue, Color.Black);
        var frameHudOnly = MakeSolid(896, 480, Color.Blue, Color.White);
        var frameChanged = MakeSolid(896, 480, Color.Red, Color.Black);

        Assert.Equal(448, frameA.Width);
        Assert.Equal(240, frameA.Height);

        var thumbA = frameA.ExtractThumbnail();
        var thumbHud = frameHudOnly.ExtractThumbnail();
        var thumbChanged = frameChanged.ExtractThumbnail();

        Assert.True(RawFrame.Difference(thumbA, thumbHud) < 0.01);
        Assert.True(RawFrame.Difference(thumbA, thumbChanged) > 0.99);

        byte[] jpeg = frameA.EncodeJpeg();
        Assert.True(jpeg.Length > 100);
        Assert.Equal(0xFF, jpeg[0]);
        Assert.Equal(0xD8, jpeg[1]);
    }

    [Fact]
    public void ScreenChangeGate_SkipsStaticFramesAndPassesChangedFrames()
    {
        var gate = new ScreenChangeGate(minChangeRatio: 0.05);
        var blue1 = MakeSolid(448, 240, Color.Blue, Color.Black);
        var blue2 = MakeSolid(448, 240, Color.Blue, Color.White); // HUD-only change
        var red = MakeSolid(448, 240, Color.Red, Color.Black);

        Assert.True(gate.ShouldEmit(blue1));   // 初回は通過
        Assert.False(gate.ShouldEmit(blue2));  // 静止画＋HUD変化のみはスキップ
        Assert.True(gate.ShouldEmit(red));     // 画面変化ありで通過
        Assert.False(gate.ShouldEmit(red));    // 再び静止画はスキップ

        // テスト用ダミーバイト列 (非 JPEG) でも例外を投げず通過する
        Assert.True(gate.ShouldEmitJpeg([0xFF, 0xD8]));
    }
}
