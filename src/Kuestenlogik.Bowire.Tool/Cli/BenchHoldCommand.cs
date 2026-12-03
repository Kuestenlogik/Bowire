// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Globalization;
using Kuestenlogik.Bowire.Benchmarking;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// #624 — <c>bowire bench hold</c>: open N connections, hold them for a
/// duration and report what became of them. <c>bench run</c> counts calls
/// that complete; a WebSocket, an SSE stream or a long poll is meant to stay
/// open, and the question there is whether it did, for how long, and who
/// ended it.
/// </summary>
internal static class BenchHoldCommand
{
    private const int ExitOk = 0;
    private const int ExitFail = 1;
    private const int ExitUsage = 64;

    public static Command Build()
    {
        var cmd = new Command("hold", BowireLocale.T("cli.bench.hold.command"));
        var targetArg = new Argument<string>("target") { Description = BowireLocale.T("cli.bench.target-2") };
        var urlOpt = new Option<string>("-url", "--url") { Description = BowireLocale.T("cli.bench.url-2"), Required = true };
        var protocolOpt = new Option<string?>("--protocol") { Description = BowireLocale.T("cli.bench.protocol-2") };
        var dataOpt = new Option<string?>("-d", "--data") { Description = BowireLocale.T("cli.bench.hold.data") };
        var headerOpt = new Option<string[]>("-H") { Description = BowireLocale.T("cli.bench.h"), AllowMultipleArgumentsPerToken = false };
        var connectionsOpt = new Option<int>("-n", "--connections")
        {
            Description = BowireLocale.T("cli.bench.hold.connections"),
            DefaultValueFactory = _ => 10,
        };
        var durationOpt = new Option<string>("--duration")
        {
            Description = BowireLocale.T("cli.bench.hold.duration"),
            DefaultValueFactory = _ => "60s",
        };
        var quietOpt = new Option<string>("--quiet-after")
        {
            Description = BowireLocale.T("cli.bench.hold.quiet-after"),
            DefaultValueFactory = _ => "10s",
        };
        var firstChunkOpt = new Option<string?>("--first-chunk-timeout") { Description = BowireLocale.T("cli.bench.hold.first-chunk-timeout") };
        var reconnectOpt = new Option<bool>("--reconnect") { Description = BowireLocale.T("cli.bench.hold.reconnect") };
        var maxReconnectsOpt = new Option<int>("--max-reconnects")
        {
            Description = BowireLocale.T("cli.bench.hold.max-reconnects"),
            DefaultValueFactory = _ => 10,
        };
        var transportOpt = new Option<string?>("--transport") { Description = BowireLocale.T("cli.bench.hold.transport") };
        transportOpt.AcceptOnlyFromAmong("stream", "channel");
        var thresholdOpt = new Option<string[]>("--threshold") { Description = BowireLocale.T("cli.bench.hold.threshold"), AllowMultipleArgumentsPerToken = false };
        var failOnThresholdOpt = new Option<bool>("--fail-on-threshold") { Description = BowireLocale.T("cli.bench.fail-on-threshold") };
        var k6Opt = new Option<string?>("--k6-summary") { Description = BowireLocale.T("cli.bench.k6-summary") };

        cmd.Add(targetArg); cmd.Add(urlOpt); cmd.Add(protocolOpt); cmd.Add(dataOpt); cmd.Add(headerOpt);
        cmd.Add(connectionsOpt); cmd.Add(durationOpt); cmd.Add(quietOpt); cmd.Add(firstChunkOpt);
        cmd.Add(reconnectOpt); cmd.Add(maxReconnectsOpt); cmd.Add(transportOpt);
        cmd.Add(thresholdOpt); cmd.Add(failOnThresholdOpt); cmd.Add(k6Opt);

        cmd.SetAction(async (pr, ct) =>
        {
            var io = pr.InvocationConfiguration;
            return await RunAsync(new HoldOptions(
                pr.GetValue(targetArg) ?? "", pr.GetValue(urlOpt) ?? "", pr.GetValue(protocolOpt), pr.GetValue(dataOpt),
                pr.GetValue(headerOpt) ?? [], pr.GetValue(connectionsOpt), pr.GetValue(durationOpt) ?? "",
                pr.GetValue(quietOpt) ?? "", pr.GetValue(firstChunkOpt), pr.GetValue(reconnectOpt),
                pr.GetValue(maxReconnectsOpt), pr.GetValue(transportOpt),
                pr.GetValue(thresholdOpt) ?? [], pr.GetValue(failOnThresholdOpt), pr.GetValue(k6Opt)),
                io.Output, io.Error, ct).ConfigureAwait(false);
        });
        return cmd;
    }

    internal sealed record HoldOptions(
        string Target, string Url, string? Protocol, string? Data, string[] Headers,
        int Connections, string Duration, string QuietAfter, string? FirstChunkTimeout,
        bool Reconnect, int MaxReconnects, string? Transport,
        string[] Thresholds, bool FailOnThreshold, string? K6Path);

