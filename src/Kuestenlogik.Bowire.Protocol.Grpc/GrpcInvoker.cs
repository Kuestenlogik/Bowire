// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Protocol.Grpc;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Executes dynamic gRPC calls using protobuf reflection.
/// Uses raw byte marshalling to avoid FileDescriptor building issues.
/// </summary>
internal sealed class GrpcInvoker : IDisposable
{
    private readonly GrpcChannel _channel;
    // The seam, not the reflection client: a caller-supplied descriptor set
    // serves the same request without a round trip (#653).
    private readonly IGrpcDescriptorSource _reflectionClient;
    private readonly MtlsHandlerOwner? _mtlsOwner;
    private readonly GrpcTransportMode _transportMode;
    private readonly string _serverUrl;
    private readonly MtlsConfig? _mtlsConfig;
    private readonly IConfiguration? _configuration;
    private ConnectInvoker? _connectInvoker;

    public GrpcInvoker(
        string serverUrl,
        IGrpcDescriptorSource reflectionClient,
        MtlsConfig? mtlsConfig = null,
        IConfiguration? configuration = null,
        GrpcTransportMode transportMode = GrpcTransportMode.Native)
    {
        _transportMode = transportMode;
        _serverUrl = serverUrl;
        _mtlsConfig = mtlsConfig;
        _configuration = configuration;
        // When a client cert is supplied via the mTLS auth helper, build a
        // SocketsHttpHandler with the cert attached to SslOptions and route
        // gRPC traffic through it. The handler-owner holds the X509 resources
        // alongside the handler so disposal is centralised. mTLS path stays
        // strict — the user already specified a CA / client cert pair.
        SocketsHttpHandler httpHandler;
        if (mtlsConfig is not null)
        {
            _mtlsOwner = MtlsHandlerOwner.CreateSocketsHttpHandler(mtlsConfig, out var mtlsError);
            if (_mtlsOwner is null)
            {
                throw new InvalidOperationException(mtlsError ?? "mTLS configuration invalid");
            }
            httpHandler = (SocketsHttpHandler)_mtlsOwner.Handler;
        }
        else
        {
            // Non-mTLS path picks up Bowire:TrustLocalhostCert via the shared
            // factory, same as the HttpClient-based plugins.
            httpHandler = BowireHttpClientFactory.CreateSocketsHttpHandler(
                configuration, "grpc", serverUrl);
        }

        // Route channel construction through GrpcChannelBuilder so gRPC-Web
        // mode wraps the inner handler with GrpcWebHandler — both with and
        // without the mTLS SocketsHttpHandler inner.
        _channel = GrpcChannelBuilder.BuildChannel(serverUrl, httpHandler, transportMode);
        _reflectionClient = reflectionClient;
    }

