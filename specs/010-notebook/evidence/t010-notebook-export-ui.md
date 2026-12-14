# Verification Evidence — F010 T010 (Export Copy Update & US2 Lifecycle/Export Browser Journeys)

- **Branch**: `feat/f010-notebook-export-ui`
- **Card**: `$17y`
- **Scope**: `src/LexScholar.Client/Texts.fs`, `tests/LexScholar.Browser.Tests/LibraryExportJourneyTests.fs`, `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class 'LexScholar.Browser.Tests.LibraryExportJourneyTests'
```

Result:
- Updated export copy assertion before updating `Texts.fs`: **2 failed / 2 passed** (Chromium + Firefox).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Browser.Tests.NotebookJourneyTests'
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Browser.Tests.LibraryExportJourneyTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookJourneyTests`: **6 passed, 0 failed, 0 skipped** (T006 + T007 + T010 across Chromium & Firefox: unassociated clickable indicator, permanent deletion non-clickable indicator with preserved filename/page + editable note, and downloaded `lexscholar-library.zip` containing `manifest.json` `"notes"` and `notes/<projectId>/<noteId>.md`).
- `LibraryExportJourneyTests`: **4 passed, 0 failed, 0 skipped**.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
