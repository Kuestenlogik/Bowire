---
# The release's `#` heading: a sentence about this delivery, not the version.
title: <what this delivery is about — under 60 chars; v1.6.1 style>
version: 2.21.0
---

<One-sentence summary of what the release is about. Sets the frame
before Highlights drops into specifics.>

## Highlights

### Secrets stay out of the reports (#584)

The values passed with `--secret` or `--secret-file` were already masked on the terminal and in JUnit, SARIF and annotations. Now the HTML report of a test run or a flow run and the snapshot files a flow writes mask them too, so a report can be shared without leaking a token. A masked snapshot keeps matching, because the response is masked the same way before it is compared.

### A plugin's binding can turn its input around

A plugin's control preset can now set `Invert` and `DeadZone` on a binding, as the panel's own bindings already could. A target whose positive direction is the stick's negative one, such as a gimbal that tilts down on a positive rate, gets the stick the right way round.

### A call that failed to run counts as an error in JUnit

The JUnit report of `bowire test` wrote a call that threw (an unreachable service, a missing plugin) as an `<error>`, but counted it under `failures` and always said `errors="0"`. CI reporters that read the counts showed it as a failed assertion. It now counts under `errors`, as the flow report already did.

### A channel's `done` comes last

When a plugin closed a duplex channel because of a message it had just received, the workbench channel (`/api/v1/channel`) could send `done` before the `sent` for that message, or leave the `sent` out. `done` now always follows the acknowledgement. The Python SDK's conformance run against the released CLI found it.

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
