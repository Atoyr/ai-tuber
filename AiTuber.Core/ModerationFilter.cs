using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Medoz.AiTuber.Core;

/// <summary>出力の用途。用途ごとに長さ上限などの審査方針を変える (design.md「セッションと音声」)。</summary>
public enum ModerationPurpose
{
    /// <summary>配信での発話 (Live)。</summary>
    LiveSpeech,
    /// <summary>ゲーム実況の発話。</summary>
    Commentary,
    /// <summary>X への投稿。</summary>
    Tweet,
    /// <summary>ブログ記事 (タイトル・説明・本文)。</summary>
    Blog,
    /// <summary>配信メモ (要約)。memory.json に保存され、後でツイート等の材料になる。</summary>
    Summary,
    /// <summary>人格提案 (Reflect)。人間がレビューするがファイルに残る。</summary>
    Reflect,
}

/// <summary>審査結果。<see cref="Allowed"/> が false なら出力・発話・公開してはならない。</summary>
public sealed record ModerationResult(bool Allowed, string? Reason)
{
    public static ModerationResult Pass { get; } = new(true, null);
    public static ModerationResult Block(string reason) => new(false, reason);
}

/// <summary>
/// 出力審査。Live / Twitter / GameCommentary / BlogBot / Reflect / 配信メモで共通に使う。
///
/// - <see cref="IsSafe"/> / <see cref="FindBannedWord"/>: 禁止ワード判定 (従来 API。null/空は安全扱い)
/// - <see cref="Check"/>: 用途別の審査。禁止ワード (正規化後の部分一致)・長さ上限・個人情報らしき文字列を検査し、
///   判定不能 (例外) や空出力も含めて**拒否側に倒す** (fail closed)
///
/// 正規化は NFKC + 小文字化 + 空白・ゼロ幅文字の除去。全角や空白で区切った禁止ワード ("死 ね", "ＨＴＴＰ://") も検出する。
/// フィルタは完全な安全保証ではない (運用者の停止操作と併用する)。
/// </summary>
public class ModerationFilter
{
    private readonly IReadOnlyList<string> _bannedWords;
    private readonly IReadOnlyList<string> _normalizedBannedWords;

