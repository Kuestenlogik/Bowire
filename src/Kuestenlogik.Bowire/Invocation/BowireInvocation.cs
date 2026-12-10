// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// One call as a caller asks for it, before the pipeline has applied the target
/// policy, the <c>hint@url</c> prefix, query-string auth and the protocol pick.
/// The same shape serves invoke, stream, prepare and channel open.
/// </summary>
/// <param name="ServerUrl">The target, possibly with a <c>hint@</c> prefix.</param>
/// <param name="Protocol">The plugin id the caller named, or null for the default (gRPC where loaded).</param>
/// <param name="Service">The service as discovery names it.</param>
/// <param name="Method">The method name, or a full name the plugin reduces.</param>
/// <param name="Messages">One JSON document per request message; empty means one empty object.</param>
/// <param name="Metadata">Headers and plugin side-channel entries.</param>
public sealed record BowireInvocation(
    string ServerUrl,
    string? Protocol,
    string Service,
    string Method,
    IReadOnlyList<string> Messages,
    IReadOnlyDictionary<string, string>? Metadata)
{
    /// <summary>
    /// Set when the workbench calls a transcoded gRPC method "via HTTP": the
    /// call goes to the REST plugin's <see cref="IInlineHttpInvoker"/>. Invoke only.
    /// </summary>
    public TranscodedMethodInfo? TranscodedMethod { get; init; }

    /// <summary>
    /// #290 — a binary request body. It reaches the plugin as the reserved
    /// <c>X-Bowire-Body-Binary*</c> metadata entries, which the REST plugin
    /// writes to the wire and every other plugin ignores. Not for channels.
    /// </summary>
    public ReadOnlyMemory<byte> BodyBinary { get; init; }

    /// <summary>Content type of <see cref="BodyBinary"/>; <c>application/octet-stream</c> when unset.</summary>
    public string? BodyBinaryContentType { get; init; }

    /// <summary>Original file name of <see cref="BodyBinary"/>, if any.</summary>
    public string? BodyBinaryName { get; init; }

    /// <summary>Channels only: the method type the workbench picked (e.g. <c>Duplex</c>), handed to the plugin as metadata.</summary>
    public string? MethodType { get; init; }

    /// <summary>
    /// #1169 — how long the call may take, counted from when the pipeline
    /// takes it; null for no deadline. A channel's deadline covers its whole
    /// life. Must be positive. Not for prepare.
    /// </summary>
    public TimeSpan? Deadline { get; init; }
}

/// <summary>
/// The subset of <see cref="BowireMethodInfo"/> a transcoded invoke ships:
/// verb, path, and the input fields with their HTTP source.
/// </summary>
public sealed record TranscodedMethodInfo(
    string HttpMethod,
    string HttpPath,
    IReadOnlyList<TranscodedFieldInfo>? Fields)
{
    /// <summary>A <see cref="BowireMethodInfo"/> shaped just enough for <see cref="IInlineHttpInvoker"/>.</summary>
    public BowireMethodInfo ToBowireMethodInfo(string service, string method)
    {
        var fields = new List<BowireFieldInfo>();
        var number = 1;
        foreach (var f in Fields ?? [])
        {
            fields.Add(new BowireFieldInfo(
                Name: f.Name, Number: number++, Type: f.Type ?? "string", Label: "optional",
                IsMap: false, IsRepeated: false, MessageType: null, EnumValues: null)
            {
                Source = f.Source,
            });
        }

        return new BowireMethodInfo(
            Name: method,
            FullName: service + "/" + method,
            ClientStreaming: false,
            ServerStreaming: false,
            InputType: new BowireMessageInfo(method + "Request", service + "." + method + "Request", fields),
            OutputType: new BowireMessageInfo(method + "Response", service + "." + method + "Response", []),
            MethodType: "Unary")
        {
            HttpMethod = HttpMethod,
            HttpPath = HttpPath,
        };
    }
}

/// <summary>One input field of a transcoded method.</summary>
public sealed record TranscodedFieldInfo(string Name, string? Type, string? Source);

/// <summary>A unary result, with what the pipeline added to the plugin's answer.</summary>
/// <param name="Result">The plugin's (or the inline HTTP invoker's) result.</param>
/// <param name="ProtocolId">The plugin that answered.</param>
/// <param name="TraceId">The trace the call went out under, or null.</param>
/// <param name="Interpretations">The frame-semantics interpretations of the response, or null.</param>
/// <param name="Discriminator">The message-type discriminator (<c>*</c> until plugins supply one).</param>
public sealed record BowireInvocationResult(
    InvokeResult Result,
    string ProtocolId,
    string? TraceId,
    IReadOnlyList<RecordedInterpretation>? Interpretations,
    string Discriminator);

/// <summary>One frame of a server stream or a channel, as the pipeline hands it on.</summary>
public sealed record BowireInvocationFrame(
    int Index,
    string Data,
    long TimestampMs,
    ReadOnlyMemory<byte>? Binary,
    string Discriminator,
    IReadOnlyList<RecordedInterpretation>? Interpretations,
    StreamError? Error,
    string? TraceId);

/// <summary>
/// A channel the pipeline opened, with the route its frames are observed under.
/// Disposing it disposes the plugin's channel.
/// </summary>
public sealed record BowireOpenedChannel(IBowireChannel Channel, string ProtocolId, string Service, string Method)
    : IAsyncDisposable
{
    /// <summary>The target the channel was opened to.</summary>
    internal string ServerUrl { get; init; } = "";

    /// <summary>#1169 — the channel's deadline, owned by the channel; null for none.</summary>
    internal BowireCallDeadline? Deadline { get; init; }

    /// <summary>
    /// The token the channel runs under: the deadline's (linked to the token
    /// it was opened with), or <paramref name="opened"/> without a deadline.
    /// </summary>
    internal CancellationToken Token(CancellationToken opened) => Deadline?.Token ?? opened;

    /// <summary>Whether the channel's deadline has expired.</summary>
    internal bool DeadlineExpired => Deadline?.Expired ?? false;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await Channel.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Deadline?.Dispose();
        }
    }
}
