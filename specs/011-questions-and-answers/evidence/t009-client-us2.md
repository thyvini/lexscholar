# T009 Evidence — Export Copy Update, App Q&A Refresh Hooks, and US2 Browser Journeys

## Scope delivered

- `src/LexScholar.Client/Texts.fs`:
  - `exportContents` now states that the archive includes saved summaries,
    project notes **and saved Q&A** ("…resumos salvos, notas de projeto e
    perguntas e respostas salvas…"), and that summaries **and Q&A** are
    generated for review, not verified.
  - `emptyExport` now likewise notes that export requires at least one PDF
    even when there are project notes **or saved Q&A**.
  - `tests/LexScholar.Browser.Tests/LibraryExportJourneyTests.fs` asserts the
    updated copy (via `Texts.exportContents` and the exact Portuguese literal).
- `src/LexScholar.Client/App.fs`: the Perguntas history now refreshes
  automatically (`Questions.Message.Refresh`) whenever the project list is
  reloaded, a document is removed from a project
  (`Library.Removed (_, _, Ok ())`), or a library deletion completes
  (`Library.Deletion.Loaded (_, Ok _, _)`), mirroring the existing notebook
  refresh effects in `Ui.update`. Resolved citation badges
  (`unassociated` / `document_deleted`) therefore update in the background
  without a manual reload.
- `tests/LexScholar.Browser.Tests/QuestionsJourneyTests.fs`: two US2 journeys
  tagged `[<Trait("Task", "T009")>]`, each `[<Theory; InlineData "chromium";
  InlineData "firefox">]` through the shared `Ui.fs` browser helper, using only
  Playwright auto-waiting assertions and deterministic handshakes (retrieval
  indexer idle, fake-service `Waiting`/`Cancelled`); zero sleeps:
  1. **Persisted history / lifecycle / export / confirmed deletion** — asks a
     project-scoped question through the local Ollama endpoint (no
     confirmation dialog), verifies scope switching (library scope hides the
     project entry, project scope restores it), reloads the page and verifies
     the entry persists with provenance (Ollama label, `127.0.0.1`, model) and
     the same clickable citation href; removes the cited PDF from the project
     and verifies the `unassociated` badge
     (`Removido deste projeto (disponível na biblioteca)`) with the citation
     still clickable to the same href; permanently deletes the cited PDF from
     the library (a second PDF keeps the export gate satisfied) and verifies
     the `document_deleted` badge (`Documento excluído da biblioteca`) as
     non-clickable text preserving filename and page; downloads the export ZIP
     and verifies `manifest.json` `"questions"` (scope `project`, citation
     `status = "document_deleted"`, original filename/page, `pdfPath = null`,
     `markdownPath = questions/{id}.md`) plus the Markdown file contents; then
     verifies `Excluir` → cancel keeps the entry and `Excluir permanentemente`
     removes only it.
  2. **Partial coverage + provider-change cancellation** — includes
     `tests/Fixtures/summary/scanned.pdf` alongside a readable PDF and verifies
     the `página(s) sem camada de texto (sem OCR)` coverage disclosure on the
     saved entry; then holds a second question in flight
     (`ChatScript.Hold`, awaited via `fake.Waiting`), removes the provider via
     the provider panel, awaits `fake.Cancelled`, and verifies the ask control
     is usable again, the draft is preserved, and no stale entry was saved
     (still exactly one entry, still the first answer).
- `src/LexScholar.Application/SummaryProviderAccess.fs` (**shared-file fix,
  see RED below**): `Vault.EndRuns` now snapshots and clears the run list
  under the lock, then cancels outside `runSync`, so cancellation callbacks
  that remove a completing run from the list cannot mutate the collection
  being enumerated.
- `tasks.md` deliberately not modified, per the task instructions.

## RED

First full run of the new journeys:

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*QuestionsJourneyTests*'
```

Result before the fixes: 8 total, 4 failed, 0 skipped. The pre-existing T006
journeys passed; both T009 browser cases failed:

- Journey 1: strict-mode violation in the test itself — `GetByRole(Button,
  "Biblioteca")` matched both the sidebar library navigation and the Perguntas
  `Biblioteca` scope button. Fixed in the test by selecting the sidebar
  navigation by its `library-navigation` class.
- Journey 2: the server answered `DELETE /api/summary/provider` with 500:
  `InvalidOperationException: Collection was modified` at
  `SummaryProviderAccess.Vault.EndRuns` (line 47). Cancelling the held Q&A run
  completed it inline, and its release callback removed its source from `runs`
  while `EndRuns` was enumerating that list, so the provider removal never
  completed (panel stayed open, config never deleted). This is the bug fixed
  by the snapshot-and-clear change above; the journey is its regression test.

## GREEN

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*QuestionsJourneyTests*'
```

Result: 8 total, 0 failed, 0 skipped (Chromium + Firefox; T006 US1 journeys
plus both new T009 US2 journeys).

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*LibraryExportJourneyTests*'
```

Result: 4 total, 0 failed, 0 skipped.

```
dotnet build LexScholar.sln -c Release -warnaserror
```

Result: success, 0 warnings, 0 errors.

Regression checks for the shared `Vault.EndRuns` fix:

```
dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*SummaryProviderAccessTests*'
```
Result: 5 total, 0 failed, 0 skipped.

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-method '*live provider removal while regeneration is held*'
```
Result: 2 total, 0 failed, 0 skipped (existing F013 T010 summary journey,
Chromium + Firefox).

## Limitations

- Browser journeys use the injected `FakeChatService` (Ollama-shaped local
  endpoint / `Hold` script); they prove persistence, badge resolution,
  export contents, and clean provider-change cancellation, not a real model's
  answer quality.
- The refresh-hook assertions reopen **Perguntas** after removal/deletion, as
  a researcher would; the `App.fs` hook additionally reloads the history in
  the background at removal/deletion completion (mirroring the notebook), so
  no manual reload is needed for the badges to become truthful.
- The `Vault.EndRuns` change is outside T009's listed owned files; it was
  required for the mandated provider-change journey to pass (RED above) and
  is covered by the regression checks listed here. It should be reviewed as
  part of this PR.
