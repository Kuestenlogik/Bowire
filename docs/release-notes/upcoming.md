---
# The release's `#` heading: a sentence about this delivery, not the version.
title: <what this delivery is about — under 60 chars; v1.6.1 style>
version: 2.17.0
---

<One-sentence summary of what the release is about. Sets the frame
before Highlights drops into specifics.>

## Highlights

### The vehicle on a map in the control panel (#1195)
A cockpit can show the vehicle on a map, fed by a latitude, a longitude and a heading, like the flight instruments. The map follows the vehicle until the user pans, keeps a track of `Bowire:MapTrackSeconds`, and greys the vehicle out when its stream ends. It comes with `Kuestenlogik.Bowire.Map`; see [Control panel](../architecture/control-panel.md#the-vehicle-on-a-map).

## Breaking changes

Each change has been on a back-compat ramp through the prior minor and
is removed in this release.

### <Title of the breaking change> (#issue)

<What changed on the wire / API / package surface, what to do to migrate.>

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
