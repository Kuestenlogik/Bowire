// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// Puts <c>UseWebSockets</c> at the front of the host's pipeline, so the
/// channel's WebSocket form (<see cref="ChannelSocket"/>) works in every host
/// that calls <c>AddBowire</c> — the standalone tool and an embedding app
/// alike — without the host adding the middleware itself. A host that also
/// calls <c>UseWebSockets</c> is unaffected: the middleware only answers
/// upgrade requests.
/// </summary>
internal sealed class BowireWebSocketsStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseWebSockets();
            next(app);
        };
}
