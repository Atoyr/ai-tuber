namespace Medoz.AiTuber.Core;

/// <summary>モデルの JSON 応答を囲むフェンスだけを外し、文字列中の Markdown は保持する。</summary>
public static class ModelJson
{
    public static string Unwrap(string raw)
    {
        string text = raw.Trim();
        const string fence = "```";
        if (!text.StartsWith(fence, StringComparison.Ordinal) ||
            !text.EndsWith(fence, StringComparison.Ordinal)) return text;

        int first = text.IndexOf('\n');
        int last = text.LastIndexOf('\n');
        if (first < 0 || first == last || text[(last + 1)..].Trim() != fence) return text;
        string opening = text[..first].TrimEnd();
        return opening == fence || opening.Equals(fence + "json", StringComparison.OrdinalIgnoreCase)
            ? text[(first + 1)..last].Trim() : text;
    }
}
