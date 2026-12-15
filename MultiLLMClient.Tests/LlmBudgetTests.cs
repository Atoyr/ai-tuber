using Medoz.MultiLLMClient;

namespace Medoz.MultiLLMClient.Tests;

/// <summary>Operator-rate cost estimate and budget alerts. Prices here are arbitrary test numbers, not real prices.</summary>
public sealed class LlmBudgetTests
{
    private sealed class FakeReporter : ILlmUsageReporter
    {
        public event Action<LlmUsage>? UsageReported;
        public void Raise(LlmUsage usage) => UsageReported?.Invoke(usage);
    }

    private static Func<string, string?> Env(params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        return name => map.GetValueOrDefault(name);
    }

    [Fact]
    public void NothingIsEnabledByDefault()
    {
        var settings = LlmBudgetSettings.FromEnvironment("claude", "m", Env());
        Assert.False(settings.Enabled);
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 100, 50));
        Assert.Null(meter.Snapshot().Cost);
    }

    [Fact]
    public void CostUsesOperatorRatesAndCachedRate()
    {
        var settings = LlmBudgetSettings.FromEnvironment("claude", "model-a", Env(
            ("LLM_PRICE_INPUT_PER_MTOK", "2"), ("LLM_PRICE_OUTPUT_PER_MTOK", "10"), ("LLM_PRICE_CACHED_INPUT_PER_MTOK", "0.5"),
            ("LLM_PRICE_CURRENCY", "TEST")));
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        // 1,000,000 input of which 400,000 cached; 100,000 output.
        reporter.Raise(new LlmUsage("claude", "model-a", LlmOperation.Chat, 1_000_000, 100_000, CachedInputTokens: 400_000));
        var cost = meter.Snapshot().Cost!;
        Assert.Equal(0.6m * 2 + 0.4m * 0.5m + 0.1m * 10, cost.EstimatedCost);
        Assert.Equal("TEST", cost.Currency);
        Assert.False(cost.LowerBound);
    }

    [Fact]
    public void CachedInputWithoutCachedRateIsChargedAtInputRate()
    {
        var settings = new LlmBudgetSettings { Rates = [new("claude", "*", 3m, 0m)] };
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        reporter.Raise(new LlmUsage("claude", "any", LlmOperation.Chat, 1_000_000, 0, CachedInputTokens: 900_000));
        Assert.Equal(3m, meter.Snapshot().Cost!.EstimatedCost);
    }

    [Fact]
    public void UnpricedMissingAndIncompleteUsageMakeTheEstimateALowerBound()
    {
        var settings = new LlmBudgetSettings { Rates = [new("claude", "model-a", 1m, 1m)], CostLimit = 100m };
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        reporter.Raise(new LlmUsage("claude", "model-a", LlmOperation.Chat, 10, 10));
        Assert.False(meter.Snapshot().Cost!.LowerBound);
        reporter.Raise(new LlmUsage("gemini", "other", LlmOperation.Chat, 10, 10));
        var cost = meter.Snapshot().Cost!;
        Assert.True(cost.LowerBound);
        Assert.Equal(1, cost.UnpricedResponses);

        var second = new FakeReporter();
        using var meter2 = LlmUsageMeter.Attach(second, settings);
        second.Raise(new LlmUsage("claude", "model-a", LlmOperation.Stream, 10, 3, Completed: false));
        Assert.True(meter2.Snapshot().Cost!.LowerBound);
        var third = new FakeReporter();
        using var meter3 = LlmUsageMeter.Attach(third, settings);
        third.Raise(new LlmUsage("claude", "model-a", LlmOperation.Chat, null, null));
        Assert.True(meter3.Snapshot().Cost!.LowerBound);
    }

    [Fact]
    public void AlertsFireOncePerLevelAndNeverStopTheMeter()
    {
        var settings = new LlmBudgetSettings { Rates = [new("claude", "m", 1_000_000m, 0m)], CostLimit = 10m, TokenLimit = 25, WarnRatio = 0.5m };
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        var alerts = new List<LlmBudgetAlert>();
        meter.BudgetAlert += alerts.Add;
        meter.BudgetAlert += _ => throw new InvalidOperationException("subscriber failure is swallowed");
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 4, 0)); // cost 4, tokens 4
        Assert.Empty(alerts);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 2, 0)); // cost 6 ≥ 5 warn
        Assert.Equal(("cost", LlmBudgetLevel.Warning), (alerts[0].Kind, alerts[0].Level));
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 1, 0)); // cost 7: no repeat
        Assert.Single(alerts);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 10, 0)); // cost 17 exceeded, tokens 17 ≥ 12.5 warn
        Assert.Contains(alerts, a => a.Kind == "cost" && a.Level == LlmBudgetLevel.Exceeded && a.Used == 17m);
        Assert.Contains(alerts, a => a.Kind == "tokens" && a.Level == LlmBudgetLevel.Warning);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 100, 0)); // tokens exceeded; cost stays exceeded
        Assert.Equal(4, alerts.Count);
        Assert.Contains("自動停止はしません", alerts[^1].Describe());
        var status = meter.Snapshot();
        Assert.Equal(5, status.Responses);
        Assert.Equal(LlmBudgetLevel.Exceeded, status.Cost!.CostLevel);
        Assert.Equal(LlmBudgetLevel.Exceeded, status.Cost.TokenLevel);
    }

    [Fact]
    public void TokenBudgetWorksWithoutPrices()
    {
        var settings = LlmBudgetSettings.FromEnvironment("openai", "gpt", Env(("LLM_BUDGET_TOKENS", "100")));
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        var alerts = new List<LlmBudgetAlert>();
        meter.BudgetAlert += alerts.Add;
        reporter.Raise(new LlmUsage("openai", "gpt", LlmOperation.Chat, 60, 50));
        Assert.Equal(LlmBudgetLevel.Exceeded, Assert.Single(alerts).Level);
        Assert.Null(meter.Snapshot().Cost!.EstimatedCost); // no price, no cost figure
    }

    [Theory]
    [InlineData("LLM_PRICE_INPUT_PER_MTOK", "1")] // output price missing
    [InlineData("LLM_BUDGET_COST", "5")] // cost limit without prices
    [InlineData("LLM_BUDGET_TOKENS", "1.5")]
    [InlineData("LLM_BUDGET_TOKENS", "0")]
    [InlineData("LLM_BUDGET_TOKENS", "-9223372036854775809")]
    [InlineData("LLM_BUDGET_WARN_RATIO", "1")]
    [InlineData("LLM_PRICE_OUTPUT_PER_MTOK", "abc")]
    [InlineData("LLM_PRICE_CURRENCY", "TOO-LONG-LABEL")]
    public void InvalidConfigurationFailsFast(string key, string value)
    {
        var values = new List<(string, string)> { (key, value) };
        if (key == "LLM_PRICE_OUTPUT_PER_MTOK") values.Add(("LLM_PRICE_INPUT_PER_MTOK", "1"));
        if (key == "LLM_PRICE_CURRENCY") { values.Add(("LLM_PRICE_INPUT_PER_MTOK", "1")); values.Add(("LLM_PRICE_OUTPUT_PER_MTOK", "1")); }
        Assert.Throws<ArgumentException>(() => LlmBudgetSettings.FromEnvironment("claude", "m", Env(values.ToArray())));
    }

    [Fact]
    public void PricingFileMatchesPrefixesAndEnvRateWins()
    {
        string path = Path.Combine(Path.GetTempPath(), "aituber-pricing-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """
            {"currency":"T","rates":[
              {"provider":"claude","model":"claude-x*","inputPerMTok":1,"outputPerMTok":2},
              {"provider":"gemini","model":"*","inputPerMTok":4,"outputPerMTok":8,"cachedInputPerMTok":1}]}
            """);
        try
        {
            var fileOnly = LlmBudgetSettings.FromEnvironment("claude", "claude-x-1", Env(("LLM_PRICING_FILE", path)));
            Assert.Equal("T", fileOnly.Currency);
            Assert.True(fileOnly.Rates[0].Matches("CLAUDE", "claude-x-2025"));
            Assert.False(fileOnly.Rates[0].Matches("claude", "claude-y"));
            Assert.True(fileOnly.Rates[1].Matches("gemini", "anything"));

            var both = LlmBudgetSettings.FromEnvironment("claude", "claude-x-1", Env(("LLM_PRICING_FILE", path),
                ("LLM_PRICE_INPUT_PER_MTOK", "9"), ("LLM_PRICE_OUTPUT_PER_MTOK", "9")));
            var reporter = new FakeReporter();
            using var meter = LlmUsageMeter.Attach(reporter, both);
            reporter.Raise(new LlmUsage("claude", "claude-x-1", LlmOperation.Chat, 1_000_000, 0));
            Assert.Equal(9m, meter.Snapshot().Cost!.EstimatedCost);
        }
        finally { File.Delete(path); }
        Assert.Throws<ArgumentException>(() => LlmBudgetSettings.FromEnvironment("c", "m", Env(("LLM_PRICING_FILE", path))));
    }

    [Fact]
    public void PartialUsageIsMarkedAsLowerBound()
    {
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, new LlmBudgetSettings { Rates = [new("claude", "*", 1m, 1m)] });
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 10, null));
        Assert.True(meter.Snapshot().Cost!.LowerBound);
    }

    [Fact]
    public void CostLimitRejectsPricingForOnlyOtherModels()
    {
        string path = Path.Combine(Path.GetTempPath(), "aituber-unmatched-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"rates\":[{\"provider\":\"claude\",\"model\":\"other\",\"inputPerMTok\":1,\"outputPerMTok\":1}]}");
        try
        {
            Assert.Throws<ArgumentException>(() => LlmBudgetSettings.FromEnvironment("gemini", "m", Env(("LLM_PRICING_FILE", path), ("LLM_BUDGET_COST", "1"))));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CacheCreationIsPricedSeparatelyOrMarkedAsLowerBound(bool priced)
    {
        var settings = new LlmBudgetSettings { Rates = [new("claude", "m", 2m, 10m, 1m, priced ? 3m : null)] };
        var reporter = new FakeReporter();
        using var meter = LlmUsageMeter.Attach(reporter, settings);
        reporter.Raise(new LlmUsage("claude", "m", LlmOperation.Chat, 1_000_000, 0, 200_000, CacheCreationTokens: 300_000));
        Assert.Equal(priced ? 2.1m : 1.2m, meter.Snapshot().Cost!.EstimatedCost);
        Assert.Equal(!priced, meter.Snapshot().Cost!.LowerBound);
    }
}
