using System.Net;
using System.Text;

namespace Medoz.MultiLLMClient.Tests;

/// <summary>
/// プロバイダが応答で報告したトークン使用量の通知 (実 API は呼ばない。応答の形は各プロバイダの公開仕様に合わせた合成値)。
/// </summary>
public sealed class UsageReportingTests
{
    private static readonly IReadOnlyList<ChatMessage> Hello = [new ChatMessage("user", "hello")];

    // ---- Claude ----

    [Fact]
    public async Task Claudeの非ストリーミングはキャッシュ分を含む入力と出力を通知する()
    {
        var client = new ClaudeClient("fake", "claude-sonnet-4-6", new HttpClient(new Handler(
            """{"content":[{"type":"text","text":"hi"}],"usage":{"input_tokens":10,"cache_creation_input_tokens":3,"cache_read_input_tokens":5,"output_tokens":7}}""")));
        var usages = Collect(client);

        Assert.Equal("hi", await client.GenerateAsync("sys", Hello));
        await client.GenerateWithImageAsync("sys", new ImageContent("image/jpeg", "AA=="), "look");

        Assert.Equal(2, usages.Count);
        Assert.Equal(new LlmUsage("claude", "claude-sonnet-4-6", LlmOperation.Chat, 18, 7, 5, CacheCreationTokens: 3), usages[0]);
        Assert.Equal(LlmOperation.Vision, usages[1].Operation);
    }

