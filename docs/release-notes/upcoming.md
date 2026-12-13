---
# The release's `#` heading: a sentence about this delivery, not the version.
title: <what this delivery is about — under 60 chars; v1.6.1 style>
version: 2.18.0
---

<One-sentence summary of what the release is about. Sets the frame
before Highlights drops into specifics.>

## Highlights

### <Headline of the first major change> (#issue)

<2-4 sentences. What changed, why it matters to the user, where to
look in the docs / settings.>

### <Headline of the second major change> (#issue)

<...>

## Fixes along the way

- **Control panel (#1217).** A second Take control while the first is being checked joins it, so a client gets one answer. A take whose check comes back while the panel closes takes nothing. A plugin whose reachability watch throws while its enumerator is created or disposed reads as unknown and no longer leaves a fault unobserved. A greyed toggle or stepper keeps its state on screen, and a button let go after its service went away still sends its release. Editing a binding's service in the designer keeps the instruments' readings. The checklist says "Not connected: <reason>" instead of repeating "Target:".

## Breaking changes

Each change has been on a back-compat ramp through the prior minor and
is removed in this release.

### A target is claimed at Take control, not when the operation opens (#1211)

Opening an operate session no longer claims its targets, and a second session on a held target no longer fails with `FAILED_PRECONDITION` / `CONTROL_TARGET_BUSY`. It opens, and its `take` is answered with `take_refused`, naming the target. The claim ends with control (dead man, lost stream, shutdown) and when the session closes. `Bowire:Control:TakePolicy` (`OnePerTarget`, the default, or `Shared`) decides whether a take on a held target is refused. An API client that read `CONTROL_TARGET_BUSY` from the open reads `take_refused` from the take instead.

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
