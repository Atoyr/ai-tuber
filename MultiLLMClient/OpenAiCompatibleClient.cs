using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Medoz.MultiLLMClient;

/// <summary>
/// OpenAI 互換 API (llama-server / vLLM / Ollama 等) の共通設定。
/// </summary>
public sealed record OpenAiCompatibleOptions
{
    public Uri BaseAddress { get; init; } = new("http://127.0.0.1:5118/v1/");
    public string Model { get; init; } = "local";
    public string ProviderName { get; init; } = "local";
    public string? ApiKey { get; init; }
    public double Temperature { get; init; } = 0.7;
    public double? RepeatPenalty { get; init; }
    public int? MaxTokensCap { get; init; }
    public bool RequireStopFinishReason { get; init; } = true;
    public bool StripReasoningLeak { get; init; } = true;
    public bool SingleLineVisionReply { get; init; }
    public string? SystemSuffix { get; init; }
    public string? MultiFrameInstruction { get; init; }
}

/// <summary>
/// OpenAI 互換 `/v1/chat/completions` エンドポイント共通クライアント。
/// テキスト対話・単一画像・複数フレーム画像比較 (<see cref="IImageSequenceClient"/>)・トークン使用量通知 (<see cref="ILlmUsageReporter"/>) に対応する。
/// </summary>
public class OpenAiCompatibleClient : IImageSequenceClient, ILlmUsageReporter
{
    private static readonly HttpClient DefaultHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly HttpClient _http;
    private readonly OpenAiCompatibleOptions _options;
    private string _model;

    /// <inheritdoc />
    public event Action<LlmUsage>? UsageReported;

    public OpenAiCompatibleClient(OpenAiCompatibleOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BaseAddress is null || !options.BaseAddress.IsAbsoluteUri)
            throw new ArgumentException("BaseAddress must be an absolute URI.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Model))
            throw new ArgumentException("Model cannot be null or empty.", nameof(options));

        _options = options with
        {
            BaseAddress = options.BaseAddress.AbsoluteUri.EndsWith('/')
                ? options.BaseAddress
                : new Uri(options.BaseAddress.AbsoluteUri + "/"),
        };
        _model = options.Model;
        _http = httpClient ?? DefaultHttp;
    }

    public string Model => _model;

