# T007 — published Linux journey (partial)

- Candidate: locally built native Linux archive from this branch, extracted into a disposable private root; Chromium and Firefox use separate roots and the synthetic `valid.pdf` fixture. No account or external summary request.
- Sensitivity: temporarily append one byte to the expected fixture bytes; `scripts/check.sh T007` fails the original-byte assertion in both browsers (2 failures, 0 skipped). The mutation was removed.
- GREEN: `scripts/check.sh T007` — 161 tests passed, 0 failed, 0 skipped after removing the mutation, including the SIGTERM restart path.
- The journey creates and associates a document, opens its original, checks a second process is refused, restarts, exports and compares the PDF, confirms library deletion and restarts with the export intact. The bundled browsers' PDF navigation is checked; native PDF viewer rendering is not established.
- Full-suite dual-lane CI ([PR #220](https://github.com/thyvini/lexscholar/pull/220), [run 47259576660](https://github.com/thyvini/lexscholar/actions/runs/47259576660)): `PublishedWorkspaceJourneyTests` ran against each lane's CI-supplied `LEXSCHOLAR_CANDIDATE_ARCHIVE` in both Chromium (`1248`) and Firefox (`1555`) on `Ubuntu 24.04.5 LTS` (`x86_64`) and `macOS 15.8.2` `24H232` (`arm64`), passing as part of `1,211/1,211` tests (`0` skipped) on each lane. See [T008 dual-lane CI evidence](t008-dual-lane-ci.md).
- Owner physical Apple Silicon smoke (T009) and final support guidance (T010) remain open; no macOS support claim is made yet.
