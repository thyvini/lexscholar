# Verification Evidence — F008 T009 (Client US2 SelectedPages & Large-Document Selector)

- **Branch**: `feat/f008-large-pdf-summary-client`
- **Scope**: `src/LexScholar.Client/Summary.fs`, `src/LexScholar.Client/SummaryStatus.fs`, `src/LexScholar.Client/Retrieval.fs`, `src/LexScholar.Client/RetrievalView.fs`, `src/LexScholar.Client/Texts.fs`, `src/LexScholar.Client/FailureTexts.fs`, `src/LexScholar.Client/App.fs` (minimal signature updates only; full US2 wiring is T010), `tests/LexScholar.Browser.Tests/SummaryStateTests.fs`, `tests/LexScholar.Browser.Tests/RetrievalStateTests.fs`, `tests/LexScholar.Browser.Tests/TextsTests.fs`.

## GREEN

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH scripts/check.sh T009
```

Result:
- `Tests: 58 total, 0 failed, 0 skipped.` (0 build warnings, 0 errors with `-warnaserror`).
- Verified `selectedPages` on `Send`/`SendWithInstruction`/`RegenerateSummary`, >100-page regeneration defaulting to `PagesCovered` (while keeping `<= 100`-page regeneration at `[]`), `requestBodyWithInstructionAndPages`, `confirmation_required` `selectedPageCount` parsing, `invalid_page_selection` reasons, hit-page selection capped at 100, range-expression parsing/errors, and unreadable-page overlap detection.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T009` PR.
