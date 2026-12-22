using System.Text;
using System.Text.RegularExpressions;

namespace Medoz.AiTuber.Core;

/// <summary>記憶候補と既存記憶の関係の判定結果。</summary>
public enum MemoryRelationKind
{
    /// <summary>関係なし。</summary>
    None,

    /// <summary>言い換え・ほぼ同じ内容 (重複の可能性)。既存記憶は変更しない。</summary>
    PossibleParaphrase,

    /// <summary>同じ内容の肯定と否定・反対語 (矛盾の可能性)。既存の承認済み記憶も保留へ戻す。</summary>
    PossibleContradiction,
}

/// <summary>
/// 記憶の要約どうしの「言い換え」「否定による矛盾」の検出と、想起の関連度計算 (TODO.md 第4段階の残り)。
/// LLM や外部辞書を使わない決定的で上限付きの文字列処理で、意味理解ではない:
/// - 正規化: NFKC・小文字化・カタカナ→ひらがな・空白/記号の除去
/// - 類似度: 文字 2-gram の Dice 係数
/// - 極性: 否定表現 (ない/ではない/ません/not/never …) と反対語 (好き/嫌い、得意/苦手、like/dislike …) を
///   取り除いた「核」が十分似ていて極性だけが違うものを矛盾候補にする
/// 誤検出は「保留に戻して運用者が確認する」側に倒す (fail-closed)。検出漏れはあり得るので、
/// 運用者の事実キーによる判定と人のレビューを置き換えない。
/// </summary>
public static class MemorySimilarity
{
    /// <summary>言い換えとみなす 2-gram Dice 係数の下限。</summary>
    public const double ParaphraseThreshold = 0.72;

    /// <summary>否定・反対語を除いた核の一致とみなす下限 (矛盾候補)。</summary>
    public const double ContradictionCoreThreshold = 0.8;

    /// <summary>比較する文字数の上限 (計算量の上限)。</summary>
    public const int MaxCompareLength = 600;

    // 長いものから除去する (「ではなかった」を「ない」より先に)。
    private static readonly string[] JapaneseNegations =
    [
        "ではなかった", "じゃなかった", "ではありません", "じゃありません", "ではない", "じゃない",
        "くなかった", "なかった", "ませんでした", "ません", "くない", "ないです", "ない",
    ];

    // 語幹に「ない」を含む非否定の形容詞 (誤って否定文扱いしないための除外語尾)
    private static readonly string[] NonNegativeNaiWords =
    [
        "少ない", "すくない", "危ない", "あぶない", "切ない", "せつない",
        "儚い", "はかない", "幼い", "おさない", "拙い", "つたない",
        "汚い", "きたない", "情けない", "なさけない",
    ];

    private static readonly string[] EnglishNegations = ["not", "no", "never", "dont", "doesnt", "didnt", "isnt", "wasnt", "cant", "cannot", "wont"];

    // (否定側, 肯定側)。否定側を肯定側に置き換えて極性を反転する。正規化 (ひらがな化) 後の表記で持つ。
    private static readonly (string Negative, string Positive)[] Antonyms =
    [
        ("大嫌い", "大好き"), ("嫌い", "好き"), ("苦手", "得意"), ("下手", "上手"), ("嫌う", "好む"),
        ("つまらない", "おもしろい"), ("つまらなかった", "おもしろかった"), ("負けた", "勝った"), ("負け", "勝ち"),
        ("dislike", "like"), ("hate", "love"), ("lost", "won"),
    ];

