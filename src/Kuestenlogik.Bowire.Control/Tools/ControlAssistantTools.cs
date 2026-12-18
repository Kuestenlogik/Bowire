// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Control.Tools;

/// <summary>
/// #1226: the control tools for the workbench assistant, named
/// <c>bowire_control_check</c> and so on. They run in the host for the person
/// chatting, with their rights and audit, and are offered only while AI invokes
/// are switched on (<see cref="BowireAssistantTools.WriteSideKey"/>).
/// </summary>
internal static class ControlAssistantTools
{
    /// <summary>The prefix of the tools' names: providers allow no dots in a tool's name.</summary>
    public const string ToolPrefix = "bowire_control_";

    public static void Register(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(sp =>
        {
            var accessor = sp.GetRequiredService<IHttpContextAccessor>();
            return new AssistantFunctions(new ControlTools(_ =>
            {
                var http = accessor.HttpContext
                    ?? throw new InvalidOperationException("The assistant's control tools run inside the chat request.");
                // #1241: the sessions the assistant opens are its own: the person's panel takes them over at once.
                return Task.FromResult<IControlCalls>(new ControlLocalCalls(http.RequestServices, http, assistant: true));
            }).Functions(ToolPrefix));
        });
        for (var i = 0; i < ControlTools.Count; i++)
        {
            var index = i;
            services.AddKeyedSingleton<AITool>(BowireAssistantTools.WriteSideKey,
                (sp, _) => sp.GetRequiredService<AssistantFunctions>().Functions[index]);
        }
    }

    private sealed record AssistantFunctions(IReadOnlyList<AIFunction> Functions);
}
