// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Tracing;

namespace Kuestenlogik.Bowire.Protocol.Otlp;

/// <summary>
/// #1052 — the spans of an OTLP trace export, as trace-log entries: trace id,
/// span id, parent span id, name, the emitting service (<c>service.name</c>),
/// start, duration and status. Reads OTLP/JSON and OTLP/protobuf
/// (<c>ExportTraceServiceRequest</c>); only the fields a timeline needs are
/// decoded, the rest is skipped by wire type.
/// </summary>
public static class OtlpSpanReader
{
    /// <summary>The spans of a JSON export (OTLP/JSON: hex ids, nanoseconds as strings or numbers).</summary>
    public static IReadOnlyList<BowireTraceEntry> FromJson(string json)
    {
        var spans = new List<BowireTraceEntry>();
        if (string.IsNullOrWhiteSpace(json)) return spans;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("resourceSpans", out var resourceSpans) || resourceSpans.ValueKind != JsonValueKind.Array)
            return spans;
        foreach (var resource in resourceSpans.EnumerateArray())
        {
            var service = "unknown";
            if (resource.TryGetProperty("resource", out var res) && res.TryGetProperty("attributes", out var attributes)
                && attributes.ValueKind == JsonValueKind.Array)
            {
                foreach (var attribute in attributes.EnumerateArray())
                {
                    if (attribute.TryGetProperty("key", out var key) && key.GetString() == "service.name"
                        && attribute.TryGetProperty("value", out var value) && value.TryGetProperty("stringValue", out var name))
                    {
                        service = name.GetString() ?? service;
                    }
                }
            }
            if (!resource.TryGetProperty("scopeSpans", out var scopeSpans) || scopeSpans.ValueKind != JsonValueKind.Array) continue;
            foreach (var scope in scopeSpans.EnumerateArray())
            {
                if (!scope.TryGetProperty("spans", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var span in list.EnumerateArray())
                {
                    var traceId = Text(span, "traceId");
                    if (traceId is null) continue;
                    var code = span.TryGetProperty("status", out var status) && status.TryGetProperty("code", out var c)
                        ? (c.ValueKind == JsonValueKind.Number ? c.GetInt32() : c.GetString() == "STATUS_CODE_ERROR" ? 2 : 0)
                        : 0;
                    var entry = Entry(service, traceId, Text(span, "spanId"), Text(span, "parentSpanId"),
                        Text(span, "name") ?? "", Nanos(span, "startTimeUnixNano"), Nanos(span, "endTimeUnixNano"), code);
                    if (entry is not null) spans.Add(entry);
                }
            }
        }
        return spans;
    }

