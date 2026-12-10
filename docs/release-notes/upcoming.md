---
# The release's `#` heading. A sentence about this delivery, not the version.
title: <fill in before the tag>
version: 2.15.0
---

<One-sentence frame for what 2.15 is about. Replaces this placeholder
before the tag.>

## Highlights

<!-- Add a section per landed feature as the work merges. Pattern —
note the example heading is indented so the placeholder detector in
release.yml (which counts lines matching `^### `) does not mistake this
template for a filled-in body:

  ### <headline> (#issue)
  <2-4 sentences>
-->

### A control panel that drives a target live (#1185)
The new control rail flies a drone, aims a gimbal or zooms a camera from the workbench. Named sticks, levers, steppers, switches and buttons send values through method calls while the panel is armed; the server fills each call's template and, when the tab freezes, closes or loses its connection, sends neutral values within a quarter of a second. One target is driven by one session at a time. See [Control panel](../architecture/control-panel.md).

### Cockpits: saved, named, one of them the default (#1186, #1187)
A cockpit — its elements, bindings, instruments and controller mappings — is saved per workspace under a name, and one cockpit or plugin preset opens by default. Binding a method picks it from discovery and builds the template and value path from its request schema.

### Instruments fed by streaming methods (#1188)
Readouts, gauges, dials and lamps show a value from what a streaming method reports — the altitude from a position stream, the yaw from an axis stream — over one stream for the whole panel, while the rail is shown.

### A game controller drives the panel (#1189)
A gamepad or joystick moves the same elements as the on-screen controls, mapped axis by axis and button by button and saved with the cockpit. Dead zone, rate limit and dead man apply alike; a controller that disconnects lets go.

## Breaking changes

<!-- Each change has been on a back-compat ramp through the prior minor
and is removed in this release. Add a section per breaking change, with
the migration path. -->

## Acknowledgements

<!-- Optional. Names of contributors who exercised rc / reported. -->
