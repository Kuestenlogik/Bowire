// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Google.Protobuf.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Protocol.Grpc;

/// <summary>
/// gRPC protocol plugin for Bowire. Discovers services via gRPC Server Reflection
/// and invokes methods using dynamic protobuf marshalling.
/// <para>
/// Implements <see cref="IBowireProtocolServices"/> so that
/// <c>builder.Services.AddBowire()</c> automatically registers
/// <c>AddGrpcReflection()</c>. Embedded, the host's own services are read
/// from its compiled descriptors (<see cref="BowireGrpcOptions"/>);
/// <c>app.MapBowire()</c> maps the reflection endpoints only when the host
/// asks for them.
/// </para>
/// </summary>
public sealed class BowireGrpcProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IBowireProtocolServices, IBowireStreamingWithWireBytes, IBowireUploadedSchemaReader
{
    /// <summary>
    /// The compiled descriptor set, under the names it is written with:
    /// <c>.protoset</c> is what grpcurl calls it, <c>.pb</c> and
    /// <c>.desc</c> are what build scripts write, <c>.binpb</c> is buf's.
    /// </summary>
    public IReadOnlyList<BowireUploadedSchemaKind> UploadedSchemaKinds { get; } =
    [
        new(SchemaUploadStore.ProtoSetKind, "gRPC descriptor set", [".protoset", ".pb", ".desc", ".binpb"]),
    ];

    /// <summary>
    /// The services an uploaded descriptor set describes (#991), in the shape
    /// reflection reports them, so a call through the set looks no different
    /// in the workbench from one through the server's own answer.
    /// </summary>
    public IReadOnlyList<BowireServiceInfo> ReadUploadedSchema(
        string kind, ReadOnlyMemory<byte> document, string sourceName)
    {
        var files = GrpcDescriptorSet.Parse(document.Span);
        using var source = new GrpcDescriptorSetSource(files);
        // Completes synchronously: the source walks descriptors in memory.
        return source.ListServicesAsync().GetAwaiter().GetResult();
    }

    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("Unary", "ServerStreaming", "ClientStreaming", "Duplex");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Partial;

    /// <inheritdoc />
    public string? ProxyNote => "https:// channels tunnel through the proxy; a plaintext http:// (h2c) channel cannot go through an HTTP proxy - add the host to the bypass list.";

    /// <inheritdoc />
    public string? ProxyNoteKey => "plugin.grpc.proxyNote";

    // Captured during Initialize() so the gRPC channel constructions below
    // can pull the localhost-cert opt-in (Bowire:TrustLocalhostCert) into
    // the SocketsHttpHandler's SslOptions callback. mTLS-protected gRPC
    // servers stay on the dedicated MtlsHandlerOwner path, untouched.
    private IConfiguration? _configuration;

    /// <inheritdoc />
    public string Name => "gRPC";
    /// <inheritdoc />
    public string Description => "Proto-based unary, server-stream, client-stream, and duplex calls over HTTP/2.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.grpc.description";
    /// <inheritdoc />
    public string Id => "grpc";