    [Fact]
    public async Task Claudeのストリーミングはmessage_startの入力とmessage_deltaの累計出力を通知する()
    {
        const string sse =
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":25,\"cache_read_input_tokens\":4,\"output_tokens\":1}}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"こん\"}}\n\n" +
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":15}}\n\n" +
            "data: {\"type\":\"message_stop\"}\n\n";
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler(sse)));
        var usages = Collect(client);

        await foreach (var _ in client.GenerateStreamAsync("sys", Hello)) { }

        var usage = Assert.Single(usages);
        Assert.Equal(LlmOperation.Stream, usage.Operation);
        Assert.Equal(29, usage.InputTokens);
        Assert.Equal(15, usage.OutputTokens);
        Assert.Equal(4, usage.CachedInputTokens);
        Assert.True(usage.Completed);
    }

    [Fact]
    public async Task Claudeのストリームが途中で切れても受け取った使用量を未完了として通知する()
    {
        const string sse =
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":25,\"output_tokens\":1}}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n\n";
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler(sse)));
        var usages = Collect(client);

        await Assert.ThrowsAsync<LlmProviderException>(async () =>
        {
            await foreach (var _ in client.GenerateStreamAsync("sys", Hello)) { }
        });

        var usage = Assert.Single(usages);
        Assert.False(usage.Completed);
        Assert.Equal(25, usage.InputTokens);
        Assert.Equal(1, usage.OutputTokens);
    }

    [Fact]
    public async Task 呼び出し側が途中で読むのをやめても使用量を通知する()
    {
        const string sse =
            "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":8,\"output_tokens\":1}}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"a\"}}\n\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"b\"}}\n\n";
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler(sse)));
        var usages = Collect(client);

        await foreach (var _ in client.GenerateStreamAsync("sys", Hello))
        {
            break;
        }

        Assert.False(Assert.Single(usages).Completed);
    }

    [Fact]
    public async Task HTTPエラーは使用量を通知しない()
    {
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler("""{"error":{}}""", HttpStatusCode.TooManyRequests)));
        var usages = Collect(client);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GenerateAsync("sys", Hello));

        Assert.Empty(usages);
    }

    [Fact]
    public async Task usageの無い応答は使用量なしとして通知し_0と誤読させない()
    {
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler("""{"content":[{"type":"text","text":"hi"}]}""")));
        using var meter = LlmUsageMeter.Attach(client);

        await client.GenerateAsync("sys", Hello);

        var totals = meter.Snapshot();
        Assert.True(totals.Supported);
        Assert.Equal(1, totals.Responses);
        Assert.Equal(1, totals.ResponsesWithoutUsage);
        Assert.Equal(0, totals.InputTokens);
    }

    // ---- Gemini ----

    [Fact]
    public async Task Geminiの非ストリーミングは思考トークンを出力に含めて通知する()
    {
        var client = new GeminiClient("fake", "gemini-2.5-flash", new HttpClient(new Handler(
            """{"candidates":[{"content":{"parts":[{"text":"hi"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":5,"thoughtsTokenCount":20,"cachedContentTokenCount":2,"totalTokenCount":37}}""")));
        var usages = Collect(client);

        await client.GenerateAsync("sys", Hello);

        Assert.Equal(new LlmUsage("gemini", "gemini-2.5-flash", LlmOperation.Chat, 12, 25, 2, 20), Assert.Single(usages));
    }

    [Fact]
    public async Task Geminiの安全性ブロックでも使用量は通知してから失敗する()
    {
        var client = new GeminiClient("fake", "m", new HttpClient(new Handler(
            """{"candidates":[{"finishReason":"SAFETY"}],"usageMetadata":{"promptTokenCount":12,"totalTokenCount":12}}""")));
        var usages = Collect(client);

        await Assert.ThrowsAsync<LlmProviderException>(() => client.GenerateAsync("sys", Hello));

        Assert.Equal(12, Assert.Single(usages).InputTokens);
    }

    [Fact]
    public async Task Geminiのストリーミングは最後のチャンクの累計値を1回だけ通知する()
    {
        const string sse =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"a\"}]}}],\"usageMetadata\":{\"promptTokenCount\":9,\"candidatesTokenCount\":1}}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"b\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":9,\"candidatesTokenCount\":6}}\n\n";
        var client = new GeminiClient("fake", "m", new HttpClient(new Handler(sse)));
        var usages = Collect(client);

        await foreach (var _ in client.GenerateStreamAsync("sys", Hello)) { }

        var usage = Assert.Single(usages);
        Assert.Equal((9L, 6L, true, LlmOperation.Stream), (usage.InputTokens!.Value, usage.OutputTokens!.Value, usage.Completed, usage.Operation));
    }

    [Fact]
    public async Task Geminiの200内エラーは使用量として数えない()
    {
        var client = new GeminiClient("fake", "m", new HttpClient(new Handler("""{"error":{"code":429}}""")));
        var usages = Collect(client);

        await Assert.ThrowsAsync<LlmProviderException>(() => client.GenerateAsync("sys", Hello));

        Assert.Empty(usages);
    }

    // ---- OpenAI (実 SDK 2.1.0 を fake HTTP で動かす) ----

    [Fact]
    public async Task OpenAIの非ストリーミングはSDKのusageを通知する()
    {
        var client = new OpenAIClient("fake", "gpt-4o", new HttpClient(new Handler(
            """{"id":"c1","object":"chat.completion","created":1,"model":"gpt-4o","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":4,"total_tokens":15,"prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":2}}}""")));
        var usages = Collect(client);

        Assert.Equal("hi", await client.GenerateAsync("sys", Hello));

        Assert.Equal(new LlmUsage("openai", "gpt-4o", LlmOperation.Chat, 11, 4, 3, 2), Assert.Single(usages));
    }

    [Fact]
    public async Task OpenAIのストリーミングはinclude_usageを要求し最後のチャンクのusageを通知する()
    {
        const string sse =
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"hi\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-4o\",\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":2,\"total_tokens\":22}}\n\n" +
            "data: [DONE]\n\n";
        var handler = new Handler(sse, contentType: "text/event-stream");
        var client = new OpenAIClient("fake", "gpt-4o", new HttpClient(handler));
        var usages = Collect(client);

        var text = new StringBuilder();
        await foreach (var chunk in client.GenerateStreamAsync("sys", Hello)) text.Append(chunk);

        Assert.Equal("hi", text.ToString());
        Assert.Contains("\"include_usage\":true", handler.LastRequestBody);
        var usage = Assert.Single(usages);
        Assert.Equal((20L, 2L, true), (usage.InputTokens!.Value, usage.OutputTokens!.Value, usage.Completed));
    }

    // ---- 計器 ----

    [Fact]
    public void 計器は通知を累計し_使用量を通知しないクライアントは非対応と示す()
    {
        using var unsupported = LlmUsageMeter.Attach(new object());
        Assert.False(unsupported.Snapshot().Supported);

        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 10, 5, 2));
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Stream, 4, 1, Completed: false));
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, null, null));

        Assert.Equal(new LlmUsageTotals(true, 3, 1, 1, 14, 6, 2, 0), meter.Snapshot());

        meter.Dispose();
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 100, 100));
        Assert.Equal(3, meter.Snapshot().Responses);
    }

    [Fact]
    public async Task 購読者の例外は生成結果に影響しない()
    {
        var client = new ClaudeClient("fake", "m", new HttpClient(new Handler(
            """{"content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""")));
        client.UsageReported += _ => throw new InvalidOperationException("observer bug");
        var usages = Collect(client);

        Assert.Equal("ok", await client.GenerateAsync("sys", Hello));
        Assert.Single(usages);
    }

    private static List<LlmUsage> Collect(ILlmUsageReporter reporter)
    {
        var list = new List<LlmUsage>();
        reporter.UsageReported += u => { lock (list) list.Add(u); };
        return list;
    }

    private sealed class FakeReporter : ILlmUsageReporter
    {
        public event Action<LlmUsage>? UsageReported;
        public void Raise(LlmUsage usage) => UsageReported?.Invoke(usage);
    }

    private sealed class Handler(string body, HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/json") : HttpMessageHandler
    {
        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) LastRequestBody = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };
        }
    }
}
