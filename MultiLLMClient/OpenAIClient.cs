using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Net.Http.Headers;
using OpenAI.Chat;
using System.ClientModel;
using System.ClientModel.Primitives;
// Medoz.MultiLLMClient.ChatMessage (IChatClient.cs) との名前衝突を回避する
using OpenAIChatMessage = OpenAI.Chat.ChatMessage;


namespace Medoz.MultiLLMClient;

public class OpenAIClient : ILLMClient, IChatClient, ILlmUsageReporter
{
    /// <inheritdoc />
    public event Action<LlmUsage>? UsageReported;

    private readonly string _apiKey;
    private string _model { get; set; }
    private ChatClient? _client;

    private static readonly HttpClient DefaultHttp = new();
    private readonly HttpClient _httpClient;
    private readonly string _apiEndpoint = "https://api.openai.com/v1/models";

    public OpenAIClient(string apiKey, string model = "gpt-4o", HttpClient? httpClient = null)
    {
        _apiKey = apiKey;
        _model = model;
        _httpClient = httpClient ?? DefaultHttp;
    }

    public void SetModel(string model)
    {
        _model = model;
        _client = null; // 次回呼び出し時に新しいモデルで作り直す
    }

    private ChatClient GetClient()
        => _client ??= new ChatClient(_model, new ApiKeyCredential(_apiKey), new global::OpenAI.OpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(_httpClient),
            // The SDK otherwise retries 429/5xx internally, violating the provider contract and turn budget.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        });

    /// <summary>system + 会話履歴を OpenAI のメッセージ列に変換する</summary>
    private static OpenAIChatMessage[] BuildMessages(string system, IReadOnlyList<ChatMessage> messages)
    {
        var result = new List<OpenAIChatMessage> { OpenAIChatMessage.CreateSystemMessage(system) };
        foreach (var m in messages)
        {
            result.Add(m.ValidatedRole == "assistant"
                ? OpenAIChatMessage.CreateAssistantMessage(m.Content)
                : OpenAIChatMessage.CreateUserMessage(m.Content));
        }
        return result.ToArray();
    }

    public async Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
                                            int maxTokens = 300, CancellationToken ct = default)
    {
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("Messages cannot be null or empty", nameof(messages));

        var options = new ChatCompletionOptions { MaxOutputTokenCount = maxTokens };
        var response = await GetClient().CompleteChatAsync(BuildMessages(system, messages), options, ct);
        Report(response.Value.Usage, LlmOperation.Chat, completed: true);
        return string.Concat(response.Value.Content.Select(part => part.Text));
    }

    public async Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
                                                     int maxTokens = 150, CancellationToken ct = default)
    {
        if (image is null)
            throw new ArgumentNullException(nameof(image));

        var imageBytes = BinaryData.FromBytes(Convert.FromBase64String(image.Base64Data));
        var userMessage = OpenAIChatMessage.CreateUserMessage(
            ChatMessageContentPart.CreateImagePart(imageBytes, image.MediaType),
            ChatMessageContentPart.CreateTextPart(text));

        var chatMessages = new OpenAIChatMessage[]
        {
            OpenAIChatMessage.CreateSystemMessage(system),
            userMessage,
        };

        var options = new ChatCompletionOptions { MaxOutputTokenCount = maxTokens };
        var response = await GetClient().CompleteChatAsync(chatMessages, options, ct);
        Report(response.Value.Usage, LlmOperation.Vision, completed: true);
        return string.Concat(response.Value.Content.Select(part => part.Text));
    }

    public async IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
                                                              int maxTokens = 300,
                                                              [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("Messages cannot be null or empty", nameof(messages));

        var options = new ChatCompletionOptions { MaxOutputTokenCount = maxTokens };
        var updates = GetClient().CompleteChatStreamingAsync(BuildMessages(system, messages), options, ct);

        // SDK はストリーミング要求に stream_options.include_usage を付け、最後のチャンクで usage を返す
        ChatTokenUsage? usage = null;
        bool completed = false;
        try
        {
            await foreach (var update in updates.WithCancellation(ct))
            {
                if (update.Usage is not null)
                {
                    usage = update.Usage;
                }
                foreach (var part in update.ContentUpdate)
                {
                    if (!string.IsNullOrEmpty(part.Text))
                    {
                        yield return part.Text;
                    }
                }
            }
            completed = true;
        }
        finally
        {
            // 終端まで読めたのに usage が無い (stream_options 非対応の互換サーバ等) 場合は「使用量なし」として通知
            if (usage is not null || completed)
            {
                Report(usage, LlmOperation.Stream, completed);
            }
        }
    }

    private void Report(ChatTokenUsage? usage, LlmOperation operation, bool completed)
        => LlmUsageNotifier.Raise(UsageReported, usage is null
            ? new LlmUsage("openai", _model, operation, null, null, Completed: completed)
            : new LlmUsage("openai", _model, operation,
                usage.InputTokenCount, usage.OutputTokenCount,
                usage.InputTokenDetails?.CachedTokenCount,
                usage.OutputTokenDetails?.ReasoningTokenCount,
                completed));

    public async Task<string> GenerateTextAsync(string systemPrompt, string userPrompt)
    {
        var client = GetClient();

        var messages = new OpenAIChatMessage[]
        {
            OpenAIChatMessage.CreateSystemMessage(systemPrompt),
            OpenAIChatMessage.CreateUserMessage(userPrompt)
        };

        var response = await client.CompleteChatAsync(messages);
        var completion = response.Value;
        Report(completion.Usage, LlmOperation.Text, completed: true);
        if (completion.Content.Count == 0) throw new LlmProviderException(LlmErrorKind.InvalidRequest);
        var message = completion.Content[0];
        return message.Text;
    }
    public async Task<IEnumerable<string>> GetModelsAsync()
    {
        try
        {
            // OpenAI APIにリクエスト送信
            using var request = new HttpRequestMessage(HttpMethod.Get, _apiEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            // レスポンスの解析
            var responseJson = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(responseJson);

            var models = new List<string>();
            var dataArray = doc.RootElement.GetProperty("data");

            foreach (var model in dataArray.EnumerateArray())
            {
                if (model.TryGetProperty("id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idProperty.GetString()))
                {
                    models.Add(idProperty.GetString()!);
                }
            }

            return models;
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to retrieve OpenAI models: {ex.Message}", ex);
        }
    }
}
