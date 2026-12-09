// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// Puts <c>UseWebSockets</c> in front of the call channel's route
/// (<c>{basePath}/api/v1/channel</c>, <see cref="ChannelSocket"/>), so its
/// WebSocket form works in every host that calls <c>AddBowire</c> — the
/// standalone tool and an embedding app alike — without the host adding the
/// middleware itself. Only that route: the middleware installs the WebSocket
/// feature for whatever it sees, and a host-wide instance would take the
/// host's own sockets away from the host's <c>UseWebSockets</c> and its
/// options (allowed origins, keep-alive).
/// </summary>
internal sealed class BowireWebSocketsStartupFilter : IStartupFilter
{
    internal const string ChannelRouteSuffix = "/api/v1/channel";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseWhen(
                context => context.Request.Path.Value?.EndsWith(ChannelRouteSuffix, StringComparison.Ordinal) == true,
                channel => channel.UseWebSockets());
            next(app);
        };
}
