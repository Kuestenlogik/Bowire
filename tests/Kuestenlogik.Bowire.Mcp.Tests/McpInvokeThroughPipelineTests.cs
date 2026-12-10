// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Recording;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Mcp.Tests;

/// <summary>
/// <c>bowire.invoke</c> and <c>bowire.subscribe</c> reach the plugins through
/// the invocation pipeline, as the workbench does: the same protocol pick
/// (#751, gRPC first), trace stamp and refusals.
/// </summary>
public sealed class McpInvokeThroughPipelineTests : IAsyncDisposable
{
    private readonly BowireMockHandleRegistry _mocks = new();

    public ValueTask DisposeAsync() => _mocks.DisposeAsync();

    private sealed class Recorder(string id) : IBowireProtocol
    {
        public string Id => id;
        public string Name => id;
        public string IconSvg => "<svg/>";
        public List<Dictionary<string, string>?> Metadata { get; } = [];
        public bool Throw { get; init; }

        /// <summary>The call answers only when its token fires: a deadline is what ends it.</summary>
        public bool BlockUntilCanceled { get; init; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public async Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Metadata.Add(metadata);
            if (Throw) throw new InvalidOperationException("boom");
            if (BlockUntilCanceled) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new InvokeResult("{}", 1, "OK", new Dictionary<string, string>());
        }

#pragma warning disable CS1998
        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Metadata.Add(metadata);
            yield return "{}";
        }
#pragma warning restore CS1998

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private BowireMcpTools Tools(params IBowireProtocol[] protocols)
    {
        var registry = new BowireProtocolRegistry();
        foreach (var p in protocols) registry.Register(p);
        return new BowireMcpTools(registry, _mocks, new BowireMcpConfirmationStore(), new BowireRecordingSession(),
            Options.Create(new BowireMcpOptions
            {
                LoadAllowlistFromEnvironments = false,
                RequireConfirmationForMutations = false,
                AllowArbitraryUrls = true,
            }),
            NullLogger<BowireMcpTools>.Instance);
    }

    [Fact]
    public async Task McpInvoke_StampsTraceparent()
    {
        var grpc = new Recorder("grpc");

        await Tools(grpc).Invoke("http://localhost:5000", "S", "M", ct: TestContext.Current.CancellationToken);

        Assert.Contains("traceparent", Assert.Single(grpc.Metadata)!.Keys);
    }

    [Fact]
    public async Task McpInvoke_NoProtocol_PicksGrpc()
    {
        var rest = new Recorder("rest");
        var grpc = new Recorder("grpc");

        await Tools(rest, grpc).Invoke("http://localhost:5000", "S", "M", ct: TestContext.Current.CancellationToken);

        Assert.Single(grpc.Metadata);
        Assert.Empty(rest.Metadata);
    }

    [Fact]
    public async Task McpInvoke_UnknownProtocol_NamesLoadedProtocols()
    {
        var result = await Tools(new Recorder("grpc")).Invoke(
            "http://localhost:5000", "S", "M", protocol: "mqtt", ct: TestContext.Current.CancellationToken);

        Assert.Contains("isn't loaded", result, StringComparison.Ordinal);
        Assert.Contains("grpc", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpSubscribe_StampsTraceparent()
    {
        var grpc = new Recorder("grpc");

        await Tools(grpc).Subscribe("http://localhost:5000", "S", "M", durationMs: 5000, ct: TestContext.Current.CancellationToken);

        Assert.Contains("traceparent", Assert.Single(grpc.Metadata)!.Keys);
    }

    // The tools as the MCP server builds them: from DI, with the host's
    // configuration, where Bowire:Traces:StampCalls=false switches stamping off.
    [Fact]
    public async Task McpInvoke_WithStampingOffInConfiguration_SendsNoTraceparent()
    {
        var grpc = new Recorder("grpc");
        var registry = new BowireProtocolRegistry();
        registry.Register(grpc);
        var services = new ServiceCollection()
            .AddSingleton(registry)
            .AddSingleton(_mocks)
            .AddSingleton(new BowireMcpConfirmationStore())
            .AddSingleton(new BowireRecordingSession())
            .AddSingleton(Options.Create(new BowireMcpOptions
            {
                LoadAllowlistFromEnvironments = false,
                RequireConfirmationForMutations = false,
                AllowArbitraryUrls = true,
            }))
            .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Bowire:Traces:StampCalls"] = "false" })
                .Build())
            .BuildServiceProvider();
        var tools = ActivatorUtilities.CreateInstance<BowireMcpTools>(services);

        await tools.Invoke("http://localhost:5000", "S", "M", ct: TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(grpc.Metadata));
    }

    // The same reason vocabulary as the rpc's ErrorInfo.
    [Fact]
    public async Task McpInvoke_APluginThatFails_ReportsTheRpcReason()
    {
        var result = await Tools(new Recorder("grpc") { Throw = true }).Invoke(
            "http://localhost:5000", "S", "M", ct: TestContext.Current.CancellationToken);

        using var json = System.Text.Json.JsonDocument.Parse(result);
        Assert.Equal("UPSTREAM_ERROR", json.RootElement.GetProperty("reason").GetString());
    }

    // ---- #1169: deadlineMs ----

    [Fact]
    public async Task McpInvoke_DeadlineMs_ReachesThePluginAsTheCallsDeadline()
    {
        var grpc = new Recorder("grpc");

        await Tools(grpc).Invoke("http://localhost:5000", "S", "M", deadlineMs: 60_000, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(BowireMetadataKeys.ReadDeadline(Assert.Single(grpc.Metadata)));
    }

    [Fact]
    public async Task McpInvoke_DeadlineExpires_ReportsDeadlineExceeded()
    {
        var result = await Tools(new Recorder("grpc") { BlockUntilCanceled = true }).Invoke(
            "http://localhost:5000", "S", "M", deadlineMs: 20, ct: TestContext.Current.CancellationToken);

        using var json = System.Text.Json.JsonDocument.Parse(result);
        Assert.Equal("DEADLINE_EXCEEDED", json.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task McpInvoke_DeadlineMsNotPositive_IsRefusedBeforeThePlugin()
    {
        var grpc = new Recorder("grpc");

        var result = await Tools(grpc).Invoke("http://localhost:5000", "S", "M", deadlineMs: 0, ct: TestContext.Current.CancellationToken);

        using var json = System.Text.Json.JsonDocument.Parse(result);
        Assert.Equal("INVALID_INPUT", json.RootElement.GetProperty("reason").GetString());
        Assert.Empty(grpc.Metadata);
    }
}
