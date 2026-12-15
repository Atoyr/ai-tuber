using Medoz.AiTuber.Core;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>
/// 記憶の言い換え・否定による矛盾の検出と、想起の関連度 (MemorySimilarity) のテスト。
/// 決定的な文字列処理の範囲で何を拾い、何を拾わないかを固定する (意味理解ではない)。
/// </summary>
public sealed class MemorySimilarityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aituber-similarity-" + Guid.NewGuid().ToString("N"));
    public MemorySimilarityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
    private SqliteMemoryStore Store() => new(Path.Combine(_dir, "memory.json"), "test");
    private static MemoryRecord Approve(SqliteMemoryStore store, MemoryRecord r) => store.Review(r.Id, r.Revision, r.Summary, r.Audience, r.Certainty, true);

    [Theory]
    [InlineData("ぽとふはトマトが好き", "ぽとふはトマトが嫌い")]
    [InlineData("ぽとふはトマトが好き", "ぽとふはトマトが好きではない")]
    [InlineData("ぽとふはホラーゲームが得意", "ぽとふはホラーゲームが苦手")]
    [InlineData("前回の配信でマリオカートに勝った", "前回の配信でマリオカートに負けた")]
    [InlineData("Potofu likes tomatoes", "Potofu does not like tomatoes")]
    [InlineData("Potofu likes tomatoes", "Potofu dislikes tomatoes")]
    public void 否定や反対語で極性だけが違う要約は矛盾候補(string a, string b)
    {
        Assert.Equal(MemoryRelationKind.PossibleContradiction, MemorySimilarity.Classify(a, b));
        Assert.Equal(MemoryRelationKind.PossibleContradiction, MemorySimilarity.Classify(b, a));
    }

    [Theory]
    [InlineData("ぽとふはトマトが好き", "ぽとふはトマトが大好き")]
    [InlineData("視聴者と一緒にマリオカートを遊んだ", "視聴者と一緒にマリオカートで遊んだ")]
    [InlineData("ゲーム配信で猫の話をした", "げーむ配信で猫の話をした!")]
    public void 言い換え_表記ゆれは重複候補(string a, string b)
        => Assert.Equal(MemoryRelationKind.PossibleParaphrase, MemorySimilarity.Classify(a, b));

    [Theory]
    [InlineData("ぽとふはトマトが好き", "昨日の配信でホラーゲームをした")]
    [InlineData("nebula is blue", "comet telescope review")]
    [InlineData("人が少ない朝の配信", "雑談配信で歌った")]
    [InlineData("同じ文", "同じ文")] // 完全一致は既存の重複判定が扱う
    public void 無関係または完全一致は関係なし(string a, string b)
        => Assert.Equal(MemoryRelationKind.None, MemorySimilarity.Classify(a, b));

    [Fact]
    public void 正規化はカタカナと全角英数と記号を寄せる()
    {
        Assert.Equal(MemorySimilarity.Normalize("ゲーム ＡＢＣ!"), MemorySimilarity.Normalize("げーむabc"));
        Assert.Equal("", MemorySimilarity.Normalize(null));
        Assert.True(MemorySimilarity.Normalize(new string('あ', 5000)).Length <= MemorySimilarity.MaxCompareLength);
    }

    [Fact]
    public void 事実キーなしでも矛盾候補は相手の承認を保留へ戻し_想起しない()
    {
        var store = Store();
        var liked = Approve(store, store.AddCandidate("ぽとふはトマトが好き", "s1", "e1", MemoryAudience.Live));
        Assert.Single(store.Recall(new("トマトの話", MemoryAudience.Live)));

        var disliked = store.AddCandidate("ぽとふはトマトが嫌い", "s2", "e2", MemoryAudience.Live);

        Assert.Equal("possible-contradiction", disliked.Relation);
        Assert.Equal(liked.Id, disliked.RelatedId);
        var suspended = store.ReviewList().Single(r => r.Id == liked.Id);
        Assert.Equal(MemoryStatus.Pending, suspended.Status);
        Assert.Equal(disliked.Id, suspended.RelatedId);
        Assert.Empty(store.Recall(new("トマトの話", MemoryAudience.Live))); // 確認するまで両方とも話さない

        Approve(store, disliked); // 運用者が新しい方を採用
        Assert.Equal("ぽとふはトマトが嫌い", store.Recall(new("トマトの話", MemoryAudience.Live)).Single().Summary);
    }

    [Fact]
    public void 言い換え候補は関係を示すだけで既存の承認済み記憶は変えない()
    {
        var store = Store();
        var first = Approve(store, store.AddCandidate("視聴者と一緒にマリオカートを遊んだ", "s1", "e1", MemoryAudience.Live));

        var second = store.AddCandidate("視聴者と一緒にマリオカートで遊んだ", "s2", "e2", MemoryAudience.Live);

        Assert.Equal("possible-paraphrase", second.Relation);
        Assert.Equal(first.Id, second.RelatedId);
        Assert.Equal(MemoryStatus.Pending, second.Status);
        Assert.Equal(MemoryStatus.Approved, store.ReviewList().Single(r => r.Id == first.Id).Status);
    }

    [Fact]
    public void 想起はカタカナとひらがなの表記ゆれを拾い_日本語2文字組1つだけの弱い一致は拾わない()
    {
        var store = Store();
        Approve(store, store.AddCandidate("ホラーゲームの配信で叫んだ", "s", "e1", MemoryAudience.Live));
        Approve(store, store.AddCandidate("料理の話で盛り上がった", "s", "e2", MemoryAudience.Live));

        Assert.Equal("ホラーゲームの配信で叫んだ", store.Recall(new("ほらーげーむやって", MemoryAudience.Live)).Single().Summary);
        Assert.Empty(store.Recall(new("話", MemoryAudience.Live)));        // 汎用の漢字 1 文字だけでは想起しない
        Assert.Empty(store.Recall(new("お話しよう", MemoryAudience.Live))); // 汎用語と「話し」1 組では弱すぎる
        Assert.Empty(store.Recall(new("今日も配信がんばる", MemoryAudience.Live))); // 「配信」はどの記憶にもあり得る汎用語
    }

    /// <summary>
    /// 検索精度の評価 (小さな固定データ)。各問い合わせの正解集合に対する precision / recall を計測し、
    /// 話題が無関係な問い合わせでは何も返さないことを確認する。数値は回帰の基準で、実配信の精度を示すものではない。
    /// </summary>
    [Fact]
    public void 固定データでの想起の精度評価()
    {
        var store = Store();
        var corpus = new Dictionary<string, string>
        {
            ["horror"] = "ホラーゲームの配信で何度も叫んだ",
            ["mario"] = "マリオカートで視聴者と対戦して三位だった",
            ["tomato"] = "トマトが苦手だと話した",
            ["cat"] = "飼っている猫の名前はミケ",
            ["song"] = "雑談配信の最後に歌を歌った",
            ["minecraft"] = "マインクラフトで大きな城を建てた",
            ["rain"] = "雨の日は配信の音が静かになる",
            ["nebula"] = "nebula telescope stream with viewers",
        };
        var ids = new Dictionary<string, string>();
        foreach (var (key, text) in corpus)
        {
            var record = Approve(store, store.AddCandidate(text, "eval", key, MemoryAudience.Live));
            ids[record.Id] = key;
        }

        var queries = new (string Topic, string[] Relevant)[]
        {
            ("ホラーゲームまたやって", ["horror"]),
            ("マリオカートの対戦楽しかった", ["mario"]),
            ("トマト食べられる?", ["tomato"]),
            ("猫ちゃん元気?", ["cat"]),
            ("また歌って", ["song"]),
            ("マイクラの城どうなった", ["minecraft"]),
            ("telescope の話", ["nebula"]),
            ("今日の天気は晴れ", []),          // 無関係: 何も返さない
            ("おはようございます", []),
        };

        int truePositives = 0, returned = 0, relevant = 0;
        foreach (var (topic, expected) in queries)
        {
            var got = store.Recall(new(topic, MemoryAudience.Live)).Select(r => ids[r.Id]).ToList();
            returned += got.Count;
            relevant += expected.Length;
            truePositives += got.Count(expected.Contains);
            if (expected.Length == 0) Assert.True(got.Count == 0, $"{topic} -> {string.Join(",", got)}");
        }
        double precision = returned == 0 ? 0 : (double)truePositives / returned;
        double recall = relevant == 0 ? 0 : (double)truePositives / relevant;

        // 文字列一致に基づくため、略語や同義語 (マイクラ/マインクラフト、猫/ねこ) は一致の程度次第で取りこぼし得る。
        Assert.True(precision >= 0.85, $"precision={precision:0.00}");
        Assert.True(recall >= 0.85, $"recall={recall:0.00}");
    }

    [Fact]
    public void 想起の失敗や空の話題は記憶なし()
    {
        var store = Store();
        Approve(store, store.AddCandidate("ホラーゲームの配信で叫んだ", "s", "e1", MemoryAudience.Live));
        Assert.Empty(store.Recall(new("", MemoryAudience.Live)));
        Assert.Empty(store.Recall(new("!!!", MemoryAudience.Live)));
        Assert.Empty(store.Recall(new("ホラーゲーム", MemoryAudience.Live, MaxCount: 0)));
    }
}
