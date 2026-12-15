using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Medoz.MultiLLMClient;

/// <summary>
/// Operator-provided price for one provider/model, per 1,000,000 tokens. The engine ships no prices: provider prices,
/// discounts, currencies and contract terms change and cannot be verified here (docs/llm-budget.md).
/// </summary>
/// <param name="Model">Exact model id (case-insensitive), a prefix ending in <c>*</c>, or <c>*</c> for any model.</param>
/// <param name="CachedInputPerMillionTokens">Optional. When unset, cached input is charged at the input rate
/// (an upper bound for providers that discount cache reads).</param>
public sealed record LlmPriceRate(string Provider, string Model, decimal InputPerMillionTokens, decimal OutputPerMillionTokens,
                                  decimal? CachedInputPerMillionTokens = null, decimal? CacheCreationPerMillionTokens = null)
{
    public bool Matches(string provider, string model)
    {
        if (Provider != "*" && !string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase)) return false;
        if (Model == "*") return true;
        return Model.EndsWith('*')
            ? model.StartsWith(Model[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(Model, model, StringComparison.OrdinalIgnoreCase);
    }
}

public enum LlmBudgetLevel { Ok, Warning, Exceeded }

/// <summary>One-shot alert when a session crosses the warning ratio or the limit. Alerts never stop generation.</summary>
/// <param name="LowerBound">True when some usage could not be priced/counted (no rate, no usage reported, or an
/// interrupted stream), so the real value may be higher.</param>
public sealed record LlmBudgetAlert(string Kind, LlmBudgetLevel Level, decimal Used, decimal Limit, string Unit, bool LowerBound)
{
    public string Describe() =>
        $"[budget] {(Level == LlmBudgetLevel.Exceeded ? "上限超過" : "警告")}: " +
        (Kind == "cost" ? "推定料金" : "トークン") + $" {Used.ToString("0.####", CultureInfo.InvariantCulture)} / {Limit.ToString("0.####", CultureInfo.InvariantCulture)} {Unit}" +
        (LowerBound ? " (価格未設定・使用量なし・途中終了の応答があり、実際はこれ以上の可能性)" : "") +
        " — 自動停止はしません。必要なら運用者が停止してください。";
}

/// <summary>Estimated cost and budget state. Estimates use operator rates and provider-reported tokens only.</summary>
public sealed record LlmCostStatus(string Currency, decimal? EstimatedCost, bool LowerBound, long UnpricedResponses,
                                   decimal? CostLimit, long? TokenLimit, LlmBudgetLevel CostLevel, LlmBudgetLevel TokenLevel)
{
    /// <summary>One-line summary for CLI output (no secrets; operator rates only).</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (EstimatedCost is decimal cost)
            parts.Add($"推定料金 {cost.ToString("0.######", CultureInfo.InvariantCulture)} {Currency}{(LowerBound ? " 以上" : "")} (運用者設定の単価)" +
                      (UnpricedResponses > 0 ? $" / 単価未設定の応答 {UnpricedResponses}件" : "") +
                      (CostLimit is decimal limit ? $" / 上限 {limit.ToString(CultureInfo.InvariantCulture)} ({CostLevel})" : ""));
        if (TokenLimit is long tokens) parts.Add($"トークン上限 {tokens} ({TokenLevel})");
        return string.Join(" / ", parts);
    }
}

/// <summary>
/// Session budget configuration from environment variables (all optional, nothing enabled by default):
/// LLM_PRICE_INPUT_PER_MTOK / LLM_PRICE_OUTPUT_PER_MTOK [/ LLM_PRICE_CACHED_INPUT_PER_MTOK] price the session's
/// configured provider/model; LLM_PRICING_FILE (JSON) prices several models; LLM_PRICE_CURRENCY labels the unit;
/// LLM_BUDGET_COST / LLM_BUDGET_TOKENS set per-session limits; LLM_BUDGET_WARN_RATIO (default 0.8) the warning point.
/// </summary>
public sealed record LlmBudgetSettings
{
    public IReadOnlyList<LlmPriceRate> Rates { get; init; } = [];
    public string Currency { get; init; } = "";
    public decimal? CostLimit { get; init; }
    public long? TokenLimit { get; init; }
    public decimal WarnRatio { get; init; } = 0.8m;

