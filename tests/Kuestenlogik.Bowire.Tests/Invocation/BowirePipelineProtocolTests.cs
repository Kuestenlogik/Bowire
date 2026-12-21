// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests.Invocation;

/// <summary>
/// #1168 — a plugin seen through the invocation pipeline: the target policy
/// holds for every call, a plugin failure keeps its own exception (the scanner
/// reads it as a finding), and a call the pipeline has no shape for goes to the
/// plugin once the policy allowed its server.
/// </summary>
public sealed class BowirePipelineProtocolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (IBowireProtocol Seen, Plugin Plugin) Through(bool locked = true)
    {
        var plugin = new Plugin();
        var registry = new BowireProtocolRegistry();
        registry.Register(plugin);
        var options = locked ? new BowireOptions { LockServerUrl = true, ServerUrl = "http://allowed" } : new BowireOptions();
        var pipeline = new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options), new ServiceCollection().BuildServiceProvider());
        return (pipeline.AsProtocol(plugin), plugin);
    }

    [Fact]
    public async Task Every_Kind_Of_Call_To_A_Refused_Server_Is_Refused_Before_The_Plugin_Sees_It()
    {
        var (seen, plugin) = Through();
        const string refused = "http://169.254.169.254";

        Assert.Equal("TARGET_NOT_ALLOWED", (await Assert.ThrowsAsync<BowireInvocationException>(() => seen.InvokeAsync(refused, "S", "M", ["{}"], false, null, Ct))).Reason);
        Assert.Equal("TARGET_NOT_ALLOWED", (await Assert.ThrowsAsync<BowireInvocationException>(() => seen.InvokeAsync(refused, "", "", ["{}"], false, null, Ct))).Reason);
        Assert.Equal("TARGET_NOT_ALLOWED", (await Assert.ThrowsAsync<BowireInvocationException>(async () => { await foreach (var _ in seen.InvokeStreamAsync(refused, "S", "M", [], false, null, Ct)) { } })).Reason);
        Assert.Equal("TARGET_NOT_ALLOWED", Assert.Throws<BowireInvocationException>(() => seen.InvokeStreamAsync(refused, "", "", [], false, null, Ct)).Reason);
        Assert.Equal("TARGET_NOT_ALLOWED", (await Assert.ThrowsAsync<BowireInvocationException>(() => seen.OpenChannelAsync(refused, "", "", false, null, Ct))).Reason);
        Assert.Equal("TARGET_NOT_ALLOWED", (await Assert.ThrowsAsync<BowireInvocationException>(() => seen.DiscoverAsync(refused, false, Ct))).Reason);
        Assert.Equal(0, plugin.Calls);
    }

    [Fact]
    public async Task An_Allowed_Call_Reaches_The_Plugin_With_Its_Result()
    {
        var (seen, plugin) = Through();

        var result = await seen.InvokeAsync("http://allowed", "S", "M", ["{}"], false, null, Ct);
        var frames = new List<string>();
        await foreach (var frame in seen.InvokeStreamAsync("http://allowed", "S", "M", [], false, null, Ct)) frames.Add(frame);

        Assert.Equal("OK", result.Status);
        Assert.Equal(["a", "b"], frames);
        Assert.Equal(2, plugin.Calls);
    }

    [Fact]
    public async Task A_Plugin_Failure_Keeps_The_Plugins_Own_Exception()
    {
        var (seen, plugin) = Through(locked: false);
        plugin.Fail = new TimeoutException("wedged");

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => seen.InvokeAsync("http://x", "S", "M", ["{}"], false, null, Ct));
        Assert.Equal("wedged", ex.Message);
        await Assert.ThrowsAsync<TimeoutException>(async () => { await foreach (var _ in seen.InvokeStreamAsync("http://x", "S", "M", [], false, null, Ct)) { } });
    }

    [Fact]
    public async Task A_Call_Without_A_Method_Goes_To_The_Plugin_Once_The_Server_Is_Allowed()
    {
        var (seen, plugin) = Through();

        var result = await seen.InvokeAsync("http://allowed", "", "", ["{}"], false, null, Ct);

        Assert.Equal("OK", result.Status);
        Assert.Equal(1, plugin.Calls);
    }

    private sealed class Plugin : IBowireProtocol
    {
        public int Calls;
        public Exception? Fail { get; set; }
        public string Id => "plug";
        public string Name => "plug";
        public string IconSvg => "";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new List<BowireServiceInfo>());
        }

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (Fail is not null) throw Fail;
            return Task.FromResult(new InvokeResult("{}", 1, "OK", []));
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            if (Fail is not null) throw Fail;
            yield return "a";
            yield return "b";
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IBowireChannel?>(null);
        }
    }
}
