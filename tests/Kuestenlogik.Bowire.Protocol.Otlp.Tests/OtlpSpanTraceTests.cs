// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Net;
using System.Text;
using Kuestenlogik.Bowire.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Protocol.Otlp.Tests;

/// <summary>
/// #1052 — the spans of an OTLP trace export join the trace log, read from
/// OTLP/JSON and OTLP/protobuf, through the receiver the plugin brings into
/// any host that loads it.
/// </summary>
public sealed class OtlpSpanTraceTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static string JsonExport(string traceId) => """
        {"resourceSpans":[{
          "resource":{"attributes":[{"key":"service.name","value":{"stringValue":"orders"}}]},
          "scopeSpans":[{"spans":[
            {"traceId":"TRACE","spanId":"00f067aa0ba902b7","name":"POST /orders",
             "startTimeUnixNano":"1764720000000000000","endTimeUnixNano":"1764720000025000000","status":{}},
            {"traceId":"TRACE","spanId":"b7ad6b7169203331","parentSpanId":"00f067aa0ba902b7","name":"publish orders/created",
             "startTimeUnixNano":1764720000010000000,"endTimeUnixNano":1764720000012000000,"status":{"code":2}}
          ]}]
        }]}
        """.Replace("TRACE", traceId, StringComparison.Ordinal);

    [Fact]
    public void A_Json_Export_Gives_Its_Spans_With_Service_Timing_And_Status()
    {
        var spans = OtlpSpanReader.FromJson(JsonExport(TraceId));

        Assert.Equal(2, spans.Count);
        var root = spans[0];
        Assert.Equal((TraceId, "00f067aa0ba902b7", (string?)null, "orders", "POST /orders", 1764720000000L, 25L, "OK"),
            (root.TraceId, root.SpanId, root.ParentSpanId, root.Service, root.Method, root.StartedAtMs, root.DurationMs, root.Status));
        Assert.Equal(("00f067aa0ba902b7", "Error", 2L), (spans[1].ParentSpanId, spans[1].Status, spans[1].DurationMs));
        Assert.All(spans, s => Assert.Equal(("span", "otlp"), (s.Kind, s.Protocol)));
    }

    [Fact]
    public void A_Protobuf_Export_Gives_The_Same_Spans()
    {
        var spans = OtlpSpanReader.FromProtobuf(ProtobufExport(TraceId));

        var span = Assert.Single(spans);
        Assert.Equal((TraceId, "00f067aa0ba902b7", "b7ad6b7169203331", "orders", "publish orders/created", 1764720000010L, 2L, "Error"),
            (span.TraceId, span.SpanId, span.ParentSpanId, span.Service, span.Method, span.StartedAtMs, span.DurationMs, span.Status));
    }

    [Fact]
    public void A_Broken_Protobuf_Export_Says_So()
    {
        var bytes = ProtobufExport(TraceId);
        Assert.Throws<InvalidDataException>(() => OtlpSpanReader.FromProtobuf(bytes.AsSpan(0, bytes.Length - 5)));
    }

    [Fact]
    public async Task Spans_Received_By_The_Plugins_Receiver_Join_Their_Trace()
    {
        var ct = TestContext.Current.CancellationToken;
        var log = new BowireTraceLog();
        var host = new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(s => s.AddRouting().AddSingleton(log))
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => new OtlpReceiverContribution().MapEndpoints(e, "/bowire"));
                }))
            .Build();
        await host.StartAsync(ct);
        using (host)
        {
            using var client = host.GetTestClient();
            var traceJson = "11111111111111111111111111111111";
            using var json = new StringContent(JsonExport(traceJson), Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(new Uri("/bowire/otlp/v1/traces", UriKind.Relative), json, ct)).StatusCode);

            // Protobuf, gzipped, as the OpenTelemetry SDK exporters send it by default.
            using var gz = new MemoryStream();
            using (var zip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(ProtobufExport(TraceId));
            using var proto = new ByteArrayContent(gz.ToArray());
            proto.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
            proto.Headers.ContentEncoding.Add("gzip");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(new Uri("/bowire/otlp/v1/traces", UriKind.Relative), proto, ct)).StatusCode);
        }

        Assert.Equal(["POST /orders", "publish orders/created"], log.All("11111111111111111111111111111111").Select(e => e.Method));
        Assert.Equal("publish orders/created", Assert.Single(log.All(TraceId)).Method);
    }

    // ExportTraceServiceRequest { resource_spans { resource { attributes { key, value { string_value } } }
    //   scope_spans { spans { trace_id, span_id, parent_span_id, name, start, end, status { code } } } } }
    private static byte[] ProtobufExport(string traceId)
    {
        var span = Concat(
            Bytes(1, Convert.FromHexString(traceId)),
            Bytes(2, Convert.FromHexString("00f067aa0ba902b7")),
            Bytes(3, Encoding.UTF8.GetBytes("vendor=1")),
            Bytes(4, Convert.FromHexString("b7ad6b7169203331")),
            Bytes(5, Encoding.UTF8.GetBytes("publish orders/created")),
            Varint(6, 4),
            Fixed64(7, 1764720000010000000UL),
            Fixed64(8, 1764720000012000000UL),
            Bytes(15, Varint(3, 2)));
        var resource = Bytes(1, Concat(Bytes(1, Encoding.UTF8.GetBytes("service.name")),
            Bytes(2, Bytes(1, Encoding.UTF8.GetBytes("orders")))));
        var resourceSpans = Concat(Bytes(1, resource), Bytes(2, Bytes(2, span)));
        return Bytes(1, resourceSpans);
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    private static byte[] Tag(int field, int wire) => VarintBytes((ulong)((field << 3) | wire));

    private static byte[] Bytes(int field, byte[] value) => Concat(Tag(field, 2), VarintBytes((ulong)value.Length), value);

    private static byte[] Varint(int field, ulong value) => Concat(Tag(field, 0), VarintBytes(value));

    private static byte[] Fixed64(int field, ulong value) => Concat(Tag(field, 1), BitConverter.GetBytes(value));

    private static byte[] VarintBytes(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7f);
            value >>= 7;
            if (value != 0) b |= 0x80;
            bytes.Add(b);
        }
        while (value != 0);
        return [.. bytes];
    }
}
