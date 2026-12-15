using Medoz.X;

namespace Medoz.TwitterBot.Tests;

public class XResponseTests
{
    private sealed class Handler(int status, string body, bool me = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer fake", request.Headers.Authorization!.ToString());
            Assert.Equal(me ? HttpMethod.Get : HttpMethod.Post, request.Method);
            Assert.Equal(me ? "/2/users/me" : "/2/tweets", request.RequestUri!.AbsolutePath);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task UserIdentityScopesAndCancellation()
    {
        var scopes = Scopes.users_read | Scopes.tweet_write;
        Assert.Equal("tweet.write users.read", scopes.ToScopeString());
        Assert.Equal(scopes, ScopesExtensions.FromScopeString(scopes.ToScopeString()));
        using var http = new HttpClient(new Handler(200,
            """{"data":{"id":"123","name":"Test","username":"testuser"}}""", true));
        var client = new XClient("", "", new OAuth2Token("bearer", 0, "fake", scopes, null), scopes: scopes, httpClient: http);
        var result = await client.GetMeAsync();
        Assert.True(result.IsSuccess);
        Assert.Equal("testuser", result.Content!.Username);
        Assert.Equal("123", result.Content.Id);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetMeAsync(canceled.Token));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("/2/oauth2/token", request.RequestUri!.AbsolutePath);
            Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
            string body = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("code=private-code", body);
            Assert.Contains("code_verifier=", body);
            return new HttpResponseMessage
            {
                Content = new StringContent("""{"token_type":"bearer","access_token":"private-token","scope":"users.read","expires_in":60}""")
            };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveAuthorizationChecksStateAndNeverEchoesCode(bool valid)
    {
        using var portReservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        portReservation.Start();
        int port = ((System.Net.IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();
        var handler = new TokenHandler();
        using var transport = new HttpClient(handler);
        using var loopback = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = new XClient("test", "private-secret", port, scopes: Scopes.users_read, httpClient: transport);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auth = client.AuthzAsync(url => started.SetResult(url), deadline.Token);
        var address = await started.Task.WaitAsync(deadline.Token);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(address).Query);
        Assert.Equal("users.read", query["scope"]);
        Assert.DoesNotContain("private-secret", address);
        var state = valid ? query["state"] : "mismatch";
        using var response = await loopback.GetAsync($"http://localhost:{port}/?state={state}&code=private-code", deadline.Token);
        Assert.Equal(valid, response.IsSuccessStatusCode);
        Assert.DoesNotContain("private-code", await response.Content.ReadAsStringAsync(deadline.Token));
        if (valid)
        {
            var token = await auth;
            Assert.Equal("private-token", token.AccessToken);
            Assert.DoesNotContain("private-token", token.ToString());
        }
        else await Assert.ThrowsAsync<InvalidOperationException>(() => auth);
        Assert.Equal(valid ? 1 : 0, handler.Calls);
    }

    [Theory]
    [InlineData(201, """{"data":{"id":"123"}}""", true)]
    [InlineData(200, """{"errors":[{"status":400}]}""", false)]
    [InlineData(200, """{"data":{}}""", false)]
    [InlineData(403, """{"status":403}""", false)]
    [InlineData(500, "unavailable", false)]
    [InlineData(201, "invalid", false)]
    public async Task RequiresHttpSuccessAndId(int status, string body, bool success)
    {
        using var http = new HttpClient(new Handler(status, body));
        var token = new OAuth2Token("bearer", 0, "fake", Scopes.tweet_write, null);
        var client = new XClient("", "", token, httpClient: http);
        var result = await client.PostTweetAsync("test");
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(success, result.IsSuccess);
        if (success) Assert.Equal("123", result.Content!.Id);
    }
}
