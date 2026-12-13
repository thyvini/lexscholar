# Verification Evidence — F008 T010 (US2 Search-to-Summarize UI Wiring & Browser Journeys)

- **Branch**: `feat/f008-large-pdf-summary-ui`
- **Scope**: `src/LexScholar.Client/App.fs`, `src/LexScholar.Client/wwwroot/app.css`, `tests/LexScholar.Browser.Tests/LargePdfSummaryJourneyTests.fs` (registered in the Browser.Tests `.fsproj`), `specs/008-large-pdfs-local-retrieval/tasks.md`.
- **Verified already wired by T009** (no change needed): `Api.summarize`/`summaryCommand` serialize `selectedPages` via `SummaryStatus.requestBodyWithInstructionAndPages`, and `failureOfBody` parses `409 confirmation_required` `selectedPageCount` into `Summary.ConfirmTarget.SelectedPageCount`.
- **Wired in T010**: opening a >100-page document dispatches `Summary.SetLargeDocument` and `Retrieval.Message.LoadDocumentIndex`; `Summary.SetSelectedPages` stays synchronized from `Retrieval.SelectedPages` after every message (and is ignored by Summary while a send is frozen); switching documents clears the retrieval selection (`LoadDocumentIndex` for large, `ClearDocumentScope` otherwise) and switching projects clears it via `SetActiveProject`; `RetrievalView.largeDocumentSelector` renders in the summary workspace for >100-page PDFs in both the initial-summary and regeneration states; `RetrievalView.partialCoverageBanner` renders under a shown summary; `.send-dialog` renders `Texts.selectedPageCountNotice count` when `SelectedPageCount = Some count`, including the regeneration consent built from `Summary.regenerationPages`; minimal CSS for the selector/banner classes.

## RED

With the T010 browser journey registered but the `App.fs`/`app.css` wiring stashed:

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj --configuration Release --no-build --filter-class 'LexScholar.Browser.Tests.LargePdfSummaryJourneyTests'
```

Result: `total: 2, falhou: 2, concluído com êxito: 0`. Both Chromium and Firefox failed at `Expect "ToBeVisibleAsync" GetByTestId("large-document-selector")` (element not found, 30 s Playwright timeout): importing the synthetic 120-page PDF and opening it never rendered the large-document selector because the US2 wiring was absent.

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj --configuration Release --no-build --filter-class 'LexScholar.Browser.Tests.LargePdfSummaryJourneyTests'
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj --configuration Release --no-build --filter-class 'LexScholar.Browser.Tests.SummaryStateTests'
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj --configuration Release --no-build --filter-class 'LexScholar.Browser.Tests.RetrievalStateTests'
```

Results:
- Build: succeeded, 0 warnings, 0 errors (`-warnaserror`).
- `LargePdfSummaryJourneyTests`: `total: 2, falhou: 0, concluído com êxito: 2, ignorados: 0` (32 s). The journey (Chromium + Firefox) generates a synthetic 120-page PDF (searchable Portuguese-as-ASCII text on pages 105/110/118), imports and associates it, waits via `RetrievalIndexerAccess.waitForIdle` (no sleeps), opens it, verifies `large-document-selector`, in-document search hits, `retrieval-select-hit-pages` plus range `"105, 110, 118"` with the counter at `3 / 100 páginas`, Summarize with `.send-dialog` disclosing `selectedPageCountNotice 3`, the rendered summary citing `#page=105`, `#page=110`, `#page=118` with `partial-coverage-banner` (`Resumo parcial: 3 de 120 páginas`), regeneration with feedback after narrowing the selection to `"105, 118"` (consent discloses 2 pages; new text replaces the old points, citations `#page=105`/`#page=118` only), and `POST /api/library/export` returning `200 OK` with the regenerated partial summary in the ZIP.
- `SummaryStateTests`: `total: 75, falhou: 0, concluído com êxito: 75, ignorados: 0`.
- `RetrievalStateTests`: `total: 15, falhou: 0, concluído com êxito: 15, ignorados: 0`.

## Neighbouring regressions (same build, `--no-build`)

- `RetrievalJourneyTests`: `total: 2, falhou: 0, concluído com êxito: 2, ignorados: 0`.
- `--filter-trait 'Task=T004'` (summary journeys): `total: 21, falhou: 0, concluído com êxito: 21, ignorados: 0`.

## Notes

- The deterministic provider is `FakeChatService` scripted per call count (first call cites `[105; 110; 118]`, regeneration cites `[105; 118]`) behind `SummaryJobsAccess.seedUnconfirmedProvider`, so both consent dialogs are exercised end-to-end in the real browser.
- Full suite (`--all` / dual-lane CI) was not run locally; CI runs it on the PR.
