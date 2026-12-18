// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Api;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Reflection.V1Alpha;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Protocol.Grpc;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Queries gRPC Server Reflection to discover services, methods, and message schemas.
/// </summary>
// Implements IGrpcDescriptorSource with the signature it already had (#653):
// asking the server is one way to obtain descriptors, and until a caller
// could supply their own it was the only one.
internal sealed class GrpcReflectionClient : IGrpcDescriptorSource
{
    private readonly GrpcChannel _channel;
    private readonly ServerReflection.ServerReflectionClient _client;
    private readonly bool _showInternalServices;
    private readonly MtlsHandlerOwner? _mtlsOwner;

    // Shared with GrpcDescriptorSetSource: a descriptor set built with
    // --include_imports carries these too, and showInternalServices must mean
    // the same thing whichever source answered.
    internal static readonly HashSet<string> InternalServices =
    [
        "grpc.reflection.v1alpha.ServerReflection",
        "grpc.reflection.v1.ServerReflection",
        "grpc.health.v1.Health",
        "grpc.channelz.v1.Channelz"
    ];

    /// <summary>
    /// Whether <paramref name="fullName"/> is a service of the server's plumbing
    /// rather than its API: reflection, health, channelz, and Bowire's own
    /// services (<c>bowire.invoke.v1</c>, <c>bowire.control.v1</c>: a package
    /// <c>bowire.&lt;name&gt;.v&lt;n&gt;</c>). A host that
    /// embeds Bowire lists those in its reflection, but maps them under Bowire's
    /// path (<c>/bowire</c>), so a call at the path reflection names answers
    /// Unimplemented.
    /// </summary>
    internal static bool IsInternalService(string fullName)
        => InternalServices.Contains(fullName) || s_bowirePackage.IsMatch(fullName);

