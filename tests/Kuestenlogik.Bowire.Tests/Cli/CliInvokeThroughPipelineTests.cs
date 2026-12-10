// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Scripting;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Tests.Cli;

/// <summary>
/// The CLI's <c>call</c> and a script's <c>ctx.sendRequest</c> reach the plugin
/// through the invocation pipeline: the call goes out with a trace context and
/// fails with the pipeline's errors.
/// </summary>
public sealed class CliInvokeThroughPipelineTests
{
    private sealed class Recorder : IBowireProtocol
    {
        public string Id => "grpc";
        public string Name => "Recorder";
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

    private static BowireProtocolRegistry Registry(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        return registry;
    }

    [Fact]
    public async Task Cli_Invoke_StampsTraceparent()
    {
        var recorder = new Recorder();

        var (result, failure) = await CliHandler.InvokeThroughPipelineAsync(
            Registry(recorder), recorder, "http://localhost:5000", "S", "M", ["{}"], null, null, null, TestContext.Current.CancellationToken);

        Assert.Null(failure);
        Assert.Equal("OK", result!.Status);
        Assert.Contains("traceparent", Assert.Single(recorder.Metadata)!.Keys);
    }

    [Fact]
    public async Task Cli_Invoke_PluginThrows_ReturnsUpstreamFailure()
    {
        var recorder = new Recorder { Throw = true };

        var (result, failure) = await CliHandler.InvokeThroughPipelineAsync(
            Registry(recorder), recorder, "http://localhost:5000", "S", "M", ["{}"], null, null, null, TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Equal(global::Kuestenlogik.Bowire.Invocation.BowireInvocationFailure.UpstreamError, failure!.Failure);
        Assert.Contains("boom", failure.Message, StringComparison.Ordinal);
    }

    // ---- #1169: --deadline-ms ----

    [Fact]
    public async Task Cli_Invoke_Deadline_ReachesThePlugin()
    {
        var recorder = new Recorder();

        await CliHandler.InvokeThroughPipelineAsync(
            Registry(recorder), recorder, "http://localhost:5000", "S", "M", ["{}"], null, null,
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.NotNull(BowireMetadataKeys.ReadDeadline(Assert.Single(recorder.Metadata)));
    }

    [Fact]
    public async Task Cli_Invoke_DeadlineExpires_ReturnsDeadlineExceeded()
    {
        var recorder = new Recorder { BlockUntilCanceled = true };

        var (result, failure) = await CliHandler.InvokeThroughPipelineAsync(
            Registry(recorder), recorder, "http://localhost:5000", "S", "M", ["{}"], null, null,
            TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Equal(global::Kuestenlogik.Bowire.Invocation.BowireInvocationFailure.DeadlineExceeded, failure!.Failure);
    }

    [Fact]
    public async Task ScriptSender_StampsTraceparent()
    {
        var recorder = new Recorder();
        var send = BowireScriptSender.Through(Registry(recorder));

        var response = await send(new BowireScriptSendRequest
        {
            Protocol = "grpc", ServerUrl = "http://localhost:5000", Service = "S", Method = "M", Body = "{}",
        }, TestContext.Current.CancellationToken);

        Assert.Equal("OK", response.Status);
        Assert.Contains("traceparent", Assert.Single(recorder.Metadata)!.Keys);
    }

    private static IConfiguration StampingOff()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Bowire:Traces:StampCalls"] = "false" })
            .Build();

    // Bowire:Traces:StampCalls=false holds on the CLI as in the workbench.
    [Fact]
    public async Task Cli_Invoke_WithStampingOff_SendsNoTraceparent()
    {
        var recorder = new Recorder();

        await CliHandler.InvokeThroughPipelineAsync(
            Registry(recorder), recorder, "http://localhost:5000", "S", "M", ["{}"], null, StampingOff(), null, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(recorder.Metadata));
    }

    [Fact]
    public async Task ScriptSender_WithStampingOff_SendsNoTraceparent()
    {
        var recorder = new Recorder();
        var send = BowireScriptSender.Through(Registry(recorder), StampingOff());

        await send(new BowireScriptSendRequest
        {
            Protocol = "grpc", ServerUrl = "http://localhost:5000", Service = "S", Method = "M", Body = "{}",
        }, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(recorder.Metadata));
    }
}
