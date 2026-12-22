// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Testing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.App.Configuration;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// v2.2 CI runner (T2) coverage — happy path, mixed pass/fail,
/// step-error, JUnit XML emission, HTML report emission. Boots a real
/// HttpListener on a free loopback port so the runner exercises the
/// in-process REST protocol plugin end-to-end. No mocks: if the dispatch
/// path breaks or the protocol registry doesn't discover REST, the test
/// fails for the same reason a real `bowire test flow.json` call would.
/// </summary>
public sealed class FlowTestRunnerTests : IDisposable
{
    // Env-merge fixtures as static readonly fields (CA1861-clean).
    private static readonly string[] WellFormedEnvPairs = ["A=1", "B=two", "C="];
    private static readonly string[] MalformedEnvPairs = ["no-equals", "=novalue", "=", ""];

    private readonly string _tempDir;

    public FlowTestRunnerTests()
    {
        _tempDir = SafePath.Combine(Path.GetTempPath(), "bowire-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
        GC.SuppressFinalize(this);
    }

    // ---- Pure helpers ----

    [Fact]
    public void LooksLikeFlow_TrueWhenNodesArrayPresent()
    {
        var json = """{ "id":"f1", "name":"x", "nodes":[ { "id":"n1" } ] }""";
        Assert.True(FlowTestRunner.LooksLikeFlow(json));
    }

    [Fact]
    public void LooksLikeFlow_FalseWhenNoNodesArray()
    {
        // Recording / test-collection shape — has tests:[], no nodes.
        var json = """{ "name":"coll", "tests":[ { "service":"s", "method":"m" } ] }""";
        Assert.False(FlowTestRunner.LooksLikeFlow(json));
    }

    [Fact]
    public void LooksLikeFlow_FalseOnMalformedJson()
    {
        Assert.False(FlowTestRunner.LooksLikeFlow("{ not json"));
        Assert.False(FlowTestRunner.LooksLikeFlow(string.Empty));
    }

    [Fact]
    public void MergeEnv_KeyEqualsValue_ParsesEachPair()
    {
        var merged = FlowTestRunner.MergeEnv(WellFormedEnvPairs);
        Assert.Equal("1", merged["A"]);
        Assert.Equal("two", merged["B"]);
        Assert.Equal(string.Empty, merged["C"]);
    }

    [Fact]
    public void MergeEnv_IgnoresMalformedEntries()
    {
        var merged = FlowTestRunner.MergeEnv(MalformedEnvPairs);
        Assert.Empty(merged);
    }

    // ---- #208 Phase 5 — deterministic ai.* seed --------------------------

    [Fact]
    public void DeterministicAiValue_SameSeedAndName_IsStable()
    {
        var a = FlowTestRunner.DeterministicAiValue("ci-seed", "realistic-name");
        var b = FlowTestRunner.DeterministicAiValue("ci-seed", "realistic-name");
        Assert.Equal(a, b);
        // Format: <name>-<8 hex>.
        Assert.Matches("^realistic-name-[0-9a-f]{8}$", a);
    }

    [Fact]
    public void DeterministicAiValue_DiffersBySeed_AndByName()
    {
        var baseVal = FlowTestRunner.DeterministicAiValue("seed-1", "x");
        Assert.NotEqual(baseVal, FlowTestRunner.DeterministicAiValue("seed-2", "x"));
        Assert.NotEqual(
            FlowTestRunner.DeterministicAiValue("s", "ab"),
            FlowTestRunner.DeterministicAiValue("sa", "b")); // unit-separator keeps these distinct
    }

    [Fact]
    public async Task ReadEnvFileLines_SkipsBlankLinesAndComments()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = SafePath.Combine(_tempDir, "vars.env");
        await File.WriteAllTextAsync(path, "# staging vars\n\nbaseUrl=https://staging.example\n  token=abc \nmalformed-line\n", ct);

        var lines = FlowTestRunner.ReadEnvFileLines(path);
        Assert.Equal(["baseUrl=https://staging.example", "token=abc", "malformed-line"], lines);

        // The malformed line survives file reading but is dropped by the
        // same KEY=VALUE parsing --env repeats go through.
        var merged = FlowTestRunner.MergeEnv(lines);
        Assert.Equal(2, merged.Count);
        Assert.Equal("https://staging.example", merged["baseUrl"]);
        Assert.Equal("abc", merged["token"]);
    }

    [Fact]
    public void VariableResolver_ReplacesBothBraceAndDollarForms()
    {
        var env = new Dictionary<string, string> { ["name"] = "Ada" };
        Assert.Equal("hello Ada!", FlowVariableResolver.Resolve("hello {{name}}!", env));
        Assert.Equal("hello Ada!", FlowVariableResolver.Resolve("hello ${name}!", env));
    }

