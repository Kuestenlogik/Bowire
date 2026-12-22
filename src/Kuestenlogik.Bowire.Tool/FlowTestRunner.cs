// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kuestenlogik.Bowire.App.Configuration;
using Kuestenlogik.Bowire.Flows;
using Kuestenlogik.Bowire.Flows.Expectations;
using Kuestenlogik.Bowire.Keyring;
using Kuestenlogik.Bowire.Secrets;
using Kuestenlogik.Bowire.DataSets.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Scripting;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// v2.2 CI runner (T2): executes a Flow JSON document end-to-end against a
/// real backend, evaluates the per-step <see cref="FlowExpectation"/> list
/// via <see cref="FlowExpectationEvaluator"/>, and surfaces a
/// <see cref="FlowRunReport"/> the JUnit XML + HTML emitters consume.
/// <para>
/// Protocol dispatch — option <b>B</b> from the design spike: the runner
/// hosts <see cref="BowireProtocolRegistry"/> in-process and calls
/// <see cref="IBowireProtocol.InvokeAsync"/> directly. Same path as the
/// existing recording-driven <see cref="TestRunner"/>; no HTTP detour, no
/// requirement that a Bowire UI is running on a sidecar port.
/// </para>
/// </summary>
internal static class FlowTestRunner
{
    /// <summary>
    /// JSON options for FlowDefinition deserialisation. Matches the
    /// kebab-case-lower enum convention the workbench writes
    /// (<c>"kind":"body-path"</c>, <c>"operator":"not-equals"</c>) so a
    /// flow file the in-browser editor saved round-trips verbatim through
    /// the CLI. Mirrors <c>FlowDefinitionTests.KebabEnumOptions</c>.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    private static bool UseColor(TextWriter writer)
        => ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected;

