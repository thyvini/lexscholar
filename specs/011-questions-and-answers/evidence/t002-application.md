# Evidence: F011 T002 — Q&A Application Workflows

- **Task**: `T002` (`$183`)
- **Branch**: `feat/f011-qa-application`
- **Files**:
  - `src/LexScholar.Application/Questions.fs` (+ registration in `src/LexScholar.Application/LexScholar.Application.fsproj`, after `Notebook.fs`)
  - `tests/LexScholar.Application.Tests/QuestionsWorkflowTests.fs` (+ registration in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`)

## Verification

- **RED**: Added `QuestionsWorkflowTests.fs` tagged `[<Trait("Task", "T002")]` and registered it before implementing `Questions.fs`; `dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-trait 'Task=T002'` failed as expected (missing `LexScholar.Application.Questions` module). A first GREEN attempt also exposed two real defects that the tests caught: an F# dictionary-indexer assignment (`merged[key] = ...` parsed as a comparison/get instead of `merged.[key] <- ...`, throwing `KeyNotFoundException` in multi-term merging) and an FS3511 non-statically-compilable task state machine in `ask` (restructured to a flat `task { let! ...; return match ... }` plus a `completeSafely` helper, so the `-warnaserror` build stays warning-free).
- **GREEN**:
  - Command: `dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-trait 'Task=T002'`
  - Result: passed (41 total in the filtered run, 0 failed, 0 skipped — includes the new `QuestionsWorkflowTests` cases plus pre-existing `T002`-tagged tests in `RetrievalTests`/`NotebookWorkflowTests`).
  - Command: `dotnet build LexScholar.sln -c Release -warnaserror`
  - Result: passed with zero warnings/errors.
  - Command: `scripts/check.sh T002`
  - Result: `Tests: 104 total, 0 failed, 0 skipped.`
- **Coverage**: blank/NUL/overlong question rejection before any scope/retrieval work; unknown project, unknown document and pending-deletion document scope; zero-term and no-match `NoEvidence` short-circuit with coverage snapshot (zero retrieval for zero terms, hence zero AI calls when the caller honors `NoEvidence`); AND-first then per-term fallback merging ranked by `(matchedTermCount DESC, bestRank ASC, DocumentId ASC, PageNumber ASC)` with pending-deletion exclusion and library-first file names; document-scope file-name snapshot; no fallback once AND returns `>= EvidenceSelection.maximumPassages` hits; `verifyApprovedPassages` exact-set/non-empty/distinct/bound checks; `ask` happy path with fabricated-citation dropping and provenance stamping, `insufficientEvidence=true` with empty points, `ServiceFailure`, `UnusableOutput`, and cancellation before/during the service call and via `OperationCanceledException` (never inserting); `listEntries` scope verification/filtering and `CreatedUtc DESC, Id ASC` ordering; dynamic `Available | Unassociated | DocumentDeleted` resolution in `resolveCitation`/`findEntry`/`listEntries`; `findEntry`/`deleteEntry` `EntryNotFound` handling.
- **Notes / deviations**:
  - `Summarize.ServiceError` has no `Cancelled` case in this codebase (it is `Unreachable | ErrorStatus | RateLimited | Redirected | TimedOut | UnusableOutput`), so `ask` surfaces cancellation through the token (checked before the call, after it, and again before persisting) and through `OperationCanceledException`; every other service error maps to `QaError.ServiceFailure`. The observable contract (no insert after cancellation, `QaError.Cancelled`) is unchanged.
  - `verifyApprovedPassages` performs the exact-set check against a freshly prepared evidence set; the pending-deletion re-check belongs to `prepareEvidence`, which the caller re-runs on cloud confirmation per `research.md` §3.
  - `bestRank` is the lowest hit position across the AND and per-term searches in which a passage appeared; an AND hit counts as matching every AND term.
- **CI**: To be verified on the PR against `release/0.9.0` (`linux-x64` + `macos-arm64` full suite + `gpt-review`).
