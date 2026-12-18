// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Protocol.Grpc.Tests;

/// <summary>
/// Services of a server's plumbing are hidden unless internal services are
/// shown. A host embedding Bowire lists Bowire's own services in its
/// reflection, but serves them under Bowire's path, so they are plumbing too:
/// called where reflection names them they answer Unimplemented.
/// </summary>
public sealed class GrpcInternalServiceTests
{
    [Theory]
    [InlineData("grpc.reflection.v1.ServerReflection", true)]
    [InlineData("grpc.health.v1.Health", true)]
    [InlineData("bowire.invoke.v1.Invoke", true)]
    [InlineData("bowire.control.v1.Control", true)]
    [InlineData("greet.Greeter", false)]
    [InlineData("bowire.samples.greeter.Greeter", false)]
    [InlineData("acme.bowirelike.Service", false)]
    public void APlumbingService_IsInternal(string service, bool internalService)
        => Assert.Equal(internalService, GrpcReflectionClient.IsInternalService(service));
}
