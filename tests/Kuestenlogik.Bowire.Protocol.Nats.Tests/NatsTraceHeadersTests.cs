// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.Nats;
using NATS.Client.Core;

namespace Kuestenlogik.Bowire.Protocol.Nats.Tests;

/// <summary>
/// #1125 — which of a call's metadata go out as NATS headers, and the frame
/// a core subscription yields for a message with and without headers.
/// </summary>
public sealed class NatsTraceHeadersTests
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    [Fact]
    public void Only_The_Trace_Context_Goes_Out_Under_Its_Own_Name()
    {
        var headers = NatsTraceHeaders.From(new Dictionary<string, string>
        {
            ["TraceParent"] = TraceParent,
            ["tracestate"] = "vendor=1",
            ["x-other"] = "no",
        });

        Assert.NotNull(headers);
        Assert.Equal(["traceparent", "tracestate"], headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(TraceParent, headers["traceparent"].ToString());
    }

    [Fact]
    public void A_Call_Without_A_Trace_Context_Sends_No_Headers()
    {
        Assert.Null(NatsTraceHeaders.From(null));
        Assert.Null(NatsTraceHeaders.From(new Dictionary<string, string> { ["x-other"] = "no", ["traceparent"] = "" }));
    }

    [Fact]
    public void A_Frame_Carries_A_Messages_Headers_And_Its_Traceparent()
    {
        var headers = new NatsHeaders { ["TraceParent"] = TraceParent, ["x-tenant"] = new[] { "a", "b" } };

        var frame = JsonSerializer.SerializeToElement(NatsTraceHeaders.Frame("orders.created", "{}", null, 2, headers));

        Assert.Equal(TraceParent, frame.GetProperty("traceparent").GetString());
        Assert.Equal("b", frame.GetProperty("headers").GetProperty("x-tenant").GetString()); // the last value wins
    }

    [Fact]
    public void A_Frame_Without_Headers_Is_As_Before()
    {
        var frame = JsonSerializer.SerializeToElement(NatsTraceHeaders.Frame("orders.created", "{}", "inbox.1", 2, null));

        Assert.Equal(["subject", "payload", "reply_to", "bytes"], frame.EnumerateObject().Select(p => p.Name));
    }
}
