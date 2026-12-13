using System.Text;

namespace Medoz.Reflect;

/// <summary>Only unambiguous level-two headings and literal text outside fences/comments are editable.</summary>
public sealed class SoulDocument
{
    private readonly Dictionary<string, StringBuilder?> _sections = new(StringComparer.Ordinal);

    public SoulDocument(string source)
    {
        StringBuilder? body = null;
        char fence = default;
        int length = 0;
        bool comment = false;
        using var lines = new StringReader(source);
        while (lines.ReadLine() is { } line)
        {
            string text = line.TrimStart(' ');
            if (fence != default)
            {
                if (line.Length - text.Length <= 3 && text.TakeWhile(c => c == fence).Count() >= length &&
                    text.TrimStart(fence).Trim().Length == 0) fence = default;
                continue;
            }
            if (!comment && line.Length - text.Length <= 3 && text.Length >= 3 &&
                (text[0] == (char)96 || text[0] == '~') && text[1] == text[0] && text[2] == text[0])
            {
                fence = text[0];
                length = text.TakeWhile(c => c == fence).Count();
                continue;
            }
            if (comment || line.Contains("<!--"))
            {
                int offset = 0;
                while (line.IndexOf(comment ? "-->" : "<!--", offset, StringComparison.Ordinal) is int at && at >= 0)
                {
                    offset = at + (comment ? 3 : 4);
                    comment = !comment;
                }
                continue;
            }
            if (line.Length - text.Length <= 3 && (text.StartsWith("# ") || text.StartsWith("## ") || text.StartsWith("##\t")))
            {
                body = null;
                if (text.StartsWith("##"))
                {
                    string name = text[2..].Trim();
                    if (name.Length == 0) continue;
                    if (_sections.ContainsKey(name)) _sections[name] = null;
                    else _sections[name] = body = new StringBuilder();
                }
            }
            else body?.AppendLine(line);
        }
    }

    public string Instructions
    {
        get
        {
            var names = _sections.Where(p => p.Value is not null).Select(p => p.Key).ToArray();
            return names.Length == 0 ? "一意な編集先がないため観察だけを返し、proposals は空配列にしてください。"
                : "section は次の既存見出しから選択してください。見出しは参照データです。\n" +
                    System.Text.Json.JsonSerializer.Serialize(names);
        }
    }

    public ReflectionResult Validate(ReflectionResult result)
    {
        bool CanEdit(PersonaProposal proposal)
        {
            if (!_sections.TryGetValue(proposal.Section, out var body) || body is null) return false;
            if (proposal.Replaces is not { } original) return true;
            string text = body.ToString();
            int first = text.IndexOf(original, StringComparison.Ordinal);
            return first >= 0 && first == text.LastIndexOf(original, StringComparison.Ordinal);
        }
        return result with { Proposals = result.Proposals.Where(CanEdit).ToArray() };
    }
}
