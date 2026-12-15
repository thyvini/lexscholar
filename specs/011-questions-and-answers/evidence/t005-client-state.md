# T005 Evidence — Pure Elmish Q&A Client State + Portuguese Copy

## Scope delivered

- `src/LexScholar.Client/Questions.fs` — pure Elmish Q&A state machine (no
  HTTP/JS/DOM I/O; effects as data):
  - DTOs matching `contracts/http-api.yaml`: `ScopeChoice`, `PreviewPassage`,
    `QaCoverage`, `QaProvenance`, `QaCitationStatus`, `QaCitation`, `QaPoint`,
    `QaEntry`, `ConfirmationPreview`, `AskOutcome`.
  - `Model` with `AskRequest`/`LoadRequest` stale-response counters,
    `PendingConfirmation`, `NoEvidenceCoverage`, `ProviderNotConfiguredNotice`,
    inline `ConfirmingDeleteId`/`DeletingId`, and `Error : string option`.
  - Effects as data: `LoadHistory`, `SubmitQuestion` (with `confirmSend` and
    optional exact `approvedPassages`), `CancelAsk`, `DeleteEntry`.
  - Messages: `SetActiveProject`, `Refresh`, `SetScope` (ignored while
    asking), `UpdateQuestionDraft`, `Submit` (local validation via
    Domain `QuestionText.create`: trimmed non-empty, ≤1,000 chars, no NUL;
    draft preserved on error), `ConfirmSend` (only from a pending preview,
    sends the preview's exact passages),
    `CancelConfirmation` (preserves draft), `CancelInFlight`,
    `AskCompleted` (drops stale `request <> AskRequest`; `Answered`
    prepends/updates + selects and clears the draft, `NoEvidence`/
    `NeedsConfirmation`/`ProviderNotConfigured` preserve the draft,
    `ProviderChanged`/`Failed` set the error), `ProviderConfigChanged`
    (cancels/clears stale ask or preview), `HistoryLoaded` (drops stale
    loads, preserves selection if still present else selects first),
    `SelectEntry`, `RequestDelete`/`CancelDelete`/`ConfirmDelete`/
    `EntryDeleted` (removal selects the next entry).
  - Registered in `LexScholar.Client.fsproj` after `Notebook.fs` and before
    `FailureTexts.fs`.
- `src/LexScholar.Client/Texts.fs` — Brazilian Portuguese Q&A copy
  (`questions*`): scope labels (`Projeto ativo`/`Documento`/`Biblioteca`),
  ask/confirmation/no-evidence/AI-notice/coverage/provenance/delete texts,
  citation-status strings, and validation/provider error texts via
  `questionsValidationError`.
- `src/LexScholar.Client/FailureTexts.fs` — `questionsValidationError`,
  `questionsCode` (HTTP problem code + optional reason → Portuguese,
  generic fallback for unrecognized codes), and
  `questionsCitationStatusText` delegating to `Questions.citationStatusText`
  (the status-text helper lives in `Questions.fs`, not `Texts.fs`, because
  `Texts.fs` compiles before `Questions.fs`).
- `tests/LexScholar.Client.Tests/QuestionsStateTests.fs` (15 tests, tagged
  `Trait("Task", "T005")`) plus a new `LexScholar.Client.Tests` test project
  (referencing the client directly, including `RunnerSmoke.fs`), registered
  in its `.fsproj` and added to `LexScholar.sln` so CI runs it. Note: this
  repository previously kept Elmish state tests inside the Browser.Tests
  project; F011 T005 explicitly specifies the dedicated Client.Tests path.

`App.fs` and `tasks.md` were deliberately not modified (App seam is T006;
tasks.md is ticked after rebasing).

## RED

```
dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release --filter-trait 'Task=T005'
```

Failed to compile: `Questions` module, its types, effects and the new
Portuguese texts did not exist yet (FS0039 undefined `update`/`Effect`/
`ScopeChoice`/fields). This is the expected RED for a new module.

## GREEN

```
dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release --filter-trait 'Task=T005'
```
Result: 15 total, 0 failed, 0 skipped.

```
dotnet restore LexScholar.sln -warnaserror
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
scripts/check.sh T005
```
Result: full solution builds with zero warnings; `scripts/check.sh T005`
reports 75 total, 0 failed, 0 skipped. The 75 combines this slice's 15
Client.Tests with pre-existing F010 tests tagged `T005` inside the
Browser.Tests project (the trait is feature-scoped by convention but shared
as a bare task id). CI (`build-and-test`, both native lanes) is the
authoritative full-suite run for the PR head.

## Coverage highlights

- Local validation (blank / >1,000 chars / NUL) preserves the draft and emits
  no effect; editing the draft clears validation errors.
- Double-submit and `ConfirmSend`-while-asking guards; `CancelInFlight`
  bumps the counter so the late response is discarded as stale (no sleeps —
  deterministic request-counter handshake).
- Cloud preview → `ConfirmSend` emits exactly the previewed
  `(DocumentId, PageNumber)` pairs with `confirmSend = true`.
- Project switches and provider-config changes fence in-flight asks and
  clear stale confirmation/no-evidence/delete state.
- History refresh preserves selection across citation-status changes and
  falls back to the first entry when the selection disappears.
- Inline delete: request/cancel/confirm-once, failure keeps the entry,
  success removes only that entry and selects the next one.
- Every Portuguese validation/provider text and citation-status badge is
  asserted against `Texts`/`FailureTexts`.

## Limitations / handoff to T006

- No view or HTTP seam in this slice: T006 consumes `Model`/`Message`/
  `Effect` here, renders `PendingConfirmation` as the cloud preview dialog,
  maps HTTP problem codes through `FailureTexts.questionsCode`, and turns
  effects into `POST /api/questions/ask` / history / delete calls feeding
  `AskCompleted`/`HistoryLoaded`/`EntryDeleted` back as messages.
- `LoadHistory` always carries `Some scope`; the App seam may pass the
  scope filter straight to `GET /api/questions`.