    /// <summary>比較用の正規化 (NFKC・小文字・ひらがな化・空白と記号の除去)。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Length > MaxCompareLength ? text[..MaxCompareLength] : text;
        s = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch) || char.IsControl(ch)) continue;
            sb.Append(ToHiragana(ch));
        }
        return sb.ToString();
    }

    /// <summary>カタカナ (ァ〜ヶ) をひらがなに寄せる。長音・その他はそのまま。</summary>
    public static char ToHiragana(char ch) => ch is >= 'ァ' and <= 'ヶ' ? (char)(ch - 0x60) : ch;

    /// <summary>ひらがな (ぁ〜ゖ) をカタカナに寄せる (想起の SQL 前段の表記ゆれ用)。</summary>
    public static char ToKatakana(char ch) => ch is >= 'ぁ' and <= 'ゖ' ? (char)(ch + 0x60) : ch;

    /// <summary>正規化済み文字列の文字 2-gram 集合 (1 文字なら自身)。</summary>
    public static HashSet<string> Bigrams(string normalized)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (normalized.Length == 1) set.Add(normalized);
        for (int i = 0; i + 1 < normalized.Length; i++) set.Add(normalized.Substring(i, 2));
        return set;
    }

    /// <summary>2-gram の Dice 係数 (0〜1)。どちらかが空なら 0。</summary>
    public static double Dice(string a, string b)
    {
        string na = Normalize(a), nb = Normalize(b);
        return DiceNormalized(na, nb);
    }

    private static double DiceNormalized(string na, string nb)
    {
        if (na.Length == 0 || nb.Length == 0) return 0;
        if (na == nb) return 1;
        var x = Bigrams(na);
        var y = Bigrams(nb);
        int shared = x.Count(y.Contains);
        return 2.0 * shared / (x.Count + y.Count);
    }

    /// <summary>
    /// 否定表現・反対語を取り除いた核と、極性 (否定なら true) を返す。英語は語単位、日本語は文字列で処理する。
    /// </summary>
    public static (string Core, bool Negative) Polarity(string? text)
    {
        string raw = text ?? string.Empty;
        if (raw.Length > MaxCompareLength) raw = raw[..MaxCompareLength];
        string lowered = raw.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace("'", "").Replace("’", "");
        bool negative = false;

        // 英語: 語単位で否定語を数え、取り除く
        var words = Regex.Split(lowered, @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToList();
        int englishNegations = words.Count(w => EnglishNegations.Contains(w));
        if (englishNegations % 2 == 1) negative = !negative;

        string core = Normalize(string.Join(" ", words.Where(w => !EnglishNegations.Contains(w))));
        foreach (var (neg, pos) in Antonyms)
        {
            if (core.Contains(neg, StringComparison.Ordinal))
            {
                core = core.Replace(neg, pos, StringComparison.Ordinal);
                negative = !negative;
                break; // 1 つの要約に反対語が複数あると判定できないので最初の 1 つだけ扱う
            }
        }
        foreach (string marker in JapaneseNegations)
        {
            int index = core.LastIndexOf(marker, StringComparison.Ordinal);
            // 短い「ない」は語の一部 (少ない・危ない・切ない等) と区別できないため、文末付近かつ非否定語を除外する
            if (index < 0 || (marker.Length <= 2 && index < core.Length - marker.Length - 3)) continue;
            if (marker == "ない" && IsNonNegativeNai(core, index)) continue;
            core = core.Remove(index, marker.Length);
            negative = !negative;
            break;
        }
        return (core, negative);
    }

    private static bool IsNonNegativeNai(string core, int naiIndex)
    {
        int end = naiIndex + 2;
        foreach (string word in NonNegativeNaiWords)
        {
            if (end >= word.Length && core.AsSpan(end - word.Length, word.Length).SequenceEqual(word))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>候補と既存記憶の関係を判定する。例外は投げない (判定不能は None ではなく呼び出し側が扱う)。</summary>
    public static MemoryRelationKind Classify(string candidate, string existing)
    {
        string a = Normalize(candidate), b = Normalize(existing);
        if (a.Length == 0 || b.Length == 0) return MemoryRelationKind.None;
        if (a == b)
        {
            // 完全一致 (空白の差のみ) は既存の重複判定が扱う。表記ゆれ (カタカナ/ひらがな・全角・記号) だけの差は言い換え
            return string.Equals(candidate.Trim(), existing.Trim(), StringComparison.Ordinal)
                ? MemoryRelationKind.None : MemoryRelationKind.PossibleParaphrase;
        }
        var (coreA, negA) = Polarity(candidate);
        var (coreB, negB) = Polarity(existing);
        if (negA != negB && coreA.Length > 0 && coreB.Length > 0 &&
            DiceNormalized(coreA, coreB) >= ContradictionCoreThreshold)
        {
            return MemoryRelationKind.PossibleContradiction;
        }
        return negA == negB && DiceNormalized(a, b) >= ParaphraseThreshold
            ? MemoryRelationKind.PossibleParaphrase
            : MemoryRelationKind.None;
    }

    // ---- 想起の関連度 ----

    /// <summary>想起の検索語 (語・日本語 2 文字組)。表記ゆれ用にひらがな/カタカナ両方の表記を返す。</summary>
    public static IReadOnlyList<string> QueryTerms(string topic, int max = 32)
    {
        string text = topic.Length > 1000 ? topic[..1000] : topic;
        text = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var words = Regex.Matches(text, @"[a-z0-9]{2,40}|[^\W_a-z0-9]{2,40}").Select(m => m.Value).ToList();
        var terms = new List<string>();
        foreach (string word in words)
        {
            if (IsJapanese(word))
            {
                // 漢字の連なり (猫・元気・歌) は内容語になりやすいので 1 文字でも検索語にする
                terms.AddRange(Regex.Matches(word, @"\p{IsCJKUnifiedIdeographs}+").Select(m => m.Value));
                string h = new(word.Select(ToHiragana).ToArray());
                for (int i = 0; i + 1 < h.Length; i++) terms.Add(h.Substring(i, 2));
            }
            else
            {
                terms.Add(word);
            }
        }
        return terms.Where(t => !StopWords.Contains(t)).Distinct(StringComparer.Ordinal).Take(max).ToArray();
    }

    /// <summary>SQL の前段 (instr) 用に、ひらがな語のカタカナ表記も加える。</summary>
    public static IReadOnlyList<string> SqlVariants(IEnumerable<string> terms)
    {
        var result = new List<string>();
        foreach (string term in terms)
        {
            result.Add(term);
            string katakana = new(term.Select(ToKatakana).ToArray());
            if (katakana != term) result.Add(katakana);
        }
        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 1 件の関連度。IDF (候補集合内の出現の少なさ) で重み付けした一致語の合計。
    /// 強い一致 (英数字の語、または汎用語でない漢字の連なり) が無く、弱い一致 (かなを含む 2 文字組・汎用の漢字語) が
    /// 2 未満なら 0 を返し、想起しない (無関係な記憶を付けるより記憶なしを選ぶ)。
    /// </summary>
    public static double Score(IReadOnlyList<string> terms, string normalizedSummary, IReadOnlyDictionary<string, double> idf)
    {
        int wordMatches = 0, pairMatches = 0;
        double score = 0;
        foreach (string term in terms)
        {
            if (!normalizedSummary.Contains(term, StringComparison.Ordinal)) continue;
            bool strong = !IsJapanese(term) || (IsKanjiOnly(term) && !GenericKanji.Contains(term));
            if (strong) wordMatches++; else pairMatches++;
            score += (strong ? 2.0 : 1.0) * idf.GetValueOrDefault(term, 1.0);
        }
        return wordMatches == 0 && pairMatches < 2 ? 0 : score;
    }

    /// <summary>候補集合に対する IDF: log(1 + N / df)。</summary>
    public static Dictionary<string, double> InverseFrequencies(IReadOnlyList<string> terms, IReadOnlyList<string> normalizedSummaries)
    {
        var idf = new Dictionary<string, double>(StringComparer.Ordinal);
        int n = Math.Max(1, normalizedSummaries.Count);
        foreach (string term in terms)
        {
            int df = normalizedSummaries.Count(s => s.Contains(term, StringComparison.Ordinal));
            idf[term] = Math.Log(1 + (double)n / Math.Max(1, df));
        }
        return idf;
    }

    private static bool IsKanjiOnly(string text) => Regex.IsMatch(text, @"^\p{IsCJKUnifiedIdeographs}+$");

    // 配信の記憶ではどこにでも出てくる漢字語。これだけの一致では想起しない (弱い一致として数える)
    private static readonly HashSet<string> GenericKanji = new(StringComparer.Ordinal)
    {
        "配信", "視聴", "視聴者", "今日", "昨日", "明日", "今", "日", "話", "人", "何", "時", "事", "方", "回",
        "前", "後", "中", "気", "私", "自分", "最後", "最初", "一緒",
    };

    private static bool IsJapanese(string text) => Regex.IsMatch(text, @"[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}]");

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "or", "is", "of", "to", "in", "on", "it", "my", "me", "this", "that",
        "です", "ます", "した", "して", "しよ", "よう", "のは", "には", "では", "ので", "から", "ない",
    };
}
