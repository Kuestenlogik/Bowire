// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Benchmarking.Tests;

/// <summary>
/// #621 — values a response reports about itself: the expression language,
/// declaring a metric, price profiles and where it all lands in the report.
/// </summary>
public sealed class BowireResponseMetricTests
{
    private static double? Eval(string expression, string body, IReadOnlyDictionary<string, double>? rates = null, Dictionary<string, string>? headers = null)
    {
        Assert.True(BowireMetricExpression.TryParse(expression, out var parsed, out var error), error);
        return parsed!.Evaluate(BowireMetricContext.For(body, headers, rates), out _);
    }

    [Theory]
    [InlineData("usage.prompt_tokens", 12)]
    [InlineData("usage.prompt_tokens * 2 + 1", 25)]
    [InlineData("(usage.prompt_tokens + 3) / 5", 3)]
    [InlineData("-usage.prompt_tokens", -12)]
    [InlineData("choices[1].n", 7)]
    [InlineData("data[id=model-b].price", 0.25)]
    [InlineData("data[id='model-b'].price * 4", 1)]
    [InlineData("[\"x-key\"]", 5)]
    [InlineData("flags.cached", 1)]
    [InlineData("data[id=model-b].text", 3e-6)]
    [InlineData("body.header", 9)]
    [InlineData("1.5e3 + 0", 1500)]
    public void An_Expression_Reads_The_Body(string expression, double expected)
    {
        const string body = """
            { "usage": { "prompt_tokens": 12 }, "choices": [ { "n": 1 }, { "n": 7 } ],
              "data": [ { "id": "model-a", "price": 9 }, { "id": "model-b", "price": 0.25, "text": "0.000003" } ],
              "x-key": 5, "flags": { "cached": true }, "header": 9 }
            """;
        Assert.Equal(expected, Eval(expression, body)!.Value, 9);
    }

    [Fact]
    public void Prices_Come_From_The_Rates_And_Retries_From_A_Header()
    {
        var rates = new Dictionary<string, double> { ["input"] = 0.000003, ["output"] = 0.000015 };
        Assert.Equal(0.0042, Eval("usage.in * rate.input + usage.out * rate.output", """{ "usage": { "in": 400, "out": 200 } }""", rates)!.Value, 9);
        Assert.Equal(2, Eval("header.retries", "{}", headers: new() { ["Retries"] = "2" }));
    }