    /// <summary>
    /// Decide at parse time whether <paramref name="json"/> is a Flow JSON
    /// (v2.2 <c>{ "nodes": [...] }</c> shape) rather than a legacy
    /// recording / test-collection. Lets <see cref="TestRunner"/>
    /// auto-dispatch to the right runner without forcing the operator to
    /// pick a flag.
    /// </summary>
    public static bool LooksLikeFlow(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            // The Flow document is the only shape that carries a top-level
            // "nodes" array — recordings use "tests" / "messages", test
            // collections use "tests". Quick + unambiguous discriminator.
            if (root.TryGetProperty("nodes", out var nodes)
                && nodes.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            // The workbench stores every flow of a workspace in one
            // `flows.json` envelope rather than a file each. Pointed at
            // such a workspace the runner used to read the envelope as a
            // single flow, find no nodes, and stop with "Flow has no
            // nodes" — a workspace the workbench wrote was unusable.
            return IsFlowEnvelope(root);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The flow to run out of <paramref name="rawJson"/>: the document
    /// itself when it is one flow, or the named one out of the
    /// workbench's envelope. Returns null with a reason in
    /// <paramref name="error"/> when the envelope cannot answer.
    /// </summary>
    /// <remarks>
    /// An envelope with exactly one flow needs no id — there is nothing to
    /// choose between. With several, an unnamed request is refused rather
    /// than guessed at, and the message lists what is on offer: running
    /// the wrong flow of a workspace is worse than not running one.
    /// </remarks>
    internal static FlowDefinition? LoadFlow(string rawJson, string? flowId, out string? error)
    {
        error = null;
        using var doc = JsonDocument.Parse(rawJson);
        if (!IsFlowEnvelope(doc.RootElement))
            return JsonSerializer.Deserialize<FlowDefinition>(rawJson, JsonOptions);

        var ids = EnvelopeFlowIds(rawJson);
        if (ids.Count == 0)
        {
            error = "The flows document is empty.";
            return null;
        }

        var index = 0;
        if (!string.IsNullOrEmpty(flowId))
        {
            index = -1;
            for (var i = 0; i < ids.Count; i++)
            {
                if (string.Equals(ids[i], flowId, StringComparison.Ordinal)) { index = i; break; }
            }
            if (index < 0)
            {
                error = $"No flow '{flowId}' in this document. It holds: {string.Join(", ", ids)}.";
                return null;
            }
        }
        else if (ids.Count > 1)
        {
            error = $"This document holds {ids.Count} flows ({string.Join(", ", ids)}). "
                + "Name one, or run the workspace so every flow runs.";
            return null;
        }

        var flows = doc.RootElement.GetProperty("flows");
        return JsonSerializer.Deserialize<FlowDefinition>(flows[index].GetRawText(), JsonOptions);
    }

    /// <summary>True for the workbench's <c>{"flows":[…]}</c> store.</summary>
    private static bool IsFlowEnvelope(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("flows", out var flows)
            && flows.ValueKind == JsonValueKind.Array;

    /// <summary>
    /// The ids of the flows in a workbench store, in document order.
    /// Empty for anything that is not one.
    /// </summary>
    /// <remarks>
    /// A flow the workbench wrote always carries an id; one hand-edited in
    /// may not, and gets its index as a stand-in so it is still
    /// addressable rather than silently unreachable.
    /// </remarks>
    public static IReadOnlyList<string> EnvelopeFlowIds(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!IsFlowEnvelope(doc.RootElement)) return [];

            var ids = new List<string>();
            var index = 0;
            foreach (var flow in doc.RootElement.GetProperty("flows").EnumerateArray())
            {
                var id = flow.ValueKind == JsonValueKind.Object
                         && flow.TryGetProperty("id", out var idElement)
                         && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
                ids.Add(string.IsNullOrEmpty(id)
                    ? index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : id);
                index++;
            }
            return ids;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Run a flow file. Returns the same exit-code contract as the recording
    /// runner so CI scripts can branch uniformly: 0 = all expectations
    /// passed, 1 = at least one expectation failed, 2 = a step errored
    /// before evaluation (backend down, malformed flow, …).
    /// </summary>
    public static async Task<int> RunAsync(
        FlowTestCliOptions cli,
        TextWriter? output = null,
        TextWriter? error = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cli);
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        if (string.IsNullOrEmpty(cli.FlowPath))
        {
            await stderr.WriteLineAsync("error: Usage: bowire test <flow.json> [--report path.html] [--junit path.xml] [--base-url URL] [--env KEY=VALUE ...]").ConfigureAwait(false);
            return 2;
        }
        if (!File.Exists(cli.FlowPath))
        {
            await stderr.WriteLineAsync($"error: Flow file not found: {cli.FlowPath}").ConfigureAwait(false);
            return 2;
        }

        FlowDefinition? flow;
        string rawJson;
        try
        {
            rawJson = await File.ReadAllTextAsync(cli.FlowPath, ct).ConfigureAwait(false);
            flow = LoadFlow(rawJson, cli.FlowId, out var loadError);
            if (loadError is not null)
            {
                await stderr.WriteLineAsync("error: " + loadError).ConfigureAwait(false);
                return 2;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            await stderr.WriteLineAsync($"error: Failed to parse flow: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
        if (flow is null || flow.Nodes is null || flow.Nodes.Count == 0)
        {
            await stderr.WriteLineAsync("error: Flow has no nodes.").ConfigureAwait(false);
            return 2;
        }

        // In-process protocol registry. Same path as the recording runner —
        // every protocol plugin Bowire.Tool already loaded (REST, gRPC,
        // GraphQL, MQTT, SignalR, WS, SSE, MCP, OData, Socket.IO,
        // JSON-RPC) is callable. v0 emphasis is REST; gRPC / MCP / WS
        // ride along through the same IBowireProtocol contract without
        // any special-casing here.
        var registry = BowireProtocolRegistry.Discover();
        var discovery = new RunDiscovery();

        var report = new FlowRunReport
        {
            FlowId = flow.Id,
            FlowName = string.IsNullOrEmpty(flow.Name) ? Path.GetFileNameWithoutExtension(cli.FlowPath) : flow.Name,
            FlowPath = cli.FlowPath,
            StartedAt = DateTime.UtcNow,
        };

        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Bowire Flow Test Runner   flow: {report.FlowName}").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);

        // #181 — --env-file entries seed the resolver first (files in CLI
        // order, later files win), then the explicit --env repeats override.
        var envPairs = new List<string>();
        foreach (var envFile in cli.EnvFiles)
        {
            try
            {
                envPairs.AddRange(ReadEnvFileLines(envFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await stderr.WriteLineAsync($"error: Failed to read --env-file '{envFile}': {ex.Message}").ConfigureAwait(false);
                return 2;
            }
        }
        envPairs.AddRange(cli.EnvOverrides);
        var env = MergeEnv(envPairs);

        // #208 Phase 5 — opt-in OS-keyring resolution for CI. With
        // --keyring, every {{keyring.service/account}} / ${keyring.…} ref
        // in a step body or serverUrl is read from the runner's OS
        // credential store and seeded into the resolver env, so secrets
        // never live in the flow file or an --env-file. Misses / a
        // disabled store leave the placeholder intact and the step's
        // assertion fails loudly rather than sending an empty credential.
        if (cli.Keyring)
        {
            SeedKeyringVars(flow, env,
                new KeyringResolver(new KeyringOptions { Enabled = true }, new OsKeyringBackend()));
        }

        // #208 Phase 5 — deterministic {{ai.*}} resolution for CI. The
        // workbench resolves ai.* by calling a model (nondeterministic,
        // needs a provider); a CI run instead pins each ref to a stable
        // value derived from --ai-seed + the ref name, so the same flow
        // produces byte-identical requests on every run without any model.
        if (!string.IsNullOrEmpty(cli.AiSeed))
        {
            SeedAiVars(flow, env, cli.AiSeed);
        }

        // #682 — {{vault.…}} and the other secret-store references in a
        // step's body or server URL, read once before the first request and
        // seeded like keyring entries. A reference that cannot be read stops
        // the run here, naming the package to install or what the store said.
        var (sourcedSecrets, sourceErrors) = await SecretSourceVars.SeedAsync(
            flow.Nodes.SelectMany(n => new[] { n.Body, n.ServerUrl }), env,
            cli.SecretResolver ?? BowireSecretResolver.ForInstalledSources(), ct).ConfigureAwait(false);
        if (sourceErrors.Count > 0)
        {
            foreach (var line in sourceErrors) await stderr.WriteLineAsync("error: " + line).ConfigureAwait(false);
            return 2;
        }

        // #361 — run-scoped secret redactor. The --secret / --secret-file
        // names resolve against the same merged env (after --env-file,
        // --env, keyring, and ai seeding), so a secret sourced from any of
        // those channels registers its value for masking. Built here, after
        // env is final, so every CI sink downstream masks consistently.
        var secretNames = new List<string>(cli.Secrets);
        if (!string.IsNullOrEmpty(cli.SecretFile))
        {
            try
            {
                secretNames.AddRange(SecretRedactor.ReadNamesFile(cli.SecretFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await stderr.WriteLineAsync($"error: Failed to read --secret-file '{cli.SecretFile}': {ex.Message}").ConfigureAwait(false);
                return 2;
            }
        }
        // #946 — a data set drives the whole flow, once per row. Read in
        // full before the first request, so a malformed file fails here.
        var (dataSet, dataError) = await TestRunner.ReadDataSetAsync(cli.DataPath).ConfigureAwait(false);
        if (dataError is not null)
        {
            await stderr.WriteLineAsync("error: " + dataError).ConfigureAwait(false);
            return 2;
        }
        var dataSetName = dataSet is null ? null : Path.GetFileName(cli.DataPath);
        var rows = dataSet?.Rows.ToList() ?? [new DataRow { Iteration = 1 }];
        report.DataSetName = dataSetName;
        report.IterationCount = rows.Count;

        // A secret may be a column of the data set: its value differs per
        // row, and every row's value is masked.
        var secretValues = new List<string>(sourcedSecrets);
        foreach (var row in rows)
        {
            var rowScope = new Dictionary<string, string>(env, StringComparer.Ordinal);
            foreach (var (key, value) in row.Values) rowScope[key] = value;
            foreach (var name in secretNames.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                if (rowScope.TryGetValue(name.Trim(), out var v)) secretValues.Add(v);
            }
        }
        var redactor = secretValues.Count == 0 ? SecretRedactor.Empty : new SecretRedactor(secretValues);

        var sw = Stopwatch.StartNew();
        var anyError = false;
        var anyExpectationFailed = false;
        // #1058 — the steps' scripts, one runtime for the run, so
        // ctx.vars.captured carries from step to step.
        var scripts = BowireScriptSession.FromConfiguration(cli.Configuration);
        // #1111 — ctx.sendRequest through the run's plugins; ctx.vars.collection
        // from what the workbench stored with the flow.
        scripts.SendRequest = BowireScriptSender.Through(registry, cli.Configuration);
        scripts.CollectionVarsJson = flow.Vars?.ToJsonString() ?? "{}";
        // #1071 — the MCP Apps of the run's steps, in a browser started on the
        // first app step and stopped with the run.
        await using var apps = new FlowAppRuns(registry, cli);

        var snapshotDir = SnapshotDirFor(cli.FlowPath, cli.FlowId);
        var flowDir = Path.GetDirectoryName(Path.GetFullPath(cli.FlowPath)) ?? ".";

        // Runs one step execution (one row of a data-driven step, or the
        // whole step when it carries no data source), evaluates its
        // snapshot, and folds the result into the report + console.
        var stepNumber = 0;
        var totalSteps = flow.Nodes.Count * rows.Count;
        // The iteration being run (#946): its number, where its row came
        // from, and whether any of its steps failed.
        DataRow currentRow = rows[0];
        string? iterationLabel = null;
        var iterationFailed = false;
        async Task ExecuteAsync(FlowStep step, Dictionary<string, string> stepEnv, string? rowLabel)
        {
            // #802 — cooperative cancel and progress, before the step runs.
            ct.ThrowIfCancellationRequested();
            stepNumber++;
            // A step of a data-set iteration is named after the iteration and
            // its row, so a failing one says which row it was; a step-level
            // data row (#174) adds its own label after that.
            var label = iterationLabel is null ? rowLabel
                : rowLabel is null ? iterationLabel : $"{iterationLabel} · {rowLabel}";
            if (cli.Progress is not null)
                await cli.Progress($"step {stepNumber}/{totalSteps} · {(string.IsNullOrEmpty(step.Method) ? step.Id : step.Service + "/" + step.Method)}" + (label is null ? "" : $" ({label})")).ConfigureAwait(false);

            var stepResult = await RunStepAsync(step, stepEnv, registry, discovery, cli.BaseUrl, label, scripts, apps,
                cli.Configuration?["Bowire:Flows:StreamTimeoutMs"], Path.GetDirectoryName(Path.GetFullPath(cli.FlowPath!)), ct).ConfigureAwait(false);
            if (dataSet is not null)
            {
                stepResult.Iteration = currentRow.Iteration;
                stepResult.Source = $"{dataSetName} {TestRunner.SourceLabel(dataSet, currentRow)}";
            }
            if (step.Snapshot is { Enabled: true } && !stepResult.Skipped && string.IsNullOrEmpty(stepResult.Error))
            {
                await EvaluateSnapshotAsync(step, stepResult, snapshotDir, cli.UpdateSnapshots, redactor, ct).ConfigureAwait(false);
            }
            report.Steps.Add(stepResult);

            if (!string.IsNullOrEmpty(stepResult.Error)) { anyError = true; iterationFailed = true; }
            if (stepResult.Expectations.Any(e => !e.Passed)) { anyExpectationFailed = true; iterationFailed = true; }

            await PrintStepAsync(stdout, stepResult, redactor).ConfigureAwait(false);
        }

        foreach (var row in rows)
        {
            currentRow = row;
            iterationFailed = false;
            // #946 — the row's columns over the environment, and the
            // iteration's number and count, as a collection run binds them.
            var iterationEnv = new Dictionary<string, string>(env, StringComparer.Ordinal);
            foreach (var (key, value) in row.Values) iterationEnv[key] = value;
            iterationEnv["iteration"] = row.Iteration.ToString(CultureInfo.InvariantCulture);
            iterationEnv["iterationCount"] = rows.Count.ToString(CultureInfo.InvariantCulture);
            if (dataSet is not null)
            {
                var source = TestRunner.SourceLabel(dataSet, row);
                iterationLabel = $"iteration {row.Iteration}, {dataSetName} {source}";
                await stdout.WriteLineAsync($"  iteration {row.Iteration}/{rows.Count} · {dataSetName} {source}").ConfigureAwait(false);
            }

            await RunNodesAsync(iterationEnv).ConfigureAwait(false);
            report.Iterations++;

            if (iterationFailed && cli.FailFast && row.Iteration < rows.Count)
            {
                await stdout.WriteLineAsync($"  stopped after iteration {row.Iteration} of {rows.Count} (--fail-fast)").ConfigureAwait(false);
                break;
            }
        }

        async Task RunNodesAsync(Dictionary<string, string> env)
        {
            foreach (var step in flow.Nodes)
            {
                // Data-driven expansion (#174): a step with a data source runs
                // once per row, the row's columns overriding the --env scope,
                // and reports as `stepId[label]` so JUnit / SARIF group the
                // parameterisation under one step family.
                if (step.Data is not null
                    && string.Equals(step.Type, "request", StringComparison.OrdinalIgnoreCase))
                {
                    IReadOnlyList<FlowDataRow> rows;
                    try
                    {
                        rows = FlowDataSourceExpander.Expand(step.Data, flowDir);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        var invalid = new FlowStepRunResult
                        {
                            StepId = (string.IsNullOrEmpty(step.Id) ? "(unnamed)" : step.Id)
                                + (iterationLabel is null ? "" : $"[{iterationLabel}]"),
                            StepType = step.Type ?? "request",
                            Service = step.Service ?? string.Empty,
                            Method = step.Method ?? string.Empty,
                            Error = $"data source invalid: {ex.Message}",
                        };
                        report.Steps.Add(invalid);
                        anyError = true;
                        await PrintStepAsync(stdout, invalid, redactor).ConfigureAwait(false);
                        continue;
                    }

                    foreach (var row in rows)
                    {
                        var rowEnv = new Dictionary<string, string>(env, StringComparer.Ordinal);
                        foreach (var col in row.Values)
                        {
                            rowEnv[col.Key] = col.Value;
                        }
                        await ExecuteAsync(step, rowEnv, row.Label).ConfigureAwait(false);
                    }
                    continue;
                }

                await ExecuteAsync(step, env, rowLabel: null).ConfigureAwait(false);
            }
        }

        sw.Stop();
        report.DurationMs = sw.ElapsedMilliseconds;
        report.TotalExpectations = report.Steps.Sum(s => s.Expectations.Count);
        report.PassedExpectations = report.Steps.Sum(s => s.Expectations.Count(e => e.Passed));
        report.FailedExpectations = report.TotalExpectations - report.PassedExpectations;
        report.StepErrors = report.Steps.Count(s => !string.IsNullOrEmpty(s.Error));

        await stdout.WriteLineAsync().ConfigureAwait(false);
        var summary = $"  {report.PassedExpectations}/{report.TotalExpectations} expectations passed   "
            + $"{report.Steps.Count - report.StepErrors}/{report.Steps.Count} steps invoked   "
            + (dataSet is null ? "" : $"{report.Iterations}/{rows.Count} iterations   ")
            + $"in {sw.ElapsedMilliseconds} ms";
        await stdout.WriteLineAsync(summary).ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);

        // Compute exit code per the v2.2 CLI contract:
        //   2 — a step errored before evaluation (backend unreachable,
        //       service/method blank, plugin missing). Highest precedence
        //       because a failed invocation invalidates downstream
        //       expectation accounting.
        //   1 — at least one expectation didn't hold.
        //   0 — every step invoked AND every expectation passed.
        var exitCode = anyError ? 2 : (anyExpectationFailed ? 1 : 0);
        report.ExitCode = exitCode;
        cli.OnReport?.Invoke(McpTestReports.From(report, redactor));

        if (!string.IsNullOrEmpty(cli.ReportPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.ReportPath, FlowHtmlReport.Render(report, redactor), ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"  HTML report written to {cli.ReportPath}").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await stderr.WriteLineAsync($"error: Failed to write HTML report: {ex.Message}").ConfigureAwait(false);
            }
        }
        if (!string.IsNullOrEmpty(cli.JUnitPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.JUnitPath, FlowJUnitReport.Render(report, redactor), ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"  JUnit XML written to {cli.JUnitPath}").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await stderr.WriteLineAsync($"error: Failed to write JUnit report: {ex.Message}").ConfigureAwait(false);
            }
        }
        if (!string.IsNullOrEmpty(cli.SarifPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.SarifPath, TestSarifReport.Render(report, redactor), ct).ConfigureAwait(false);
                await stdout.WriteLineAsync($"  SARIF written to {cli.SarifPath}").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await stderr.WriteLineAsync($"error: Failed to write SARIF report: {ex.Message}").ConfigureAwait(false);
            }
        }
        if (cli.Annotations)
        {
            await GitHubAnnotations.WriteAsync(stdout, report, redactor).ConfigureAwait(false);
        }

        // #181 — --fail-on gates the exit code. 'never' runs + reports but
        // always exits 0 (non-blocking pre-merge signal). A step ERROR
        // (exit 2) still escapes so a broken backend / malformed flow is
        // never masked by 'never' — only assertion failures are softened.
        if (string.Equals(cli.FailOn, "never", StringComparison.OrdinalIgnoreCase) && exitCode == 1)
        {
            return 0;
        }

        return exitCode;
    }

    private static async Task<FlowStepRunResult> RunStepAsync(
        FlowStep step, Dictionary<string, string> env, BowireProtocolRegistry registry, RunDiscovery discovery,
        string? baseUrl, string? rowLabel, BowireScriptSession scripts, FlowAppRuns apps, string? streamTimeoutMs,
        string? flowDirectory, CancellationToken ct)
    {
        var baseId = string.IsNullOrEmpty(step.Id) ? "(unnamed)" : step.Id;
        var result = new FlowStepRunResult
        {
            StepId = rowLabel is null ? baseId : $"{baseId}[{rowLabel}]",
            StepType = step.Type ?? "request",
            Service = step.Service ?? string.Empty,
            Method = step.Method ?? string.Empty,
        };

        // #1051 — a replay step plays a recording back into a system.
        if (string.Equals(step.Type, "replay", StringComparison.OrdinalIgnoreCase))
        {
            await RunReplayStepAsync(step, env, registry, baseUrl, flowDirectory, result, ct).ConfigureAwait(false);
            return result;
        }

        // Non-request steps (variable / delay / condition / loop) are
        // structural — T2 doesn't replay them in v0. They surface as
        // "skipped" zero-duration entries so a flow with control nodes
        // doesn't fail outright.
        if (!string.Equals(step.Type, "request", StringComparison.OrdinalIgnoreCase))
        {
            result.Skipped = true;
            return result;
        }
        // Method is required for any protocol — gRPC needs a method name,
        // REST needs the verb. Service may be empty: the REST plugin's
        // ad-hoc codepath (#256) keys off `IsNullOrEmpty(service)` to
        // route schema-free GET / POST / PUT / DELETE / PATCH calls; a
        // gRPC step keeps a non-empty service. Reject only the case
        // where the flow can't possibly invoke anything.
        if (string.IsNullOrEmpty(step.Method))
        {
            result.Error = "step missing method";
            return result;
        }

        // Variable resolution: step.body + step.serverUrl both run
        // through the same minimal resolver. {{var}} and ${var} both
        // resolve against the merged env map; unknown placeholders are
        // left intact so the operator sees the typo.
        var resolvedBody = FlowVariableResolver.Resolve(step.Body ?? "{}", env);
        var serverUrl = !string.IsNullOrEmpty(step.ServerUrl)
            ? FlowVariableResolver.Resolve(step.ServerUrl, env)
            : (baseUrl ?? string.Empty);

        // A flow the workbench wrote names its protocol; this is for the
        // hand-written ones. The rule lives in the registry (#751) so every
        // caller that has to pick one picks the same one.
        var protocolId = step.Protocol;
        IBowireProtocol? protocol = string.IsNullOrEmpty(protocolId)
            ? registry.DefaultProtocol()
            : registry.GetById(protocolId);
        if (protocol is null)
        {
            result.Error = $"protocol '{protocolId ?? "<any>"}' not registered";
            return result;
        }

        // #1053 — discover only where the plugin's invoke needs it, once per
        // server URL for the run; a failure fails this step only.
        if (await discovery.EnsureAsync(protocol, serverUrl, ct).ConfigureAwait(false) is { } discoveryError)
        {
            result.Error = $"discovery failed: {discoveryError}";
            return result;
        }

        // #1058 — the step's pre-request script, with ctx.env over the
        // flow's environment; what it sets there the later steps see. It may
        // change the body and the headers the call goes out with.
        var scriptRequest = new BowireScriptRequest { Url = serverUrl, Method = step.Method!, Body = resolvedBody };
        if (!string.IsNullOrWhiteSpace(step.PreScript))
        {
            var failure = await scripts.RunPreAsync(step.PreScript, protocolId ?? protocol.Id, step.Service ?? "", step.Method!,
                scriptRequest, env, result.ScriptLog).ConfigureAwait(false);
            if (failure is not null)
            {
                result.Error = failure;
                return result;
            }
        }
        var metadata = scriptRequest.Headers.Count == 0
            ? null
            : new Dictionary<string, string>(scriptRequest.Headers, StringComparer.Ordinal);

        // #1050 — the stream the step expects frames on is subscribed before
        // the call, so a frame the call causes is not missed.
        await using var watch = step.Stream is { } streamSpec
            ? await StartStreamWatchAsync(streamSpec, protocol, serverUrl, env, registry, discovery, result, ct).ConfigureAwait(false)
            : null;
        if (step.Stream is not null && watch is null) return result;

        InvokeResult? invocation;
        var sw = Stopwatch.StartNew();
        try
        {
            invocation = await protocol.InvokeAsync(
                serverUrl,
                step.Service!,
                step.Method!,
                new List<string> { scriptRequest.Body },
                showInternalServices: false,
                metadata: metadata,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (PluginBoundary.NonFatal(ex))
        {
            sw.Stop();
            result.LatencyMs = sw.ElapsedMilliseconds;
            result.Error = $"invocation failed: {ex.Message}";
            return result;
        }
        sw.Stop();
        result.LatencyMs = invocation.DurationMs > 0 ? invocation.DurationMs : sw.ElapsedMilliseconds;
        result.Status = invocation.Status;
        result.ResponseBody = invocation.Response;

        // Capture response headers verbatim, case-insensitive lookup so
        // kind=header expectations match irrespective of upstream
        // capitalisation.
        var headers = new Dictionary<string, string>(invocation.Metadata, StringComparer.OrdinalIgnoreCase);
        result.ResponseHeaders = headers;

        var envelope = new FlowRequestEnvelope
        {
            Status = invocation.Status,
            Body = invocation.Response,
            Headers = headers,
            LatencyMs = result.LatencyMs,
        };

        // #1058 — the post-response script; a failure (a ctx.assert among
        // them) fails the step with its message.
        if (!string.IsNullOrWhiteSpace(step.PostScript))
        {
            var response = new BowireScriptResponse
            {
                Body = invocation.Response,
                Status = invocation.Status,
                DurationMs = result.LatencyMs,
                Headers = headers,
            };
            var failure = await scripts.RunPostAsync(step.PostScript, protocolId ?? protocol.Id, step.Service ?? "", step.Method!,
                scriptRequest, response, env, result.ScriptLog).ConfigureAwait(false);
            if (failure is not null)
            {
                result.Error = failure;
                return result;
            }
        }

        // Evaluate the merged v2.2 + v2.1-legacy expectation list. Empty
        // expectation list → step still "passes" (vacuously true) so a
        // flow can exist purely as a smoke-test sequence.
        var effective = step.EffectiveExpectations();
        var stepRollup = FlowExpectationEvaluator.EvaluateStep(result.StepId, effective, envelope);
        foreach (var e in stepRollup.Evaluations)
        {
            result.Expectations.Add(e);
        }

        // #1071 — the app the tool shows, run with this call's input and
        // result; it passes when the app sends the expected message.
        if (step.App is { } app)
        {
            result.Expectations.Add(await apps.RunAsync(step, serverUrl, scriptRequest.Body, invocation.Response, app, ct).ConfigureAwait(false));
        }

        // #1050 — the frames the step expects, waited for until they arrived
        // or the time is up.
        if (watch is not null && step.Stream is { } expected)
        {
            result.Expectations.Add(await watch.AwaitAsync(expected, FlowStreamWatch.TimeoutOf(expected, streamTimeoutMs), ct).ConfigureAwait(false));
        }

        return result;
    }

    /// <summary>
    /// #1051 — play a step's recording back: each recorded call and each frame
    /// of a recorded stream as one send, at the recorded pace unless the step
    /// says <c>fast</c>. The first send that fails or is refused stops it and
    /// fails the step with the reason.
    /// </summary>
    private static async Task RunReplayStepAsync(FlowStep step, Dictionary<string, string> env, BowireProtocolRegistry registry,
        string? baseUrl, string? flowDirectory, FlowStepRunResult result, CancellationToken ct)
    {
        var spec = step.Replay;
        if (spec is null)
        {
            result.Error = "replay step has no recording";
            return;
        }
        Kuestenlogik.Bowire.Mocking.BowireRecording recording;
        try
        {
            if (spec.Recording is { } inline) recording = inline;
            else if (!string.IsNullOrEmpty(spec.File))
            {
                var path = Path.IsPathRooted(spec.File) ? spec.File : Path.Combine(flowDirectory ?? ".", spec.File);
                recording = FlowReplay.ParseRecording(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), spec.Select, spec.File);
            }
            else
            {
                result.Error = "replay step has no recording";
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            result.Error = $"replay recording could not be read: {ex.Message}";
            return;
        }

        result.Service = recording.Name;
        result.Method = string.IsNullOrEmpty(spec.Pace) ? "original" : spec.Pace;
        var sends = FlowReplay.SendsOf(recording, registry, spec, out var skipped);
        if (sends.Count == 0)
        {
            result.Error = skipped > 0
                ? $"replay: none of the recording's {skipped} step(s) or frame(s) can be sent again"
                : "replay: the recording has no steps to play";
            return;
        }
        var serverUrl = !string.IsNullOrEmpty(spec.ServerUrl) ? FlowVariableResolver.Resolve(spec.ServerUrl, env) : null;
        var outcome = await FlowReplay.PlayAsync(sends, registry, FlowReplay.IsOriginalPace(spec.Pace), serverUrl,
            s => FlowVariableResolver.Resolve(s, env), null, skipped, ct).ConfigureAwait(false);
        result.LatencyMs = outcome.DurationMs;
        result.Status = $"OK · {outcome.Sent}/{outcome.Total} sent" + (skipped > 0 ? $", {skipped} skipped" : "");
        if (outcome.Error is not null)
        {
            result.Status = $"Error · {outcome.Sent}/{outcome.Total} sent";
            result.Error = "replay: " + outcome.Error;
        }
    }

    /// <summary>
    /// #1050 — subscribe to the stream a step expects frames on: its own
    /// protocol and server unless the expectation names others. Null, with
    /// the step's error set, when that fails.
    /// </summary>
    private static async Task<FlowStreamWatch?> StartStreamWatchAsync(
        FlowStreamExpectation stream, IBowireProtocol stepProtocol, string stepServerUrl, Dictionary<string, string> env,
        BowireProtocolRegistry registry, RunDiscovery discovery, FlowStepRunResult result, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(stream.Method))
        {
            result.Error = "stream expectation missing method";
            return null;
        }
        var protocol = string.IsNullOrEmpty(stream.Protocol) ? stepProtocol : registry.GetById(stream.Protocol);
        if (protocol is null)
        {
            result.Error = $"stream protocol '{stream.Protocol}' not registered";
            return null;
        }
        var serverUrl = string.IsNullOrEmpty(stream.ServerUrl) ? stepServerUrl : FlowVariableResolver.Resolve(stream.ServerUrl, env);
        if (await discovery.EnsureAsync(protocol, serverUrl, ct).ConfigureAwait(false) is { } discoveryError)
        {
            result.Error = $"stream discovery failed: {discoveryError}";
            return null;
        }
        var body = string.IsNullOrEmpty(stream.Body) ? null : FlowVariableResolver.Resolve(stream.Body, env);
        var watch = new FlowStreamWatch(protocol);
        try
        {
            await watch.StartAsync(serverUrl, stream.Service ?? string.Empty, FlowVariableResolver.Resolve(stream.Method, env),
                body, null, ct).ConfigureAwait(false);
            return watch;
        }
        catch (Exception ex) when (PluginBoundary.NonFatal(ex))
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            result.Error = $"stream subscribe failed: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Where this flow's baselines live. The rule is
    /// <see cref="FlowSnapshotStore"/>'s, so the workbench's approve action
    /// writes the file this runner later reads.
    /// </summary>
    internal static string SnapshotDirFor(string flowPath, string? flowId)
        => FlowSnapshotStore.DirectoryFor(flowPath, flowId);

    /// <summary>
    /// #171 — capture-once / diff-on-change. Missing baseline (or
    /// <c>--update-snapshots</c>) writes the actual response and reports a
    /// passing "captured" result; an existing baseline is diffed via
    /// <see cref="FlowSnapshotComparer"/> and every drift line lands as a
    /// failing expectation-shaped result, so JUnit / SARIF / annotations
    /// pick snapshot failures up without special-casing.
    /// </summary>
    private static async Task EvaluateSnapshotAsync(
        FlowStep step, FlowStepRunResult result, string snapshotDir, bool update, SecretRedactor redactor, CancellationToken ct)
    {
        var cfg = step.Snapshot!;
        var file = FlowSnapshotStore.FileFor(snapshotDir, result.StepId);
        // #584 - a snapshot is a file that gets committed: the run's secrets are masked before it is
        // written, and the response is masked the same way before it is compared, so a masked
        // baseline matches the response it was taken from.
        var actual = redactor.Redact(result.ResponseBody ?? string.Empty);

        try
        {
            if (update || !File.Exists(file))
            {
                Directory.CreateDirectory(snapshotDir);
                await File.WriteAllTextAsync(file, actual, ct).ConfigureAwait(false);
                result.Expectations.Add(new FlowExpectationResult
                {
                    Passed = true,
                    Kind = FlowExpectationKind.Snapshot,
                    Message = update
                        ? $"snapshot updated → {file}"
                        : $"snapshot captured → {file}",
                });
                return;
            }

            var baseline = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var diffs = FlowSnapshotComparer.Compare(baseline, actual, cfg.Mode, cfg.Ignore);
            if (diffs.Count == 0)
            {
                result.Expectations.Add(new FlowExpectationResult
                {
                    Passed = true,
                    Kind = FlowExpectationKind.Snapshot,
                    Message = cfg.Mode == FlowSnapshotMode.Structural
                        ? "snapshot matches (structural)"
                        : "snapshot matches (exact)",
                });
                return;
            }
            foreach (var diff in diffs)
            {
                result.Expectations.Add(new FlowExpectationResult
                {
                    Passed = false,
                    Kind = FlowExpectationKind.Snapshot,
                    Message = $"snapshot drift: {diff} (re-baseline via --update-snapshots)",
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            result.Expectations.Add(new FlowExpectationResult
            {
                Passed = false,
                Kind = FlowExpectationKind.Snapshot,
                Message = $"snapshot I/O failed: {ex.Message}",
            });
        }
    }

    /// <summary>Step ids are workbench-generated ("node_…") but a hand-written flow may carry anything — sanitise for the filesystem.</summary>
    private static string SafeFileName(string stepId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = stepId.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// #181 — read one <c>--env-file</c>: KEY=VALUE per line, dotenv-style.
    /// Blank lines and <c>#</c> comments are skipped; the surviving lines
    /// run through the same KEY=VALUE parsing as <c>--env</c> repeats, so
    /// malformed lines are ignored rather than fatal.
    /// </summary>
    internal static List<string> ReadEnvFileLines(string path)
    {
        var lines = new List<string>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            lines.Add(line);
        }
        return lines;
    }

    /// <summary>
    /// Build the resolver's variable map from the CLI <c>--env KEY=VALUE</c>
    /// repeats. Later occurrences win, matching the dotnet-style
    /// environment-merge convention.
    /// </summary>
    internal static Dictionary<string, string> MergeEnv(IEnumerable<string>? envOverrides)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (envOverrides is null) return merged;
        foreach (var raw in envOverrides)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var idx = raw.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0) continue;
            var key = raw[..idx].Trim();
            var value = raw[(idx + 1)..];
            if (key.Length == 0) continue;
            merged[key] = value;
        }
        return merged;
    }

    // #208 Phase 5 — keyring ref scanners. Match the two placeholder forms
    // the resolver understands; the captured group is the ref that follows
    // the `keyring.` prefix (e.g. 'github.com/deploy-bot').
    private static readonly Regex KeyringCurly = new(
        @"\{\{\s*keyring\.([^}\s]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex KeyringDollar = new(
        @"\$\{\s*keyring\.([^}\s]+)\s*\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Resolve every <c>{{keyring.X}}</c> / <c>${keyring.X}</c> ref the flow
    /// references against the OS credential store (once per distinct ref)
    /// and seed <paramref name="env"/> under the full <c>keyring.X</c> key
    /// so <see cref="FlowVariableResolver"/>'s bare-env fallback substitutes
    /// it. An explicit <c>--env</c> entry for the same key wins; an
    /// unresolved ref is left out so the placeholder survives to the
    /// assertion.
    /// </summary>
    private static void SeedKeyringVars(
        FlowDefinition flow, Dictionary<string, string> env, KeyringResolver resolver)
    {
        if (!resolver.Enabled || flow.Nodes is null) return;
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in flow.Nodes)
        {
            CollectKeyringRefs(step.Body, refs);
            CollectKeyringRefs(step.ServerUrl, refs);
        }
        foreach (var reference in refs)
        {
            var key = "keyring." + reference;
            if (env.ContainsKey(key)) continue; // explicit --env override wins
            var result = resolver.Resolve(reference);
            if (result.Status == KeyringReadStatus.Found && result.Value is not null)
            {
                env[key] = result.Value;
            }
        }
    }

    private static void CollectKeyringRefs(string? text, HashSet<string> refs)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match m in KeyringCurly.Matches(text)) refs.Add(m.Groups[1].Value);
        foreach (Match m in KeyringDollar.Matches(text)) refs.Add(m.Groups[1].Value);
    }

    // #208 Phase 5 — ai.* ref scanners, mirroring the keyring pair. The
    // captured group is the ref that follows the `ai.` prefix.
    private static readonly Regex AiCurly = new(
        @"\{\{\s*ai\.([^}\s]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex AiDollar = new(
        @"\$\{\s*ai\.([^}\s]+)\s*\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Seed every <c>{{ai.X}}</c> / <c>${ai.X}</c> ref the flow references
    /// with a deterministic value derived from <paramref name="seed"/> +
    /// the ref name, writing it into <paramref name="env"/> under the full
    /// <c>ai.X</c> key so <see cref="FlowVariableResolver"/>'s bare-env
    /// fallback substitutes it. An explicit <c>--env</c> entry wins.
    /// </summary>
    private static void SeedAiVars(FlowDefinition flow, Dictionary<string, string> env, string seed)
    {
        if (flow.Nodes is null) return;
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in flow.Nodes)
        {
            CollectAiRefs(step.Body, refs);
            CollectAiRefs(step.ServerUrl, refs);
        }
        foreach (var reference in refs)
        {
            var key = "ai." + reference;
            if (env.ContainsKey(key)) continue; // explicit --env override wins
            env[key] = DeterministicAiValue(seed, reference);
        }
    }

    private static void CollectAiRefs(string? text, HashSet<string> refs)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match m in AiCurly.Matches(text)) refs.Add(m.Groups[1].Value);
        foreach (Match m in AiDollar.Matches(text)) refs.Add(m.Groups[1].Value);
    }

    /// <summary>
    /// Deterministic, seed-derived stand-in for an AI-suggested value:
    /// <c>{name}-{hash}</c> where hash is FNV-1a-32 over
    /// <c>seed \x1f name</c>. Stable across runs and machines for a given
    /// (seed, name), so CI assertions can pin against it.
    /// </summary>
    internal static string DeterministicAiValue(string seed, string name)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(seed + "" + name);
        uint hash = 2166136261; // FNV offset basis
        unchecked
        {
            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= 16777619; // FNV prime — wrap on overflow
            }
        }
        return string.Create(CultureInfo.InvariantCulture, $"{name}-{hash:x8}");
    }

    private static async Task PrintStepAsync(TextWriter stdout, FlowStepRunResult step, SecretRedactor redactor)
    {
        var useColor = UseColor(stdout);
        if (step.Skipped)
        {
            await stdout.WriteLineAsync($"  SKIP  {step.StepId}   (type: {step.StepType})").ConfigureAwait(false);
            return;
        }
        var passed = string.IsNullOrEmpty(step.Error) && step.Expectations.All(e => e.Passed);
        var marker = passed ? Green("PASS", useColor) : Red("FAIL", useColor);
        var endpoint = string.IsNullOrEmpty(step.Service) ? "" : $"{step.Service} / {step.Method}";
        await stdout.WriteLineAsync($"  {marker}  {step.StepId}   {endpoint}   {step.Status ?? ""} · {step.LatencyMs}ms").ConfigureAwait(false);
        foreach (var line in step.ScriptLog)
        {
            await stdout.WriteLineAsync($"        log: {redactor.Redact(line)}").ConfigureAwait(false);
        }
        if (!string.IsNullOrEmpty(step.Error))
        {
            await stdout.WriteLineAsync($"        {Red("error: " + redactor.Redact(step.Error), useColor)}").ConfigureAwait(false);
            return;
        }
        foreach (var e in step.Expectations)
        {
            var icon = e.Passed ? Green("✓", useColor) : Red("✗", useColor);
            await stdout.WriteLineAsync($"        {icon} {redactor.Redact(e.Message)}").ConfigureAwait(false);
        }
    }

    private static string Green(string s, bool useColor) => useColor ? $"\x1b[32m{s}\x1b[0m" : s;
    private static string Red(string s, bool useColor)   => useColor ? $"\x1b[31m{s}\x1b[0m" : s;
}

/// <summary>
/// Typed options carried from <see cref="Cli.BowireCli"/> into
/// <see cref="FlowTestRunner.RunAsync"/>. Lives separately from
/// <see cref="TestCliOptions"/> because the flow runner needs the
/// flow-specific <c>--base-url</c> and <c>--env</c> repeats the recording
/// runner doesn't.
/// </summary>
internal sealed class FlowTestCliOptions
{
    /// <summary>#802 — called before each step with a short line; see <c>TestCliOptions.Progress</c>.</summary>
    public Func<string, Task>? Progress { get; set; }

