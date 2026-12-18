using Xunit;

namespace Medoz.Studio.Tests;

public sealed class FarmGameTests
{
    [Theory]
    [InlineData("https://example.org")]
    [InlineData("http://127.0.0.1@example.org/")]
    [InlineData("http://example.org:50021")]
    public void RejectExternalSpeechEndpoint(string url)
    {
        Assert.Throws<LiveHosting.LiveSessionHostException>(() => FarmGame.LocalSynthesizer(url));
    }

    [Fact]
    public void FarmAiGetsProgressAndRecipeWithoutScriptedLines()
    {
        var state = new FarmState(5, 3, 1);
        Assert.Contains("残り10個", state.Snapshot().Description);
        Assert.DoesNotContain(state.Line, state.Snapshot().Description);
        Assert.Contains("プリンを選んで完成", new FarmState(13, 4095, 1, "pudding").Snapshot().Description);
        var check = new FarmState(1, 1, 0).Snapshot().AcceptCommentary!;
        Assert.True(check("一個目を収穫！あと１１個だね。"));
        Assert.True(check("全部で12個集めるよ！今1個目。"));
        Assert.True(check("全12個中1個とれたね。"));
        Assert.False(check("全部で15個集めるよ！"));
        Assert.False(check("12個集めたんだね!"));
        Assert.False(check("十二個も収穫したよ。"));
        Assert.False(check("あと一個だね！"));
    }

    [Theory]
    [InlineData("soup", "スープ")]
    [InlineData("pudding", "プリン")]
    public void HarvestAndCook(string dish, string name)
    {
        var state = new FarmState();
        for (int i = 0; i < 12; i++)
        {
            Assert.Null(state.Play(dish, null));
            state = Assert.IsType<FarmState>(state.Play("pick", i));
            Assert.Equal(i + 1, state.Count);
            Assert.Null(state.Play("pick", i));
            if (i == 5) Assert.Contains("半分", state.Line);
        }
        Assert.Contains("どっち", state.Line);
        var cooked = Assert.IsType<FarmState>(state.Play(dish, null));
        Assert.Contains(name, cooked.Line);
        Assert.Null(cooked.Play("soup", null));
        Assert.Null(cooked.Play("pudding", null));
        Assert.Equal(new FarmState(14), cooked.Play("reset", null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(12)]
    [InlineData(32)]
    public void RejectInvalidTileAndArbitrarySpeech(int? tile)
    {
        var state = new FarmState();
        Assert.Null(state.Play("pick", tile));
        Assert.Null(state.Play("任意の文字列", 0));
    }

    [Fact]
    public void VaryOpeningRemovesRepeatedShortOpeningRegardlessOfPersona()
    {
        var history = new[] { new MultiLLMClient.ChatMessage("assistant", "わあ、おおきなかぼちゃ！") };
        Assert.Equal("またみつけたね！", Unified.FarmAiClient.VaryOpening("わあ、またみつけたね！", history));
        Assert.Equal("おっ、あたらしい発見！", Unified.FarmAiClient.VaryOpening("おっ、あたらしい発見！", history));
    }
}
