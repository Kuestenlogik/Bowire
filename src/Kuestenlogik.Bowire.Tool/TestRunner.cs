// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire;
using Kuestenlogik.Bowire.App.Configuration;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Scripting;
using Kuestenlogik.Bowire.Paths;
using Kuestenlogik.Bowire.DataSets;
using Kuestenlogik.Bowire.DataSets.V1;

using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// CLI test runner — loads a test collection JSON file, invokes each test
/// in-process via the protocol registry (no HTTP detour), runs assertions,
/// prints results, and exits with code 0/1. Supports the same operators as
/// the in-browser Tests tab so collections are portable in both directions.
/// </summary>
internal static class TestRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // ANSI colour escapes only when (a) the writer IS the real Console.Out
    // and (b) the real Console isn't redirected. A StringWriter handed in
    // by a test or by an embedded caller gets plain text — no escapes
    // pollute the captured output, no escape-sequence mismatch breaks
    // string-Contains assertions.
    private static bool UseColor(TextWriter writer)
        => ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected;

    /// <summary>
    /// Run a Bowire test collection. <paramref name="output"/> and
    /// <paramref name="error"/> redirect stdout / stderr without touching
    /// <see cref="Console.Out"/>; defaults wire to the real console. The
    /// CLI handler hands the framework's
    /// <c>ParseResult.InvocationConfiguration.Output/.Error</c> through,
    /// tests pass their own <see cref="StringWriter"/> for capture.
    /// </summary>
    /// <summary>
    /// #181 — run every Flow JSON in a git-native workspace directory.
    /// Discovers <c>&lt;dir&gt;/flows/*.json</c> (or <c>&lt;dir&gt;/*.json</c>
    /// when there's no <c>flows/</c> subdir), runs each through
    /// <see cref="RunAsync"/>, and returns the worst exit code — so one
    /// failing flow fails the whole run. Per-flow reports are written
    /// next to each flow (report path treated as a suffix) so a CI
    /// reporter can glob them.
    /// </summary>
    public static async Task<int> RunWorkspaceAsync(
        string workspaceDir, TestCliOptions cli, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(cli);
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        if (!Directory.Exists(workspaceDir))
        {
            await WriteErrorAsync(stderr, $"Workspace directory not found: {workspaceDir}").ConfigureAwait(false);
            return 2;
        }

        var flowsDir = Path.Combine(workspaceDir, "flows");
        var searchDir = Directory.Exists(flowsDir) ? flowsDir : workspaceDir;
        var files = Directory.GetFiles(searchDir, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        if (files.Length == 0)
        {
            await WriteErrorAsync(stderr, $"No flow / test JSON files in {searchDir}.").ConfigureAwait(false);
            return 2;
        }

        await WriteHeaderAsync(stdout, $"Bowire Test Runner   workspace: {searchDir}   ({files.Length} files)").ConfigureAwait(false);

        var worst = 0;
        foreach (var file in files)
        {
            var rc = await RunFlowFileAsync(file, cli, stdout, stderr).ConfigureAwait(false);
            // Worst-of: 2 (error) beats 1 (fail) beats 0 (pass).
            if (rc > worst) worst = rc;
        }
        return worst;
    }

    /// <summary>
    /// #365 — run the suite of a workspace the workbench saved, addressed by
    /// its id rather than by a path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The path form needs the caller to know where a workspace's files
    /// ended up, which depends on whether it is git-native and on the
    /// identity's slot. The id is what the workbench shows and what a person
    /// would say out loud, so it is what CI should be able to name.
    /// </para>
    /// <para>
    /// Resolved through the inventory rather than by looking for a directory:
    /// a git-native workspace's flows live in its checkout, and only the
    /// inventory knows that. This runs the one file the workspace keeps its
    /// flows in, where the path form globs a directory — so a checkout whose
    /// root also holds <c>package.json</c> does not have it handed to the
    /// test runner.
    /// </para>
    /// </remarks>
    public static async Task<int> RunWorkspaceIdAsync(
        string workspaceId, TestCliOptions cli, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(cli);
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        var known = WorkbenchWorkspaces.All();
        if (known.Count == 0)
        {
            await WriteErrorAsync(stderr,
                "No workspaces have been saved yet. Create one in the workbench, or point --workspace at a directory.")
                .ConfigureAwait(false);
            return 2;
        }

        var match = known.FirstOrDefault(
            w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        if (match is null)
        {
            // Naming what does exist: an id is easy to mistype and there is
            // no other way to see the list from here.
            await WriteErrorAsync(stderr,
                $"No workspace with id '{workspaceId}'. Known ids: {string.Join(", ", known.Select(w => w.Id))}")
                .ConfigureAwait(false);
            return 2;
        }

        var flowsFile = WorkbenchWorkspaces.FlowsFile(match);
        if (!File.Exists(flowsFile))
        {
            await WriteErrorAsync(stderr,
                $"Workspace '{match.Id}' has no flows yet ({flowsFile}).").ConfigureAwait(false);
            return 2;
        }

        await WriteHeaderAsync(stdout,
            $"Bowire Test Runner   workspace: {match.Name} ({match.Id})   {flowsFile}").ConfigureAwait(false);

        return await RunFlowFileAsync(flowsFile, cli, stdout, stderr).ConfigureAwait(false);
    }

    /// <summary>
    /// Run one file: every flow in it when it is a workbench envelope, the
    /// file itself when it is a single flow.
    /// </summary>
    /// <remarks>
    /// The workbench keeps a workspace's flows in one <c>flows.json</c>
    /// envelope. Each is run named by its id, rather than the envelope being
    /// handed to the runner as if it were a single flow — which is what used
    /// to happen, and ended in "Flow has no nodes" with nothing executed.
    /// </remarks>
    private static async Task<int> RunFlowFileAsync(
        string file, TestCliOptions cli, TextWriter stdout, TextWriter stderr)
    {
        var worst = 0;

        var ids = await EnvelopeIdsAsync(file).ConfigureAwait(false);
        if (ids.Count > 0)
        {
            foreach (var id in ids)
            {
                var perEnvelopeFlow = BuildPerFlowOptions(cli, file, reportKey: id);
                perEnvelopeFlow.FlowId = id;
                var envelopeRc = await RunAsync(perEnvelopeFlow, stdout, stderr).ConfigureAwait(false);
                if (envelopeRc > worst) worst = envelopeRc;
            }
            return worst;
        }

        // Per-flow report paths: <report>.<flow>.<ext> so a glob picks all
        // of them up; null stays null.
        var perFlow = BuildPerFlowOptions(cli, file, Path.GetFileNameWithoutExtension(file));
        return await RunAsync(perFlow, stdout, stderr).ConfigureAwait(false);
    }

    /// <summary>
    /// The flow ids in <paramref name="file"/> when it is a workbench
    /// envelope; empty when it is a single flow or anything else.
    /// </summary>
    private static async Task<IReadOnlyList<string>> EnvelopeIdsAsync(string file)
    {
        try
        {
            return FlowTestRunner.EnvelopeFlowIds(await File.ReadAllTextAsync(file).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Unreadable here means unreadable in RunAsync a moment later,
            // which reports it properly. Treat it as "not an envelope" and
            // let the normal path produce the message.
            return [];
        }
    }

    /// <summary>
    /// Per-flow options for a workspace run. <paramref name="reportKey"/>
    /// distinguishes the report files — the file stem for a flow of its
    /// own, the flow id for one inside an envelope, where every flow
    /// otherwise shares a stem.
    /// </summary>
    private static TestCliOptions BuildPerFlowOptions(TestCliOptions cli, string file, string reportKey)
        => new()
        {
            CollectionPath = file,
            JUnitPath = SuffixReport(cli.JUnitPath, reportKey),
            SarifPath = SuffixReport(cli.SarifPath, reportKey),
            ReportPath = SuffixReport(cli.ReportPath, reportKey),
            Annotations = cli.Annotations,
            UpdateSnapshots = cli.UpdateSnapshots,
            FailOn = cli.FailOn,
            BaseUrl = cli.BaseUrl,
            EnvOverrides = cli.EnvOverrides,
            EnvFiles = cli.EnvFiles,
            Keyring = cli.Keyring,
            AiSeed = cli.AiSeed,
            Secrets = cli.Secrets,
            SecretFile = cli.SecretFile,
            Configuration = cli.Configuration,
            // #946 — a workspace run with a data set runs every flow once
            // per row.
            DataPath = cli.DataPath,
            FailFast = cli.FailFast,
            SecretResolver = cli.SecretResolver,
        };

    /// <summary>
    /// Turn a single report path into a per-flow variant so the workspace
    /// run doesn't overwrite one file per flow:
    /// <c>results.xml</c> + flow <c>smoke</c> → <c>results.smoke.xml</c>.
    /// Null / empty passes through (report disabled).
    /// </summary>
    private static string? SuffixReport(string? path, string key)
    {
        if (string.IsNullOrEmpty(path)) return null;
        // The key is already what distinguishes this flow -- a file stem
        // or a flow id -- so it is used as given rather than run through
        // a path helper that would quietly mangle an id with a dot in it.
        var stem = key;
        var dir = Path.GetDirectoryName(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var combined = $"{name}.{stem}{ext}";
        return string.IsNullOrEmpty(dir) ? combined : Path.Combine(dir, combined);
    }

    public static async Task<int> RunAsync(
        TestCliOptions cli,
        TextWriter? output = null,
        TextWriter? error = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cli);

        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        if (string.IsNullOrEmpty(cli.CollectionPath))
        {
            await WriteErrorAsync(stderr, "Usage: bowire test <collection.json> [--report path.html] [--junit path.xml]").ConfigureAwait(false);
            return 2;
        }

        if (!File.Exists(cli.CollectionPath))
        {
            await WriteErrorAsync(stderr, $"Collection file not found: {cli.CollectionPath}").ConfigureAwait(false);
            return 2;
        }

        // v2.2 — `bowire test` accepts EITHER a recording/test-collection
        // (the v2.1 shape this runner has always handled) OR a Flow JSON
        // document (the v2.2 T2 deliverable). Discriminated by JSON
        // shape: a top-level "nodes" array is the Flow canonical
        // discriminator the workbench writes. Dispatch happens here
        // rather than at the CLI layer because the file format is the
        // operator's choice — they shouldn't have to pick a flag.
        string rawJson;
        try
        {
            rawJson = await File.ReadAllTextAsync(cli.CollectionPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            await WriteErrorAsync(stderr, $"Failed to read file: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
        if (FlowTestRunner.LooksLikeFlow(rawJson))
        {
            var flowCli = new FlowTestCliOptions
            {
                FlowPath = cli.CollectionPath,
                FlowId = cli.FlowId,
                ReportPath = cli.ReportPath,
                JUnitPath = cli.JUnitPath,
                SarifPath = cli.SarifPath,
                FailOn = cli.FailOn,
                Annotations = cli.Annotations,
                UpdateSnapshots = cli.UpdateSnapshots,
                BaseUrl = cli.BaseUrl,
                EnvOverrides = cli.EnvOverrides,
                EnvFiles = cli.EnvFiles,
                Keyring = cli.Keyring,
                AiSeed = cli.AiSeed,
                Secrets = cli.Secrets,
                SecretFile = cli.SecretFile,
                Progress = cli.Progress,
                DataPath = cli.DataPath,
                FailFast = cli.FailFast,
                OnReport = cli.OnReport,
                Configuration = cli.Configuration,
                AppBrowserHeaded = cli.AppBrowserHeaded,
                SecretResolver = cli.SecretResolver,
            };
            if (!string.IsNullOrEmpty(cli.OnlyTest))
            {
                // A flow step depends on the steps before it; it re-runs with its flow.
                await WriteErrorAsync(stderr, "A single test can be re-run from a collection, not from a flow; run the flow again.").ConfigureAwait(false);
                return 2;
            }
            return await FlowTestRunner.RunAsync(flowCli, stdout, stderr, ct).ConfigureAwait(false);
        }

        TestCollection? collection;
        try
        {
            collection = JsonSerializer.Deserialize<TestCollection>(rawJson, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            await WriteErrorAsync(stderr, $"Failed to parse collection: {ex.Message}").ConfigureAwait(false);
            return 2;
        }

        if (collection is null || collection.Tests is null || collection.Tests.Count == 0)
        {
            await WriteErrorAsync(stderr, "Collection has no tests.").ConfigureAwait(false);
            return 2;
        }

        if (!string.IsNullOrEmpty(cli.OnlyTest))
        {
            collection.Tests = collection.Tests.Where(t => string.Equals(TestNameOf(t), cli.OnlyTest, StringComparison.Ordinal)).ToList();
            if (collection.Tests.Count == 0)
            {
                await WriteErrorAsync(stderr, $"The collection has no test named '{cli.OnlyTest}'.").ConfigureAwait(false);
                return 2;
            }
        }

        // #361 — resolve the run-scoped secret redactor. The named
        // variables (--secret / --secret-file) resolve normally into the
        // request/assertion text; their *values* — collected from the
        // collection- and test-level environment blocks — register here so
        // every CI sink (TTY, JUnit, SARIF, ::error) masks them before the
        // text is written. Values that don't resolve are simply absent.
        var secretNames = new List<string>(cli.Secrets);
        if (!string.IsNullOrEmpty(cli.SecretFile))
        {
            try
            {
                secretNames.AddRange(SecretRedactor.ReadNamesFile(cli.SecretFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await WriteErrorAsync(stderr, $"Failed to read --secret-file '{cli.SecretFile}': {ex.Message}").ConfigureAwait(false);
                return 2;
            }
        }
        // #682 - {{vault.…}} and the other secret-store references, read once
        // before the first request into the collection's variables. Their
        // values are secrets without being named so.
        collection.Environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
        var (sourcedSecrets, sourceErrors) = await SecretSourceVars.SeedAsync(
            CollectionTexts(collection), collection.Environment,
            cli.SecretResolver ?? BowireSecretResolver.ForInstalledSources(), ct).ConfigureAwait(false);
        if (sourceErrors.Count > 0)
        {
            foreach (var line in sourceErrors) await WriteErrorAsync(stderr, line).ConfigureAwait(false);
            return 2;
        }

        var redactor = SecretRedactor.Empty;
        var secretValues = new List<string>(sourcedSecrets);
        if (secretNames.Count > 0)
        {
            CollectSecretValues(collection.Environment, secretNames, secretValues);
            foreach (var t in collection.Tests) CollectSecretValues(t.Environment, secretNames, secretValues);
        }
        if (secretValues.Count > 0) redactor = new SecretRedactor(secretValues);

        // #675 — the data set is read in full before the first request: an
        // empty or malformed file fails here, naming the line or item.
        var (dataSet, dataError) = await ReadDataSetAsync(cli.DataPath).ConfigureAwait(false);
        if (dataError is not null)
        {
            await WriteErrorAsync(stderr, dataError).ConfigureAwait(false);
            return 2;
        }

        // Initialize the protocol registry once and reuse for every test
        var registry = BowireProtocolRegistry.Discover();
        var discovery = new RunDiscovery();
        // #672 — the pre/post-request scripts of the run, one captured bag for all its tests.
        var scripts = BowireScriptSession.FromConfiguration(cli.Configuration);
        // #1111 — a script's ctx.sendRequest goes through the same plugins.
        scripts.SendRequest = BowireScriptSender.Through(registry, cli.Configuration);
        scripts.CollectionVarsJson = collection.Vars?.ToJsonString() ?? "{}";
        // Don't initialize protocols with a service provider — standalone mode

        await stdout.WriteLineAsync().ConfigureAwait(false);
        await WriteHeaderAsync(stdout, $"Bowire Test Runner   collection: {Path.GetFileName(cli.CollectionPath)}").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        var report = new RunReport
        {
            CollectionName = collection.Name ?? Path.GetFileNameWithoutExtension(cli.CollectionPath),
            CollectionPath = cli.CollectionPath,
            StartedAt = DateTime.UtcNow,
            DataSetName = dataSet is null ? null : Path.GetFileName(cli.DataPath),
        };

        var totalAssertions = 0;
        var passedAssertions = 0;
        var failedTests = 0;

        // Without a data set the collection runs once, as iteration 1 of 1.
        var rows = dataSet?.Rows.ToList() ?? [new DataRow { Iteration = 1 }];
        var totalSteps = rows.Count * collection.Tests.Count;
        var step = 0;
        foreach (var row in rows)
        {
            var iterationVars = new Dictionary<string, string>(row.Values, StringComparer.Ordinal)
            {
                ["iteration"] = row.Iteration.ToString(CultureInfo.InvariantCulture),
                ["iterationCount"] = rows.Count.ToString(CultureInfo.InvariantCulture),
            };
            if (dataSet is not null)
            {
                await stdout.WriteLineAsync(Dim($"  iteration {row.Iteration}/{rows.Count} · {report.DataSetName} {SourceLabel(dataSet, row)}", UseColor(stdout))).ConfigureAwait(false);
            }

            var iterationFailed = false;
            foreach (var test in collection.Tests)
            {
                // #802 — cooperative cancel and progress, before the test runs.
                ct.ThrowIfCancellationRequested();
                step++;
                if (cli.Progress is not null)
                {
                    await cli.Progress($"step {step}/{totalSteps} · {test.Name ?? (test.Service + "/" + test.Method)}"
                        + (dataSet is null ? "" : $" (iteration {row.Iteration}/{rows.Count})")).ConfigureAwait(false);
                }
                var result = await RunTestAsync(test, collection, registry, discovery, scripts, iterationVars);
                result.TestName = TestNameOf(test);
                if (dataSet is not null)
                {
                    result.Iteration = row.Iteration;
                    result.Source = $"{report.DataSetName} {SourceLabel(dataSet, row)}";
                    result.Name = $"{result.Name} [iteration {row.Iteration}, {result.Source}]";
                }
                report.Tests.Add(result);

                totalAssertions += result.Assertions.Count;
                var passed = 0;
                var anyFailed = false;
                foreach (var a in result.Assertions)
                {
                    if (a.Passed) passed++;
                    else anyFailed = true;
                }
                passedAssertions += passed;
                if (anyFailed || !string.IsNullOrEmpty(result.Error))
                {
                    failedTests++;
                    iterationFailed = true;
                }

                await PrintTestResultAsync(stdout, result, redactor).ConfigureAwait(false);
            }
            report.Iterations++;

            if (iterationFailed && cli.FailFast && row.Iteration < rows.Count)
            {
                await stdout.WriteLineAsync(Red($"  stopped after iteration {row.Iteration} of {rows.Count} (--fail-fast)", UseColor(stdout))).ConfigureAwait(false);
                break;
            }
        }

        sw.Stop();
        report.DurationMs = sw.ElapsedMilliseconds;
        report.PassedAssertions = passedAssertions;
        report.TotalAssertions = totalAssertions;
        report.FailedTests = failedTests;
        cli.OnReport?.Invoke(McpTestReports.From(report, redactor));

        await stdout.WriteLineAsync().ConfigureAwait(false);
        var summaryText = $"  {report.Tests.Count - failedTests}/{report.Tests.Count} tests passed   "
            + $"{passedAssertions}/{totalAssertions} assertions   "
            + (dataSet is null ? "" : $"{report.Iterations}/{rows.Count} iterations   ")
            + $"in {sw.ElapsedMilliseconds} ms";
        var useColor = UseColor(stdout);
        await stdout.WriteLineAsync(failedTests > 0 ? Red(summaryText, useColor) : Green(summaryText, useColor)).ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);

        if (!string.IsNullOrEmpty(cli.ReportPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.ReportPath, HtmlReport.Render(report, redactor));
                await stdout.WriteLineAsync($"  HTML report written to {cli.ReportPath}").ConfigureAwait(false);
                await stdout.WriteLineAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await WriteErrorAsync(stderr, $"Failed to write report: {ex.Message}").ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrEmpty(cli.JUnitPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.JUnitPath, JUnitReport.Render(report, redactor));
                await stdout.WriteLineAsync($"  JUnit XML written to {cli.JUnitPath}").ConfigureAwait(false);
                await stdout.WriteLineAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await WriteErrorAsync(stderr, $"Failed to write JUnit report: {ex.Message}").ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrEmpty(cli.SarifPath))
        {
            try
            {
                await File.WriteAllTextAsync(cli.SarifPath, TestSarifReport.Render(report, redactor));
                await stdout.WriteLineAsync($"  SARIF written to {cli.SarifPath}").ConfigureAwait(false);
                await stdout.WriteLineAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                await WriteErrorAsync(stderr, $"Failed to write SARIF report: {ex.Message}").ConfigureAwait(false);
            }
        }

        if (cli.Annotations)
        {
            await GitHubAnnotations.WriteAsync(stdout, report, redactor).ConfigureAwait(false);
        }

        // #181 — --fail-on gates the exit code. 'never' runs + reports
        // but always exits 0 (a non-blocking pre-merge signal); 'any'
        // (default) fails the build on any failed test.
        if (string.Equals(cli.FailOn, "never", StringComparison.OrdinalIgnoreCase)) return 0;
        return failedTests > 0 ? 1 : 0;
    }

    // "line 4" for a CSV row, "item 4" for a JSON one: where to look in the file.
    /// <summary>Where a row came from: <c>line N</c> of a CSV, <c>item N</c> of a JSON array.</summary>
    /// <summary>#811: how a test is addressed for a re-run: its name, or <c>service/method</c> when it has none.</summary>
    internal static string TestNameOf(TestEntry test) => test.Name ?? $"{test.Service}/{test.Method}";

    internal static string SourceLabel(ParseDataSetResponse dataSet, DataRow row) =>
        (dataSet.Format == "json" ? "item " : "line ") + row.SourceLine.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Read and parse the <c>--data</c> file (#675), for a collection run and
    /// a flow run alike (#946). No path: no data set and no error. A file
    /// that cannot be read or parsed comes back as the error to print, naming
    /// the line or item.
    /// </summary>
    internal static async Task<(ParseDataSetResponse? DataSet, string? Error)> ReadDataSetAsync(string? path)
    {
        if (string.IsNullOrEmpty(path)) return (null, null);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, $"Failed to read --data '{path}': {ex.Message}");
        }
        try
        {
            return (DataSetRpc.ParseDataSet(new ParseDataSetRequest { FileName = Path.GetFileName(path), Content = text }), null);
        }
        catch (Grpc.Core.RpcException ex)
        {
            return (null, ex.Status.Detail);
        }
    }

    private static async Task<TestResult> RunTestAsync(
        TestEntry test, TestCollection collection, BowireProtocolRegistry registry, RunDiscovery discovery,
        BowireScriptSession scripts, IReadOnlyDictionary<string, string> iterationVars)
    {
        var result = new TestResult
        {
            Name = test.Name ?? (test.Service + "/" + test.Method),
            Service = test.Service ?? "",
            Method = test.Method ?? ""
        };

        if (string.IsNullOrEmpty(test.Service) || string.IsNullOrEmpty(test.Method))
        {
            result.Error = "Test missing service or method";
            return result;
        }

        var serverUrl = test.ServerUrl ?? collection.ServerUrl ?? "";
        var protocolId = test.Protocol ?? collection.Protocol;
        var environment = MergeEnvironments(collection.Environment, test.Environment);
        // #675 — the iteration's row shadows the environment.
        foreach (var (key, value) in iterationVars) environment[key] = value;

        // Substitute ${var} placeholders in messages and metadata
        var messages = (test.Messages ?? ["{}"]).Select(m => SubstituteVars(m, environment)).ToList();
        var metadata = test.Metadata?.ToDictionary(
            kv => kv.Key,
            kv => SubstituteVars(kv.Value, environment));

        // Pick the protocol — the one named, or the registry's default.
        // #751 — "first available" used to mean registry.Protocols[0], and
        // that is whichever assembly loaded first, not a default. The
        // sibling flow runner had the same line and it made the same run
        // pass on one machine and fail on another.
        IBowireProtocol? protocol = string.IsNullOrEmpty(protocolId)
            ? registry.DefaultProtocol()
            : registry.GetById(protocolId);

        if (protocol is null)
        {
            result.Error = $"Protocol '{protocolId ?? "<any>"}' not registered";
            return result;
        }

        // #1053 — discover only where the plugin's invoke needs it, once per
        // server URL for the run. A failure is reported on the test and the
        // run goes on to the next one.
        if (await discovery.EnsureAsync(protocol, serverUrl, CancellationToken.None).ConfigureAwait(false) is { } discoveryError)
        {
            result.Error = $"Discovery failed: {discoveryError}";
            return result;
        }

        // #672 — the pre-request script sees the request as it would go out
        // and may change it, exactly as in the workbench.
        var scriptRequest = new Kuestenlogik.Bowire.Scripting.BowireScriptRequest
        {
            Url = serverUrl,
            Method = test.Method,
            Body = messages.Count > 0 ? messages[0] : "{}",
            Headers = metadata is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(metadata, StringComparer.Ordinal),
        };
        var sharedEnvironment = collection.Environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(test.PreScript))
        {
            var failure = await scripts.RunPreAsync(test.PreScript, protocol.Id, test.Service, test.Method, scriptRequest, environment, result.ScriptLog).ConfigureAwait(false);
            WriteBack(environment, sharedEnvironment, test.Environment);
            if (failure is not null)
            {
                result.Error = failure;
                return result;
            }
            serverUrl = AppendQuery(scriptRequest.Url, scriptRequest.Query);
            if (messages.Count > 0) messages[0] = scriptRequest.Body;
            else messages.Add(scriptRequest.Body);
            metadata = new Dictionary<string, string>(scriptRequest.Headers, StringComparer.Ordinal);
        }

        // Invoke
        var sw = Stopwatch.StartNew();
        InvokeResult? invocation;
        // Plugin InvokeAsync: 3rd-party transport surface as above.
        try
        {
            invocation = await protocol.InvokeAsync(serverUrl, test.Service, test.Method, messages, false, metadata);
        }
        catch (Exception ex) when (PluginBoundary.NonFatal(ex))
        {
            sw.Stop();
            result.DurationMs = sw.ElapsedMilliseconds;
            result.Error = $"Invocation failed: {ex.Message}";
            return result;
        }
        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        result.Status = invocation.Status;
        result.Response = invocation.Response;

        // Parse the response body once for assertions
        JsonNode? parsed = null;
        if (!string.IsNullOrEmpty(invocation.Response))
        {
            try { parsed = JsonNode.Parse(invocation.Response); }
            catch { /* ignore — assertions on a non-JSON body fall through to string compare */ }
        }

        // #672 — the post-response script reads the response; a failure in
        // it fails the test like a failed assertion.
        if (!string.IsNullOrWhiteSpace(test.PostScript))
        {
            var response = new Kuestenlogik.Bowire.Scripting.BowireScriptResponse
            {
                Body = invocation.Response,
                Status = invocation.Status,
                DurationMs = result.DurationMs,
                Headers = invocation.Metadata ?? new Dictionary<string, string>(),
            };
            var failure = await scripts.RunPostAsync(test.PostScript, protocol.Id, test.Service, test.Method, scriptRequest, response, environment, result.ScriptLog).ConfigureAwait(false);
            WriteBack(environment, sharedEnvironment, test.Environment);
            result.Assertions.Add(new AssertionResult
            {
                Path = "post-response script",
                Op = "passes",
                Expected = "",
                Passed = failure is null,
                Error = failure,
            });
        }

        if (test.Assert is not null)
        {
            foreach (var a in test.Assert)
            {
                var rendered = new AssertionResult
                {
                    Path = a.Path ?? "",
                    Op = a.Op ?? "eq",
                    Expected = SubstituteVars(a.Expected ?? "", environment)
                };
                EvaluateAssertion(a, invocation.Status, parsed, invocation.Response, environment, rendered);
                result.Assertions.Add(rendered);
            }
        }

        return result;
    }

    private static void EvaluateAssertion(
        Assertion test, string statusName, JsonNode? parsedBody, string? rawBody,
        Dictionary<string, string> environment, AssertionResult rendered)
    {
        var path = test.Path ?? string.Empty;
        var op = test.Op ?? "eq";
        var expected = SubstituteVars(test.Expected ?? string.Empty, environment);

        // Resolve actual. `found` is whether the path selected anything at
        // all (#676): a JSON null is found, only a missing path is not, so
        // exists / notexists tell the two apart — the same rule as the
        // Tests tab, through the same resolver.
        object? actual;
        var found = true;
        if (path == "status")
        {
            actual = statusName;
            found = statusName is not null;
        }
        else if (string.IsNullOrEmpty(path) || path == "response")
        {
            actual = parsedBody is not null ? (object?)parsedBody : rawBody;
            found = actual is not null;
        }
        else
        {
            var stripped = path.StartsWith("response.", StringComparison.Ordinal) ? path.Substring("response.".Length) : path;
            try
            {
                found = BowireJsonPath.TryResolve(parsedBody, stripped, out var node);
                actual = node;
            }
            catch (JsonPathException ex)
            {
                rendered.ActualText = FormatActual(null);
                rendered.Passed = false;
                rendered.Error = ex.Message;
                return;
            }
        }

        rendered.ActualText = FormatActual(actual);

        try
        {
            rendered.Passed = op switch
            {
                "eq"        => DeepEqualsLoose(actual, expected),
                "ne"        => !DeepEqualsLoose(actual, expected),
                "gt"        => TryNumber(actual, out var an1) && TryNumber(expected, out var en1) && an1 > en1,
                "gte"       => TryNumber(actual, out var an2) && TryNumber(expected, out var en2) && an2 >= en2,
                "lt"        => TryNumber(actual, out var an3) && TryNumber(expected, out var en3) && an3 < en3,
                "lte"       => TryNumber(actual, out var an4) && TryNumber(expected, out var en4) && an4 <= en4,
                "contains"  => Contains(actual, expected),
                "matches"   => actual is not null && System.Text.RegularExpressions.Regex.IsMatch(FormatActual(actual), expected),
                "exists"    => found,
                "notexists" => !found,
                "type"      => string.Equals(TypeOf(actual), expected, StringComparison.OrdinalIgnoreCase),
                _           => false
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException or InvalidCastException or InvalidOperationException)
        {
            // Assertion-evaluation surface: regex compile (ArgumentException
            // / RegexMatchTimeoutException), number conversion (FormatException),
            // type coercion (InvalidCastException / InvalidOperationException
            // from JsonNode access).
            rendered.Passed = false;
            rendered.Error = ex.Message;
        }
    }

    // The short form or JSONPath (#676); null on no match or a malformed path.
    private static JsonNode? WalkJsonPath(JsonNode? root, string path)
    {
        if (root is null || string.IsNullOrEmpty(path)) return root;
        try
        {
            return BowireJsonPath.TryResolve(root, path, out var value) ? value : null;
        }
        catch (JsonPathException)
        {
            return null;
        }
    }

    private static bool DeepEqualsLoose(object? actual, object? expected)
    {
        if (actual is null && expected is null) return true;
        if (actual is null || expected is null) return string.IsNullOrEmpty(actual?.ToString()) && string.IsNullOrEmpty(expected?.ToString());

        var actualText = FormatActual(actual);
        var expectedText = expected.ToString() ?? string.Empty;

        // Numeric coercion — precision-tolerant compare. Both sides
        // come from arbitrary user-supplied JSON / spec strings, so a
        // value like 0.1 + 0.2 vs 0.3 must still match the operator's
        // "loose equals" intent. Uses a hybrid absolute+relative
        // epsilon so integer-valued doubles and tiny fractional ones
        // both fall in tolerance (closes cs/equality-on-floats).
        if (TryNumber(actual, out var a) && TryNumber(expected, out var e))
        {
            var diff = Math.Abs(a - e);
            var scale = Math.Max(Math.Abs(a), Math.Abs(e));
            return diff <= Math.Max(1e-9, scale * 1e-9);
        }

        // Boolean coercion
        if (string.Equals(expectedText, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(expectedText, "false", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(actualText, expectedText, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(actualText, expectedText, StringComparison.Ordinal);
    }

    private static bool TryNumber(object? value, out double n)
    {
        n = 0;
        if (value is null) return false;
        if (value is JsonValue jv && jv.TryGetValue(out double d)) { n = d; return true; }
        var s = FormatActual(value);
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
    }

    private static bool Contains(object? actual, object? expected)
    {
        var needle = expected?.ToString() ?? string.Empty;
        if (actual is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (DeepEqualsLoose(item, needle)) return true;
            }
            return false;
        }
        var haystack = FormatActual(actual);
        return haystack.Contains(needle, StringComparison.Ordinal);
    }

    private static string FormatActual(object? v)
    {
        if (v is null) return "";
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return s;
            return jv.ToJsonString();
        }
        if (v is JsonNode node) return node.ToJsonString();
        return v.ToString() ?? "";
    }

    private static string TypeOf(object? v)
    {
        if (v is null) return "null";
        if (v is JsonArray) return "array";
        if (v is JsonObject) return "object";
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out _)) return "boolean";
            if (jv.TryGetValue<double>(out _)) return "number";
            if (jv.TryGetValue<string>(out _)) return "string";
        }
        // CLR type name is ASCII-only — emit it lowercased so it matches the
        // JS typeof contract used by the in-browser Tests tab. Char-wise
        // to sidestep CA1308's (justified) suspicion of string-level
        // lowercasing for comparisons.
        return string.Create(v.GetType().Name.Length, v.GetType().Name,
            static (span, name) =>
            {
                for (var i = 0; i < name.Length; i++) span[i] = char.ToLowerInvariant(name[i]);
            });
    }

    // ${name} and {{name}}: the workbench's two spellings (#675: {{iteration}}).
    // $${name} and {{{{name}}}} escape to the literal text.
    private static string SubstituteVars(string input, Dictionary<string, string> env)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var output = input;
        if (output.Contains("{{", StringComparison.Ordinal))
        {
            output = System.Text.RegularExpressions.Regex.Replace(output, @"\{\{\{\{([^{}]+)\}\}\}\}|\{\{([^{}]+)\}\}", match =>
                match.Groups[1].Success ? "{{" + match.Groups[1].Value + "}}" : ResolveVar(match.Groups[2].Value.Trim(), env) ?? match.Value);
        }
        if (output.IndexOf("${", StringComparison.Ordinal) < 0) return output;
        return System.Text.RegularExpressions.Regex.Replace(output, @"\$(\$?)\{([^}]+)\}", match =>
        {
            if (match.Groups[1].Length > 0) return "${" + match.Groups[2].Value + "}"; // $${} escape
            return ResolveVar(match.Groups[2].Value.Trim(), env) ?? match.Value;
        });
    }

    private static string? ResolveVar(string key, Dictionary<string, string> env)
    {
        // System variables — same set as the JS layer
        if (key == "now") return DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        if (key == "nowMs") return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (key == "timestamp") return DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        if (key == "uuid") return Guid.NewGuid().ToString();
        if (key == "random") return System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue).ToString(CultureInfo.InvariantCulture);
        var nowMatch = System.Text.RegularExpressions.Regex.Match(key, @"^now([+-])(\d+)$");
        if (nowMatch.Success)
        {
            var baseSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var offset = long.Parse(nowMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            return (nowMatch.Groups[1].Value == "+" ? baseSec + offset : baseSec - offset).ToString(CultureInfo.InvariantCulture);
        }

        return env.TryGetValue(key, out var v) ? v : null;
    }

    /// <summary>#682 - every text of a collection a variable may stand in.</summary>
    private static IEnumerable<string?> CollectionTexts(TestCollection collection)
    {
        yield return collection.ServerUrl;
        foreach (var value in collection.Environment?.Values ?? Enumerable.Empty<string>()) yield return value;
        foreach (var test in collection.Tests)
        {
            yield return test.ServerUrl;
            foreach (var message in test.Messages ?? []) yield return message;
            foreach (var value in test.Metadata?.Values ?? Enumerable.Empty<string>()) yield return value;
            foreach (var value in test.Environment?.Values ?? Enumerable.Empty<string>()) yield return value;
            foreach (var assertion in test.Assert ?? []) yield return assertion.Expected;
        }
    }

    private static Dictionary<string, string> MergeEnvironments(
        Dictionary<string, string>? collection, Dictionary<string, string>? test)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (collection is not null)
        {
            foreach (var (k, v) in collection) merged[k] = v;
        }
        if (test is not null)
        {
            foreach (var (k, v) in test) merged[k] = v;
        }
        return merged;
    }

    // ---- Console output ----

    // ctx.env.set in a script: the test's own environment is the one it
    // ran with; the collection's carries the value on to the tests after it,
    // unless the test overrides that key itself.
    private static void WriteBack(Dictionary<string, string> environment, Dictionary<string, string> shared, Dictionary<string, string>? own)
    {
        foreach (var (key, value) in environment)
        {
            if (own is not null && own.ContainsKey(key)) continue;
            shared[key] = value;
        }
    }

    private static string AppendQuery(string url, IDictionary<string, string> query)
    {
        if (query.Count == 0) return url;
        var pairs = query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value));
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join("&", pairs);
    }

    private static async Task PrintTestResultAsync(TextWriter stdout, TestResult result, SecretRedactor redactor)
    {
        var useColor = UseColor(stdout);
        var status = result.Error is null && result.Assertions.All(a => a.Passed) ? Green("PASS", useColor) : Red("FAIL", useColor);
        await stdout.WriteLineAsync($"  {status}  {Bold(redactor.Redact(result.Name), useColor)}   {Dim(result.Status + " · " + result.DurationMs + "ms", useColor)}").ConfigureAwait(false);

        foreach (var line in result.ScriptLog)
            await stdout.WriteLineAsync($"        {Dim("log: " + redactor.Redact(line), useColor)}").ConfigureAwait(false);

        if (result.Error is not null)
        {
            await stdout.WriteLineAsync($"        {Red("error: " + redactor.Redact(result.Error), useColor)}").ConfigureAwait(false);
            return;
        }

        foreach (var a in result.Assertions)
        {
            var icon = a.Passed ? Green("✓", useColor) : Red("✗", useColor);
            await stdout.WriteAsync($"        {icon} {Dim(a.Path + " " + a.Op + " " + Quote(redactor.Redact(a.Expected)), useColor)}").ConfigureAwait(false);
            if (!a.Passed)
            {
                if (a.Error is not null)
                    await stdout.WriteAsync($"   {Red(redactor.Redact(a.Error), useColor)}").ConfigureAwait(false);
                else
                    await stdout.WriteAsync($"   {Red("actual: " + Quote(redactor.Redact(a.ActualText)), useColor)}").ConfigureAwait(false);
            }
            await stdout.WriteLineAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// #361 — collect the resolved values of the <paramref name="names"/>
    /// found in <paramref name="env"/> into <paramref name="into"/>. Both a
    /// collection-level and each test-level environment are scanned so a
    /// secret defined at either scope registers for redaction.
    /// </summary>
    private static void CollectSecretValues(
        Dictionary<string, string>? env, IReadOnlyList<string> names, List<string> into)
    {
        if (env is null) return;
        foreach (var name in names)
        {
            if (env.TryGetValue(name, out var v)) into.Add(v);
        }
    }

    private static string Quote(string s)
    {
        if (s.Length > 60) s = string.Concat(s.AsSpan(0, 60), "…");
        return s;
    }

    private static Task WriteHeaderAsync(TextWriter stdout, string text)
    {
        var useColor = UseColor(stdout);
        return stdout.WriteLineAsync("  " + Bold(Cyan(text, useColor), useColor));
    }

    private static Task WriteErrorAsync(TextWriter stderr, string text)
    {
        return stderr.WriteLineAsync(Red("error: " + text, UseColor(stderr)));
    }

    private static string Cyan(string text, bool useColor)  => useColor ? $"\x1b[36m{text}\x1b[0m" : text;
    private static string Bold(string text, bool useColor)  => useColor ? $"\x1b[1m{text}\x1b[0m"  : text;
    private static string Dim(string text, bool useColor)   => useColor ? $"\x1b[2m{text}\x1b[0m"  : text;
    private static string Green(string text, bool useColor) => useColor ? $"\x1b[32m{text}\x1b[0m" : text;
    private static string Red(string text, bool useColor)   => useColor ? $"\x1b[31m{text}\x1b[0m" : text;
}

// ---- Test collection JSON shape ----

internal sealed class TestCollection
{
    public string? Name { get; set; }
    public string? ServerUrl { get; set; }
    public string? Protocol { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public List<TestEntry> Tests { get; set; } = [];

    // #1111 — ctx.vars.collection as the workbench stores it with the
    // collection; a run starts from it and does not write it back.
    public System.Text.Json.Nodes.JsonObject? Vars { get; init; }
}

internal sealed class TestEntry
{
    public string? Name { get; set; }
    public string? Service { get; set; }
    public string? Method { get; set; }
    public string? ServerUrl { get; set; }
    public string? Protocol { get; set; }
    public List<string>? Messages { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public List<Assertion>? Assert { get; set; }

    /// <summary>#672: the script that runs before the call, written against the workbench's ctx.</summary>
    public string? PreScript { get; set; }

    /// <summary>#672: the script that runs against the response.</summary>
    public string? PostScript { get; set; }
}

internal sealed class Assertion
{
    public string? Path { get; set; }
    public string? Op { get; set; }
    public string? Expected { get; set; }
}

// ---- Run report (used by HtmlReport too) ----

internal sealed class RunReport
{
    public string CollectionName { get; set; } = "";
    public string CollectionPath { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public long DurationMs { get; set; }
    public int TotalAssertions { get; set; }
    public int PassedAssertions { get; set; }
    public int FailedTests { get; set; }
    public List<TestResult> Tests { get; } = [];

    /// <summary>#675: the data set's file name when the run was data-driven, else null.</summary>
    public string? DataSetName { get; set; }

    /// <summary>#675: iterations run (1 without a data set; fewer than the rows after --fail-fast).</summary>
    public int Iterations { get; set; }
}

internal sealed class TestResult
{
    public string Name { get; set; } = "";

    /// <summary>#811: the test's own name (<see cref="TestRunner.TestNameOf"/>), without the iteration a data-driven run appends to <see cref="Name"/>.</summary>
    public string TestName { get; set; } = "";
    public string Service { get; set; } = "";
    public string Method { get; set; } = "";
    public long DurationMs { get; set; }
    public string? Status { get; set; }
    public string? Response { get; set; }
    public string? Error { get; set; }
    public List<AssertionResult> Assertions { get; } = [];

    /// <summary>#672: what the test's scripts wrote with ctx.log.</summary>
    public List<string> ScriptLog { get; } = [];

    /// <summary>#675: the iteration this result belongs to; 0 without a data set.</summary>
    public int Iteration { get; set; }

    /// <summary>#675: the row it ran with, e.g. "rows.csv line 4"; null without a data set.</summary>
    public string? Source { get; set; }
}

internal sealed class AssertionResult
{
    public string Path { get; set; } = "";
    public string Op { get; set; } = "";
    public string Expected { get; set; } = "";
    public string ActualText { get; set; } = "";
    public bool Passed { get; set; }
    public string? Error { get; set; }
}