    /// <summary>#811 — receives the finished run; see <c>TestCliOptions.OnReport</c>.</summary>
    public Action<Kuestenlogik.Bowire.Mcp.Tasks.BowireTestRunReport>? OnReport { get; set; }

    /// <summary>Path to the flow JSON file (positional arg).</summary>
    public string? FlowPath { get; set; }
    /// <summary>
    /// Which flow inside a workbench <c>flows.json</c> envelope to run.
    /// Null for a single-flow file, and for an envelope holding exactly
    /// one flow.
    /// </summary>
    public string? FlowId { get; set; }
    /// <summary>Optional HTML report output (<c>--report</c>).</summary>
    public string? ReportPath { get; set; }
    /// <summary>Optional JUnit XML report output (<c>--junit</c>).</summary>
    public string? JUnitPath { get; set; }
    /// <summary>Optional SARIF 2.1.0 report output (<c>--sarif</c>).</summary>
    public string? SarifPath { get; set; }
    /// <summary>#181 — <c>--fail-on</c> exit-code gate: <c>any</c> (default) or <c>never</c>.</summary>
    public string FailOn { get; set; } = "any";
    /// <summary>Emit GitHub Actions <c>::error</c> annotations per failure (<c>--annotations</c>).</summary>
    public bool Annotations { get; set; }
    /// <summary>Re-capture every snapshot baseline instead of diffing (<c>--update-snapshots</c>).</summary>
    public bool UpdateSnapshots { get; set; }
    /// <summary>Fallback server URL used when a step doesn't carry its own (<c>--base-url</c>).</summary>
    public string? BaseUrl { get; set; }
    /// <summary><c>KEY=VALUE</c> pairs that populate the variable resolver (<c>--env</c>, repeatable).</summary>
    public IReadOnlyList<string> EnvOverrides { get; set; } = Array.Empty<string>();
    /// <summary>Dotenv-style files whose lines seed the resolver before <see cref="EnvOverrides"/> (<c>--env-file</c>, repeatable).</summary>
    public IReadOnlyList<string> EnvFiles { get; set; } = Array.Empty<string>();
    /// <summary>
    /// #208 Phase 5 — resolve <c>{{keyring.service/account}}</c> refs from
    /// the runner's OS credential store (<c>--keyring</c>). Off by default so
    /// a CI job explicitly opts into reading the machine's secret store.
    /// </summary>
    public bool Keyring { get; set; }

