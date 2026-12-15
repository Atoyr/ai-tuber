namespace Medoz.MultiLLMClient;

/// <summary>トークン使用量を記録した呼び出しの種類。</summary>
public enum LlmOperation
{
    /// <summary>旧 API の単発生成 (<see cref="ILLMClient.GenerateTextAsync"/>)。</summary>
    Text,

    /// <summary>履歴付きの非ストリーミング生成。</summary>
    Chat,

    /// <summary>画像入力付きの生成。</summary>
    Vision,

    /// <summary>ストリーミング生成。</summary>
    Stream,
}

/// <summary>
/// プロバイダが応答で**報告した**トークン使用量 (TODO.md 第3段階「プロバイダ契約」の使用量)。
/// エンジンは文字数から推定しない。プロバイダが返さなかった値は null のまま。
///
/// 正規化:
/// - <see cref="InputTokens"/>: キャッシュ分を含む入力の合計
///   (Claude は input_tokens + cache_creation_input_tokens + cache_read_input_tokens、
///   Gemini は promptTokenCount、OpenAI は prompt_tokens)
/// - <see cref="CachedInputTokens"/>: そのうちキャッシュから読んだ分 (内訳。合計に加算しない)
/// - <see cref="OutputTokens"/>: 推論トークンを含む出力の合計
///   (Gemini は candidatesTokenCount + thoughtsTokenCount、OpenAI は completion_tokens)
/// - <see cref="ReasoningTokens"/>: そのうち推論 (thinking) 分 (内訳)
/// </summary>
/// <param name="Completed">
/// false はストリームが終端前に失敗・中断した場合。途中までに報告された値で、最終値より小さいことがある。
/// </param>
public sealed record LlmUsage(
    string Provider,
    string Model,
    LlmOperation Operation,
    long? InputTokens,
    long? OutputTokens,
    long? CachedInputTokens = null,
    long? ReasoningTokens = null,
    bool Completed = true,
    long? CacheCreationTokens = null)
{
    /// <summary>入力・出力のどちらかが報告されたか。</summary>
    public bool HasTokens => InputTokens is not null || OutputTokens is not null;
}

/// <summary>
/// 応答ごとのトークン使用量を通知するクライアント。<see cref="IChatClient"/> を壊さずに追加した任意の契約。
/// 成功した応答 (と、使用量を受け取った後に失敗・中断したストリーム) ごとに 1 回通知する。
/// HTTP エラー等で使用量を受け取れなかった呼び出しは通知しない。
/// </summary>
public interface ILlmUsageReporter
{
    /// <summary>購読者の例外はクライアント側で握りつぶし、生成結果に影響させない。</summary>
    event Action<LlmUsage>? UsageReported;
}

/// <summary>購読者への通知を安全に行う補助。</summary>
internal static class LlmUsageNotifier
{
    public static void Raise(Action<LlmUsage>? handlers, LlmUsage usage)
    {
        if (handlers is null) return;
        foreach (Action<LlmUsage> handler in handlers.GetInvocationList().Cast<Action<LlmUsage>>())
        {
            try { handler(usage); }
            catch { /* 計測の失敗で生成・配信を止めない */ }
        }
    }

    public static long? Sum(params long?[] values)
    {
        long? total = null;
        foreach (long? v in values)
        {
            if (v is long n) total = (total ?? 0) + n;
        }
        return total;
    }
}

/// <summary>使用量の累計 (スナップショット)。</summary>
/// <param name="Responses">通知を受けた応答数。</param>
/// <param name="ResponsesWithoutUsage">応答はあったがプロバイダが使用量を返さなかった数。</param>
/// <param name="IncompleteStreams">終端前に失敗・中断したストリーム (値は途中まで)。</param>
public sealed record LlmUsageTotals(
    bool Supported,
    long Responses,
    long ResponsesWithoutUsage,
    long IncompleteStreams,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long ReasoningTokens,
    LlmCostStatus? Cost = null)
{
    public static LlmUsageTotals Unsupported { get; } = new(false, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// 1 つのクライアント (= 1 セッション) の使用量を累計するスレッドセーフな計器。
/// 料金はエンジンに持たず、運用者が設定した単価 (<see cref="LlmBudgetSettings"/>) があるときだけ推定する。
/// 上限アラートは通知のみで、生成・配信は止めない。
/// </summary>
public sealed class LlmUsageMeter : IDisposable
{
    private readonly object _lock = new();
    private readonly ILlmUsageReporter? _reporter;
    private readonly LlmBudgetTracker? _budget;
    private long _responses, _withoutUsage, _incomplete, _input, _output, _cached, _reasoning;

    private LlmUsageMeter(ILlmUsageReporter? reporter, LlmBudgetSettings? budget)
    {
        _reporter = reporter;
        if (budget is { Enabled: true }) _budget = new LlmBudgetTracker(budget);
        if (_reporter is not null) _reporter.UsageReported += Record;
    }

    /// <summary>しきい値 (警告割合・上限) を初めて超えたときに 1 回ずつ通知する。購読者の例外は握りつぶす。</summary>
    public event Action<LlmBudgetAlert>? BudgetAlert;

    /// <summary>
    /// クライアントに計器を取り付ける。使用量を通知しないクライアント (テスト用 fake 等) なら
    /// <see cref="LlmUsageTotals.Supported"/> が false の計器を返す (0 を「使用量 0」と誤読させない)。
    /// </summary>
    public static LlmUsageMeter Attach(object? client, LlmBudgetSettings? budget = null) => new(client as ILlmUsageReporter, budget);

    public bool Supported => _reporter is not null;

    /// <summary>通知 1 件を加算する (テスト・手動記録用にも公開)。</summary>
    public void Record(LlmUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        List<LlmBudgetAlert>? alerts;
        lock (_lock)
        {
            alerts = _budget?.Add(usage);
            _responses++;
            if (!usage.HasTokens) _withoutUsage++;
            if (!usage.Completed) _incomplete++;
            _input += Math.Max(0, usage.InputTokens ?? 0);
            _output += Math.Max(0, usage.OutputTokens ?? 0);
            _cached += Math.Max(0, usage.CachedInputTokens ?? 0);
            _reasoning += Math.Max(0, usage.ReasoningTokens ?? 0);
        }
        if (alerts is null || BudgetAlert is not { } handlers) return;
        foreach (var alert in alerts)
            foreach (Action<LlmBudgetAlert> handler in handlers.GetInvocationList().Cast<Action<LlmBudgetAlert>>())
            {
                try { handler(alert); }
                catch { /* 通知の失敗で生成・配信を止めない */ }
            }
    }

    public LlmUsageTotals Snapshot()
    {
        if (_reporter is null) return LlmUsageTotals.Unsupported;
        lock (_lock)
        {
            return new LlmUsageTotals(true, _responses, _withoutUsage, _incomplete, _input, _output, _cached, _reasoning, _budget?.Status());
        }
    }

    public void Dispose()
    {
        if (_reporter is not null) _reporter.UsageReported -= Record;
    }
}