    public async Task<InvokeResult> InvokeUnaryAsync(
        string serviceName, string methodName, List<string> jsonMessages,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var resolved = await ResolveMethodAsync(serviceName, methodName, ct);

        // Connect transport bypasses GrpcChannel entirely — it speaks
        // plain HTTP POST with the Connect envelope. Phase 1 covers
        // unary, Phase 2 adds server-streaming via
        // InvokeStreamingWithFramesAsync, Phase 3 adds client-streaming
        // here on the unary path (the single-response shape fits) and
        // bidi via InvokeStreamingWithFramesAsync.
        if (_transportMode == GrpcTransportMode.Connect)
        {
            if (resolved.ServerStreaming && !resolved.ClientStreaming)
            {
                return new InvokeResult(null, 0,
                    "Connect (Buf) server-streaming runs through InvokeStreamAsync, not the unary path. The workbench routes server-streaming methods there automatically.",
                    []);
            }
            if (resolved.ClientStreaming && resolved.ServerStreaming)
            {
                return new InvokeResult(null, 0,
                    "Connect (Buf) bidi-streaming runs through InvokeStreamAsync, not the unary path. The workbench routes bidi methods there automatically.",
                    []);
            }
            _connectInvoker ??= new ConnectInvoker(_serverUrl, _mtlsConfig, _configuration);
            if (resolved.ClientStreaming)
            {
                // Phase 3 client-streaming — N request frames, single
                // response message. Same return shape as Unary so this
                // composes with the existing workbench renderer.
                return await _connectInvoker.InvokeClientStreamAsync(
                    serviceName, methodName,
                    resolved.InputType, resolved.OutputType,
                    jsonMessages,
                    metadata, ct).ConfigureAwait(false);
            }
            return await _connectInvoker.InvokeUnaryAsync(
                serviceName, methodName,
                resolved.InputType, resolved.OutputType,
                jsonMessages.FirstOrDefault() ?? "{}",
                metadata, ct).ConfigureAwait(false);
        }

        var callOptions = BuildCallOptions(metadata, ct);
        var sw = Stopwatch.StartNew();

        try
        {
            var method = CreateRawMethod(resolved.FullMethodName,
                (resolved.ClientStreaming, resolved.ServerStreaming) switch
                {
                    (false, false) => MethodType.Unary,
                    (false, true) => MethodType.ServerStreaming,
                    (true, false) => MethodType.ClientStreaming,
                    _ => MethodType.DuplexStreaming
                });

            if (!resolved.ClientStreaming && !resolved.ServerStreaming)
            {
                var requestBytes = JsonToProtobuf(jsonMessages.FirstOrDefault() ?? "{}", resolved.InputType);
                var responseBytes = await _channel.CreateCallInvoker()
                    .AsyncUnaryCall(method, null, callOptions, requestBytes);
                sw.Stop();

                // Also flow the raw wire bytes through InvokeResult so the
                // mock-server replay path can re-emit them verbatim without
                // runtime protobuf re-encoding (which Google.Protobuf can't
                // do dynamically from a descriptor alone — no DynamicMessage
                // equivalent in C#).
                return new InvokeResult(
                    Response: FormatResponse(responseBytes, resolved.OutputType),
                    DurationMs: sw.ElapsedMilliseconds,
                    Status: "OK",
                    Metadata: [],
                    ResponseBinary: responseBytes);
            }

            if (resolved.ClientStreaming && !resolved.ServerStreaming)
            {
                using var call = _channel.CreateCallInvoker()
                    .AsyncClientStreamingCall(method, null, callOptions);

                foreach (var json in jsonMessages)
                    await call.RequestStream.WriteAsync(JsonToProtobuf(json, resolved.InputType));

                await call.RequestStream.CompleteAsync();
                var responseBytes = await call.ResponseAsync;
                sw.Stop();

                return new InvokeResult(
                    Response: FormatResponse(responseBytes, resolved.OutputType),
                    DurationMs: sw.ElapsedMilliseconds,
                    Status: "OK",
                    Metadata: [],
                    ResponseBinary: responseBytes);
            }

            return new InvokeResult(null, 0,
                "Use the streaming endpoint for server-streaming and duplex calls.", []);
        }
        catch (RpcException ex)
        {
            sw.Stop();
            // Tag keys with '_trailer:' so downstream consumers (and the
            // Phase-3 mock's stateful matcher) can tell trailers apart from
            // regular response headers — gRPC status-code tracking lives in
            // trailers and we don't want to mistake it for a user metadata
            // entry on replay. Schema stays backward-compatible: consumers
            // that don't care still see the values in the same Metadata dict.
            return new InvokeResult(
                Response: ex.Status.Detail,
                DurationMs: sw.ElapsedMilliseconds,
                Status: ex.StatusCode.ToString(),
                Metadata: ex.Trailers.ToDictionary(e => "_trailer:" + e.Key, e => e.Value));
        }
    }

    /// <summary>
    /// Binary-aware server / duplex streaming invocation. Yields each
    /// received frame as a <see cref="StreamFrame"/> carrying both the
    /// JSON rendering (display + Bowire UI) and the raw protobuf wire
    /// bytes (mock-server replay).
    /// </summary>
    public async IAsyncEnumerable<StreamFrame> InvokeStreamingWithFramesAsync(
        string serviceName, string methodName, List<string> jsonMessages,
        Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var resolved = await ResolveMethodAsync(serviceName, methodName, ct);

        // Connect Phase 2: server-streaming dispatch. Phase 3 adds
        // bidi here too. The Connect path bypasses GrpcChannel — its
        // wire is plain HTTP POST with length-prefixed envelopes
        // (application/connect+proto), not HTTP/2 gRPC frames.
        // Client-only-streaming returns one response message and is
        // routed through the unary path in InvokeUnaryAsync above.
        if (_transportMode == GrpcTransportMode.Connect
            && resolved.ServerStreaming && !resolved.ClientStreaming)
        {
            _connectInvoker ??= new ConnectInvoker(_serverUrl, _mtlsConfig, _configuration);
            await foreach (var frame in _connectInvoker.InvokeServerStreamAsync(
                serviceName, methodName,
                resolved.InputType, resolved.OutputType,
                jsonMessages.FirstOrDefault() ?? "{}",
                metadata, ct).ConfigureAwait(false))
            {
                // #712 - the error rides in StreamFrame.Error now, so the
                // Connect status code survives the conversion. It did not
                // before: ConnectStreamFrame.ErrorCode was computed here and
                // then dropped, because StreamFrame had nowhere to put it.
                // The message still goes through Json, which is what the
                // workbench renders; Binary is null on an error frame, so
                // mock replay does not re-emit the sentinel byte-for-byte.
                yield return ToStreamFrame(frame);
            }
            yield break;
        }
        if (_transportMode == GrpcTransportMode.Connect
            && resolved.ClientStreaming && resolved.ServerStreaming)
        {
            _connectInvoker ??= new ConnectInvoker(_serverUrl, _mtlsConfig, _configuration);
            await foreach (var frame in _connectInvoker.InvokeBidiStreamAsync(
                serviceName, methodName,
                resolved.InputType, resolved.OutputType,
                jsonMessages,
                metadata, ct).ConfigureAwait(false))
            {
                yield return ToStreamFrame(frame);
            }
            yield break;
        }

        var callOptions = BuildCallOptions(metadata, ct);

        var method = CreateRawMethod(resolved.FullMethodName,
            resolved.ClientStreaming ? MethodType.DuplexStreaming : MethodType.ServerStreaming);

        if (!resolved.ClientStreaming && resolved.ServerStreaming)
        {
            var requestBytes = JsonToProtobuf(jsonMessages.FirstOrDefault() ?? "{}", resolved.InputType);
            using var call = _channel.CreateCallInvoker()
                .AsyncServerStreamingCall(method, null, callOptions, requestBytes);

            await foreach (var responseBytes in call.ResponseStream.ReadAllAsync(ct))
                yield return new StreamFrame(
                    Json: FormatResponse(responseBytes, resolved.OutputType),
                    Binary: responseBytes);
        }
        else if (resolved.ClientStreaming && resolved.ServerStreaming)
        {
            using var call = _channel.CreateCallInvoker()
                .AsyncDuplexStreamingCall(method, null, callOptions);

            var sendTask = Task.Run(async () =>
            {
                foreach (var json in jsonMessages)
                    await call.RequestStream.WriteAsync(JsonToProtobuf(json, resolved.InputType));
                await call.RequestStream.CompleteAsync();
            }, ct);

            await foreach (var responseBytes in call.ResponseStream.ReadAllAsync(ct))
                yield return new StreamFrame(
                    Json: FormatResponse(responseBytes, resolved.OutputType),
                    Binary: responseBytes);

            await sendTask;
        }
    }

