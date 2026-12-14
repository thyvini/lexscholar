# Verification Evidence — F010 T002 (Notebook Application Workflows & Dynamic Citation Resolution)

- **Branch**: `feat/f010-notebook-app`
- **Card**: `$17o`
- **Scope**: `src/LexScholar.Application/Notebook.fs`, `src/LexScholar.Application/LexScholar.Application.fsproj`, `tests/LexScholar.Application.Tests/NotebookWorkflowTests.fs`, `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class 'LexScholar.Application.Tests.NotebookWorkflowTests'
```

Result:
- Stub workflow implementation: **10 total, 10 failed, 0 passed**.

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Application.Tests.NotebookWorkflowTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookWorkflowTests`: **10 passed, 0 failed, 0 skipped**.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
