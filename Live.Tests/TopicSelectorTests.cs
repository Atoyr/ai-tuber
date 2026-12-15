using Medoz.Live;

namespace Medoz.Live.Tests;

public class TopicSelectorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 20, 0, 0, TimeSpan.FromHours(9));

    private static ScreenFrame Frame(string id, DateTimeOffset at) => new(id, at, new byte[] { 1 });

    [Fact]
    public void GameYieldsToQuestionsButStillGetsATurnDuringBusyChat()
    {
        var selector = new TopicSelector(new TopicSelectionOptions { MaxCommentsPerTurn = 1 }, T0);
        selector.AddComments(Enumerable.Range(0, 4).Select(i => new Comment($"viewer{i}", "質問ですか？")), T0);
        Assert.Equal(TopicKind.Paused, selector.Decide(T0, true, false, gameDue: true).Kind);
        for (int i = 0; i < 3; i++)
            Assert.Equal(TopicKind.Comments, selector.Decide(T0, false, false, gameDue: true).Kind);
        Assert.Equal(TopicKind.Game, selector.Decide(T0, false, false, gameDue: true).Kind);
        Assert.Equal(TopicKind.Comments, selector.Decide(T0, false, false).Kind);
        Assert.Equal(TopicKind.None, selector.Decide(T0, false, false).Kind);
        Assert.Equal(TopicKind.FreeTalk, selector.Decide(T0.AddMinutes(1), false, false).Kind);
    }

    [Fact]
    public void コメントがあればコメントを選び_無ければ画面_どちらも無ければフリートーク()
    {
        var selector = new TopicSelector(new TopicSelectionOptions { FreetalkAfterSec = 45 }, T0);
        selector.AddComments([new Comment("a", "こんにちは")], T0);
        selector.OfferScreen(Frame("s1", T0));

        Assert.Equal(TopicKind.Comments, selector.Decide(T0.AddSeconds(1), paused: false, screenUsable: true).Kind);
        var screen = selector.Decide(T0.AddSeconds(2), paused: false, screenUsable: true);
        Assert.Equal(TopicKind.Screen, screen.Kind);
        Assert.Equal(["s1"], screen.EventIds);
        // 同じ画面は二度実況しない。無言 45 秒以内なら何もしない
        Assert.Equal(TopicKind.None, selector.Decide(T0.AddSeconds(3), false, true).Kind);
        Assert.Equal(TopicKind.FreeTalk, selector.Decide(T0.AddSeconds(50), false, true).Kind);
    }

    [Fact]
    public void コメントが続いても一定ターンごとに画面実況が入り_どちらも飢餓にならない()
    {
        var options = new TopicSelectionOptions { ScreenAfterCommentTurns = 2, ScreenMinIntervalSec = 0, MaxCommentsPerTurn = 1 };
        var selector = new TopicSelector(options, T0);
        var kinds = new List<TopicKind>();
        for (int i = 0; i < 9; i++)
        {
            DateTimeOffset now = T0.AddSeconds(i);
            selector.AddComments([new Comment($"viewer{i}", $"コメント{i}")], now);
            selector.OfferScreen(Frame($"s{i}", now));
            kinds.Add(selector.Decide(now, false, true).Kind);
        }

        Assert.Equal(
            [TopicKind.Comments, TopicKind.Comments, TopicKind.Screen,
             TopicKind.Comments, TopicKind.Comments, TopicKind.Screen,
             TopicKind.Comments, TopicKind.Comments, TopicKind.Screen],
            kinds);
        // 画面ターンの間もコメントは捨てずに保持している (期限内)
        Assert.Equal(3, selector.Counters.Pending);
    }

    [Fact]
    public void 期限切れのコメントと画面は使わず件数を数える()
    {
        var options = new TopicSelectionOptions { CommentMaxAgeSec = 60, ScreenMaxAgeSec = 20, FreetalkEnabled = false };
        var selector = new TopicSelector(options, T0);
        selector.AddComments([new Comment("a", "古い")], T0);
        selector.OfferScreen(Frame("s1", T0));

        var decision = selector.Decide(T0.AddSeconds(61), false, true);

        Assert.Equal(TopicKind.None, decision.Kind);
        Assert.Equal(1, selector.Counters.Expired);
        Assert.Equal(1, selector.Counters.StaleScreens);
    }

    [Fact]
    public void 再接続で古い投稿時刻のコメントが届いたら投稿時刻で期限判定する()
    {
        var selector = new TopicSelector(new TopicSelectionOptions { CommentMaxAgeSec = 60, FreetalkEnabled = false }, T0);
        selector.AddComments(
        [
            new Comment("a", "切断前の投稿") { Id = "twitch:1", SentAt = T0.AddMinutes(-5) },
            new Comment("b", "今の投稿") { Id = "twitch:2", SentAt = T0 },
        ], T0);

        var decision = selector.Decide(T0.AddSeconds(1), false, false);

        Assert.Equal(["twitch:2"], decision.EventIds);
        Assert.Equal(1, selector.Counters.Expired);
    }

    [Fact]
    public void 同じIDのコメントは再接続や再試行で再送されても一度しか受け付けない()
    {
        var selector = new TopicSelector(new TopicSelectionOptions(), T0);
        var c = new Comment("a", "やあ") { Id = "youtube:x", Source = "youtube" };

        Assert.Equal(1, selector.AddComments([c], T0));
        Assert.Equal(0, selector.AddComments([c with { }], T0.AddSeconds(5)));
        Assert.Equal(1, selector.Counters.Duplicates);
        // ID の無いコメント (手動注入など) は重複判定しない
        Assert.Equal(2, selector.AddComments([new Comment("m", "同じ"), new Comment("m", "同じ")], T0));
    }

    [Fact]
    public void 連投は1ターン1件に抑え_直前に選ばれた作者より他の人を優先する()
    {
        var options = new TopicSelectionOptions { MaxCommentsPerTurn = 2, MaxPerAuthorPerTurn = 1, FirstSeenWeight = 0, QuestionWeight = 0, WaitWeightPerMinute = 0 };
        var selector = new TopicSelector(options, T0);
        selector.AddComments([new Comment("spam", "1"), new Comment("spam", "2"), new Comment("spam", "3"), new Comment("other", "hi")], T0);

        var first = selector.Decide(T0.AddSeconds(1), false, false);
        Assert.Equal(["spam", "other"], first.Comments.Select(c => c.Comment.Author));

        selector.AddComments([new Comment("third", "どうも")], T0.AddSeconds(2));
        selector.UpdateOptions(options with { MaxCommentsPerTurn = 1 });
        var second = selector.Decide(T0.AddSeconds(3), false, false);
        // spam は先に届いているが、直前に選ばれたため減点され third が選ばれる
        Assert.Equal("third", second.Comments.Single().Comment.Author);
        Assert.Equal(2, selector.Counters.Pending); // spam の残り 2 件 (期限内は保持)
    }

    [Fact]
    public void 古くから待つコメントは新しいコメントより優先される()
    {
        var options = new TopicSelectionOptions { MaxCommentsPerTurn = 1, FirstSeenWeight = 0, QuestionWeight = 1, WaitWeightPerMinute = 3 };
        var selector = new TopicSelector(options, T0);
        selector.AddComments([new Comment("old", "前から待ってる")], T0);
        selector.AddComments([new Comment("new", "質問です?")], T0.AddSeconds(50));

        var decision = selector.Decide(T0.AddSeconds(50), false, false);

        Assert.Equal("old", decision.Comments.Single().Comment.Author); // 待ち 50 秒 ≒ 2.5 点 > 質問 1 点
    }

    [Fact]
    public void 一時停止中は候補を消費せず_画面が使えないときはコメントのみで続ける()
    {
        var selector = new TopicSelector(new TopicSelectionOptions { FreetalkEnabled = false }, T0);
        selector.AddComments([new Comment("a", "hi")], T0);
        selector.OfferScreen(Frame("s1", T0));

        Assert.Equal(TopicKind.Paused, selector.Decide(T0.AddSeconds(1), paused: true, screenUsable: true).Kind);
        Assert.Equal(1, selector.Counters.Pending);
        Assert.Equal(TopicKind.Comments, selector.Decide(T0.AddSeconds(2), false, screenUsable: false).Kind);
        Assert.Equal(TopicKind.None, selector.Decide(T0.AddSeconds(3), false, screenUsable: false).Kind);
    }

    [Fact]
    public void 待ちコメントの上限を超えたら古いものから破棄する()
    {
        var selector = new TopicSelector(new TopicSelectionOptions { PendingCapacity = 3 }, T0);
        selector.AddComments(Enumerable.Range(0, 5).Select(i => new Comment($"v{i}", $"m{i}")), T0);

        Assert.Equal(3, selector.Counters.Pending);
        Assert.Equal(2, selector.Counters.Overflow);
    }
}