    private static async Task<int> RunAsync(HoldOptions o, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        async Task<int> Usage(string message)
        {
            await stderr.WriteLineAsync($"bowire bench hold: {message}").ConfigureAwait(false);
            return ExitUsage;
        }

        var slash = o.Target.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == o.Target.Length - 1) return await Usage("target must be service/method, e.g. Ticker/events.").ConfigureAwait(false);
        if (o.Connections < 1) return await Usage("--connections must be at least 1.").ConfigureAwait(false);
        if (o.MaxReconnects < 0) return await Usage("--max-reconnects must not be negative.").ConfigureAwait(false);
        if (!TryParseDuration(o.Duration, out var duration) || duration <= TimeSpan.Zero)
            return await Usage($"--duration '{o.Duration}' is not a duration such as 30s, 5m or 1h.").ConfigureAwait(false);
        if (!TryParseDuration(o.QuietAfter, out var quietAfter))
            return await Usage($"--quiet-after '{o.QuietAfter}' is not a duration such as 10s (0 turns it off).").ConfigureAwait(false);
        TimeSpan? firstChunkTimeout = null;
        if (o.FirstChunkTimeout is not null)
        {
            if (!TryParseDuration(o.FirstChunkTimeout, out var parsed) || parsed <= TimeSpan.Zero)
                return await Usage($"--first-chunk-timeout '{o.FirstChunkTimeout}' is not a duration such as 5s.").ConfigureAwait(false);
            firstChunkTimeout = parsed;
        }