    private async Task<ResolvedMethod> ResolveMethodAsync(
        string serviceName, string methodName, CancellationToken ct)
    {
        // Descriptors from wherever the caller's configuration points — the
        // server's reflection service, or a set they supplied (#653).
        //
        // A server without the reflection service answers Unimplemented, and
        // that message — "Service is unimplemented" — reads as though the
        // *called* service were missing. It is the single most common way to
        // arrive here and it pointed the reader at the wrong thing, so it is
        // translated into the one sentence that helps.
        List<FileDescriptorProto> fileDescProtos;
        try
        {
            fileDescProtos = await _reflectionClient.ResolveAllDescriptorsAsync(serviceName, ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            throw new InvalidOperationException(
                $"No descriptors for '{serviceName}'. The server does not offer gRPC Server Reflection "
                + "(commonly disabled in production), and no descriptor set describes the service. "
                + "Upload or pass one built with `protoc --descriptor_set_out=api.protoset --include_imports`.", ex);
        }

        if (fileDescProtos.Count == 0)
        {
            // The old wording blamed reflection and named an internal concept,
            // which left the one person who could fix it — whoever knows the
            // server has reflection off — with nothing to act on.
            throw new InvalidOperationException(
                $"No descriptors for '{serviceName}'. The server did not answer gRPC Server Reflection "
                + "(commonly disabled in production), and no descriptor set describes the service. "
                + "Upload or pass one built with `protoc --descriptor_set_out=api.protoset --include_imports`.");
        }

        // Build FileDescriptors with proper dependency resolution
        var failures = new List<string>();
        var fileDescriptors = BuildFileDescriptors(fileDescProtos, failures);

        if (fileDescriptors.Count == 0)
            throw new InvalidOperationException(
                $"Failed to build FileDescriptors. Proto count: {fileDescProtos.Count}, " +
                $"names: [{string.Join(", ", fileDescProtos.Select(p => p.Name))}]");

        // Find service
        ServiceDescriptor? svcDesc = null;
        foreach (var fd in fileDescriptors)
        {
            svcDesc = fd.Services.FirstOrDefault(s => s.FullName == serviceName);
            if (svcDesc is not null) break;
        }

        if (svcDesc is null)
        {
            var allServices = fileDescriptors
                .SelectMany(fd => fd.Services)
                .Select(s => s.FullName);
            // #1068 — a file the server sent but that could not be built is
            // the likelier reason than a wrong name; say so.
            throw new InvalidOperationException(failures.Count > 0
                ? $"Service '{serviceName}' not found: the server's descriptors could not all be built ({string.Join("; ", failures)}). Available: [{string.Join(", ", allServices)}]"
                : $"Service '{serviceName}' not found. Available: [{string.Join(", ", allServices)}]");
        }

        // Find method
        var methodDesc = svcDesc.Methods.FirstOrDefault(m => m.Name == methodName)
            ?? throw new InvalidOperationException(
                $"Method '{methodName}' not found. Available: [{string.Join(", ", svcDesc.Methods.Select(m => m.Name))}]");

        var inputType = methodDesc.InputType
            ?? throw new InvalidOperationException(
                $"InputType is null for {serviceName}/{methodName}");
        var outputType = methodDesc.OutputType
            ?? throw new InvalidOperationException(
                $"OutputType is null for {serviceName}/{methodName}");

        return new ResolvedMethod(
            $"/{serviceName}/{methodName}",
            inputType, outputType,
            methodDesc.IsClientStreaming, methodDesc.IsServerStreaming);
    }

    internal static List<FileDescriptor> BuildFileDescriptors(
        List<FileDescriptorProto> protos, List<string>? failures = null)
    {
        // #1068 — what a reflection service other than protoc's sends
        // (relative names, no dependencies, renamed well-known files) is
        // brought into protoc's shape first.
        protos = GrpcDescriptorRepair.Repair(protos);

        // Fast path: try building everything in one shot. Google.Protobuf
        // resolves cross-references between bytes in the same call, so when
        // reflection delivered all transitive dependencies (the common case)
        // we can skip the per-file dance entirely. We prepend the seeded
        // well-known types' serialized data so non-trivial deps like
        // google/api/annotations.proto are also available.
        try
        {
            var allBytes = new List<ByteString>();
            var sent = new HashSet<string>(protos.Select(p => p.Name), StringComparer.Ordinal);
            foreach (var seed in WellKnownDescriptorBytes(sent))
                allBytes.Add(seed);
            // Topological sort guarantees deps come before dependents in the
            // byte list, which gives BuildFromByteStrings the best chance.
            var sortedForBatch = TopologicalSort(protos);
            foreach (var proto in sortedForBatch)
                allBytes.Add(ByteString.CopyFrom(proto.ToByteArray()));

            var batch = FileDescriptor.BuildFromByteStrings(allBytes);
            // Filter to only the files that were in the input — the seeds are
            // implementation detail and shouldn't show up as discoverable services.
            var inputNames = new HashSet<string>(protos.Select(p => p.Name), StringComparer.Ordinal);
            var filtered = batch.Where(fd => inputNames.Contains(fd.Name)).ToList();
            if (filtered.Count == protos.Count)
                return filtered;
            // Fall through to the per-file builder if the batch was incomplete.
        }
        catch
        {
            // Batch build failed — fall through to the per-file builder
        }

        // Slow path: build descriptors one at a time in dependency order.
        // For each proto, resolve its dependencies from already-built descriptors
        // or from well-known types in the protobuf runtime.
        var sorted = TopologicalSort(protos);
        var built = new Dictionary<string, FileDescriptor>();
        var result = new List<FileDescriptor>();

        // Seed with well-known types (google/protobuf/*.proto)
        SeedWellKnownTypes(built);

        foreach (var proto in sorted)
        {
            if (built.ContainsKey(proto.Name))
                continue;

            // Resolve dependencies
            var deps = new List<FileDescriptor>();
            var missingDeps = false;
            foreach (var depName in proto.Dependency)
            {
                if (built.TryGetValue(depName, out var dep))
                    deps.Add(dep);
                else
                    missingDeps = true;
            }

            // When deps can't be resolved (e.g. google/api/annotations.proto for
            // transcoded gRPC services), strip the import list + custom options
            // and try to build a "schema-only" descriptor. This loses any custom
            // option annotations at the runtime descriptor level, but Bowire only
            // needs the message/service/method shape for unary invocation — the
            // HTTP rules live separately on BowireMethodInfo.HttpMethod/HttpPath.
            if (missingDeps)
            {
                try
                {
                    var schemaOnly = proto.Clone();
                    schemaOnly.Dependency.Clear();
                    schemaOnly.Options = null;
                    foreach (var svc in schemaOnly.Service)
                    {
                        svc.Options = null;
                        foreach (var m in svc.Method) m.Options = null;
                    }
                    var fdStripped = FileDescriptor.BuildFromByteStrings(
                        [ByteString.CopyFrom(schemaOnly.ToByteArray())]);
                    if (fdStripped.Count > 0)
                    {
                        var stripped = fdStripped[^1];
                        built[proto.Name] = stripped;
                        result.Add(stripped);
                    }
                }
                catch (Exception ex)
                {
                    // Even the stripped form failed — give up on this proto
                    failures?.Add($"{proto.Name}: {ex.Message}");
                }
                continue;
            }

            try
            {
                IReadOnlyList<FileDescriptor> fd;
                if (deps.Count == 0)
                {
                    fd = FileDescriptor.BuildFromByteStrings(
                        [ByteString.CopyFrom(proto.ToByteArray())]);
                }
                else
                {
                    // BuildFromByteStrings takes no FileDescriptor
                    // dependencies, only bytes — so hand it the imports'
                    // bytes (transitively, imports first) with this file
                    // last. Its descriptor is the last one built.
                    var withImports = WithDependencies(deps)
                        .Select(d => d.SerializedData)
                        .Append(ByteString.CopyFrom(proto.ToByteArray()))
                        .ToList();
                    try
                    {
                        fd = FileDescriptor.BuildFromByteStrings(withImports);
                    }
                    catch
                    {
                        // Last resort: the shape without the imports.
                        var clone = proto.Clone();
                        clone.Dependency.Clear();
                        try
                        {
                            fd = FileDescriptor.BuildFromByteStrings(
                                [ByteString.CopyFrom(clone.ToByteArray())]);
                        }
                        catch (Exception ex)
                        {
                            failures?.Add($"{proto.Name}: {ex.Message}");
                            continue;
                        }
                    }
                }

                if (fd.Count > 0)
                {
                    // Take the last descriptor (our proto, deps come first)
                    var ourFd = fd[^1];
                    built[proto.Name] = ourFd;
                    result.Add(ourFd);
                }
            }
            catch (Exception ex)
            {
                // Skip this descriptor if building fails
                failures?.Add($"{proto.Name}: {ex.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the SerializedData for every file descriptor that gRPC reflection
    /// is unlikely to ship in its FileDescriptorResponse but that user protos
    /// can transitively depend on (well-known types + Google.Api annotations).
    /// Used to prepend these bytes to a single BuildFromByteStrings batch so
    /// the runtime can resolve cross-references.
    /// </summary>
    private static IEnumerable<ByteString> WellKnownDescriptorBytes(HashSet<string> sent)
    {
        FileDescriptor[] all =
        [
            Google.Protobuf.WellKnownTypes.Any.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Duration.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Empty.Descriptor.File,
            Google.Protobuf.WellKnownTypes.FieldMask.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Struct.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Timestamp.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Value.Descriptor.File,
            Google.Api.AnnotationsReflection.Descriptor,
            Google.Api.HttpReflection.Descriptor,
        ];
        // A file the server sent itself must not be in the batch twice —
        // reflection ships google/protobuf/empty.proto along with a service
        // that imports it, and BuildFromByteStrings refuses a duplicate name.
        // Struct and Value share struct.proto, and annotations.proto imports
        // descriptor.proto, so the seeds go through the same closure.
        foreach (var fd in WithDependencies(all))
        {
            if (sent.Contains(fd.Name)) continue;
            // SerializedData is the proto bytes the descriptor was built from
            yield return fd.SerializedData;
        }
    }

    /// <summary>
    /// <paramref name="roots"/> and everything they import, each once,
    /// imports before importers — the order BuildFromByteStrings needs.
    /// </summary>
    internal static List<FileDescriptor> WithDependencies(IEnumerable<FileDescriptor> roots)
    {
        var ordered = new List<FileDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(FileDescriptor fd)
        {
            if (!seen.Add(fd.Name)) return;
            foreach (var dep in fd.Dependencies) Visit(dep);
            ordered.Add(fd);
        }
        foreach (var root in roots) Visit(root);
        return ordered;
    }

    private static void SeedWellKnownTypes(Dictionary<string, FileDescriptor> built)
    {
        FileDescriptor[] wellKnown =
        [
            Google.Protobuf.WellKnownTypes.Any.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Duration.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Empty.Descriptor.File,
            Google.Protobuf.WellKnownTypes.FieldMask.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Struct.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Timestamp.Descriptor.File,
            Google.Protobuf.WellKnownTypes.Value.Descriptor.File,
            // google.api.* — used by HTTP transcoding annotations
            // (google/api/annotations.proto, google/api/http.proto)
            Google.Api.AnnotationsReflection.Descriptor,
            Google.Api.HttpReflection.Descriptor,
        ];

        foreach (var fd in wellKnown)
            built.TryAdd(fd.Name, fd);
    }

    private static List<FileDescriptorProto> TopologicalSort(List<FileDescriptorProto> protos)
    {
        var byName = protos.ToDictionary(p => p.Name);
        var visited = new HashSet<string>();
        var result = new List<FileDescriptorProto>();

        foreach (var proto in protos)
            Visit(proto, byName, visited, result);

        return result;
    }

    private static void Visit(
        FileDescriptorProto proto,
        Dictionary<string, FileDescriptorProto> byName,
        HashSet<string> visited,
        List<FileDescriptorProto> result)
    {
        if (!visited.Add(proto.Name)) return;

        foreach (var dep in proto.Dependency)
        {
            if (byName.TryGetValue(dep, out var depProto))
                Visit(depProto, byName, visited, result);
        }

        result.Add(proto);
    }

    /// <summary>
    /// Encode JSON to protobuf wire format using field descriptors.
    /// Works without generated C# classes.
    /// </summary>
    private static byte[] JsonToProtobuf(string json, MessageDescriptor descriptor)
    {
        using var doc = JsonDocument.Parse(json);
        using var ms = new MemoryStream();
        using var cos = new CodedOutputStream(ms);
        WriteMessage(cos, doc.RootElement, descriptor);
        cos.Flush();
        return ms.ToArray();
    }

    private static void WriteMessage(CodedOutputStream cos, JsonElement element, MessageDescriptor descriptor)
    {
        if (element.ValueKind != JsonValueKind.Object) return;

        foreach (var prop in element.EnumerateObject())
        {
            // Find field by JSON name (camelCase) or proto name (snake_case)
            var field = descriptor.FindFieldByName(prop.Name)
                ?? descriptor.Fields.InFieldNumberOrder()
                    .FirstOrDefault(f => string.Equals(f.JsonName, prop.Name, StringComparison.OrdinalIgnoreCase));

            if (field is null) continue;

            // A map is a JSON object here and repeated key/value entries on
            // the wire; as a plain field its object was read as one entry
            // message (#895).
            if (field.IsMap)
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                    WriteMapField(cos, field, prop.Value);
            }
            else if (field.IsRepeated && prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.Value.EnumerateArray())
                    WriteField(cos, field, item);
            }
            else
            {
                WriteField(cos, field, prop.Value);
            }
        }
    }

    private static void WriteMapField(CodedOutputStream cos, FieldDescriptor field, JsonElement map)
    {
        var keyField = field.MessageType.FindFieldByNumber(1);
        var valueField = field.MessageType.FindFieldByNumber(2);
        foreach (var entry in map.EnumerateObject())
        {
            using var ms = new MemoryStream();
            using (var entryCos = new CodedOutputStream(ms, leaveOpen: true))
            {
                // The key arrives as the property name; WriteField reads
                // integers from strings, bools need their JSON literal.
                var key = keyField.FieldType == FieldType.Bool
                    ? JsonSerializer.SerializeToElement(entry.Name == "true")
                    : JsonSerializer.SerializeToElement(entry.Name);
                WriteField(entryCos, keyField, key);
                WriteField(entryCos, valueField, entry.Value);
            }
            cos.WriteTag(field.FieldNumber, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(ms.ToArray()));
        }
    }

    private static void WriteField(CodedOutputStream cos, FieldDescriptor field, JsonElement value)
    {
        var tag = WireFormat.MakeTag(field.FieldNumber, GetWireType(field));

        switch (field.FieldType)
        {
            case FieldType.String:
                cos.WriteTag(tag);
                cos.WriteString(value.GetString() ?? "");
                break;
            case FieldType.Int32:
                cos.WriteTag(tag);
                cos.WriteInt32(JsonInteger<int>(value));
                break;
            case FieldType.Int64:
                cos.WriteTag(tag);
                cos.WriteInt64(JsonInteger<long>(value));
                break;
            // sint* are zigzag-encoded on the wire; a plain varint reaches
            // the server as a different number (#890).
            case FieldType.SInt32:
                cos.WriteTag(tag);
                cos.WriteSInt32(JsonInteger<int>(value));
                break;
            case FieldType.SInt64:
                cos.WriteTag(tag);
                cos.WriteSInt64(JsonInteger<long>(value));
                break;
            case FieldType.UInt32:
                cos.WriteTag(tag);
                cos.WriteUInt32(JsonInteger<uint>(value));
                break;
            case FieldType.UInt64:
                cos.WriteTag(tag);
                cos.WriteUInt64(JsonInteger<ulong>(value));
                break;
            // Fixed-width integers had no case and were dropped from the
            // request without a word (#891).
            case FieldType.Fixed32:
                cos.WriteTag(tag);
                cos.WriteFixed32(JsonInteger<uint>(value));
                break;
            case FieldType.Fixed64:
                cos.WriteTag(tag);
                cos.WriteFixed64(JsonInteger<ulong>(value));
                break;
            case FieldType.SFixed32:
                cos.WriteTag(tag);
                cos.WriteSFixed32(JsonInteger<int>(value));
                break;
            case FieldType.SFixed64:
                cos.WriteTag(tag);
                cos.WriteSFixed64(JsonInteger<long>(value));
                break;
            case FieldType.Double:
                cos.WriteTag(tag);
                cos.WriteDouble(value.TryGetDouble(out var d) ? d : 0);
                break;
            case FieldType.Float:
                cos.WriteTag(tag);
                cos.WriteFloat(value.TryGetSingle(out var f) ? f : 0);
                break;
            case FieldType.Bool:
                cos.WriteTag(tag);
                cos.WriteBool(value.ValueKind == JsonValueKind.True);
                break;
            case FieldType.Bytes:
                cos.WriteTag(tag);
                cos.WriteBytes(ByteString.CopyFrom(Convert.FromBase64String(value.GetString() ?? "")));
                break;
            case FieldType.Enum:
                cos.WriteTag(tag);
                if (value.ValueKind == JsonValueKind.Number)
                    cos.WriteEnum(value.GetInt32());
                else
                {
                    var enumVal = field.EnumType.FindValueByName(value.GetString() ?? "");
                    cos.WriteEnum(enumVal?.Number ?? 0);
                }
                break;
            case FieldType.Message:
                if (field.MessageType is not null && value.ValueKind == JsonValueKind.Object)
                {
                    var subBytes = JsonToProtobuf(value.GetRawText(), field.MessageType);
                    cos.WriteTag(tag);
                    cos.WriteBytes(ByteString.CopyFrom(subBytes));
                }
                break;
        }
    }

    private static WireFormat.WireType GetWireType(FieldDescriptor field) => field.FieldType switch
    {
        FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => WireFormat.WireType.Fixed64,
        FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => WireFormat.WireType.Fixed32,
        FieldType.String or FieldType.Bytes or FieldType.Message => WireFormat.WireType.LengthDelimited,
        _ => WireFormat.WireType.Varint
    };

    /// <summary>
    /// An integer field's value from a JSON number or a JSON string. proto3
    /// JSON writes 64-bit integers as strings and accepts the string form for
    /// every integer type; JsonElement.TryGetInt64 throws on a string (#894).
    /// A value that is neither, or out of range, gives zero as before.
    /// </summary>
    private static T JsonInteger<T>(JsonElement value) where T : IBinaryInteger<T>
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null,
        };
        return T.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : T.Zero;
    }

    /// <summary>
    /// Decode protobuf wire format to JSON using field descriptors.
    /// </summary>
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private static string ProtobufToJson(byte[] data, MessageDescriptor descriptor)
    {
        using var cis = new CodedInputStream(data);
        var result = ReadMessage(cis, descriptor);
        return System.Text.Json.JsonSerializer.Serialize(result, IndentedJsonOptions);
    }

    private static Dictionary<string, object?> ReadMessage(CodedInputStream cis, MessageDescriptor descriptor)
    {
        var result = new Dictionary<string, object?>();
        var repeatedFields = new Dictionary<string, List<object?>>();
        var mapFields = new Dictionary<string, Dictionary<string, object?>>();

        while (!cis.IsAtEnd)
        {
            var tag = cis.ReadTag();
            if (tag == 0) break;

            var fieldNumber = WireFormat.GetTagFieldNumber(tag);
            var wireType = WireFormat.GetTagWireType(tag);
            var field = descriptor.FindFieldByNumber(fieldNumber);

            if (field is null)
            {
                cis.SkipLastField();
                continue;
            }

            var jsonName = field.JsonName;

            // A map entry becomes a property of one JSON object, as proto3
            // JSON writes maps, not an element of a {key, value} list (#895).
            if (field.IsMap)
            {
                if (!mapFields.TryGetValue(jsonName, out var map))
                {
                    map = [];
                    mapFields[jsonName] = map;
                }
                var (key, value) = ReadMapEntry(cis, field);
                map[key] = value;
            }
            else if (field.IsRepeated)
            {
                if (!repeatedFields.TryGetValue(jsonName, out var list))
                {
                    list = [];
                    repeatedFields[jsonName] = list;
                }
                // proto3 packs repeated scalars by default: one length-delimited
                // record holding the elements back to back (#889). Unpacked
                // elements stay accepted, as the spec requires of a parser.
                if (wireType == WireFormat.WireType.LengthDelimited && IsPackable(field))
                    ReadPacked(cis, field, list);
                else
                    list.Add(ReadFieldValue(cis, field, wireType));
            }
            else
            {
                result[jsonName] = ReadFieldValue(cis, field, wireType);
            }
        }

        foreach (var (key, list) in repeatedFields)
            result[key] = list;
        foreach (var (key, map) in mapFields)
            result[key] = map;

        return result;
    }

    private static (string Key, object? Value) ReadMapEntry(CodedInputStream cis, FieldDescriptor field)
    {
        var keyField = field.MessageType.FindFieldByNumber(1);
        var valueField = field.MessageType.FindFieldByNumber(2);
        // A writer may leave a default key or value out of the entry.
        var key = DefaultValue(keyField);
        var value = DefaultValue(valueField);

        var bytes = cis.ReadBytes().ToByteArray();
        using var entry = new CodedInputStream(bytes);
        while (!entry.IsAtEnd)
        {
            var tag = entry.ReadTag();
            if (tag == 0) break;
            var wireType = WireFormat.GetTagWireType(tag);
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: key = ReadFieldValue(entry, keyField, wireType); break;
                case 2: value = ReadFieldValue(entry, valueField, wireType); break;
                default: entry.SkipLastField(); break;
            }
        }

        var keyText = key switch
        {
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => key as string ?? "",
        };
        return (keyText, value);
    }

