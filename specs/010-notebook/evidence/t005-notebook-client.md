# Verification Evidence — F010 T005 (Client Notebook Elmish State & Brazilian Portuguese Copy)

- **Branch**: `feat/f010-notebook-client`
- **Card**: `$17s`
- **Scope**: `src/LexScholar.Client/Notebook.fs`, `src/LexScholar.Client/Texts.fs`, `src/LexScholar.Client/FailureTexts.fs`, `src/LexScholar.Client/LexScholar.Client.fsproj`, `tests/LexScholar.Browser.Tests/NotebookStateTests.fs`, `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
```

Result:
- `NotebookStateTests.fs` written before `Notebook.fs`: failed to compile with missing `Notebook` module/types (non-zero exit).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Browser.Tests.NotebookStateTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookStateTests`: **8 passed, 0 failed, 0 skipped** (CRUD draft lifecycle, builder validation, rapid-switch stale-response discard, refresh preserving selection across status transitions, inline delete confirmation, and Portuguese error/status copy).
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