        var thresholds = new List<BowireBenchmarkThreshold>();
        foreach (var spec in o.Thresholds)
        {
            if (!BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var error))
                return await Usage($"bad --threshold {error}.").ConfigureAwait(false);
            if (!threshold!.AppliesToHold)
                return await Usage($"--threshold {spec} is not a hold metric: use survival, lifetime-min / -p50 / -p95 (seconds), reconnects, dropped, quiet, gap-p50 / -p95 / -max or ttfc-p50 … ttfc-max (milliseconds).").ConfigureAwait(false);
            thresholds.Add(threshold);
        }

        var (url, protocolId) = BenchCommand.SplitProtocolHint(o.Url, o.Protocol);
        if (string.IsNullOrWhiteSpace(protocolId)) return await Usage("--protocol is required (or use the protocol@url form).").ConfigureAwait(false);
        var protocol = BenchCommand.ResolveProtocol(protocolId!);
        if (protocol is null) return await Usage($"no protocol plugin '{protocolId}' is loaded.").ConfigureAwait(false);

        var request = new BowireHoldRequest
        {
            ServerUrl = url,
            Service = o.Target[..slash],
            Method = o.Target[(slash + 1)..],
            Body = await BenchCommand.ReadBodyAsync(o.Data, ct).ConfigureAwait(false),
            Metadata = BenchCommand.ParseHeaders(o.Headers),
            Connections = o.Connections,
            Duration = duration,
            QuietAfter = quietAfter,
            FirstChunkTimeout = firstChunkTimeout,
            Reconnect = o.Reconnect,
            MaxReconnects = o.MaxReconnects,
        };
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync(
            $"  Hold   {o.Target}   {o.Connections} connection{(o.Connections == 1 ? "" : "s")} for {Duration(duration)}"
            + (o.Reconnect ? $", reconnecting (up to {o.MaxReconnects} per connection)" : "")).ConfigureAwait(false);

        var stats = await BowireConnectionHoldRunner.RunAsync(protocol,
            request with { Channel = o.Transport is null ? null : o.Transport == "channel" }, ct).ConfigureAwait(false);
        await PrintAsync(stdout, stats, quietAfter).ConfigureAwait(false);

        var results = thresholds.Select(t => t.Evaluate(stats)).ToList();
        if (results.Count > 0)
        {
            await stdout.WriteLineAsync("  Thresholds").ConfigureAwait(false);
            foreach (var r in results)
                await stdout.WriteLineAsync($"    {(r.Ok ? "PASS" : "FAIL")}  {r.Threshold}   (actual {Actual(r)})").ConfigureAwait(false);
            await stdout.WriteLineAsync().ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(o.K6Path))
        {
            try
            {
                await File.WriteAllTextAsync(o.K6Path!, BowireK6Summary.RenderHold(stats, results), ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"  k6 summary written to {o.K6Path}").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await stderr.WriteLineAsync($"  could not write the k6 summary: {ex.Message}").ConfigureAwait(false);
            }
        }

        var breached = results.Count(r => !r.Ok);
        if (breached > 0 && o.FailOnThreshold)
        {
            await stderr.WriteLineAsync($"bowire bench hold: {breached} threshold(s) breached.").ConfigureAwait(false);
            return ExitFail;
        }
        return ExitOk;
    }

    private static async Task PrintAsync(TextWriter stdout, BowireHoldStats s, TimeSpan quietAfter)
    {
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync(
            $"  held as {(s.Channel ? "channels" : "streams")} · {s.Connections.Count} opened · {s.UpAtEnd} up at the end · {s.Dropped} dropped · {s.Quiet} quiet · {s.Reconnects} reconnects").ConfigureAwait(false);
        var l = s.Lifetimes;
        await stdout.WriteLineAsync(
            $"  survival {s.Survival.ToString("0.###", CultureInfo.InvariantCulture)}   lifetime   min {Seconds(l.Min)}   p50 {Seconds(l.P50)}   p95 {Seconds(l.P95)}").ConfigureAwait(false);
        var fc = s.FirstChunk;
        await stdout.WriteLineAsync(fc.Count > 0
            ? $"  first chunk   p50 {BenchCommand.Ms(fc.P50)}   p95 {BenchCommand.Ms(fc.P95)}   max {BenchCommand.Ms(fc.Max)}"
            : "  first chunk   none: no connection sent anything").ConfigureAwait(false);
        var g = s.Gaps;
        if (g.Count > 0)
            await stdout.WriteLineAsync($"  gaps   p50 {BenchCommand.Ms(g.P50)}   p95 {BenchCommand.Ms(g.P95)}   max {BenchCommand.Ms(g.Max)}").ConfigureAwait(false);
        await stdout.WriteLineAsync("  ended   " + string.Join(" · ",
            s.Ends.Where(e => e.Value > 0).Select(e => $"{BowireK6Summary.EndName(e.Key)} {e.Value}"))).ConfigureAwait(false);
        if (s.Quiet > 0)
            await stdout.WriteLineAsync($"    quiet: {s.Quiet} held to the end but silent for {Duration(quietAfter)} or longer, open rather than dropped").ConfigureAwait(false);

        // Every connection where there are few; where there are many, the
        // ones that did not simply stay up and talk.
        var listed = s.Connections.Count <= 20
            ? s.Connections
            : [.. s.Connections.Where(c => c.End != BowireConnectionEnd.ClosedByUs || c.Quiet).Take(20)];
        if (listed.Count > 0)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync(s.Connections.Count <= 20 ? "  Connections" : $"  Connections that dropped or went quiet (first {listed.Count})").ConfigureAwait(false);
            foreach (var c in listed)
            {
                var gaps = c.GapsMs.Count > 0 ? $"   gap max {BenchCommand.Ms(c.GapsMs.Max())}" : "";
                var label = c.Quiet ? "quiet" : BowireK6Summary.EndName(c.End);
                await stdout.WriteLineAsync(
                    $"    #{c.Slot}{(c.Attempt > 0 ? "." + c.Attempt.ToString(CultureInfo.InvariantCulture) : "")}   {label,-14} {Seconds(c.LifetimeMs),8}   {c.Chunks} chunk{(c.Chunks == 1 ? "" : "s")}{gaps}   silent {Seconds(c.SilentForMs)}"
                    + (c.Error is null ? "" : $"   {c.Error}")).ConfigureAwait(false);
            }
        }
        await stdout.WriteLineAsync().ConfigureAwait(false);
    }

    private static string Actual(BowireThresholdResult r) =>
        double.IsNaN(r.Actual) ? "-"
        : r.Threshold.Metric is BowireBenchmarkMetric.LifetimeMin or BowireBenchmarkMetric.LifetimeP50 or BowireBenchmarkMetric.LifetimeP95
            ? r.Actual.ToString("0.##", CultureInfo.InvariantCulture) + "s"
        : BowireBenchmarkThreshold.IsLatency(r.Threshold.Metric) ? BenchCommand.Ms(r.Actual)
        : r.Actual.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Seconds(double ms) => (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "s";

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 && t.TotalHours % 1 == 0 ? $"{t.TotalHours.ToString(CultureInfo.InvariantCulture)}h"
        : t.TotalMinutes >= 1 && t.TotalMinutes % 1 == 0 ? $"{t.TotalMinutes.ToString(CultureInfo.InvariantCulture)}m"
        : t.TotalSeconds >= 1 ? $"{t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s"
        : $"{t.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}ms";

    /// <summary>A duration as <c>500ms</c>, <c>30s</c>, <c>5m</c>, <c>1h</c>, or a bare number of seconds.</summary>
    internal static bool TryParseDuration(string? text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        var (number, scale) =
            t.EndsWith("ms", StringComparison.OrdinalIgnoreCase) ? (t[..^2], 1.0)
            : t.EndsWith('s') || t.EndsWith('S') ? (t[..^1], 1000.0)
            : t.EndsWith('m') || t.EndsWith('M') ? (t[..^1], 60_000.0)
            : t.EndsWith('h') || t.EndsWith('H') ? (t[..^1], 3_600_000.0)
            : (t, 1000.0);
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0 || double.IsInfinity(n)) return false;
        value = TimeSpan.FromMilliseconds(n * scale);
        return true;
    }
}
