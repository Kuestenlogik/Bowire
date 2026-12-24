// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Grpc.Core;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Semantics.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The unary control rpcs (#1185): every plugin's presets, paged, and the
/// workspace's binding document.
/// </summary>
public static class ControlRpc
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const char KeySeparator = '\u001f';

    /// <summary>Presets of every plugin that ships some, ordered by (plugin id, preset id).</summary>
    /// <exception cref="RpcException">INVALID_ARGUMENT for a page token this server did not issue.</exception>
    public static ListPresetsResponse ListPresets(IEnumerable<IBowireProtocol> protocols, ListPresetsRequest request)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        ArgumentNullException.ThrowIfNull(request);
        var size = request.PageSize <= 0 ? DefaultPageSize : Math.Min(request.PageSize, MaxPageSize);
        (string PluginId, string Id)? after = string.IsNullOrEmpty(request.PageToken) ? null : DecodeToken(request.PageToken);

        var all = protocols
            .OfType<IBowireControlPresets>()
            .SelectMany(p => p.GetControlPresets().Select(preset => (PluginId: ((IBowireProtocol)p).Id, Preset: preset)))
            .OrderBy(e => e.PluginId, StringComparer.Ordinal)
            .ThenBy(e => e.Preset.Id, StringComparer.Ordinal)
            .Where(e => after is null || Compare(e.PluginId, e.Preset.Id, after.Value) > 0)
            .Take(size + 1)
            .ToList();

        var response = new ListPresetsResponse();
        foreach (var (pluginId, preset) in all.Take(size))
        {
            var message = new ControlPreset { PluginId = pluginId, Id = preset.Id, DisplayName = preset.DisplayName };
            message.Bindings.AddRange(preset.Bindings.Select(ToMessage));
            message.Elements.AddRange(preset.Elements.Select(ToMessage));
            message.Feeds.AddRange((preset.Feeds ?? []).Select(ToMessage));
            message.Gamepad.AddRange((preset.Gamepad ?? []).Select(ToMessage));
            response.Presets.Add(message);
        }
        if (all.Count > size)
        {
            var last = response.Presets[^1];
            response.NextPageToken = EncodeToken(last.PluginId, last.Id);
        }
        return response;
    }

    /// <summary>The workspace's cockpits by name (case ignored); the token names the last one seen.</summary>
    /// <exception cref="RpcException">INVALID_ARGUMENT for a page token this server did not issue.</exception>
    public static ListCockpitsResponse ListCockpits(ListCockpitsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var size = request.PageSize <= 0 ? DefaultPageSize : Math.Min(request.PageSize, MaxPageSize);
        var after = string.IsNullOrEmpty(request.PageToken) ? null : DecodeToken(request.PageToken).Id;
        var page = ControlCockpitStore.List(request.WorkspaceId, request.StorageRoot)
            .Where(c => after is null || string.Compare(c.Name, after, StringComparison.OrdinalIgnoreCase) > 0)
            .Take(size + 1)
            .ToList();
        var response = new ListCockpitsResponse();
        response.Cockpits.AddRange(page.Take(size));
        if (page.Count > size) response.NextPageToken = EncodeToken("", response.Cockpits[^1].Name);
        return response;
    }

    /// <exception cref="RpcException">NOT_FOUND when the workspace has no cockpit of that name.</exception>
    public static Cockpit GetCockpit(GetCockpitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ControlCockpitStore.Get(request.WorkspaceId, request.StorageRoot, request.Name);
    }

    /// <summary>Save a cockpit when <c>expected_revision</c> is the stored one.</summary>
    /// <exception cref="RpcException">INVALID_ARGUMENT for a bad name or element; FAILED_PRECONDITION REVISION_CONFLICT.</exception>
    /// <param name="request">The cockpit and where it is kept.</param>
    /// <param name="extensionKinds">The element kinds loaded UI extensions add, by kind (#1193).</param>
    public static Cockpit SaveCockpit(SaveCockpitRequest request, IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(extensionKinds);
        var cockpit = request.Cockpit ?? new Cockpit();
        ValidateElements(cockpit.Elements, extensionKinds);
        ValidateOverlays(cockpit.Elements, extensionKinds);
        ValidateGuidance(cockpit.Elements, extensionKinds);
        ValidateFeeds(cockpit.Feeds, cockpit.Elements, extensionKinds);
        ValidateGamepad(cockpit.Gamepad, cockpit.Elements, extensionKinds);
        return ControlCockpitStore.Save(request.WorkspaceId, request.StorageRoot, cockpit, request.ExpectedRevision);
    }

    /// <exception cref="RpcException">NOT_FOUND; FAILED_PRECONDITION REVISION_CONFLICT.</exception>
    public static DeleteCockpitResponse DeleteCockpit(DeleteCockpitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ControlCockpitStore.Delete(request.WorkspaceId, request.StorageRoot, request.Name, request.ExpectedRevision);
        return new DeleteCockpitResponse();
    }

    /// <summary>What the control panel opens with; empty when nothing is set.</summary>
    public static ControlDefault GetDefault(GetDefaultRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ControlCockpitStore.GetDefault(request.WorkspaceId, request.StorageRoot);
    }

    /// <exception cref="RpcException">INVALID_ARGUMENT for both or a malformed preset; NOT_FOUND for a missing cockpit.</exception>
    public static ControlDefault SetDefault(SetDefaultRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ControlCockpitStore.SetDefault(request.WorkspaceId, request.StorageRoot, request.Default ?? new ControlDefault());
    }

    private static void ValidateElements(IEnumerable<ControlElement> elements, IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in elements)
        {
            if (e.Id.Length == 0 || !e.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw ControlStatus.InvalidInput($"The element name '{e.Id}' may use only letters, digits, '_' and '-'.", ("element", e.Id));
            if (!seen.Add(e.Id))
                throw ControlStatus.InvalidInput($"Two elements are named '{e.Id}'.", ("element", e.Id));
            if (e.Row < 0 || e.Column < 0)
                throw ControlStatus.InvalidInput($"The element '{e.Id}' has row {e.Row} and column {e.Column}; both count from 1, or 0 for list order.", ("element", e.Id));
            foreach (var w in e.Waypoints)
            {
                if (!double.IsFinite(w.Latitude) || !double.IsFinite(w.Longitude) || Math.Abs(w.Latitude) > 90 || Math.Abs(w.Longitude) > 180
                    || (w.HasAltitude && !double.IsFinite(w.Altitude)))
                    throw ControlStatus.InvalidInput(
                        $"The element '{e.Id}' has a waypoint at {w.Latitude}, {w.Longitude}; a latitude is within -90..90 and a longitude within -180..180.",
                        ("element", e.Id));
            }
            ValidateSettings(e);
            if (!BowireControlElementKinds.All.Contains(e.Kind, StringComparer.Ordinal) && !extensionKinds.ContainsKey(e.Kind))
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' has the kind '{e.Kind}'; it is one of {string.Join(", ", BowireControlElementKinds.All.Concat(extensionKinds.Keys.Order(StringComparer.Ordinal)))}.",
                    ("element", e.Id), ("kind", e.Kind));
        }
    }

    /// <summary>The anchors an overlay may name (#1290); empty is top-left.</summary>
    internal static readonly string[] OverlayAnchors =
        ["", "top-left", "top", "top-right", "left", "center", "right", "bottom-left", "bottom", "bottom-right"];

    /// <summary>
    /// #1290: an overlay lies over an element of the cockpit whose kind hosts
    /// overlays, inside its picture; an element's opacity is above 0 up to 1.
    /// </summary>
    private static void ValidateOverlays(IReadOnlyCollection<ControlElement> elements,
        IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        var byId = elements.GroupBy(e => e.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var e in elements)
        {
            if (e.HasOpacity && (!double.IsFinite(e.Opacity) || e.Opacity <= 0 || e.Opacity > 1))
                throw ControlStatus.InvalidInput($"The element '{e.Id}' has an opacity of {e.Opacity}; it is above 0 and at most 1.", ("element", e.Id));
            if (e.Overlay is not { } o) continue;
            if (!byId.TryGetValue(o.Over, out var host))
                throw ControlStatus.InvalidInput($"The element '{e.Id}' lies over '{o.Over}', which the cockpit does not have.",
                    ("element", e.Id), ("over", o.Over));
            if (!extensionKinds.TryGetValue(host.Kind, out var kind) || !kind.HostsOverlays)
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' lies over '{o.Over}', a {host.Kind}; only an element like a video takes elements over it.",
                    ("element", e.Id), ("over", o.Over));
            if (o.Over == e.Id)
                throw ControlStatus.InvalidInput($"The element '{e.Id}' lies over itself.", ("element", e.Id));
            if (byId.TryGetValue(o.Over, out var under) && under.Overlay is not null)
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' lies over '{o.Over}', which lies over another element itself.", ("element", e.Id), ("over", o.Over));
            if (!InUnit(o.X) || !InUnit(o.Y) || !(o.Width > 0 && o.Width <= 1) || !(o.Height > 0 && o.Height <= 1))
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' lies at {o.X}, {o.Y} with a size of {o.Width} by {o.Height}; a place is within 0..1 of the picture and a size above 0 up to 1.",
                    ("element", e.Id));
            if (!OverlayAnchors.Contains(o.Anchor, StringComparer.Ordinal))
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' has the anchor '{o.Anchor}'; it is one of {string.Join(", ", OverlayAnchors.Skip(1))}.",
                    ("element", e.Id), ("anchor", o.Anchor));
        }
    }

    private static bool InUnit(double v) => double.IsFinite(v) && v >= 0 && v <= 1;

    /// <summary>The most settings an element holds (#1289).</summary>
    internal const int MaxSettings = 32;

    /// <summary>The longest setting value (#1289).</summary>
    internal const int MaxSettingLength = 200;

    /// <summary>#1289: an element's settings have names an extension can read, and short values.</summary>
    private static void ValidateSettings(ControlElement e)
    {
        if (e.Settings.Count > MaxSettings)
            throw ControlStatus.InvalidInput($"The element '{e.Id}' has {e.Settings.Count} settings; at most {MaxSettings}.", ("element", e.Id));
        foreach (var (name, value) in e.Settings)
        {
            if (name.Length is 0 or > 40 || !char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' has a setting named '{name}'; a setting name starts with a letter and uses only letters, digits and '_' (at most 40).",
                    ("element", e.Id), ("setting", name));
            if (value.Length > MaxSettingLength)
                throw ControlStatus.InvalidInput(
                    $"The element '{e.Id}' has a setting '{name}' of {value.Length} characters; at most {MaxSettingLength}.",
                    ("element", e.Id), ("setting", name));
        }
    }

    /// <summary>#1207: an element's guidance moves inputs the panel has, with an answer and limits above 0; #1208: its mission can be built.</summary>
    private static void ValidateGuidance(IReadOnlyCollection<ControlElement> elements,
        IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        var inputs = elements.SelectMany(e => InputsOf(e, extensionKinds)).ToHashSet(StringComparer.Ordinal);
        foreach (var e in elements)
        {
            if (e.Guidance is { } g && GuidanceCheck.Problem(g, inputs) is { } problem)
                throw ControlStatus.InvalidInput($"The element '{e.Id}' cannot be flown: {problem}.", ("element", e.Id));
            // #1208: and a mission that cannot be built from what it names.
            if (e.Mission is { } m && RouteMission.Problem(m) is { } missing)
                throw ControlStatus.InvalidInput($"The element '{e.Id}' cannot be handed over as a mission: {missing}.", ("element", e.Id));
        }
    }

    /// <summary>
    /// Every feed goes to an element that shows something, fills a value it shows,
    /// names a method, and derives only what it can from what it reads.
    /// </summary>
    private static void ValidateFeeds(IEnumerable<ControlFeed> feeds, IEnumerable<ControlElement> elements,
        IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        var kinds = elements.GroupBy(e => e.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Kind, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in feeds)
        {
            if (f.Id.Length == 0 || !seen.Add(f.Id))
                throw ControlStatus.InvalidInput($"Every feed needs a name of its own; '{f.Id}' is empty or used twice.", ("feed", f.Id));
            kinds.TryGetValue(f.Element, out var kind);
            if (kind is not null && extensionKinds.TryGetValue(kind, out var shown))
            {
                if (!shown.Values.Contains(f.Value, StringComparer.Ordinal))
                    throw ControlStatus.InvalidInput(
                        $"The feed '{f.Id}' fills '{f.Value}' of '{f.Element}', which shows {string.Join(", ", shown.Values)}.",
                        ("feed", f.Id), ("value", f.Value));
            }
            else if (kind is null || !BowireControlElementKinds.Displays.Contains(kind, StringComparer.Ordinal))
            {
                throw ControlStatus.InvalidInput(
                    $"The feed '{f.Id}' goes to '{f.Element}', which is not a {string.Join(", ", BowireControlElementKinds.Displays)} or an instrument of this panel.",
                    ("feed", f.Id), ("element", f.Element));
            }
            else if (f.Value.Length > 0)
            {
                throw ControlStatus.InvalidInput(
                    $"The feed '{f.Id}' fills '{f.Value}' of '{f.Element}', a {kind}, which shows one value without a name.",
                    ("feed", f.Id), ("value", f.Value));
            }
            if (f.Service.Length == 0 || f.Method.Length == 0)
                throw ControlStatus.InvalidInput($"The feed '{f.Id}' names no streaming method.", ("feed", f.Id));
            ValidateDerivation(f);
        }
    }

    private static void ValidateDerivation(ControlFeed f)
    {
        if (f.Derive.Length > 0 && !BowireControlFeedDerivations.All.Contains(f.Derive, StringComparer.Ordinal))
            throw ControlStatus.InvalidInput(
                $"The feed '{f.Id}' derives '{f.Derive}'; it derives one of {string.Join(", ", BowireControlFeedDerivations.All)}, or nothing.",
                ("feed", f.Id), ("derive", f.Derive));
        var position = BowireControlFeedDerivations.ReadsAPosition(f.Derive);
        if (position && f.LongitudePath.Length == 0)
            throw ControlStatus.InvalidInput(
                $"The feed '{f.Id}' derives a {f.Derive} from a position: it names where the longitude is as well as the latitude.",
                ("feed", f.Id), ("derive", f.Derive));
        if (!position && f.LongitudePath.Length > 0)
            throw ControlStatus.InvalidInput(
                $"The feed '{f.Id}' names a longitude, which only a ground_speed or a course reads.",
                ("feed", f.Id), ("derive", f.Derive));
    }

    /// <summary>Every mapping moves an input the panel has, from an axis or a button it can name.</summary>
    private static void ValidateGamepad(IEnumerable<GamepadMapping> mappings, IEnumerable<ControlElement> elements,
        IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        var inputs = new HashSet<string>(elements.SelectMany(e => InputsOf(e, extensionKinds)), StringComparer.Ordinal);
        foreach (var m in mappings)
        {
            if (!inputs.Contains(m.Input))
                throw ControlStatus.InvalidInput($"The controller mapping moves '{m.Input}', which is no input of this panel.", ("input", m.Input));
            if (m.Source is not (BowireControlGamepadSources.Axis or BowireControlGamepadSources.Button))
                throw ControlStatus.InvalidInput(
                    $"The controller mapping for '{m.Input}' reads '{m.Source}'; it reads an {BowireControlGamepadSources.Axis} or a {BowireControlGamepadSources.Button}.",
                    ("input", m.Input), ("source", m.Source));
            if (m.Index is < 0 or > BowireControlGamepadSources.MaxIndex)
                throw ControlStatus.InvalidInput(
                    $"The controller mapping for '{m.Input}' names {m.Source} {m.Index}; the numbers run 0..{BowireControlGamepadSources.MaxIndex}.",
                    ("input", m.Input));
        }
    }

    /// <summary>
    /// What an element offers: a stick its x and y, a display nothing, an extension's instrument
    /// itself when its kind takes input (#1246) and else nothing, anything else itself.
    /// </summary>
    private static IEnumerable<string> InputsOf(ControlElement e, IReadOnlyDictionary<string, BowireControlElementKind> extensionKinds)
    {
        if (extensionKinds.TryGetValue(e.Kind, out var extension)) return extension.TakesInput ? [e.Id] : [];
        if (BowireControlElementKinds.Displays.Contains(e.Kind, StringComparer.Ordinal) || e.Kind.Contains('.', StringComparison.Ordinal)) return [];
        return e.Kind is BowireControlElementKinds.StickSpring or BowireControlElementKinds.StickHold ? [e.Id + ".x", e.Id + ".y"] : [e.Id];
    }

    internal static GamepadMapping ToMessage(BowireControlGamepadMapping m) => new()
    {
        Input = m.Input, Source = m.Source, Index = m.Index, Invert = m.Invert, Step = m.Step,
    };

    internal static ControlFeed ToMessage(BowireControlFeed f) => new()
    {
        Id = f.Id, Element = f.Element, Service = f.Service, Method = f.Method, Request = f.Request,
        ValuePath = f.ValuePath, Min = f.Min, Max = f.Max, Unit = f.Unit ?? "", Match = f.Match ?? "",
        Value = f.Value ?? "", Derive = f.Derive ?? "", LongitudePath = f.LongitudePath ?? "", TimePath = f.TimePath ?? "",
    };

    internal static ControlElement ToMessage(BowireControlElement e)
    {
        var message = new ControlElement
        {
            Id = e.Id, Kind = e.Kind, Label = e.Label, Orientation = e.Orientation ?? "", Centered = e.Centered, Springs = e.Springs,
            Group = e.Group ?? "", Row = e.Row, Column = e.Column,
            Waypoints = { (e.Waypoints ?? []).Select(ToMessage) },
            Guidance = e.Guidance is { } g ? ToMessage(g) : null,
            Mission = e.Mission is { } m ? ToMessage(m) : null,
        };
        foreach (var (name, value) in e.Settings ?? new Dictionary<string, string>()) message.Settings[name] = value;
        message.Transparent = e.Transparent;
        if (e.Opacity is { } opacity) message.Opacity = opacity;
        if (e.Overlay is { } o)
        {
            message.Overlay = new ControlOverlay
            {
                Over = o.Over, X = o.X, Y = o.Y, Width = o.Width, Height = o.Height, Anchor = o.Anchor ?? "", Order = o.Order,
            };
        }
        return message;
    }

    internal static ControlMission ToMessage(BowireControlMission m) => new()
    {
        Store = ToMessage(m.Store), WaypointsPath = m.WaypointsPath, WaypointTemplate = m.WaypointTemplate,
        LatitudePath = m.LatitudePath, LongitudePath = m.LongitudePath, AltitudePath = m.AltitudePath ?? "",
        Perform = ToMessage(m.Perform), Abort = ToMessage(m.Abort), Status = m.Status is { } f ? ToMessage(f) : null,
        StatePath = m.StatePath, DoneStates = { m.DoneStates ?? [] }, StoppedStates = { m.StoppedStates ?? [] },
        ContinuesWithoutOperator = m.ContinuesWithoutOperator,
    };

    private static ControlMissionCall? ToMessage(BowireControlMissionCall? c)
        => c is null ? null : new ControlMissionCall { Service = c.Service, Method = c.Method, Template = c.Template };

    internal static ControlGuidance ToMessage(BowireControlGuidance g) => new()
    {
        Forward = ToMessage(g.Forward), Lateral = ToMessage(g.Lateral), Yaw = ToMessage(g.Yaw), Vertical = ToMessage(g.Vertical),
        FullSpeedMps = g.FullSpeedMps, FullYawDegPerS = g.FullYawDegPerS, FullClimbMps = g.FullClimbMps,
        SpeedLimitMps = g.SpeedLimitMps, ArrivalToleranceM = g.ArrivalToleranceM, SlowdownM = g.SlowdownM, YawFullAtDeg = g.YawFullAtDeg,
    };

    private static ControlGuidanceAxis? ToMessage(BowireControlGuidanceAxis? a)
        => a is null ? null : new ControlGuidanceAxis { Input = a.Input, Invert = a.Invert };

    internal static ControlWaypoint ToMessage(BowireControlWaypoint w)
    {
        var message = new ControlWaypoint { Latitude = w.Latitude, Longitude = w.Longitude };
        if (w.Altitude is { } altitude) message.Altitude = altitude;
        return message;
    }

    internal static ControlBinding ToMessage(BowireControlBinding b) => new()
    {
        Id = b.Id, Input = b.Input, Service = b.Service, Method = b.Method, Template = b.Template,
        ValuePath = b.ValuePath, Min = b.Min, Max = b.Max, Neutral = b.Neutral, DeadMan = b.DeadMan,
        TargetKeyPath = b.TargetKeyPath ?? "",
        Choices = { b.Choices ?? [] },
        ChoicesFeed = b.ChoicesFeed ?? "",
        Invert = b.Invert, DeadZone = b.DeadZone,
    };

    internal static BowireControlBinding FromMessage(ControlBinding b) => new(
        b.Id, b.Input, b.Service, b.Method, b.Template, b.ValuePath, b.Min, b.Max, b.Neutral, b.DeadMan,
        string.IsNullOrEmpty(b.TargetKeyPath) ? null : b.TargetKeyPath)
    {
        Choices = b.Choices.Count > 0 ? [.. b.Choices] : null,
        ChoicesFeed = string.IsNullOrEmpty(b.ChoicesFeed) ? null : b.ChoicesFeed,
        Invert = b.Invert, DeadZone = b.DeadZone,
    };

    private static int Compare(string pluginId, string id, (string PluginId, string Id) key)
    {
        var byPlugin = string.CompareOrdinal(pluginId, key.PluginId);
        return byPlugin != 0 ? byPlugin : string.CompareOrdinal(id, key.Id);
    }

    private static string EncodeToken(string pluginId, string id)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(pluginId + KeySeparator + id)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (string PluginId, string Id) DecodeToken(string token)
    {
        try
        {
            var base64 = token.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(base64)).Split(KeySeparator);
            if (parts.Length == 2) return (parts[0], parts[1]);
        }
        catch (FormatException)
        {
        }
        throw ControlStatus.InvalidInput("page_token is not a token this server issued.", ("field", "page_token"));
    }
}

