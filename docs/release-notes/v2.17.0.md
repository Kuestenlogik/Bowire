---
# The release's `#` heading: a sentence about this delivery, not the version.
title: The vehicle on the map, flying routes
version: 2.17.0
---

2.17 puts the vehicle on a map in the control panel and lets it fly a route over it: by stick guidance where the target takes only stick input, or as a mission where the target flies routes itself. The rail is reworked around three steps (prepare, watch, operate); taking control is refused while a plugin says the target is not there, and a mission the device flies on survives losing the operator. The control stream is renamed Operate, and taking control is now answered by the server, which changes the wire for clients of that stream.

## Highlights

### Take control only of a target that is there (#1215)
A plugin can now say whether a target application and its services are there (`IBowireReachability`, asked through the invocation pipeline). The control panel then disables **Take control** while the target is unreachable, with the reason and a **Check again** button, warns in the bar when the target goes away while in control, and greys out the elements and instruments whose service has no connection. A plugin that cannot tell changes nothing. On the wire: `GetReachability` (`POST /api/v1/control:reachability`), `services` on `Watch` with a `reachability` event, and on the Operate stream `taken`, `takeRefused` and `reachability`. A client of the Operate stream waits for `taken` before it sends input: input sent earlier is ignored. See [Reachability](../architecture/control-panel.md#reachability).

### The vehicle on a map in the control panel (#1195)
A cockpit can show the vehicle on a map, fed by a latitude, a longitude and a heading, like the flight instruments. The map follows the vehicle until the user pans, keeps a track of `Bowire:MapTrackSeconds`, and greys the vehicle out when its stream ends. It comes with `Kuestenlogik.Bowire.Map`; see [Control panel](../architecture/control-panel.md#the-vehicle-on-a-map).

### Flying the route (#1207)
A map's route can now be flown where the target takes only stick input. The Route tab sets which sticks guidance moves and how the vehicle answers them; operating, the map's **Fly** button flies the route on the operation in control, with pause, resume and abort, the waypoint being flown to marked, and the distance to it shown. Every end puts the guided sticks to neutral, and moving one of them by hand takes over. New settings: `Bowire:Control:RouteFixTimeoutMs` and `RouteProgressMs`.

### A mission that outlives the operation (#1210)
A device that flies its mission on when the ground link goes says so in its preset (`continues_without_operator` on the mission). For such a mission, releasing control, the dead man or a lost operation no longer abort it: the route reads *autonomous*, and Watch says to take control to abort it. Aborting is an intervention, so it needs control: with control taken, the map's **Abort** sends the operation's abort with the mission, and a refused abort shows the target's message while the mission flies on (#1214). Taking control sends nothing to the target until a control moves. Without the declaration nothing changes. See [A route the target flies itself](../architecture/control-panel.md#a-route-the-target-flies-itself).

### Prepare, watch, operate (#1209)
The control rail no longer keeps its pickers in view while flying. **Prepare** picks the cockpit and checks what is ready (target, bindings, feeds delivering, a position, the controller); **Watch** shows the deck live and sends nothing, the controls previewing where they stand; **Operate** is the deck in control under a bar with Release control. Esc releases control from anywhere, and every way out of operating lands in Watch with the reason. Taking control puts every stick and lever at its neutral, and a controller's throttle or latching stick left away from neutral is held until it passes through it. The screen stays awake while operating, and a reload opens the cockpit in Watch. See [Prepare, watch, operate](../architecture/control-panel.md#prepare-watch-operate).

### A route the target flies itself (#1208)
Where the target flies routes on its own, a map element can name a mission: Fly then stores the route on the target, performs it and follows its status, and Abort, the dead man or a lost operation call the mission's abort. Every method and shape comes from the preset. See [A route the target flies itself](../architecture/control-panel.md#a-route-the-target-flies-itself).

### A route on the map (#1206)
While designing a cockpit, clicks on its map set waypoints, drawn as a numbered, dashed route; points can be dragged and removed, and the cockpit saves them.

### Instruments read when a message was taken (#1200)
A feed can name where its messages say when they were taken. Climb rates, ground speeds and courses are then worked out over those times, so a stream that replays a backlog when it opens no longer throws a needle off, and an old message never moves an instrument back. See [Derived values](../architecture/control-panel.md#derived-values).

### Operating and designing a cockpit are separate (#1202)
**Design** opens the configuration in a side panel beside the deck, in tabs for elements, bindings, feeds, controller and route, with saving there too; control can be taken once designing is done. See [Designing](../architecture/control-panel.md#designing).

### Groups and rows on the deck (#1203)
Elements can be gathered in framed, titled groups (Flight, Gimbal, Instruments) and placed by row and column within them, so the deck reads the way the cockpit is flown. While designing, elements are moved by dragging them or with the arrow keys (#1204). See [Designing](../architecture/control-panel.md#designing).

### A button can send a fixed command (#1201)
A binding whose min equals its max sends that one value, so a button can send a fixed command, such as turning a gimbal to face forward. Until now the panel refused to take control with such a binding.
A binding's value path now also goes through list entries (`AxisRotations[0].Angle[0]`), as a feed's does (#1205).

## Fixes along the way

- A default cockpit that finished loading late no longer replaces the cockpit the user had opened meanwhile, and a panel change stops the previous panel's feeds at once, so a message still in flight is not read as the new panel's (#1197).
- The map's track keeps one point per 100 ms and nothing while the vehicle stands still, so it no longer lags behind the vehicle on a fast position stream (#1198).
- A lost connection to Bowire no longer claims that the server sent neutral values: the panel cannot see that, and says what a running Bowire does instead.

## Breaking changes

### Take is answered before input counts (#1215)

On the Operate stream, `take` no longer puts the operation in control at once: the server answers `taken`, or `takeRefused { reason }` while the target is unreachable or Bowire is stopping, and input sent before `taken` is ignored. A client of the Operate rpc or its WebSocket form waits for `taken` before it sends input.

### The Drive stream is now Operate (#1216)

The control service's bidirectional stream is named after the rail's Operate stage: `bowire.control.v1.Control/Drive` is now `Control/Operate`, and every `Drive*` message is `Operate*` (`OperateClientMessage`, `OperateServerMessage`, `OperateOpen`, `OperateRoute` …) with unchanged field numbers. Its WebSocket form moved from `/api/v1/control/drive` to `/api/v1/control/operate`. A mission's `continues_without_drive` is now `continues_without_operator` (field 13 unchanged; `ContinuesWithoutOperator` on the preset's mission). There are no aliases: a client of the old names needs the new ones.

### Take and release control instead of arm and disarm (#1213)

The control panel says **Take control** and **Release control** where it said Arm and Disarm: arming is what a vehicle does with its motors, and a preset may well offer that as a button. On the wire, the client message `arm` (`DriveArm`) is now `take` (`OperateTake`, the same field number 4; #1216 renamed the stream): a client of the Operate rpc or its WebSocket form sends `{"take":{}}` instead of `{"arm":{}}`. The refusal of a route flown without it reads "take control first". Locale keys moved with it (`control.arm` → `control.take`, `control.disarm` → `control.release`, `control.state.armed` → `control.state.inControl` and their hints); a translation overriding the old keys needs the new ones.
