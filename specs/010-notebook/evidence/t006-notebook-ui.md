# Verification Evidence — F010 T006 (NotebookView Core CRUD, Safe Block Rendering, App Seam & US1 Journeys)

- **Branch**: `feat/f010-notebook-ui`
- **Card**: `$17u`
- **Scope**: `src/LexScholar.Client/NotebookView.fs`, `src/LexScholar.Client/App.fs`, `src/LexScholar.Client/wwwroot/app.css`, `src/LexScholar.Client/LexScholar.Client.fsproj`, `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs`, `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class 'LexScholar.Browser.Tests.NotebookJourneyTests'
```

Result:
- Before wiring `NotebookView.fs` / `App.fs`: **2 total, 2 failed, 0 passed** (Chromium + Firefox).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Browser.Tests.NotebookJourneyTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookJourneyTests`: **2 passed, 0 failed, 0 skipped** (Chromium + Firefox: Markdown-friendly headings/lists/quotes + literal `<script>window.__xss=1</script>` with zero script execution, reload persistence, edit preserving creation timestamp, delete cancel & confirm).
- Regressions: `NotebookStateTests` 8/8 passed, `RetrievalJourneyTests` 2/2 passed.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
