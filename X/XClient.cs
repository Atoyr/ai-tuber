using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Net;

namespace Medoz.X;

/// <summary>
/// Main class for interacting with X API
/// </summary>
public class XClient
{
    private static readonly HttpClient DefaultHttp = new();
    private readonly HttpClient _httpClient;

    /// <summary>
    /// APIエンドポイントのベースURL
    /// </summary>
    private readonly string _baseUrl = "https://api.twitter.com/2";

    /// <summary>
    /// 認可エンドポイント
    /// </summary>
    private readonly string _authzEndpoint = "https://twitter.com/i/oauth2/authorize";

    private string _tokenEndpoint => $"{_baseUrl}/oauth2/token";
    private string _postTweetEndpoint => $"{_baseUrl}/tweets";

    private string _getMeEndpoint => $"{_baseUrl}/users/me";

    private readonly uint _tweetLength = 280;

    /// <summary>
    /// ローカルで立ち上げるサーバ
    /// </summary>
    private readonly string _domain = "http://localhost";

    /// <summary>
    /// ローカルで立ち上げるサーバのポート
    /// </summary>
    private readonly int _port = 18080;

    private string _redirectUrl => $"{_domain}:{_port}";

    private readonly SemaphoreSlim _authorization = new(1, 1);
    internal OAuth2Token? OAuth2AccessToken { get; private set; }

    /// <summary>
    /// OAuth 2.0 認証情報
    /// </summary>
    private readonly Session _session;

    /// <summary>
    /// スコープを設定する
    /// </summary>
    private Scopes _scopes { get; init; }

    /// <summary>
    /// Initializes a new instance of the XClient class with OAuth 2.0 User Context credentials
    /// </summary>
    /// <param name="clientId">OAuth 2.0 Client ID</param>
    /// <param name="clientSecret">OAuth 2.0 Client Secret</param>
    /// <param name="redirectUrl">OAuth 2.0 Redirect URL</param>
    public XClient(
        string clientId,
        string clientSecret,
        int port = 18080,
        string domain = "http://localhost",
        Scopes scopes = Scopes.tweet_read | Scopes.tweet_write | Scopes.users_read,
        HttpClient? httpClient = null)
    {
        _domain = domain;
        _port = port;
        _session = new Session(_redirectUrl, clientId, clientSecret);
        _scopes = scopes;
        _httpClient = httpClient ?? DefaultHttp;
    }

    public XClient(
        string clientId,
        string clientSecret,
        OAuth2Token accessToken,
        int port = 18080,
        string domain = "http://localhost",
        Scopes scopes = Scopes.tweet_read | Scopes.tweet_write | Scopes.users_read,
        HttpClient? httpClient = null)
        : this(clientId, clientSecret, port, domain, scopes, httpClient)
    {
        OAuth2AccessToken = accessToken;
    }

    public async Task<OAuth2Token> AuthzAsync(Action<string> authzRequestHandler, CancellationToken ct = default)
    {
        await _authorization.WaitAsync(ct);
        try
        {
            if (OAuth2AccessToken is not null) return OAuth2AccessToken;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var session = new Session(_redirectUrl, _session.ClientId, _session.ClientSecret);
            using var listener = new HttpListener();
            listener.Prefixes.Add(_redirectUrl + "/");
            listener.Start();
            authzRequestHandler(BuildAuthzUrl(session, _scopes));
            var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
            string? code = context.Request.QueryString["code"];
            bool valid = context.Request.IsLocal && context.Request.HttpMethod == "GET" &&
                context.Request.Url?.AbsolutePath == "/" && context.Request.QueryString["state"] == session.State &&
                context.Request.QueryString["error"] is null && !string.IsNullOrWhiteSpace(code);
            using (var response = context.Response)
            {
                response.StatusCode = valid ? 200 : 400;
                response.ContentType = "text/plain; charset=utf-8";
                byte[] message = Encoding.UTF8.GetBytes(valid ?
                    "認可応答を受け取りました。アプリに戻ってください。" : "認可応答を確認できません。");
                response.KeepAlive = false;
                response.ContentLength64 = message.Length;
                response.Headers["Cache-Control"] = "no-store";
                await response.OutputStream.WriteAsync(message, timeout.Token);
            }
            if (!valid) throw new InvalidOperationException("認可応答を確認できません。");
            return OAuth2AccessToken = await GetTokenAsync(code!, session, timeout.Token);
        }
        finally { _authorization.Release(); }
    }

