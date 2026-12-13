using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;

namespace Medoz.Reflect;

/// <summary>
/// 壁打ちセッション: インタビュアー(LLM)と開発者の対話履歴を管理し、
/// 最後に会話全体を soul.md への提案 (ReflectionResult) にまとめる。
/// まとめは 生成 → JSONパース → 禁止ワード検査 で失敗したら再試行 (ReflectionGenerator と同じ方針)。
/// 失敗した試行の応答は履歴に残さない。
/// </summary>
public class InterviewSession
{
    private readonly Persona _persona;
    private readonly ModerationFilter _filter;
    private readonly List<ChatMessage> _history = new();
    private readonly int _replyMaxTokens;
    private readonly int _summaryMaxTokens;
    private readonly int _maxAttempts;
    private SoulDocument _document = new("");

    public InterviewSession(Persona persona, ModerationFilter filter,
                            int replyMaxTokens = 500, int summaryMaxTokens = 1500, int maxAttempts = 3)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _filter = filter ?? throw new ArgumentNullException(nameof(filter));
        _replyMaxTokens = replyMaxTokens;
        _summaryMaxTokens = summaryMaxTokens;
        _maxAttempts = maxAttempts;
    }

    /// <summary>壁打ちを開始し、インタビュアーの最初の質問を返す</summary>
    public Task<string> StartAsync(string characterPrompt, MemoryData memory, DateTime now,
                                   CancellationToken ct = default, string referencePrompt = "")
    {
        _document = new SoulDocument(characterPrompt);
        _history.Clear();
        return ExchangeAsync(InterviewMessages.BuildOpening(characterPrompt, memory, now, referencePrompt), ct);
    }

    /// <summary>開発者の発言を送り、インタビュアーの応答を返す</summary>
    public Task<string> AskAsync(string userText, CancellationToken ct = default)
        => ExchangeAsync(userText, ct);

    private async Task<string> ExchangeAsync(string userText, CancellationToken ct)
    {
        // Keep the source and all accepted replies. End the interview instead of silently dropping evidence.
        if (_history.Count >= 42 || (_history.Count > 0 && userText.Length > 4000))
            return "対話の上限です。/done でここまでの内容をまとめてください。";
        var input = new ChatMessage("user", userText);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        string reply = await _persona.GenerateAsync([.. _history, input], _replyMaxTokens, deadline.Token);
        if (!_filter.Check(reply, ModerationPurpose.Reflect).Allowed)
            return "質問を表示できません。別の話題を入力してください。";
        _history.Add(input);
        _history.Add(new ChatMessage("assistant", reply));
        return reply;
    }

    /// <summary>
    /// ここまでの会話を提案JSONにまとめる。全試行が失敗した場合は null(=今回はスキップ)。
    /// </summary>
    public async Task<ReflectionResult?> SummarizeAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < _maxAttempts; attempt++)
        {
            var messages = new List<ChatMessage>(_history)
            {
                new("user", InterviewMessages.SummarizeRequest),
            };

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            string raw = await _persona.GenerateAsync(messages, _summaryMaxTokens, deadline.Token);

            ReflectionResult? result = ReflectionMessages.Parse(raw);
            if (result is null)
            {
                Console.WriteLine("[retry] JSONパース失敗");
                continue;
            }

            // 提案は soul.md に反映されうるので、共通の出力審査 (禁止ワード・個人情報・長さ) を通す
            string? rejected = ReflectionMessages.AllTexts(result)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => _filter.Check(t, ModerationPurpose.Reflect))
                .FirstOrDefault(r => !r.Allowed)?.Reason;
            if (rejected is not null)
            {
                Console.WriteLine("[retry] 出力審査で拒否");
                continue;
            }

            return _document.Validate(result);
        }
        return null;
    }
}
