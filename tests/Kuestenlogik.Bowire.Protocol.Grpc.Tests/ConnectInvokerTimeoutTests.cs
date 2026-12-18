// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Kuestenlogik.Bowire.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Protocol.Grpc.Tests;

/// <summary>
/// #1177 — over the Connect transport the call's deadline reaches the server
/// as <c>Connect-Timeout-Ms</c>, as it reaches a gRPC server as
/// <c>grpc-timeout</c>.
/// </summary>
public sealed class ConnectInvokerTimeoutTests
{
    private const string Service = "test.TimeoutService";
    private const string Method = "Call";

    private static Dictionary<string, string> WithDeadlineIn(TimeSpan left, Dictionary<string, string>? metadata = null)
    {
        var result = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        result[BowireMetadataKeys.Deadline] =
            DateTime.UtcNow.Add(left).ToString("O", CultureInfo.InvariantCulture);
        return result;
    }

    // ---- the value ---------------------------------------------------

    [Theory]
    [InlineData(5_000.0, 5_000L)]
    [InlineData(1_234.2, 1_235L)]   // rounded up: never a shorter budget than the call has
    [InlineData(0.4, 1L)]           // the header must be positive
    [InlineData(0.0, 1L)]
    [InlineData(-250.0, 1L)]        // already expired: the local cancel ends the call
    [InlineData(2e13, 9_999_999_999L)] // ten digits at most
    public void TimeoutMilliseconds_is_the_time_left_rounded_up_within_the_spec(double leftMs, long expected)
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, ConnectInvoker.TimeoutMilliseconds(now.AddMilliseconds(leftMs), now));
    }

    [Fact]
    public void AddRequestHeaders_sends_the_deadline_and_not_the_internal_key()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-user"] = "u1",
            [BowireMetadataKeys.Deadline] = now.AddSeconds(3).ToString("O", CultureInfo.InvariantCulture),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "http://localhost/s/m");

        ConnectInvoker.AddRequestHeaders(req, metadata, now);

        Assert.Equal("3000", Assert.Single(req.Headers.GetValues(ConnectInvoker.TimeoutHeader)));
        Assert.Equal("u1", Assert.Single(req.Headers.GetValues("x-user")));
        Assert.Equal("1", Assert.Single(req.Headers.GetValues("Connect-Protocol-Version")));
        Assert.DoesNotContain(req.Headers, h => h.Key.StartsWith(BowireMetadataKeys.InternalPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void AddRequestHeaders_the_deadline_wins_over_a_hand_set_timeout_header()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ConnectInvoker.TimeoutHeader] = "60000",
            [BowireMetadataKeys.Deadline] = now.AddSeconds(2).ToString("O", CultureInfo.InvariantCulture),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "http://localhost/s/m");

        ConnectInvoker.AddRequestHeaders(req, metadata, now);

        Assert.Equal("2000", Assert.Single(req.Headers.GetValues(ConnectInvoker.TimeoutHeader)));
    }

    [Fact]
    public void AddRequestHeaders_without_a_deadline_sends_no_timeout()
    {
        using var withMetadata = new HttpRequestMessage(HttpMethod.Post, "http://localhost/s/m");
        ConnectInvoker.AddRequestHeaders(withMetadata, new Dictionary<string, string> { ["x-user"] = "u1" });
        Assert.False(withMetadata.Headers.Contains(ConnectInvoker.TimeoutHeader));

        using var withoutMetadata = new HttpRequestMessage(HttpMethod.Post, "http://localhost/s/m");
        ConnectInvoker.AddRequestHeaders(withoutMetadata, metadata: null);
        Assert.False(withoutMetadata.Headers.Contains(ConnectInvoker.TimeoutHeader));
        Assert.True(withoutMetadata.Headers.Contains("Connect-Protocol-Version"));
    }

    // ---- on the wire, every call shape -------------------------------

    [Fact]
    public async Task Unary_sends_Connect_Timeout_Ms()
    {
        await using var server = await TimeoutServer.StartAsync(HttpProtocols.Http1);
        using var invoker = new ConnectInvoker(server.BaseUrl);

        var result = await invoker.InvokeUnaryAsync(
            Service, Method, StringValue.Descriptor, StringValue.Descriptor,
            "\"q\"", WithDeadlineIn(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);

        Assert.Equal("OK", result.Status);
        AssertTimeoutAbout(server.SeenTimeouts, 30_000);
    }

    [Fact]
    public async Task Unary_without_a_deadline_sends_no_timeout()
    {
        await using var server = await TimeoutServer.StartAsync(HttpProtocols.Http1);
        using var invoker = new ConnectInvoker(server.BaseUrl);

        var result = await invoker.InvokeUnaryAsync(
            Service, Method, StringValue.Descriptor, StringValue.Descriptor,
            "\"q\"", metadata: null, TestContext.Current.CancellationToken);

        Assert.Equal("OK", result.Status);
        Assert.Equal("", Assert.Single(server.SeenTimeouts));
    }

    [Fact]
    public async Task Server_streaming_sends_Connect_Timeout_Ms()
    {
        await using var server = await TimeoutServer.StartAsync(HttpProtocols.Http1);
        using var invoker = new ConnectInvoker(server.BaseUrl);

        await foreach (var _ in invoker.InvokeServerStreamAsync(
            Service, Method, StringValue.Descriptor, StringValue.Descriptor,
            "\"q\"", WithDeadlineIn(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken))
        {
        }

        AssertTimeoutAbout(server.SeenTimeouts, 30_000);
    }

    [Fact]
    public async Task Client_streaming_sends_Connect_Timeout_Ms()
    {
        await using var server = await TimeoutServer.StartAsync(HttpProtocols.Http2);
        using var invoker = new ConnectInvoker(server.BaseUrl);

        var result = await invoker.InvokeClientStreamAsync(
            Service, Method, StringValue.Descriptor, StringValue.Descriptor,
            ["\"q1\"", "\"q2\""], WithDeadlineIn(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);

        Assert.Equal("OK", result.Status);
        AssertTimeoutAbout(server.SeenTimeouts, 30_000);
    }

    [Fact]
    public async Task Bidi_streaming_sends_Connect_Timeout_Ms()
    {
        await using var server = await TimeoutServer.StartAsync(HttpProtocols.Http2);
        using var invoker = new ConnectInvoker(server.BaseUrl);

        await foreach (var _ in invoker.InvokeBidiStreamAsync(
            Service, Method, StringValue.Descriptor, StringValue.Descriptor,
            ["\"q1\""], WithDeadlineIn(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken))
        {
        }

        AssertTimeoutAbout(server.SeenTimeouts, 30_000);
    }

    private static void AssertTimeoutAbout(ConcurrentQueue<string> seen, long expectedMs)
    {
        var value = long.Parse(Assert.Single(seen), CultureInfo.InvariantCulture);
        // The time between stamping the deadline and sending the request.
        Assert.InRange(value, expectedMs - 10_000, expectedMs);
    }

    private sealed class TimeoutServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TimeoutServer(WebApplication app, string baseUrl, ConcurrentQueue<string> seen)
        {
            _app = app;
            BaseUrl = baseUrl;
            SeenTimeouts = seen;
        }

        public string BaseUrl { get; }

        /// <summary>The <c>Connect-Timeout-Ms</c> of each request; empty when it had none.</summary>
        public ConcurrentQueue<string> SeenTimeouts { get; }

        public static async Task<TimeoutServer> StartAsync(HttpProtocols protocols)
        {
            var seen = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o =>
                o.Listen(IPAddress.Loopback, 0, lo => lo.Protocols = protocols));
            var app = builder.Build();

            app.MapPost("/{service}/{method}", async (HttpContext ctx) =>
            {
                seen.Enqueue(ctx.Request.Headers[ConnectInvoker.TimeoutHeader].ToString());
                using var drained = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(drained, ctx.RequestAborted);

                var ok = new StringValue { Value = "ok" }.ToByteArray();
                ctx.Response.StatusCode = 200;
                if (ctx.Request.ContentType == "application/proto")
                {
                    ctx.Response.ContentType = "application/proto";
                    await ctx.Response.Body.WriteAsync(ok, ctx.RequestAborted);
                    return;
                }
                ctx.Response.ContentType = "application/connect+proto";
                await ctx.Response.Body.WriteAsync(ConnectInvoker.EncodeFrame(0x00, ok), ctx.RequestAborted);
                await ctx.Response.Body.WriteAsync(
                    ConnectInvoker.EncodeFrame(ConnectInvoker.EndStreamFlag, Encoding.UTF8.GetBytes("{}")),
                    ctx.RequestAborted);
            });

            await app.StartAsync();
            return new TimeoutServer(app, LoopbackHost.BaseAddress(app.Services), seen);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
