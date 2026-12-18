// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1225, #1226: what a command or a tool operates: a saved cockpit or a preset,
/// named or the workspace's default, read through the control rpcs.
/// </summary>
internal static class ControlSources
{
    /// <summary>A cockpit's or a preset's bindings, feeds and elements.</summary>
    public sealed record Source(string Label, IReadOnlyList<ControlBinding> Bindings, IReadOnlyList<ControlFeed> Feeds, IReadOnlyList<ControlElement> Elements);

    /// <summary>The cockpit or preset ("plugin/id" or "id") named, else the workspace's default.</summary>
    /// <exception cref="ControlSourceException">Both are named, or neither and the workspace has no default.</exception>
    public static async Task<(string? Cockpit, string? Preset)> NamedAsync(IControlCalls calls, string? cockpit, string? preset, string? workspaceId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calls);
        if (!string.IsNullOrEmpty(cockpit) && !string.IsNullOrEmpty(preset))
            throw new ControlSourceException("Name a cockpit or a preset, not both.");
        if (!string.IsNullOrEmpty(cockpit)) return (cockpit, null);
        if (!string.IsNullOrEmpty(preset)) return (null, preset);
        var fallback = await calls.GetDefaultAsync(workspaceId, ct).ConfigureAwait(false);
        if (fallback.Cockpit.Length > 0) return (fallback.Cockpit, null);
        if (fallback.Preset.Length > 0) return (null, fallback.Preset);
        throw new ControlSourceException("Name a cockpit or a preset: the workspace has no default.");
    }

    /// <summary>The bindings, feeds and elements of the cockpit or preset named, else of the workspace's default.</summary>
    /// <exception cref="ControlSourceException">As <see cref="NamedAsync"/>, or no plugin offers the preset.</exception>
    public static async Task<Source> ResolveAsync(IControlCalls calls, string? cockpit, string? preset, string? workspaceId, CancellationToken ct)
    {
        var (namedCockpit, namedPreset) = await NamedAsync(calls, cockpit, preset, workspaceId, ct).ConfigureAwait(false);
        if (namedCockpit is not null)
        {
            var found = await calls.GetCockpitAsync(namedCockpit, workspaceId, ct).ConfigureAwait(false);
            return new Source(found.Name, found.Bindings, found.Feeds, found.Elements);
        }
        var (pluginId, presetId) = SplitPreset(namedPreset!);
        string? token = null;
        do
        {
            var page = await calls.ListPresetsAsync(token, ct).ConfigureAwait(false);
            var match = page.Presets.FirstOrDefault(p => p.Id == presetId && (pluginId.Length == 0 || p.PluginId == pluginId));
            if (match is not null) return new Source(match.Id, match.Bindings, match.Feeds, match.Elements);
            token = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(token));
        throw new ControlSourceException($"No plugin offers the preset '{namedPreset}'.");
    }

    /// <summary>An open request on the cockpit or preset named, else on the workspace's default.</summary>
    public static async Task<OpenSessionRequest> OpenRequestAsync(IControlCalls calls, string? serverUrl, string? protocol,
        string? cockpit, string? preset, string? workspaceId, CancellationToken ct)
    {
        var request = new OpenSessionRequest { ServerUrl = serverUrl ?? "", Protocol = protocol ?? "", WorkspaceId = workspaceId ?? "" };
        var (namedCockpit, namedPreset) = await NamedAsync(calls, cockpit, preset, workspaceId, ct).ConfigureAwait(false);
        if (namedCockpit is not null) request.Cockpit = namedCockpit;
        else (request.PresetPluginId, request.PresetId) = SplitPreset(namedPreset!);
        return request;
    }

    /// <summary>Every row of the check, page by page.</summary>
    public static async Task<CheckCockpitResponse> CheckAllAsync(IControlCalls calls, Source source, string? serverUrl, string? protocol, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(source);
        var request = new CheckCockpitRequest { ServerUrl = serverUrl ?? "", Protocol = protocol ?? "" };
        request.Bindings.AddRange(source.Bindings);
        request.Feeds.AddRange(source.Feeds);
        var all = new CheckCockpitResponse();
        do
        {
            var page = await calls.CheckAsync(request, ct).ConfigureAwait(false);
            all.Checks.AddRange(page.Checks);
            request.PageToken = page.NextPageToken;
        }
        while (request.PageToken.Length > 0);
        return all;
    }

    /// <summary>"plugin/id" or "id".</summary>
    public static (string PluginId, string Id) SplitPreset(string preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var slash = preset.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? ("", preset) : (preset[..slash], preset[(slash + 1)..]);
    }
}

/// <summary>#1226: what to operate is not named well enough: the message says what is missing.</summary>
public sealed class ControlSourceException : Exception
{
    /// <summary>A failure without a message.</summary>
    public ControlSourceException()
    {
    }

    /// <summary>A failure saying what is missing.</summary>
    public ControlSourceException(string message) : base(message)
    {
    }

    /// <summary>A failure saying what is missing, caused by <paramref name="innerException"/>.</summary>
    public ControlSourceException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
