// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Unit tests for <see cref="BowireDiscoveryProbe"/> (#534) — the shared
/// registry fan-out behind <c>/api/services</c>, <c>bowire discover</c>
/// and the <c>bowire.discover</c> MCP tool.
/// <para>
/// The <em>attempt</em> bookkeeping came first: the bug this replaced only
/// reported plugins that threw, so "the plugin ran and found nothing" — by
/// far the most common outcome, and the one that explains an empty sidebar —
/// was invisible.
/// </para>
/// <para>
/// The service merge is pinned here too now, and for the same reason the
/// plugin hint is merged in the probe rather than by each caller. A plugin
/// cannot find a schema that was uploaded from disk — there is no server to
/// reflect against — so somebody folds it in, and only the HTTP endpoint
/// did. Measured against one store and one URL, the three surfaces this type
/// exists to keep identical gave three answers: the workbench listed the
/// uploaded service, <c>bowire discover</c> found nothing, and
/// <c>bowire.discover</c> answered an agent <c>services: []</c>.
/// </para>
/// </summary>
public class BowireDiscoveryProbeTests
{
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RunAsync_Records_One_Attempt_Per_Plugin_Even_When_All_Succeed()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("a", "Alpha", services: 2));
        registry.Register(new FakeProtocol("b", "Beta", services: 1));
        registry.Register(new FakeProtocol("c", "Gamma", services: 3));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Attempts.Count);
        Assert.All(result.Attempts, a => Assert.Equal(BowireDiscoveryAttempt.OutcomeOk, a.Outcome));
        Assert.Equal(6, result.Services.Count);
    }

    [Fact]
    public async Task RunAsync_Reports_Empty_Not_Ok_For_A_Zero_Result_Plugin()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("quiet", "Quiet", services: 0));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeEmpty, attempt.Outcome);
        Assert.Equal(0, attempt.ServicesFound);
        Assert.Equal("returned no services", attempt.Message);
    }

    [Fact]
    public async Task RunAsync_Reports_Error_With_The_Raw_Exception_Message()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new ThrowingProtocol("grpc", "gRPC", "connection refused"));
        registry.Register(new FakeProtocol("rest", "REST", services: 0));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Attempts.Count);
        var failed = Assert.Single(result.Attempts, a => a.Outcome == BowireDiscoveryAttempt.OutcomeError);
        Assert.Equal("gRPC", failed.Plugin);
        Assert.Equal("grpc", failed.PluginId);
        // No "gRPC: " prefix — the record already carries the plugin name,
        // and a prefixed message renders as "gRPC — gRPC: connection refused".
        Assert.Equal("connection refused", failed.Message);
        // The plugin that ran cleanly is still listed. That is the whole
        // point: before #534 only the throwing one appeared.
        Assert.Contains(result.Attempts, a => a.Outcome == BowireDiscoveryAttempt.OutcomeEmpty);
    }

    [Fact]
    public async Task RunAsync_Maps_A_Probe_That_Blows_The_Ceiling_To_Timeout()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new HangingProtocol("slow", "Slow"));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false,
            perProbeCeiling: TimeSpan.FromMilliseconds(120),
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeTimeout, attempt.Outcome);
        Assert.Contains("ceiling", attempt.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Narrows_The_Fanout_To_The_Hinted_Plugin()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("rest", "REST", services: 1));
        registry.Register(new ThrowingProtocol("grpc", "gRPC", "boom"));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: "REST",
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal("rest", attempt.PluginId);
    }

    [Fact]
    public async Task RunAsync_Resolves_A_Transport_Variant_Hint_To_Its_Plugin()
    {
        // #1017: `grpcweb` is no plugin id. It pins the gRPC plugin, and the
        // transport goes on the URL that plugin dials (its discovery has no
        // metadata bag), so every surface that probes gets the same answer.
        var registry = new BowireProtocolRegistry();
        var grpc = new RecordingProtocol("grpc", "gRPC");
        registry.Register(grpc);
        registry.Register(new ThrowingProtocol("rest", "REST", "must not be probed"));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://localhost:5110", pluginHint: "grpcweb",
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal("grpc", attempt.PluginId);
        Assert.Equal($"https://localhost:5110?{BowireMetadataKeys.GrpcTransport}=web", grpc.DialledUrl);
        Assert.Equal("grpc", grpc.Metadata?[BowireMetadataKeys.PluginHint]);
    }

    [Fact]
    public async Task RunAsync_Leaves_The_Url_Of_A_Plain_Plugin_Hint_Alone()
    {
        var registry = new BowireProtocolRegistry();
        var grpc = new RecordingProtocol("grpc", "gRPC");
        registry.Register(grpc);

        await BowireDiscoveryProbe.RunAsync(
            registry, "https://localhost:5110", pluginHint: "grpc",
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("https://localhost:5110", grpc.DialledUrl);
    }

    [Fact]
    public async Task RunAsync_Returns_No_Attempts_When_The_Hint_Matches_Nothing()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("rest", "REST", services: 1));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: "nosuchplugin",
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.Attempts);
        Assert.Empty(result.Services);
    }

    [Fact]
    public async Task RunAsync_Populates_DurationMs()
    {
        // Guards the discarded-elapsedMs bug the old inline fanout had:
        // it computed the elapsed time and then threw it away with
        // `_ = elapsedMs;`, so nothing downstream could show a probe cost.
        var registry = new BowireProtocolRegistry();
        registry.Register(new SlowishProtocol("rest", "REST"));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.True(attempt.DurationMs >= 10,
            $"expected a measured duration, got {attempt.DurationMs} ms");
    }

    [Fact]
    public async Task RunAsync_Tags_Discovered_Services_With_Source_And_Origin()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("rest", "REST", services: 1));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var svc = Assert.Single(result.Services);
        Assert.Equal("rest", svc.Source);
        Assert.Equal("https://api.example.com", svc.OriginUrl);
    }

    [Fact]
    public async Task RunAsync_Records_Partial_When_A_Plugin_Returns_Services_And_A_Fault()
    {
        // #544's headline. Before the seam a plugin had to choose: return
        // the partial list (the fault vanishes) or throw (the services
        // vanish). Both halves have to survive one probe.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ReportingProtocol("mcp", "MCP", services: 2,
            new BowireDiscoveryDiagnostic(BowireDiscoverySeverity.Fault, "tools/list rejected the payload")
            {
                Details = ["tools/list rejected the payload"],
            }));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomePartial, attempt.Outcome);
        Assert.Equal(2, attempt.ServicesFound);
        // The count stays in the message — the CLI table and the workbench
        // rows print Message, not ServicesFound.
        Assert.Equal("2 services, but tools/list rejected the payload", attempt.Message);
        Assert.Equal("tools/list rejected the payload", Assert.Single(attempt.Details!));
        // …and the services are still there. That is the bug.
        Assert.Equal(2, result.Services.Count);
    }

    [Fact]
    public async Task RunAsync_Downgrades_A_Fault_With_No_Services_To_Error()
    {
        // With nothing to protect, a fault is indistinguishable from a
        // throw — so it reports as one rather than inventing a `partial`
        // that carries no partial result.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ReportingProtocol("mcp", "MCP", services: 0,
            new BowireDiscoveryDiagnostic(BowireDiscoverySeverity.Fault, "every surface failed")));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeError, attempt.Outcome);
        Assert.Equal("every surface failed", attempt.Message);
    }

    [Fact]
    public async Task RunAsync_Keeps_Empty_For_A_Note_But_Replaces_The_Generic_Message()
    {
        // The REST half of #544: "no OpenAPI document found at <origin>"
        // was known to the plugin and unreachable by core, so the row read
        // "returned no services". A Note is not a failure — the outcome
        // must stay `empty`.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ReportingProtocol("rest", "REST", services: 0,
            new BowireDiscoveryDiagnostic(
                BowireDiscoverySeverity.Note, "no OpenAPI document found at http://localhost:5181")
            {
                Details = ["probe timeout: http://localhost:5181/openapi.json"],
            }));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "http://localhost:5181", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeEmpty, attempt.Outcome);
        Assert.Equal("no OpenAPI document found at http://localhost:5181", attempt.Message);
        Assert.NotNull(attempt.Details);
    }

    [Fact]
    public async Task RunAsync_Keeps_Ok_For_A_Note_And_Keeps_The_Count_In_The_Message()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new ReportingProtocol("rest", "REST", services: 1,
            new BowireDiscoveryDiagnostic(
                BowireDiscoverySeverity.Note,
                "resolved via well-known path http://localhost:5181/openapi/v1.json")));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "http://localhost:5181", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeOk, attempt.Outcome);
        Assert.Equal(
            "1 service — resolved via well-known path http://localhost:5181/openapi/v1.json",
            attempt.Message);
    }

    [Fact]
    public async Task RunAsync_Leaves_A_Reporting_Plugin_That_Says_Nothing_Exactly_As_Before()
    {
        // Implementing the interface must not change a clean probe by one
        // character — otherwise every plugin that adopts it pays for the
        // diagnostics of the ones that need them.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ReportingProtocol("rest", "REST", services: 3, diagnostic: null));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeOk, attempt.Outcome);
        Assert.Equal("3 services", attempt.Message);
        Assert.Null(attempt.Details);
        // Services still get tagged on the diagnostics path — the tagging
        // loop must not sit inside the non-reporting branch.
        Assert.All(result.Services, s => Assert.Equal("rest", s.Source));
        Assert.All(result.Services, s => Assert.Equal("https://api.example.com", s.OriginUrl));
    }

    [Fact]
    public async Task RunAsync_Prefers_A_Throw_Over_A_Diagnostic_Reported_Before_It()
    {
        // A plugin that reports and then throws: the exception says what
        // actually stopped the probe, so it wins — and must not leave the
        // reported `details` hanging off an `error` attempt whose message
        // now comes from somewhere else.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ThrowAfterReportingProtocol("mcp", "MCP", "connection reset"));

        var result = await BowireDiscoveryProbe.RunAsync(
            registry, "https://api.example.com", pluginHint: null,
            showInternalServices: false, perProbeCeiling: Ceiling,
            ct: TestContext.Current.CancellationToken);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(BowireDiscoveryAttempt.OutcomeError, attempt.Outcome);
        Assert.Equal("connection reset", attempt.Message);
        Assert.Null(attempt.Details);
    }

    [Fact]
    public async Task RunAsync_Rejects_A_Null_Registry()
        => await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await BowireDiscoveryProbe.RunAsync(
                null!, "https://api.example.com", pluginHint: null,
                showInternalServices: false, perProbeCeiling: Ceiling,
                ct: TestContext.Current.CancellationToken));

    // ---- stubs ----

    private sealed class FakeProtocol(string id, string name, int services) : StubProtocolBase(id, name)
    {
        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(Enumerable.Range(0, services)
                .Select(i => new BowireServiceInfo($"{Id}.Service{i}", Id, []))
                .ToList());
    }

    /// <summary>The URL and metadata the probe handed to the plugin.</summary>
    private sealed class RecordingProtocol(string id, string name) : StubProtocolBase(id, name), IBowireProtocol
    {
        public string? DialledUrl { get; private set; }
        public IReadOnlyDictionary<string, string>? Metadata { get; private set; }

        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            DialledUrl = serverUrl;
            return Task.FromResult(new List<BowireServiceInfo>());
        }

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
        {
            Metadata = metadata;
            return DiscoverAsync(serverUrl, showInternalServices, ct);
        }
    }

    /// <summary>
    /// A plugin on the #544 seam. DiscoverAsync stays implemented (every
    /// IBowireProtocol has it) but must never be reached by the probe — it
    /// throws so a regression that skips the interface check fails loudly
    /// instead of silently reporting the old outcome.
    /// </summary>
    private sealed class ReportingProtocol(
        string id, string name, int services, BowireDiscoveryDiagnostic? diagnostic)
        : StubProtocolBase(id, name), IBowireDiscoveryDiagnostics
    {
        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => throw new InvalidOperationException(
                "BowireDiscoveryProbe must call DiscoverWithDiagnosticsAsync on a reporting plugin");

        public Task<BowireDiscoveryReport> DiscoverWithDiagnosticsAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new BowireDiscoveryReport(
                [.. Enumerable.Range(0, services).Select(i => new BowireServiceInfo($"{Id}.Service{i}", Id, []))],
                diagnostic));
    }

    private sealed class ThrowAfterReportingProtocol(string id, string name, string message)
        : StubProtocolBase(id, name), IBowireDiscoveryDiagnostics
    {
        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => throw new InvalidOperationException(message);

        public Task<BowireDiscoveryReport> DiscoverWithDiagnosticsAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => throw new InvalidOperationException(message);
    }

    private sealed class ThrowingProtocol(string id, string name, string message)
        : StubProtocolBase(id, name)
    {
        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => throw new InvalidOperationException(message);
    }

    private sealed class HangingProtocol(string id, string name) : StubProtocolBase(id, name)
    {
        public override async Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }
    }

    private sealed class SlowishProtocol(string id, string name) : StubProtocolBase(id, name)
    {
        public override async Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            await Task.Delay(25, ct);
            return [];
        }
    }

    private abstract class StubProtocolBase(string id, string name) : IBowireProtocol
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string IconSvg => "<svg/>";

        public abstract Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default);

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult(new InvokeResult(null, 0, "OK", new Dictionary<string, string>()));

        // Non-async so there is no CS1998 to suppress — the repo bans
        // pragma suppressions, and an empty sequence needs no iterator.
        public IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => AsyncEnumerable.Empty<string>();

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default) => Task.FromResult<IBowireChannel?>(null);
    }

    // ---- uploaded schemas, folded in for every surface ----

    private const string BeaconProto = """
        syntax = "proto3";
        package differential;
        service Beacon {
          rpc Ping (PingRequest) returns (PingReply);
        }
        message PingRequest { string id = 1; }
        message PingReply { string status = 1; }
        """;

    /// <summary>
    /// An uploaded schema is a file under the identity's slot, so a test that
    /// touches one needs storage of its own or it reads the developer's.
    /// </summary>
    private static async Task<BowireDiscoveryProbeResult> WithUpload(
        BowireProtocolRegistry registry, Action<string> arrange)
    {
        var root = Path.Combine(Path.GetTempPath(), "bowire-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using (Kuestenlogik.Bowire.Auth.BowireUserContext.Enter(new Kuestenlogik.Bowire.Auth.DefaultBowireUserStore(root)))
        {
            ProtoUploadStore.Clear();
            arrange(root);
            try
            {
                return await BowireDiscoveryProbe.RunAsync(
                    registry, "https://api.example.com", pluginHint: null,
                    showInternalServices: false, perProbeCeiling: Ceiling,
                    ct: TestContext.Current.CancellationToken);
            }
            finally
            {
                ProtoUploadStore.Clear();
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task RunAsync_Includes_An_Uploaded_Schemas_Services()
    {
        // Every surface reads this list, which is what makes all three agree
        // without any of them knowing that uploads exist.
        var result = await WithUpload(new BowireProtocolRegistry(),
            _ => ProtoUploadStore.AddAndParse(BeaconProto, "beacon.proto"));

        var svc = Assert.Single(result.Services);
        Assert.Equal("differential.Beacon", svc.Name);
        Assert.Equal("Ping", Assert.Single(svc.Methods).Name);
        Assert.True(svc.IsUploaded);
        Assert.Equal("https://api.example.com", svc.OriginUrl);
    }

    [Fact]
    public async Task RunAsync_Lists_An_Upload_Beside_What_The_Plugins_Found()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("a", "Alpha", services: 2));

        var result = await WithUpload(registry,
            _ => ProtoUploadStore.AddAndParse(BeaconProto, "beacon.proto"));

        Assert.Equal(3, result.Services.Count);
        Assert.Equal(1, result.Services.Count(s => s.Name == "differential.Beacon"));
        // An upload is not a probe and must not appear as one in the table an
        // operator reads when the list is shorter than expected.
        Assert.Single(result.Attempts);
    }

    [Fact]
    public async Task RunAsync_Lets_An_Uploaded_Schema_Win_A_Name_Clash()
    {
        // The endpoint's rule, kept: uploading a schema is the operator
        // saying "describe it this way", which outranks what reflection
        // volunteered under the same name.
        var registry = new BowireProtocolRegistry();
        registry.Register(new ClashingProtocol("live", "Live", "differential.Beacon"));

        var result = await WithUpload(registry,
            _ => ProtoUploadStore.AddAndParse(BeaconProto, "beacon.proto"));

        var svc = Assert.Single(result.Services);
        Assert.True(svc.IsUploaded);
    }

    [Fact]
    public async Task RunAsync_Gives_Each_Call_Its_Own_Origin_Url()
    {
        // The store hands out its parse cache, so every caller gets the same
        // objects. Stamping the origin on them in place let the first request
        // to arrive decide it for all of them: the workbench asks twice per
        // load, once without a serverUrl, and when that one landed first the
        // service was pinned to "" for every URL afterwards — `??=` does not
        // overwrite an empty string. It looked like a sidebar that listed an
        // uploaded schema only sometimes; OriginUrl is what routes an
        // invocation, so the same pin sends a call to the wrong host.
        var root = Path.Combine(Path.GetTempPath(), "bowire-origin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using (Kuestenlogik.Bowire.Auth.BowireUserContext.Enter(
            new Kuestenlogik.Bowire.Auth.DefaultBowireUserStore(root)))
        {
            ProtoUploadStore.Clear();
            ProtoUploadStore.AddAndParse(BeaconProto, "beacon.proto");
            try
            {
                // The URL-less probe first: that is the order that used to poison it.
                var blank = await BowireDiscoveryProbe.RunAsync(
                    new BowireProtocolRegistry(), "", pluginHint: null,
                    showInternalServices: false, perProbeCeiling: Ceiling,
                    ct: TestContext.Current.CancellationToken);
                Assert.Null(Assert.Single(blank.Services).OriginUrl);

                var named = await BowireDiscoveryProbe.RunAsync(
                    new BowireProtocolRegistry(), "https://api.example.com", pluginHint: null,
                    showInternalServices: false, perProbeCeiling: Ceiling,
                    ct: TestContext.Current.CancellationToken);
                Assert.Equal("https://api.example.com", Assert.Single(named.Services).OriginUrl);

                // And a second URL is not answered with the first one's.
                var other = await BowireDiscoveryProbe.RunAsync(
                    new BowireProtocolRegistry(), "https://other.example.com", pluginHint: null,
                    showInternalServices: false, perProbeCeiling: Ceiling,
                    ct: TestContext.Current.CancellationToken);
                Assert.Equal("https://other.example.com", Assert.Single(other.Services).OriginUrl);
            }
            finally
            {
                ProtoUploadStore.Clear();
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task RunAsync_Leaves_The_Common_Path_Untouched()
    {
        // Nothing uploaded is the overwhelmingly common case; it must not
        // reorder or re-flag what the plugins returned.
        var registry = new BowireProtocolRegistry();
        registry.Register(new FakeProtocol("a", "Alpha", services: 2));

        var result = await WithUpload(registry, _ => { });

        Assert.Equal(2, result.Services.Count);
        Assert.All(result.Services, s => Assert.False(s.IsUploaded));
    }

    /// <summary>A plugin that returns one service under a name we choose.</summary>
    private sealed class ClashingProtocol(string id, string name, string serviceName)
        : StubProtocolBase(id, name)
    {
        public override Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo> { new(serviceName, "live", []) });
    }
}
