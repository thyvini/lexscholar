# Verification Evidence — F010 T007 (PDF Citation Picker, Clickable New-Tab Citations & US1 Citation Journeys)

- **Branch**: `feat/f010-notebook-citations`
- **Card**: `$17v`
- **Scope**: `src/LexScholar.Client/NotebookView.fs`, `src/LexScholar.Client/wwwroot/app.css`, `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class 'LexScholar.Browser.Tests.NotebookJourneyTests'
```

Result:
- Before adding the citation picker and clickable reading links in `NotebookView.fs`: **2 T007 failures** (Chromium + Firefox).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Browser.Tests.NotebookJourneyTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookJourneyTests`: **4 passed, 0 failed, 0 skipped** (2 T006 + 2 T007 across Chromium & Firefox: invalid-page/duplicate validation preserving draft, verified PDF citation attachment, new-tab popup opening `/api/documents/{id}/content#page=1`, cross-project note isolation, and zero `FakeChatService` requests).
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
