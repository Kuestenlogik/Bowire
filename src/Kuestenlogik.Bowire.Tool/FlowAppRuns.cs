// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Flows;
using Kuestenlogik.Bowire.Flows.Expectations;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #1071 — the MCP App expectations of one <c>bowire test</c> run on a flow:
/// the browser host is started on the first app step and stopped with the run,
/// and each app step becomes one expectation result.
/// </summary>
internal sealed class FlowAppRuns(BowireProtocolRegistry registry, FlowTestCliOptions cli) : IAsyncDisposable
{
    private McpAppTestHost? _host;
    private string? _hostError;

    /// <summary>The wait for an app's message when the step names none: <c>Bowire:McpApps:TimeoutMs</c>, else 10 s.</summary>
    private TimeSpan DefaultTimeout =>
        int.TryParse(cli.Configuration?["Bowire:McpApps:TimeoutMs"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.FromSeconds(10);

    /// <summary>
    /// #1112 — how long the browser may take to start and the app to send its
    /// first message, before the step's own wait begins:
    /// <c>Bowire:McpApps:StartTimeoutMs</c>, else 30 s.
    /// </summary>
    private TimeSpan StartTimeout =>
        int.TryParse(cli.Configuration?["Bowire:McpApps:StartTimeoutMs"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.FromSeconds(30);

    public async Task<FlowExpectationResult> RunAsync(FlowStep step, string serverUrl, string requestBody, string? response,
        FlowAppExpectation app, CancellationToken ct)
    {
        var expected = app.Params is null ? app.Method : app.Method + " " + app.Params.ToJsonString();
        if (_host is null && _hostError is null)
        {
            try
            {
                var browserPath = cli.Configuration?["Bowire:Browser:Path"] ?? Environment.GetEnvironmentVariable("BOWIRE_BROWSER");
                _host = await McpAppTestHost.StartAsync(registry, browserPath, cli.AppBrowserHeaded, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _hostError = ex.Message;
            }
        }
        if (_host is null) return Result(false, expected, null, "app: " + _hostError);

        var spec = new JsonObject
        {
            ["tool"] = step.Method,
            ["serverUrl"] = serverUrl,
            ["arguments"] = ParseObject(requestBody),
            ["result"] = ParseObject(response),
        };
        var timeout = app.TimeoutMs is > 0 ? TimeSpan.FromMilliseconds(app.TimeoutMs.Value) : DefaultTimeout;
        var outcome = await _host.RunAsync(spec, app.Method, app.Params, StartTimeout, timeout, ct).ConfigureAwait(false);

        if (outcome["matched"]?.GetValue<bool>() == true)
            return Result(true, expected, outcome["message"]?.ToJsonString(), $"app sent {app.Method}");

        var sent = (outcome["sent"] as JsonArray ?? []).Select(m => m?["method"]?.GetValue<string>() ?? "(response)").ToList();
        var error = outcome["error"]?.GetValue<string>();
        var message = error is not null
            ? $"app: {error}"
            : sent.Count == 0
            ? $"app did not start: it sent nothing within {StartTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s"
            : $"app did not send {expected} within {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s; it sent: {string.Join(", ", sent)}";
        return Result(false, expected, outcome["sent"]?.ToJsonString(), message);
    }

    private static JsonNode ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) ?? new JsonObject(); }
        catch (System.Text.Json.JsonException) { return new JsonObject(); }
    }

    private static FlowExpectationResult Result(bool passed, string expected, string? actual, string message) => new()
    {
        Id = "app",
        Passed = passed,
        Expected = expected,
        Actual = actual,
        Message = message,
        Kind = FlowExpectationKind.App,
    };

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync().ConfigureAwait(false);
    }
}