    /// <summary>The spans of a protobuf export (<c>ExportTraceServiceRequest</c>).</summary>
    public static IReadOnlyList<BowireTraceEntry> FromProtobuf(ReadOnlySpan<byte> request)
    {
        var spans = new List<BowireTraceEntry>();
        var reader = new WireReader(request);
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) ReadResourceSpans(reader.Bytes(), spans);
            else reader.Skip(wire);
        }
        return spans;
    }

    private static void ReadResourceSpans(ReadOnlySpan<byte> bytes, List<BowireTraceEntry> spans)
    {
        var service = "unknown";
        var scopes = new List<byte[]>();
        var reader = new WireReader(bytes);
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) service = ServiceName(reader.Bytes()) ?? service;
            else if (field == 2 && wire == 2) scopes.Add(reader.Bytes().ToArray());
            else reader.Skip(wire);
        }
        foreach (var scope in scopes)
        {
            var scopeReader = new WireReader(scope);
            while (scopeReader.Next(out var field, out var wire))
            {
                if (field == 2 && wire == 2)
                {
                    if (ReadSpan(scopeReader.Bytes(), service) is { } entry) spans.Add(entry);
                }
                else scopeReader.Skip(wire);
            }
        }
    }

    private static string? ServiceName(ReadOnlySpan<byte> resource)
    {
        var reader = new WireReader(resource);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 1 || wire != 2)
            {
                reader.Skip(wire);
                continue;
            }
            string? key = null, value = null;
            var kv = new WireReader(reader.Bytes());
            while (kv.Next(out var f, out var w))
            {
                if (f == 1 && w == 2) key = Encoding.UTF8.GetString(kv.Bytes());
                else if (f == 2 && w == 2)
                {
                    var any = new WireReader(kv.Bytes());
                    while (any.Next(out var af, out var aw))
                    {
                        if (af == 1 && aw == 2) value = Encoding.UTF8.GetString(any.Bytes());
                        else any.Skip(aw);
                    }
                }
                else kv.Skip(w);
            }
            if (key == "service.name" && value is not null) return value;
        }
        return null;
    }

    private static BowireTraceEntry? ReadSpan(ReadOnlySpan<byte> bytes, string service)
    {
        string? traceId = null, spanId = null, parentId = null, name = null;
        ulong start = 0, end = 0;
        var code = 0;
        var reader = new WireReader(bytes);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 2): traceId = Convert.ToHexStringLower(reader.Bytes()); break;
                case (2, 2): spanId = Convert.ToHexStringLower(reader.Bytes()); break;
                case (4, 2): parentId = Convert.ToHexStringLower(reader.Bytes()); break;
                case (5, 2): name = Encoding.UTF8.GetString(reader.Bytes()); break;
                case (7, 1): start = reader.Fixed64(); break;
                case (8, 1): end = reader.Fixed64(); break;
                case (15, 2):
                    var status = new WireReader(reader.Bytes());
                    while (status.Next(out var sf, out var sw))
                    {
                        if (sf == 3 && sw == 0) code = (int)status.Varint();
                        else status.Skip(sw);
                    }
                    break;
                default: reader.Skip(wire); break;
            }
        }
        return traceId is null ? null : Entry(service, traceId, spanId, parentId, name ?? "", start, end, code);
    }

    private static BowireTraceEntry? Entry(string service, string traceId, string? spanId, string? parentId, string name,
        ulong startNanos, ulong endNanos, int statusCode)
    {
        // A trace id that is not 32 hex digits, or all zero, names no trace.
        if (!BowireTraceContext.TryParse($"00-{traceId}-0000000000000001-01", out var id, out _)) return null;
        var startMs = (long)(startNanos / 1_000_000);
        var durationMs = endNanos > startNanos ? (long)((endNanos - startNanos) / 1_000_000) : 0;
        return new BowireTraceEntry(0, id,
            string.IsNullOrEmpty(spanId) ? null : BowireTraceContext.NormalizeId(spanId),
            string.IsNullOrEmpty(parentId) ? null : BowireTraceContext.NormalizeId(parentId),
            "span", "otlp", service, name, null, startMs, durationMs,
            statusCode == 2 ? "Error" : "OK", null);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ulong Nanos(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetUInt64(out var n) => n,
            JsonValueKind.String when ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
            _ => 0,
        };
    }

    /// <summary>The protobuf wire format, as far as an OTLP export needs it.</summary>
    private ref struct WireReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public bool Next(out int field, out int wire)
        {
            field = wire = 0;
            if (_pos >= _data.Length) return false;
            var tag = Varint();
            field = (int)(tag >> 3);
            wire = (int)(tag & 7);
            return true;
        }

        public ulong Varint()
        {
            ulong result = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_pos >= _data.Length) throw new InvalidDataException("A protobuf varint runs past the end of the export.");
                var b = _data[_pos++];
                result |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return result;
            }
            throw new InvalidDataException("A protobuf varint is longer than 64 bits.");
        }

        public ReadOnlySpan<byte> Bytes()
        {
            var length = (int)Varint();
            if (length < 0 || _pos + length > _data.Length) throw new InvalidDataException("A protobuf field runs past the end of the export.");
            var slice = _data.Slice(_pos, length);
            _pos += length;
            return slice;
        }

        public ulong Fixed64()
        {
            if (_pos + 8 > _data.Length) throw new InvalidDataException("A protobuf fixed64 runs past the end of the export.");
            var value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_pos, 8));
            _pos += 8;
            return value;
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: _pos += 8; break;
                case 2: Bytes(); break;
                case 5: _pos += 4; break;
                default: throw new InvalidDataException($"Protobuf wire type {wire} is not one an OTLP export uses.");
            }
            if (_pos > _data.Length) throw new InvalidDataException("A protobuf field runs past the end of the export.");
        }
    }
}