    private static readonly System.Text.RegularExpressions.Regex s_bowirePackage =
        new(@"^bowire\.[a-z0-9]+\.v[0-9]+\.[^.]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Extension registry that knows about the <c>google.api.http</c> custom
    /// option. Without this, Google.Protobuf C# stores extension bytes as
    /// unknown fields and <c>GetExtension(...)</c> returns null. Cached as a
    /// shared parser instance for the whole client.
    /// </summary>
    private static readonly MessageParser<FileDescriptorProto> DescriptorParser =
        FileDescriptorProto.Parser.WithExtensionRegistry(new ExtensionRegistry
        {
            AnnotationsExtensions.Http
        });

    public GrpcReflectionClient(
        string serverUrl,
        bool showInternalServices,
        MtlsConfig? mtlsConfig = null,
        IConfiguration? configuration = null,
        GrpcTransportMode transportMode = GrpcTransportMode.Native)
    {
        _showInternalServices = showInternalServices;

        SocketsHttpHandler httpHandler;
        if (mtlsConfig is not null)
        {
            // mTLS path stays on its dedicated handler-owner — that already
            // installs cert presentation + chain validation against the
            // client/CA pair the user configured, so localhost-cert
            // relaxation would be both redundant and confusing.
            _mtlsOwner = MtlsHandlerOwner.CreateSocketsHttpHandler(mtlsConfig, out var mtlsError);
            if (_mtlsOwner is null)
            {
                throw new InvalidOperationException(mtlsError ?? "mTLS configuration invalid");
            }
            httpHandler = (SocketsHttpHandler)_mtlsOwner.Handler;
        }
        else
        {
            // Non-mTLS path picks up the same Bowire:TrustLocalhostCert
            // opt-in the HttpClient-based plugins use. Configuration null
            // (test paths) yields a vanilla handler with no relaxation.
            httpHandler = BowireHttpClientFactory.CreateSocketsHttpHandler(
                configuration, "grpc", serverUrl);
        }

        // Route through GrpcChannelBuilder so gRPC-Web mode wraps the inner
        // handler with GrpcWebHandler. Server-reflection over gRPC-Web is
        // uncommon — most gRPC-Web deployments don't expose reflection —
        // but when they do, the same plumbing works.
        _channel = GrpcChannelBuilder.BuildChannel(serverUrl, httpHandler, transportMode);
        _client = new ServerReflection.ServerReflectionClient(_channel);
    }

    /// <summary>
    /// Lists all gRPC services available on the server via reflection.
    /// </summary>
    /// <remarks>
    /// A server with no reflection service answers <c>Unimplemented</c>, and
    /// that is not a failure of this call — it is the answer. Returning an
    /// empty list says so. It used to escape as a raw
    /// <c>Status(StatusCode="Unimplemented", Detail="Service is
    /// unimplemented.")</c>, which reads as though the service the caller
    /// asked about were missing, and reached the operator through every
    /// discovery surface at once: `bowire list` printed it instead of a
    /// diagnosis, the security scanner recorded the target as UNREACHABLE
    /// rather than as a hardened server, and the workbench sidebar showed an
    /// error where "nothing discovered" was the truth.
    /// <para>
    /// Only <c>Unimplemented</c>. Every other status still throws: a refused
    /// connection or an expired certificate is a failure to reach the server,
    /// and reporting those as "no services" would call a broken target clean.
    /// </para>
    /// </remarks>
    public async Task<List<BowireServiceInfo>> ListServicesAsync(CancellationToken ct = default)
    {
        var services = new List<BowireServiceInfo>();

        try
        {
            using var call = _client.ServerReflectionInfo(cancellationToken: ct);

            await SendAsync(call, new ServerReflectionRequest
            {
                ListServices = ""
            }, ct);

            await foreach (var response in call.ResponseStream.ReadAllAsync(ct))
            {
                if (response.ListServicesResponse is null)
                    continue;

                foreach (var svc in response.ListServicesResponse.Service)
                {
                    if (!_showInternalServices && IsInternalService(svc.Name))
                        continue;

                    var serviceInfo = await GetServiceInfoAsync(svc.Name, ct);
                    if (serviceInfo is not null)
                        services.Add(serviceInfo);
                }
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            return [];
        }

        return services.OrderBy(s => s.Name).ToList();
    }

    /// <summary>
    /// Gets detailed service information including methods and message schemas.
    /// </summary>
    private async Task<BowireServiceInfo?> GetServiceInfoAsync(string serviceName, CancellationToken ct)
    {
        using var call = _client.ServerReflectionInfo(cancellationToken: ct);

        await SendAsync(call, new ServerReflectionRequest
        {
            FileContainingSymbol = serviceName
        }, ct);

        var fileDescriptors = new List<FileDescriptorProto>();

        await foreach (var response in call.ResponseStream.ReadAllAsync(ct))
        {
            if (response.FileDescriptorResponse is null)
                continue;

            fileDescriptors.AddRange(
                response.FileDescriptorResponse.FileDescriptorProto
                    .Select(bytes => DescriptorParser.ParseFrom(bytes)));
        }

        return BuildServiceInfo(serviceName, fileDescriptors);
    }

    /// <summary>
    /// Gets file descriptors for a service (used by the invoker to build dynamic messages).
    /// </summary>
    public async Task<List<FileDescriptorProto>> GetFileDescriptorsAsync(
        string serviceName, CancellationToken ct = default)
    {
        using var call = _client.ServerReflectionInfo(cancellationToken: ct);

        await SendAsync(call, new ServerReflectionRequest
        {
            FileContainingSymbol = serviceName
        }, ct);

        var fileDescriptors = new List<FileDescriptorProto>();

        await foreach (var response in call.ResponseStream.ReadAllAsync(ct))
        {
            if (response.FileDescriptorResponse is null)
                continue;

            fileDescriptors.AddRange(
                response.FileDescriptorResponse.FileDescriptorProto
                    .Select(bytes => DescriptorParser.ParseFrom(bytes)));
        }

        return fileDescriptors;
    }

    /// <summary>
    /// Writes the one request a reflection call carries and closes the
    /// request stream.
    /// </summary>
    /// <remarks>
    /// A server without the reflection service answers <c>Unimplemented</c>
    /// at once, and it can do so while the request is still being written.
    /// The write then fails with <c>Cancelled</c> from the HTTP/2 stream the
    /// server already closed, and that status says nothing true: the caller
    /// cancelled nothing, and the server's answer was a clear one. So when
    /// sending fails and the caller has not cancelled, the response is read:
    /// it carries the server's own status, and that is what is thrown. Seen
    /// in 2 of 400 calls under load.
    /// </remarks>
    internal static async Task SendAsync(
        AsyncDuplexStreamingCall<ServerReflectionRequest, ServerReflectionResponse> call,
        ServerReflectionRequest request, CancellationToken ct)
    {
        try
        {
            await call.RequestStream.WriteAsync(request, ct);
            await call.RequestStream.CompleteAsync();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && !ct.IsCancellationRequested)
        {
            // Throws the server's status when it has answered with one.
            await call.ResponseStream.MoveNext(ct);
            throw;
        }
    }

    /// <summary>
    /// Resolves transitive file descriptor dependencies for a given symbol.
    /// </summary>
    public async Task<List<FileDescriptorProto>> ResolveAllDescriptorsAsync(
        string serviceName, CancellationToken ct = default)
    {
        var resolved = new Dictionary<string, FileDescriptorProto>();
        // File names only (#1069): the service's own files come from
        // FileContainingSymbol below. Queuing the service name here sent it
        // as a FileByFilename too, which tonic answers by failing the stream.
        var toResolve = new Queue<string>();

        // First, get file descriptors for the service symbol
        var initial = await GetFileDescriptorsAsync(serviceName, ct);
        foreach (var fd in initial.Where(fd => !resolved.ContainsKey(fd.Name)))
        {
            resolved[fd.Name] = fd;
            foreach (var dep in fd.Dependency.Where(dep => !resolved.ContainsKey(dep)))
                toResolve.Enqueue(dep);
        }

        // Resolve transitive dependencies by file name
        while (toResolve.Count > 0)
        {
            var name = toResolve.Dequeue();
            if (resolved.ContainsKey(name))
                continue;

            var deps = await GetFileDescriptorsByNameAsync(name, ct);
            foreach (var fd in deps.Where(fd => !resolved.ContainsKey(fd.Name)))
            {
                resolved[fd.Name] = fd;
                foreach (var dep in fd.Dependency.Where(dep => !resolved.ContainsKey(dep)))
                    toResolve.Enqueue(dep);
            }
        }

        return [.. resolved.Values];
    }

    private async Task<List<FileDescriptorProto>> GetFileDescriptorsByNameAsync(
        string fileName, CancellationToken ct)
    {
        using var call = _client.ServerReflectionInfo(cancellationToken: ct);

        await SendAsync(call, new ServerReflectionRequest
        {
            FileByFilename = fileName
        }, ct);

        var result = new List<FileDescriptorProto>();
        await foreach (var response in call.ResponseStream.ReadAllAsync(ct))
        {
            if (response.FileDescriptorResponse is null)
                continue;

            result.AddRange(
                response.FileDescriptorResponse.FileDescriptorProto
                    .Select(bytes => DescriptorParser.ParseFrom(bytes)));
        }

        return result;
    }

    /// <remarks>
    /// Internal rather than private so a caller-supplied descriptor set
    /// produces byte-identical service info to reflection's. Two mappings from
    /// descriptor to <see cref="BowireServiceInfo"/> would drift, and the
    /// drift would show up as a sidebar that renders differently depending on
    /// where the schema came from.
    /// </remarks>
    internal static BowireServiceInfo? BuildServiceInfo(
        string serviceName, List<FileDescriptorProto> fileDescriptors)
    {
        // Find the service definition across all file descriptors
        foreach (var fd in fileDescriptors)
        {
            foreach (var svc in fd.Service)
            {
                var fullName = string.IsNullOrEmpty(fd.Package)
                    ? svc.Name
                    : $"{fd.Package}.{svc.Name}";

                if (fullName != serviceName)
                    continue;

                var methods = new List<BowireMethodInfo>();
                foreach (var method in svc.Method)
                {
                    var inputType = ResolveMessageType(method.InputType, fileDescriptors);
                    var outputType = ResolveMessageType(method.OutputType, fileDescriptors);

                    var clientStreaming = method.ClientStreaming;
                    var serverStreaming = method.ServerStreaming;

                    var methodType = (clientStreaming, serverStreaming) switch
                    {
                        (false, false) => "Unary",
                        (false, true) => "ServerStreaming",
                        (true, false) => "ClientStreaming",
                        (true, true) => "Duplex"
                    };

                    // Pull google.api.http transcoding annotation if the proto
                    // declared one — Bowire reuses the existing HttpMethod /
                    // HttpPath fields so the sidebar can show an HTTP verb
                    // badge alongside the gRPC method type.
                    var (httpMethod, httpPath) = ExtractHttpRule(method);

                    // When transcoding is present, mark each input field with
                    // its HTTP source (path/query/body) so RestInvoker can route
                    // it correctly when the user picks "via HTTP" mode.
                    var annotatedInput = httpMethod is not null && httpPath is not null
                        ? AnnotateInputForTranscoding(inputType, httpMethod, httpPath)
                        : inputType;

                    methods.Add(new BowireMethodInfo(
                        Name: method.Name,
                        FullName: $"{fullName}/{method.Name}",
                        ClientStreaming: clientStreaming,
                        ServerStreaming: serverStreaming,
                        InputType: annotatedInput,
                        OutputType: outputType,
                        MethodType: methodType)
                    {
                        HttpMethod = httpMethod,
                        HttpPath = httpPath
                    });
                }

                // Bundle every file descriptor we pulled (the service's own
                // proto plus every transitively-resolved dependency) into a
                // single FileDescriptorSet and attach it to the service.
                // The Phase-1c mock server uses this to expose gRPC Server
                // Reflection so a second Bowire workbench can auto-discover
                // the mocked services.
                var descriptorSet = new FileDescriptorSet();
                descriptorSet.File.AddRange(fileDescriptors);

                return new BowireServiceInfo(
                    Name: fullName,
                    Package: fd.Package,
                    Methods: methods)
                {
                    SchemaDescriptor = descriptorSet.ToByteArray()
                };
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the <c>google.api.http</c> annotation from a gRPC method
    /// descriptor when present, returning (HttpVerb, PathTemplate) — or
    /// (null, null) when the method has no transcoding annotation.
    ///
    /// The annotation is a custom proto extension on <see cref="MethodOptions"/>.
    /// Google.Protobuf C# stores extension bytes in the message's unknown
    /// fields collection on first deserialization, then lazy-decodes them
    /// when <c>GetExtension(...)</c> is called with the typed extension.
    /// Requires <c>Google.Api.CommonProtos</c> to provide
    /// <see cref="AnnotationsExtensions.Http"/>.
    /// </summary>
    private static (string? HttpMethod, string? HttpPath) ExtractHttpRule(MethodDescriptorProto method)
    {
        if (method.Options is null) return (null, null);
        try
        {
            var rule = method.Options.GetExtension(AnnotationsExtensions.Http);
            if (rule is null) return (null, null);

            return rule.PatternCase switch
            {
                HttpRule.PatternOneofCase.Get    => ("GET",     rule.Get),
                HttpRule.PatternOneofCase.Post   => ("POST",    rule.Post),
                HttpRule.PatternOneofCase.Put    => ("PUT",     rule.Put),
                HttpRule.PatternOneofCase.Delete => ("DELETE",  rule.Delete),
                HttpRule.PatternOneofCase.Patch  => ("PATCH",   rule.Patch),
                HttpRule.PatternOneofCase.Custom => (rule.Custom?.Kind?.ToUpperInvariant(), rule.Custom?.Path),
                _ => (null, null)
            };
        }
        catch
        {
            // Extension not present or unreadable — silently fall through
            return (null, null);
        }
    }

    /// <summary>
    /// Marks each top-level input field with its HTTP source bucket so the
    /// REST invoker can route values correctly when the user picks "via HTTP"
    /// mode for a transcoded gRPC method:
    ///
    ///   - Fields whose name matches a <c>{placeholder}</c> in the path → "path"
    ///   - For GET/DELETE/HEAD/OPTIONS, remaining fields → "query"
    ///   - For POST/PUT/PATCH, remaining fields → "body"
    ///
    /// Returns a new <see cref="BowireMessageInfo"/> with the annotated fields.
    /// </summary>
    private static BowireMessageInfo AnnotateInputForTranscoding(
        BowireMessageInfo input, string httpMethod, string pathTemplate)
    {
        var pathPlaceholders = ExtractPathPlaceholders(pathTemplate);
        var defaultSource = httpMethod switch
        {
            "GET" or "DELETE" or "HEAD" or "OPTIONS" => "query",
            _ => "body"
        };

        var newFields = new List<BowireFieldInfo>(input.Fields.Count);
        foreach (var f in input.Fields)
        {
            var source = pathPlaceholders.Contains(f.Name) ? "path" : defaultSource;
            newFields.Add(f with { Source = source });
        }
        return input with { Fields = newFields };
    }

    private static HashSet<string> ExtractPathPlaceholders(string template)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var i = 0;
        while ((i = template.IndexOf('{', i)) >= 0)
        {
            var end = template.IndexOf('}', i + 1);
            if (end < 0) break;
            // Strip any =subpath suffixes ({name=foo/*}) — gRPC allows them but
            // Bowire matches by the bare name.
            var inner = template.Substring(i + 1, end - i - 1);
            var equalsIdx = inner.IndexOf('=', StringComparison.Ordinal);
            var name = equalsIdx >= 0 ? inner.Substring(0, equalsIdx) : inner;
            result.Add(name);
            i = end + 1;
        }
        return result;
    }

    /// <summary>
    /// How deep a single request / response shape is walked. A schema may
    /// legitimately nest further; past this the shape is marked truncated
    /// rather than expanded, so a deep-but-acyclic proto terminates without
    /// the path-set having to be the thing that stops it.
    /// </summary>
    private const int MaxResolveDepth = 8;

    /// <summary>
    /// How many messages one shape may expand in total. The path-set stops a
    /// type recurring on its OWN path, which is what breaks cycles — it does
    /// not bound a wide DAG, where the same type is legitimately expanded at
    /// many separate sites and the count multiplies out. This is the backstop
    /// for that, and the reason per-path expansion cannot run away (#694).
    /// </summary>
    private const int MaxExpandedMessages = 2000;

    /// <summary>Counts down the expansions one shape is allowed (#694).</summary>
    private sealed class ExpansionBudget(int limit)
    {
        private int _remaining = limit;

        public bool TryTake()
        {
            if (_remaining <= 0) return false;
            _remaining--;
            return true;
        }
    }

    private static BowireMessageInfo ResolveMessageType(
        string typeName, List<FileDescriptorProto> fileDescriptors)
    {
        // Strip leading dot from fully-qualified type name
        var name = typeName.TrimStart('.');
        return ResolveMessageTypeRecursive(
            name,
            fileDescriptors,
            new HashSet<string>(StringComparer.Ordinal),
            depth: 0,
            new ExpansionBudget(MaxExpandedMessages));
    }

    /// <summary>
    /// Expand one message shape, following its message-typed fields.
    /// </summary>
    /// <remarks>
    /// <c>path</c> holds the types currently being expanded — the chain from
    /// the root down to here, NOT every type seen so far. The distinction is
    /// the whole point (#694): a set that spanned the tree and never unwound
    /// marked a type's second appearance ANYWHERE as a repeat, so an ordinary
    /// shared type — two fields of the same message type, or one type used by
    /// two messages — came back with no fields, and the request builder
    /// rendered no inputs for it. Entries are removed again on the way out,
    /// so only a genuine cycle (a type reachable from itself) is cut.
    /// </remarks>
    private static BowireMessageInfo ResolveMessageTypeRecursive(
        string fullName,
        List<FileDescriptorProto> fileDescriptors,
        HashSet<string> path,
        int depth,
        ExpansionBudget budget)
    {
        // Past the depth cap, or already on this path: not expanded here.
        // Neither branch added to the path, so neither may remove from it.
        if (depth >= MaxResolveDepth || !path.Add(fullName))
            return TruncatedShape(fullName);

        try
        {
            foreach (var fd in fileDescriptors)
            {
                var msg = FindMessageInFile(fd.Package, fd.MessageType, fullName);
                if (msg is null)
                    continue;

                if (!budget.TryTake())
                    return TruncatedShape(fullName);

                var fields = new List<BowireFieldInfo>();
                foreach (var field in msg.Field)
                {
                    BowireMessageInfo? nestedMsg = null;
                    List<BowireEnumValue>? enumValues = null;

                    if (field.Type == FieldDescriptorProto.Types.Type.Message)
                    {
                        var nestedName = field.TypeName.TrimStart('.');
                        nestedMsg = ResolveMessageTypeRecursive(
                            nestedName, fileDescriptors, path, depth + 1, budget);
                    }
                    else if (field.Type == FieldDescriptorProto.Types.Type.Enum)
                    {
                        enumValues = ResolveEnumValues(
                            field.TypeName.TrimStart('.'), fileDescriptors);
                    }

                    var isRepeated =
                        field.Label == FieldDescriptorProto.Types.Label.Repeated;
                    var isMap2 = IsMapField(msg, field);

                    fields.Add(new BowireFieldInfo(
                        Name: field.Name,
                        Number: field.Number,
                        Type: MapFieldType(field.Type),
                        Label: MapFieldLabel(field.Label),
                        IsMap: isMap2,
                        IsRepeated: isRepeated && !isMap2,
                        MessageType: nestedMsg,
                        EnumValues: enumValues));
                }

                return new BowireMessageInfo(
                    Name: msg.Name,
                    FullName: fullName,
                    Fields: fields);
            }
        }
        finally
        {
            path.Remove(fullName);
        }

        // The descriptor set does not carry this type at all. Left unmarked:
        // it is genuinely unknown, not a shape we chose to stop at.
        return new BowireMessageInfo(ShortTypeName(fullName), fullName, []);
    }

    /// <summary>A shape that exists but was deliberately not expanded here.</summary>
    private static BowireMessageInfo TruncatedShape(string fullName) =>
        new(ShortTypeName(fullName), fullName, []) { Truncated = true };

    private static string ShortTypeName(string fullName)
    {
        var cut = fullName.LastIndexOf('.');
        return cut < 0 ? fullName : fullName[(cut + 1)..];
    }

    private static DescriptorProto? FindMessageInFile(
        string packageName, IList<DescriptorProto> messages, string fullName)
    {
        foreach (var msg in messages)
        {
            var msgFullName = string.IsNullOrEmpty(packageName)
                ? msg.Name
                : $"{packageName}.{msg.Name}";

            if (msgFullName == fullName)
                return msg;

            // Search nested types
            var nested = FindMessageInFile(msgFullName, msg.NestedType, fullName);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private static bool IsMapField(DescriptorProto parent, FieldDescriptorProto field)
    {
        if (field.Type != FieldDescriptorProto.Types.Type.Message
            || field.Label != FieldDescriptorProto.Types.Label.Repeated)
            return false;

        // Map fields use a synthetic nested type named "<FieldName>Entry"
        var entryName = $"{ToPascalCase(field.Name)}Entry";
        return parent.NestedType.Any(
            n => n.Name == entryName && n.Options is { MapEntry: true });
    }

    private static string ToPascalCase(string snakeCase)
    {
        return string.Concat(
            snakeCase.Split('_')
                .Select(s => s.Length > 0
                    ? char.ToUpperInvariant(s[0]) + s[1..]
                    : s));
    }

    private static List<BowireEnumValue>? ResolveEnumValues(
        string fullName, List<FileDescriptorProto> fileDescriptors)
    {
        foreach (var fd in fileDescriptors)
        {
            var enumType = FindEnumInFile(fd.Package, fd.EnumType, fd.MessageType, fullName);
            if (enumType is not null)
            {
                return enumType.Value.Select(v => new BowireEnumValue(v.Name, v.Number)).ToList();
            }
        }

        return null;
    }

    private static EnumDescriptorProto? FindEnumInFile(
        string packageName,
        IList<EnumDescriptorProto> enums,
        IList<DescriptorProto> messages,
        string fullName)
    {
        foreach (var e in enums)
        {
            var enumFullName = string.IsNullOrEmpty(packageName)
                ? e.Name
                : $"{packageName}.{e.Name}";

            if (enumFullName == fullName)
                return e;
        }

        // Search inside messages for nested enums
        foreach (var msg in messages)
        {
            var msgFullName = string.IsNullOrEmpty(packageName)
                ? msg.Name
                : $"{packageName}.{msg.Name}";

            foreach (var e in msg.EnumType)
            {
                if ($"{msgFullName}.{e.Name}" == fullName)
                    return e;
            }

            var nested = FindEnumInFile(msgFullName, [], msg.NestedType, fullName);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private static string MapFieldType(FieldDescriptorProto.Types.Type type) => type switch
    {
        FieldDescriptorProto.Types.Type.Double => "double",
        FieldDescriptorProto.Types.Type.Float => "float",
        FieldDescriptorProto.Types.Type.Int64 => "int64",
        FieldDescriptorProto.Types.Type.Uint64 => "uint64",
        FieldDescriptorProto.Types.Type.Int32 => "int32",
        FieldDescriptorProto.Types.Type.Fixed64 => "fixed64",
        FieldDescriptorProto.Types.Type.Fixed32 => "fixed32",
        FieldDescriptorProto.Types.Type.Bool => "bool",
        FieldDescriptorProto.Types.Type.String => "string",
        FieldDescriptorProto.Types.Type.Group => "group",
        FieldDescriptorProto.Types.Type.Message => "message",
        FieldDescriptorProto.Types.Type.Bytes => "bytes",
        FieldDescriptorProto.Types.Type.Uint32 => "uint32",
        FieldDescriptorProto.Types.Type.Enum => "enum",
        FieldDescriptorProto.Types.Type.Sfixed32 => "sfixed32",
        FieldDescriptorProto.Types.Type.Sfixed64 => "sfixed64",
        FieldDescriptorProto.Types.Type.Sint32 => "sint32",
        FieldDescriptorProto.Types.Type.Sint64 => "sint64",
        _ => "unknown"
    };

    private static string MapFieldLabel(FieldDescriptorProto.Types.Label label) => label switch
    {
        FieldDescriptorProto.Types.Label.Optional => "optional",
        FieldDescriptorProto.Types.Label.Required => "required",
        FieldDescriptorProto.Types.Label.Repeated => "repeated",
        _ => "unknown"
    };

    public GrpcChannel Channel => _channel;

    public void Dispose()
    {
        _channel.Dispose();
        _mtlsOwner?.Dispose();
    }
}
