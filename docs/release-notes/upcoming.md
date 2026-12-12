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

### A route on the map (#1206)
While designing a cockpit, clicks on its map set waypoints, drawn as a numbered, dashed route; points can be dragged and removed, and the cockpit saves them. Flying the route comes next.

### Instruments read when a message was taken (#1200)
A feed can name where its messages say when they were taken. Climb rates, ground speeds and courses are then worked out over those times, so a stream that replays a backlog when it opens no longer throws a needle off, and an old message never moves an instrument back. See [Derived values](../architecture/control-panel.md#derived-values).

### Operating and designing a cockpit are separate (#1202)
The control rail opens for flying: the deck and Arm, nothing else. **Design** opens the configuration in a side panel beside the deck, in tabs for elements, bindings, feeds and controller, with saving there too; arming waits until designing is done. See [Control panel](../architecture/control-panel.md#operating-and-designing).

### Groups and rows on the deck (#1203)
Elements can be gathered in framed, titled groups (Flight, Gimbal, Instruments) and placed by row and column within them, so the deck reads the way the cockpit is flown. While designing, elements are moved by dragging them or with the arrow keys (#1204). See [Operating and designing](../architecture/control-panel.md#operating-and-designing).

### A button can send a fixed command (#1201)
A binding whose min equals its max sends that one value, so a button can send a fixed command, such as turning a gimbal to face forward. Until now the panel refused to arm with such a binding.
A binding's value path now also goes through list entries (`AxisRotations[0].Angle[0]`), as a feed's does (#1205).

## Breaking changes

Each change has been on a back-compat ramp through the prior minor and
is removed in this release.

### <Title of the breaking change> (#issue)

<What changed on the wire / API / package surface, what to do to migrate.>

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
