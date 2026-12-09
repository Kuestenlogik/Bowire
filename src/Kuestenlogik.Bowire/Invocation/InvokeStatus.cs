// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// A <see cref="BowireInvocationException"/> as a gRPC status: a status code,
/// the message, and a <c>google.rpc.ErrorInfo</c> detail (domain
/// <see cref="Domain"/>) whose reason and metadata a client acts on. The JSON
/// transcoding writes the detail into <c>details[0]</c>.
/// </summary>
internal static class InvokeStatus
{
    /// <summary>The ErrorInfo domain of Bowire's own rpc errors.</summary>
    public const string Domain = "bowire.dev";

    /// <summary>The status code and ErrorInfo reason for a failure.</summary>
    public static (Code Code, string Reason) For(BowireInvocationFailure failure) => failure switch
    {
        BowireInvocationFailure.InvalidInput => (Code.InvalidArgument, "INVALID_INPUT"),
        BowireInvocationFailure.TargetNotAllowed => (Code.PermissionDenied, "TARGET_NOT_ALLOWED"),
        BowireInvocationFailure.NoPlugin => (Code.FailedPrecondition, "NO_PLUGIN"),
        BowireInvocationFailure.RestPluginRequired => (Code.Unimplemented, "REST_PLUGIN_REQUIRED"),
        BowireInvocationFailure.NoPreview => (Code.Unimplemented, "NO_PREVIEW"),
        BowireInvocationFailure.ChannelUnsupported => (Code.Unimplemented, "CHANNEL_UNSUPPORTED"),
        BowireInvocationFailure.Canceled => (Code.Cancelled, "CANCELED"),
        _ => (Code.Unavailable, "UPSTREAM_ERROR"),
    };

    /// <summary>The status <paramref name="ex"/> stands for, as an exception the gRPC stack writes.</summary>
    public static RpcException ToRpcException(BowireInvocationException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var (code, reason) = For(ex.Failure);
        var info = new ErrorInfo { Reason = reason, Domain = Domain };
        foreach (var (key, value) in ex.Details) info.Metadata[key] = value;
        return new Google.Rpc.Status
        {
            Code = (int)code,
            Message = ex.Message,
            Details = { Any.Pack(info) },
        }.ToRpcException();
    }
}
