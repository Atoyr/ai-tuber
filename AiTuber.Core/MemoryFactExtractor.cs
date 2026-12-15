using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Medoz.AiTuber.Core;

public sealed record ExtractedMemoryFact(string Key, string Value);

/// <summary>Opt-in-by-format extraction for a whole, explicit self-preference sentence only.
/// No names, pronoun resolution, quoted/conditional clauses, numeric facts or semantic inference.
/// This is candidate metadata, never approval or proof of truth.</summary>
public static partial class MemoryFactExtractor
{
    [GeneratedRegex(@"^私は(?<subject>[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}A-Za-z0-9ー]{1,32})が(?<value>好き|嫌い)(?:です)?[。！!]?$", RegexOptions.CultureInvariant)]
    private static partial Regex Preference();

    public static ExtractedMemoryFact? Extract(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100) return null;
        var match = Preference().Match(text.Trim().Normalize(NormalizationForm.FormKC));
        if (!match.Success) return null;
        string subject = MemorySimilarity.Normalize(match.Groups["subject"].Value);
        // Reject grammatical clauses rather than guessing the object of the preference.
        if (subject.Contains('は') || subject.Contains('が') || subject.Contains('と') || subject.Contains('の')) return null;
        string key = "self.preference." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject)))[..24].ToLowerInvariant();
        return new(key, match.Groups["value"].Value == "好き" ? "like" : "dislike");
    }
}
