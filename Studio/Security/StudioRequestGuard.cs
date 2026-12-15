using System.Security.Cryptography;

namespace Medoz.Studio.Security;

/// <summary>要求の判定結果。</summary>
public sealed record GuardDecision(bool Allowed, int StatusCode, string? Reason)
{
    public static GuardDecision Allow { get; } = new(true, 200, null);
    public static GuardDecision Deny(string reason) => new(false, 403, reason);
}

/// <summary>
/// Studio のローカル操作保護 (design.md「投稿、障害、運用」/ TODO.md 第1段階)。
/// 127.0.0.1 待ち受けだけでは、ブラウザで開いた悪意ある Web ページからの要求 (CSRF) や
/// DNS リバインディングを防げないため、次を検証する:
/// - **Host**: 127.0.0.1 / localhost / [::1] + 待ち受けポートのみ (DNS リバインディング対策。全要求)
/// - **Origin**: 付いていれば同じ許可リストのオリジンのみ (別オリジンからの要求を拒否。全要求)
/// - **Sec-Fetch-Site**: cross-site なら拒否 (対応ブラウザでの追加防御)
/// - **操作トークン**: 状態を変える要求 (GET/HEAD/OPTIONS 以外) は <see cref="TokenHeader"/> が
///   起動ごとのランダムトークンと一致すること。トークンは同一オリジンの <c>GET /api/session</c> でだけ読める
///   (別オリジンのページは同一オリジンポリシーで応答を読めない)
/// 判定は純粋関数 <see cref="Evaluate"/> に分離してユニットテストする。
/// </summary>
public sealed class StudioRequestGuard
{
    /// <summary>操作トークンを載せるヘッダ名。</summary>
    public const string TokenHeader = "X-Studio-Token";

    private readonly HashSet<string> _allowedHosts;
    private readonly HashSet<string> _allowedOrigins;

    /// <summary>起動ごとに生成する操作トークン。画面・ログには出さない。</summary>
    public string Token { get; }

    public StudioRequestGuard(int port, string? token = null)
    {
        Token = token ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        string[] hosts = { $"127.0.0.1:{port}", $"localhost:{port}", $"[::1]:{port}" };
        _allowedHosts = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
        _allowedOrigins = new HashSet<string>(hosts.Select(h => "http://" + h), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>状態を変えない HTTP メソッドか。</summary>
    public static bool IsSafeMethod(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    public GuardDecision Evaluate(string method, string? host, string? origin, string? secFetchSite, string? token, bool sensitive = false)
    {
        if (string.IsNullOrEmpty(host) || !_allowedHosts.Contains(host))
        {
            return GuardDecision.Deny("許可されていない Host です");
        }
        if (!string.IsNullOrEmpty(origin) && !_allowedOrigins.Contains(origin))
        {
            return GuardDecision.Deny("許可されていない Origin です");
        }
        if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return GuardDecision.Deny("クロスサイト要求は受け付けません");
        }
        if ((sensitive || !IsSafeMethod(method)) && !FixedTimeEquals(token, Token))
        {
            return GuardDecision.Deny("操作トークンがありません (画面を再読み込みしてください)");
        }
        return GuardDecision.Allow;
    }

    private static bool FixedTimeEquals(string? a, string b)
    {
        if (a is null || a.Length != b.Length)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(a), System.Text.Encoding.ASCII.GetBytes(b));
    }

    /// <summary>ASP.NET Core のミドルウェアとして判定し、拒否なら 403 + JSON を返す。</summary>
    public async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var request = context.Request;
        GuardDecision decision = Evaluate(
            request.Method,
            request.Host.HasValue ? request.Host.Value : null,
            request.Headers.Origin.ToString() is { Length: > 0 } o ? o : null,
            request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } s ? s : null,
            request.Headers[TokenHeader].ToString() is { Length: > 0 } t ? t : null,
            sensitive: request.Path.StartsWithSegments("/api/memory"));
        if (!decision.Allowed)
        {
            context.Response.StatusCode = decision.StatusCode;
            await context.Response.WriteAsJsonAsync(new { error = decision.Reason });
            return;
        }
        await next();
    }
}