    public void SetModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Model cannot be null or empty.", nameof(model));
        _model = model;
    }

    public async Task<IEnumerable<string>> GetModelsAsync()
    {
        using var request = CreateHttpRequest(HttpMethod.Get, "models");
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        if (doc is null || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];
        var models = new List<string>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } name)
                models.Add(name);
        }
        return models;
    }

    /// <summary>対象モデルがエンドポイントで提供されているか短時間で確認する。</summary>
    public async Task<bool> IsModelReadyAsync(CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(3));
        try
        {
            using var request = CreateHttpRequest(HttpMethod.Get, "models");
            using var response = await _http.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cts.Token);
            return doc?.RootElement.TryGetProperty("data", out var data) == true
                && data.ValueKind == JsonValueKind.Array
                && data.EnumerateArray().Any(x => x.TryGetProperty("id", out var id) && id.GetString() == _model);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<string> GenerateTextAsync(string systemPrompt, string userPrompt)
    {
        if (string.IsNullOrEmpty(userPrompt))
            throw new ArgumentNullException(nameof(userPrompt), "User prompt cannot be null or empty");
        return GenerateAsync(systemPrompt, [new ChatMessage("user", userPrompt)]);
    }

    public async Task<string> GenerateAsync(string system, IReadOnlyList<ChatMessage> messages,
                                            int maxTokens = 300, CancellationToken ct = default)
    {
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("Messages cannot be null or empty.", nameof(messages));

        var turns = new List<object>(messages.Count + 1);
        string effectiveSystem = ComposeSystem(system);
        if (!string.IsNullOrEmpty(effectiveSystem))
            turns.Add(new { role = "system", content = effectiveSystem });
        foreach (var m in messages)
            turns.Add(new { role = m.ValidatedRole, content = m.Content });

        using var request = CreateCompletionRequest(turns, maxTokens);
        return await SendAndParseAsync(request, LlmOperation.Chat, singleLine: false, ct);
    }

    public async IAsyncEnumerable<string> GenerateStreamAsync(string system, IReadOnlyList<ChatMessage> messages,
        int maxTokens = 300, [EnumeratorCancellation] CancellationToken ct = default)
    {
        string text = await GenerateAsync(system, messages, maxTokens, ct);
        if (!string.IsNullOrEmpty(text)) yield return text;
    }

    public Task<string> GenerateWithImageAsync(string system, ImageContent image, string text,
                                               int maxTokens = 150, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return GenerateWithImagesAsync(system, [new TimedImage(TimeSpan.Zero, image)], text, maxTokens, ct);
    }

    public async Task<string> GenerateWithImagesAsync(string system, IReadOnlyList<TimedImage> frames, string text,
                                                      int maxTokens, CancellationToken ct)
    {
        using var request = CreateImageSequenceRequest(system, frames, text, maxTokens);
        return await SendAndParseAsync(request, LlmOperation.Vision, singleLine: _options.SingleLineVisionReply, ct);
    }

    /// <summary>単一または複数フレームの OpenAI 互換リクエストを構築する。</summary>
    public HttpRequestMessage CreateImageSequenceRequest(string system, IReadOnlyList<TimedImage> frames,
                                                         string text, int maxTokens)
    {
        if (frames is null || frames.Count == 0 || frames[^1].Offset != TimeSpan.Zero)
            throw new ArgumentException("現在の画像1枚、または現在までの時系列画像を指定してください。", nameof(frames));

        var parts = new List<object>(frames.Count * 2 + 1);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.Image.MediaType != "image/jpeg" || (i > 0 && frame.Offset <= frames[i - 1].Offset))
                throw new ArgumentException("JPEG を古い順に指定してください。", nameof(frames));
            if (frames.Count > 1)
                parts.Add(new { type = "text", text = i == frames.Count - 1 ? $"{frames.Count}枚目：現在" : $"{i + 1}枚目：{-frame.Offset.TotalSeconds:F1}秒前" });
            parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + frame.Image.Base64Data } });
        }

        string userText = text;
        if (frames.Count > 1 && !string.IsNullOrEmpty(_options.MultiFrameInstruction))
            userText += "\n" + _options.MultiFrameInstruction;
        parts.Add(new { type = "text", text = userText });

        var turns = new List<object>(2);
        string effectiveSystem = ComposeSystem(system);
        if (!string.IsNullOrEmpty(effectiveSystem))
            turns.Add(new { role = "system", content = effectiveSystem });
        turns.Add(new { role = "user", content = parts });

        return CreateCompletionRequest(turns, maxTokens);
    }

    private string ComposeSystem(string system)
    {
        if (string.IsNullOrEmpty(_options.SystemSuffix)) return system ?? string.Empty;
        if (string.IsNullOrEmpty(system)) return _options.SystemSuffix;
        return system + "\n\n" + _options.SystemSuffix;
    }

    private HttpRequestMessage CreateHttpRequest(HttpMethod method, string relativePath)
    {
        var request = new HttpRequestMessage(method, new Uri(_options.BaseAddress, relativePath));
        if (!string.IsNullOrEmpty(_options.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        return request;
    }

    private HttpRequestMessage CreateCompletionRequest(object messages, int maxTokens)
    {
        int cappedMaxTokens = _options.MaxTokensCap is int cap ? Math.Min(maxTokens, cap) : maxTokens;
        var payload = new Dictionary<string, object?>
        {
            ["model"] = _model,
            ["messages"] = messages,
            ["max_tokens"] = cappedMaxTokens,
            ["temperature"] = _options.Temperature,
            ["stream"] = false,
        };
        if (_options.RepeatPenalty is double penalty)
            payload["repeat_penalty"] = penalty;

        var request = CreateHttpRequest(HttpMethod.Post, "chat/completions");
        request.Content = JsonContent.Create(payload);
        return request;
    }

    private async Task<string> SendAndParseAsync(HttpRequestMessage request, LlmOperation operation,
                                                 bool singleLine, CancellationToken ct)
    {
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(ct);
        if (doc is null) return string.Empty;

        ReportUsage(doc.RootElement, operation);

        if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
            return string.Empty;

        var choice = choices[0];
        if (_options.RequireStopFinishReason &&
            choice.TryGetProperty("finish_reason", out var finishReason) &&
            finishReason.GetString() != "stop")
            return string.Empty;

        if (!choice.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
            return string.Empty;

        string reply = content.GetString()?.Trim() ?? string.Empty;
        if (_options.StripReasoningLeak &&
            (reply.Contains("<|", StringComparison.Ordinal) ||
             reply.Contains("<think", StringComparison.OrdinalIgnoreCase)))
            return string.Empty;

        return singleLine ? reply.ReplaceLineEndings(string.Empty).Trim() : reply;
    }

    private void ReportUsage(JsonElement root, LlmOperation operation)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return;
        long? input = TryReadInt64(usage, "prompt_tokens");
        long? output = TryReadInt64(usage, "completion_tokens");
        if (input is null && output is null) return;
        LlmUsageNotifier.Raise(UsageReported, new LlmUsage(_options.ProviderName, _model, operation, input, output));
    }

    private static long? TryReadInt64(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt64(out long number) ? number : null;
}
