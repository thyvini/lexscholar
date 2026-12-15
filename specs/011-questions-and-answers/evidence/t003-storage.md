# Verification Evidence — F011 T003 (QaEntries SQLite Migration & Fail-Closed Repository)

- **Branch**: `feat/f011-qa-storage`
- **Card**: `$184`
- **Scope**: `src/LexScholar.Infrastructure/Migrations/QaEntries.fs`, `src/LexScholar.Infrastructure/WorkspaceDb.fs`, `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, `src/LexScholar.Infrastructure/QaEntryRepository.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `tests/LexScholar.Server.Tests/QaEntryRepositoryTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`, and the migration-list/count expectations in `tests/LexScholar.Infrastructure.Tests/DocumentSchemaTests.fs`, `tests/LexScholar.Infrastructure.Tests/WorkspaceDbTests.fs`, and `tests/LexScholar.Server.Tests/WorkspaceStartupTests.fs`.

## RED

Command:
```sh
dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class 'LexScholar.Infrastructure.Tests.DocumentSchemaTests'
```

Result:
- Migration expectations updated before adding `20261214000000_QaEntries`: **2 failed / 8 passed** (8 vs. 9 migrations; history count 8 vs. 9).

## GREEN

Commands:
```sh
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-trait 'Task=T003'
dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.WorkspaceStartupTests'
dotnet build LexScholar.sln -c Release -warnaserror
scripts/check.sh T003
```

Result:
- `Task=T003` (Server.Tests): **19 passed, 0 failed, 0 skipped**, including the 7 new `QaEntryRepositoryTests` (migration schema/FK/indexes + snapshot parity with zero pending model changes, scoped round-trip ordered `CreatedUtc DESC, Id ASC`, delete true/false, project cascade deleting only project-scoped entries, library-document deletion leaving entries intact, fail-closed payload codec on malformed/unknown-version payloads, `decodeRow` fail-closed on invalid `ScopeKind`/scope-column/question data, and `storeFor` end-to-end through `Questions.ask`/`listEntries`/`findEntry`/`deleteEntry` with dynamic `Available` → `Unassociated` resolution).
- `Infrastructure.Tests`: **218 passed, 0 failed, 0 skipped**.
- `WorkspaceStartupTests`: **5 passed, 0 failed, 0 skipped**.
- Build: **0 warnings, 0 errors** (`-warnaserror`); `scripts/check.sh T003`: **80 total, 0 failed, 0 skipped**.

## Notes

- `DocumentId` deliberately has **no** foreign key to `LibraryDocuments`; only `ProjectId` cascades from `ResearchProjects`.
- `QaEntryRepository.decodeRow` is exposed so `LibraryExportSnapshot.fs` (T007) can reuse the exact fail-closed codec inside its single WAL read transaction.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on the PR after the lead rebases onto `release/0.9.0`; `tasks.md` is intentionally untouched in this commit.