/// <summary>The gRPC face of <see cref="ControlRpc"/>; the Operate stream is added by the operation session.</summary>
internal sealed partial class ControlGrpcService(IServiceProvider services) : V1.Control.ControlBase
{
    public override Task<ListPresetsResponse> ListPresets(ListPresetsRequest request, ServerCallContext context)
        => Task.FromResult(Calls(context).ListPresets(request));

    public override Task<ListCockpitsResponse> ListCockpits(ListCockpitsRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.ListCockpits(request));

    public override Task<Cockpit> GetCockpit(GetCockpitRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.GetCockpit(request));

    public override Task<Cockpit> SaveCockpit(SaveCockpitRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.SaveCockpit(request, BowireExtensionRegistry.Shared.ControlElementKinds));

    public override Task<DeleteCockpitResponse> DeleteCockpit(DeleteCockpitRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.DeleteCockpit(request));

    public override Task<ControlDefault> GetDefault(GetDefaultRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.GetDefault(request));

    public override Task<ControlDefault> SetDefault(SetDefaultRequest request, ServerCallContext context)
        => Task.FromResult(ControlRpc.SetDefault(request));

    public override Task<CheckCockpitResponse> CheckCockpit(CheckCockpitRequest request, ServerCallContext context)
        => Calls(context).CheckCockpitAsync(request, context.CancellationToken);

