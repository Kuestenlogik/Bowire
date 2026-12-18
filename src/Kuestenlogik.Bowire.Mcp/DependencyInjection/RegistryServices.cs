// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// The host's services as the MCP server's plugins see them while the protocol
/// registry is built: the registry being built answers for itself, and every
/// other service comes from the host. Without it a plugin that resolves the
/// registry in <see cref="IBowireProtocol.Initialize"/> re-enters the registry's
/// own factory, and the container fails the first tool call with a circular
/// dependency.
/// </summary>
internal sealed class RegistryServices(IServiceProvider host, BowireProtocolRegistry registry) : IServiceProvider
{
    public object? GetService(Type serviceType)
        => serviceType == typeof(BowireProtocolRegistry) ? registry : host.GetService(serviceType);
}
