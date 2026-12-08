// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Protocol.Mcp.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Kuestenlogik.Bowire.Protocol.Mcp;

/// <summary>
/// Bowire protocol plugin for the Model Context Protocol (MCP). Connects to
/// a remote MCP server, discovers its tools / resources / prompts, and lets
/// the user invoke them — analogous to the gRPC and REST plugins.
/// </summary>
/// <remarks>
/// <para>
/// Built on the official <c>ModelContextProtocol</c> C# SDK
/// (<see cref="McpClient"/> + <see cref="HttpClientTransport"/>) — the
/// previous hand-rolled JSON-RPC client predates the SDK's client
/// surface. The SDK owns the entire negotiation: on MCP revision
/// 2026-07-28 it probes <c>server/discover</c> first and only falls back
/// to the legacy <c>initialize</c> handshake when that errors or the
/// probe timeout elapses; it auto-detects Streamable HTTP vs SSE, stamps
/// the SEP-2243 <c>MCP-Protocol-Version</c> / <c>Mcp-Method</c> /
/// <c>Mcp-Name</c> headers onto every POST, and writes the JSON-RPC
/// envelope.
/// </para>
/// <para>
/// There is no session left to resume: 2026-07-28 removed
/// <c>Mcp-Session-Id</c> along with the initialize handshake, so
/// per-request identity (protocol version, client info, client
/// capabilities) travels inside <c>params._meta</c> and the SDK injects
/// it. Bowire stores, echoes and transmits none of it — which is also
/// why a fresh throwaway client per call costs nothing but the probe
/// round trip.
/// </para>
/// <para>
/// The companion <see cref="McpAdapterEndpoints.MapBowireMcpAdapter"/>
/// extension lives in the same assembly but is unrelated to discovery: it is
/// an opt-in development feature that goes the other direction (Bowire's
/// services exposed as MCP tools so AI agents can call them). It runs on
/// the SDK's own server transport (<c>AddBowireMcpAdapter</c> →
/// <c>WithHttpTransport</c>); only the tool/resource/prompt <em>contents</em>
/// are synthesised from Bowire's <c>BowireProtocolRegistry</c>.
/// </para>
/// </remarks>
public sealed partial class BowireMcpProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IBowireDiscoveryDiagnostics
{
    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("Unary", "ServerStreaming");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Full;

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    // Tool definitions captured by the last successful DiscoverAsync, keyed
    // by normalised server URL. InvokeAsync builds a *fresh* McpClient per
    // call, so the SDK's own tool cache is guaranteed empty at tools/call
    // time and the SEP-2243 Mcp-Param-* headers would be dropped (the SDK
    // logs a cache miss and sends the call header-less). Replaying these
    // through McpClient.AddKnownTools closes that gap without a second
    // tools/list round trip — and without letting one malformed tool on the
    // server break an unrelated invoke, which a pre-call ListToolsAsync
    // would. Unbounded on purpose, like the REST plugin's schema cache: the
    // key space is the set of MCP URLs one operator discovered in one
    // process lifetime.
    private readonly ConcurrentDictionary<string, IReadOnlyList<Tool>> _knownTools =
        new(StringComparer.Ordinal);

    // MCP tasks (#801): which shape a server speaks and the Tasks service.
    private readonly McpTaskService _tasks = new();

    /// <inheritdoc />
    public string Name => "MCP";
    /// <inheritdoc />
    public string Description => "Model Context Protocol — Claude / Cursor / Copilot tool + resource server discovery + invoke.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.mcp.description";
    /// <inheritdoc />
    public string Id => "mcp";

