// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>Why the pipeline refused or failed a call. Each maps to one gRPC status and ErrorInfo reason.</summary>
public enum BowireInvocationFailure
{
    /// <summary>The request itself is incomplete or malformed.</summary>
    InvalidInput,

    /// <summary>The server's target policy does not allow the URL.</summary>
    TargetNotAllowed,

    /// <summary>The named protocol (or any protocol, when none is named) is not loaded.</summary>
    NoPlugin,

    /// <summary>A transcoded invoke needs the REST plugin, which is not loaded.</summary>
    RestPluginRequired,

    /// <summary>The plugin builds no request preview, or could not build this one.</summary>
    NoPreview,

    /// <summary>The plugin opens no channel for this method.</summary>
    ChannelUnsupported,

    /// <summary>The plugin threw while calling the upstream.</summary>
    UpstreamError,

    /// <summary>The caller went away or cancelled.</summary>
    Canceled,

    /// <summary>
    /// The plugin refuses the call by its own rules: sending is switched off
    /// for the target, or the method is not one this endpoint sends. The
    /// details name what would allow it.
    /// </summary>
    Refused,

    /// <summary>The call's deadline expired before it finished (#1169).</summary>
    DeadlineExceeded,
}

/// <summary>
/// A refused or failed call, carrying what the caller needs to act on it. Every
/// surface on top of the pipeline (gRPC, its HTTP forms, MCP, CLI) maps it the
/// same way, so a refusal reads alike wherever it is met.
/// </summary>
public sealed class BowireInvocationException : Exception
{
    /// <summary>An upstream error without context.</summary>
    public BowireInvocationException()
        : this(BowireInvocationFailure.UpstreamError, "The call failed.")
    {
    }

    /// <summary>An upstream error with <paramref name="message"/>.</summary>
    public BowireInvocationException(string message)
        : this(BowireInvocationFailure.UpstreamError, message)
    {
    }

    /// <summary>An upstream error with <paramref name="message"/> caused by <paramref name="innerException"/>.</summary>
    public BowireInvocationException(string message, Exception innerException)
        : this(BowireInvocationFailure.UpstreamError, message, null, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public BowireInvocationException(
        BowireInvocationFailure failure, string message,
        IReadOnlyDictionary<string, string>? details = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        Details = details ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>The kind of failure.</summary>
    public BowireInvocationFailure Failure { get; }

    /// <summary>
    /// #1168 — the failure's ErrorInfo reason (<c>TARGET_NOT_ALLOWED</c>,
    /// <c>UPSTREAM_ERROR</c>, …), the same word every surface reports.
    /// </summary>
    public string Reason => InvokeStatus.For(Failure).Reason;

    /// <summary>
    /// #1168 — whether the call was refused before anything was sent (a target
    /// the policy refuses, a plugin that is not loaded, an incomplete call):
    /// repeating it cannot succeed, so a runner stops instead of counting it.
    /// </summary>
    public bool IsRefusal => Failure is BowireInvocationFailure.TargetNotAllowed
        or BowireInvocationFailure.NoPlugin or BowireInvocationFailure.InvalidInput;

    /// <summary>Machine-readable context: protocol, service, method, serverUrl, exceptionType, loadedProtocols, remedy.</summary>
    public IReadOnlyDictionary<string, string> Details { get; }
}
