---
# The release's `#` heading. A sentence about this delivery, not the version.
title: Flight instruments in the cockpit, and plugins that bring their own
version: 2.16.0
---

2.16 puts real flight instruments into the control panel and opens the panel to plugins. An attitude indicator, altimeter, heading indicator, speed indicator and vertical speed indicator show what a target reports. They come in a package of their own, so a host takes them or leaves them. Any UI extension can add element kinds the same way, and a feed can derive what it shows: a climb rate from an altitude, a ground speed and course from successive positions.

## Highlights

### Flight instruments for the control panel (#1194)
The new package `Kuestenlogik.Bowire.Control.Instruments` adds an attitude indicator, altimeter, heading indicator, speed indicator and vertical speed indicator, drawn in SVG. Values arrive in SI units; the feed's unit picks the display (ft, km/h, kn, ft/min). An instrument raises its off flag when a value is missing or its stream ended or failed. The workbench bundle includes the package; a host embedding Bowire adds it only if it wants the instruments. See [Control panel](../architecture/control-panel.md#flight-instruments).

### Element kinds from UI extensions (#1193)
A UI extension declares control element kinds in its descriptor (`IBowireUiExtension.ControlElements`) and draws them through `BowireExtensions.registerControlElement`. An instrument of several values, such as roll and pitch, takes each from a feed of its own. The host refuses a cockpit element of a kind no loaded extension declares; a stored cockpit whose extension is gone still loads and says what is missing.

### Derived feed values (#1193)
A feed can show the rate of its value, or the ground speed and course computed from a latitude and longitude. The host stamps each message with its receive time (`FeedMessage.received_at`) and the panel derives over a half-second window, so a needle does not jitter at sixty messages a second.

### Add control: a gallery of every element kind (#1193)
One "Add control" button replaces the row of per-kind buttons. It opens a gallery with a preview of every element kind, built-in and from extensions, and adds the one picked.

## Fixes along the way

- The control panel no longer grows wider than the window when the feed table gains columns; the table scrolls within itself.
- Input offered while the panel is disarmed is dropped, not sent once it is armed again.
- The release build pins nfpm with its checksum instead of looking up the latest version unauthenticated.

## Breaking changes

None. `BowireControlFeed` keeps the constructor plugins built against 2.15 call; its new fields are init properties.
