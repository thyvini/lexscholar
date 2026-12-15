# Product vision and roadmap

LexScholar is a local workspace for one researcher to organize research
projects and a shared PDF library. It helps the researcher work with sources
and their summaries. Linux x86-64 and macOS ARM64 are supported platforms, with Firefox and
Chromium as supported browsers (verified in dual-lane CI on Ubuntu 24.04.5 LTS
x86-64 and macOS 15.8.2 ARM64, and in owner physical-machine smoke on macOS
26.6.2 ARM64; see [`local-workspace.md`](../local-workspace.md) and
[`specs/012-extend-platform-support/tasks.md`](../../specs/012-extend-platform-support/tasks.md)).
Untested OS versions, Intel Macs and Windows are not supported.
The authoritative behavior of shipped features remains in their
specifications and the codebase guide, not in this roadmap.

## Direction

The following is the owner's v0.5.3 direction, not an implementation
specification or approval of every design decision:

| Feature | Direction | Status |
| --- | --- | --- |
| F007 | Read-only Google Docs | Complete in v0.6.0 (`T001`–`T010`). |
| F008 | Large PDFs and local retrieval | Complete in v0.7.0 (`T001`–`T012`). |
| F009 | Self-contained email readings taking 10–15 minutes | Planned direction; specify the boundary before implementation. |
| F010 | Notebook | Complete in v0.8.0 (`T001`–`T011`). |
| F011 | Questions and answers | Complete on `release/0.9.0` (`T001`–`T010`, pending release). |

Mobile and cloud work are outside the current direction. This is not permission
to add either to a feature. A future feature's approved specification decides
its actual scope; the roadmap does not create privacy, data-retention or
integration commitments.

The owner decides new scope and publication. See
[`decision-log.md`](decision-log.md) for delegated product authority.
