---
# The release's `#` heading. A sentence about this delivery, not the version.
title: <fill in before the tag>
version: 2.13.0
---

<One-sentence frame for what 2.13 is about. Replaces this placeholder
before the tag.>

## Highlights

<!-- Add a section per landed feature as the work merges. Pattern —
note the example heading is indented so the placeholder detector in
release.yml (which counts lines matching `^### `) does not mistake this
template for a filled-in body:

  ### <headline> (#issue)
  <2-4 sentences>
-->

### A plugin brings security checks for its protocol (#1119)
A protocol plugin can contribute checks to the OWASP scan by implementing `IBowireSecurityChecks`.
`bowire scan` and the workbench's scan run them next to the built-in probes, and each result lands under the OWASP entry it names, in the coverage table, the report and SARIF.
In the workbench an embedded plugin checks its own host, for example how an Akka.NET actor system is exposed.

## Breaking changes

<!-- Each change has been on a back-compat ramp through the prior minor
and is removed in this release. Add a section per breaking change, with
the migration path. -->

## Acknowledgements

<!-- Optional. Names of contributors who exercised rc / reported. -->