    private static object? DefaultValue(FieldDescriptor field) => field.FieldType switch
    {
        FieldType.String or FieldType.Bytes => "",
        FieldType.Bool => false,
        FieldType.Enum => (object?)field.EnumType.FindValueByNumber(0)?.Name ?? 0,
        FieldType.Message => new Dictionary<string, object?>(),
        _ => 0,
    };

    private static bool IsPackable(FieldDescriptor field)
        => field.FieldType is not (FieldType.String or FieldType.Bytes or FieldType.Message or FieldType.Group);

    private static void ReadPacked(CodedInputStream cis, FieldDescriptor field, List<object?> list)
    {
        var bytes = cis.ReadBytes().ToByteArray();
        using var packed = new CodedInputStream(bytes);
        var elementWireType = GetWireType(field);
        while (!packed.IsAtEnd)
            list.Add(ReadFieldValue(packed, field, elementWireType));
    }

    private static object? ReadFieldValue(CodedInputStream cis, FieldDescriptor field, WireFormat.WireType wireType)
    {
        return field.FieldType switch
        {
            FieldType.String => cis.ReadString(),
            FieldType.Int32 => cis.ReadInt32(),
            FieldType.Int64 => cis.ReadInt64(),
            // Zigzag-decoded, the counterpart of WriteField (#890).
            FieldType.SInt32 => cis.ReadSInt32(),
            FieldType.SInt64 => cis.ReadSInt64(),
            FieldType.UInt32 => cis.ReadUInt32(),
            FieldType.UInt64 => cis.ReadUInt64(),
            // Without these the value was skipped and shown as null (#891).
            FieldType.Fixed32 => cis.ReadFixed32(),
            FieldType.Fixed64 => cis.ReadFixed64(),
            FieldType.SFixed32 => cis.ReadSFixed32(),
            FieldType.SFixed64 => cis.ReadSFixed64(),
            FieldType.Double => cis.ReadDouble(),
            FieldType.Float => cis.ReadFloat(),
            FieldType.Bool => cis.ReadBool(),
            FieldType.Enum => ResolveEnumName(cis, field),
            FieldType.Bytes => Convert.ToBase64String(cis.ReadBytes().ToByteArray()),
            FieldType.Message when field.MessageType is not null =>
                ReadSubMessage(cis, field.MessageType),
            _ => SkipAndReturnNull(cis)
        };
    }

