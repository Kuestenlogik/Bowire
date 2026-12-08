// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// #1151 - a protocol plugin whose discovery lists methods it learned from
/// traffic (a Socket.IO event a listen received or an emit sent) rather than
/// from a schema or from configuration. It marks them
/// <see cref="Models.BowireMethodInfo.Learned"/> and can forget one again, for
/// a name the server no longer uses.
/// </summary>
/// <remarks>
/// Implemented by the <see cref="IBowireProtocol"/> itself. What is learned is
/// kept per workspace (<see cref="Plugins.IBowirePluginState"/>); a call is made
/// inside the workspace's <see cref="Plugins.BowirePluginSettingsScope"/>.
/// </remarks>
public interface IBowireLearnedMethods
{
    /// <summary>
    /// Forget the learned method <paramref name="method"/> of
    /// <paramref name="service"/> on <paramref name="serverUrl"/>.
    /// </summary>
    /// <returns>
    /// Whether it was learned there. False for a method that was not learned
    /// (one from configuration, a schema, or a built-in one) or not on this URL.
    /// </returns>
    Task<bool> ForgetLearnedMethodAsync(string serverUrl, string service, string method, CancellationToken ct = default);
}
