# Verification Evidence — F010 T009 (Source-Deletion Resilience, Project Cascade & HTTP Export Contract)

- **Branch**: `feat/f010-notebook-lifecycle`
- **Card**: `$17x`
- **Scope**: `tests/LexScholar.Server.Tests/NotebookLifecycleExportTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## Sensitivity Check (RED)

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class 'LexScholar.Server.Tests.NotebookLifecycleExportTests'
```

Result:
- Temporarily mapped `CitationStatus.Unassociated -> "available"` in `NotebookEndpoints.fs` (uncommitted): **1 failed / 4 passed** (the unassociation test failed on `status`), confirming test sensitivity. Reverted before GREEN.

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.NotebookLifecycleExportTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `NotebookLifecycleExportTests`: **5 passed, 0 failed, 0 skipped** (unassociation preserving `contentUrl` + edits, F002 permanent deletion transitioning to `document_deleted` + `contentUrl = null` + retaining historical citations while rejecting new pending/deleted citations, project `ON DELETE CASCADE` leaving zero orphans, `POST /api/library/export` including notes & note-owning projects when `>= 1` PDF exists and returning `409 empty_library` when 0 PDFs exist).
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