    private static string ResolveEnumName(CodedInputStream cis, FieldDescriptor field)
    {
        var num = cis.ReadEnum();
        return field.EnumType.FindValueByNumber(num)?.Name ?? num.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, object?> ReadSubMessage(CodedInputStream cis, MessageDescriptor descriptor)
    {
        var bytes = cis.ReadBytes().ToByteArray();
        using var subStream = new CodedInputStream(bytes);
        return ReadMessage(subStream, descriptor);
    }

    private static object? SkipAndReturnNull(CodedInputStream cis) { cis.SkipLastField(); return null; }

    /// <summary>
    /// A Connect frame in the shape the core streaming contract uses (#712).
    /// </summary>
    /// <remarks>
    /// The interesting half is the error. ConnectInvoker has always worked
    /// out a Connect status code for a failed stream — and this conversion
    /// threw it away, because <see cref="StreamFrame"/> had nowhere to put
    /// it. The code reached nothing and nothing read it. Now it travels as
    /// <see cref="StreamError.Code"/>, and the browser can say a stream
    /// ended rather than reporting the run as OK.
    /// </remarks>
    private static StreamFrame ToStreamFrame(ConnectStreamFrame frame)
        => frame.ErrorCode is null
            ? new StreamFrame(frame.Json, frame.Binary)
            : new StreamFrame(frame.Json, frame.Binary)
            {
                // The peer refused or failed the call and said so in its own
                // vocabulary; `server` is the kind for that, and the Connect
                // code goes along verbatim rather than being mapped onto a
                // word that would lose it.
                Error = new StreamError(
                    BowireStreamErrorKinds.Server,
                    string.IsNullOrWhiteSpace(frame.Json) ? frame.ErrorCode : frame.Json,
                    frame.ErrorCode),
            };

    private static string FormatResponse(byte[] data, MessageDescriptor descriptor)
        => ProtobufToJson(data, descriptor);

    /// <summary>
    /// Public accessor for FormatResponse, used by GrpcBowireChannel.
    /// </summary>
    internal static string FormatResponsePublic(byte[] data, MessageDescriptor descriptor)
        => ProtobufToJson(data, descriptor);

    /// <summary>
    /// Public accessor for JsonToProtobuf, used by GrpcBowireChannel.
    /// </summary>
    internal static byte[] JsonToProtobufPublic(string json, MessageDescriptor descriptor)
        => JsonToProtobuf(json, descriptor);

    /// <summary>
    /// Public accessor for BuildFileDescriptors, used by GrpcBowireChannel.
    /// </summary>
    internal static List<FileDescriptor> BuildFileDescriptorsPublic(
        List<FileDescriptorProto> protos)
        => BuildFileDescriptors(protos);

    private static Method<byte[], byte[]> CreateRawMethod(
        string fullName, MethodType type)
    {
        var parts = fullName.TrimStart('/').Split('/');
        return new Method<byte[], byte[]>(
            type, parts[0], parts[1],
            Marshallers.Create(
                serializer: static data => data,
                deserializer: static data => data),
            Marshallers.Create(
                serializer: static data => data,
                deserializer: static data => data));
    }

    /// <summary>
    /// The call's options: the metadata's wire headers, and #1169 the call's
    /// deadline from the pipeline (<see cref="BowireMetadataKeys.Deadline"/>),
    /// which the client sends as <c>grpc-timeout</c>.
    /// </summary>
    internal static CallOptions BuildCallOptions(
        Dictionary<string, string>? metadata, CancellationToken ct)
    {
        var headers = new Metadata();
        if (metadata is not null)
        {
            foreach (var (key, value) in BowireMetadataKeys.WireHeaders(metadata))
                headers.Add(key, value);
        }
        return new CallOptions(headers: headers, deadline: BowireMetadataKeys.ReadDeadline(metadata), cancellationToken: ct);
    }

    public void Dispose()
    {
        _channel.Dispose();
        _connectInvoker?.Dispose();
        _mtlsOwner?.Dispose();
    }

    private sealed record ResolvedMethod(
        string FullMethodName,
        MessageDescriptor InputType,
        MessageDescriptor OutputType,
        bool ClientStreaming,
        bool ServerStreaming);
}
