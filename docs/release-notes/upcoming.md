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

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