    public bool Enabled => Rates.Count > 0 || CostLimit is not null || TokenLimit is not null;
    public string CurrencyLabel => Currency.Length == 0 ? "(通貨未指定)" : Currency;

    public static LlmBudgetSettings None { get; } = new();

    public void Validate()
    {
        if (Rates.Count > 64) throw new ArgumentException("LLM pricing supports at most 64 rates.");
        foreach (var r in Rates)
        {
            if (string.IsNullOrWhiteSpace(r.Provider) || string.IsNullOrWhiteSpace(r.Model) ||
                r.InputPerMillionTokens < 0 || r.OutputPerMillionTokens < 0 || r.CachedInputPerMillionTokens < 0 || r.CacheCreationPerMillionTokens < 0)
                throw new ArgumentException("LLM price rates need a provider, a model and non-negative prices.");
        }
        if (Currency.Length > 8 || Currency.Any(char.IsControl)) throw new ArgumentException("LLM_PRICE_CURRENCY must be a short label (≤ 8 characters).");
        if (CostLimit is <= 0) throw new ArgumentException("LLM_BUDGET_COST must be positive.");
        if (TokenLimit is <= 0) throw new ArgumentException("LLM_BUDGET_TOKENS must be positive.");
        if (WarnRatio is <= 0 or >= 1) throw new ArgumentException("LLM_BUDGET_WARN_RATIO must be between 0 and 1 (exclusive).");
        // A cost limit without prices could never trigger and would give false reassurance.
        if (CostLimit is not null && Rates.Count == 0) throw new ArgumentException("LLM_BUDGET_COST requires operator prices (LLM_PRICE_* or LLM_PRICING_FILE).");
    }

    public static LlmBudgetSettings FromEnvironment(string provider, string model, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        string? Get(string name) => env(name) is { Length: > 0 } v ? v.Trim() : null;
        decimal? Dec(string name) => Get(name) is { } v
            ? decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : throw new ArgumentException($"{name} must be a number.")
            : null;
        var rates = new List<LlmPriceRate>();
        string currency = Get("LLM_PRICE_CURRENCY") ?? "";
        if (Get("LLM_PRICING_FILE") is { } file)
        {
            var parsed = ReadPricingFile(file);
            rates.AddRange(parsed.Rates);
            if (currency.Length == 0) currency = parsed.Currency;
        }
        decimal? input = Dec("LLM_PRICE_INPUT_PER_MTOK"), output = Dec("LLM_PRICE_OUTPUT_PER_MTOK"), cached = Dec("LLM_PRICE_CACHED_INPUT_PER_MTOK");
        if ((input is null) != (output is null) || (cached is not null && input is null))
            throw new ArgumentException("Set both LLM_PRICE_INPUT_PER_MTOK and LLM_PRICE_OUTPUT_PER_MTOK (cached price is optional).");
        // The simple variables price the session's own model and take precedence over the file.
        if (input is decimal i && output is decimal o) rates.Insert(0, new LlmPriceRate(provider, model, i, o, cached));
        decimal? tokens = Dec("LLM_BUDGET_TOKENS");
        if (tokens is decimal t && (t != decimal.Truncate(t) || t > long.MaxValue || t < long.MinValue)) throw new ArgumentException("LLM_BUDGET_TOKENS must be an integer.");
        var settings = new LlmBudgetSettings
        {
            Rates = rates, Currency = currency, CostLimit = Dec("LLM_BUDGET_COST"),
            TokenLimit = tokens is decimal tt ? (long)tt : null, WarnRatio = Dec("LLM_BUDGET_WARN_RATIO") ?? 0.8m,
        };
        settings.Validate();
        if (settings.CostLimit is not null && !settings.Rates.Any(r => r.Matches(provider, model)))
            throw new ArgumentException("LLM_BUDGET_COST requires a price matching the configured provider/model.");
        return settings;
    }

