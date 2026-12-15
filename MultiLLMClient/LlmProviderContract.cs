using System.Net;
using System.Net.Sockets;

namespace Medoz.MultiLLMClient;

/// <summary>
/// LLM プロバイダごとの機能差と制約の明示 (TODO.md 第3段階「プロバイダ契約」)。
/// 値はこのリポジトリのクライアント実装 (<see cref="ClaudeClient"/> / <see cref="GeminiClient"/> /
/// <see cref="OpenAIClient"/>) が何をしているかに基づく。実際に画像を受け付けるかはモデル次第なので、
/// 画像非対応のモデルを使う場合は <c>visionOverride: false</c> (環境変数 <c>LLM_VISION=0</c>) で明示する。
/// </summary>
/// <param name="Provider">claude / gemini / openai。</param>
/// <param name="SupportsStreaming">GenerateStreamAsync が逐次トークンを返すか。</param>
/// <param name="SupportsVision">GenerateWithImageAsync で画像を送るか (モデルが非対応なら false に上書きする)。</param>
/// <param name="ReportsUsage">クライアントがプロバイダ報告のトークン使用量を <see cref="ILlmUsageReporter"/> で通知するか。</param>
/// <param name="TimeoutNote">期限の扱い。</param>
/// <param name="RateLimitNote">レート制限時の挙動。</param>
public sealed record LlmProviderContract(
    string Provider,
    bool SupportsStreaming,
    bool SupportsVision,
    bool ReportsUsage,
    string TimeoutNote,
    string RateLimitNote);

/// <summary>プロバイダ契約の一覧。</summary>
public static class LlmProviderContracts
{
    private const string Timeout =
        "クライアントは呼び出し側の CancellationToken に従う。期限は呼び出し側 (配信 1 ターン・実況 1 回) が設定する";

    private const string RateLimit =
        "HTTP 429 を RateLimited に分類して返す。自動再試行はしない (呼び出し側が次のターンまで待つ)";

    /// <summary>
    /// プロバイダの契約を返す。未知のプロバイダは <see cref="ArgumentException"/>。
    /// </summary>
    /// <param name="visionOverride">モデルが画像非対応のとき false を渡すと SupportsVision を落とす。</param>
    public static LlmProviderContract For(string provider, bool? visionOverride = null)
    {
        string key = (provider ?? string.Empty).Trim().ToLowerInvariant();
        LlmProviderContract contract = key switch
        {
            // Messages API: SSE ストリーミング・base64 画像ブロックを実装済み
            "claude" => new LlmProviderContract("claude", true, true, true, Timeout, RateLimit),
            // generateContent / streamGenerateContent(alt=sse)・inline_data 画像を実装済み
            "gemini" => new LlmProviderContract("gemini", true, true, true, Timeout, RateLimit),
            // OpenAI SDK の CompleteChatStreamingAsync・画像パートを実装済み
            "openai" => new LlmProviderContract("openai", true, true, true, Timeout, RateLimit),
            _ => throw new ArgumentException($"未知の LLM プロバイダです: {provider} (claude / gemini / openai)", nameof(provider)),
        };
        return visionOverride is bool vision ? contract with { SupportsVision = contract.SupportsVision && vision } : contract;
    }
}

/// <summary>LLM 呼び出しの失敗分類。</summary>
public enum LlmErrorKind
{
    /// <summary>呼び出し側が停止した (エラーではない)。</summary>
    Cancelled,

    /// <summary>期限切れ・応答なし。</summary>
    Timeout,

    /// <summary>レート制限 (HTTP 429)。</summary>
    RateLimited,

    /// <summary>認証・権限 (HTTP 401 / 403)。設定の見直しが必要。</summary>
    Authentication,

    /// <summary>要求の不備 (HTTP 400 / 404 / 413 / 422 等)。モデル名・入力サイズ・画像非対応など。</summary>
    InvalidRequest,

    /// <summary>プロバイダ側の障害 (HTTP 5xx / 529)。</summary>
    ServerError,

    /// <summary>通信断・名前解決失敗など。</summary>
    Network,

    /// <summary>この機能に対応していない (画像非対応など)。</summary>
    Unsupported,

    /// <summary>分類できない。</summary>
    Unknown,
}

/// <summary>A provider can report a failure inside a successful HTTP/SSE response. Never echo its payload.</summary>
public sealed class LlmProviderException(LlmErrorKind kind) : Exception($"LLM provider failure ({kind})")
{
    public LlmErrorKind Kind { get; } = kind;
}

/// <summary>
/// LLM クライアントの例外を <see cref="LlmErrorKind"/> に分類する純粋ロジック。
/// クライアントは HttpRequestException をラップして投げることがあるため、内側の例外もたどる。
/// </summary>
public static class LlmErrorClassifier
{
    /// <param name="ex">発生した例外。</param>
    /// <param name="callerCancelled">呼び出し側 (セッション停止) のキャンセルか。true なら Cancelled。</param>
    public static LlmErrorKind Classify(Exception ex, bool callerCancelled = false)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (callerCancelled && ex is OperationCanceledException)
        {
            return LlmErrorKind.Cancelled;
        }

        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case LlmProviderException provider:
                    return provider.Kind;
                case NotSupportedException:
                    return LlmErrorKind.Unsupported;
                case TimeoutException:
                case OperationCanceledException:
                    return callerCancelled ? LlmErrorKind.Cancelled : LlmErrorKind.Timeout;
                case HttpRequestException http when http.StatusCode is HttpStatusCode status:
                    return FromStatus((int)status);
                case SocketException:
                    return LlmErrorKind.Network;
                case System.ClientModel.ClientResultException sdk when sdk.Status > 0:
                    return FromStatus(sdk.Status);
            }
        }
        return ContainsHttpFailure(ex)
            ? LlmErrorKind.Network
            : LlmErrorKind.Unknown;
    }

    private static bool ContainsHttpFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is HttpRequestException) return true;
        return false;
    }

    /// <summary>HTTP ステータスからの分類。</summary>
    public static LlmErrorKind FromStatus(int status) => status switch
    {
        429 => LlmErrorKind.RateLimited,
        401 or 403 => LlmErrorKind.Authentication,
        408 => LlmErrorKind.Timeout,
        >= 500 => LlmErrorKind.ServerError,
        >= 400 => LlmErrorKind.InvalidRequest,
        _ => LlmErrorKind.Unknown,
    };

    /// <summary>
    /// 同じ入力をすぐ再試行して意味があるか。配信では自動再試行せず次のターンに進むので、
    /// これは「次の機会に同じ種類の要求を出してよいか」の目安として使う。
    /// </summary>
    public static bool IsTransient(LlmErrorKind kind)
        => kind is LlmErrorKind.Timeout or LlmErrorKind.RateLimited or LlmErrorKind.ServerError or LlmErrorKind.Network;

    /// <summary>運用者向けの短い説明。</summary>
    public static string Describe(LlmErrorKind kind) => kind switch
    {
        LlmErrorKind.Cancelled => "停止されました",
        LlmErrorKind.Timeout => "期限切れ (応答なし)",
        LlmErrorKind.RateLimited => "レート制限 (429)",
        LlmErrorKind.Authentication => "認証エラー (API キーと権限を確認してください)",
        LlmErrorKind.InvalidRequest => "要求エラー (モデル名・入力サイズ・画像対応を確認してください)",
        LlmErrorKind.ServerError => "プロバイダ側の障害",
        LlmErrorKind.Network => "通信エラー",
        LlmErrorKind.Unsupported => "非対応の機能",
        _ => "不明なエラー",
    };
}
