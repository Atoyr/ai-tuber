using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;

namespace Medoz.Reflect;

/// <summary>
/// 記憶から人格提案を生成する (TweetGenerator と同じ設計)。
/// 生成 → JSONパース → 禁止ワード検査 を行い、失敗したら再生成 (最大 maxAttempts 回)。
/// 全部ダメなら null を返す(=今回はスキップ)。
/// LLM 呼び出しは <see cref="Persona"/>(IChatClient ラッパ)経由なのでフェイク注入でテストできる。
/// </summary>
public class ReflectionGenerator
{
    private readonly Persona _persona;
    private readonly ModerationFilter _filter;
    private readonly SharedMemory _memory;
    private readonly string _characterPrompt;
    private readonly int _maxTokens;
    private readonly int _maxAttempts;
    private readonly string? _topic;

    public ReflectionGenerator(Persona persona, ModerationFilter filter, SharedMemory memory,
                               string characterPrompt, int maxTokens = 1000, int maxAttempts = 3, string? topic = null)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _filter = filter ?? throw new ArgumentNullException(nameof(filter));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _characterPrompt = characterPrompt ?? throw new ArgumentNullException(nameof(characterPrompt));
        _maxTokens = maxTokens;
        _maxAttempts = maxAttempts;
        _topic = topic;
    }

    /// <summary>生成に成功した振り返り結果、または全試行が失敗した場合は null</summary>
    public async Task<ReflectionResult?> GenerateAsync(DateTime now, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < _maxAttempts; attempt++)
        {
            var context = _memory.ForTopic(MemoryAudience.Reflect, _topic);
            if (!context.HistoryAvailable || !context.RecallAvailable)
            {
                Console.Error.WriteLine("記憶を読み込めないため提案を中止しました。");
                return null;
            }
            MemoryData memory = context.History;
            var messages = new List<ChatMessage>
            {
                new("user", ReflectionMessages.BuildContext(memory, _characterPrompt, now, context.ReferencePrompt)),
            };

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            string raw = await _persona.GenerateAsync(messages, _maxTokens, deadline.Token);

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

            return new SoulDocument(_characterPrompt).Validate(result);
        }
        return null;
    }
}
