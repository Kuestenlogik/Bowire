// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Kuestenlogik.Bowire.Benchmarking;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// <c>bowire bench</c> — load a method and gate on latency budgets (#360).
/// <para>
/// The workbench has had a benchmark rail for a while, but its results
/// lived in the browser: a pipeline could not fail on a latency regression,
/// which is the one thing k6 is reached for. <c>bench run</c> puts the same
/// measurement on the command line and adds thresholds
/// (<c>--threshold "p95 &lt; 200"</c>) plus
/// <c>--fail-on-threshold</c> so CI can gate on them.
/// </para>
/// </summary>
internal static class BenchCommand
{
    private const int ExitOk = 0;
    private const int ExitFail = 1;
    private const int ExitUsage = 64;

    public static Command Build() => Build(null);

    /// <summary>#621 — <paramref name="configuration"/> carries the price profiles a run's cost metrics read.</summary>
    public static Command Build(IConfiguration? configuration)
    {
        var bench = new Command("bench",
            BowireLocale.T("cli.bench.bench.command"));
        bench.Add(BuildRunCommand(configuration));
        bench.Add(BuildScheduleCommand(configuration));
        // #624 — hold connections open instead of counting completions.
        bench.Add(BenchHoldCommand.Build());
        return bench;
    }

    // -------------------- schedule --------------------

    /// <summary>
    /// #232 — the CLI half of scheduled runs. Authoring lives here rather
    /// than in the workbench because a schedule carries a target the server
    /// then calls unattended; the browser reads and pauses.
    /// </summary>
    private static Command BuildScheduleCommand(IConfiguration? configuration)
    {
        var schedule = new Command("schedule",
            BowireLocale.T("cli.bench.schedule.command"));
        schedule.Add(BuildScheduleListCommand());
        schedule.Add(BuildScheduleAddCommand(configuration));
        schedule.Add(BuildSchedulePauseCommand(pause: true));
        schedule.Add(BuildSchedulePauseCommand(pause: false));
        schedule.Add(BuildScheduleRemoveCommand());
        return schedule;
    }

    private static Command BuildScheduleListCommand()
    {
        var cmd = new Command("list", BowireLocale.T("cli.bench.list.command"));
        var jsonOpt = new Option<bool>("--json") { Description = BowireLocale.T("cli.bench.json") };
        cmd.Add(jsonOpt);
        cmd.SetAction(async (pr, ct) =>
        {
            var io = pr.InvocationConfiguration;
            var store = new BowireBenchmarkScheduleStore();
            var schedules = await store.LoadAllAsync(ct).ConfigureAwait(false);
            if (schedules.Count == 0)
            {
                await io.Output.WriteLineAsync(
                    $"  No schedules in {store.Directory}. Add one with `bowire bench schedule add`.").ConfigureAwait(false);
                return ExitOk;
            }

            var now = DateTime.UtcNow;
            if (pr.GetValue(jsonOpt))
            {
                var rows = new List<object>(schedules.Count);
                foreach (var s in schedules)
                {
                    var runs = await store.LoadRunsAsync(s.Id, ct).ConfigureAwait(false);
                    rows.Add(BowireBenchmarkScheduleEndpoints.ToPayload(s, runs, now));
                }
                await io.Output.WriteLineAsync(JsonSerializer.Serialize(rows, ScheduleJsonOpts)).ConfigureAwait(false);
                return ExitOk;
            }

            await io.Output.WriteLineAsync().ConfigureAwait(false);
            foreach (var s in schedules)
            {
                var runs = await store.LoadRunsAsync(s.Id, ct).ConfigureAwait(false);
                var next = s.NextOccurrenceUtc(now);
                // A paused or unparseable schedule has no next time; say which
                // rather than printing a blank column.
                var nextText = !s.Enabled ? "paused"
                    : next is null ? "invalid cron"
                    : next.Value.ToString("u", CultureInfo.InvariantCulture);
                var last = runs.Count > 0 ? runs[0] : null;
                var lastText = last is null
                    ? "never run"
                    : $"{(last.Passed ? "PASS" : "FAIL")} p95 {Ms(last.P95)} · {last.StartedAt:u} ({last.TriggeredBy})";

                await io.Output.WriteLineAsync($"  {s.Id}   {s.Name}").ConfigureAwait(false);
                await io.Output.WriteLineAsync($"      {s.Cron} [{(string.IsNullOrWhiteSpace(s.Timezone) ? "UTC" : s.Timezone)}]   {s.Service}/{s.Method} @ {s.ServerUrl}").ConfigureAwait(false);
                await io.Output.WriteLineAsync($"      next: {nextText}   last: {lastText}").ConfigureAwait(false);
                await io.Output.WriteLineAsync().ConfigureAwait(false);
            }
            return ExitOk;
        });
        return cmd;
    }