    /// <summary>
    /// #208 Phase 5 — deterministic seed for <c>{{ai.*}}</c> refs
    /// (<c>--ai-seed</c>). When set, each ai ref resolves to a stable
    /// value derived from the seed + ref name (no model call), so CI runs
    /// are byte-reproducible. Null leaves ai refs unresolved (the workbench
    /// resolves them via a model; the CLI has none).
    /// </summary>
    public string? AiSeed { get; set; }

    /// <summary>#1058: the configuration the step scripts' sandbox limits are read from (<c>Bowire:Scripting:*</c>).</summary>
    public Microsoft.Extensions.Configuration.IConfiguration? Configuration { get; set; }

    /// <summary>#1071: run MCP Apps in a visible browser window (<c>--app-browser headed</c>) instead of headless.</summary>
    public bool AppBrowserHeaded { get; set; }

    /// <summary>
    /// #682 - reads <c>{{vault.…}}</c> and the other secret-store references;
    /// null means the installed sources. Tests set one.
    /// </summary>
    public Kuestenlogik.Bowire.Secrets.BowireSecretResolver? SecretResolver { get; set; }

    /// <summary>
    /// #361 — <c>--secret KEY</c> (repeatable): names of variables whose
    /// resolved values are masked in every CI output sink.
    /// </summary>
    public IReadOnlyList<string> Secrets { get; set; } = Array.Empty<string>();

