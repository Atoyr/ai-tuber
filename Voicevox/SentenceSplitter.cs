using System.Runtime.CompilerServices;
using System.Text;

namespace Medoz.Voicevox;

/// <summary>同期・逐次入力で同じ境界を使う。連続する文末記号と閉じ括弧は前の文に含める。</summary>
public static class SentenceSplitter
{
    private sealed class Buffer
    {
        private readonly StringBuilder _text = new();
        private bool _ended;
        public IEnumerable<string> Push(string token)
        {
            foreach (char c in token)
            {
                bool end = "。！？!?".Contains(c);
                bool closing = "」』）】”".Contains(c);
                if (c is '\r' or '\n' || (_ended && !end && !closing))
                {
                    if (Flush() is { } sentence) yield return sentence;
                }
                if (c is '\r' or '\n') continue;
                _text.Append(c);
                _ended |= end;
            }
        }

        public string? Flush()
        {
            string text = _text.ToString().Trim();
            _text.Clear();
            _ended = false;
            return text.Any(c => !char.IsWhiteSpace(c) && !"。！？!?」』）】”".Contains(c)) ? text : null;
        }
    }

    public static async IAsyncEnumerable<string> SplitAsync(
        IAsyncEnumerable<string> tokens, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffer = new Buffer();
        await foreach (string token in tokens.WithCancellation(ct))
        {
            if (string.IsNullOrEmpty(token)) continue;
            foreach (string sentence in buffer.Push(token)) yield return sentence;
        }
        if (buffer.Flush() is { } tail) yield return tail;
    }

    public static IReadOnlyList<string> Split(string text)
    {
        var buffer = new Buffer();
        var result = buffer.Push(text ?? "").ToList();
        if (buffer.Flush() is { } tail) result.Add(tail);
        return result;
    }
}
