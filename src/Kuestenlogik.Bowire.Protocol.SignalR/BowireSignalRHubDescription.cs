// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Protocol.SignalR;

/// <summary>
/// The methods of one hub, described by the host instead of read from the
/// hub class by reflection (#997). SignalR has no schema of its own, so the
/// embedded discovery reflects over the public methods of every mapped hub;
/// a trimmed or AOT host registers a description with
/// <see cref="BowireSignalRHubDescriptionExtensions.AddBowireSignalRHub{THub}"/>
/// and Bowire lists exactly these methods for that hub.
/// </summary>
/// <param name="HubType">The hub class, as mapped with <c>MapHub&lt;THub&gt;</c>.</param>
/// <param name="Methods">
/// The hub's methods. The input fields name the hub method's parameters, in
/// order: the invoker puts each property of a form payload on the parameter
/// with its name.
/// </param>
public sealed record BowireSignalRHubDescription(Type HubType, IReadOnlyList<BowireMethodInfo> Methods);

/// <summary>Registration for <see cref="BowireSignalRHubDescription"/>.</summary>
public static class BowireSignalRHubDescriptionExtensions
{
    /// <summary>
    /// Describe the methods of <typeparamref name="THub"/> so embedded
    /// discovery lists them without reflecting over the hub class (#997).
    /// A hub without a description is still discovered by reflection.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddBowireSignalRHub&lt;ChatHub&gt;(
    ///     new BowireMethodInfo("Send", "ChatHub/Send", false, false,
    ///         new BowireMessageInfo("SendInput", "ChatHub.Send.Input",
    ///             [new BowireFieldInfo("message", 1, "string", "optional", false, false, null, null)]),
    ///         new BowireMessageInfo("void", "void", []),
    ///         "Unary"));
    /// </code>
    /// </example>
    public static IServiceCollection AddBowireSignalRHub<THub>(
        this IServiceCollection services, params BowireMethodInfo[] methods)
        where THub : Hub
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(methods);
        services.AddSingleton(new BowireSignalRHubDescription(typeof(THub), methods));
        return services;
    }
}
