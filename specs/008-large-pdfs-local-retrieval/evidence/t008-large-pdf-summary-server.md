# Verification Evidence — F008 T008 (Server SummaryEndpoints SelectedPages & Large-PDF Contract Tests)

- **Branch**: `feat/f008-large-pdf-summary-server`
- **Scope**: `src/LexScholar.Server/SummaryEndpoints.fs`, `tests/LexScholar.Server.Tests/LargePdfSummaryContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## GREEN

Command (SDK 10.0.116, which ships the `Microsoft.AspNetCore.App` shared framework):
```sh
dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release -warnaserror
XDG_DATA_HOME=/tmp/xdg dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-trait 'Task=T008'
```

Result:
- Build: 0 warnings, 0 errors.
- `Aprovado! total: 9, falhou: 0, ignorados: 0`.

The branch head was also exercised with the full non-browser solution suite
(`--filter-not-trait 'Category=Browser'`) at 851/852 before the `FakeChatService`
script fix and 855/855 after T008 merged into the T011 branch (see T011 evidence).

## Notes

- `FakeChatService` numbers calls from 1 (`Interlocked.Increment`), but the new
  test scripted the hallucinated answer for call `0`, so the first request
  received the regeneration answer instead: the saved summary then had one
  point and zero omitted points, and the `omittedPoints = 1` assertion failed.
  The script now answers `answerV1` on call `1`. The production path was
  unaffected; the assertion that the hallucinated page-1 citation is dropped
  now actually runs.
- This branch is stacked on `feat/f008-retrieval-server` (T005) and was merged
  with its tip before opening the PR.

## Review round 1 (PR #266, `gpt-review · muse-ember-1.1-free`)

Verdicts on the findings:

- **P1 (must fix)** — `SummaryEndpoints.fs`: `selectedPages` values below 1 were
  rejected during JSON parsing, before the running-job/provider/association
  checks, while values above `PageCount` waited for `PageSelection.validate`.
  The contract orders range checks after the existing-summary check, so
  `[0]` with an existing summary must answer 200, not 400. Fixed: parsing now
  only validates the JSON shape; emptiness, range and count all run through
  `PageSelection.validate` at step 4. New assertion 5b in
  `LargePdfSummaryContractTests` posts `{"selectedPages":[0]}` to a document
  with a saved summary and expects 200. Sensitivity: with the old parse, that
  request returned 400 and the assertion fails.
- **P2 (must fix)** — the unreadable-subset coverage only exercised `no_text`;
  `not_enough_text` was untested. Fixed with a third PDF page (116) that has a
  text layer under the 200-character readability floor and assertion 3b
  (`422 not_enough_text`).
- **P2 (accepted risk)** — `Endpoints.fs` calls `indexer.StopAsync()` with
  `GetAwaiter().GetResult()` on `ApplicationStopping`. `StopAsync` already
  swallows `OperationCanceledException` and the call runs once, on the
  shutdown thread of a single-process local host; worker faults are reported
  through the indexer's `onFailure` logger rather than escaping the task. A
  hosted-service drain would be cleaner, but it is outside this task and the
  deadlock/fault surface is negligible here. Revisit if the indexer ever gains
  a synchronous shutdown dependency.

## Review round 2 (PR #266, `gpt-review · muse-ember-1.1-free`)

- **P1 (must fix)** — round 1 over-corrected: emptiness and the 100-unique-page
  cap are structural checks the contract places at step 2, before the
  job/provider/association checks, while only the range against
  `document.PageCount` belongs at step 4. Parsing now rejects `[]`
  (`empty_selection`) and more than 100 distinct pages
  (`too_many_selected_pages`) itself and defers just the range. Assertions 5b
  cover both on a document with a saved summary, and 5c keeps the step-4
  assertion for `[0]`. Sensitivity: with the round-1 parse, 5b returns 200 and
  fails; with the original parse, 5c returns 400 and fails.

## Review round 3 (PR #266, `gpt-review · muse-ember-1.1-free`)

`VERDICT: approve`, `COVERAGE: complete`, no findings.
