// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Plugins;

/// <summary>
/// #1151 - what a plugin records for the workspace being served, kept across
/// restarts: values it learned from traffic, not values a user set (those are
/// <see cref="IBowirePluginSettings"/>).
/// </summary>
/// <remarks>
/// <para>
/// One file per workspace, <c>plugin-state.json</c> beside
/// <c>plugin-settings.json</c>, in the same shape: plugin id to key to string
/// value. Which workspace a call is for comes from
/// <see cref="BowirePluginSettingsScope"/>; outside one (the CLI, a test, an
/// embedded host without workspaces) nothing is read or written.
/// </para>
/// <para>
/// A plugin resolves it in <see cref="IBowireProtocol.Initialize"/>. Work that
/// outlives the request that started it (a stream's callbacks) captures
/// <see cref="BowirePluginSettingsScope.Current"/> when it starts and enters it
/// again to record.
/// </para>
/// </remarks>
public interface IBowirePluginState
{
    /// <summary>The value of <paramref name="key"/> for <paramref name="pluginId"/>, or <c>null</c>.</summary>
    string? GetValue(string pluginId, string key);

    /// <summary>
    /// Set <paramref name="key"/> for <paramref name="pluginId"/>, or remove it
    /// when <paramref name="value"/> is <c>null</c>.
    /// </summary>
    /// <returns>Whether anything was written: false when no workspace is in scope or nothing changed.</returns>
    bool SetValue(string pluginId, string key, string? value);
}

/// <summary>The file-backed <see cref="IBowirePluginState"/>: <c>plugin-state.json</c> per workspace.</summary>
public sealed class BowirePluginStateStore : IBowirePluginState
{
    private readonly BowirePluginSettingsStore _file = new("plugin-state.json");

    /// <inheritdoc />
    public string? GetValue(string pluginId, string key) => _file.GetValue(pluginId, key);

    /// <inheritdoc />
    public bool SetValue(string pluginId, string key, string? value) => _file.Set(pluginId, key, value);
}