    /// <summary>
    /// 認可エンドポイントのURLを構築する
    /// </summary>
    private string BuildAuthzUrl(Session session, Scopes scopes)
    {
        Dictionary<string, string> queryParams = new()
        {
            { "response_type", "code" },
            { "client_id", session.ClientId },
            { "redirect_uri", session.RedirectUri },
            { "scope", scopes.ToScopeString()},
            { "state", session.State },
            { "code_challenge", session.CodeChallenge },
            { "code_challenge_method", session.CodeChallengeMethod }
        };
        var queryString = string.Join("&", queryParams.Select(kvp =>
                $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));

        var endpoint = $"{_authzEndpoint}?{queryString}";

        return endpoint;
    }

    /// <summary>
    /// 認可コードを使用してアクセストークンを取得する
    /// </summary>
    /// <param name="code"></param>
    /// <param name="session"></param>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    private async Task<OAuth2Token> GetTokenAsync(
        string code,
        Session session, CancellationToken ct)
    {
        var body = new Dictionary<string, string>
        {
            { "grant_type", "authorization_code" },
            { "code", code },
            { "redirect_uri", session.RedirectUri },
            { "code_verifier", session.CodeVerifier },
        };
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{session.ClientId}:{session.ClientSecret}"));

        var content = new FormUrlEncodedContent(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", basic
        );
        request.Content = content;
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        var responseContent = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new Exception($"Failed to get access token ({(int)response.StatusCode}).");
        }

        var token = JsonSerializer.Deserialize<OAuth2Token>(responseContent);
        if (token is null || !string.Equals(token.TokenType, "bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(token.AccessToken) || !token.Scope.HasFlag(_scopes))
        {
            throw new InvalidOperationException("X のアクセストークンまたは許可範囲を確認できません。");
        }
        return token;
    }

    private HttpRequestMessage GenerateHttpRequest(string endpoint)
    {
        if (OAuth2AccessToken is null)
        {
            throw new Exception("Access token is not set");
        }

        var header = new AuthenticationHeaderValue("Bearer", OAuth2AccessToken.AccessToken);
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = header;

        return request;
    }

    /// <summary>
    /// Posts a tweet to the authenticated user's timeline
    /// </summary>
    /// <param name="text"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentException"></exception>
    public async Task<XResponse<PostTweetResponse>> PostTweetAsync(string text, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(text) && text.Length > _tweetLength)
        {
            throw new ArgumentException($"Tweet text cannot exceed {_tweetLength} characters", nameof(text));
        }

        using var request = GenerateHttpRequest(_postTweetEndpoint);
        var payload = new Dictionary<string, string>
        {
            { "text", text }
        };
        var jsonContent = JsonSerializer.Serialize(payload);
        var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        request.Content = content;

        return await SendAsync(request, (data, code) => new PostTweetResponse
        {
            Id = data.GetProperty("id").GetString(),
            StatusCode = code,
            IsSuccess = true,
        }, ct);
    }

    public async Task<XResponse<GetMeResponse>> GetMeAsync(CancellationToken ct = default)
    {
        using var request = GenerateHttpRequest(_getMeEndpoint);
        request.Method = HttpMethod.Get;
        return await SendAsync(request, (data, _) => data.Deserialize<GetMeResponse>()!, ct);
    }

    private async Task<XResponse<T>> SendAsync<T>(HttpRequestMessage request,
        Func<JsonElement, int, T> parse, CancellationToken ct)
    {
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        int code = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
            return new(code, default, "X API", $"HTTP {code}");
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("errors", out _) &&
                root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(id.GetString()))
                return new(code, parse(data, code));
        }
        catch (JsonException) { }
        return new(code, default, "X API", "Unconfirmed response");
    }
}