    // メールアドレス・日本の電話番号らしき文字列 (正規化後のテキストに適用する)
    private static readonly Regex EmailPattern = new(
        @"[a-z0-9._%+\-]+@[a-z0-9.\-]+\.[a-z]{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex PhonePattern = new(
        @"(?<!\d)(0\d{1,4}[-‐ー−]\d{1,4}[-‐ー−]\d{3,4}|0[5789]0\d{8})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex CredentialPattern = new(
        @"(sk-[a-z0-9_\-]{10,}|aiza[a-z0-9_\-]{20,}|gh[pousr]_[a-z0-9]{20,}|xox[abprs]-[a-z0-9\-]{10,}|oauth:[a-z0-9]{8,}|(?:api[_-]?key|password|パスワード)[:：=]\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex BearerPattern = new(
        @"\bbearer\s*[a-z0-9._~+/\-]{8,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex PricePattern = new(
        @"(?<=\d個)@[0-9,]+円", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex KanaShinePattern = new(
        @"(?:^|[\s、。!！?？・,.\-\u3000])(?:しね|シネ)(?:よ|ば|や|っ|ー|[\s、。!！?？・,.\-\u3000]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public ModerationFilter(IEnumerable<string> bannedWords)
    {
        _bannedWords = bannedWords?.Where(w => !string.IsNullOrEmpty(w)).ToArray()
            ?? throw new ArgumentNullException(nameof(bannedWords));
        _normalizedBannedWords = _bannedWords.Select(Normalize).ToArray();
    }

    /// <summary>用途ごとの最大文字数 (書記素ではなく UTF-16 の文字数)。</summary>
    public static int MaxLengthFor(ModerationPurpose purpose) => purpose switch
    {
        ModerationPurpose.LiveSpeech => 600,
        ModerationPurpose.Commentary => 1200,
        ModerationPurpose.Tweet => 280,      // 140字判定は TweetGenerator 側 (URL 等の数え方が別)。ここは安全側の上限
        ModerationPurpose.Blog => 6000,
        ModerationPurpose.Summary => 400,
        ModerationPurpose.Reflect => 8000,
        _ => 600,
    };

    /// <summary>禁止ワードを含まなければ true (null/空は true。従来互換)</summary>
    public bool IsSafe(string? text)
        => FindBannedWord(text) is null;

    /// <summary>テキストに含まれる最初の禁止ワードを返す。無ければ null (ログ出力用)</summary>
    public string? FindBannedWord(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        // A unit price is not a viewer mention. Preserve other rules for the entire string.
        if (text.Contains('＠') || text.Contains('@'))
            text = PricePattern.Replace(text.Normalize(NormalizationForm.FormKC), m => m.Value[1..]);
        // まず原文の部分一致 (従来挙動)、次に正規化後の部分一致
        string? direct = _bannedWords.FirstOrDefault(w => text.Contains(w, StringComparison.Ordinal));
        if (direct is not null)
        {
            return direct;
        }
        string nfkc = text.Normalize(NormalizationForm.FormKC);
        string normalized = Normalize(text);
        string compact = new(normalized.Where(c => !char.IsPunctuation(c) && !char.IsSymbol(c)).ToArray());
        for (int i = 0; i < _normalizedBannedWords.Count; i++)
        {
            if (_normalizedBannedWords[i].Length > 0 &&
                (normalized.Contains(_normalizedBannedWords[i], StringComparison.Ordinal) ||
                 compact.Contains(_normalizedBannedWords[i], StringComparison.Ordinal) ||
                 (_normalizedBannedWords[i] == "死ね" &&
                  (compact is "しね" or "シネ" or "しねよ" or "シネヨ" || KanaShinePattern.IsMatch(nfkc)))))
            {
                return _bannedWords[i];
            }
        }
        return null;
    }

    /// <summary>
    /// 用途別の審査。空・長さ超過・禁止ワード・個人情報らしき文字列・判定中の例外はすべて拒否。
    /// </summary>
    public ModerationResult Check(string? text, ModerationPurpose purpose)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return ModerationResult.Block("空の出力");
            }
            int max = MaxLengthFor(purpose);
            if (text.Length > max)
            {
                return ModerationResult.Block($"長すぎる出力 ({text.Length}字 > {max}字)");
            }
            if (FindBannedWord(text) is { } word)
            {
                return ModerationResult.Block($"禁止ワード: {word}");
            }
            string normalized = Normalize(text);
            string spaced = string.Concat(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
                .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format));
            if (normalized.Contains("https://") || normalized.Contains("http://")) return ModerationResult.Block("URL");
            if (CredentialPattern.IsMatch(normalized) || BearerPattern.IsMatch(spaced)) return ModerationResult.Block("認証情報らしき文字列");
            if (EmailPattern.IsMatch(normalized))
            {
                return ModerationResult.Block("個人情報らしき文字列 (メールアドレス)");
            }
            if (PhonePattern.IsMatch(normalized))
            {
                return ModerationResult.Block("個人情報らしき文字列 (電話番号)");
            }
            return ModerationResult.Pass;
        }
        catch (Exception ex)
        {
            // 判定不能は出力しない側に倒す
            return ModerationResult.Block($"審査不能: {ex.GetType().Name}");
        }
    }

    /// <summary>照合用の正規化: NFKC → 小文字化 → 空白・ゼロ幅・制御文字の除去。</summary>
    public static string Normalize(string text)
    {
        string nfkc = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(nfkc.Length);
        foreach (char c in nfkc)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                continue;
            }
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.Format) // ZWSP/ZWJ/BOM/WJ など
            {
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}