    private sealed record PricingFile(
        [property: JsonPropertyName("currency")] string? Currency,
        [property: JsonPropertyName("rates")] List<PricingEntry>? Rates);
    private sealed record PricingEntry(
        [property: JsonPropertyName("provider")] string? Provider,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("inputPerMTok")] decimal? Input,
        [property: JsonPropertyName("outputPerMTok")] decimal? Output,
        [property: JsonPropertyName("cachedInputPerMTok")] decimal? CachedInput,
        [property: JsonPropertyName("cacheCreationPerMTok")] decimal? CacheCreation);

    public static (IReadOnlyList<LlmPriceRate> Rates, string Currency) ReadPricingFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 64 * 1024) throw new ArgumentException("LLM_PRICING_FILE must be an existing JSON file up to 64 KiB.");
        PricingFile? parsed;
        try { parsed = JsonSerializer.Deserialize<PricingFile>(File.ReadAllText(path)); }
        catch (JsonException ex) { throw new ArgumentException("LLM_PRICING_FILE is not valid JSON.", ex); }
        if (parsed?.Rates is null) throw new ArgumentException("LLM_PRICING_FILE needs a \"rates\" array.");
        var rates = parsed.Rates.Select(e => e is { Provider: { } p, Model: { } m, Input: { } i, Output: { } o }
            ? new LlmPriceRate(p, m, i, o, e.CachedInput, e.CacheCreation)
            : throw new ArgumentException("Each pricing entry needs provider, model, inputPerMTok and outputPerMTok.")).ToList();
        return (rates, parsed.Currency ?? "");
    }
}

/// <summary>Per-session cost accumulation and one-shot alerts. Used by <see cref="LlmUsageMeter"/>.</summary>
internal sealed class LlmBudgetTracker
{
    private readonly LlmBudgetSettings _settings;
    private decimal _cost;
    private long _tokens, _unpriced;
    private bool _lowerBound;
    private LlmBudgetLevel _costLevel, _tokenLevel;

    public LlmBudgetTracker(LlmBudgetSettings settings)
    {
        settings.Validate();
        _settings = settings;
    }

    /// <summary>Caller holds the meter lock. Returns alerts to raise after the lock is released.</summary>
    public List<LlmBudgetAlert> Add(LlmUsage usage)
    {
        long input = Math.Max(0, usage.InputTokens ?? 0), output = Math.Max(0, usage.OutputTokens ?? 0);
        long cached = Math.Min(input, Math.Max(0, usage.CachedInputTokens ?? 0));
        _tokens += input + output;
        if (usage.InputTokens is null || usage.OutputTokens is null || !usage.Completed) _lowerBound = true;
        var rate = _settings.Rates.FirstOrDefault(r => r.Matches(usage.Provider, usage.Model));
        if (rate is null) { if (_settings.Rates.Count > 0) { _unpriced++; _lowerBound = true; } }
        else
        {
            decimal cachedRate = rate.CachedInputPerMillionTokens ?? rate.InputPerMillionTokens;
            long created = Math.Min(input - cached, Math.Max(0, usage.CacheCreationTokens ?? 0));
            if (created > 0 && rate.CacheCreationPerMillionTokens is null) _lowerBound = true;
            _cost += ((input - cached - created) * rate.InputPerMillionTokens + cached * cachedRate
                + created * (rate.CacheCreationPerMillionTokens ?? 0m) + output * rate.OutputPerMillionTokens) / 1_000_000m;
        }
        var alerts = new List<LlmBudgetAlert>();
        if (_settings.CostLimit is decimal costLimit)
            Check(ref _costLevel, _cost, costLimit, "cost", _settings.CurrencyLabel, alerts);
        if (_settings.TokenLimit is long tokenLimit)
            Check(ref _tokenLevel, _tokens, tokenLimit, "tokens", "tokens", alerts);
        return alerts;
    }

    private void Check(ref LlmBudgetLevel level, decimal used, decimal limit, string kind, string unit, List<LlmBudgetAlert> alerts)
    {
        var now = used >= limit ? LlmBudgetLevel.Exceeded : used >= limit * _settings.WarnRatio ? LlmBudgetLevel.Warning : LlmBudgetLevel.Ok;
        if (now <= level) return; // Each level alerts once per session; it never goes back down.
        level = now;
        alerts.Add(new LlmBudgetAlert(kind, now, decimal.Round(used, 6), limit, unit, _lowerBound));
    }

    public LlmCostStatus Status() => new(_settings.CurrencyLabel, _settings.Rates.Count > 0 ? decimal.Round(_cost, 6) : null,
        _lowerBound, _unpriced, _settings.CostLimit, _settings.TokenLimit, _costLevel, _tokenLevel);
}
