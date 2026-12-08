// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.Matchers;

/// <summary>
/// Plugs the mock server's request-matching strategy. Implementations look
/// at an incoming <see cref="MockRequest"/> and decide which recorded
/// <see cref="BowireRecordingStep"/> (if any) should answer it. Phase 1
/// ships <see cref="ExactMatcher"/>; Phase 2 adds path and topic matchers.
/// </summary>
public interface IMockMatcher
{
    /// <summary>
    /// Try to pick a recorded step that answers this request.
    /// </summary>
    /// <param name="request">Incoming wire request.</param>
    /// <param name="recording">The active recording to match against.</param>
    /// <param name="matchedStep">The chosen step, if any.</param>
    /// <returns><c>true</c> if a step matched; <c>false</c> otherwise.</returns>
    bool TryMatch(MockRequest request, BowireRecording recording, out BowireRecordingStep matchedStep);
}

/// <summary>
/// The bits of an incoming wire request the matcher can reason about.
/// Populated by <see cref="MockHandler"/> (embedded mode) or by the
/// standalone <see cref="MockServer"/> listener.
/// </summary>
public sealed class MockRequest
{
    /// <summary>The wire family: <c>grpc</c> for an <c>application/grpc</c> content type, else <c>rest</c>.</summary>
    public required string Protocol { get; init; }
    /// <summary>The HTTP method as sent, e.g. <c>GET</c>.</summary>
    public required string HttpMethod { get; init; }
    /// <summary>The request path without the query string, e.g. <c>/users/42</c>; <c>/</c> when empty.</summary>
    public required string Path { get; init; }
    /// <summary>The raw query string with its leading <c>?</c>; null when the request has none.</summary>
    public string? Query { get; init; }
    /// <summary>The request headers by name, case-insensitive; repeated headers are joined into one value.</summary>
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The request body as text. Null when it was not read: gRPC requests, and
    /// requests against a recording without body matchers or GraphQL steps.
    /// </summary>
    public string? Body { get; init; }

    /// <summary>
    /// Incoming <c>Content-Type</c> header, lower-cased. Used by matchers
    /// to distinguish gRPC (<c>application/grpc*</c>) from REST.
    /// </summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// <c>true</c> when the request carries an <c>application/grpc</c>-family
    /// content type. Cached on <see cref="MockRequest"/> construction so
    /// matchers don't re-parse the header on every candidate step.
    /// </summary>
    public bool IsGrpc =>
        ContentType is not null &&
        ContentType.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase);
}