    private static Command BuildScheduleAddCommand(IConfiguration? configuration)
    {
        var cmd = new Command("add", BowireLocale.T("cli.bench.add.command"));
        var idArg = new Argument<string>("id") { Description = BowireLocale.T("cli.bench.id") };
        var cronOpt = new Option<string>("--cron") { Description = BowireLocale.T("cli.bench.cron"), Required = true };
        var tzOpt = new Option<string?>("--timezone") { Description = BowireLocale.T("cli.bench.timezone") };
        var nameOpt = new Option<string?>("--name") { Description = BowireLocale.T("cli.bench.name") };
        var targetOpt = new Option<string>("--target") { Description = BowireLocale.T("cli.bench.target"), Required = true };
        var urlOpt = new Option<string>("-url", "--url") { Description = BowireLocale.T("cli.bench.url"), Required = true };
        var protocolOpt = new Option<string?>("--protocol") { Description = BowireLocale.T("cli.bench.protocol") };
        var dataOpt = new Option<string?>("-d", "--data") { Description = BowireLocale.T("cli.bench.d") };
        var iterationsOpt = new Option<int>("-n", "--iterations") { Description = BowireLocale.T("cli.bench.n"), DefaultValueFactory = _ => 50 };
        var concurrencyOpt = new Option<int>("-c", "--concurrency") { Description = BowireLocale.T("cli.bench.c"), DefaultValueFactory = _ => 1 };
        var warmupOpt = new Option<int>("--warmup") { Description = BowireLocale.T("cli.bench.warmup"), DefaultValueFactory = _ => 0 };
        var thresholdOpt = new Option<string[]>("--threshold") { Description = BowireLocale.T("cli.bench.threshold"), AllowMultipleArgumentsPerToken = false };
        // #1123 — declared metrics and their price profile, as bench run takes them.
        var metricOpt = new Option<string[]>("--metric") { Description = BowireLocale.T("cli.bench.metric"), AllowMultipleArgumentsPerToken = false };
        var priceProfileOpt = new Option<string?>("--price-profile") { Description = BowireLocale.T("cli.bench.price-profile") };

        cmd.Add(idArg); cmd.Add(cronOpt); cmd.Add(tzOpt); cmd.Add(nameOpt); cmd.Add(targetOpt);
        cmd.Add(urlOpt); cmd.Add(protocolOpt); cmd.Add(dataOpt);
        cmd.Add(iterationsOpt); cmd.Add(concurrencyOpt); cmd.Add(warmupOpt); cmd.Add(thresholdOpt);
        cmd.Add(metricOpt); cmd.Add(priceProfileOpt);

        cmd.SetAction(async (pr, ct) =>
        {
            var io = pr.InvocationConfiguration;
            var target = pr.GetValue(targetOpt) ?? "";
            var slash = target.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0 || slash == target.Length - 1)
            {
                await io.Error.WriteLineAsync("bowire bench schedule add: --target must be service/method.").ConfigureAwait(false);
                return ExitUsage;
            }

            var (url, protocolId) = SplitProtocolHint(pr.GetValue(urlOpt) ?? "", pr.GetValue(protocolOpt));
            if (string.IsNullOrWhiteSpace(protocolId))
            {
                await io.Error.WriteLineAsync("bowire bench schedule add: --protocol is required (or use the protocol@url form).").ConfigureAwait(false);
                return ExitUsage;
            }

            var schedule = new BowireBenchmarkSchedule
            {
                Id = pr.GetValue(idArg) ?? "",
                Name = pr.GetValue(nameOpt) ?? pr.GetValue(idArg) ?? "",
                Cron = pr.GetValue(cronOpt) ?? "",
                Timezone = pr.GetValue(tzOpt) ?? "",
                ServerUrl = url,
                Protocol = protocolId!,
                Service = target[..slash],
                Method = target[(slash + 1)..],
                Body = await ReadBodyAsync(pr.GetValue(dataOpt), ct).ConfigureAwait(false),
                Iterations = pr.GetValue(iterationsOpt),
                Concurrency = pr.GetValue(concurrencyOpt),
                Warmup = pr.GetValue(warmupOpt),
                PriceProfile = string.IsNullOrWhiteSpace(pr.GetValue(priceProfileOpt)) ? null : pr.GetValue(priceProfileOpt),
            };
            schedule.Thresholds.AddRange(pr.GetValue(thresholdOpt) ?? []);
            schedule.Metrics.AddRange(pr.GetValue(metricOpt) ?? []);

            // Validate before storing: a schedule that can never fire is
            // worse than a rejected one, because nothing reports it later.
            if (!schedule.TryGetCronExpression(out _, out var cronError))
            {
                await io.Error.WriteLineAsync($"bowire bench schedule add: bad --cron: {cronError}").ConfigureAwait(false);
                return ExitUsage;
            }
            if (!schedule.TryPrepare(configuration, out _, out var prepareError))
            {
                await io.Error.WriteLineAsync($"bowire bench schedule add: {prepareError}.").ConfigureAwait(false);
                return ExitUsage;
            }

            var store = new BowireBenchmarkScheduleStore();
            var path = await store.SaveAsync(schedule, ct).ConfigureAwait(false);
            var next = schedule.NextOccurrenceUtc(DateTime.UtcNow);
            await io.Output.WriteLineAsync($"  Stored {schedule.Id} at {path}").ConfigureAwait(false);
            await io.Output.WriteLineAsync(
                $"  Next run: {(next is null ? "—" : next.Value.ToString("u", CultureInfo.InvariantCulture))}").ConfigureAwait(false);
            return ExitOk;
        });
        return cmd;
    }

    private static Command BuildSchedulePauseCommand(bool pause)
    {
        var cmd = new Command(pause ? "pause" : "resume",
            pause ? "Stop a schedule from firing (the entry is kept)." : "Let a paused schedule fire again.");
        var idArg = new Argument<string>("id") { Description = BowireLocale.T("cli.bench.id-2") };
        cmd.Add(idArg);
        cmd.SetAction(async (pr, ct) =>
        {
            var io = pr.InvocationConfiguration;
            var id = pr.GetValue(idArg) ?? "";
            var store = new BowireBenchmarkScheduleStore();
            var schedule = await store.LoadAsync(id, ct).ConfigureAwait(false);
            if (schedule is null)
            {
                await io.Error.WriteLineAsync($"bowire bench schedule: '{id}' is not stored.").ConfigureAwait(false);
                return ExitUsage;
            }
            schedule.Enabled = !pause;
            await store.SaveAsync(schedule, ct).ConfigureAwait(false);
            await io.Output.WriteLineAsync($"  {id} is now {(pause ? "paused" : "active")}.").ConfigureAwait(false);
            return ExitOk;
        });
        return cmd;
    }

    private static Command BuildScheduleRemoveCommand()
    {
        var cmd = new Command("remove", BowireLocale.T("cli.bench.remove.command"));
        var idArg = new Argument<string>("id") { Description = BowireLocale.T("cli.bench.id-2") };
        cmd.Add(idArg);
        cmd.SetAction(async (pr, _) =>
        {
            var io = pr.InvocationConfiguration;
            var id = pr.GetValue(idArg) ?? "";
            var removed = new BowireBenchmarkScheduleStore().Delete(id);
            await io.Output.WriteLineAsync(
                removed ? $"  Removed {id}." : $"  '{id}' is not stored.").ConfigureAwait(false);
            return removed ? ExitOk : ExitUsage;
        });
        return cmd;
    }

    private static readonly JsonSerializerOptions ScheduleJsonOpts = new() { WriteIndented = true };

    private static Command BuildRunCommand(IConfiguration? configuration)
    {
        var cmd = new Command("run", BowireLocale.T("cli.bench.run.command"));

        var targetArg = new Argument<string>("target")
        {
            Description = BowireLocale.T("cli.bench.target-2"),
        };
        var urlOpt = new Option<string>("-url", "--url")
        {
            Description = BowireLocale.T("cli.bench.url-2"),
        };
        var protocolOpt = new Option<string?>("--protocol")
        {
            Description = BowireLocale.T("cli.bench.protocol-2"),
        };
        var dataOpt = new Option<string?>("-d", "--data")
        {
            Description = BowireLocale.T("cli.bench.d"),
        };
        var iterationsOpt = new Option<int>("-n", "--iterations")
        {
            Description = BowireLocale.T("cli.bench.n-2"),
            DefaultValueFactory = _ => 50,
        };
        var concurrencyOpt = new Option<int>("-c", "--concurrency")
        {
            Description = BowireLocale.T("cli.bench.c-2"),
            DefaultValueFactory = _ => 1,
        };
        var warmupOpt = new Option<int>("--warmup")
        {
            Description = BowireLocale.T("cli.bench.warmup-2"),
            DefaultValueFactory = _ => 0,
        };
        var headerOpt = new Option<string[]>("-H")
        {
            Description = BowireLocale.T("cli.bench.h"),
            AllowMultipleArgumentsPerToken = false,
        };
        var thresholdOpt = new Option<string[]>("--threshold")
        {
            Description = BowireLocale.T("cli.bench.threshold-2"),
            AllowMultipleArgumentsPerToken = false,
        };
        var failOnThresholdOpt = new Option<bool>("--fail-on-threshold")
        {
            Description = BowireLocale.T("cli.bench.fail-on-threshold"),
        };
        var k6Opt = new Option<string?>("--k6-summary")
        {
            Description = BowireLocale.T("cli.bench.k6-summary"),
        };
        var metricOpt = new Option<string[]>("--metric")
        {
            Description = BowireLocale.T("cli.bench.metric"),
            AllowMultipleArgumentsPerToken = false,
        };
        var priceProfileOpt = new Option<string?>("--price-profile")
        {
            Description = BowireLocale.T("cli.bench.price-profile"),
        };

        cmd.Add(targetArg); cmd.Add(urlOpt); cmd.Add(protocolOpt); cmd.Add(dataOpt);
        cmd.Add(iterationsOpt); cmd.Add(concurrencyOpt); cmd.Add(warmupOpt);
        cmd.Add(headerOpt); cmd.Add(thresholdOpt); cmd.Add(failOnThresholdOpt); cmd.Add(k6Opt);
        cmd.Add(metricOpt); cmd.Add(priceProfileOpt);
        // #622 — several named targets in one run.
        var targetsOpt = new Option<string[]>("--target") { Description = BowireLocale.T("cli.bench.targets"), AllowMultipleArgumentsPerToken = false };
        var targetDataOpt = new Option<string[]>("--target-data") { Description = BowireLocale.T("cli.bench.target-data"), AllowMultipleArgumentsPerToken = false };
        var targetPriceOpt = new Option<string[]>("--target-price-profile") { Description = BowireLocale.T("cli.bench.target-price-profile"), AllowMultipleArgumentsPerToken = false };
        cmd.Add(targetsOpt); cmd.Add(targetDataOpt); cmd.Add(targetPriceOpt);

        cmd.SetAction(async (pr, ct) =>
        {
            var io = pr.InvocationConfiguration;
            return await RunAsync(
                pr.GetValue(targetArg) ?? "",
                pr.GetValue(urlOpt) ?? "",
                pr.GetValue(protocolOpt),
                pr.GetValue(dataOpt),
                pr.GetValue(iterationsOpt),
                pr.GetValue(concurrencyOpt),
                pr.GetValue(warmupOpt),
                pr.GetValue(headerOpt) ?? [],
                pr.GetValue(thresholdOpt) ?? [],
                pr.GetValue(failOnThresholdOpt),
                pr.GetValue(k6Opt),
                new ResponseMetricOptions(pr.GetValue(metricOpt) ?? [], pr.GetValue(priceProfileOpt), configuration),
                new TargetOptions(pr.GetValue(targetsOpt) ?? [], pr.GetValue(targetDataOpt) ?? [], pr.GetValue(targetPriceOpt) ?? []),
                io.Output, io.Error, ct).ConfigureAwait(false);
        });
        return cmd;
    }

    private static async Task<int> RunAsync(
        string target, string url, string? protocolId, string? data,
        int iterations, int concurrency, int warmup,
        string[] headers, string[] thresholdSpecs, bool failOnThreshold, string? k6Path,
        ResponseMetricOptions responseMetrics, TargetOptions targetOptions,
        TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var slash = target.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == target.Length - 1)
        {
            await stderr.WriteLineAsync("bowire bench run: target must be service/method, e.g. Weather/getCurrent.").ConfigureAwait(false);
            return ExitUsage;
        }
        var service = target[..slash];
        var method = target[(slash + 1)..];

        // Parse every threshold up front: a typo in the last of five
        // budgets should not surface after a two-minute load run.
        var thresholds = new List<BowireBenchmarkThreshold>();
        foreach (var spec in thresholdSpecs)
        {
            if (!BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var error))
            {
                await stderr.WriteLineAsync($"bowire bench run: bad --threshold {error}.").ConfigureAwait(false);
                return ExitUsage;
            }
            if (BowireBenchmarkThreshold.IsHold(threshold!.Metric))
            {
                await stderr.WriteLineAsync($"bowire bench run: --threshold {spec} measures held connections; use bowire bench hold.").ConfigureAwait(false);
                return ExitUsage;
            }
            thresholds.Add(threshold!);
        }

        // #621 — declared metrics and their thresholds are checked before the load starts.
        var declared = new List<BowireResponseMetric>();
        foreach (var spec in responseMetrics.Specs)
        {
            if (!BowireResponseMetric.TryParse(spec, out var metric, out var error))
            {
                await stderr.WriteLineAsync($"bowire bench run: bad --metric {error}.").ConfigureAwait(false);
                return ExitUsage;
            }
            if (declared.Any(d => d.Name == metric!.Name))
            {
                await stderr.WriteLineAsync($"bowire bench run: --metric {metric!.Name} is declared twice.").ConfigureAwait(false);
                return ExitUsage;
            }
            declared.Add(metric!);
        }
        var undeclared = thresholds.FirstOrDefault(t => t.ResponseMetric is { } name && declared.All(d => d.Name != name));
        if (undeclared is not null)
        {
            await stderr.WriteLineAsync(
                $"bowire bench run: --threshold {undeclared.Source} names the metric '{undeclared.ResponseMetric}', which no --metric declares.").ConfigureAwait(false);
            return ExitUsage;
        }

        // #622 — the targets: --target name=protocol@url, each with its own
        // body and price profile where given; without --target the one -url.
        var (targets, targetError) = await ParseTargetsAsync(url, protocolId, data, responseMetrics.PriceProfile, targetOptions, ct).ConfigureAwait(false);
        if (targetError is not null)
        {
            await stderr.WriteLineAsync($"bowire bench run: {targetError}").ConfigureAwait(false);
            return ExitUsage;
        }

        var metadata = ParseHeaders(headers);
        var rateNames = declared.SelectMany(d => d.Expression.Rates).Distinct(StringComparer.Ordinal).ToList();
        var prepared = new List<PreparedTarget>();
        foreach (var t in targets)
        {
            var label = t.Name is null ? "" : $"target {t.Name}: ";
            var protocol = ResolveProtocol(t.ProtocolId);
            if (protocol is null)
            {
                await stderr.WriteLineAsync($"bowire bench run: {label}no protocol plugin '{t.ProtocolId}' is loaded.").ConfigureAwait(false);
                return ExitUsage;
            }
            var request = new BowireBenchmarkRequest
            {
                ServerUrl = t.Url,
                Service = service,
                Method = method,
                Body = t.Body,
                Iterations = iterations,
                Concurrency = concurrency,
                Warmup = warmup,
                Metadata = metadata,
            };
            // #620 — a streaming method is read to its end and timed to its first
            // chunk. A first-chunk budget on a method that does not stream could
            // never be met; say so before the load runs, like any bad budget.
            var streaming = await BowireBenchmarkRunner.IsStreamingAsync(protocol, request, ct).ConfigureAwait(false);
            var unmeasurable = thresholds.FirstOrDefault(th => !streaming && BowireBenchmarkThreshold.IsFirstChunk(th.Metric) && th.ResponseMetric is null);
            if (unmeasurable is not null)
            {
                await stderr.WriteLineAsync(
                    $"bowire bench run: {label}--threshold {unmeasurable.Source} needs a streaming method; {service}/{method} answers in one piece, so it has no time to first chunk.").ConfigureAwait(false);
                return ExitUsage;
            }
            BowirePriceProfile? priceProfile = null;
            if (!string.IsNullOrWhiteSpace(t.PriceProfile))
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    priceProfile = await BowirePriceProfiles.ResolveAsync(responseMetrics.Configuration, t.PriceProfile!, http, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    await stderr.WriteLineAsync($"bowire bench run: {label}{ex.Message}.").ConfigureAwait(false);
                    return ExitUsage;
                }
            }
            var unpriced = rateNames.FirstOrDefault(r => priceProfile is null || !priceProfile.Rates.ContainsKey(r));
            if (unpriced is not null)
            {
                await stderr.WriteLineAsync(priceProfile is null
                    ? $"bowire bench run: {label}rate.{unpriced} needs a --price-profile that has it (profiles live under {BowirePriceProfiles.Section})."
                    : $"bowire bench run: {label}the price profile '{priceProfile.Name}' has no rate '{unpriced}' (it has {string.Join(", ", priceProfile.Rates.Keys)}).").ConfigureAwait(false);
                return ExitUsage;
            }
            prepared.Add(new PreparedTarget(t, protocol, request, streaming, priceProfile));
        }

        // Each target is measured on its own, one after the other, so one
        // target's load does not colour another's numbers.
        var outcomes = new List<TargetOutcome>();
        foreach (var p in prepared)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync(
                (p.Target.Name is null ? "  Benchmark   " : $"  Benchmark   {p.Target.Name}   ")
                + $"{service}/{method}   {iterations} calls, concurrency {concurrency}"
                + (warmup > 0 ? $", {warmup} warm-up" : "")
                + (p.Streaming ? ", streamed" : "")).ConfigureAwait(false);

            var run = await BowireBenchmarkRunner.RunAsync(p.Protocol, new BowireBenchmarkRequest
            {
                ServerUrl = p.Request.ServerUrl,
                Service = p.Request.Service,
                Method = p.Request.Method,
                Body = p.Request.Body,
                Iterations = p.Request.Iterations,
                Concurrency = p.Request.Concurrency,
                Warmup = p.Request.Warmup,
                Metadata = p.Request.Metadata,
                Streaming = p.Streaming,
                ResponseMetrics = declared,
                Rates = p.PriceProfile?.Rates,
            }, ct).ConfigureAwait(false);

            await PrintSummaryAsync(stdout, run, p.PriceProfile).ConfigureAwait(false);
            var results = thresholds.Select(th => th.Evaluate(run.Stats)).ToList();
            if (results.Count > 0) await PrintThresholdsAsync(stdout, results).ConfigureAwait(false);
            outcomes.Add(new TargetOutcome(p.Target.Name, run, results, p.PriceProfile));
        }

        if (outcomes.Count > 1) await PrintComparisonAsync(stdout, outcomes, declared).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(k6Path))
        {
            try
            {
                var document = outcomes.Count == 1 && outcomes[0].Name is null
                    ? BowireK6Summary.Render(outcomes[0].Run.Stats, outcomes[0].Thresholds, outcomes[0].PriceProfile)
                    : BowireK6Summary.RenderTargets(outcomes.Select(o => new BowireK6Target(o.Name ?? "default", o.Run.Stats, o.Thresholds, o.PriceProfile)).ToList());
                await File.WriteAllTextAsync(k6Path!, document, ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"  k6 summary written to {k6Path}").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await stderr.WriteLineAsync($"  could not write the k6 summary: {ex.Message}").ConfigureAwait(false);
            }
        }

        // #622 — any failing row fails the run.
        var breached = outcomes.Sum(o => o.Thresholds.Count(r => !r.Ok));
        if (breached > 0 && failOnThreshold)
        {
            var rows = outcomes.Where(o => o.Thresholds.Any(r => !r.Ok) && o.Name is not null).Select(o => o.Name).ToList();
            await stderr.WriteLineAsync($"bowire bench run: {breached} threshold(s) breached"
                + (rows.Count > 0 ? $" ({string.Join(", ", rows)})." : ".")).ConfigureAwait(false);
            return ExitFail;
        }
        return ExitOk;
    }

    /// <summary>
    /// #622 — the run's targets. Without <c>--target</c> the one <c>-url</c>
    /// (unnamed, so the output keeps its single-target shape); with it, each
    /// <c>name=protocol@url</c>, its body from <c>--target-data name=…</c> or
    /// the shared <c>-d</c>, its price profile from <c>--target-price-profile
    /// name=…</c> or the shared <c>--price-profile</c>.
    /// </summary>
    internal static async Task<(List<BenchTarget> Targets, string? Error)> ParseTargetsAsync(
        string url, string? protocolId, string? data, string? priceProfile, TargetOptions options, CancellationToken ct)
    {
        var body = await ReadBodyAsync(data, ct).ConfigureAwait(false);
        if (options.Targets.Length == 0)
        {
            if (options.Data.Length > 0 || options.PriceProfiles.Length > 0)
                return ([], "--target-data and --target-price-profile name a --target; there is none.");
            if (string.IsNullOrWhiteSpace(url)) return ([], "-url (or at least one --target name=protocol@url) is required.");
            var (singleUrl, singleProtocol) = SplitProtocolHint(url, protocolId);
            if (string.IsNullOrWhiteSpace(singleProtocol))
                return ([], "--protocol is required (or use the protocol@url form).");
            return ([new BenchTarget(null, singleUrl, singleProtocol!, body, priceProfile)], null);
        }
        if (!string.IsNullOrWhiteSpace(url))
            return ([], "-url and --target both name what to call; use --target name=protocol@url for each target.");

        var targets = new List<BenchTarget>();
        foreach (var spec in options.Targets)
        {
            if (!TrySplitNamed(spec, out var name, out var value))
                return ([], $"bad --target '{spec}': expected name=protocol@url, e.g. gpt-4o=rest@https://gw.internal/v1.");
            if (targets.Any(t => t.Name == name)) return ([], $"--target {name} is named twice.");
            var (targetUrl, targetProtocol) = SplitProtocolHint(value, protocolId);
            if (string.IsNullOrWhiteSpace(targetProtocol))
                return ([], $"--target {name} needs a protocol: {name}=protocol@url (or --protocol).");
            targets.Add(new BenchTarget(name, targetUrl, targetProtocol!, body, priceProfile));
        }
        foreach (var spec in options.Data)
        {
            if (!TrySplitNamed(spec, out var name, out var value))
                return ([], $"bad --target-data '{spec}': expected name=<json or @file>.");
            var index = targets.FindIndex(t => t.Name == name);
            if (index < 0) return ([], $"--target-data {name} names no --target.");
            targets[index] = targets[index] with { Body = await ReadBodyAsync(value, ct).ConfigureAwait(false) };
        }
        foreach (var spec in options.PriceProfiles)
        {
            if (!TrySplitNamed(spec, out var name, out var value))
                return ([], $"bad --target-price-profile '{spec}': expected name=profile.");
            var index = targets.FindIndex(t => t.Name == name);
            if (index < 0) return ([], $"--target-price-profile {name} names no --target.");
            targets[index] = targets[index] with { PriceProfile = value };
        }
        return (targets, null);
    }

    // name=value, where the name is a plain label (letters, digits, '.', '-', '_').
    private static bool TrySplitNamed(string spec, out string name, out string value)
    {
        var eq = spec.IndexOf('=', StringComparison.Ordinal);
        name = eq > 0 ? spec[..eq].Trim() : "";
        value = eq > 0 ? spec[(eq + 1)..].Trim() : "";
        return name.Length > 0 && value.Length > 0
            && name.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    /// <summary>#622 — the targets side by side: one row each, the axis the separate reports lacked.</summary>
    private static async Task PrintComparisonAsync(TextWriter stdout, IReadOnlyList<TargetOutcome> outcomes, IReadOnlyList<BowireResponseMetric> declared)
    {
        var streamed = outcomes.Any(o => o.Run.Stats.FirstChunk is not null);
        var header = new List<string> { "target", "ok", "err", "p50", "p95", "p99", "rps" };
        if (streamed) header.Add("ttfc-p95");
        header.AddRange(declared.Select(d => d.Name + "-sum"));
        header.Add("thresholds");

        var rows = outcomes.Select(o =>
        {
            var s = o.Run.Stats;
            var row = new List<string>
            {
                o.Name ?? "",
                s.Count.ToString(CultureInfo.InvariantCulture),
                s.Errors.ToString(CultureInfo.InvariantCulture),
                Ms(s.P50), Ms(s.P95), Ms(s.P99),
                s.Throughput.ToString("0.#", CultureInfo.InvariantCulture),
            };
            if (streamed) row.Add(s.FirstChunk is { Count: > 0 } fc ? Ms(fc.P95) : "-");
            row.AddRange(declared.Select(d => s.ResponseMetrics.TryGetValue(d.Name, out var m) && m.Count > 0 ? BowireResponseMetricStats.Format(m.Sum) : "-"));
            row.Add(o.Thresholds.Count == 0 ? "-" : o.Thresholds.All(r => r.Ok) ? "PASS" : $"FAIL {o.Thresholds.Count(r => !r.Ok)}/{o.Thresholds.Count}");
            return row;
        }).ToList();

        var widths = header.Select((h, i) => Math.Max(h.Length, rows.Max(r => r[i].Length))).ToList();
        string Line(IReadOnlyList<string> cells) =>
            "    " + string.Join("   ", cells.Select((c, i) => i == 0 ? c.PadRight(widths[i]) : c.PadLeft(widths[i]))).TrimEnd();

        await stdout.WriteLineAsync("  Comparison").ConfigureAwait(false);
        await stdout.WriteLineAsync(Line(header)).ConfigureAwait(false);
        foreach (var row in rows) await stdout.WriteLineAsync(Line(row)).ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
    }

    private static async Task PrintSummaryAsync(TextWriter stdout, BowireBenchmarkRun run, BowirePriceProfile? priceProfile = null)
    {
        var s = run.Stats;
        await stdout.WriteLineAsync().ConfigureAwait(false);
        // Throughput is calls per second — not a duration, so it must not go
        // through the millisecond formatter.
        var rps = s.Throughput.ToString("0.#", CultureInfo.InvariantCulture);
        await stdout.WriteLineAsync(
            $"  {s.Count} ok · {s.Errors} failed · {rps} req/s · {run.ElapsedMs} ms total").ConfigureAwait(false);
        await stdout.WriteLineAsync(
            $"  min {Ms(s.Min)}   p50 {Ms(s.P50)}   p90 {Ms(s.P90)}   p95 {Ms(s.P95)}   p99 {Ms(s.P99)}   max {Ms(s.Max)}   avg {Ms(s.Avg)}").ConfigureAwait(false);
        if (s.FirstChunk is { } fc)
        {
            await stdout.WriteLineAsync(fc.Count > 0
                ? $"  first chunk   min {Ms(fc.Min)}   p50 {Ms(fc.P50)}   p90 {Ms(fc.P90)}   p95 {Ms(fc.P95)}   p99 {Ms(fc.P99)}   max {Ms(fc.Max)}   avg {Ms(fc.Avg)}"
                : "  first chunk   none: no stream sent a chunk").ConfigureAwait(false);
        }
        // #623 — the run's shape: a degrading run and a uniformly flaky one
        // have the same totals and different lines here.
        if (s.Timeline is { Buckets.Count: > 1 } timeline)
        {
            var b = timeline.Buckets;
            await stdout.WriteLineAsync($"  over time   {b.Count} × {Ms(timeline.BucketMs)}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"    error rate   {Sparkline(b.Select(x => x.ErrorRate))}   {Range(b.Select(x => x.ErrorRate), v => v.ToString("0.##", CultureInfo.InvariantCulture))}").ConfigureAwait(false);
            await stdout.WriteLineAsync($"    p95          {Sparkline(b.Select(x => x.P95))}   {Range(b.Select(x => x.P95), Ms)}").ConfigureAwait(false);
        }
        // #621 — each declared metric on a line of its own; a field the
        // responses lacked is one fact with a count, not one line per call.
        foreach (var m in s.ResponseMetrics.Values)
        {
            await stdout.WriteLineAsync(m.Count > 0
                ? $"  {m.Name}   sum {BowireResponseMetricStats.Format(m.Sum)}   min {BowireResponseMetricStats.Format(m.Min)}   p50 {BowireResponseMetricStats.Format(m.P50)}   p95 {BowireResponseMetricStats.Format(m.P95)}   max {BowireResponseMetricStats.Format(m.Max)}   avg {BowireResponseMetricStats.Format(m.Avg)}"
                : $"  {m.Name}   no response reported it").ConfigureAwait(false);
            if (m.Missing > 0)
                await stdout.WriteLineAsync($"    missing in {m.Missing} of {m.Missing + m.Count} responses: {m.MissingReason}").ConfigureAwait(false);
        }
        if (priceProfile is not null)
        {
            var rates = string.Join(", ", priceProfile.Rates.Select(r => $"{r.Key} {r.Value.ToString("0.##########", CultureInfo.InvariantCulture)}"));
            await stdout.WriteLineAsync($"  rates   {priceProfile.Name} from {priceProfile.Source}: {rates}").ConfigureAwait(false);
        }
        if (s.Errors > 0 && !string.IsNullOrEmpty(run.FirstError))
        {
            await stdout.WriteLineAsync($"  first error: {run.FirstError}").ConfigureAwait(false);
        }
        await stdout.WriteLineAsync().ConfigureAwait(false);
    }

    private static async Task PrintThresholdsAsync(TextWriter stdout, IReadOnlyList<BowireThresholdResult> results)
    {
        await stdout.WriteLineAsync("  Thresholds").ConfigureAwait(false);
        foreach (var r in results)
        {
            // The breaching metric is marked and shows what it measured, so
            // the operator sees WHY it broke without re-reading the summary.
            var mark = r.Ok ? "PASS" : "FAIL";
            var actual = r.Threshold.ResponseMetric is not null ? BowireResponseMetricStats.Format(r.Actual)
                : BowireBenchmarkThreshold.IsLatency(r.Threshold.Metric) ? Ms(r.Actual)
                : r.Actual.ToString("0.###", CultureInfo.InvariantCulture);
            await stdout.WriteLineAsync($"    {mark}  {r.Threshold}   (actual {actual})").ConfigureAwait(false);
        }
        await stdout.WriteLineAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// #623 — one block character per bucket, scaled from zero to the
    /// largest value; a bucket without a value (no call, or no successful
    /// call for a latency) is a blank.
    /// </summary>
    internal static string Sparkline(IEnumerable<double> values)
    {
        const string Blocks = "▁▂▃▄▅▆▇█";
        var list = values.ToList();
        var max = list.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        return string.Concat(list.Select(v => double.IsNaN(v) ? ' '
            : max <= 0 ? Blocks[0]
            : Blocks[Math.Clamp((int)Math.Round(v / max * (Blocks.Length - 1)), 0, Blocks.Length - 1)]));
    }

    private static string Range(IEnumerable<double> values, Func<double, string> format)
    {
        var present = values.Where(v => !double.IsNaN(v)).ToList();
        return present.Count == 0 ? "-" : $"{format(present.Min())} … {format(present.Max())}";
    }

    internal static string Ms(double value)
        => double.IsNaN(value) ? "-"
        : value >= 100
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture) + "ms"
            : value.ToString("0.##", CultureInfo.InvariantCulture) + "ms";

    /// <summary>
    /// Split the <c>protocol@url</c> hint form, honouring an explicit
    /// <c>--protocol</c>. The '@' only counts as a hint when it precedes the
    /// scheme separator: in <c>http://user@host</c> the '@' is userinfo, and
    /// treating "http://user" as a plugin id would mangle the URL.
    /// </summary>
    internal static (string Url, string? ProtocolId) SplitProtocolHint(string url, string? explicitId)
    {
        var at = url.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0) return (url, explicitId);

        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0 && at > scheme) return (url, explicitId);

        return (url[(at + 1)..], explicitId ?? url[..at]);
    }

    internal static async Task<string?> ReadBodyAsync(string? data, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(data)) return null;
        if (!data.StartsWith('@')) return data;
        var path = data[1..];
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : data;
    }

    internal static Dictionary<string, string>? ParseHeaders(string[] headers)
    {
        if (headers.Length == 0) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            var colon = header.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) continue;
            map[header[..colon].Trim()] = header[(colon + 1)..].Trim();
        }
        return map.Count > 0 ? map : null;
    }

    internal static IBowireProtocol? ResolveProtocol(string id)
    {
        var registry = BowireProtocolRegistry.Discover();
        return registry.Protocols.FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>#621 — the response metrics of a run: their specs, the price profile's name, and where profiles are configured.</summary>
    private sealed record ResponseMetricOptions(string[] Specs, string? PriceProfile, IConfiguration? Configuration);

    /// <summary>#622 — the <c>--target</c>, <c>--target-data</c> and <c>--target-price-profile</c> values.</summary>
    internal sealed record TargetOptions(string[] Targets, string[] Data, string[] PriceProfiles);

    /// <summary>#622 — one target of a run; <see cref="Name"/> is null for the single unnamed <c>-url</c>.</summary>
    internal sealed record BenchTarget(string? Name, string Url, string ProtocolId, string? Body, string? PriceProfile);

    private sealed record PreparedTarget(BenchTarget Target, IBowireProtocol Protocol, BowireBenchmarkRequest Request, bool Streaming, BowirePriceProfile? PriceProfile);

    private sealed record TargetOutcome(string? Name, BowireBenchmarkRun Run, IReadOnlyList<BowireThresholdResult> Thresholds, BowirePriceProfile? PriceProfile);
}
