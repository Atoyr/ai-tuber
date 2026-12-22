using System.Net;
using System.Text;
using System.Text.Json;
using Medoz.MultiLLMClient;

namespace Medoz.MultiLLMClient.Tests;

public class OpenAiCompatibleClientTests
{
    [Fact]
    public async Task GenerateAsync_SendsAuthHeader_ParsesReply_AndReportsUsage()
    {
        HttpRequestMessage? captured = null;
        string? body = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            captured = req;
            body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "choices": [{"finish_reason": "stop", "message": {"content": "やっほー！"}}],
                      "usage": {"prompt_tokens": 42, "completion_tokens": 11}
                    }
                    """, Encoding.UTF8, "application/json")
            };
        });

        var client = new OpenAiCompatibleClient(new OpenAiCompatibleOptions
        {
            BaseAddress = new Uri("http://127.0.0.1:5118/v1/"),
            Model = "local-model",
            ApiKey = "secret-local",
            MaxTokensCap = 128,
            RepeatPenalty = 1.1,
            SystemSuffix = "追加ルール",
        }, new HttpClient(handler));

        LlmUsage? usage = null;
        client.UsageReported += u => usage = u;

        string reply = await client.GenerateAsync("人格", [new ChatMessage("user", "こんにちは")], maxTokens: 300);

        Assert.Equal("やっほー！", reply);
        Assert.Equal("http://127.0.0.1:5118/v1/chat/completions", captured!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer secret-local", captured.Headers.Authorization!.ToString());
        Assert.NotNull(usage);
        Assert.Equal("local", usage!.Provider);
        Assert.Equal("local-model", usage.Model);
        Assert.Equal(42, usage.InputTokens);
        Assert.Equal(11, usage.OutputTokens);

        using var doc = JsonDocument.Parse(body!);
        Assert.Equal(128, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(1.1, doc.RootElement.GetProperty("repeat_penalty").GetDouble(), 2);
        Assert.Contains("追加ルール", doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{"content":"途中"}}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"content":"<think>内緒</think>"}}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"content":"<|im_end|>"}}]}""")]
    public async Task GenerateAsync_DropsTruncatedEmptyOrReasoningLeakReplies(string json)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        var client = new OpenAiCompatibleClient(new OpenAiCompatibleOptions { Model = "local" }, new HttpClient(handler));

        string reply = await client.GenerateAsync("sys", [new ChatMessage("user", "hi")]);
        Assert.Equal(string.Empty, reply);
    }

    [Fact]
    public async Task GenerateWithImagesAsync_FormatsTimedFramesAndValidatesOrder()
    {
        string? body = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"変化したよ\nすごい"}}]}""",
                    Encoding.UTF8, "application/json")
            };
        });
        var client = new OpenAiCompatibleClient(new OpenAiCompatibleOptions
        {
            Model = "vision-model",
            SingleLineVisionReply = true,
            MultiFrameInstruction = "変化を話して",
        }, new HttpClient(handler));

        TimedImage[] frames =
        [
            new(TimeSpan.FromSeconds(-2), new("image/jpeg", "QQ==")),
            new(TimeSpan.FromSeconds(-0.5), new("image/jpeg", "Qg==")),
            new(TimeSpan.Zero, new("image/jpeg", "Qw==")),
        ];
        string reply = await client.GenerateWithImagesAsync("sys", frames, "履歴", 200, CancellationToken.None);

        Assert.Equal("変化したよすごい", reply);
        using var doc = JsonDocument.Parse(body!);
        var parts = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(7, parts.GetArrayLength());
        Assert.Contains("変化を話して", parts[6].GetProperty("text").GetString());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateWithImagesAsync("sys", [frames[1], frames[0], frames[2]], "履歴", 200, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsUnknownRoleBeforeHttpAndChecksModelReadiness()
    {
        int calls = 0;
        var handler = new StubHandler((req, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"my-local"}]}""", Encoding.UTF8, "application/json")
            });
        });
        var client = new OpenAiCompatibleClient(new OpenAiCompatibleOptions { Model = "my-local" }, new HttpClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync("sys", [new("tool", "bad")]));
        Assert.Equal(0, calls);

        Assert.True(await client.IsModelReadyAsync());
        Assert.Equal(["my-local"], (await client.GetModelsAsync()).ToArray());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
