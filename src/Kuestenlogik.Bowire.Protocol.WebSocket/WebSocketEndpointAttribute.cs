// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Protocol.WebSocket;

/// <summary>
/// Marks an ASP.NET Core endpoint as a WebSocket endpoint that Bowire
/// should expose in the sidebar. Use it on Minimal API delegates or
/// controller actions that perform <c>HttpContext.WebSockets.AcceptWebSocketAsync</c>.
/// </summary>
/// <example>
/// <code>
/// app.MapGet("/ws/echo", async (HttpContext ctx) =>
/// {
///     using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
///     // ... echo loop ...
/// })
/// .WithMetadata(new WebSocketEndpointAttribute("Echo", "Echoes every message back."));
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class WebSocketEndpointAttribute : Attribute
{
    /// <summary>Marks the endpoint, optionally with a name and description for the sidebar.</summary>
    /// <param name="displayName">The name shown in the sidebar, or null to use the route's display name.</param>
    /// <param name="description">What the endpoint does, or null for none.</param>
    public WebSocketEndpointAttribute(string? displayName = null, string? description = null)
    {
        DisplayName = displayName;
        Description = description;
    }

    /// <summary>The name shown in the sidebar; null means the route's display name is used.</summary>
    public string? DisplayName { get; }

    /// <summary>What the endpoint does, shown with it in the sidebar; null when not given.</summary>
    public string? Description { get; }
}