    /// <summary>
    /// Metadata key callers use to opt into gRPC-Web transport for a single
    /// call. Value is "web" (case-insensitive) for gRPC-Web, anything else
    /// (or absence) for the default native HTTP/2 gRPC. Symmetric to the
    /// <c>grpcweb@</c> URL hint, which Bowire's discovery + invoke endpoints
    /// translate into this header before dispatching to the plugin.
    /// <para>
    /// Spelled <c>X-Bowire-Grpc-Transport</c> so it travels safely through
    /// every HTTP intermediary as a regular request header — gRPC strips
    /// HTTP/2 pseudo-headers, but custom <c>x-</c>-prefixed entries pass
    /// through both native gRPC trailers and gRPC-Web's HTTP framing.
    /// </para>
    /// </summary>
    public const string TransportMetadataKey = "X-Bowire-Grpc-Transport";

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        _configuration = serviceProvider?.GetService<IConfiguration>();
        // Only an embedding host has services of its own to describe (#992).
        // The standalone tool's provider maps no gRPC service, so this finds
        // nothing there and every call goes on as before.
        _host = serviceProvider is null ? null : new GrpcHostDescriptors(serviceProvider);
    }

    private GrpcHostDescriptors? _host;

    /// <summary>The embedding host's own descriptors, or null standalone.</summary>
    private IReadOnlyList<FileDescriptorProto>? HostFiles() => _host?.Files();

    /// <summary>
    /// Whether discovery of <paramref name="url"/> is the host describing
    /// itself, with nothing to ask over the wire: its own address, and no
    /// reflection service that could know of services the descriptors do not.
    /// </summary>
    private bool AnswersForItself(string url)
        => _host is { } host && !host.Options.MapReflectionService && host.IsOwnAddress(url);

    // Community single-path gRPC mark (vectorlogo.zone). Matches the
    // protocol card on the marketing site.
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 64 64" fill="currentColor" width="16" height="16" aria-hidden="true"><path d="M27.125 36.16v12.46c0 2.593.44 4.847 1.323 6.762s2.044 3.506 3.485 4.773 3.06 2.225 4.853 2.873S40.39 64 42.212 64s3.632-.324 5.426-.972 3.412-1.606 4.853-2.873 2.603-2.858 3.485-4.773 1.323-4.17 1.323-6.762V27.86l-16.126-.025-.02 8.325H48.3v12.46c0 2.18-.603 3.786-1.8 4.818s-2.632 1.547-4.28 1.547-3.073-.516-4.28-1.547-1.8-2.637-1.8-4.818V15.38c0-2.18.603-3.786 1.8-4.818s2.632-1.547 4.28-1.547 3.073.516 4.28 1.547 1.8 2.638 1.8 4.818v3.182h9V15.38c0-2.534-.44-4.773-1.323-6.718s-2.044-3.55-3.485-4.818S49.432 1.62 47.64.97 44.035 0 42.212 0s-3.632.324-5.426.972-3.412 1.606-4.853 2.873-2.603 2.873-3.485 4.818-1.323 4.184-1.323 6.718v12.46h-9.207v-9.28h2.824l-7.02-9.92-7.02 9.92h2.92V32c0 2.298 1.857 4.16 4.15 4.16h13.355z" fill-rule="evenodd"/></svg>""";

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct)
    {
        // Empty serverUrl is the standalone-CLI-without-flags case
        // (`bowire` with no --url, no schema). Returning empty here
        // is much better than spinning up a GrpcReflectionClient
        // against the empty string and waiting ~10 s for a doomed
        // HTTP/2 handshake — that's what made the standalone first-
        // run land on a hung "Loading services…" spinner.
        if (string.IsNullOrWhiteSpace(serverUrl)) return [];

        // Pull the transport mode (if any) out of the URL — the discovery
        // endpoint stitches __bowireGrpcTransport=web onto URLs that came in
        // via the `grpcweb@` hint because DiscoverAsync has no metadata bag.
        var (cleanUrl, transportMode) = GrpcChannelBuilder.ExtractTransportFromUrl(serverUrl);

        // Embedded, the host's own descriptors answer first (#992).
        if (HostFiles() is { Count: > 0 } hostFiles)
        {
            if (AnswersForItself(cleanUrl))
            {
                using var own = new GrpcDescriptorSetSource(hostFiles, showInternalServices);
                return await own.ListServicesAsync(ct);
            }

            // Another server, reached from an embedded workbench: reflection
            // is asked for what the held descriptors do not cover.
            using var source = GrpcDescriptorSet.CreateSource(
                metadata: null, cleanUrl, showInternalServices, mtlsConfig: null,
                _configuration, transportMode, hostFiles);
            return await source.ListServicesAsync(ct);
        }

        using var client = new GrpcReflectionClient(
            cleanUrl, showInternalServices, mtlsConfig: null,
            configuration: _configuration, transportMode: transportMode);
        return await client.ListServicesAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The overload that can answer for a server with reflection switched off:
    /// a descriptor set in the metadata is enumerated directly, and mTLS
    /// configuration now reaches discovery the same way it reaches invoke.
    /// The parameterless overload above stays as it was, because the workbench
    /// sidebar calls it on every URL change and has no metadata to give.
    /// </remarks>
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)) return [];

        var (cleanUrl, urlTransport) = GrpcChannelBuilder.ExtractTransportFromUrl(serverUrl);
        var asDictionary = metadata as Dictionary<string, string>
            ?? metadata?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var mtlsConfig = MtlsConfig.TryParseFromMetadata(asDictionary);
        // A transport named in the metadata beats one stitched onto the URL:
        // the URL hint exists only because this overload did not.
        var metadataTransport = GrpcChannelBuilder.ResolveMode(asDictionary);
        var transportMode = metadataTransport != GrpcTransportMode.Native ? metadataTransport : urlTransport;

        var hostFiles = HostFiles();
        if (hostFiles is { Count: > 0 }
            && GrpcDescriptorSet.TryLoadFromMetadata(metadata) is null
            && AnswersForItself(cleanUrl))
        {
            using var own = new GrpcDescriptorSetSource(hostFiles, showInternalServices);
            return await own.ListServicesAsync(ct);
        }

        using var source = GrpcDescriptorSet.CreateSource(
            metadata, cleanUrl, showInternalServices, mtlsConfig, _configuration, transportMode, hostFiles);
        return await source.ListServicesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata, CancellationToken ct)
    {
        var mtlsConfig = MtlsConfig.TryParseFromMetadata(metadata);
        var transportMode = GrpcChannelBuilder.ResolveMode(metadata);
        var afterMtls = mtlsConfig is null ? metadata : MtlsConfig.StripMarker(metadata);
        // Strip the descriptor marker too — it is configuration for us, and
        // would otherwise be forwarded to the server as a gRPC header (#653).
        var afterDescriptors = GrpcDescriptorSet.StripMarker(afterMtls);
        var sanitisedMetadata = GrpcChannelBuilder.StripTransportMarker(afterDescriptors);
        using var reflectionClient = GrpcDescriptorSet.CreateSource(
            metadata, serverUrl, showInternalServices, mtlsConfig, _configuration, transportMode, HostFiles());
        using var invoker = new GrpcInvoker(
            serverUrl, reflectionClient, mtlsConfig, _configuration, transportMode);
        return await invoker.InvokeUnaryAsync(service, method, jsonMessages, sanitisedMetadata, ct);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var mtlsConfig = MtlsConfig.TryParseFromMetadata(metadata);
        var transportMode = GrpcChannelBuilder.ResolveMode(metadata);
        var afterMtls = mtlsConfig is null ? metadata : MtlsConfig.StripMarker(metadata);
        // Strip the descriptor marker too — it is configuration for us, and
        // would otherwise be forwarded to the server as a gRPC header (#653).
        var afterDescriptors = GrpcDescriptorSet.StripMarker(afterMtls);
        var sanitisedMetadata = GrpcChannelBuilder.StripTransportMarker(afterDescriptors);
        using var reflectionClient = GrpcDescriptorSet.CreateSource(
            metadata, serverUrl, showInternalServices, mtlsConfig, _configuration, transportMode, HostFiles());
        using var invoker = new GrpcInvoker(
            serverUrl, reflectionClient, mtlsConfig, _configuration, transportMode);
        await foreach (var frame in invoker.InvokeStreamingWithFramesAsync(service, method, jsonMessages, sanitisedMetadata, ct))
            yield return frame.Json;
    }

    /// <summary>
    /// Binary-aware server-streaming invocation. Yields each frame's wire
    /// bytes alongside its JSON rendering so the Bowire recorder can
    /// persist the binary payload per frame — Phase-2d gRPC-streaming mock
    /// replay needs the original bytes to re-emit without runtime
    /// JSON→protobuf re-encoding.
    /// </summary>
    public async IAsyncEnumerable<StreamFrame> InvokeStreamWithFramesAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var mtlsConfig = MtlsConfig.TryParseFromMetadata(metadata);
        var transportMode = GrpcChannelBuilder.ResolveMode(metadata);
        var afterMtls = mtlsConfig is null ? metadata : MtlsConfig.StripMarker(metadata);
        // Strip the descriptor marker too — it is configuration for us, and
        // would otherwise be forwarded to the server as a gRPC header (#653).
        var afterDescriptors = GrpcDescriptorSet.StripMarker(afterMtls);
        var sanitisedMetadata = GrpcChannelBuilder.StripTransportMarker(afterDescriptors);
        using var reflectionClient = GrpcDescriptorSet.CreateSource(
            metadata, serverUrl, showInternalServices, mtlsConfig, _configuration, transportMode, HostFiles());
        using var invoker = new GrpcInvoker(
            serverUrl, reflectionClient, mtlsConfig, _configuration, transportMode);
        await foreach (var frame in invoker.InvokeStreamingWithFramesAsync(service, method, jsonMessages, sanitisedMetadata, ct))
            yield return frame;
    }

    /// <inheritdoc />
    public async Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata, CancellationToken ct)
    {
        return await GrpcBowireChannel.CreateAsync(
            serverUrl, service, method, showInternalServices, metadata, ct, _configuration, HostFiles());
    }

    // ---- IBowireProtocolServices ----

    /// <summary>
    /// Registers the gRPC Reflection services, so a host that opts in with
    /// <see cref="BowireGrpcOptions.MapReflectionService"/> needs no further
    /// registration. Called by <c>builder.Services.AddBowire()</c>.
    /// Idempotent — safe to call even if the host already called <c>AddGrpcReflection()</c>.
    /// </summary>
    /// <remarks>
    /// Registering exposes nothing: the endpoint exists only once it is
    /// mapped, and that is the opt-in.
    /// </remarks>
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddGrpcReflection();
    }

    /// <summary>
    /// Maps the gRPC Reflection endpoints when the host asked for them with
    /// <see cref="BowireGrpcOptions.MapReflectionService"/>, and nothing
    /// otherwise (#992). Called by <c>app.MapBowire()</c>.
    /// </summary>
    /// <remarks>
    /// This used to map them unconditionally, so that Bowire could read the
    /// host's own services back over the wire. Every embedding host thereby
    /// published its whole contract on two endpoints it never asked for.
    /// Bowire reads the host's compiled descriptors in-process now, and the
    /// endpoints are the host's decision.
    /// </remarks>
    public void MapDiscoveryEndpoints(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = endpoints.ServiceProvider.GetService<IOptions<BowireGrpcOptions>>()?.Value;
        if (options is { MapReflectionService: true }) endpoints.MapGrpcReflectionService();
    }
}
