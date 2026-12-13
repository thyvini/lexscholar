# Verification Evidence — F010 T001 (Notebook Domain Validation, Citation URLs & Safe Block Parser)

- **Branch**: `feat/f010-notebook-domain`
- **Card**: `$17k`
- **Scope**: `src/LexScholar.Domain/Notebook.fs`, `src/LexScholar.Domain/LexScholar.Domain.fsproj`, `tests/LexScholar.Domain.Tests/NotebookDomainTests.fs`, `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --filter-class 'LexScholar.Domain.Tests.NotebookDomainTests'
```

Result:
- Stub domain implementation (`validateInput` → `Error InvalidRequest`, `parseBlocks` → `[]`, `contentUrl` → `None`): **13 total, 13 failed, 0 passed**.

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Domain.Tests.NotebookDomainTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookDomainTests`: **13 passed, 0 failed, 0 skipped** (full `Domain.Tests`: 122/122 passed).
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
