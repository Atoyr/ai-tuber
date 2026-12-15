using System.Text.RegularExpressions;

namespace Medoz.AiTuber.Core.Evaluation;

/// <summary>
/// 評価記録・運用表示に書く文字列から認証情報と個人情報らしき文字列を伏せる (TODO.md 第5段階「運用状態の可視化」)。
///
/// - 環境変数のうち名前に KEY / TOKEN / SECRET / PASSWORD を含み、値が 8 文字以上のものは値そのものを伏せる
/// - API キー・トークンらしき形式 (sk-…, AIza…, ghp_…, xox?-…, Bearer …, oauth:…, 40 文字以上の英数字列)
/// - メールアドレス・日本の電話番号らしき文字列
/// - 長すぎる文字列は切り詰める
///
/// 正規表現による軽減策であり、すべての秘密・個人情報を検出できる保証はない (記録は既定で無効、保存先はローカルのみ)。
/// </summary>
public sealed class LogRedactor
{
    /// <summary>1 項目あたりの最大文字数。超えた分は切り詰める。</summary>
    public const int DefaultMaxLength = 600;

    private static readonly Regex TokenPattern = new(
        @"(sk-[A-Za-z0-9_\-]{10,}|AIza[0-9A-Za-z_\-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}" +
        @"|(?i:bearer)\s+(?!(?i:of)\s)[A-Za-z0-9._~+/\-]+=*|(?i:oauth):[A-Za-z0-9]+|[A-Za-z0-9+/_\-]{40,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex EmailPattern = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex PhonePattern = new(
        @"(?<![\d０-９])(0\d{1,4}[-‐ー−]\d{1,4}[-‐ー−]\d{3,4}|0[5789]0\d{8})(?![\d０-９])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly string[] SecretNameHints = ["KEY", "TOKEN", "SECRET", "PASSWORD"];

    private static readonly Lazy<LogRedactor> s_default = new(() => new LogRedactor(SecretsFromEnvironment()));

    private readonly string[] _secrets;
    private readonly int _maxLength;

    /// <summary>環境変数の秘密値を伏せる既定のインスタンス (初回利用時の環境変数を対象にする)。</summary>
    public static LogRedactor Default => s_default.Value;

    /// <param name="secrets">本文に現れたら必ず伏せる値 (8 文字未満は誤検出が多いため無視する)。</param>
    public LogRedactor(IEnumerable<string>? secrets = null, int maxLength = DefaultMaxLength)
    {
        _secrets = (secrets ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 8)
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length)
            .ToArray();
        _maxLength = maxLength > 0 ? maxLength : DefaultMaxLength;
    }

    /// <summary>名前に KEY / TOKEN / SECRET / PASSWORD を含む環境変数の値を列挙する。</summary>
    public static IReadOnlyList<string> SecretsFromEnvironment()
    {
        var values = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value &&
                SecretNameHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
            {
                values.Add(value);
            }
        }
        return values;
    }

    /// <summary>伏せ字・切り詰めを適用する。null はそのまま返す。</summary>
    public string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        string result = text;
        foreach (string secret in _secrets)
        {
            result = result.Replace(secret, "[secret]", StringComparison.Ordinal);
        }
        try
        {
            result = TokenPattern.Replace(result, "[secret]");
            result = EmailPattern.Replace(result, "[email]");
            result = PhonePattern.Replace(result, "[phone]");
        }
        catch (RegexMatchTimeoutException) { return "[redacted]"; }
        // 改行・制御文字は 1 行の JSONL / 表示を崩さないよう空白にする
        result = new string(result.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        if (result.Length > _maxLength)
        {
            result = result[.._maxLength] + "…";
        }
        return result;
    }
}
