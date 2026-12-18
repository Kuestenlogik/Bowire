// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// Where the vehicle is, as an element's feeds read it: its own latitude and
/// longitude; the altitude its own, else a feed for altitude on the same call
/// (an altimeter beside the map). The rule control-route.js applies in the panel.
/// </summary>
internal static class RouteFeeds
{
    public static (ControlFeed? Latitude, ControlFeed? Longitude, ControlFeed? Altitude) For(ControlElement element, IEnumerable<ControlFeed> feeds)
    {
        ArgumentNullException.ThrowIfNull(element);
        var all = feeds.Where(f => f.Derive.Length == 0).ToList();
        ControlFeed? Own(string value) => all.FirstOrDefault(f => f.Element == element.Id && f.Value == value);
        var latitude = Own("latitude");
        var altitude = Own("altitude");
        if (altitude is null && latitude is not null)
        {
            altitude = all.FirstOrDefault(f => f.Value == "altitude" && f.Service == latitude.Service
                && f.Method == latitude.Method && Request(f) == Request(latitude));
        }
        return (latitude, Own("longitude"), altitude);
    }

    /// <summary>The fly message for <paramref name="element"/>'s route: the waypoints given, else its own; its guidance unless one is given; its mission; its position feeds.</summary>
    public static OperateFly Fly(ControlElement element, IEnumerable<ControlFeed> feeds, IEnumerable<ControlWaypoint> waypoints, ControlGuidance? guidance)
    {
        ArgumentNullException.ThrowIfNull(element);
        var fly = new OperateFly { Element = element.Id, Guidance = guidance ?? element.Guidance, Mission = element.Mission };
        var route = waypoints.ToList();
        fly.Waypoints.AddRange(route.Count > 0 ? route : element.Waypoints);
        var (latitude, longitude, altitude) = For(element, feeds);
        if (latitude is not null) fly.Latitude = latitude;
        if (longitude is not null) fly.Longitude = longitude;
        if (altitude is not null) fly.Altitude = altitude;
        return fly;
    }

    /// <summary>
    /// The element whose route to fly: <paramref name="elementId"/>, or with none
    /// named the one element with a route (guidance or a mission). Null with
    /// what is wrong otherwise.
    /// </summary>
    public static (ControlElement? Element, string? Problem) Element(IEnumerable<ControlElement> elements, string? elementId)
    {
        var all = elements.ToList();
        if (!string.IsNullOrEmpty(elementId))
        {
            var named = all.FirstOrDefault(e => string.Equals(e.Id, elementId, StringComparison.Ordinal));
            return named is null ? (null, $"No element '{elementId}' in this cockpit.") : (named, null);
        }
        var routes = all.Where(e => e.Guidance is not null || e.Mission is not null).ToList();
        return routes.Count switch
        {
            1 => (routes[0], null),
            0 => (null, "The cockpit has no element with a route (guidance or a mission): it cannot fly a route."),
            _ => (null, $"Name the element to fly: {string.Join(", ", routes.Select(e => e.Id))}."),
        };
    }

    private static string Request(ControlFeed f) => string.IsNullOrWhiteSpace(f.Request) ? "{}" : f.Request;
}