    [Theory]
    [InlineData("usage.missing", "{ \"usage\": {} }", "usage.missing is missing")]
    [InlineData("usage", "{ \"usage\": {} }", "usage is not a number")]
    [InlineData("a / b", "{ \"a\": 1, \"b\": 0 }", "a division by zero")]
    [InlineData("rate.input", "{}", "rate.input is not a rate of the price profile")]
    [InlineData("a", "not json", "a is missing: the response is not JSON")]
    [InlineData("header.x", "{}", "header.x is missing")]
    public void A_Value_That_Is_Not_There_Says_Why(string expression, string body, string reason)
    {
        Assert.True(BowireMetricExpression.TryParse(expression, out var parsed, out _));
        Assert.Null(parsed!.Evaluate(BowireMetricContext.For(body, null, null), out var missing));
        Assert.Equal(reason, missing);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a +")]
    [InlineData("(a")]
    [InlineData("a[")]
    [InlineData("a[x]")]
    [InlineData("rate.a.b")]
    [InlineData("a b")]
    public void A_Broken_Expression_Does_Not_Parse(string expression)
    {
        Assert.False(BowireMetricExpression.TryParse(expression, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void An_Expression_Lists_The_Rates_It_Needs()
    {
        Assert.True(BowireMetricExpression.TryParse("a * rate.input + b * rate.output + c * rate.input", out var parsed, out _));
        Assert.Equal(["input", "output"], parsed!.Rates.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("cost=usage.total", true)]
    [InlineData("tokens-out=usage.completion_tokens", true)]
    [InlineData("Cost=x", false)]
    [InlineData("=x", false)]
    [InlineData("cost", false)]
    [InlineData("cost=", false)]
    [InlineData("ttfc=x", false)]
    [InlineData("p95=x", false)]
    public void A_Metric_Is_Declared_As_Name_Equals_Expression(string spec, bool valid)
    {
        Assert.Equal(valid, BowireResponseMetric.TryParse(spec, out _, out _));
    }

    [Theory]
    [InlineData("cost-sum < 0.05", "cost", BowireMetricAggregation.Sum)]
    [InlineData("tokens-out-p95 < 2000", "tokens-out", BowireMetricAggregation.P95)]
    [InlineData("cached-count >= 1", "cached", BowireMetricAggregation.Count)]
    [InlineData("q-med < 3", "q", BowireMetricAggregation.P50)]
    public void A_Threshold_Names_A_Declared_Metric_And_Its_Aggregation(string spec, string name, BowireMetricAggregation aggregation)
    {
        Assert.True(BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var error), error);
        Assert.Equal((name, aggregation), (threshold!.ResponseMetric, threshold.Aggregation));
    }

    [Fact]
    public void A_Built_In_Threshold_Has_No_Declared_Metric()
    {
        Assert.True(BowireBenchmarkThreshold.TryParse("ttfc-p95 < 100", out var threshold, out _));
        Assert.Null(threshold!.ResponseMetric);
        Assert.False(BowireBenchmarkThreshold.TryParse("cost < 1", out _, out _));
    }

    // ---- price profiles ----

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public async Task A_Profile_From_Configuration_Carries_Its_Rates_And_Says_Where_They_Came_From()
    {
        var config = Config(new()
        {
            ["Bowire:Benchmark:PriceProfiles:model-a:Rates:input"] = "0.000003",
            ["Bowire:Benchmark:PriceProfiles:model-a:Rates:output"] = "0.000015",
        });
        using var answer = new Answer(HttpStatusCode.InternalServerError, "");
        using var http = new HttpClient(answer);
        var profile = await BowirePriceProfiles.ResolveAsync(config, "model-a", http, TestContext.Current.CancellationToken);

        Assert.Equal("configuration", profile.Source);
        Assert.Equal(0.000003, profile.Rates["input"]);
        Assert.Equal(0.000015, profile.Rates["output"]);
    }

    [Fact]
    public async Task A_Profile_With_A_Url_Takes_The_Providers_Own_Rates()
    {
        var config = Config(new()
        {
            ["Bowire:Benchmark:PriceProfiles:router:Url"] = "https://router.test/api/v1/models",
            ["Bowire:Benchmark:PriceProfiles:router:Headers:Authorization"] = "Bearer t",
            ["Bowire:Benchmark:PriceProfiles:router:Rates:input"] = "data[id=model-b].pricing.prompt",
            ["Bowire:Benchmark:PriceProfiles:router:Rates:output"] = "data[id=model-b].pricing.completion",
        });
        using var answer = new Answer(HttpStatusCode.OK, """
            { "data": [ { "id": "model-a", "pricing": { "prompt": "1", "completion": "1" } },
                        { "id": "model-b", "pricing": { "prompt": "0.000002", "completion": "0.000008" } } ] }
            """);
        using var http = new HttpClient(answer);
        var profile = await BowirePriceProfiles.ResolveAsync(config, "router", http, TestContext.Current.CancellationToken);

        Assert.Equal("https://router.test/api/v1/models", profile.Source);
        Assert.Equal(0.000002, profile.Rates["input"]);
        Assert.Equal(0.000008, profile.Rates["output"]);
        Assert.Equal("Bearer t", answer.Authorization);
    }

    [Theory]
    [InlineData("missing", "no price profile 'missing'")]
    [InlineData("bad", "is not a number")]
    [InlineData("gone", "is not in the answer")]
    [InlineData("down", "HTTP 503")]
    public async Task A_Profile_That_Cannot_Be_Resolved_Says_Why(string name, string message)
    {
        var config = Config(new()
        {
            ["Bowire:Benchmark:PriceProfiles:bad:Rates:input"] = "cheap",
            ["Bowire:Benchmark:PriceProfiles:gone:Url"] = "https://router.test/ok",
            ["Bowire:Benchmark:PriceProfiles:gone:Rates:input"] = "data[id=nope].pricing.prompt",
            ["Bowire:Benchmark:PriceProfiles:down:Url"] = "https://router.test/down",
            ["Bowire:Benchmark:PriceProfiles:down:Rates:input"] = "x",
        });
        using var answer = new Answer(HttpStatusCode.OK, """{ "data": [] }""", downPath: "/down");
        using var http = new HttpClient(answer);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BowirePriceProfiles.ResolveAsync(config, name, http, TestContext.Current.CancellationToken));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    // ---- report ----

    [Fact]
    public void The_K6_Summary_Carries_Each_Metric_Its_Thresholds_And_The_Rates_Used()
    {
        var stats = BowireBenchmarkStats.From([10.0, 20.0], 0, 1);
        stats.ResponseMetrics = new Dictionary<string, BowireResponseMetricStats>
        {
            ["cost"] = BowireResponseMetricStats.From("cost", "x * rate.input", [0.01, 0.03], 1, "x is missing"),
            ["empty"] = BowireResponseMetricStats.From("empty", "y", [], 2, "y is missing"),
        };
        Assert.True(BowireBenchmarkThreshold.TryParse("cost-sum < 0.05", out var budget, out _));
        var profile = new BowirePriceProfile
        {
            Name = "model-a", Source = "configuration", ResolvedAt = DateTimeOffset.UnixEpoch,
            Rates = new Dictionary<string, double> { ["input"] = 0.5 },
        };

        using var doc = JsonDocument.Parse(BowireK6Summary.Render(stats, [budget!.Evaluate(stats)], profile));
        var cost = doc.RootElement.GetProperty("metrics").GetProperty("bowire_metric_cost");
        Assert.Equal(0.04, cost.GetProperty("values").GetProperty("sum").GetDouble(), 9);
        Assert.Equal(1, cost.GetProperty("values").GetProperty("missing").GetInt32());
        Assert.True(cost.GetProperty("thresholds").GetProperty("cost-sum<0.05").GetProperty("ok").GetBoolean());
        // No values: no mean, rather than a NaN JSON cannot hold.
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("metrics").GetProperty("bowire_metric_empty").GetProperty("values").GetProperty("avg").ValueKind);
        var pinned = doc.RootElement.GetProperty("bowire").GetProperty("priceProfile");
        Assert.Equal(("model-a", "configuration", 0.5), (pinned.GetProperty("name").GetString(), pinned.GetProperty("source").GetString(), pinned.GetProperty("rates").GetProperty("input").GetDouble()));
    }

    [Fact]
    public void Several_Targets_Are_Tagged_Submetrics_With_Their_Own_Thresholds_And_Rates()
    {
        // #622
        var fast = BowireBenchmarkStats.From([10.0, 12.0], 0, 1);
        var slow = BowireBenchmarkStats.From([900.0, 1200.0], 0, 1);
        Assert.True(BowireBenchmarkThreshold.TryParse("p95 < 1000", out var budget, out _));
        var profile = new BowirePriceProfile { Name = "dear", Source = "configuration", Rates = new Dictionary<string, double> { ["unit"] = 2 } };

        using var doc = JsonDocument.Parse(BowireK6Summary.RenderTargets(
        [
            new BowireK6Target("gpt-4o", fast, [budget!.Evaluate(fast)], null),
            new BowireK6Target("qwen-max", slow, [budget.Evaluate(slow)], profile),
        ]));
        var metrics = doc.RootElement.GetProperty("metrics");
        Assert.True(metrics.GetProperty("http_req_duration{target:gpt-4o}").GetProperty("thresholds").GetProperty("p95<1000").GetProperty("ok").GetBoolean());
        Assert.False(metrics.GetProperty("http_req_duration{target:qwen-max}").GetProperty("thresholds").GetProperty("p95<1000").GetProperty("ok").GetBoolean());
        Assert.False(metrics.TryGetProperty("http_req_duration", out _));
        var targets = doc.RootElement.GetProperty("bowire").GetProperty("targets");
        Assert.False(targets.GetProperty("qwen-max").GetProperty("ok").GetBoolean());
        Assert.Equal("dear", targets.GetProperty("qwen-max").GetProperty("priceProfile").GetProperty("name").GetString());
        Assert.False(targets.GetProperty("gpt-4o").TryGetProperty("priceProfile", out _));
    }

    private sealed class Answer(HttpStatusCode status, string body, string? downPath = null) : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            var code = downPath is not null && request.RequestUri!.AbsolutePath == downPath ? HttpStatusCode.ServiceUnavailable : status;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }
}
