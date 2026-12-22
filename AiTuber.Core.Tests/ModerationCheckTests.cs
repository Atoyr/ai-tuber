using Medoz.AiTuber.Core;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>用途別審査 (ModerationFilter.Check) のテスト。拒否・判定不能は出力しない側に倒れること。</summary>
public class ModerationCheckTests
{
    private readonly ModerationFilter _filter = new(new[] { "死ね", "殺す", "http://", "@" });

    [Theory]
    [InlineData("死 ね")]              // 空白で分割
    [InlineData("死​ね")]         // ゼロ幅スペース
    [InlineData("ＨＴＴＰ：／／example")] // 全角
    [InlineData("＠someone")]          // 全角 @
    [InlineData("殺\nす")]             // 改行で分割
    public void 正規化で回避表記の禁止ワードを検出する(string text)
    {
        Assert.False(_filter.IsSafe(text));
        Assert.False(_filter.Check(text, ModerationPurpose.LiveSpeech).Allowed);
    }

    [Theory]
    [InlineData(ModerationPurpose.LiveSpeech)]
    [InlineData(ModerationPurpose.Commentary)]
    [InlineData(ModerationPurpose.Tweet)]
    [InlineData(ModerationPurpose.Blog)]
    [InlineData(ModerationPurpose.Summary)]
    [InlineData(ModerationPurpose.Reflect)]
    public void 全用途で空と長すぎる出力を拒否する(ModerationPurpose purpose)
    {
        Assert.False(_filter.Check(null, purpose).Allowed);
        Assert.False(_filter.Check("   ", purpose).Allowed);
        var tooLong = _filter.Check(new string('あ', ModerationFilter.MaxLengthFor(purpose) + 1), purpose);
        Assert.False(tooLong.Allowed);
        Assert.Contains("長すぎる", tooLong.Reason);
        Assert.True(_filter.Check("今日も配信たのしかった!", purpose).Allowed);
    }

    [Theory]
    [InlineData("連絡は taro.yamada＠example.com まで")]
    [InlineData("電話して 090-1234-5678")]
    [InlineData("番号は09012345678だよ")]
    public void 個人情報らしき文字列を拒否する(string text)
    {
        var filter = new ModerationFilter(Array.Empty<string>()); // 禁止ワードに頼らず検出できること
        var result = filter.Check(text, ModerationPurpose.Tweet);

        Assert.False(result.Allowed);
        Assert.Contains("個人情報", result.Reason);
    }

    [Fact]
    public void 拒否理由に禁止ワードを含める()
    {
        var result = _filter.Check("見て http://example.com", ModerationPurpose.Blog);

        Assert.False(result.Allowed);
        Assert.Equal("禁止ワード: http://", result.Reason);
    }

    [Fact]
    public void 数字だけのスコアは電話番号扱いしない()
    {
        Assert.True(_filter.Check("スコアは 12345678 点、残り 3-2-1!", ModerationPurpose.Commentary).Allowed);
    }

    [Theory]
    [InlineData("sk-ant-api03-synthetic-credential1234")]
    [InlineData("Ｂｅａｒｅｒ synthetic-token12345")]
    [InlineData("api_key = synthetic-value")]
    [InlineData("パスワード：synthetic-value")]
    public void CredentialsAreRejectedForEveryOutputPurpose(string text)
    {
        var filter = new ModerationFilter([]);
        foreach (var purpose in Enum.GetValues<ModerationPurpose>())
        {
            var result = filter.Check(text, purpose);
            Assert.False(result.Allowed);
            Assert.DoesNotContain(text, result.Reason);
        }
    }
    [Theory]
    [InlineData("the bearer of good news", true)]
    [InlineData("1個＠100円", true)]
    [InlineData("1個＠100円 @name", false)]
    [InlineData("死・ね", false)]
    [InlineData("シネ！", false)]
    [InlineData("お前、しねよ", false)]
    [InlineData("お前 シネ", false)]
    [InlineData("いい天気だしね！", true)]
    [InlineData("シネマを見に行こう", true)]
    [InlineData("https://example.invalid", false)]
    public void RejectsUnsafeVariantsWithoutBlockingOrdinarySpeech(string text, bool allowed)
        => Assert.Equal(allowed, _filter.Check(text, ModerationPurpose.LiveSpeech).Allowed);
}
