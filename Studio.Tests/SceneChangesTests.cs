using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using Medoz.MultiLLMClient;
using Medoz.Studio.Commentary;
using Xunit;

namespace Medoz.Studio.Tests;

public class SceneChangesTests
{
    private static SceneSample Frame(int tick, int changed = 0, int width = 448) =>
        new(TimeSpan.FromMilliseconds(tick * 500), [(byte)tick], new Size(width, 240),
            Enumerable.Range(0, 48 * 27).Select(i => i * 37 % 100 < changed ? Color.Red : Color.Blue).ToArray());

    private static int[] Ticks(SceneSequence s) =>
        s.Images.Select(i => (int)Convert.FromBase64String(i.Image.Base64Data)[0]).ToArray();

    [Fact]
    public void StaticSceneDoesNotRepeatAndBufferIsBounded()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i < 200; i++)
        {
            scenes.Add(Frame(i));
            var turn = scenes.Select(30);
            if (i == 2) Assert.Equal(new[] { 0, 1, 2 }, Ticks(turn!));
            else Assert.Null(turn);
        }
        Assert.Equal(21, scenes.Count);
    }

    [Fact]
    public void FastChangeIncludesBeforePeakAndAfterOnceEvenWhenSceneReverts()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i <= 24; i++)
        {
            scenes.Add(Frame(i, i == 24 ? 60 : 0));
            if (i == 2) Assert.NotNull(scenes.Select(30));
            else Assert.Null(scenes.Select(30));
        }
        scenes.Add(Frame(25));
        var turn = scenes.Select(30)!;
        Assert.Equal(new[] { 21, 24, 25 }, Ticks(turn));
        Assert.Equal(.6, turn.Change, 2);
        Assert.Equal(new[] { -2d, -.5, 0 }, turn.Images.Select(f => f.Offset.TotalSeconds));
        scenes.Add(Frame(26, 100));
        Assert.Null(scenes.Select(30));
    }

    [Fact]
    public void SlowBackgroundMotionBehindFixedMenuIsIgnored()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i <= 64; i++)
        {
            var frame = Frame(i);
            if (i >= 10) Array.Fill(frame.Pixels, Color.Red, 0, 48 * 4);
            scenes.Add(frame);
            if (i == 2) Assert.NotNull(scenes.Select(30));
            else Assert.Null(scenes.Select(30));
        }
    }

    [Fact]
    public void SlowDriftWaitsForIntervalAndFailureAllowsRetry()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i <= 62; i++)
        {
            scenes.Add(Frame(i, Math.Min(15, i / 3)));
            var turn = scenes.Select(30);
            if (i == 2) Assert.NotNull(turn);
            else if (i == 62) Assert.Equal(new[] { 42, 52, 62 }, Ticks(turn!));
            else Assert.Null(turn);
        }
        scenes.RetryAfterInterval();
        for (int i = 63; i <= 122; i++) scenes.Add(Frame(i, 15));
        Assert.NotNull(scenes.Select(30));
    }

    [Fact]
    public void StaleEventsResizesAndGapsDoNotMixScenes()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i <= 35; i++)
        {
            scenes.Add(Frame(i, i == 20 ? 90 : 0));
            if (i == 2) Assert.NotNull(scenes.Select(30));
        }
        Assert.Null(scenes.Select(30));
        scenes.Add(Frame(36, width: 300));
        Assert.Equal(1, scenes.Count);
        scenes.Add(Frame(45, width: 300));
        scenes.Add(Frame(46, width: 300));
        Assert.Null(scenes.Select(30));
        scenes.Add(Frame(47, width: 300));
        Assert.Equal(new[] { 45, 46, 47 }, Ticks(scenes.Select(30)!));
    }

    [Fact]
    public void ThumbnailSuppressesHudAndDetectsSceneColors()
    {
        static SceneSample Make(Color background, Color hud)
        {
            using var b = new Bitmap(448, 240);
            using (var g = Graphics.FromImage(b))
            {
                g.Clear(background);
                using var brush = new SolidBrush(hud);
                g.FillRectangle(brush, 0, 222, 448, 18);
            }
            using var jpeg = new MemoryStream();
            b.Save(jpeg, ImageFormat.Jpeg);
            return SceneSample.Decode(TimeSpan.Zero, jpeg.ToArray());
        }
        var baseline = Make(Color.Blue, Color.Black);
        Assert.True(baseline.Difference(Make(Color.Blue, Color.White)) < .08);
        Assert.True(baseline.Difference(Make(Color.Red, Color.Black)) > .9);
    }

    [Fact]
    public async Task ThreeImagesInOneLoopbackRequestWithTimingAndNoCloudFallback()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i < 3; i++) scenes.Add(Frame(i));
        var frames = scenes.Select(30)!.Images;
        using var request = LocalVisionClient.CreateRequest("test", "persona", frames, "history", 128);
        Assert.Equal("http://127.0.0.1:5118/v1/chat/completions", request.RequestUri!.AbsoluteUri);
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        var parts = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(7, parts.GetArrayLength());
        for (int i = 0; i < 3; i++)
        {
            Assert.Contains(i == 2 ? "現在" : "秒前", parts[i * 2].GetProperty("text").GetString());
            Assert.Equal("data:image/jpeg;base64," + frames[i].Image.Base64Data,
                parts[i * 2 + 1].GetProperty("image_url").GetProperty("url").GetString());
        }
        Assert.Contains("history", parts[6].GetProperty("text").GetString());
        Assert.Throws<ArgumentException>(() => LocalVisionClient.CreateRequest("test", "", [frames[1], frames[0], frames[2]], "", 100));
    }

    [Fact]
    public void ShortIntervalRespectedForFastChangeCooldown()
    {
        var scenes = new SceneChanges();
        for (int i = 0; i <= 11; i++)
        {
            scenes.Add(Frame(i, i == 11 ? 70 : 0));
            var turn = scenes.Select(5);
            if (i == 2) Assert.NotNull(turn);
            else Assert.Null(turn);
        }
        // Tick 12 is 5.0s after tick 2 (>= intervalSeconds 5s, well under 10s), confirming the peak at tick 11.
        scenes.Add(Frame(12));
        var next = scenes.Select(5);
        Assert.NotNull(next);
        Assert.Equal("変化", next!.Reason);
    }

    [Fact]
    public void DeferredJpegEncodingOnlyEncodesSelectedThreeFrames()
    {
        int encodeCalls = 0;
        var scenes = new SceneChanges();
        var staticPixels = Enumerable.Repeat(Color.Blue, 48 * 27).ToArray();
        for (int i = 0; i < 20; i++)
        {
            int tick = i;
            scenes.Add(new SceneSample(TimeSpan.FromMilliseconds(tick * 500), () =>
            {
                Interlocked.Increment(ref encodeCalls);
                return [(byte)tick];
            }, new Size(448, 240), staticPixels));
            var turn = scenes.Select(30);
            if (i == 2) Assert.NotNull(turn);
            else Assert.Null(turn);
        }
        // Only the 3 frames picked on tick 2 are encoded; the remaining 17 frames never encode JPEG.
        Assert.Equal(3, encodeCalls);
    }
}
