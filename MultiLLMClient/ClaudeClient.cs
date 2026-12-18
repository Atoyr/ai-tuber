using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Medoz.MultiLLMClient;

public class ClaudeClient : ILLMClient, IChatClient, ILlmUsageReporter
{
    /// <inheritdoc />
    public event Action<LlmUsage>? UsageReported;

    private static readonly HttpClient DefaultHttp = new();
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly bool _enablePromptCache;
    private string _model { get; set; }
    private readonly string _apiEndpoint = "https://api.anthropic.com/v1/messages";

    public ClaudeClient(string apiKey, string modelName = "claude-sonnet-4-6", bool enablePromptCache = true)
        : this(apiKey, modelName, DefaultHttp, enablePromptCache)
    {
    }

    // テストから HttpClient (モックハンドラ) を注入するためのコンストラクタ
    public ClaudeClient(string apiKey, string modelName, HttpClient httpClient, bool enablePromptCache = true)
    {
        if(string.IsNullOrEmpty(apiKey))
        {
            throw new ArgumentNullException(nameof(apiKey), "API key cannot be null or empty");
        }
        _apiKey = apiKey;
        _model = modelName;
        _httpClient = httpClient;
        _enablePromptCache = enablePromptCache;
    }

    private HttpRequestMessage Request(HttpMethod method, string url, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Add("x-api-key", _apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");
        return request;
    }

    public void SetModel(string model)
    {
        _model = model;
    }

    public async Task<string> GenerateTextAsync(string systemPrompt, string userPrompt)
    {
        if (string.IsNullOrEmpty(userPrompt))
            throw new ArgumentNullException(nameof(userPrompt), "User prompt cannot be null or empty");

        // Create request payload
        var requestObject = new
        {
            model = _model,
            messages = new object[]
            {
                    new
                    {
                        role = "user",
                        content = userPrompt
                    }
            },
            system = systemPrompt,
            max_tokens = 1024,
            temperature = 0.7
        };

        var jsonContent = JsonSerializer.Serialize(requestObject);
        var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            // Send request to Claude API
            using var request = Request(HttpMethod.Post, _apiEndpoint, content);
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            // Parse response
            var responseJson = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(responseJson);

            ReportUsage(doc.RootElement, LlmOperation.Text);

            // Extract the generated text from response
            var contentElement = doc.RootElement.GetProperty("content");
            var generatedText = string.Empty;

            foreach (var part in contentElement.EnumerateArray())
            {
                if (part.TryGetProperty("type", out var typeProperty) &&
                    typeProperty.GetString() == "text" &&
                    part.TryGetProperty("text", out var textProperty))
                {
                    generatedText += textProperty.GetString();
                }
            }

            return generatedText;
        }
        catch (HttpRequestException ex)
        {
            throw new Exception($"API request failed: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new Exception($"Failed to parse API response: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new Exception($"Unexpected error: {ex.Message}", ex);
        }
    }

    public async Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
                                            int maxTokens = 300, CancellationToken ct = default)
    {
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("Messages cannot be null or empty", nameof(messages));

        var messageObjects = messages.Select(m => (object)new { role = m.ValidatedRole, content = m.Content }).ToArray();
        string jsonContent = BuildRequestJson(system, messageObjects, maxTokens, stream: false);

        return await SendAndParseTextAsync(jsonContent, LlmOperation.Chat, ct);
    }

