using Medoz.AiTuber.Core;
using Medoz.X;

namespace Medoz.TwitterBot;

/// <summary>投稿先の抽象化。dry-run と実投稿を差し替えられるようにする。</summary>
public interface ITweetPoster
{
    Task PostAsync(string text, CancellationToken ct = default);

    async Task<string?> PostWithIdAsync(string text, CancellationToken ct = default)
    {
        await PostAsync(text, ct);
        return null;
    }
}

/// <summary>実投稿せずコンソール表示のみ (Python版 TWEET_DRY_RUN 相当のデフォルト挙動)</summary>
public sealed class DryRunTweetPoster : ITweetPoster
{
    public Task PostAsync(string text, CancellationToken ct = default)
    {
        Console.WriteLine($"[DRY RUN] 投稿内容: {text}");
        return Task.CompletedTask;
    }
}

/// <summary>既存 <see cref="XClient"/> を使った実投稿 (TWEET_DRY_RUN=0 のときのみ使用)</summary>
public sealed class XTweetPoster : ITweetPoster
{
    private readonly XClient _client;

    public XTweetPoster(XClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>環境変数由来の設定から XClient を組み立てる</summary>
    public static XTweetPoster FromConfig(AppConfig config)
    {
        // 事前に取得済みのアクセストークンを使う (対話認可フローはここでは行わない)
        var token = new OAuth2Token(
            TokenType: "bearer",
            ExpiresIn: 0,
            AccessToken: config.XAccessToken,
            Scope: Scopes.tweet_read | Scopes.tweet_write | Scopes.users_read,
            RefreshToken: null);
        var client = new XClient("", "", token);
        return new XTweetPoster(client);
    }

    public Task PostAsync(string text, CancellationToken ct = default) => PostWithIdAsync(text, ct);

    public async Task<string?> PostWithIdAsync(string text, CancellationToken ct = default)
    {
        // 送信前の中止は「送っていない」= 失敗確定
        if (ct.IsCancellationRequested)
        {
            throw new PublishRejectedException("送信前に中止しました");
        }
        // タイムアウト・通信断 (HttpRequestException / TaskCanceledException) はそのまま伝播 = 成否不明
        var response = await _client.PostTweetAsync(text, ct);
        if (!response.IsSuccess)
        {
            string message = $"ツイート投稿に失敗しました ({response.StatusCode}): {response.ErrorTitle} - {response.ErrorMessage}";
            throw ClassifyFailure(response.StatusCode, message);
        }
        return response.Content!.Id;
    }

    /// <summary>
    /// X API のエラー応答を分類する。4xx (認証・権限・重複・レート制限など) は相手が明示的に拒否した = 投稿されていない。
    /// 5xx は相手側で処理されたかどうか分からないため成否不明 (自動再送しない)。
    /// </summary>
    public static Exception ClassifyFailure(int statusCode, string message)
        => statusCode is >= 400 and < 500
            ? new PublishRejectedException(message)
            : new InvalidOperationException(message);
}