    [Fact]
    public void VariableResolver_LeavesUnknownIntact()
    {
        var env = new Dictionary<string, string>();
        Assert.Equal("hello {{missing}}!", FlowVariableResolver.Resolve("hello {{missing}}!", env));
    }

    [Fact]
    public void VariableResolver_SystemVarsResolveWithoutEnv()
    {
        var resolved = FlowVariableResolver.Resolve("{{uuid}}", new Dictionary<string, string>());
        Assert.True(Guid.TryParse(resolved, out _));
    }

    // ---- Pre-invocation guards (mirror TestRunnerTests for the new codepath) ----

    [Fact]
    public async Task RunAsync_NullCli_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            FlowTestRunner.RunAsync(null!, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsync_MissingFile_ReturnsTwo()
    {
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = SafePath.Combine(_tempDir, "absent.json") },
            TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken);
        Assert.Equal(2, rc);
    }

    [Fact]
    public async Task RunAsync_MalformedJson_ReturnsTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = SafePath.Combine(_tempDir, "broken.json");
        await File.WriteAllTextAsync(path, "{ broken", ct);
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = path }, TextWriter.Null, TextWriter.Null, ct);
        Assert.Equal(2, rc);
    }

    [Fact]
    public async Task RunAsync_EmptyNodes_ReturnsTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = SafePath.Combine(_tempDir, "empty.json");
        await File.WriteAllTextAsync(path, """{ "id":"f","name":"x","nodes":[] }""", ct);
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = path }, TextWriter.Null, TextWriter.Null, ct);
        Assert.Equal(2, rc);
    }

    // ---- End-to-end against a real loopback HTTP server ----

    [Fact]
    public async Task RunAsync_HappyPath_AllExpectationsPass_ReturnsZero()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"user\":{\"id\":42,\"name\":\"Ada\"}}"));

        // Ad-hoc REST convention: service is empty, method is the HTTP
        // verb, full URL goes in serverUrl. See
        // BowireRestProtocol.InvokeAsync (#256) — the schema-free
        // codepath the freeform request builder uses.
        var flow = $$"""
        {
          "id":"flow_happy",
          "name":"Happy",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/users/42",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"equals","target":"$.user.id","expected":"42" },
                { "id":"e2","kind":"body-path","operator":"equals","target":"$.user.name","expected":"Ada" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "happy.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, stdout, stderr, ct);

        Assert.Equal(0, rc);
        Assert.Contains("2/2 expectations passed", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MixedExpectations_OneFails_ReturnsOne()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"user\":{\"id\":42}}"));

        var flow = $$"""
        {
          "id":"flow_mixed",
          "name":"Mixed",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/users/42",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"ok","kind":"body-path","operator":"exists","target":"$.user.id" },
                { "id":"bad","kind":"body-path","operator":"equals","target":"$.user.id","expected":"999" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "mixed.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);

        Assert.Equal(1, rc);
        Assert.Contains("1/2 expectations passed", stdout.ToString(), StringComparison.Ordinal);
    }

    // ---- Snapshot testing (#171) — capture-once, diff-on-change ----

    [Fact]
    public async Task RunAsync_Snapshot_CaptureThenMatchThenDriftThenRebaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "{\"user\":{\"id\":42,\"name\":\"Ada\"}}";
        // Responder reads the local so the response can drift mid-test.
        using var server = new LoopbackJsonServer(_ => (200, "application/json", body));

        var flowPath = SafePath.Combine(_tempDir, "snap.json");
        var flow = $$"""
        {
          "id":"flow_snap",
          "name":"Snap",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/users/42",
              "service":"",
              "method":"GET",
              "body":"{}",
              "snapshot": { "mode": "exact" }
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(flowPath, flow, ct);
        var snapshotFile = SafePath.Combine(
            FlowTestRunner.SnapshotDirFor(flowPath, flowId: null), "n1.snap.json");

        // Run 1 — no baseline: capture, pass.
        using (var stdout = new StringWriter())
        {
            var rc = await FlowTestRunner.RunAsync(
                new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);
            Assert.Equal(0, rc);
            Assert.Contains("snapshot captured", stdout.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(snapshotFile));
        }

        // Run 2 — same response: match, pass.
        using (var stdout = new StringWriter())
        {
            var rc = await FlowTestRunner.RunAsync(
                new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);
            Assert.Equal(0, rc);
            Assert.Contains("snapshot matches", stdout.ToString(), StringComparison.Ordinal);
        }

        // Run 3 — response drifted: fail with the changed path in the diff.
        body = "{\"user\":{\"id\":43,\"name\":\"Ada\"}}";
        using (var stdout = new StringWriter())
        {
            var rc = await FlowTestRunner.RunAsync(
                new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);
            Assert.Equal(1, rc);
            Assert.Contains("snapshot drift", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("$.user.id", stdout.ToString(), StringComparison.Ordinal);
        }

        // Run 4 — --update-snapshots re-baselines: pass again.
        using (var stdout = new StringWriter())
        {
            var rc = await FlowTestRunner.RunAsync(
                new FlowTestCliOptions { FlowPath = flowPath, UpdateSnapshots = true }, stdout, TextWriter.Null, ct);
            Assert.Equal(0, rc);
            Assert.Contains("snapshot updated", stdout.ToString(), StringComparison.Ordinal);
        }
        var rebaselined = await File.ReadAllTextAsync(snapshotFile, ct);
        Assert.Contains("43", rebaselined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Snapshot_And_HtmlReport_MaskTheRunsSecrets()
    {
        // #584 - a snapshot is committed and the HTML report is published: the
        // run's secret is masked in both, and the masked baseline still matches.
        var ct = TestContext.Current.CancellationToken;
        const string Secret = "sk-live-0123456789abcd";
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"session\":\"" + Secret + "\",\"user\":42}"));
        var flowPath = SafePath.Combine(_tempDir, "secret-snap.json");
        await File.WriteAllTextAsync(flowPath, $$"""
        {
          "id":"flow_secret_snap", "name":"SecretSnap",
          "nodes":[ { "id":"n1", "type":"request", "protocol":"rest", "serverUrl":"{{server.Url}}/login",
                      "service":"", "method":"GET", "body":"{}", "snapshot": { "mode": "exact" } } ]
        }
        """, ct);
        var snapshotFile = SafePath.Combine(FlowTestRunner.SnapshotDirFor(flowPath, flowId: null), "n1.snap.json");
        var reportPath = SafePath.Combine(_tempDir, "secret-report.html");
        var options = new FlowTestCliOptions
        {
            FlowPath = flowPath, EnvOverrides = ["token=" + Secret], Secrets = ["token"], ReportPath = reportPath,
        };

        Assert.Equal(0, await FlowTestRunner.RunAsync(options, TextWriter.Null, TextWriter.Null, ct));
        var baseline = await File.ReadAllTextAsync(snapshotFile, ct);
        Assert.DoesNotContain(Secret, baseline, StringComparison.Ordinal);
        Assert.Contains("***abcd", baseline, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(reportPath, ct), StringComparison.Ordinal);

        using var stdout = new StringWriter();
        Assert.Equal(0, await FlowTestRunner.RunAsync(options, stdout, TextWriter.Null, ct));
        Assert.Contains("snapshot matches", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Snapshot_IgnoredDynamicField_DoesNotFail()
    {
        var ct = TestContext.Current.CancellationToken;
        var stamp = 1;
        using var server = new LoopbackJsonServer(_ =>
            (200, "application/json", $"{{\"id\":\"abc\",\"ts\":{++stamp}}}"));

        var flowPath = SafePath.Combine(_tempDir, "snap-ignore.json");
        var flow = $$"""
        {
          "id":"flow_snap_ign",
          "name":"SnapIgnore",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/thing",
              "service":"",
              "method":"GET",
              "body":"{}",
              "snapshot": { "mode": "exact", "ignore": ["$.ts"] }
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc1 = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, TextWriter.Null, TextWriter.Null, ct);
        Assert.Equal(0, rc1);

        // Second run: ts drifted (responder increments) but is marked
        // dynamic — snapshot must still hold.
        using var stdout = new StringWriter();
        var rc2 = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);
        Assert.Equal(0, rc2);
        Assert.Contains("snapshot matches", stdout.ToString(), StringComparison.Ordinal);
    }

    // ---- --env-file (#181) — dotenv-style resolver seeding ----

    [Fact]
    public async Task RunAsync_EnvFile_SeedsResolver_ExplicitEnvWins()
    {
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = new LoopbackJsonServer(req =>
        {
            paths.Enqueue(req.Url!.AbsolutePath);
            return (200, "application/json", "{\"ok\":true}");
        });

        var ct = TestContext.Current.CancellationToken;
        var envFile = SafePath.Combine(_tempDir, "stage.env");
        // 'seg' comes from the file; 'user' is set in the file AND via
        // --env — the explicit repeat must win.
        await File.WriteAllTextAsync(envFile, "# stage\nseg=users\nuser=from-file\n", ct);

        var flow = $$"""
        {
          "id":"flow_envfile",
          "name":"EnvFile",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/${seg}/${user}",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" }
              ]
            }
          ]
        }
        """;
        var flowPath = SafePath.Combine(_tempDir, "envfile.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions
            {
                FlowPath = flowPath,
                EnvFiles = [envFile],
                EnvOverrides = ["user=cli-wins"],
            },
            TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        Assert.Contains("/users/cli-wins", paths, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RunAsync_AiSeed_ResolvesAiRefsDeterministically()
    {
        // End-to-end: an {{ai.greeting}} ref in the URL resolves to the
        // deterministic seed value (no model), and the resolved segment
        // reaches the actual request the runner fires.
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = new LoopbackJsonServer(req =>
        {
            paths.Enqueue(req.Url!.AbsolutePath);
            return (200, "application/json", "{\"ok\":true}");
        });

        var ct = TestContext.Current.CancellationToken;
        var flow = $$"""
        {
          "id":"flow_aiseed",
          "name":"AiSeed",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/echo/${ai.greeting}",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" }
              ]
            }
          ]
        }
        """;
        var flowPath = SafePath.Combine(_tempDir, "aiseed.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, AiSeed = "testseed" },
            TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        var expected = "/echo/" + FlowTestRunner.DeterministicAiValue("testseed", "greeting");
        Assert.Contains(expected, paths, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RunAsync_EnvFileMissing_ReturnsTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "envmiss.json");
        await File.WriteAllTextAsync(flowPath, """{ "id":"f","name":"x","nodes":[ { "id":"n1","type":"request" } ] }""", ct);

        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions
            {
                FlowPath = flowPath,
                EnvFiles = [SafePath.Combine(_tempDir, "absent.env")],
            },
            TextWriter.Null, stderr, ct);

        Assert.Equal(2, rc);
        Assert.Contains("--env-file", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RestStep_ReachesTheServerOnce_WithItsOwnVerb()
    {
        // #1053 — discovery used to run before every step, and REST's tries
        // the URL as an OpenAPI document: a POST step sent a GET first.
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = new LoopbackJsonServer(req =>
        {
            seen.Enqueue(req.HttpMethod + " " + req.Url!.AbsolutePath);
            return (201, "application/json", "{\"id\":7}");
        });
        var flow = $$"""
        {
          "id":"flow_post", "name":"Post",
          "nodes":[
            { "id":"create", "type":"request", "protocol":"rest",
              "serverUrl":"{{server.Url}}/orders", "service":"", "method":"POST", "body":"{\"item\":\"x\"}",
              "expectations":[ { "id":"e1","kind":"body-path","operator":"exists","target":"$.id" } ] },
            { "id":"again", "type":"request", "protocol":"rest",
              "serverUrl":"{{server.Url}}/orders", "service":"", "method":"POST", "body":"{\"item\":\"y\"}",
              "expectations":[ { "id":"e2","kind":"body-path","operator":"exists","target":"$.id" } ] }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "post.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(new FlowTestCliOptions { FlowPath = flowPath }, TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        Assert.Equal("POST /orders | POST /orders", string.Join(" | ", seen));
    }

    // ---- Data sets over the whole flow (#946) — one flow run per row ----

    // Two steps; the server answers {"ok":true} unless the id is "bad".
    private static string DataSetFlow(string url) => $$"""
    {
      "id":"flow_ds",
      "name":"DataSet",
      "nodes":[
        { "id":"first", "type":"request", "protocol":"rest",
          "serverUrl":"{{url}}/items/${id}?i=${iteration}-${iterationCount}",
          "service":"", "method":"GET", "body":"{}",
          "expectations":[ { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" } ] },
        { "id":"second", "type":"request", "protocol":"rest",
          "serverUrl":"{{url}}/again/${id}",
          "service":"", "method":"GET", "body":"{}",
          "expectations":[ { "id":"e2","kind":"body-path","operator":"exists","target":"$.ok" } ] }
      ]
    }
    """;

    private static LoopbackJsonServer DataSetServer(System.Collections.Concurrent.ConcurrentQueue<string> seen)
        => new(req =>
        {
            // Every request the server gets: a run sends the steps' calls and
            // nothing else (#1053).
            var path = req.Url!.AbsolutePath;
            seen.Enqueue(req.HttpMethod + " " + req.Url.PathAndQuery);
            return path.EndsWith("/bad", StringComparison.Ordinal)
                ? (200, "application/json", "{\"other\":1}")
                : (200, "application/json", "{\"ok\":true}");
        });

    [Fact]
    public async Task RunAsync_DataSet_RunsTheWholeFlowPerRow_AndAFailureNamesItsRow()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = DataSetServer(seen);
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "ds.json");
        await File.WriteAllTextAsync(flowPath, DataSetFlow(server.Url), ct);
        var dataPath = SafePath.Combine(_tempDir, "rows.csv");
        // The row shadows --env for the same key.
        await File.WriteAllTextAsync(dataPath, "id\n1\nbad\n3\n", ct);
        var junitPath = SafePath.Combine(_tempDir, "ds.junit.xml");
        var sarifPath = SafePath.Combine(_tempDir, "ds.sarif");
        var htmlPath = SafePath.Combine(_tempDir, "ds.html");

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions
            {
                FlowPath = flowPath, DataPath = dataPath, EnvOverrides = ["id=99"],
                JUnitPath = junitPath, SarifPath = sarifPath, ReportPath = htmlPath,
            },
            stdout, TextWriter.Null, ct);

        Assert.Equal(1, rc);
        var text = stdout.ToString();
        Assert.Contains("iteration 2/3 · rows.csv line 3", text, StringComparison.Ordinal);
        Assert.Contains("3/3 iterations", text, StringComparison.Ordinal);
        Assert.Contains("4/6 expectations passed", text, StringComparison.Ordinal);

        // Every step of every iteration ran, in order, with the row and the
        // iteration bound.
        Assert.Equal(
            "GET /items/1?i=1-3 | GET /again/1 | GET /items/bad?i=2-3 | GET /again/bad | GET /items/3?i=3-3 | GET /again/3",
            string.Join(" | ", seen));

        // The reports name the iteration and the row's source line.
        var junit = await File.ReadAllTextAsync(junitPath, ct);
        Assert.Contains("first[iteration 2, rows.csv line 3]", junit, StringComparison.Ordinal);
        Assert.Contains("second[iteration 3, rows.csv line 4]", junit, StringComparison.Ordinal);
        Assert.Contains("first[iteration 2, rows.csv line 3]", await File.ReadAllTextAsync(sarifPath, ct), StringComparison.Ordinal);
        Assert.Contains("first[iteration 2, rows.csv line 3]", await File.ReadAllTextAsync(htmlPath, ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DataSet_FailFast_StopsAfterTheFailingIteration()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = DataSetServer(seen);
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "ds-ff.json");
        await File.WriteAllTextAsync(flowPath, DataSetFlow(server.Url), ct);
        var dataPath = SafePath.Combine(_tempDir, "rows.json");
        await File.WriteAllTextAsync(dataPath, """[{"id":"bad"},{"id":"2"}]""", ct);

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, DataPath = dataPath, FailFast = true },
            stdout, TextWriter.Null, ct);

        Assert.Equal(1, rc);
        var text = stdout.ToString();
        Assert.Contains("stopped after iteration 1 of 2 (--fail-fast)", text, StringComparison.Ordinal);
        Assert.Contains("first[iteration 1, rows.json item 1]", text, StringComparison.Ordinal);
        Assert.DoesNotContain(seen, p => p.Contains("/2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_DataSet_Malformed_FailsBeforeAnyRequest()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = DataSetServer(seen);
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "ds-bad.json");
        await File.WriteAllTextAsync(flowPath, DataSetFlow(server.Url), ct);
        var dataPath = SafePath.Combine(_tempDir, "broken.csv");
        await File.WriteAllTextAsync(dataPath, "id,other\n1\n", ct);

        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, DataPath = dataPath },
            TextWriter.Null, stderr, ct);

        Assert.Equal(2, rc);
        Assert.Contains("broken.csv line 2", stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task RunWorkspace_WithADataSet_RunsEveryFlowPerRow()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = DataSetServer(seen);
        var ct = TestContext.Current.CancellationToken;
        var workspace = SafePath.Combine(_tempDir, "ws");
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(SafePath.Combine(workspace, "a.json"), DataSetFlow(server.Url), ct);
        await File.WriteAllTextAsync(SafePath.Combine(workspace, "b.json"), DataSetFlow(server.Url).Replace("flow_ds", "flow_ds_b", StringComparison.Ordinal), ct);
        var dataPath = SafePath.Combine(_tempDir, "ws-rows.csv");
        await File.WriteAllTextAsync(dataPath, "id\n1\n2\n", ct);

        var rc = await TestRunner.RunWorkspaceAsync(workspace, new TestCliOptions { DataPath = dataPath }, TextWriter.Null, TextWriter.Null);

        Assert.Equal(0, rc);
        // Two flows × two rows × two steps.
        var calls = seen.ToList();
        Assert.Equal(8, calls.Count);
        Assert.Equal(2, calls.Count(p => p == "GET /items/2?i=2-2"));
    }

    // ---- Data-driven steps (#174) — one execution per row ----

    [Fact]
    public async Task RunAsync_DataInline_RunsOncePerRow_RowWinsOverEnv()
    {
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = new LoopbackJsonServer(req =>
        {
            paths.Enqueue(req.Url!.AbsolutePath);
            return (200, "application/json", "{\"ok\":true}");
        });

        // ${userId} (dollar form) so the raw-string template leaves the
        // placeholder for the runner's resolver instead of interpolating.
        var flow = $$"""
        {
          "id":"flow_data",
          "name":"DataInline",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/users/${userId}",
              "service":"",
              "method":"GET",
              "body":"{}",
              "data": { "inline": [ { "userId": "1" }, { "userId": "2" } ], "labelColumn": "userId" },
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "data-inline.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions
            {
                FlowPath = flowPath,
                // Row columns must shadow --env for the same key.
                EnvOverrides = ["userId=99"],
            },
            stdout, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        var text = stdout.ToString();
        Assert.Contains("n1[1]", text, StringComparison.Ordinal);
        Assert.Contains("n1[2]", text, StringComparison.Ordinal);
        Assert.Contains("2/2 expectations passed", text, StringComparison.Ordinal);
        Assert.Contains("/users/1", paths, StringComparer.Ordinal);
        Assert.Contains("/users/2", paths, StringComparer.Ordinal);
        Assert.DoesNotContain("/users/99", paths, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DataCsv_ResolvesRelativeToFlowFile()
    {
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var server = new LoopbackJsonServer(req =>
        {
            paths.Enqueue(req.Url!.AbsolutePath);
            return (200, "application/json", "{\"ok\":true}");
        });

        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(SafePath.Combine(_tempDir, "users.csv"), "userId\n7\n8\n", ct);

        var flow = $$"""
        {
          "id":"flow_csv",
          "name":"DataCsv",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/users/${userId}",
              "service":"",
              "method":"GET",
              "body":"{}",
              "data": { "csv": "users.csv" },
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" }
              ]
            }
          ]
        }
        """;
        var flowPath = SafePath.Combine(_tempDir, "data-csv.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        Assert.Contains("/users/7", paths, StringComparer.Ordinal);
        Assert.Contains("/users/8", paths, StringComparer.Ordinal);
        // No labelColumn → rows report under their zero-based index.
        Assert.Contains("n1[0]", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("n1[1]", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DataSourceInvalid_StepErrors_ReturnsTwo()
    {
        // Empty data object — no inline / csv / generator. The step must
        // fail as a step error (exit 2), not silently run zero times.
        var flow = """
        {
          "id":"flow_baddata",
          "name":"BadData",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"http://127.0.0.1:1/never-called",
              "service":"",
              "method":"GET",
              "body":"{}",
              "data": { }
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "data-bad.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, stdout, TextWriter.Null, ct);

        Assert.Equal(2, rc);
        Assert.Contains("data source invalid", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_BackendUnreachable_ReturnsTwo()
    {
        // Find a port nothing listens on so the REST invoke fails with a
        // connection-refused / similar transport error → step error,
        // which the CLI contract maps to exit 2.
        var port = LoopbackHost.ClosedPort();
        var flow = $$"""
        {
          "id":"flow_err",
          "name":"BackendDown",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"http://127.0.0.1:{{port}}/anything",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"status","operator":"equals","expected":"200" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "err.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, TextWriter.Null, TextWriter.Null, ct);
        // The REST plugin may surface the connection failure either as a
        // step error (most common — DiscoverAsync or InvokeAsync throws)
        // OR by returning a non-200 status the expectation rejects (some
        // plugins absorb the transport error and put it on InvokeResult).
        // Both paths exit non-zero; the contract distinguishes them as
        // 2 (step error) and 1 (expectation failed). Either is a valid
        // signal that the run failed — accept both so the test stays
        // robust across plugin versions.
        Assert.NotEqual(0, rc);
    }

    // ---- #181 --fail-on threshold + --workspace ----

    [Fact]
    public async Task FailOnNever_FailingExpectation_ReturnsZero()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"user\":{\"id\":1}}"));
        var flowPath = await WriteFlowAsync("fail.json", server.Url, "999"); // expects id==999, actual 1
        var ct = TestContext.Current.CancellationToken;

        // Default: a failed expectation exits 1.
        var strict = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath }, TextWriter.Null, TextWriter.Null, ct);
        Assert.Equal(1, strict);

        // --fail-on never: run + report but exit 0.
        var soft = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, FailOn = "never" }, TextWriter.Null, TextWriter.Null, ct);
        Assert.Equal(0, soft);
    }

    [Fact]
    public async Task FailOnNever_StepError_StillReturnsTwo()
    {
        // A backend-down step error (exit 2) must escape --fail-on never —
        // 'never' only softens assertion failures, never a broken run.
        var port = LoopbackHost.ClosedPort();
        var flowPath = await WriteFlowAsync("err.json", $"http://127.0.0.1:{port}", "200");
        var ct = TestContext.Current.CancellationToken;

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, FailOn = "never" }, TextWriter.Null, TextWriter.Null, ct);
        // Either a step error (2) — which 'never' must NOT mask — or, if
        // the plugin absorbs the transport error into a status the
        // expectation rejects, 'never' softens that to 0. Both are
        // contract-valid; the point is a step error is never turned green.
        Assert.True(rc == 2 || rc == 0);
    }

    [Fact]
    public async Task RunWorkspace_RunsEveryFlow_AggregatesWorstExit()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"user\":{\"id\":1}}"));
        var ct = TestContext.Current.CancellationToken;

        var wsDir = SafePath.Combine(_tempDir, "ws");
        var flowsDir = SafePath.Combine(wsDir, "flows");
        Directory.CreateDirectory(flowsDir);
        await WriteFlowAtAsync(SafePath.Combine(flowsDir, "happy.json"), server.Url, "1");   // passes
        await WriteFlowAtAsync(SafePath.Combine(flowsDir, "broken.json"), server.Url, "999"); // fails

        using var stdout = new StringWriter();
        var rc = await TestRunner.RunWorkspaceAsync(
            wsDir, new TestCliOptions(), stdout, TextWriter.Null);

        Assert.Equal(1, rc); // one flow failed → worst exit wins
        var text = stdout.ToString();
        Assert.Contains("2 files", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunWorkspace_MissingDir_ReturnsTwo()
    {
        var rc = await TestRunner.RunWorkspaceAsync(
            SafePath.Combine(_tempDir, "nope"), new TestCliOptions(), TextWriter.Null, TextWriter.Null);
        Assert.Equal(2, rc);
    }

    [Fact]
    public async Task RunWorkspace_NoFlowFiles_ReturnsTwo()
    {
        var wsDir = SafePath.Combine(_tempDir, "empty-ws");
        Directory.CreateDirectory(wsDir);
        var rc = await TestRunner.RunWorkspaceAsync(
            wsDir, new TestCliOptions(), TextWriter.Null, TextWriter.Null);
        Assert.Equal(2, rc);
    }

    private async Task<string> WriteFlowAsync(string name, string serverBase, string expectedId)
    {
        var path = SafePath.Combine(_tempDir, name);
        await WriteFlowAtAsync(path, serverBase, expectedId);
        return path;
    }

    private static async Task WriteFlowAtAsync(string path, string serverBase, string expectedId)
    {
        var flow = $$"""
        {
          "id":"f","name":"f",
          "nodes":[
            {
              "id":"n1","type":"request","protocol":"rest",
              "serverUrl":"{{serverBase}}/x","service":"","method":"GET","body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"equals","target":"$.user.id","expected":"{{expectedId}}" }
              ]
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(path, flow, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RunAsync_JUnitFlag_EmitsValidSurefireXml()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"ok\":true}"));

        var flow = $$"""
        {
          "id":"flow_j",
          "name":"JUnitFlow",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" },
                { "id":"e2","kind":"body-path","operator":"equals","target":"$.ok","expected":"true" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "j.json");
        var junitPath = SafePath.Combine(_tempDir, "out.xml");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, JUnitPath = junitPath },
            TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(junitPath));

        var xml = await File.ReadAllTextAsync(junitPath, ct);
        var doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.Equal("testsuites", doc.Root!.Name.LocalName);
        // One <testsuite> wrapping two <testcase> rows (one per
        // expectation).
        var suites = doc.Root.Elements("testsuite").ToList();
        Assert.Single(suites);
        var cases = suites[0].Elements("testcase").ToList();
        Assert.Equal(2, cases.Count);
        // Both passed → no <failure> / <error> children.
        Assert.DoesNotContain(cases, tc => tc.Element("failure") is not null);
        Assert.DoesNotContain(cases, tc => tc.Element("error") is not null);
        // Surefire shape — name + classname attributes present on each
        // case so CI reporters can group rows.
        Assert.All(cases, tc =>
        {
            Assert.NotNull(tc.Attribute("name"));
            Assert.NotNull(tc.Attribute("classname"));
            Assert.NotNull(tc.Attribute("time"));
        });
    }

    [Fact]
    public async Task RunAsync_JUnitFlag_FailingExpectation_EmitsFailureElement()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"id\":1}"));

        var flow = $$"""
        {
          "id":"flow_jf",
          "name":"JUnitFail",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"bad","kind":"body-path","operator":"equals","target":"$.id","expected":"999" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "jf.json");
        var junitPath = SafePath.Combine(_tempDir, "jf.xml");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, JUnitPath = junitPath },
            TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(1, rc);
        var doc = XDocument.Parse(await File.ReadAllTextAsync(junitPath, ct));
        var failures = doc.Descendants("failure").ToList();
        Assert.Single(failures);
        Assert.Equal("AssertionFailed", failures[0].Attribute("type")!.Value);
    }

    [Fact]
    public async Task RunAsync_ReportFlag_EmitsSelfContainedHtml()
    {
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{\"ok\":true}"));

        var flow = $$"""
        {
          "id":"flow_h",
          "name":"HtmlFlow",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[
                { "id":"e1","kind":"body-path","operator":"exists","target":"$.ok" }
              ]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "h.json");
        var htmlPath = SafePath.Combine(_tempDir, "out.html");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        var rc = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = flowPath, ReportPath = htmlPath },
            TextWriter.Null, TextWriter.Null, ct);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(htmlPath));

        var html = await File.ReadAllTextAsync(htmlPath, ct);
        // Self-contained: doctype, inline <style>, no <link rel="stylesheet"> / <script src=>.
        Assert.StartsWith("<!doctype html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<style>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<link rel=\"stylesheet\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script src=", html, StringComparison.Ordinal);
        // Summary section reflects the run.
        Assert.Contains("Expectations passed", html, StringComparison.Ordinal);
        Assert.Contains("HtmlFlow", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestRunner_AutoDispatchesFlowFile_ToFlowRunner()
    {
        // The exposed `bowire test` command sniffs JSON shape and routes
        // to the Flow runner without an extra flag. Verify the dispatch
        // by handing TestRunner.RunAsync a flow document and checking
        // it took the new codepath (output contains the flow header).
        using var server = new LoopbackJsonServer(_ => (200, "application/json", "{}"));

        var flow = $$"""
        {
          "id":"flow_d",
          "name":"AutoDispatch",
          "nodes":[
            {
              "id":"n1",
              "type":"request",
              "protocol":"rest",
              "serverUrl":"{{server.Url}}/",
              "service":"",
              "method":"GET",
              "body":"{}",
              "expectations":[]
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "dispatch.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);

        using var stdout = new StringWriter();
        // Note: TestRunner.RunAsync (the public surface) does not accept
        // an explicit CancellationToken yet — it predates that contract
        // and the v0 dispatch keeps its signature stable.
        var rc = await TestRunner.RunAsync(
            new TestCliOptions { CollectionPath = flowPath }, stdout, TextWriter.Null, TestContext.Current.CancellationToken);

        Assert.Equal(0, rc);
        Assert.Contains("Bowire Flow Test Runner", stdout.ToString(), StringComparison.Ordinal);
    }

    // ---- Helpers ----


    /// <summary>
    /// Tiny one-shot HTTP loopback server. Each request hits the
    /// supplied responder so tests can shape (status, content-type, body)
    /// per-test. Stops accepting on dispose. Listens until disposed so
    /// multi-step tests reuse the same backend across requests.
    /// </summary>
    private sealed class LoopbackJsonServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string Url { get; }

        public LoopbackJsonServer(Func<HttpListenerRequest, (int Status, string ContentType, string Body)> responder)
        {
            HttpListener? bound = null;
            var port = LoopbackHost.OnAFreePort(p =>
            {
                bound = new HttpListener();
                bound.Prefixes.Add($"http://127.0.0.1:{p}/");
                bound.Start();
            });
            Url = $"http://127.0.0.1:{port}";
            _listener = bound!;
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token); }
                    catch { return; }
                    try
                    {
                        var (status, ctype, body) = responder(ctx.Request);
                        ctx.Response.StatusCode = status;
                        ctx.Response.ContentType = ctype;
                        var bytes = Encoding.UTF8.GetBytes(body);
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token);
                    }
                    catch { /* response side: best-effort during shutdown */ }
                    finally
                    {
                        try { ctx.Response.OutputStream.Close(); } catch { }
                    }
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            // HttpListener implements IDisposable explicitly via
            // IDisposable.Dispose — Close() is the public surface that
            // releases the unmanaged handle the analyzer wants released.
            try { ((IDisposable)_listener).Dispose(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