    public async Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
                                                     int maxTokens = 150, CancellationToken ct = default)
    {
        if (image is null)
            throw new ArgumentNullException(nameof(image));

        var messageObjects = new object[]
        {
            new
            {
                role = "user",
                content = new object[]
                {
                    new
                    {
                        type = "image",
                        source = new { type = "base64", media_type = image.MediaType, data = image.Base64Data }
                    },
                    new { type = "text", text }
                }
            }
        };
        string jsonContent = BuildRequestJson(system, messageObjects, maxTokens, stream: false);

        return await SendAndParseTextAsync(jsonContent, LlmOperation.Vision, ct);
    }

    public async IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
                                                              int maxTokens = 300,
                                                              [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("Messages cannot be null or empty", nameof(messages));

        var messageObjects = messages.Select(m => (object)new { role = m.ValidatedRole, content = m.Content }).ToArray();
        string jsonContent = BuildRequestJson(system, messageObjects, maxTokens, stream: true);

        using var request = Request(HttpMethod.Post, _apiEndpoint,
            new StringContent(jsonContent, Encoding.UTF8, "application/json"));
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        // SSE: "event: xxx" 行と "data: {json}" 行が交互に流れてくる。
        // 使用量は message_start (入力) と message_delta (出力の累計) で届く。中断時も受け取った分は通知する
        var usage = new StreamUsage();
        bool completed = false;
        try
        {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (!line.StartsWith("data: "))
            {
                continue;
            }

            string data = line["data: ".Length..];
            string? text = null;
            bool stop = false;
            using (JsonDocument doc = JsonDocument.Parse(data))
            {
                var root = doc.RootElement;
                string? eventType = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                if (eventType == "error")
                {
                    string? errorType = root.TryGetProperty("error", out var error) && error.TryGetProperty("type", out var errorKind)
                        ? errorKind.GetString() : null;
                    throw new LlmProviderException(errorType switch
                    {
                        "overloaded_error" or "api_error" => LlmErrorKind.ServerError,
                        "rate_limit_error" => LlmErrorKind.RateLimited,
                        "authentication_error" or "permission_error" => LlmErrorKind.Authentication,
                        "invalid_request_error" or "not_found_error" or "request_too_large" => LlmErrorKind.InvalidRequest,
                        _ => LlmErrorKind.Unknown,
                    });
                }
                if (eventType == "message_start" && root.TryGetProperty("message", out var message) &&
                    message.TryGetProperty("usage", out var startUsage))
                {
                    usage.Apply(startUsage);
                }
                else if (eventType == "message_delta" && root.TryGetProperty("usage", out var deltaUsage))
                {
                    usage.Apply(deltaUsage);
                }
                if (eventType == "content_block_delta" &&
                    root.TryGetProperty("delta", out var delta) &&
                    delta.TryGetProperty("type", out var deltaType) &&
                    deltaType.GetString() == "text_delta" &&
                    delta.TryGetProperty("text", out var textProp))
                {
                    text = textProp.GetString();
                }
                else if (eventType == "message_stop")
                {
                    stop = true;
                }
            }

            if (!string.IsNullOrEmpty(text))
            {
                yield return text;
            }
            if (stop)
            {
                completed = true;
                yield break;
            }
        }
        throw new LlmProviderException(LlmErrorKind.Network); // EOF before message_stop is a truncated response.
        }
        finally
        {
            if (usage.Seen)
            {
                LlmUsageNotifier.Raise(UsageReported, usage.ToUsage(_model, completed));
            }
        }
    }

    /// <summary>ストリーミング中に届いた使用量 (後から届いた値で上書き。output_tokens は累計値)。</summary>
    private sealed class StreamUsage
    {
        private long? _input, _cacheCreation, _cacheRead, _output;
        public bool Seen { get; private set; }

        public void Apply(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object) return;
            Seen = true;
            _input = ReadLong(usage, "input_tokens") ?? _input;
            _cacheCreation = ReadLong(usage, "cache_creation_input_tokens") ?? _cacheCreation;
            _cacheRead = ReadLong(usage, "cache_read_input_tokens") ?? _cacheRead;
            _output = ReadLong(usage, "output_tokens") ?? _output;
        }

        public LlmUsage ToUsage(string model, bool completed)
            => new("claude", model, LlmOperation.Stream,
                   LlmUsageNotifier.Sum(_input, _cacheCreation, _cacheRead), _output, _cacheRead, null, completed, _cacheCreation);
    }

    private static long? ReadLong(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n)
            ? n : null;

    /// <summary>非ストリーミング応答の usage を通知する。usage が無い応答も「使用量なし」として通知する。</summary>
    private void ReportUsage(JsonElement root, LlmOperation operation)
    {
        long? input = null, cacheCreation = null, cacheRead = null, output = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            input = ReadLong(usage, "input_tokens");
            cacheCreation = ReadLong(usage, "cache_creation_input_tokens");
            cacheRead = ReadLong(usage, "cache_read_input_tokens");
            output = ReadLong(usage, "output_tokens");
        }
        LlmUsageNotifier.Raise(UsageReported, new LlmUsage("claude", _model, operation,
            LlmUsageNotifier.Sum(input, cacheCreation, cacheRead), output, cacheRead, CacheCreationTokens: cacheCreation));
    }

    private string BuildRequestJson(string system, object[] messages, int maxTokens, bool stream)
    {
        object systemField = _enablePromptCache && !string.IsNullOrEmpty(system)
            ? new object[]
            {
                new
                {
                    type = "text",
                    text = system,
                    cache_control = new { type = "ephemeral" },
                }
            }
            : system;
        var requestObject = new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["messages"] = messages,
            ["system"] = systemField,
            ["max_tokens"] = maxTokens,
        };
        if (stream)
        {
            requestObject["stream"] = true;
        }
        return JsonSerializer.Serialize(requestObject);
    }

    private async Task<string> SendAndParseTextAsync(string jsonContent, LlmOperation operation, CancellationToken ct)
    {
        var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            using var request = Request(HttpMethod.Post, _apiEndpoint, content);
            using var response = await _httpClient.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(responseJson);
            string text = ExtractText(doc.RootElement);
            ReportUsage(doc.RootElement, operation);
            return text;
        }
        catch (HttpRequestException ex)
        {
            throw new Exception($"API request failed: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new Exception($"Failed to parse API response: {ex.Message}", ex);
        }
    }

    private static string ExtractText(JsonElement root)
    {
        var builder = new StringBuilder();
        foreach (var part in root.GetProperty("content").EnumerateArray())
        {
            if (part.TryGetProperty("type", out var typeProperty) &&
                typeProperty.GetString() == "text" &&
                part.TryGetProperty("text", out var textProperty))
            {
                builder.Append(textProperty.GetString());
            }
        }
        return builder.ToString();
    }

    public async Task<IEnumerable<string>> GetModelsAsync()
    {
        try
        {
            // Claude APIにリクエスト送信
            using var request = Request(HttpMethod.Get, "https://api.anthropic.com/v1/models");
            using var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            // レスポンスの解析
            var responseJson = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(responseJson);

            var models = new List<string>();
            var modelsArray = doc.RootElement.GetProperty("data");

            foreach (var model in modelsArray.EnumerateArray())
            {
                if (model.TryGetProperty("id", out var nameProperty) && nameProperty.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nameProperty.GetString()))
                {
                    models.Add(nameProperty.GetString()!);
                }
            }

            return models;
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to retrieve Claude models: {ex.Message}", ex);
        }
    }
}