    public override async Task<ControlReachability> GetReachability(GetReachabilityRequest request, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var options = services.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();
        try
        {
            return await ReachabilityRpc.GetAsync(request, BowireInvocationPipeline.ForRequest(options, http),
                BowireEndpointHelpers.ResolveServerUrl(options, http.Request), context.CancellationToken).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public override async Task Watch(WatchRequest request, IServerStreamWriter<WatchEvent> responseStream, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var options = services.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();
        await WatchRpc.RunAsync(request, m => responseStream.WriteAsync(m), BowireInvocationPipeline.ForRequest(options, http),
            BowireEndpointHelpers.ResolveServerUrl(options, http.Request),
            services.GetService<OperateSessions>() is { } sessions ? new WatchOperators(sessions, Kuestenlogik.Bowire.Auth.BowireTenancy.CurrentSubject ?? "") : null,
            context.CancellationToken).ConfigureAwait(false);
    }

    public override async Task Operate(IAsyncStreamReader<OperateClientMessage> requestStream,
        IServerStreamWriter<OperateServerMessage> responseStream, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var options = http.RequestServices.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();
        try
        {
            await OperateRpc.RunAsync(requestStream.ReadAllAsync(context.CancellationToken),
                m => responseStream.WriteAsync(m), BowireInvocationPipeline.ForRequest(options, http),
                BowireEndpointHelpers.ResolveServerUrl(options, http.Request),
                services.GetRequiredService<OperateSessions>(), services.GetRequiredService<ControlOptions>(),
                services.GetService<TimeProvider>() ?? TimeProvider.System,
                OperateOwner.From(http), http.RequestServices.GetService<Kuestenlogik.Bowire.Auth.BowireAuditLog>(),
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    // #1224: sessions the server holds.

    public override Task<ControlSession> OpenSession(OpenSessionRequest request, ServerCallContext context)
        => Calls(context).OpenSessionAsync(request, context.CancellationToken);

    public override Task<ListSessionsResponse> ListSessions(ListSessionsRequest request, ServerCallContext context)
        => Task.FromResult(SessionRpc.List(request, SessionContext(context)));

    public override Task<ControlSession> GetSession(GetSessionRequest request, ServerCallContext context)
        => Task.FromResult(SessionRpc.Get(request, SessionContext(context)));

    public override Task<TakeSessionResponse> TakeSession(TakeSessionRequest request, ServerCallContext context)
        => SessionRpc.TakeAsync(request, SessionContext(context), context.CancellationToken);

    public override Task<SetSessionResponse> SetSession(SetSessionRequest request, ServerCallContext context)
        => SessionRpc.SetAsync(request, SessionContext(context));

    public override Task<ControlSession> ReleaseSession(ReleaseSessionRequest request, ServerCallContext context)
        => SessionRpc.ReleaseAsync(request, SessionContext(context));

    public override Task<CloseSessionResponse> CloseSession(CloseSessionRequest request, ServerCallContext context)
        => SessionRpc.CloseAsync(request, SessionContext(context));

    public override Task<ControlSession> FlySession(FlySessionRequest request, ServerCallContext context)
        => Task.FromResult(SessionRpc.Fly(request, SessionContext(context)));

    public override Task<ControlSession> PauseSession(PauseSessionRequest request, ServerCallContext context)
        => SessionRpc.PauseAsync(request, SessionContext(context));

    public override Task<ControlSession> ResumeSession(ResumeSessionRequest request, ServerCallContext context)
        => Task.FromResult(SessionRpc.Resume(request, SessionContext(context)));

    public override Task<ControlSession> AbortSession(AbortSessionRequest request, ServerCallContext context)
        => SessionRpc.AbortAsync(request, SessionContext(context));

    private ControlLocalCalls Calls(ServerCallContext context) => new(services, context.GetHttpContext());

    private SessionRpc.Context SessionContext(ServerCallContext context) => Calls(context).SessionContext();
}

/// <summary>Registers gRPC with JSON transcoding for the Control service.</summary>
public sealed class BowireControlServiceContribution : IBowireServiceContribution
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddGrpc().AddJsonTranscoding();
        services.TryAddSingleton(sp =>
        {
            var section = sp.GetService<IConfiguration>()?.GetSection(ControlOptions.Section);
            // #1211: read by name first, so an unknown policy is refused naming the key and the values.
            var policy = ControlOptions.ParseTakePolicy(section?["TakePolicy"]);
            return ((section?.Get<ControlOptions>() ?? new ControlOptions()) with { TakePolicy = policy }).Validate();
        });
        services.TryAddSingleton(sp => new OperateSessions(sp.GetRequiredService<ControlOptions>().TakePolicy));
        services.AddHostedService(sp => sp.GetRequiredService<OperateSessions>());
        // #1224: registered after OperateSessions, so its shutdown neutral goes out before these close.
        services.TryAddSingleton(sp => new HeldSessions(sp));
        services.AddHostedService(sp => sp.GetRequiredService<HeldSessions>());
        services.AddTransient<IStartupFilter, OperateWebSocketsStartupFilter>();
        // #1226: the assistant's control tools, behind its AI-invokes switch.
        Tools.ControlAssistantTools.Register(services);
    }
}

/// <summary>Maps the Control service inside the workbench's route group, behind its auth gate.</summary>
public sealed class BowireControlEndpointContribution : IBowireEndpointContribution
{
    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = string.IsNullOrEmpty(basePath) ? endpoints : endpoints.MapGroup(basePath);
        group.MapGrpcService<ControlGrpcService>();
        OperateSocket.Map(endpoints, basePath);
    }
}