    // Initialize stays a no-op: each client gets a fresh HttpClient from
    // BowireHttpClientFactory (proxy + CA bundle, #680) in CreateClientAsync.
    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider) { }

    // Model Context Protocol — official three-stroke mark (modelcontextprotocol.io).
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 180 180" fill="none" stroke="currentColor" stroke-width="14" stroke-linecap="round" width="16" height="16" aria-hidden="true"><path d="M18 84.8528L85.8822 16.9706C95.2548 7.59798 110.451 7.59798 119.823 16.9706C129.196 26.3431 129.196 41.5391 119.823 50.9117L68.5581 102.177"/><path d="M69.2652 101.47L119.823 50.9117C129.196 41.5391 144.392 41.5391 153.765 50.9117L154.118 51.2652C163.491 60.6378 163.491 75.8338 154.118 85.2063L92.7248 146.6C89.6006 149.724 89.6006 154.789 92.7248 157.913L105.331 170.52"/><path d="M102.853 33.9411L52.6482 84.1457C43.2756 93.5183 43.2756 108.714 52.6482 118.087C62.0208 127.459 77.2167 127.459 86.5893 118.087L136.794 67.8822"/></svg>""";

    /// <summary>
    /// The lossy channel. Everything happens in
    /// <see cref="DiscoverWithDiagnosticsAsync"/>; this only has to decide
    /// what to do with a fault when the caller has no field to put it in.
    /// </summary>
    /// <remarks>
    /// This signature stays all-or-nothing: a fault throws, even when some
    /// surfaces answered. That looks like the opposite of #544, and it is
    /// deliberate — the lossy channel cannot carry "and by the way, part of
    /// this is missing", so the only two options are a silent truncation or
    /// a throw, and a silent truncation is the dangerous one. Bowire's own
    /// security scanner calls this signature directly
    /// (<c>McpToolInjectionProbe</c>, <c>McpDiscoveryProbe</c>,
    /// <c>McpResourceTraversalProbe</c> via <c>OwaspApiSuite</c>): handing it
    /// a half-list without a word would make it report a clean bill of
    /// health for an attack surface it never saw.
    /// <para>
    /// Callers that want the services AND the fault use
    /// <see cref="IBowireDiscoveryDiagnostics"/>, which is where #544 lives
    /// — <see cref="BowireDiscoveryProbe"/> takes that path, so the
    /// workbench and the CLI keep the working surfaces and show the
    /// diagnostic.
    /// </para>
    /// </remarks>
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        var report = await DiscoverWithDiagnosticsAsync(serverUrl, showInternalServices, ct)
            .ConfigureAwait(false);

        if (report.Diagnostic is { Severity: BowireDiscoverySeverity.Fault } fault)
        {
            throw new InvalidOperationException(fault.Message);
        }

        return report.Services;
    }

    /// <inheritdoc />
    public async Task<BowireDiscoveryReport> DiscoverWithDiagnosticsAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            return new BowireDiscoveryReport([], null);

        McpClient client;
        try
        {
            client = await CreateClientAsync(serverUrl, metadata: null, ct, DiscoveryClientOptions()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The probe ceiling or the caller aborted — let it out so
            // BowireDiscoveryProbe records `timeout` rather than `empty`.
            throw;
        }
        catch
        {
            // The connect/negotiate leg failed, so this URL is not an MCP
            // endpoint (or nothing is listening). Bowire probes EVERY
            // plugin against EVERY URL, so raising this would tag the MCP
            // plugin `error` on every REST/gRPC/MQTT URL in the fan-out.
            // `empty` — "the URL simply is not this plugin's" — is the
            // honest outcome here. Failures *after* a successful
            // handshake are the opposite case and do get reported below.
            // No diagnostic either, for the same reason: even a Note here
            // would put an MCP line on every row of the diagnostics table.
            // CreateClientAsync already disposed the transport it built.
            return new BowireDiscoveryReport([], null);
        }

        await using (client)
        {
            var services = new List<BowireServiceInfo>();
            var failures = new List<string>();

            // Tools, resources, and prompts are all optional on the server
            // side, so "this surface is absent" must stay silent — but
            // anything else is a real fault on a server we just shook
            // hands with, and swallowing it used to render as an empty
            // tree indistinguishable from "this server has nothing".
            await AddToolsAsync(client, services, serverUrl, failures, ct).ConfigureAwait(false);
            await AddResourcesAsync(client, services, serverUrl, failures, ct).ConfigureAwait(false);
            await AddPromptsAsync(client, services, serverUrl, failures, ct).ConfigureAwait(false);

            if (failures.Count == 0)
                return new BowireDiscoveryReport(services, null);

            // The surfaces that DID answer stay in `services`. Before #544
            // this threw, which suppressed them — the message even had to
            // apologise for it ("Resources, Prompts answered, but discovery
            // reports the whole probe as failed"), because there was no way
            // to hand back both. There is now: the probe pairs these
            // services with this Fault and records `partial`, so a server
            // with one malformed tool keeps contributing everything else.
            return new BowireDiscoveryReport(
                services,
                new BowireDiscoveryDiagnostic(
                    BowireDiscoverySeverity.Fault, string.Join("; ", failures))
                {
                    Details = failures,
                });
        }
    }

    /// <summary>
    /// Decide whether a failed <c>*/list</c> call is a missing capability
    /// (silent — the surface simply is not there) or a diagnosable fault
    /// worth surfacing through the discovery-diagnostics channel.
    /// </summary>
    /// <returns><see langword="null"/> when the surface is merely absent.</returns>
    private static string? ClassifyListFailure(string surface, Exception ex)
    {
        // Capability absent is not a fault. A server that ships only tools
        // answers resources/list with -32601 MethodNotFound, and the SDK
        // raises NotSupportedException when the server never advertised
        // the capability in the first place. Both mean "no entries".
        if (ex is NotSupportedException)
            return null;
        if (IsMethodNotFound(ex))
            return null;

        // SDK 2.0 made Tool.inputSchema required at deserialization time,
        // so ONE malformed tool now throws for the whole page. Say so in
        // MCP's vocabulary: the raw JsonException text names a CLR type
        // and a JSON property, never the server or the surface.
        if (FindJsonException(ex) is { } json)
            return $"{surface} returned a payload this MCP revision rejects — {json.Message}";

        return $"{surface} failed: {ex.Message}";
    }

    /// <summary>
    /// Whether <paramref name="ex"/> is the server's JSON-RPC -32601 "method
    /// not found", however the transport wraps it (#819). The SDK raises it as
    /// <see cref="McpProtocolException"/> over most transports; over stateless
    /// HTTP an SDK server answers with HTTP 404 and the error in the body,
    /// which the client surfaces as an <see cref="HttpRequestException"/>
    /// whose message carries that body.
    /// </summary>
    private static bool IsMethodNotFound(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is McpProtocolException { ErrorCode: McpErrorCode.MethodNotFound }) return true;
            if (e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } http
                && MethodNotFoundCode().IsMatch(http.Message))
            {
                return true;
            }
        }
        return false;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"""code""\s*:\s*-32601\b")]
    private static partial System.Text.RegularExpressions.Regex MethodNotFoundCode();

    /// <summary>
    /// Walk the inner-exception chain for a <see cref="JsonException"/>:
    /// the SDK may hand back the deserialization failure directly or
    /// wrapped in a transport/protocol exception depending on where in the
    /// pipeline the malformed payload was read.
    /// </summary>
    private static JsonException? FindJsonException(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is JsonException json) return json;
        }
        return null;
    }

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        McpClient? client = null;
        try
        {
            // #812: an app check lists the tools as an apps host would.
            client = await CreateClientAsync(serverUrl, metadata, ct,
                service == McpAppCheck.ServiceName ? DiscoveryClientOptions() : null).ConfigureAwait(false);

            await using (client)
            {
                // SEP-2243: the transport only stamps Mcp-Param-* headers
                // on a tools/call when the client holds that tool's
                // definition. This client is seconds old and never listed
                // anything, so replay what DiscoverAsync captured — that is
                // the difference between Bowire's request and the one
                // Claude Desktop or Cursor would send to a header-routing
                // gateway.
                if (service == "Tools"
                    && _knownTools.TryGetValue(NormalizeUrl(serverUrl), out var known)
                    && known.Count > 0)
                {
                    PrimeToolCache(client, known);
                }

                JsonElement payload = service switch
                {
                    "Tools" => await CallToolAsync(client, serverUrl, method, jsonMessages, ct).ConfigureAwait(false),
                    "Resources" => await ReadResourceAsync(client, method, ct).ConfigureAwait(false),
                    "Prompts" => await GetPromptAsync(client, method, jsonMessages, ct).ConfigureAwait(false),
                    McpAppCheck.ServiceName => await McpAppCheck.RunAsync(client, method, ct).ConfigureAwait(false),
                    McpTaskService.ServiceName => await _tasks.InvokeAsync(client, NormalizeUrl(serverUrl), method, jsonMessages, ct,
                        (options, token) => CreateClientAsync(serverUrl, metadata, token, options)).ConfigureAwait(false),
                    _ => throw new InvalidOperationException(
                        $"MCP service '{service}' is not supported. Use 'Tools', 'Resources', 'Prompts', 'Apps' or 'Tasks'."),
                };

                var elapsedMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;
                var json = JsonSerializer.Serialize(payload, s_indented);
                return new InvokeResult(json, elapsedMs, "OK", new Dictionary<string, string>());
            }
        }
        catch (Exception ex)
        {
            var elapsedMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            return new InvokeResult(null, elapsedMs, ex.Message, new Dictionary<string, string>());
        }
    }

    /// <summary>
    /// A tool call with what the server says while it runs (#46): every
    /// <c>notifications/progress</c> and <c>notifications/message</c> the
    /// server sends during the call is a frame, and the tool's result is the
    /// last one. A server that sends nothing yields the result alone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each frame is <c>{ "event": …, "data": … }</c> — <c>progress</c>,
    /// <c>log</c>, <c>result</c>, or <c>error</c> when the call failed.
    /// Resources and prompts have no progress; they yield their result as
    /// the one frame.
    /// </para>
    /// <para>
    /// The notifications come through the SDK's handlers, which own the
    /// transport — not through a raw SSE parser. Logging is only asked for
    /// when the server declares the capability, since <c>logging/setLevel</c>
    /// against one that doesn't is an error, not a no-op.
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (service == McpTaskService.ServiceName && method == McpTaskService.Follow)
        {
            await foreach (var frame in FollowTaskAsync(serverUrl, jsonMessages, metadata, ct).ConfigureAwait(false))
                yield return frame;
            yield break;
        }

        if (service != "Tools")
        {
            var unary = await InvokeAsync(serverUrl, service, method, jsonMessages, showInternalServices, metadata, ct).ConfigureAwait(false);
            yield return unary.Status == "OK"
                ? Frame("result", JsonDocument.Parse(unary.Response!).RootElement)
                : Frame("error", JsonSerializer.SerializeToElement(new { message = unary.Status }));
            yield break;
        }

        var frames = System.Threading.Channels.Channel.CreateUnbounded<string>(
            new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });

        // #966 — the SDK hands notifications to their handlers in no
        // particular order; this keeps the order the server sent its logs in.
        // Logging is deprecated (SEP-2577) but still sent; see the handler below.
#pragma warning disable MCP9005
        var logOrder = new McpWireOrder(NotificationMethods.LoggingMessageNotification);
#pragma warning restore MCP9005
        McpClient client;
        string? connectFailure = null;
        try
        {
            client = await CreateClientAsync(serverUrl, metadata, ct, order: logOrder).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            client = null!;
            connectFailure = ex.Message;
        }
        if (connectFailure is not null)
        {
            yield return Frame("error", JsonSerializer.SerializeToElement(new { message = connectFailure }));
            yield break;
        }

        await using (client)
        {
            if (_knownTools.TryGetValue(NormalizeUrl(serverUrl), out var known) && known.Count > 0)
                PrimeToolCache(client, known);

            // MCP's logging is deprecated as of spec 2026-07-28 (SEP-2577), but
            // servers built on earlier revisions still send it, and a workbench
            // that inspects them should show what they say. So Bowire listens,
            // and asks for it only where a server declares the capability.
#pragma warning disable MCP9005
            await using var logs = client.RegisterNotificationHandler(
                NotificationMethods.LoggingMessageNotification,
                (notification, _) =>
                {
                    var frame = Frame("log", notification.Params is null ? null : JsonSerializer.SerializeToElement(notification.Params));
                    logOrder.Deliver(notification, () => frames.Writer.TryWrite(frame));
                    return ValueTask.CompletedTask;
                });
            logOrder.Start();

            if (client.ServerCapabilities?.Logging is not null)
            {
                try
                {
                    await client.SetLoggingLevelAsync(LoggingLevel.Debug, cancellationToken: ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is McpException or HttpRequestException)
                {
                    // The call still runs; it just says less while it does.
                }
            }
#pragma warning restore MCP9005

            var call = Task.Run(async () =>
            {
                try
                {
                    // A 2025-11-25 task asks its questions on a connection
                    // of its own (#821); this is how the follow opens it.
                    var dialect = await _tasks.ForToolAsync(client, NormalizeUrl(serverUrl), method, ct,
                        (options, token) => CreateClientAsync(serverUrl, metadata, token, options)).ConfigureAwait(false);
                    if (dialect is not null)
                    {
                        await RunToolAsTaskAsync(client, dialect, method, jsonMessages, frames.Writer, logOrder, _tasks.Answers, NormalizeUrl(serverUrl), ct).ConfigureAwait(false);
                        return;
                    }
                    var progress = new FrameProgress(frames.Writer);
                    var result = await client.CallToolAsync(
                        method, ParseArguments(jsonMessages),
                        progress, cancellationToken: ct).ConfigureAwait(false);
                    // A log the server sent before its result comes before it here too.
                    await logOrder.DeliveredAsync(ct).ConfigureAwait(false);
                    progress.End(Frame("result", JsonSerializer.SerializeToElement(result)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    frames.Writer.TryWrite(Frame("error", JsonSerializer.SerializeToElement(new { message = ex.Message })));
                }
                finally
                {
                    frames.Writer.TryComplete();
                }
            }, ct);

            await foreach (var frame in frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return frame;
            await call.ConfigureAwait(false);
        }
    }

    private static string Frame(string kind, JsonElement? data) =>
        JsonSerializer.Serialize(new { @event = kind, data });

    /// <summary>
    /// A tool call the server may answer with a task (#801). An ordinary
    /// result is the one <c>result</c> frame, exactly as without tasks; a
    /// task is a <c>task</c> frame per status the server reports, then its
    /// result or error. Ending the stream stops following — it does not
    /// cancel the task, which is what <c>Tasks/cancel</c> is for.
    /// </summary>
    private static async Task RunToolAsTaskAsync(
        McpClient client, IMcpTaskDialect dialect, string tool, List<string> jsonMessages,
        System.Threading.Channels.ChannelWriter<string> frames, McpWireOrder logOrder,
        McpTaskAnswers answers, string origin, CancellationToken ct)
    {
        // The SDK attaches progress only to its own CallToolAsync; this call
        // goes through the dialect, so the token and its handler are
        // Bowire's — kept for the whole run, since a 2025-11-25 task may
        // report progress until it ends.
        var token = new ProgressToken(Guid.NewGuid().ToString("N"));
        var progress = new FrameProgress(frames);
        await using var progressHandler = client.RegisterNotificationHandler(NotificationMethods.ProgressNotification, (notification, _) =>
        {
            if (notification.Params?.Deserialize<ProgressNotificationParams>(McpJsonUtilities.DefaultOptions) is { } p
                && p.ProgressToken.Equals(token))
            {
                progress.Report(p.Progress);
            }
            return ValueTask.CompletedTask;
        });

        var outcome = await dialect.CallToolAsync(client, tool, ParseArgumentElements(jsonMessages), token, ct).ConfigureAwait(false);
        if (outcome.Task is not { } created)
        {
            await logOrder.DeliveredAsync(ct).ConfigureAwait(false);
            progress.End(Frame("result", outcome.Result));
            return;
        }
        // #803 — the answers to the task's questions travel on calls of their
        // own; an `input` frame puts each into this stream, and so into a
        // recording of it.
        using var heard = answers.Listen(origin, created.TaskId, responses => frames.TryWrite(InputFrame(created.TaskId, responses)));
        await foreach (var step in McpTaskFollower.FollowAsync(client, dialect, created.TaskId, created, ct: ct).ConfigureAwait(false))
        {
            var frame = Frame(step.Kind, step.Data);
            if (step.Kind == "task")
            {
                frames.TryWrite(frame);
                continue;
            }
            await logOrder.DeliveredAsync(ct).ConfigureAwait(false);
            progress.End(frame);
        }
    }

    /// <summary>An answer a task was given, as the stream that follows it shows it (#803).</summary>
    private static string InputFrame(string taskId, JsonElement inputResponses) =>
        Frame("input", JsonSerializer.SerializeToElement(new { taskId, inputResponses }));

    /// <summary><c>Tasks/follow</c>: pick a task up by id — after a reload, or from the CLI.</summary>
    private async IAsyncEnumerable<string> FollowTaskAsync(
        string serverUrl, List<string> jsonMessages, Dictionary<string, string>? metadata,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        McpClient? client = null;
        string? failure = null;
        try { client = await CreateClientAsync(serverUrl, metadata, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { failure = ex.Message; }
        if (client is null)
        {
            yield return Frame("error", JsonSerializer.SerializeToElement(new { message = failure }));
            yield break;
        }

        await using (client)
        {
            // The follow's frames and the answers given meanwhile (#803) share one stream.
            var frames = System.Threading.Channels.Channel.CreateUnbounded<string>(
                new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
            using var heard = McpTaskService.TaskIdOf(jsonMessages) is { } taskId
                ? _tasks.Answers.Listen(NormalizeUrl(serverUrl), taskId, responses => frames.Writer.TryWrite(InputFrame(taskId, responses)))
                : null;
            var pump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var step in _tasks.FollowAsync(client, NormalizeUrl(serverUrl),
                        (options, token) => CreateClientAsync(serverUrl, metadata, token, options), jsonMessages, ct).ConfigureAwait(false))
                    {
                        frames.Writer.TryWrite(Frame(step.Kind, step.Data));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A bad request (no taskId) or a server without
                    // tasks: say it on the stream, as a call would.
                    frames.Writer.TryWrite(Frame("error", JsonSerializer.SerializeToElement(new { message = ex.Message })));
                }
                finally
                {
                    frames.Writer.TryComplete();
                }
            }, ct);

            await foreach (var frame in frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return frame;
            await pump.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes each progress report straight to the frame channel, on the
    /// thread that reports it. <see cref="Progress{T}"/> would post it to the
    /// thread pool instead, and a progress frame could then arrive after the
    /// result it belongs before.
    /// </summary>
    private sealed class FrameProgress(System.Threading.Channels.ChannelWriter<string> writer) : IProgress<ProgressNotificationValue>
    {
        private readonly Lock _gate = new();
        private float? _last;
        private bool _ended;

        public void Report(ProgressNotificationValue value)
        {
            // The SDK hands notifications to handlers concurrently, so a
            // progress value can arrive after a later one. MCP progress only
            // ever increases; one that does not is stale, and passing it on
            // would make a progress bar step backwards.
            lock (_gate)
            {
                if (_ended) return;
                if (_last is { } last && value.Progress <= last) return;
                _last = value.Progress;
                // camelCase like the protocol types around it; this one
                // carries no JSON names of its own.
                writer.TryWrite(Frame("progress", JsonSerializer.SerializeToElement(value, s_web)));
            }
        }

        /// <summary>
        /// Write the frame that ends the call. A progress notification the
        /// SDK is still dispatching when the response lands would otherwise
        /// come after the result; under the same lock, it is dropped instead.
        /// </summary>
        public void End(string frame)
        {
            lock (_gate)
            {
                _ended = true;
                writer.TryWrite(frame);
            }
        }
    }

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);

    // ----- SDK plumbing -------------------------------------------------

    /// <summary>
    /// The cache key for a target: the same string
    /// <see cref="CreateClientAsync"/> turns into the transport endpoint,
    /// so a trailing slash cannot split one server into two entries.
    /// </summary>
    private static string NormalizeUrl(string serverUrl) => serverUrl.TrimEnd('/');

    /// <summary>
    /// Replay discovered tool definitions into a fresh client's cache so the
    /// transport can stamp the SEP-2243 <c>Mcp-Param-*</c> headers on the
    /// <c>tools/call</c> that follows.
    /// </summary>
    /// <remarks>
    /// Deliberately best-effort. <c>AddKnownTools</c> validates the
    /// <c>x-mcp-header</c> annotations of the whole batch and throws
    /// <see cref="ArgumentException"/> all-or-nothing, so a single tool with
    /// a malformed annotation would otherwise fail an invoke that the SDK is
    /// perfectly willing to send without the headers. Header fidelity is a
    /// nicety; completing the call the user asked for is not.
    /// </remarks>
    private static void PrimeToolCache(McpClient client, IReadOnlyList<Tool> known)
    {
        try { client.AddKnownTools(known); }
        catch (ArgumentException) { /* header stamping is not worth a failed invoke */ }
    }

    private static async Task<McpClient> CreateClientAsync(
        string serverUrl,
        Dictionary<string, string>? metadata,
        CancellationToken ct,
        McpClientOptions? clientOptions = null,
        McpWireOrder? order = null)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(NormalizeUrl(serverUrl), UriKind.Absolute),
            // AutoDetect lets the SDK try Streamable HTTP first and fall
            // back to SSE+POST (the 2024-11-05 transport) when the server
            // answers 405 or text/event-stream. On SDK 2.0 the POST that
            // triggers that detection is the `server/discover` probe, not
            // the old `initialize` call — the client only reaches
            // `initialize` when discover errors or its probe timeout
            // (5 s by default) elapses.
            TransportMode = HttpTransportMode.AutoDetect,
            AdditionalHeaders = metadata is null
                ? null
                : new Dictionary<string, string>(BowireMetadataKeys.WireHeaders(metadata), StringComparer.OrdinalIgnoreCase),
        };

        // McpClient.CreateAsync takes ownership of the transport on
        // success (closing the McpClient closes the transport too).
        // On a throw before hand-off we dispose explicitly via the
        // async path; CA2000 sees IAsyncDisposable but doesn't track
        // it across awaits, so silence it here.
#pragma warning disable CA2000
        // #680 — Bowire's own HttpClient, so the proxy and the CA bundle apply.
        // No client timeout: the SDK times its own requests, and an SSE stream
        // stays open far longer than HttpClient's 100 s default.
        // #679 — the SDK builds its own requests, so the credentials go on the
        // client itself rather than on each request.
        var http = new HttpClientTransport(
            options,
            Kuestenlogik.Bowire.Net.BowireHttpClientFactory.CreateAuthenticated(
                null, "mcp", Timeout.InfiniteTimeSpan, Kuestenlogik.Bowire.Auth.BowireHttpAuth.TryParse(metadata)),
            loggerFactory: null,
            ownsHttpClient: true);
        // #966 — where a caller needs the wire order of a notification, the
        // transport records it as it reads.
        IClientTransport transport = order is null ? http : new McpWireOrderTransport(http, order);
#pragma warning restore CA2000
        try
        {
            return await McpClient.CreateAsync(transport, clientOptions, cancellationToken: ct).ConfigureAwait(false);
        }
        catch
        {
            await ((IAsyncDisposable)transport).DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>#810 — the MCP Apps extension's id and the resource type it hosts.</summary>
    internal const string AppsExtensionId = "io.modelcontextprotocol/ui";
    internal const string AppsMimeType = "text/html;profile=mcp-app";

    /// <summary>
    /// What discovery announces: Bowire hosts MCP Apps (#810), so a server
    /// that lists a tool with and without a UI lists the UI.
    /// </summary>
    /// <remarks>
    /// Only discovery, where <c>tools/list</c> carries the <c>_meta.ui</c> an
    /// App is found by. A call declares no session extension: one would
    /// overwrite the per-request Tasks opt-in, and a tool the server runs as a
    /// task would answer as a plain call (csharp-sdk#1920, #801).
    /// https://github.com/modelcontextprotocol/csharp-sdk/issues/1920
    /// </remarks>
    internal static McpClientOptions DiscoveryClientOptions() => new()
    {
        Capabilities = new ClientCapabilities
        {
            Extensions = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                // A JsonObject, not an anonymous dictionary: the SDK writes the
                // capabilities with its own source-generated contract, which
                // knows JSON nodes and refuses arbitrary CLR shapes.
                [AppsExtensionId] = new System.Text.Json.Nodes.JsonObject
                {
                    ["mimeTypes"] = new System.Text.Json.Nodes.JsonArray(AppsMimeType),
                },
            },
        },
    };

    /// <summary>
    /// The <c>ui://</c> resource a tool renders as an MCP App: <c>_meta.ui.resourceUri</c>,
    /// or the older flat <c>_meta["ui/resourceUri"]</c>.
    /// </summary>
    internal static string? UiResourceUriOf(System.Text.Json.Nodes.JsonObject? meta)
    {
        if (meta is null) return null;
        if (meta["ui"] is System.Text.Json.Nodes.JsonObject ui
            && ui["resourceUri"] is System.Text.Json.Nodes.JsonValue nested
            && nested.TryGetValue<string>(out var uri) && !string.IsNullOrWhiteSpace(uri))
        {
            return uri;
        }
        return meta["ui/resourceUri"] is System.Text.Json.Nodes.JsonValue flat
            && flat.TryGetValue<string>(out var legacy) && !string.IsNullOrWhiteSpace(legacy) ? legacy : null;
    }

    /// <summary>#812 — <c>_meta.ui.visibility</c>, or null when the tool does not say.</summary>
    internal static IReadOnlyList<string>? UiVisibilityOf(System.Text.Json.Nodes.JsonObject? meta)
    {
        if (meta?["ui"] is not System.Text.Json.Nodes.JsonObject ui || ui["visibility"] is not System.Text.Json.Nodes.JsonArray list)
            return null;
        var values = list.OfType<System.Text.Json.Nodes.JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s : null)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList();
        return values.Count == 0 ? null : values;
    }

    // ----- discovery: tools / resources / prompts -----------------------

    private async Task AddToolsAsync(
        McpClient client, List<BowireServiceInfo> services, string serverUrl,
        List<string> failures, CancellationToken ct)
    {
        // #819 — a server that announced its capabilities and left one out
        // does not offer that surface; asking would only earn a -32601.
        if (client.ServerCapabilities is { Tools: null }) return;

        IList<McpClientTool> tools;
        try { tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ClassifyListFailure("tools/list", ex) is { } failure) failures.Add(failure);
            return;
        }

        // Keep the definitions for InvokeAsync's fresh client (Mcp-Param-*).
        // Written even when the list is empty so a server that dropped its
        // tools doesn't leave a stale entry behind.
        _knownTools[NormalizeUrl(serverUrl)] = [.. tools.Select(tool => tool.ProtocolTool)];

        if (tools.Count == 0) return;

        // Server-streaming (#46): a tool call is one request, but the server
        // can report progress and log while it runs. The stream carries those
        // as they come and the tool's result as the last frame; a tool that
        // says nothing is a stream of one. A tool that runs as a task (#801)
        // streams the task's status instead, then its result.
        var methods = tools.Select(tool => new BowireMethodInfo(
            Name: tool.Name,
            FullName: "Tools/" + tool.Name,
            ClientStreaming: false,
            ServerStreaming: true,
            InputType: MapToolInputSchema(tool.Name, tool.JsonSchema),
            OutputType: new BowireMessageInfo("ToolResult", "mcp.ToolResult", []),
            MethodType: "ServerStreaming")
        {
            Summary = tool.Description,
            Description = tool.Description,
            UiResourceUri = UiResourceUriOf(tool.ProtocolTool.Meta),
            UiVisibility = UiVisibilityOf(tool.ProtocolTool.Meta),
            Destructive = tool.ProtocolTool.Annotations is { DestructiveHint: true, ReadOnlyHint: not true },
        }).ToList();

        // Tasks (#801) are added after Tools in the tree; the legacy shape
        // also annotates the tools it marks, so this runs before Tools is
        // built. A failure here costs the Tasks service, not the tools.
        var taskServices = new List<BowireServiceInfo>();
        string? taskShape = null;
        try
        {
            taskShape = await _tasks.DescribeAsync(client, NormalizeUrl(serverUrl), methods, taskServices, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ClassifyListFailure("tasks", ex) is { } failure) failures.Add(failure);
        }

        services.Add(new BowireServiceInfo("Tools", "mcp", methods)
        {
            Source = "mcp",
            OriginUrl = serverUrl,
            Description = taskShape == McpTaskShapes.Extension
                ? "MCP tools — invoke with the form-based UI. This server may run any call as a task: its status streams in as it changes, the result last."
                : "MCP tools — invoke with the form-based UI; progress and log messages the server sends during a call stream in live, the result last.",
        });
        services.AddRange(taskServices);
        if (McpAppCheck.Describe(methods, serverUrl) is { } apps) services.Add(apps);
    }

    private static async Task AddResourcesAsync(
        McpClient client, List<BowireServiceInfo> services, string serverUrl,
        List<string> failures, CancellationToken ct)
    {
        if (client.ServerCapabilities is { Resources: null }) return;

        IList<McpClientResource> resources;
        try { resources = await client.ListResourcesAsync(cancellationToken: ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ClassifyListFailure("resources/list", ex) is { } failure) failures.Add(failure);
            return;
        }
        if (resources.Count == 0) return;

        var methods = resources.Select(res => new BowireMethodInfo(
            Name: res.Uri,
            FullName: "Resources/" + res.Uri,
            ClientStreaming: false,
            ServerStreaming: false,
            InputType: new BowireMessageInfo("ResourceRead", "mcp.ResourceRead", []),
            OutputType: new BowireMessageInfo("ResourceContent", "mcp.ResourceContent", []),
            MethodType: "Unary")
        {
            Summary = string.IsNullOrEmpty(res.Name) ? res.Uri : $"{res.Name} — {res.Uri}",
            Description = res.Description,
        }).ToList();

        services.Add(new BowireServiceInfo("Resources", "mcp", methods)
        {
            Source = "mcp",
            OriginUrl = serverUrl,
            Description = "MCP resources — read by URI.",
        });
    }

    private static async Task AddPromptsAsync(
        McpClient client, List<BowireServiceInfo> services, string serverUrl,
        List<string> failures, CancellationToken ct)
    {
        if (client.ServerCapabilities is { Prompts: null }) return;

        IList<McpClientPrompt> prompts;
        try { prompts = await client.ListPromptsAsync(cancellationToken: ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ClassifyListFailure("prompts/list", ex) is { } failure) failures.Add(failure);
            return;
        }
        if (prompts.Count == 0) return;

        var methods = prompts.Select(prompt => new BowireMethodInfo(
            Name: prompt.Name,
            FullName: "Prompts/" + prompt.Name,
            ClientStreaming: false,
            ServerStreaming: false,
            InputType: BuildPromptInput(prompt),
            OutputType: new BowireMessageInfo("PromptResult", "mcp.PromptResult", []),
            MethodType: "Unary")
        {
            Summary = prompt.Description,
            Description = prompt.Description,
        }).ToList();

        services.Add(new BowireServiceInfo("Prompts", "mcp", methods)
        {
            Source = "mcp",
            OriginUrl = serverUrl,
            Description = "MCP prompts — render templated prompts with arguments.",
        });
    }

    // ----- invocation ---------------------------------------------------

    private async Task<JsonElement> CallToolAsync(
        McpClient client, string serverUrl, string toolName, List<string> jsonMessages, CancellationToken ct)
    {
        // A server that runs the call as a task (#801): there is no stream
        // to show its status on, so follow it here and answer with what it
        // ended in — the result, as a 2025-11-25 client would see it.
        if (await _tasks.ForToolAsync(client, NormalizeUrl(serverUrl), toolName, ct).ConfigureAwait(false) is { } dialect)
        {
            var outcome = await dialect.CallToolAsync(client, toolName, ParseArgumentElements(jsonMessages), progressToken: null, ct).ConfigureAwait(false);
            if (outcome.Task is not { } created) return outcome.Result ?? default;

            McpTaskEvent last = default;
            await foreach (var step in McpTaskFollower.FollowAsync(client, dialect, created.TaskId, created, ct: ct).ConfigureAwait(false))
            {
                last = step;
                // Nobody here can answer: say how to, and leave the task be.
                if (step.State is { Status: McpTaskStatuses.InputRequired })
                {
                    // #821 — a 2025-11-25 question reaches only a follow, so that comes first there.
                    throw new InvalidOperationException(dialect.Shape == McpTaskShapes.Legacy
                        ? $"Task '{created.TaskId}' needs input. Follow it with Tasks/follow, using that taskId, and answer with Tasks/update while the follow runs."
                        : $"Task '{created.TaskId}' needs input. Answer it with Tasks/update and follow it with Tasks/follow, using that taskId.");
                }
            }
            return last.Kind switch
            {
                "result" => last.Data,
                "error" => throw new InvalidOperationException(
                    last.Data.TryGetProperty("message", out var m) ? m.GetString() : $"Task '{created.TaskId}' failed."),
                _ => throw new InvalidOperationException($"Task '{created.TaskId}' was cancelled."),
            };
        }

        var args = ParseArguments(jsonMessages);
        var result = await client.CallToolAsync(toolName, args, cancellationToken: ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(result);
    }

    private static async Task<JsonElement> ReadResourceAsync(
        McpClient client, string uri, CancellationToken ct)
    {
        var result = await client
            .ReadResourceAsync(new Uri(uri, UriKind.RelativeOrAbsolute), cancellationToken: ct)
            .ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(result);
    }

    private static async Task<JsonElement> GetPromptAsync(
        McpClient client, string name, List<string> jsonMessages, CancellationToken ct)
    {
        var args = ParseArguments(jsonMessages)
            ?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        var result = await client.GetPromptAsync(name, args, cancellationToken: ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(result);
    }

    /// <summary>The arguments as JSON values, the shape the task-aware calls send.</summary>
    private static Dictionary<string, JsonElement>? ParseArgumentElements(List<string> jsonMessages)
    {
        if (jsonMessages.Count == 0 || string.IsNullOrWhiteSpace(jsonMessages[0])) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonMessages[0]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, object?>? ParseArguments(List<string> jsonMessages)
    {
        if (jsonMessages.Count == 0 || string.IsNullOrWhiteSpace(jsonMessages[0]))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonMessages[0]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => prop.Value.Clone(),
                };
            }
            return dict;
        }
        catch
        {
            return null;
        }
    }

    // ----- schema mapping -----------------------------------------------

    internal static BowireMessageInfo MapToolInputSchema(string toolName, JsonElement schema)
    {
        // McpClientTool.JsonSchema is the same JSON-Schema-object MCP
        // ships in tools/list responses. Walk top-level properties +
        // required[] into BowireFieldInfos so Bowire's form UI can render
        // it the same way it does gRPC inputs.
        var fields = new List<BowireFieldInfo>();
        if (schema.ValueKind != JsonValueKind.Object)
            return new BowireMessageInfo(toolName + "Input", toolName + "Input", fields);

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in req.EnumerateArray())
            {
                var name = item.GetString();
                if (!string.IsNullOrEmpty(name)) required.Add(name);
            }
        }

        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            var i = 1;
            foreach (var prop in props.EnumerateObject())
            {
                var type = SchemaType(prop.Value);
                var description = prop.Value.ValueKind == JsonValueKind.Object
                    && prop.Value.TryGetProperty("description", out var d)
                    && d.ValueKind == JsonValueKind.String
                        ? d.GetString()
                        : null;
                var isRequired = required.Contains(prop.Name);
                // #665 — an array is a repeated field OF its item type; the
                // element type is what the form renders one entry of.
                var isRepeated = type == "array";
                if (isRepeated
                    && prop.Value.TryGetProperty("items", out var items)
                    && items.ValueKind == JsonValueKind.Object)
                {
                    type = SchemaType(items);
                }

                fields.Add(new BowireFieldInfo(
                    Name: prop.Name,
                    Number: i++,
                    Type: type,
                    Label: isRequired ? "required" : "optional",
                    IsMap: false,
                    IsRepeated: isRepeated,
                    MessageType: null,
                    EnumValues: null)
                {
                    Required = isRequired,
                    Description = description,
                    Source = "body",
                });
            }
        }

        return new BowireMessageInfo(toolName + "Input", toolName + "Input", fields);
    }

    /// <summary>
    /// The JSON Schema <c>type</c> of <paramref name="schema"/> as one name.
    /// </summary>
    /// <remarks>
    /// #896 — <c>type</c> may be an array, and <c>["string","null"]</c> is how
    /// a nullable field is written; reading it with <c>GetString</c> threw
    /// and failed discovery of the whole server. An array resolves to its
    /// first non-<c>null</c> member — nullability is what <c>required</c>
    /// already expresses for the form — and anything unusable to
    /// <c>string</c>, the form's plain text input.
    /// </remarks>
    private static string SchemaType(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type))
            return "string";
        if (type.ValueKind == JsonValueKind.String)
            return type.GetString() ?? "string";
        if (type.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in type.EnumerateArray())
            {
                if (member.ValueKind == JsonValueKind.String && member.GetString() is { } name && name != "null")
                    return name;
            }
        }
        return "string";
    }

    private static BowireMessageInfo BuildPromptInput(McpClientPrompt prompt)
    {
        var fields = new List<BowireFieldInfo>();
        var args = prompt.ProtocolPrompt.Arguments;
        if (args is null || args.Count == 0)
            return new BowireMessageInfo(prompt.Name + "Input", prompt.Name + "Input", fields);

        var i = 1;
        foreach (var arg in args)
        {
            var argRequired = arg.Required ?? false;
            fields.Add(new BowireFieldInfo(
                Name: arg.Name,
                Number: i++,
                Type: "string",
                Label: argRequired ? "required" : "optional",
                IsMap: false,
                IsRepeated: false,
                MessageType: null,
                EnumValues: null)
            {
                Required = argRequired,
                Description = arg.Description,
                Source = "body",
            });
        }

        return new BowireMessageInfo(prompt.Name + "Input", prompt.Name + "Input", fields);
    }
}
