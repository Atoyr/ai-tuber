using System.Net;
using System.Text;
using Medoz.MultiLLMClient;

namespace Medoz.MultiLLMClient.Tests;

/// <summary>プロバイダ契約 (機能差・失敗分類) のテスト。実際の API は呼ばない。</summary>
public class ProviderContractTests
{
    [Theory]
    [InlineData("claude")]
    [InlineData("Gemini")]
    [InlineData("openai")]
    public void 各プロバイダは画像とストリーミングを実装し_使用量を通知すると明示する(string provider)
    {
        var contract = LlmProviderContracts.For(provider);

        Assert.True(contract.SupportsVision);
        Assert.True(contract.SupportsStreaming);
        Assert.True(contract.ReportsUsage);
        Assert.False(string.IsNullOrEmpty(contract.TimeoutNote));
        Assert.Contains("429", contract.RateLimitNote);
    }

    [Fact]
    public void 画像非対応モデルは上書きで画像入力を無効にでき_未知のプロバイダは拒否する()
    {
        Assert.False(LlmProviderContracts.For("claude", visionOverride: false).SupportsVision);
        Assert.True(LlmProviderContracts.For("claude", visionOverride: true).SupportsVision);
        Assert.Throws<ArgumentException>(() => LlmProviderContracts.For("unknown"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, LlmErrorKind.RateLimited, true)]
    [InlineData(HttpStatusCode.Unauthorized, LlmErrorKind.Authentication, false)]
    [InlineData(HttpStatusCode.BadRequest, LlmErrorKind.InvalidRequest, false)]
    [InlineData(HttpStatusCode.InternalServerError, LlmErrorKind.ServerError, true)]
    [InlineData((HttpStatusCode)529, LlmErrorKind.ServerError, true)]
    public async Task Claudeの失敗はラップされていてもHTTPステータスで分類できる(HttpStatusCode status, LlmErrorKind expected, bool transient)
    {
        var client = new ClaudeClient("key", "claude-sonnet-4-6", new HttpClient(new StatusHandler(status)));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GenerateAsync("sys", [new ChatMessage("user", "hi")], ct: CancellationToken.None));

        Assert.Equal(expected, LlmErrorClassifier.Classify(ex));
        Assert.Equal(transient, LlmErrorClassifier.IsTransient(expected));
    }

    [Fact]
    public async Task Geminiの画像要求の失敗も同じ分類になる()
    {
        var client = new GeminiClient("key", "gemini-2.5-flash", new HttpClient(new StatusHandler(HttpStatusCode.TooManyRequests)));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.GenerateWithImageAsync("sys", new ImageContent("image/jpeg", "AA=="), "text"));

        Assert.Equal(LlmErrorKind.RateLimited, LlmErrorClassifier.Classify(ex));
    }

    [Fact]
    public void 期限切れ_停止_通信断_非対応を区別する()
    {
        Assert.Equal(LlmErrorKind.Timeout, LlmErrorClassifier.Classify(new TaskCanceledException()));
        Assert.Equal(LlmErrorKind.Cancelled, LlmErrorClassifier.Classify(new OperationCanceledException(), callerCancelled: true));
        Assert.Equal(LlmErrorKind.Network, LlmErrorClassifier.Classify(new HttpRequestException("refused")));
        Assert.Equal(LlmErrorKind.Unsupported, LlmErrorClassifier.Classify(new NotSupportedException("vision")));
        Assert.Equal(LlmErrorKind.Unknown, LlmErrorClassifier.Classify(new InvalidOperationException()));
        Assert.Equal(LlmErrorKind.Cancelled, LlmErrorClassifier.Classify(new Exception("wrapped", new OperationCanceledException()), callerCancelled: true));
        Assert.Equal(LlmErrorKind.Network, LlmErrorClassifier.Classify(new Exception("outer", new Exception("inner", new HttpRequestException()))));
    }

    [Theory]
    [InlineData(401, LlmErrorKind.Authentication)]
    [InlineData(403, LlmErrorKind.Authentication)]
    [InlineData(400, LlmErrorKind.InvalidRequest)]
    [InlineData(408, LlmErrorKind.Timeout)]
    [InlineData(429, LlmErrorKind.RateLimited)]
    [InlineData(500, LlmErrorKind.ServerError)]
    [InlineData(503, LlmErrorKind.ServerError)]
    public async Task RealOpenAiSdkErrorsAreClassifiedWithoutHiddenRetries(int status, LlmErrorKind expected)
    {
        var handler = new CountingStatusHandler((HttpStatusCode)status);
        var client = new OpenAIClient("fake-key", "gpt-4o", new HttpClient(handler));
        for (int mode = 0; mode < 3; mode++)
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                if (mode == 0) await client.GenerateAsync("sys", [new ChatMessage("user", "hello")]);
                else if (mode == 1) await client.GenerateWithImageAsync("sys", new ImageContent("image/jpeg", "AA=="), "image");
                else await foreach (var _ in client.GenerateStreamAsync("sys", [new ChatMessage("user", "hello")])) { }
            });
            Assert.IsAssignableFrom<System.ClientModel.ClientResultException>(ex);
            Assert.Equal(expected, LlmErrorClassifier.Classify(new Exception("wrapper", ex)));
            Assert.Equal(mode + 1, handler.Calls);
        }
    }

    private sealed class CountingStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("""{"error":{"message":"synthetic failure","type":"test_error","code":"test"}}""", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":{"message":"x"}}""", Encoding.UTF8, "application/json"),
            });
    }

    private sealed class Models : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/models", request.RequestUri!.AbsoluteUri);
            Assert.DoesNotContain("secret", request.RequestUri.AbsoluteUri);
            var (name, value) = request.RequestUri.Host switch
            {
                "api.anthropic.com" => ("x-api-key", "claude-secret"),
                "api.openai.com" => ("Authorization", "Bearer openai-secret"),
                "generativelanguage.googleapis.com" => ("x-goog-api-key", "gemini-secret"),
                _ => throw new InvalidOperationException()
            };
            Assert.Equal(value, Assert.Single(request.Headers.GetValues(name)));
            Assert.Single(request.Headers.Where(h => h.Key.ToLowerInvariant() is "authorization" or "x-api-key" or "x-goog-api-key"));
            return Task.FromResult(new HttpResponseMessage {
                Content = new StringContent(name == "x-goog-api-key"
                    ? """{"models":[{"name":"models/sample"}]}"""
                    : """{"data":[{"id":"sample"}]}""")
            });
        }
    }

    [Fact]
    public async Task SharedTransportKeepsCredentialsLocalAndRejectsUnknownRolesBeforeSending()
    {
        var handler = new Models();
        using var http = new HttpClient(handler);
        IChatClient[] providers = [
            new ClaudeClient("claude-secret", "a", http),
            new OpenAIClient("openai-secret", "b", http),
            new GeminiClient("gemini-secret", "c", http)
        ];
        foreach (var client in providers)
        {
            Assert.Equal("sample", Assert.Single(await client.GetModelsAsync()));
            await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync("", [new("tool", "ignore")]));
        }
        Assert.Empty(http.DefaultRequestHeaders);
        Assert.Equal(3, handler.Calls);
    }
}
