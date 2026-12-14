# Verification Evidence — F010 T008 (LibraryExport ZIP & Manifest Notes Integration)

- **Branch**: `feat/f010-notebook-export`
- **Card**: `$17w`
- **Scope**: `src/LexScholar.Infrastructure/LibraryExportSnapshot.fs`, `src/LexScholar.Infrastructure/LibraryExport.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `tests/LexScholar.Infrastructure.Tests/LibraryExportNoteTests.fs`, `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`, `tests/LexScholar.Server.Tests/LibraryExportContractTests.fs`.

## RED

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class 'LexScholar.Infrastructure.Tests.LibraryExportNoteTests'
```

Result:
- Before extending `LibraryExportSnapshot`/`LibraryExport`: **5 total, 3 failed, 2 passed**.

## GREEN

Commands:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet build LexScholar.sln -c Release --no-restore -warnaserror
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Infrastructure.Tests.LibraryExportNoteTests'
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.LibraryExportContractTests'
```

Result:
- Build: 0 warnings, 0 errors (`-warnaserror`).
- `LibraryExportNoteTests`: **5 passed, 0 failed, 0 skipped** (WAL consistency, unknown citation version fails closed, zero-PDF + notes → `EmptyLibrary`, untrusted titles → UUID-only paths, and all three citation statuses).
- `LibraryExportContractTests`: **2 passed, 0 failed, 0 skipped** (root manifest fields include `"notes"`).
- Regression (`LibraryExportSummaryTests` + `LibraryExportSnapshotTests`): **5 passed, 0 failed**.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on this PR against `release/0.8.0`.
