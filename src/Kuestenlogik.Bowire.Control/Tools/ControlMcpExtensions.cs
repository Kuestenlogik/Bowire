// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Kuestenlogik.Bowire.Control.Tools;

/// <summary>#1226: the control tools on a Bowire MCP server.</summary>
public static class ControlMcpExtensions
{
    /// <summary>The prefix of the control tools' MCP names: <c>bowire.control.check</c>.</summary>
    public const string ToolPrefix = "bowire.control.";

    /// <summary>
    /// Adds <c>bowire.control.check</c>, <c>.open</c>, <c>.take</c>, <c>.set</c>,
    /// <c>.fly</c>, <c>.pause</c>, <c>.resume</c>, <c>.abort</c>, <c>.release</c>,
    /// <c>.state</c> and <c>.close</c>: each one control rpc on the host at
    /// <c>Bowire:Control:Host</c>, or on the control services this process starts
    /// with its plugins.
    /// </summary>
    /// <param name="builder">The MCP server's builder.</param>
    /// <param name="refuseUrl">Given the server's services, why an agent may not operate a server URL, or null when it may: the MCP allowlist.</param>
    public static IMcpServerBuilder WithBowireControlTools(this IMcpServerBuilder builder, Func<IServiceProvider, Func<string, string?>>? refuseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // The plugins are asked for on first use: their registry initialises each
        // plugin with the server's services, which reach back to these tools.
        builder.Services.AddSingleton(sp => new ControlToolConnection(sp.GetService<IConfiguration>(),
            () => sp.GetService<BowireProtocolRegistry>() ?? BowireProtocolRegistry.Discover()));
        builder.Services.AddSingleton(sp => new McpControlTools([.. new ControlTools(
            sp.GetRequiredService<ControlToolConnection>().CallsAsync, refuseUrl?.Invoke(sp))
            .Functions(ToolPrefix).Select(f => McpServerTool.Create(f))]));
        for (var i = 0; i < ControlTools.Count; i++)
        {
            var index = i;
            builder.Services.AddSingleton(sp => sp.GetRequiredService<McpControlTools>().Tools[index]);
        }
        return builder;
    }

    private sealed record McpControlTools(IReadOnlyList<McpServerTool> Tools);
}
