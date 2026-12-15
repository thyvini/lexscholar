# Verification Evidence — F010 T003 (ProjectNotes SQLite Migration & Repository)

- **Branch**: `feat/f010-notebook-storage`
- **Card**: `$17q`
- **Scope**: `src/LexScholar.Infrastructure/Migrations/ProjectNotes.fs`, `src/LexScholar.Infrastructure/WorkspaceDb.fs`, `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, `src/LexScholar.Infrastructure/ProjectNoteRepository.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `tests/LexScholar.Infrastructure.Tests/ProjectNoteRepositoryTests.fs`, `tests/LexScholar.Infrastructure.Tests/DocumentSchemaTests.fs`, `tests/LexScholar.Infrastructure.Tests/WorkspaceDbTests.fs`, `tests/LexScholar.Server.Tests/WorkspaceStartupTests.fs`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class 'LexScholar.Infrastructure.Tests.DocumentSchemaTests'
```

Result:
- Migration expectations updated before adding `20261210000000_ProjectNotes`: **2 failed / 8 passed** (7 vs. 8 migrations).

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-build
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.WorkspaceStartupTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `Infrastructure.Tests`: **213 passed, 0 failed, 0 skipped** (including 6 new `ProjectNoteRepositoryTests` covering schema, FK cascade, non-cascade survival on document deletion, fail-closed `version = 1` citation codec, scoped CRUD/ordering, and `storeFor`).
- `WorkspaceStartupTests`: **5 passed, 0 failed, 0 skipped**.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
