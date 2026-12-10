// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The control rpcs' errors: a gRPC status with a <c>google.rpc.ErrorInfo</c>
/// in Bowire's domain, as bowire.invoke.v1 reports its own.
/// </summary>
internal static class ControlStatus
{
    public const string Domain = "bowire.dev";

    public static RpcException Error(Code code, string reason, string message, params (string Key, string Value)[] details)
    {
        var info = new ErrorInfo { Reason = reason, Domain = Domain };
        foreach (var (key, value) in details) info.Metadata[key] = value;
        return new Google.Rpc.Status { Code = (int)code, Message = message, Details = { Any.Pack(info) } }.ToRpcException();
    }

    public static RpcException InvalidInput(string message, params (string Key, string Value)[] details)
        => Error(Code.InvalidArgument, "INVALID_INPUT", message, details);
}