    /// <summary>
    /// #361 — <c>--secret-file</c>: file listing one secret variable name per
    /// line (blank lines / <c>#</c> comments ignored).
    /// </summary>
    public string? SecretFile { get; set; }

    /// <summary>
    /// #946 — a CSV or JSON data set: the whole flow runs once per row, the
    /// row's columns bound over the environment, with <c>{{iteration}}</c>
    /// and <c>{{iterationCount}}</c>. Each step result names its iteration
    /// and the row's source line.
    /// </summary>
    public string? DataPath { get; set; }

    /// <summary>With <see cref="DataPath"/>: stop after the first iteration that has a failure.</summary>
    public bool FailFast { get; set; }
}

// ---- Run-report record types — consumed by FlowJUnitReport + FlowHtmlReport ----

internal sealed class FlowRunReport
{
    public string FlowId { get; set; } = string.Empty;
    public string FlowName { get; set; } = string.Empty;
    public string FlowPath { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public long DurationMs { get; set; }
    public int TotalExpectations { get; set; }
    public int PassedExpectations { get; set; }
    public int FailedExpectations { get; set; }
    public int StepErrors { get; set; }
    public int ExitCode { get; set; }
    /// <summary>#946: the data set's file name, or <c>null</c> for a run without one.</summary>
    public string? DataSetName { get; set; }
    /// <summary>#946: iterations run (1 without a data set; fewer than the rows after --fail-fast).</summary>
    public int Iterations { get; set; }
    /// <summary>#946: rows in the data set (1 without one).</summary>
    public int IterationCount { get; set; }
    public List<FlowStepRunResult> Steps { get; } = new();
}

internal sealed class FlowStepRunResult
{
    public string StepId { get; set; } = string.Empty;
    public string StepType { get; set; } = "request";
    public string Service { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string? Status { get; set; }
    public long LatencyMs { get; set; }
    public string? ResponseBody { get; set; }
    public IReadOnlyDictionary<string, string> ResponseHeaders { get; set; }
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public string? Error { get; set; }
    /// <summary>True when the step was a control-flow / variable node that T2 v0 skips.</summary>
    public bool Skipped { get; set; }
    public List<FlowExpectationResult> Expectations { get; } = new();
    /// <summary>#946: the data-set iteration this result belongs to; 0 without a data set.</summary>
    public int Iteration { get; set; }
    /// <summary>#946: where the iteration's row came from (<c>rows.csv line 3</c>); <c>null</c> without a data set.</summary>
    public string? Source { get; set; }
    /// <summary>#1058: what the step's scripts wrote with <c>ctx.log</c>, in order.</summary>
    public List<string> ScriptLog { get; } = new();
}
